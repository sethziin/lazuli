using System.ComponentModel;
using System.Diagnostics;
using Lazuli.Contracts;

namespace Lazuli.UI.Services;

internal sealed record RobloxKillResult(int Closed, int Failed, int Skipped, IReadOnlyList<LogLine> Lines);

internal static class RobloxProcesses
{
    private const string ProcessName = "RobloxPlayerBeta";
    internal static bool IsRunning
    {
        get
        {
            var processes = Process.GetProcessesByName(ProcessName);
            try { return processes.Length > 0; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }

    internal static Task<RobloxKillResult> KillAsync(IReadOnlyCollection<int>? pids, CancellationToken ct = default)
    {
        var requested = pids?.Distinct().ToArray();
        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var targets = requested;
            if (targets is null)
            {
                var processes = Process.GetProcessesByName(ProcessName);
                try { targets = processes.Select(p => p.Id).ToArray(); }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            var results = await Task.WhenAll(targets.Select(pid => KillOneAsync(pid, ct))).ConfigureAwait(false);
            var lines = results.Select(r => r.Line).ToList();
            if (targets.Length == 0) lines.Add(new(DateTime.Now, LogLevel.Info, "Roblox is already closed."));
            return new RobloxKillResult(results.Count(r => r.Closed), results.Count(r => r.Failed),
                results.Count(r => r.Skipped), lines);
        }, ct);
    }

    private static async Task<(bool Closed, bool Failed, bool Skipped, LogLine Line)> KillOneAsync(int pid, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (pid <= 0)
                return (false, false, true, new(DateTime.Now, LogLevel.Warning, $"Invalid PID {pid}; skipped."));
            using var process = Process.GetProcessById(pid);
            if (!process.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase))
                return (false, false, true, new(DateTime.Now, LogLevel.Warning, $"PID {pid} isn't Roblox; skipped."));
            if (process.HasExited)
                return (false, false, false, new(DateTime.Now, LogLevel.Info, $"PID {pid} had already closed."));
            ct.ThrowIfCancellationRequested();
            // Do not terminate children whose identity has not been checked.
            process.Kill();
            using var exitTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            exitTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, true, false, new(DateTime.Now, LogLevel.Error, $"PID {pid}: exit was not confirmed within 3 seconds."));
            }
            return (true, false, false, new(DateTime.Now, LogLevel.Success, $"PID {pid} closed."));
        }
        catch (OperationCanceledException) { throw; }
        catch (ArgumentException)
        {
            return (false, false, false, new(DateTime.Now, LogLevel.Info, $"PID {pid} had already closed."));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return (false, true, false, new(DateTime.Now, LogLevel.Error, $"Couldn't close PID {pid}: {ex.Message}"));
        }
    }
}
