using System.Diagnostics;
using System.Text;
using Lazuli.Contracts;
using Lazuli.UI.Mocks;
using Lazuli.UI.Services;
using Lazuli.UI.ViewModels;

internal static class ReliabilityTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static Task StorageIsolationAsync(string root)
    {
        var legacy = Path.Combine(root, "legacy");
        Directory.CreateDirectory(legacy);
        var original = Path.Combine(legacy, "settings.json");
        const string legacySettings = "{\"TabSize\":2}";
        File.WriteAllText(original, legacySettings);

        Require(Storage.LoadSettings().TabSize == 4, "Loading settings implicitly migrated legacy data.");
        Require(Storage.LoadSession().Count == 0, "An isolated test loaded an existing user session.");
        Require(Storage.SaveSettings(new AppSettings()), "Couldn't save isolated settings.");
        Require(Storage.SaveSession([new SavedTab("Main", "temporary draft", true)]), "Couldn't save an isolated session.");
        CrashLog.Write("regression isolation", new IOException("synthetic diagnostic"));

        Require(File.ReadAllText(original) == legacySettings, "Storage access changed the legacy source.");
        Require(File.Exists(Path.Combine(root, "roaming", "settings.json"))
            && File.Exists(Path.Combine(root, "roaming", "session.json")), "Default persistence escaped the temporary roots.");
        Require(CrashLog.FilePath.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && File.Exists(CrashLog.FilePath), "Error logging escaped the temporary root.");
        return Task.CompletedTask;
    }

    public static Task MigrationAsync(string root)
    {
        var source = Path.Combine(root, "legacy");
        var roaming = Path.Combine(root, "roaming");
        var local = Path.Combine(root, "local");
        Directory.CreateDirectory(Path.Combine(source, "Scripts"));
        Directory.CreateDirectory(Path.Combine(source, "cache"));
        Directory.CreateDirectory(roaming);
        File.WriteAllText(Path.Combine(source, "settings.json"), "old settings");
        File.WriteAllText(Path.Combine(roaming, "settings.json"), "current settings");
        File.WriteAllText(Path.Combine(source, "session.json"), "old session");
        File.WriteAllText(Path.Combine(source, "Scripts", "draft.lua"), "draft");
        File.WriteAllText(Path.Combine(source, "cache", "item"), "cached");

        Storage.MigrateLegacyData(source, roaming, local);
        Require(File.ReadAllText(Path.Combine(roaming, "settings.json")) == "current settings"
            && File.ReadAllText(Path.Combine(source, "settings.json")) == "old settings", "Migration overwrote existing data.");
        Require(File.ReadAllText(Path.Combine(roaming, "session.json")) == "old session"
            && File.ReadAllText(Path.Combine(roaming, "Scripts", "draft.lua")) == "draft"
            && File.ReadAllText(Path.Combine(local, "cache", "item")) == "cached", "Explicit migration lost data or chose the wrong root.");
        Storage.MigrateLegacyData(source, roaming, local);
        Require(File.ReadAllText(Path.Combine(roaming, "settings.json")) == "current settings", "Repeating migration changed current data.");
        return Task.CompletedTask;
    }

    public static async Task CleanupAsync(string root)
    {
        var cache = Path.Combine(root, "cache");
        var retained = Path.Combine(root, "retained");
        var retainedCache = Path.Combine(retained, "cache");
        Directory.CreateDirectory(Path.Combine(cache, "nested"));
        Directory.CreateDirectory(retainedCache);
        var first = Path.Combine(cache, "first.tmp");
        File.WriteAllText(first, "one");
        File.SetAttributes(first, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(cache, "nested", "second.tmp"), "two");
        var sentinel = Path.Combine(retainedCache, "keep.txt");
        File.WriteAllText(sentinel, "preserve this file");
        var sentinelAttributes = File.GetAttributes(sentinel);
        await LinkDirectoryAsync(Path.Combine(cache, "linked"), retainedCache);
        var linkedRoot = Path.Combine(root, "linked-root");
        await LinkDirectoryAsync(linkedRoot, retainedCache);
        var linkedParent = Path.Combine(root, "linked-parent");
        await LinkDirectoryAsync(linkedParent, retained);

        var result = Maintenance.ClearAll([cache, linkedRoot, Path.Combine(linkedParent, "cache")]);
        Require(result.Files == 2 && result.Bytes == 6, "Cleanup didn't count only the ordinary cache files.");
        Require(Directory.Exists(cache) && !File.Exists(first) && !Directory.Exists(Path.Combine(cache, "nested")),
            "Cleanup failed to preserve the root or remove ordinary contents.");
        Require(File.ReadAllText(sentinel) == "preserve this file" && File.GetAttributes(sentinel) == sentinelAttributes,
            "Cleanup changed a linked target.");
        Require(Directory.Exists(Path.Combine(cache, "linked")) && Directory.Exists(linkedRoot), "Cleanup removed a directory link.");
    }

    private static async Task LinkDirectoryAsync(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            };
            start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:LAZULI_CLEANUP_TEST_LINK -Target $env:LAZULI_CLEANUP_TEST_TARGET -ErrorAction Stop | Out-Null");
            start.Environment["LAZULI_CLEANUP_TEST_LINK"] = link;
            start.Environment["LAZULI_CLEANUP_TEST_TARGET"] = target;
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { if (!process.HasExited) process.Kill(); throw; }
            Require(process.ExitCode == 0, "Couldn't create a directory link for the cleanup test.");
        }
    }

    private static MainViewModel CreateViewModel() => new(new MockScriptLibrary(), new MockRunSession(),
        new AppSettings { RestoreTabs = false }) { PersistenceEnabled = false };

    public static Task OutputAsync()
    {
        var vm = CreateViewModel();
        try
        {
            vm.ClearConsoleCommand.Execute(null);
            var unicode = string.Concat(Enumerable.Repeat("😀", MainViewModel.MaxLogTextLength));
            vm.Log(LogLevel.Warning, unicode);
            var text = vm.Console.Single().Text;
            Require(text.Length <= MainViewModel.MaxLogTextLength && text.EndsWith("[truncated]"), "Long messages weren't visibly bounded.");
            _ = new UTF8Encoding(false, true).GetBytes(text);

            vm.ClearConsoleCommand.Execute(null);
            vm.ShowWarn = false;
            var count = MainViewModel.MaxLogCharacters / MainViewModel.MaxLogTextLength + 20;
            var body = new string('x', MainViewModel.MaxLogTextLength);
            for (var i = 0; i < count; i++) vm.Log(LogLevel.Warning, $"message {i}: {body}");
            Require(vm.Console.Count == 0, "Hidden warnings became visible.");
            vm.ShowWarn = true;
            Require(vm.Console.Sum(line => line.Text.Length) <= MainViewModel.MaxLogCharacters
                && vm.Console.Count < count && vm.WarnCount == vm.Console.Count, "Hidden history exceeded its text budget or kept stale counters.");
            Require(vm.Console[^1].Text.StartsWith($"message {count - 1}: ", StringComparison.Ordinal), "Pruning removed the latest message.");

            vm.ClearConsoleCommand.Execute(null);
            vm.Log(LogLevel.Error, "after clear");
            Require(vm.Console.Single().Text == "after clear" && vm.WarnCount == 0 && vm.ErrorCount == 1,
                "Clearing Output didn't reset retention accounting.");
        }
        finally { vm.StopBackgroundWork(); }
        return Task.CompletedTask;
    }

    public static Task AutoSaveAsync(string root, string work)
    {
        var vm = CreateViewModel();
        try
        {
            var script = Path.Combine(work, "draft.lua");
            File.WriteAllText(script, "original");
            vm.OpenFromPath(script);
            var tab = vm.SelectedTab!;
            tab.Content = "edited";
            vm.Settings.RestoreTabs = true;
            vm.PersistenceEnabled = true;
            vm.SaveSessionIfChanged();
            var saved = Storage.LoadSession().Single(t => t.FilePath == script);
            Require(saved.Content == "edited" && saved.SavedContent == "original", "Autosave lost the unsaved baseline.");

            Require(vm.WriteTab(tab, script), "Couldn't save the draft.");
            vm.SaveSessionIfChanged();
            var restored = new MainViewModel(new MockScriptLibrary(), new MockRunSession(), new AppSettings()) { PersistenceEnabled = false };
            try
            {
                var reopened = restored.Tabs.Single(t => t.FilePath == script);
                Require(!reopened.IsDirty && reopened.Content == "edited", "SavedContent wasn't persisted after saving the file.");
            }
            finally { restored.StopBackgroundWork(); }

            var session = Path.Combine(root, "roaming", "session.json");
            var marker = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(session, marker);
            vm.SaveSessionIfChanged();
            Require(File.GetLastWriteTimeUtc(session) == marker, "Unchanged sessions were rewritten.");
        }
        finally { vm.StopBackgroundWork(); }
        return Task.CompletedTask;
    }

    public static Task AutoSaveRetryAsync(string root)
    {
        var vm = CreateViewModel();
        try
        {
            vm.Settings.RestoreTabs = true;
            vm.PersistenceEnabled = true;
            vm.SelectedTab!.Content = "before";
            vm.SaveSessionIfChanged();
            var session = Path.Combine(root, "roaming", "session.json");
            using (var locked = new FileStream(session, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                vm.SelectedTab.Content = "retry this draft";
                vm.SaveSessionIfChanged();
                Require(Storage.LastError is not null, "A failed autosave wasn't reported.");
            }
            vm.SaveSessionIfChanged();
            Require(Storage.LoadSession().Single(t => t.IsMain).Content == "retry this draft", "A failed snapshot wasn't retried.");
        }
        finally { vm.StopBackgroundWork(); }
        return Task.CompletedTask;
    }
}
