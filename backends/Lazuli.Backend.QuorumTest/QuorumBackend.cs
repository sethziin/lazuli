using Lazuli.Contracts;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Linq.Expressions;
using System.Runtime.Loader;
using System.Runtime.InteropServices;

namespace Lazuli.QuorumTest;

public sealed class QuorumFactory : IBackendFactory
{
    public int ContractVersion => ContractInfo.Version;

    public BackendInfo Info { get; } = new(
        "quorum-test",
        "Quorum API (multi-base)",
        "1.0",
        "Roblox",
        false,
        BackendCapabilities.ListClients | BackendCapabilities.PerClientRun);

    public IRunSession Create(BackendContext context) => new QuorumSession(context);
}

internal sealed class QuorumSession : IRunSession
{
    private readonly object _gate = new();
    private readonly BackendContext _context;
    private readonly Func<bool> _targetRunning;
    private object? _api;
    private Type? _apiType;
    private bool _attached;
    private EventInfo? _logEvent;
    private object? _logger;
    private Delegate? _logHandler;
    private int _attachInProgress;
    private Task? _pendingApi;
    private Task? _pendingExecution;
    private readonly SemaphoreSlim _executionGate = new(1, 1);

    private static bool _resolverHooked;
    private static Type? _cachedType;

    internal static readonly IReadOnlyDictionary<string, string> BaseCodes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SupQ"] = "S",
            ["Xeno"] = "X",
            ["Velocity"] = "V",
            ["WeAreDevs"] = "WRD",
            ["WutWare"] = "WW",
            ["Tricore"] = "TC",
            ["Rosemary"] = "R",
        };

    internal static string SelectedBase { get; set; } = LoadSelectedBase();

    private static string LoadSelectedBase()
    {
        try
        {
            var f = Path.Combine(AppContext.BaseDirectory, "quorum-base.txt");
            if (File.Exists(f))
            {
                var v = File.ReadAllText(f).Trim();
                if (BaseCodes.ContainsKey(v)) return v;
            }
        }
        catch { }
        return "Xeno";
    }

    public QuorumSession(BackendContext context) : this(context, RobloxIsRunning) { }

    internal QuorumSession(BackendContext context, Func<bool> targetRunning)
    {
        _context = context;
        _targetRunning = targetRunning;
    }

    public string StatusText => IsAttached ? $"Quorum attached ({SelectedBase})" : $"Quorum ready ({SelectedBase})";
    public bool IsAttached { get { lock (_gate) return _attached; } }
    public bool IsTargetRunning => _targetRunning();

    private static bool RobloxIsRunning()
    {
            var processes = Process.GetProcessesByName("RobloxPlayerBeta");
            try { return processes.Any(p => !p.HasExited); }
            finally { foreach (var process in processes) process.Dispose(); }
    }
    public event Action<LogLine>? LogReceived;

    public async Task<IReadOnlyList<LogLine>> AttachAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var logs = new List<LogLine>();
        var total = Stopwatch.StartNew();
        if (Interlocked.CompareExchange(ref _attachInProgress, 1, 0) != 0)
            return new[] { Line(LogLevel.Warning, "An attach attempt is already running.") };
        lock (_gate) _attached = false;
        try
        {
            if (_pendingApi is { IsCompleted: false })
                return new[] { Line(LogLevel.Warning, "The previous API call is still pending; wait before retrying.") };
            RequireTarget();
            var sw = Stopwatch.StartNew();
            object? existingApi;
            Type? existingType;
            lock (_gate) { existingApi = _api; existingType = _apiType; }
            var (type, api) = existingApi is not null && existingType is not null
                ? (existingType, existingApi)
                : await Task.Run(EnsureApi, ct).ConfigureAwait(false);
            lock (_gate) { _api = api; _apiType = type; }
            EnableOutput(type, api, logs);
            logs.Add(Line(LogLevel.Info, $"[stage] load/init: {sw.ElapsedMilliseconds} ms"));

            sw.Restart();
            SetSetting(type, api, "UseAutoUpdate", true);
            SetSetting(type, api, "AutoUpdateLogs", true);
            // The host distributes this DLL with a manifest; in-place replacement invalidates it.
            SetSetting(type, api, "UseAPIAutoUpdate", false);
            SetSetting(type, api, "MsgBoxLogs", false);
            SetSetting(type, api, "DisableMissingWarning", false);
            logs.Add(Line(LogLevel.Info,
                $"Quorum assembly: {type.Assembly.Location}; version={type.Assembly.GetName().Version}"));
            foreach (var setting in new[] { "UseAutoUpdate", "UseAPIAutoUpdate", "UseDependencyChecker" })
                logs.Add(Line(LogLevel.Info, $"Quorum setting {setting}={ReadSetting(type, api, setting)}"));

            var setBase = type.GetMethod("SetBase", new[] { typeof(string) })
                ?? throw new MissingMethodException(type.FullName, "SetBase");
            setBase.Invoke(api, new object?[] { SelectedBase });
            logs.Add(Line(LogLevel.Info, $"[stage] setBase({SelectedBase}): {sw.ElapsedMilliseconds} ms"));

            var code = BaseCodes.GetValueOrDefault(SelectedBase, "X");
            var rootBin = Path.Combine(AppContext.BaseDirectory, "Bin", code);
            var bundleBin = Path.Combine(_context.BackendDirectory, "Bin", code);
            var binPath = HasFiles(rootBin) ? rootBin : HasFiles(bundleBin) ? bundleBin : rootBin;
            logs.Add(Line(LogLevel.Info, $"Bin path: {binPath}; hasFiles={HasFiles(binPath)}"));

            // AttachAPI already checks updates when UseAutoUpdate is enabled.
            logs.Add(Line(LogLevel.Info, "Updates handled by AttachAPI (no duplicate manual check)."));

            sw.Restart();
            var attach = type.GetMethod("AttachAPI", new[] { typeof(bool) })
                ?? type.GetMethod("AttachAPI", Type.EmptyTypes)
                ?? throw new MissingMethodException(type.FullName, "AttachAPI");
            var parameters = attach.GetParameters();
            // Keep the injector console hidden; diagnostics are forwarded through Logger.OnLog.
            var args = parameters.Length == 0 ? null : new object?[]
            {
                string.Equals(parameters[0].Name, "noCmd", StringComparison.OrdinalIgnoreCase)
                    ? true
                    : parameters[0].HasDefaultValue ? parameters[0].DefaultValue : true
            };
            logs.Add(Line(LogLevel.Info,
                $"Attach method: {attach}; parameter={parameters.FirstOrDefault()?.Name ?? "<none>"}; arguments={string.Join(", ", args ?? Array.Empty<object?>())}"));
            RequireTarget();
            // A third-party method may block before returning its Task.
            var invocation = Task.Run(async () =>
            {
                var result = attach.Invoke(api, args);
                if (result is Task task) await task.ConfigureAwait(false);
                return result;
            });
            _pendingApi = invocation;
            _ = invocation.ContinueWith(t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await WaitForApiAsync(invocation, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            var attachRes = await invocation.ConfigureAwait(false);
            string attachResult;
            if (attachRes is Task<bool> boolTask)
            {
                var attachSucceeded = await boolTask.WaitAsync(ct).ConfigureAwait(false);
                attachResult = $"Task<bool> result: {attachSucceeded}";
                if (!attachSucceeded)
                    return new[] { Line(LogLevel.Error, "AttachAPI returned false; attachment failed.") };
            }
            else if (attachRes is Task at)
            {
                await at.WaitAsync(ct).ConfigureAwait(false);
                attachResult = "AttachAPI task completed; waiting for IsAttached confirmation";
                if (attach.ReturnType.IsGenericType &&
                    attach.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
                    attachResult += $"; API result={attach.ReturnType.GetProperty("Result")?.GetValue(at) ?? "<null>"}";
            }
            else if (attachRes is bool boolResult)
            {
                attachResult = $"bool result: {boolResult}";
                if (!boolResult)
                    return new[] { Line(LogLevel.Error, "AttachAPI returned false; attachment failed.") };
            }
            else
            {
                attachResult = $"result: {attachRes ?? "null"}";
            }
            logs.Add(Line(LogLevel.Info, attachResult));
            logs.Add(Line(LogLevel.Info, $"[stage] AttachAPI: {sw.ElapsedMilliseconds} ms"));

            sw.Restart();
            var isAttachedMethod = type.GetMethod("IsAttached", Type.EmptyTypes);
            var isAttachedProperty = type.GetProperty("IsAttached", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (isAttachedMethod is null && isAttachedProperty?.GetMethod is null)
                throw new MissingMemberException(type.FullName, "IsAttached method/property");
            bool attached = false;
            var poll = Stopwatch.StartNew();
            var attachTimeout = TimeSpan.FromSeconds(30);
            while (poll.Elapsed < attachTimeout)
            {
                ct.ThrowIfCancellationRequested();
                RequireTarget();
                var ar = isAttachedMethod is not null
                    ? isAttachedMethod.Invoke(api, null)
                    : isAttachedProperty!.GetValue(api);
                if (ar is Task<bool> tb)
                {
                    var remaining = attachTimeout - poll.Elapsed;
                    if (remaining <= TimeSpan.Zero) break;
                    _pendingApi = tb;
                    _ = tb.ContinueWith(t => { _ = t.Exception; },
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    try
                    {
                        await WaitForApiAsync(tb, remaining, ct).ConfigureAwait(false);
                        attached = await tb.ConfigureAwait(false);
                    }
                    catch (TimeoutException) { break; }
                }
                else if (ar is bool b) attached = b;
                else throw new InvalidOperationException(
                    $"IsAttached returned {ar?.GetType().FullName ?? "null"}; expected bool or Task<bool>.");
                if (attached) break;
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            logs.Add(Line(LogLevel.Info, $"[stage] poll IsAttached: {sw.ElapsedMilliseconds} ms (attached={attached})"));
            if (!attached)
                logs.Add(Line(LogLevel.Error,
                    "Attachment was not confirmed within 30 seconds. AttachAPI completion does not indicate attachment success."));

            lock (_gate) { _api = api; _apiType = type; _attached = attached; }

            logs.Add(Line(attached ? LogLevel.Success : LogLevel.Error,
                $"[total] attach: {total.ElapsedMilliseconds} ms; base={SelectedBase}; attached={attached}"));
            return logs;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logs.Add(Line(LogLevel.Error, $"Attach failed: {ex}"));
            return logs;
        }
        finally { Volatile.Write(ref _attachInProgress, 0); }
    }

    private void RequireTarget()
    {
        if (!IsTargetRunning)
            throw new InvalidOperationException("No Roblox clients are running. Attach stopped.");
    }

    private async Task WaitForApiAsync(Task task, TimeSpan timeout, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            RequireTarget();
            var remaining = timeout - timer.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("The API did not respond within the allowed time. Its internal call may still be running.");
            await Task.WhenAny(task, Task.Delay(remaining < TimeSpan.FromMilliseconds(100)
                ? remaining : TimeSpan.FromMilliseconds(100), ct)).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        await task.ConfigureAwait(false);
    }

    public Task<IReadOnlyList<LogLine>> RunAsync(string source, CancellationToken ct = default) =>
        RunOnAsync(source, null, ct);

    public async Task<IReadOnlyList<LogLine>> RunOnAsync(string source, IReadOnlyCollection<int>? pids, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var targets = pids?.Distinct().ToArray();
        if (targets is not null && (targets.Length == 0 || targets.Any(pid => pid <= 0)))
            return new[] { Line(LogLevel.Warning, "No valid clients selected; nothing was submitted.") };
        await _executionGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await SubmitAsync(source, targets, ct).ConfigureAwait(false); }
        finally { _executionGate.Release(); }
    }

    private async Task<IReadOnlyList<LogLine>> SubmitAsync(string source, int[]? targets, CancellationToken ct)
    {
        var logs = new List<LogLine>();
        if (_pendingExecution is { IsCompleted: false })
            return new[] { Line(LogLevel.Warning, "The previous script submission is still pending.") };
        object? api;
        lock (_gate) api = _attached ? _api : null;
        if (api is null)
            return new[] { Line(LogLevel.Warning, "Attach first.") };

        try
        {
            RequireTarget();
            var type = api.GetType();
            var signature = targets is null ? new[] { typeof(string) } : new[] { typeof(int), typeof(string) };
            var exec = type.GetMethod("ExecuteScript", signature) ?? type.GetMethod("Execute", signature)
                ?? throw new MissingMethodException(type.FullName, targets is null ? "ExecuteScript(string)" : "ExecuteScript(int, string)");
            foreach (var target in targets is null ? new int?[] { null } : targets.Select(pid => (int?)pid))
            {
                ct.ThrowIfCancellationRequested();
                RequireTarget();
                var args = target.HasValue ? new object?[] { target.Value, source } : new object?[] { source };
                var invocation = Task.Run(async () =>
                {
                    var result = exec.Invoke(api, args);
                    if (result is Task<bool> boolean) return (object)await boolean.ConfigureAwait(false);
                    if (result is Task task) { await task.ConfigureAwait(false); return null; }
                    return result;
                });
                _pendingExecution = invocation;
                _ = invocation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                await WaitForApiAsync(invocation, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                var result = await invocation.ConfigureAwait(false);
                var label = target.HasValue ? $"PID {target.Value}" : "all attached clients";
                logs.Add(Line(result is false ? LogLevel.Error : LogLevel.Success,
                    result is false ? $"Script submission failed for {label}." : $"Script submitted to {label}."));
            }
            return logs;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logs.Add(Line(LogLevel.Error, $"Run failed: {ex}"));
            return logs;
        }
    }

    public void Detach()
    {
        // Detach is a local disconnect; closing Roblox is a separate user action.
        lock (_gate) _attached = false;
    }

    public IReadOnlyList<ClientInfo> GetClients()
    {
        object? api; Type? type;
        lock (_gate) { api = _api; type = _apiType; }
        var processes = Process.GetProcessesByName("RobloxPlayerBeta");
        try
        {
            var result = processes.Select(p => new ClientInfo(p.Id, "Roblox", "Not attached", false)).ToDictionary(c => c.Pid);
            if (api is null || type is null) return result.Values.ToArray();
            var m = type.GetMethod("GetClientsList", Type.EmptyTypes);
            var list = m?.Invoke(api, null) as IEnumerable;
            if (list != null)
            {
                foreach (var item in list)
                {
                    if (item is null) continue;
                    var t = item.GetType();
                    var idObj = ReadMember(t, item, "id") ?? ReadMember(t, item, "Id");
                    var nameObj = ReadMember(t, item, "name") ?? ReadMember(t, item, "Name");
                    if (!int.TryParse(idObj?.ToString(), out var pid) || !result.ContainsKey(pid)) continue;
                    var name = nameObj?.ToString() ?? "client";
                    result[pid] = new ClientInfo(pid, name, "Attached", true);
                }
            }
            return result.Values.ToArray();
        }
        catch { return Array.Empty<ClientInfo>(); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static object? ReadMember(Type type, object value, string name) =>
        type.GetProperty(name)?.GetValue(value) ?? type.GetField(name)?.GetValue(value);

    internal static IReadOnlyList<string> AvailableBases()
    {
        try
        {
            var (type, api) = EnsureApi();
            var prop = type.GetProperty("AvailableBases")?.GetValue(api) as IEnumerable;
            var bases = prop?.Cast<object?>().Where(x => x != null).Select(x => x!.ToString()!).ToArray();
            return bases is { Length: > 0 } ? bases : BaseCodes.Keys.ToArray();
        }
        catch { return BaseCodes.Keys.ToArray(); }
    }

    private static (Type type, object api) EnsureApi()
    {
        var baseDir = AppContext.BaseDirectory;
        if (!_resolverHooked)
        {
            _resolverHooked = true;
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                var root = Path.Combine(baseDir, name.Name + ".dll");
                var bundle = Path.Combine(baseDir, "backends", "quorum-test", name.Name + ".dll");
                var hit = File.Exists(root) ? root : File.Exists(bundle) ? bundle : null;
                return hit is null ? null : ctx.LoadFromAssemblyPath(hit);
            };
        }

        if (_cachedType == null)
        {
            var dll = Path.Combine(baseDir, "QuorumAPI.dll");
            if (!File.Exists(dll))
                dll = Path.Combine(baseDir, "backends", "quorum-test", "QuorumAPI.dll");
            var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
            NativeLibrary.SetDllImportResolver(asm, ResolveNativeLibrary);
            var type = asm.GetType("QuorumAPI.QuorumModule", false)
                       ?? asm.GetType("QuorumModule", false);
            if (type is null)
            {
                foreach (var t in SafeGetTypes(asm))
                    if (t.Name == "QuorumModule") { type = t; break; }
            }
            _cachedType = type ?? throw new TypeLoadException("QuorumModule not found");
        }

        var api = Activator.CreateInstance(_cachedType)
            ?? throw new InvalidOperationException("QuorumModule ctor failed");
        return (_cachedType, api);
    }

    private static IntPtr ResolveNativeLibrary(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(name))
            return IntPtr.Zero;
        var relative = name.Replace('\\', Path.DirectorySeparatorChar);
        foreach (var root in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(assembly.Location)! })
        {
            var binRoot = Path.GetFullPath(Path.Combine(root, "Bin")) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(root, relative));
            if (!candidate.StartsWith(binRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                continue;
            // Windows must search beside the native module for its transitive imports.
            return NativeLibrary.Load(candidate, assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        }
        return IntPtr.Zero;
    }

    private static IEnumerable<Type> SafeGetTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null)!; }
        catch { return Array.Empty<Type>(); }
    }

    private void EnableOutput(Type type, object api, List<LogLine> logs)
    {
        if (_logHandler is not null) return;
        try
        {
            if (_logHandler is not null) _logEvent?.RemoveEventHandler(_logger, _logHandler);
            _logHandler = null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
            // UseOutput initializes the Logger field; resolve its instance afterwards.
            var useOutput = type.GetMethod("UseOutput", new[] { typeof(bool) })
                ?? throw new MissingMethodException(type.FullName, "UseOutput(bool)");
            useOutput.Invoke(api, new object[] { true });
            _logger = type.GetProperty("Logger", flags)?.GetValue(api)
                ?? type.GetField("Logger", flags)?.GetValue(api);
            var loggerType = _logger?.GetType() ?? type.GetNestedType("Logger", BindingFlags.Public);
            _logEvent = loggerType?.GetEvent("OnLog", flags)
                ?? throw new MissingMemberException(type.FullName, "Logger.OnLog");
            var handlerType = _logEvent.EventHandlerType!;
            var signature = handlerType.GetMethod("Invoke")!;
            var parameters = signature.GetParameters()
                .Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
            if (parameters.Length == 0 || parameters[0].Type != typeof(string) || signature.ReturnType != typeof(void))
                throw new InvalidOperationException("Unexpected Logger.OnLog signature.");
            // The library owns a static logger; avoid retaining discarded sessions.
            var weakSession = new WeakReference<QuorumSession>(this);
            Action<string> forward = message =>
            {
                if (!weakSession.TryGetTarget(out var session)) return;
                var subscribers = session.LogReceived;
                if (subscribers is null) return;
                foreach (Action<LogLine> subscriber in subscribers.GetInvocationList())
                {
                    try { subscriber(Line(LogLevel.Info, $"[Quorum] {message}")); }
                    catch { /* A log consumer must not interrupt the API. */ }
                }
            };
            _logHandler = Expression.Lambda(handlerType,
                Expression.Invoke(Expression.Constant(forward), parameters[0]), parameters).Compile();
            _logEvent.AddEventHandler(_logger, _logHandler);
            logs.Add(Line(LogLevel.Info, "Quorum internal output enabled and connected to Lazuli Output."));
        }
        catch (Exception ex)
        {
            if (_logHandler is not null) _logEvent?.RemoveEventHandler(_logger, _logHandler);
            _logHandler = null;
            logs.Add(Line(LogLevel.Error, $"Quorum output initialization failed: {ex}"));
        }
    }

    private static string ReadSetting(Type t, object api, string name)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var p = t.GetProperty(name, flags);
        if (p != null) return p.GetValue(p.GetMethod?.IsStatic == true ? null : api)?.ToString() ?? "<null>";
        var f = t.GetField(name, flags);
        return f == null ? "<unavailable>" : f.GetValue(f.IsStatic ? null : api)?.ToString() ?? "<null>";
    }

    private static void SetSetting(Type t, object api, string name, object value)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var p = t.GetProperty(name, flags);
        if (p?.CanWrite == true) { p.SetValue(p.SetMethod?.IsStatic == true ? null : api, value); return; }
        var f = t.GetField(name, flags);
        if (f != null && !f.IsInitOnly) f.SetValue(f.IsStatic ? null : api, value);
    }

    private static LogLine Line(LogLevel level, string text) => new(DateTime.Now, level, text);
    private static bool HasFiles(string path) => Directory.Exists(path) && Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any();
}
