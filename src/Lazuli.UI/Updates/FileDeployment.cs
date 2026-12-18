using System.Security.Cryptography;
using System.Text.Json;
using Lazuli.UI.Services;

namespace Lazuli.UI.Updates;

/// <summary>Durable, idempotent rollback of the app's own staged files.</summary>
internal static class FileDeployment
{
    internal const string RecoveryMarker = ".update-recovery-required";
    internal sealed record RecoveryEntry(string Target, string? Backup, string? OriginalHash, string NewHash);

    public static void Apply(string stage, string destination, string executable)
    {
        destination = Path.GetFullPath(destination);
        SafePaths.EnsureNoLinks(stage, destination);
        SafePaths.EnsureNoLinks(destination, destination);
        Directory.CreateDirectory(destination);
        using var deploymentLock = AcquireLock(destination);
        if (File.Exists(Path.Combine(destination, RecoveryMarker)))
            throw new UpdateException("An earlier installation needs recovery. Restart Lazuli to retry the repair; backups were preserved.");
        var files = SafePaths.FilesWithoutLinks(stage)
            .OrderBy(f => Path.GetRelativePath(stage, f).Equals(executable, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!File.Exists(Path.Combine(stage, executable))) throw new UpdateException("The package doesn't contain the app executable.");
        var plan = new List<RecoveryEntry>();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(stage, file);
            var target = Path.Combine(destination, relative);
            SafePaths.EnsureNoLinks(target, destination);
            var original = File.Exists(target) ? Hash(target) : null;
            plan.Add(new(relative, original is null ? null : relative + $".{Guid.NewGuid():N}.old", original, Hash(file)));
        }
        var recoveryJson = JsonSerializer.Serialize(plan);
        if (System.Text.Encoding.UTF8.GetByteCount(recoveryJson) > 4 * 1024 * 1024)
            throw new UpdateException("This installation contains too many long paths to recover safely.");
        AtomicFile.WriteText(Path.Combine(destination, RecoveryMarker), recoveryJson, keepBackup: false);
        try
        {
            for (var i = 0; i < files.Length; i++)
            {
                var entry = plan[i]; var target = Path.Combine(destination, entry.Target);
                SafePaths.EnsureNoLinks(target, destination);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (entry.Backup is not null) File.Move(target, Path.Combine(destination, entry.Backup));
                File.Move(files[i], target);
            }
            File.Delete(Path.Combine(destination, RecoveryMarker));
        }
        catch (Exception failure)
        {
            if (RecoverCore(destination, out var error))
                throw new UpdateException("Installation failed. Previous files were restored.", failure);
            throw new UpdateException("Installation failed and couldn't be fully restored. Restart Lazuli to retry recovery. " + error,
                failure);
        }
    }

    internal static bool TryRecover(string destination, out string? error)
    {
        error = null;
        if (!File.Exists(Path.Combine(destination, RecoveryMarker))) return true;
        try
        {
            SafePaths.EnsureNoLinks(destination, destination);
            using var deploymentLock = AcquireLock(destination);
            return RecoverCore(destination, out error);
        }
        catch (Exception ex) { error = ex.Message; CrashLog.Write("installation recovery", ex); return false; }
    }

    private static FileStream AcquireLock(string destination)
    {
        var path = Path.Combine(destination, ".deployment.lock");
        SafePaths.EnsureNoLinks(path, destination);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool RecoverCore(string destination, out string? error)
    {
        error = null;
        var marker = Path.Combine(destination, RecoveryMarker);
        if (!File.Exists(marker)) return true;
        try
        {
            SafePaths.EnsureNoLinks(marker, destination);
            var entries = JsonSerializer.Deserialize<List<RecoveryEntry>>(AtomicFile.ReadText(marker, 4 * 1024 * 1024));
            if (entries is null || entries.Count == 0) throw new InvalidDataException("The recovery record is invalid. Keep the backups for manual recovery.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (entry is null || !Backends.BackendManifest.IsSafeRelativePath(entry.Target) || !seen.Add(entry.Target)
                    || !ValidHash(entry.NewHash) || entry.OriginalHash is not null && !ValidHash(entry.OriginalHash))
                    throw new InvalidDataException("Invalid recovery entry.");
                var target = Path.Combine(destination, entry.Target);
                SafePaths.EnsureNoLinks(target, destination);
                var actual = File.Exists(target) ? Hash(target) : null;
                if (actual is not null && actual != entry.NewHash && actual != entry.OriginalHash)
                    throw new IOException($"{entry.Target} changed after the interrupted installation. It was preserved.");
                if (entry.Backup is not null)
                {
                    if (!Backends.BackendManifest.IsSafeRelativePath(entry.Backup) || !entry.Backup.StartsWith(entry.Target + ".", StringComparison.OrdinalIgnoreCase)
                        || !entry.Backup.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
                        || !Guid.TryParseExact(entry.Backup[(entry.Target.Length + 1)..^4], "N", out _)
                        || entry.OriginalHash is null) throw new InvalidDataException("Invalid backup path.");
                    var backup = Path.Combine(destination, entry.Backup);
                    SafePaths.EnsureNoLinks(backup, destination);
                    if (File.Exists(backup))
                    {
                        if (Hash(backup) != entry.OriginalHash) throw new IOException($"The backup for {entry.Target} doesn't match its recovery record.");
                    }
                    else if (actual != entry.OriginalHash) throw new IOException($"The backup for {entry.Target} is missing.");
                }
                else if (entry.OriginalHash is not null) throw new InvalidDataException("Recovery record has no backup for an existing file.");
            }
            // Validate everything before changing anything. Repeating this loop after interruption is safe.
            foreach (var entry in entries.AsEnumerable().Reverse())
            {
                var target = Path.Combine(destination, entry.Target);
                if (entry.Backup is { } relative && File.Exists(Path.Combine(destination, relative)))
                    File.Move(Path.Combine(destination, relative), target, overwrite: true);
                else if (entry.OriginalHash is null && File.Exists(target)) File.Delete(target);
            }
            File.Delete(marker);
            return true;
        }
        catch (Exception ex) { error = ex.Message; CrashLog.Write("installation recovery", ex); return false; }
    }

    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
