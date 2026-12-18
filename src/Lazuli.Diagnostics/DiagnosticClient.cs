using System.IO.Pipes;
using System.Text.Json;

namespace Lazuli.Diagnostics;

public sealed class DiagnosticClient(string channel)
{
    private readonly string _pipeName = DiagnosticProtocol.PipeName(channel);

    public async Task<JsonElement> QueryAsync(DiagnosticRequest request, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var connection = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await connection.ConnectAsync(timeout.Token).ConfigureAwait(false);
        await DiagnosticProtocol.WriteAsync(connection, request, DiagnosticProtocol.MaxRequestBytes, timeout.Token).ConfigureAwait(false);
        var reply = await DiagnosticProtocol.ReadAsync<DiagnosticReply>(connection,
            DiagnosticProtocol.MaxReplyBytes, timeout.Token).ConfigureAwait(false);
        if (reply.Error is { } error) throw new InvalidDataException(error);
        return reply.Data ?? throw new InvalidDataException("Diagnostic reply contains no data.");
    }
}
