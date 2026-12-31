using System.Net;
using System.Net.Sockets;
using System.Text;
using Lazuli.Contracts;
using Lazuli.SolaraBackend;
using Lazuli.UI.Mocks;
using Lazuli.UI.Services;
using Lazuli.UI.ViewModels;

// Attach da Solara com DLL e ponte falsas: nada é baixado, carregado ou anexado de verdade.
static class SolaraTests
{
    const string Good = "version-aaaaaaaaaaaaaaaa", Bad = "version-bbbbbbbbbbbbbbbb";

    static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }

    static SolaraRunSession Session(string dir, Func<string, string, int> start, string roblox = Good, Func<string?>? supported = null, double timeout = 10)
    {
        var dll = Path.Combine(dir, "fake.dll");
        File.WriteAllText(dll, "not a dll");
        return new SolaraRunSession(dir, dir, dir, prefetch: false)
        {
            NativeStart = start,
            ResolveDll = (_, _) => Task.FromResult<string?>(dll),
            Supported = supported ?? (() => Good),
            RobloxVersions = () => [roblox],
            TargetRunning = () => true,
            StartTimeout = TimeSpan.FromSeconds(timeout),
        };
    }

    internal static async Task MismatchBeforeLoadAsync(string dir)
    {
        var starts = 0;
        var session = Session(dir, (_, _) => { starts++; return -1; }, roblox: Bad);
        var lines = await session.AttachAsync();
        Require(starts == 0, "The DLL was loaded before the version check");
        Require(lines.Any(l => l.Level == LogLevel.Error && l.Text.Contains(Bad) && l.Text.Contains(Good)), "Mismatch wasn't explained");
        Require(await session.GetSupportedTargetVersionAsync() == Good, "The version dialog can't tell the supported version");
    }

    internal static async Task StartTimeoutAsync(string dir)
    {
        using var bridge = new FakeBridge();
        using var release = new ManualResetEventSlim();
        var starts = 0;
        var session = Session(dir, (_, _) => { starts++; release.Wait(); return bridge.Port; }, timeout: 0.3);
        var lines = await session.AttachAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(!session.IsAttached && lines.Any(l => l.Text.Contains("didn't finish starting")), "A stuck DLL didn't time out");
        release.Set();
        lines = await session.AttachAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Require(starts == 1 && session.IsAttached, "The next attach didn't resume the same start");
    }

    internal static async Task CancelAsync(string dir)
    {
        using var release = new ManualResetEventSlim();
        using var bridge = new FakeBridge { AttachTo = 2 };
        var session = Session(dir, (_, _) => { release.Wait(); return bridge.Port; });
        await Cancelled(session, 200); // durante o Start da DLL
        release.Set();
        await Cancelled(session, 900); // esperando o jogo (status 2)
        Require(!session.IsAttached && session.GetClients().All(c => !c.Attached), "A cancelled attach still counts as attached");
        bridge.AttachTo = bridge.Status = 1;
        await session.AttachAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Require(session.IsAttached, "Attach didn't work after a cancellation");
    }

    static async Task Cancelled(SolaraRunSession session, int afterMs)
    {
        using var cts = new CancellationTokenSource(afterMs);
        try { await session.AttachAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Cancellation was ignored");
    }

    internal static async Task DetachAsync(string dir)
    {
        using var bridge = new FakeBridge();
        var supported = Good;
        var session = Session(dir, (_, _) => bridge.Port, supported: () => supported);
        await session.AttachAsync();
        Require((await session.RunAsync("print(1)")).Any(l => l.Level == LogLevel.Success) && bridge.Scripts == 1, "Script wasn't sent while attached");
        session.Detach();
        Require(!session.IsAttached && session.GetClients().All(c => !c.Attached), "Detached session still looks attached");
        Require((await session.RunAsync("print(2)")).All(l => l.Level != LogLevel.Success) && bridge.Scripts == 1, "Detached session executed a script");
        supported = Bad; // saiu uma Solara nova: a DLL em uso continua valendo para o Roblox antigo
        await session.AttachAsync();
        Require(session.IsAttached, "Reattach used the version of a DLL that isn't loaded");
    }

    internal static async Task AppCancelAsync()
    {
        var vm = new MainViewModel(new MockScriptLibrary(), new HangingSession(), new AppSettings { RestoreTabs = false }) { PersistenceEnabled = false };
        try
        {
            var attach = vm.AttachCommand.ExecuteAsync(null);
            await Task.Delay(100);
            vm.CancelAttachCommand.Execute(null); // segundo clique de um clique duplo
            Require(vm.IsAttaching && !vm.AttachCancelling, "A double click cancelled the attach");
            await Task.Delay(700);
            vm.CancelAttachCommand.Execute(null);
            await attach.WaitAsync(TimeSpan.FromSeconds(5));
            Require(!vm.IsAttaching && !vm.IsAttached && !vm.HasError && !vm.AttachCancelling, "Cancelling left a wrong state");
            Require(vm.Console.Any(l => l.Text == "Attach cancelled.") && vm.ErrorCount == 0, "Cancelling was logged as an error");
        }
        finally { vm.StopBackgroundWork(); }
    }

    sealed class HangingSession : IRunSession
    {
        public string StatusText => "waiting";
        public bool IsAttached => false;
        public event Action<LogLine>? LogReceived { add { } remove { } }
        public async Task<IReadOnlyList<LogLine>> AttachAsync(CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return []; }
        public void Detach() { }
        public Task<IReadOnlyList<LogLine>> RunAsync(string source, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LogLine>>([]);
    }

    /// <summary>O mínimo da ponte HTTP local da DLL, com um cliente.</summary>
    sealed class FakeBridge : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Status, AttachTo = 1, Scripts;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public FakeBridge() { _listener.Start(); _ = Loop(); }

        async Task Loop()
        {
            try { while (true) _ = Serve(await _listener.AcceptTcpClientAsync()); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }

        async Task Serve(TcpClient client)
        {
            using (client)
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[8192]; var text = "";
                while (true)
                {
                    var n = await stream.ReadAsync(buffer);
                    if (n == 0) return;
                    text += Encoding.UTF8.GetString(buffer, 0, n);
                    var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (end < 0) continue;
                    var length = int.Parse(text.Split("\r\n").First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))[15..]);
                    if (text.Length < end + 4 + length) continue;
                    break;
                }
                if (text.StartsWith("POST /request")) Status = AttachTo;
                if (text.StartsWith("POST /execute_script")) Scripts++;
                var body = text.StartsWith("POST /client_manager") ? $"{{\"42\":{{\"username\":\"tester\",\"status\":{Status}}}}}" : "{}";
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            }
            catch (IOException) { }
        }

        public void Dispose() => _listener.Stop();
    }
}
