using System.Reflection;
using Lazuli.Contracts;
using Lazuli.QuorumTest;

static class QuorumTests
{
    static QuorumSession Session(object? api, bool running = true)
    {
        var session = new QuorumSession(new BackendContext(Path.GetTempPath(), Path.GetTempPath(), new Version(1, 0)), () => running);
        if (api is null) return session;
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(QuorumSession).GetField("_api", flags)!.SetValue(session, api);
        typeof(QuorumSession).GetField("_apiType", flags)!.SetValue(session, api.GetType());
        typeof(QuorumSession).GetField("_attached", flags)!.SetValue(session, true);
        return session;
    }

    static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }

    internal static async Task SelectedClientsAsync()
    {
        var api = new FakeApi();
        var session = Session(api);
        var logs = await session.RunOnAsync("test", [12, 34, 12]);
        Require(api.Pids.SequenceEqual(new[] { 12, 34 }) && api.AllCalls == 0, "Selected clients were ignored or duplicated");
        Require(logs.Count(l => l.Level == LogLevel.Success) == 2, "Submission results weren't reported per PID");
        await session.RunAsync("all");
        Require(api.AllCalls == 1, "All-client execution didn't use its own overload");
        api.Result = false;
        logs = await session.RunOnAsync("fail", [12]);
        Require(logs.Any(l => l.Level == LogLevel.Error) && logs.All(l => l.Level != LogLevel.Success), "False API result reported success");
        var before = api.Pids.Count;
        await session.RunOnAsync("invalid", []);
        await session.RunOnAsync("invalid", [0]);
        Require(api.Pids.Count == before && api.AllCalls == 1, "Invalid selection executed a script");
    }

    internal static async Task MissingOverloadAsync()
    {
        var api = new AllOnlyApi();
        var logs = await Session(api).RunOnAsync("test", [12]);
        Require(api.Calls == 0 && logs.Any(l => l.Level == LogLevel.Error), "Missing PID overload fell back to every client");
    }

    internal static async Task NoClientsAndDetachAsync()
    {
        var session = Session(null, running: false);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var logs = await session.AttachAsync();
        Require(timer.Elapsed < TimeSpan.FromSeconds(1) && logs.Any(l => l.Text.Contains("No Roblox clients")), "No-client attach didn't stop immediately");
        var api = new FakeApi();
        session = Session(api);
        session.Detach();
        Require(!session.IsAttached && api.KillCalls == 0, "Detach terminated the game");
        logs = await session.RunAsync("not attached");
        Require(api.AllCalls == 0 && logs.Any(l => l.Level == LogLevel.Warning), "Detached session submitted a script");
    }

    internal static async Task PendingCancellationAsync()
    {
        var api = new FakeApi { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var session = Session(api);
        using var cancellation = new CancellationTokenSource();
        var first = session.RunOnAsync("pending", [12], cancellation.Token);
        await api.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        try { await first; throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
        var logs = await session.RunOnAsync("retry", [34]);
        Require(logs.Any(l => l.Text.Contains("still pending")) && api.Pids.SequenceEqual(new[] { 12 }), "Cancelled pending API call overlapped with a retry");
        api.Pending.SetResult(true);
    }

    public sealed class FakeApi
    {
        public readonly List<int> Pids = [];
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool>? Pending;
        public int AllCalls, KillCalls;
        public bool Result = true;
        public Task<bool> ExecuteScript(int pid, string source)
        {
            Pids.Add(pid); Started.TrySetResult(); return Pending?.Task ?? Task.FromResult(Result);
        }
        public Task ExecuteScript(string source) { AllCalls++; return Task.CompletedTask; }
        public void KillRoblox() => KillCalls++;
    }

    public sealed class AllOnlyApi
    {
        public int Calls;
        public Task ExecuteScript(string source) { Calls++; return Task.CompletedTask; }
    }
}
