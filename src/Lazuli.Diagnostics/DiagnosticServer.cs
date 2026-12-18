using System.IO.Pipes;
using System.Text.Json;

namespace Lazuli.Diagnostics;

/// <summary>One read-only request per connection, available only to the current Windows user.</summary>
public sealed class DiagnosticServer : IDisposable, IAsyncDisposable
{
    private readonly DiagnosticStore _store;
    private readonly string _pipeName;
    private readonly Action<Exception>? _onFailure;
    private readonly object _lifecycle = new();
    private readonly CancellationTokenSource _shutdown = new();
    private NamedPipeServerStream? _listener;
    private int _disposed;
    public Task Completion { get; }

    public DiagnosticServer(DiagnosticStore store, string channel, Action<Exception>? onFailure = null)
    {
        _store = store;
        _pipeName = DiagnosticProtocol.PipeName(channel);
        _onFailure = onFailure;
        _listener = CreateListener();
        Completion = Task.Run(RunAsync);
    }

    private NamedPipeServerStream CreateListener() => new(_pipeName, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task RunAsync()
    {
        var ct = _shutdown.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var connection = _listener!;
                try
                {
                    await connection.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                    DiagnosticReply reply;
                    try
                    {
                        var request = await DiagnosticProtocol.ReadAsync<DiagnosticRequest>(connection,
                            DiagnosticProtocol.MaxRequestBytes, requestTimeout.Token).ConfigureAwait(false);
                        reply = Dispatch(request);
                    }
                    catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
                    {
                        reply = new(null, "Invalid diagnostic request or cursor.");
                    }
                    await DiagnosticProtocol.WriteAsync(connection, reply, DiagnosticProtocol.MaxReplyBytes,
                        requestTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    // A disconnected or stalled reader must not affect the application or the next reader.
                }
                lock (_lifecycle)
                {
                    if (ct.IsCancellationRequested) break;
                    connection.Dispose();
                    _listener = CreateListener();
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) _onFailure?.Invoke(ex);
        }
        finally
        {
            _listener?.Dispose();
        }
    }

    private DiagnosticReply Dispatch(DiagnosticRequest request) => request.Operation switch
    {
        "status" => new(JsonSerializer.SerializeToElement(_store.Status, DiagnosticProtocol.Json)),
        "output" => new(JsonSerializer.SerializeToElement(_store.ReadOutput(request.AfterSequence, request.Limit), DiagnosticProtocol.Json)),
        _ => new(null, "Unknown diagnostic operation. Available operations: status, output."),
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_lifecycle)
        {
            _shutdown.Cancel();
            _listener?.Dispose();
        }
        _ = Completion.ContinueWith(_ => _shutdown.Dispose(), TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Completion.ConfigureAwait(false);
    }
}
