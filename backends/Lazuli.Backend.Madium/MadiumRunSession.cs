using System.Diagnostics;
using Lazuli.Contracts;

namespace Lazuli.MadiumBackend;

/// <summary>
/// O app faz o papel do Madium.exe: sobe o servidor do pipe e o Madium.dll (dentro do Roblox patchado) conecta sozinho quando o jogo abre.
/// Este backend NÃO patcha o Roblox: precisa do Roblox que o Madium patchou (e do Madium.exe fechado, que também quer o pipe).
/// O Attach diz logo se o Roblox aberto não é o patchado, em vez de esperar um DLL que nunca virá.
/// </summary>
public sealed class MadiumRunSession : IRunSession
{
    /// <summary>Quanto o Attach espera o Madium.dll de um Roblox patchado conectar.</summary>
    private const int ConnectWaitMs = 25_000;

    /// <summary>Maior script aceito (bytes UTF-8); abaixo do limite de quadro do protocolo (<see cref="MadiumProtocol.MaxFrame"/>).</summary>
    private const int MaxScriptBytes = 3_000_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _serverLock = new();
    private MadiumPipeServer? _server;
    private volatile string _status = "Madium · not attached";

    public string StatusText => _status;
    public event Action<LogLine>? LogReceived;

    public bool IsAttached => _server?.ConnectedPids.Count > 0;

    private void Emit(LogLevel l, string t) => LogReceived?.Invoke(new LogLine(DateTime.Now, l, t));

    // ---------- versão do Roblox ----------

    private readonly MadiumPatcher _patcher = new();
    private int _patchChecked; // 0/1: avisa de patch novo uma vez por execução

    /// <summary>A versão do Roblox que o patch do Madium serve, pelo endpoint público do Madium; sem rede, a do Madium instalado no PC.</summary>
    public async Task<string?> GetSupportedTargetVersionAsync(CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            if (await _patcher.GetVersionInfoAsync(cts.Token) is { } info) return info.Roblox;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return MadiumInstalls.SupportedVersion();
    }

    // um Roblox patchado pelo app do Madium (em Roblox\Versions) vale; senão o app baixa o oficial para uma pasta do Lazuli e PrepareTargetInstallAsync aplica o patch
    public string? FindTargetInstall(string version) => MadiumInstalls.FindInstall(version);

    public bool CanDownloadTargetVersion => true;

    public string TargetVersionHelp => "Lazuli downloads Roblox from Roblox's servers and applies Madium's patch (files from Madium's own server, checked by SHA-256).";

    public bool IsTargetInstallReady(string installDir) => MadiumInstalls.IsPatchedDir(installDir);

    public Task PrepareTargetInstallAsync(string installDir, string version, IProgress<(string Text, double Fraction)>? progress, CancellationToken ct = default) =>
        _patcher.ApplyAsync(installDir, progress, ct);

    /// <summary>Avisa (uma vez) se o Madium publicou uma versão nova dos arquivos do patch que a do Roblox patchado aberto.</summary>
    private async Task CheckPatchUpdateAsync(IEnumerable<string> patchedDirs)
    {
        if (Interlocked.Exchange(ref _patchChecked, 1) == 1) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var latest = (await _patcher.GetVersionInfoAsync(cts.Token))?.Software;
            if (latest is null) return;
            foreach (var d in patchedDirs)
            {
                string? have = null;
                try { have = File.ReadAllText(Path.Combine(d, "Madium.version")).Trim(); } catch { }
                if (have is not null && have != latest && Version.TryParse(latest, out var l) && Version.TryParse(have, out var h) && l > h)
                {
                    Emit(LogLevel.Info, $"Madium {latest} is out; this patched Roblox has {have}. Open the Roblox version dialog and install again (or update the Madium app) to get it.");
                    return;
                }
            }
        }
        catch { /* sem rede: sem aviso */ }
    }

    /// <summary>Há algum Roblox aberto? Sem isto o app assumia "aberto" o tempo todo e nunca mostrava "Roblox closed".</summary>
    public bool IsTargetRunning
    {
        get
        {
            try { var ps = Process.GetProcessesByName(MadiumPipeServer.TargetProcess); foreach (var p in ps) p.Dispose(); return ps.Length > 0; }
            catch { return false; }
        }
    }

    // ---------- processos do Roblox ----------

    private sealed record RobloxProc(int Pid, string? Version, bool Patched);

    private static List<RobloxProc> RobloxProcesses()
    {
        var list = new List<RobloxProc>();
        Process[] ps;
        try { ps = Process.GetProcessesByName(MadiumPipeServer.TargetProcess); } catch { return list; }
        foreach (var p in ps.OrderBy(p => p.Id))
        {
            using (p)
            {
                string? dir = null;
                try { dir = Path.GetDirectoryName(p.MainModule?.FileName); } catch { /* fechou ou sem acesso */ }
                var name = dir is null ? null : Path.GetFileName(dir);
                list.Add(new RobloxProc(p.Id, MadiumInstalls.IsValidVersion(name) ? name!.ToLowerInvariant() : null, MadiumInstalls.IsPatchedDir(dir)));
            }
        }
        return list;
    }

    private static string? RobloxDirOf(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return Path.GetDirectoryName(p.MainModule?.FileName); }
        catch { return null; }
    }

    private static bool MadiumExeRunning()
    {
        try { var ps = Process.GetProcessesByName("Madium"); foreach (var p in ps) p.Dispose(); return ps.Length > 0; }
        catch { return false; }
    }

    private MadiumPipeServer EnsureServer()
    {
        lock (_serverLock)
        {
            if (_server is { Running: true }) return _server;
            _server?.Dispose();
            var s = new MadiumPipeServer();
            // um servidor já solto (Detach) ainda pode avisar enquanto fecha: só o atual conta
            bool Current() => ReferenceEquals(_server, s);
            s.Info += t => { if (Current()) Emit(LogLevel.Info, t); };
            // níveis = enum MessageType do Roblox (visto ao vivo: print = 0, warn = 2, error = 3)
            s.Output += (_, lvl, msg) => { if (Current()) Emit(lvl switch { 2 => LogLevel.Warning, >= 3 => LogLevel.Error, _ => LogLevel.Info }, msg); };
            s.ClientsChanged += () => { if (Current()) _status = IsAttached ? "Madium · attached" : "Madium · waiting for Roblox"; };
            _server = s;
            s.Start();
            return s;
        }
    }

    public IReadOnlyList<ClientInfo> GetClients()
    {
        var connected = _server?.ConnectedPids ?? [];
        var supported = MadiumInstalls.SupportedVersion();
        var result = new List<ClientInfo>();
        foreach (var p in RobloxProcesses())
        {
            var attached = connected.Contains((uint)p.Pid);
            var parts = new List<string> { attached ? "Attached" : p.Patched ? "Patched, not attached" : "Not patched" };
            try { using var pr = Process.GetProcessById(p.Pid); parts.Add($"{pr.WorkingSet64 / 1048576} MB"); parts.Add(Uptime(DateTime.Now - pr.StartTime)); } catch { }
            var tip = attached ? "Connected to Madium's pipe."
                : p.Patched ? "This Roblox is patched but Madium.dll hasn't connected. Press Attach."
                : "This Roblox wasn't patched by Madium, so Madium.dll can't load in it." + (supported is null ? "" : $" Use the Roblox version dialog to open {supported}.");
            result.Add(new ClientInfo(p.Pid, "Roblox", string.Join(" · ", parts), attached, tip));
        }
        return result;
    }

    private static string Uptime(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes:00} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" : "just now";

    // ---------- attach ----------

    public async Task<IReadOnlyList<LogLine>> AttachAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        var lines = new List<LogLine>();
        void Add(LogLevel l, string t) => lines.Add(new LogLine(DateTime.Now, l, t));
        try
        {
            var s = EnsureServer();
            if (!s.Running) { _status = "Madium · error"; Add(LogLevel.Error, s.LastError ?? "Couldn't create Madium's pipe."); return lines; }
            if (IsAttached) { _status = "Madium · attached"; Add(LogLevel.Success, "Attached to Roblox."); return lines; }

            var procs = RobloxProcesses();
            var supported = MadiumInstalls.SupportedVersion();
            if (procs.Count == 0)
            {
                _status = "Madium · Roblox closed";
                Add(LogLevel.Warning, "Roblox isn't open. Open the Madium-patched Roblox" + (supported is null ? "" : $" ({supported})") + ", then attach.");
                return lines;
            }
            if (!procs.Any(p => p.Patched))
            {
                // nenhum dos Roblox abertos tem o patch: esperar não adianta, o Madium.dll nunca vai conectar
                var open = string.Join(", ", procs.Select(p => p.Version ?? "unknown version").Distinct());
                _status = "Madium · Roblox isn't patched";
                Add(LogLevel.Error, $"The open Roblox ({open}) isn't the one Madium patched" + (supported is null ? "." : $". Madium needs {supported}."));
                Add(LogLevel.Info, MadiumInstalls.FindInstall(supported ?? "") is not null
                    ? "That version is already on this PC: use the Roblox version dialog to restart Roblox on it."
                    : "Use the Roblox version dialog: Lazuli downloads Roblox and applies Madium's patch for you (nothing in your installed Roblox is changed).");
                return lines;
            }

            if (MadiumExeRunning())
                Add(LogLevel.Warning, "The Madium app is open and also listens on the same pipe: close it if the attach doesn't work.");
            _ = CheckPatchUpdateAsync(procs.Where(p => p.Patched).Select(p => RobloxDirOf(p.Pid)).Where(d => d is not null).Select(d => d!));

            _status = "Madium · attaching…";
            var waited = 0;
            while (!IsAttached && waited < ConnectWaitMs)
            {
                await Task.Delay(250, ct); waited += 250;
                if (!RobloxProcesses().Any(p => p.Patched)) break; // o Roblox patchado fechou
            }
            if (IsAttached) { _status = "Madium · attached"; Add(LogLevel.Success, "Attached to Roblox."); }
            else if (!RobloxProcesses().Any(p => p.Patched)) { _status = "Madium · Roblox closed"; Add(LogLevel.Warning, "The patched Roblox closed before it attached."); }
            else
            {
                _status = "Madium · didn't connect";
                Add(LogLevel.Error, $"The patched Roblox is open, but Madium.dll didn't connect within {ConnectWaitMs / 1000} s. "
                    + "Close the Madium app if it's open, then press Attach again; if it still fails, restart Roblox from the patched version.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _status = "Madium · attach cancelled"; throw; }
        catch (Exception ex) { _status = "Madium · error"; Add(LogLevel.Error, ex.Message); }
        finally { _gate.Release(); }
        return lines;
    }

    public void Detach()
    {
        lock (_serverLock) { var old = _server; _server = null; old?.Dispose(); }
        _status = "Madium · not attached";
    }

    // ---------- executar ----------

    public Task<IReadOnlyList<LogLine>> RunAsync(string source, CancellationToken ct = default) => RunOnAsync(source, null, ct);

    public async Task<IReadOnlyList<LogLine>> RunOnAsync(string source, IReadOnlyCollection<int>? pids, CancellationToken ct = default)
    {
        try
        {
            var server = _server;
            if (server is null || !IsAttached)
                return [new(DateTime.Now, LogLevel.Error, "Not attached. Press Attach first.")];
            // o protocolo limita cada quadro a 4 MB; um script maior seria recusado pelo Madium.dll sem explicação
            if (System.Text.Encoding.UTF8.GetByteCount(source) > MaxScriptBytes)
                return [new(DateTime.Now, LogLevel.Error, $"The script is too large for Madium ({MaxScriptBytes / 1_000_000} MB max).")];
            var sent = await server.ExecuteAsync(source, pids, ct);
            if (sent.Count == 0)
                return [new(DateTime.Now, LogLevel.Error, pids is { Count: > 0 } ? "None of the selected clients is attached." : "No client is attached.")];
            return [new(DateTime.Now, LogLevel.Success, sent.Count == 1 ? $"Script sent to PID {sent[0]}." : $"Script sent to {sent.Count} clients.")];
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _status = "Madium · error"; return [new(DateTime.Now, LogLevel.Error, ex.Message)]; }
    }

    /// <summary>Encerra processos do Roblox. Só aceita processos chamados RobloxPlayerBeta (nunca outro programa).</summary>
    public Task<IReadOnlyList<LogLine>> KillAsync(IReadOnlyCollection<int>? pids, CancellationToken ct = default) => Task.Run<IReadOnlyList<LogLine>>(() =>
    {
        var lines = new List<LogLine>();
        void Add(LogLevel l, string t) => lines.Add(new LogLine(DateTime.Now, l, t));
        var targets = pids is null
            ? Process.GetProcessesByName(MadiumPipeServer.TargetProcess).Select(p => { var id = p.Id; p.Dispose(); return id; }).ToList()
            : pids.Distinct().ToList();
        if (targets.Count == 0) { Add(LogLevel.Info, "Roblox is already closed."); return lines; }
        foreach (var pid in targets)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.ProcessName.Equals(MadiumPipeServer.TargetProcess, StringComparison.OrdinalIgnoreCase)) { Add(LogLevel.Warning, $"PID {pid} isn't Roblox; skipped."); continue; }
                p.Kill(true); p.WaitForExit(3000); Add(LogLevel.Info, $"PID {pid} closed.");
            }
            catch (ArgumentException) { Add(LogLevel.Info, $"PID {pid} had already closed."); }
            catch (Exception ex) { Add(LogLevel.Error, $"Couldn't close PID {pid}: {ex.Message}"); }
        }
        return lines;
    }, ct);
}
