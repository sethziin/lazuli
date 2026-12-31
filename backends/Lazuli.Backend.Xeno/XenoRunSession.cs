using System.Diagnostics;
using Lazuli.Contracts;

namespace Lazuli.XenoBackend;

/// <summary>
/// Liga a UI (Attach / Executar / gerenciar clientes) ao Xeno.dll oficial. Precisa de administrador e x64.
/// O Xeno.dll é de terceiros e não vem no Lazuli: <see cref="XenoLocator"/> acha o pacote oficial que o usuário baixou, confere os hashes e guarda uma cópia conferida em
/// <paramref name="dataDirectory"/>. A DLL só é carregada no primeiro Attach. Todas as chamadas ao Xeno passam por um lock: a UI consulta a lista de clientes enquanto um Attach/Execute roda.
/// </summary>
public sealed class XenoRunSession(string backendDirectory, string dataDirectory) : IRunSession
{
    private const string RobloxProcess = "RobloxPlayerBeta";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _xeno = new();
    private volatile bool _started;
    private volatile bool _detached; // solto só no Lazuli: o Xeno continua carregado até o Roblox fechar
    private volatile string _status = "Xeno · not attached";
    private string _loadedVersion = "";
    private int _updateChecked; // 0/1: avisa de versão nova uma vez por execução

    public string StatusText => _status;
    public event Action<LogLine>? LogReceived;

    private void Emit(LogLevel l, string t) => LogReceived?.Invoke(new LogLine(DateTime.Now, l, t));

    public bool IsAttached
    {
        get { try { return _started && !_detached && IsTargetRunning && AttachedClients().Count > 0; } catch { return false; } }
    }

    /// <summary>true se existe algum RobloxPlayerBeta aberto.</summary>
    public bool IsTargetRunning
    {
        get
        {
            try
            {
                var ps = Process.GetProcessesByName(RobloxProcess);
                foreach (var p in ps) p.Dispose();
                return ps.Length > 0;
            }
            catch { return false; }
        }
    }

    // ---------- versão do Roblox (lista oficial do Xeno) ----------

    private (DateTime At, IReadOnlyList<string> List)? _supportedCache;

    private async Task<IReadOnlyList<string>> SupportedRobloxAsync(CancellationToken ct)
    {
        if (_supportedCache is { } c && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(10)) return c.List;
        var list = await XenoUpdates.SupportedRobloxAsync(ct);
        if (list.Count > 0) _supportedCache = (DateTime.UtcNow, list); // não guarda falha: a próxima consulta tenta de novo
        return list.Count > 0 ? list : _supportedCache?.List ?? list;
    }

    /// <summary>A versão mais nova que o Xeno suporta (a última da lista oficial). O Roblox oficial serve: o Xeno injeta em runtime.</summary>
    public async Task<string?> GetSupportedTargetVersionAsync(CancellationToken ct = default)
    {
        var list = await SupportedRobloxAsync(ct);
        return list.Count > 0 ? list[^1] : null;
    }

    // ---------- clientes ----------

    private List<Client> XenoClients()
    {
        if (!_started) return [];
        lock (_xeno) { try { return Xeno.Clients(); } catch { return []; } }
    }

    private List<Client> AttachedClients() => XenoClients().Where(c => c.State != 0).ToList();

    public IReadOnlyList<ClientInfo> GetClients()
    {
        var result = new List<ClientInfo>();
        Process[] ps;
        try { ps = Process.GetProcessesByName(RobloxProcess); } catch { return result; }
        var xc = XenoClients();
        foreach (var p in ps.OrderBy(p => p.Id))
        {
            using (p)
            {
                var x = xc.FirstOrDefault(c => c.Id == p.Id);
                var attached = !_detached && x is not null && x.State != 0;
                var parts = new List<string> { attached ? "Attached" : "Not attached" };
                try { parts.Add($"{p.WorkingSet64 / 1048576} MB"); } catch { }
                try { parts.Add(Uptime(DateTime.Now - p.StartTime)); } catch { }
                var title = x is { Name.Length: > 0 } ? x.Name : "Roblox";
                var tip = x is null
                    ? "Xeno doesn't list this process yet."
                    : $"Xeno state: {x.State} · version {x.Version}";
                result.Add(new ClientInfo(p.Id, title, string.Join(" · ", parts), attached, tip));
            }
        }
        return result;
    }

    private static string Uptime(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes:00} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" : "just now";

    // ---------- attach ----------

    public async Task<IReadOnlyList<LogLine>> AttachAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        var hadAttached = IsAttached;
        var lines = new List<LogLine>();
        void Add(LogLevel l, string t) => lines.Add(new LogLine(DateTime.Now, l, t));
        try
        {
            if (!IsTargetRunning)
            {
                _status = "Xeno · Roblox closed";
                Add(LogLevel.Warning, "Roblox isn't open. Open the game and try again.");
                return lines;
            }
            if (!_started)
            {
                _status = "Xeno · looking for Xeno…";
                var found = await Task.Run(() => XenoLocator.Resolve(backendDirectory, dataDirectory), ct);
                if (found.DllPath is null)
                {
                    _status = "Xeno · not installed";
                    Add(LogLevel.Error, found.Message);
                    return lines;
                }
                if (found.Message.Length > 0) Add(LogLevel.Info, found.Message);
                lock (_xeno)
                {
                    _loadedVersion = Xeno.Load(found.DllPath); // recusa qualquer hash que não seja uma versão conferida
                    Xeno.Init();
                    _started = true;
                    Add(LogLevel.Info, $"Xeno {Xeno.GetVersion()} started.");
                }
                _ = CheckForNewXenoAsync();
            }

            await WarnIfRobloxUnsupportedAsync(Add, ct);

            _status = "Xeno · attaching…";
            _detached = false;
            // Attach é uma chamada nativa síncrona e pode demorar. Mantê-la fora do thread da UI
            // evita que uma espera do Xeno faça o Windows declarar o Lazuli como sem resposta.
            await Task.Run(() => { lock (_xeno) Xeno.AttachAll(); }, ct);
            for (var i = 0; i < 60 && !IsAttached; i++) await Task.Delay(500, ct); // o anexo termina em segundo plano

            if (IsAttached)
            {
                _status = "Xeno · attached";
                Add(LogLevel.Success, "Attached to Roblox.");
            }
            else
            {
                _status = "Xeno · attach failed";
                Add(LogLevel.Error, "Timed out: no Roblox attached. Open a game (and run this app as administrator).");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // o pedido já enviado pode terminar sozinho no Roblox; sem isto ele apareceria anexado depois de cancelado
            _detached = !hadAttached;
            _status = hadAttached ? "Xeno · attached" : "Xeno · attach cancelled";
            throw;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            _status = "Xeno · couldn't load";
            Add(LogLevel.Error, "Windows couldn't load Xeno.dll (the Visual C++ 2015-2022 x64 runtime is missing, or the antivirus blocked the file). Install the Microsoft Visual C++ Redistributable x64 and allow the Lazuli folder in your antivirus.");
        }
        catch (Exception ex)
        {
            _status = "Xeno · error";
            Add(LogLevel.Error, ex.Message);
        }
        finally { _gate.Release(); }
        return lines;
    }

    /// <summary>Se o Roblox aberto não está na lista oficial de versões suportadas, avisa (o Xeno pode falhar ao anexar). Sem rede, não avisa.</summary>
    private async Task WarnIfRobloxUnsupportedAsync(Action<LogLevel, string> add, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            var list = await SupportedRobloxAsync(cts.Token);
            if (list.Count == 0) return;
            foreach (var p in Process.GetProcessesByName(RobloxProcess))
                using (p)
                {
                    string? v = null;
                    try { v = Path.GetFileName(Path.GetDirectoryName(p.MainModule?.FileName)); } catch { }
                    if (v is not null && v.StartsWith("version-", StringComparison.OrdinalIgnoreCase) && !list.Contains(v.ToLowerInvariant()))
                    {
                        // a lista oficial costuma ficar atrás do Roblox (visto ao vivo: anexou normalmente numa versão fora dela), então é só informação
                        add(LogLevel.Info, $"The open Roblox ({v}) isn't in Xeno's supported list yet (newest listed: {list[^1]}); trying anyway. If the attach fails, use the Roblox version dialog.");
                        return;
                    }
                }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch { /* aviso opcional */ }
    }

    /// <summary>Compara o Xeno carregado com a versão oficial mais nova e avisa uma vez. Silencioso sem rede.</summary>
    private async Task CheckForNewXenoAsync()
    {
        if (Interlocked.Exchange(ref _updateChecked, 1) == 1) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var latest = await XenoUpdates.LatestVersionAsync(cts.Token);
            if (latest is null || _loadedVersion.Length == 0 || !XenoUpdates.IsNewer(latest, _loadedVersion)) return;
            var known = Xeno.KnownDllHashes.Values.Any(v => v == latest);
            Emit(LogLevel.Warning, known
                ? $"Xeno {latest} is out and Lazuli supports it: download it from xeno.now and press Attach again to use it."
                : $"Xeno {latest} is out. Lazuli still uses {_loadedVersion} until the new version is checked; update Lazuli (Settings > Check for updates).");
        }
        catch { /* sem rede: sem aviso */ }
    }

    public void Detach()
    {
        _detached = true;
        _status = "Xeno · not attached (the injection stays until Roblox closes)";
    }

    // ---------- executar ----------

    public Task<IReadOnlyList<LogLine>> RunAsync(string source, CancellationToken ct = default) => RunOnAsync(source, null, ct);

    public async Task<IReadOnlyList<LogLine>> RunOnAsync(string source, IReadOnlyCollection<int>? pids, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var attached = _detached ? [] : AttachedClients().Select(c => c.Id).ToArray();
            var targets = pids is null ? attached : attached.Where(pids.Contains).ToArray();
            if (targets.Length == 0)
            {
                _status = "Xeno · not attached";
                return [new(DateTime.Now, LogLevel.Error,
                    pids is { Count: > 0 } ? "None of the selected clients is attached." : "Not attached. Press Attach first.")];
            }
            await Task.Run(() => { lock (_xeno) Xeno.Run(source, targets); }, ct);
            return [new(DateTime.Now, LogLevel.Success, targets.Length == 1 ? $"Script sent to PID {targets[0]}." : $"Script sent to {targets.Length} clients.")];
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _status = "Xeno · error";
            return [new(DateTime.Now, LogLevel.Error, ex.Message)];
        }
        finally { _gate.Release(); }
    }

    // ---------- encerrar ----------

    /// <summary>Encerra processos do Roblox. Só aceita processos chamados RobloxPlayerBeta (nunca outro programa).</summary>
    public Task<IReadOnlyList<LogLine>> KillAsync(IReadOnlyCollection<int>? pids, CancellationToken ct = default) => Task.Run<IReadOnlyList<LogLine>>(() =>
    {
        var lines = new List<LogLine>();
        void Add(LogLevel l, string t) => lines.Add(new LogLine(DateTime.Now, l, t));

        var targets = pids is null
            ? Process.GetProcessesByName(RobloxProcess).Select(p => { var id = p.Id; p.Dispose(); return id; }).ToList()
            : pids.Distinct().ToList();
        if (targets.Count == 0) { Add(LogLevel.Info, "Roblox is already closed."); return lines; }

        var killed = 0;
        foreach (var pid in targets)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.ProcessName.Equals(RobloxProcess, StringComparison.OrdinalIgnoreCase))
                {
                    Add(LogLevel.Warning, $"PID {pid} isn't Roblox; skipped.");
                    continue;
                }
                p.Kill(true);
                p.WaitForExit(3000);
                killed++;
                Add(LogLevel.Info, $"PID {pid} closed.");
            }
            catch (ArgumentException) { Add(LogLevel.Info, $"PID {pid} had already closed."); }
            catch (Exception ex) { Add(LogLevel.Error, $"Couldn't close PID {pid}: {ex.Message}"); }
        }
        if (killed > 0) _status = "Xeno · Roblox closed";
        if (killed > 1) Add(LogLevel.Success, $"{killed} Roblox processes closed.");
        return lines;
    }, ct);
}
