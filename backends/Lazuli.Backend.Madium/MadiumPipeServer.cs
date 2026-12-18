using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lazuli.MadiumBackend;

/// <summary>
/// Servidor de \\.\pipe\madium (o papel do Madium.exe). O pipe é criado com o mesmo SDDL do exe (qualquer usuário, integridade baixa),
/// porque o Roblox roda com integridade baixa. Como qualquer processo local pode abrir esse pipe, só aceitamos clientes que:
/// (1) são um RobloxPlayerBeta e (2) mandam um HELLO com o mesmo pid que o Windows informa para a conexão.
/// </summary>
internal sealed class MadiumPipeServer : IDisposable
{
    public const string PipeName = "madium";
    private const string Sddl = "D:(A;;GA;;;WD)S:(ML;;NW;;;LW)";
    public const string TargetProcess = "RobloxPlayerBeta";

    private readonly HashSet<string> _warnedVersions = new(); // avisa uma vez por versão de protocolo desconhecida

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInst, uint outBuf, uint inBuf, uint timeout, ref SecurityAttributes sa);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint rev, out IntPtr sd, out uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr p);
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int Inherit; }

    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly Dictionary<uint, Client> _clients = new();
    private Task? _loop;

    /// <summary>Nome do pipe (só para testes; no uso real é sempre "madium").</summary>
    private readonly string _name;
    public MadiumPipeServer(string? nameForTests = null) { _name = nameForTests ?? PipeName; }

    public event Action<string>? Info;                 // linhas de sistema
    public event Action<uint, uint, string>? Output;   // pid, nível, mensagem
    public event Action? ClientsChanged;

    /// <summary>Configurações que impomos por cima do snapshot do próprio DLL. RedirectOutput=true é o que faz o print voltar para o app.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; } = new Dictionary<string, string> { ["RedirectOutput"] = "true" };

    public bool Running => _loop is { IsCompleted: false };
    public IReadOnlyCollection<uint> ConnectedPids { get { lock (_lock) return _clients.Where(c => c.Value.Ready).Select(c => c.Key).ToList(); } }
    public string? LastError { get; private set; }

    public void Start() { _loop ??= Task.Run(() => AcceptLoop(_cts.Token)); }

    private NamedPipeServerStream? CreateInstance(out IntPtr handle)
    {
        handle = IntPtr.Zero;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(Sddl, 1, out var sd, out _)) { LastError = $"SDDL failed ({Marshal.GetLastWin32Error()})"; return null; }
        try
        {
            var sa = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = sd };
            // DUPLEX | FILE_FLAG_OVERLAPPED, modo byte, até 255 instâncias
            var h = CreateNamedPipeW(@"\\.\pipe\" + _name, 0x40000003, 0, 255, 65536, 65536, 0, ref sa);
            if (h == new IntPtr(-1)) { LastError = $"CreateNamedPipe failed ({Marshal.GetLastWin32Error()})"; return null; }
            handle = h;
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, new SafePipeHandle(h, true));
        }
        finally { LocalFree(sd); }
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var srv = CreateInstance(out var handle);
            if (srv is null) { Info?.Invoke(LastError ?? "couldn't create the pipe"); return; }
            try
            {
                await srv.WaitForConnectionAsync(ct);
                GetNamedPipeClientProcessId(handle, out var pid);
                _ = Task.Run(() => Serve(srv, pid, ct), ct);
            }
            catch (OperationCanceledException) { srv.Dispose(); return; }
            catch (Exception ex)
            {
                srv.Dispose(); Info?.Invoke("Error accepting a client: " + ex.Message);
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Só o Roblox pode ser cliente. Nos testes, o processo atual também é aceito.</summary>
    internal bool AllowSelfForTests { get; set; }

    private bool IsAllowed(uint pid)
    {
        if (AllowSelfForTests && pid == (uint)Environment.ProcessId) return true;
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName.Equals(TargetProcess, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private async Task Serve(NamedPipeServerStream pipe, uint osPid, CancellationToken ct)
    {
        Client? me = null;
        try
        {
            if (!IsAllowed(osPid)) { Info?.Invoke($"Ignored a connection: PID {osPid} isn't Roblox."); return; }
            me = new Client(pipe, osPid);
            var hdr = new byte[4];
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExact(pipe, hdr, ct)) break;
                var len = BitConverter.ToUInt32(hdr, 0);
                if (len < 4 || len > MadiumProtocol.MaxFrame) { Info?.Invoke($"PID {osPid}: invalid frame (size {len}); disconnecting."); break; }
                var payload = new byte[len];
                if (!await ReadExact(pipe, payload, ct)) break;
                await Handle(me, payload, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Info?.Invoke($"PID {osPid}: {ex.Message}"); }
        finally
        {
            lock (_lock) { if (me is not null && _clients.TryGetValue(me.Pid, out var cur) && ReferenceEquals(cur, me)) _clients.Remove(me.Pid); }
            ClientsChanged?.Invoke();
            try { pipe.Dispose(); } catch { }
        }
    }

    private async Task Handle(Client c, byte[] p, CancellationToken ct)
    {
        var type = BitConverter.ToUInt32(p, 0);
        switch (type)
        {
            case MadiumProtocol.TypeHello when MadiumProtocol.TryParseHello(p, out var h):
                if (h.Pid != c.OsPid) { Info?.Invoke($"HELLO claims PID {h.Pid} but the real client is {c.OsPid}; dropped."); c.Pipe.Dispose(); return; }
                c.Pid = h.Pid; c.Version = h.Version;
                lock (_lock) _clients[c.Pid] = c;
                if (!MadiumProtocol.TestedVersions.Contains(h.Version) && _warnedVersions.Add(h.Version))
                    Info?.Invoke($"Madium.dll reports protocol {h.Version}, but Lazuli was only tested with {string.Join(", ", MadiumProtocol.TestedVersions)}. "
                        + "If scripts don't run or no output comes back, Madium changed its protocol: update Lazuli.");
                break;
            case MadiumProtocol.TypeSnapshot when c.Pid != 0 && MadiumProtocol.TryParseSnapshot(p, out var snap):
                // responde como o exe: um snapshot (valores do próprio DLL, com as nossas escolhas por cima) duas vezes, depois os SETTING
                var merged = snap.Select(kv => Settings.TryGetValue(kv.Key, out var v) ? new KeyValuePair<string, string>(kv.Key, v) : kv).ToList();
                var frame = MadiumProtocol.BuildSnapshot(merged);
                await c.Send(frame, ct); await c.Send(frame, ct);
                foreach (var kv in merged.Where(kv => Settings.ContainsKey(kv.Key))) await c.Send(MadiumProtocol.BuildSetting(kv.Key, kv.Value), ct);
                c.Ready = true;
                Info?.Invoke($"Client {c.Pid} attached (Madium.dll {c.Version}).");
                ClientsChanged?.Invoke();
                break;
            case MadiumProtocol.TypeOutput when c.Ready && MadiumProtocol.TryParseOutput(p, out var o) && o.Pid == c.Pid:
                Output?.Invoke(o.Pid, o.Level, o.Message);
                break;
            default:
                break; // quadro curto de fim (tipo 5, 0) e tipos desconhecidos: ignorados
        }
    }

    private static async Task<bool> ReadExact(Stream s, byte[] buf, CancellationToken ct)
    {
        var o = 0;
        while (o < buf.Length) { var n = await s.ReadAsync(buf.AsMemory(o), ct); if (n <= 0) return false; o += n; }
        return true;
    }

    /// <summary>Envia EXECUTE a cada pid pedido (ou a todos os prontos). Devolve os pids que receberam.</summary>
    public async Task<List<uint>> ExecuteAsync(string script, IReadOnlyCollection<int>? pids, CancellationToken ct)
    {
        List<Client> targets;
        lock (_lock) targets = _clients.Values.Where(c => c.Ready && (pids is null || pids.Contains((int)c.Pid))).ToList();
        var sent = new List<uint>();
        foreach (var c in targets)
        {
            try { await c.Send(MadiumProtocol.BuildExecute(script, c.Pid), ct); sent.Add(c.Pid); }
            catch (Exception ex) { Info?.Invoke($"Couldn't send to PID {c.Pid}: {ex.Message}"); }
        }
        return sent;
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_lock) { foreach (var c in _clients.Values) try { c.Pipe.Dispose(); } catch { } _clients.Clear(); }
    }

    private sealed class Client(NamedPipeServerStream pipe, uint osPid)
    {
        private readonly SemaphoreSlim _w = new(1, 1);
        public NamedPipeServerStream Pipe { get; } = pipe;
        public uint OsPid { get; } = osPid;
        public uint Pid; public string Version = ""; public volatile bool Ready;
        public async Task Send(byte[] frame, CancellationToken ct)
        {
            await _w.WaitAsync(ct);
            try { await Pipe.WriteAsync(frame, ct); await Pipe.FlushAsync(ct); } finally { _w.Release(); }
        }
    }
}
