using System.Reflection;
using System.Text;
using Lazuli.Contracts;
using Lazuli.UI.Mocks;
using Lazuli.UI.Services;
using Lazuli.UI.ViewModels;

static class BugFixTests
{
    static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }

    static MainViewModel Create(IRunSession session, bool autoAttach = false, string? autoExec = null)
    {
        var vm = new MainViewModel(new MockScriptLibrary(), session, new AppSettings { RestoreTabs = false, AutoAttach = autoAttach }) { PersistenceEnabled = false };
        if (autoExec is not null) vm.AutoExecFolder = autoExec;
        return vm;
    }

    static Task Poll(MainViewModel vm) =>
        (Task)typeof(MainViewModel).GetMethod("PollTarget", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null)!;

    internal static async Task DetachStaysAsync(string dir)
    {
        var session = new FakeSession(); var vm = Create(session, autoAttach: true, autoExec: dir);
        try
        {
            await vm.AttachCommand.ExecuteAsync(null); await Poll(vm);
            await vm.AttachCommand.ExecuteAsync(null); // Detach
            await Poll(vm); await Poll(vm);
            Require(!vm.IsAttached && session.Attaches == 1, "Auto attach undid the user's detach");
            await vm.AttachCommand.ExecuteAsync(null);
            Require(vm.IsAttached, "Manual attach stopped working after a detach");
        }
        finally { vm.StopBackgroundWork(); }
    }

    internal static async Task SwallowedCancelAsync()
    {
        var vm = Create(new FakeSession { SwallowCancel = true });
        try
        {
            var attach = vm.AttachCommand.ExecuteAsync(null);
            await Task.Delay(700);
            vm.CancelAttachCommand.Execute(null);
            await attach.WaitAsync(TimeSpan.FromSeconds(5));
            Require(!vm.HasError && vm.Console.Any(l => l.Text == "Attach cancelled."), "A cancelled attach was reported as a failure");
        }
        finally { vm.StopBackgroundWork(); }
    }

    internal static async Task DiskConflictAsync(string dir)
    {
        var file = Path.Combine(dir, "a.lua");
        File.WriteAllText(file, "one");
        var vm = Create(new FakeSession());
        try
        {
            vm.OpenFromPath(file);
            var tab = vm.SelectedTab!;
            tab.Content = "two";
            Require(await vm.SaveExistingAsync(tab) && !vm.DiskConflictOpen && File.ReadAllText(file) == "two", "A normal save asked or failed");

            File.WriteAllText(file, "outside"); tab.Content = "three";
            var save = vm.SaveExistingAsync(tab);
            Require(vm.DiskConflictOpen && File.ReadAllText(file) == "outside", "An external change was overwritten without asking");
            vm.DiskConflictCancelCommand.Execute(null);
            Require(!await save && tab.Content == "three" && !vm.DiskConflictOpen, "Cancel changed something");

            save = vm.SaveExistingAsync(tab); vm.DiskConflictReloadCommand.Execute(null);
            Require(!await save && tab.Content == "outside" && !tab.IsDirty, "Reload didn't bring the file back");

            File.WriteAllText(file, "outside 2"); tab.Content = "four";
            save = vm.SaveExistingAsync(tab); vm.DiskConflictOverwriteCommand.Execute(null);
            Require(await save && File.ReadAllText(file) == "four", "Overwrite didn't save");
        }
        finally { vm.StopBackgroundWork(); }
    }

    internal static Task EncodingAsync(string dir)
    {
        string Read(byte[] bytes) { var f = Path.Combine(dir, "e.lua"); File.WriteAllBytes(f, bytes); return AtomicFile.ReadScript(f); }
        const string text = "print(\"ação\")";
        Require(Read(Encoding.UTF8.GetBytes(text)) == text, "UTF-8 changed");
        Require(Read([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]) == text, "UTF-8 with BOM changed");
        Require(Read([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)]) == text, "UTF-16 changed");
        var page = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        var ansi = CodePagesEncodingProvider.Instance.GetEncoding(page > 0 ? page : 1252)!;
        var bytes = ansi.GetBytes(text);
        Require(Read(bytes) == ansi.GetString(bytes) && !Read(bytes).Contains('\uFFFD'), "ANSI accents were lost");
        return Task.CompletedTask;
    }

    internal static Task ResetAsync()
    {
        var image = ThemeManager.ImagePath("background-reset-test.png");
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        File.WriteAllText(image, "x");
        var vm = Create(new FakeSession());
        try
        {
            vm.Settings.WordWrap = true; vm.Settings.AutoExecEnabled = false; // desligado pelo usuário: continua desligado
            vm.ResetSettingsCommand.Execute(null);
            Require(vm.Settings.WordWrap && vm.ResetArmed, "The first click already restored everything");
            vm.ResetSettingsCommand.Execute(null);
            Require(!vm.Settings.WordWrap && !vm.Settings.AutoExecEnabled && !vm.ResetArmed, "Defaults weren't restored");
            Require(File.Exists(image), "Restoring defaults deleted the user's image");
        }
        finally { vm.StopBackgroundWork(); File.Delete(image); }
        return Task.CompletedTask;
    }

    internal static Task DeleteInUseAsync(string dir)
    {
        var install = Path.Combine(dir, "version-aaaaaaaaaaaaaaaa");
        Directory.CreateDirectory(Path.Combine(install, "content"));
        File.WriteAllText(Path.Combine(install, "content", "x"), "");
        var exe = Path.Combine(install, "RobloxPlayerBeta.exe");
        File.WriteAllText(exe, "");
        using (File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
            Require(!RobloxDeployer.DeleteInstall(install) && File.Exists(Path.Combine(install, "content", "x")), "A version in use was partly deleted");
        Require(RobloxDeployer.DeleteInstall(install) && Directory.GetFileSystemEntries(dir).Length == 0, "An unused version wasn't deleted");
        return Task.CompletedTask;
    }

    internal static async Task DownloadFailuresAsync()
    {
        var limit = TimeSpan.FromSeconds(5);
        try
        {
            await RobloxDeployer.RunAllAsync([0, 1], async (i, ct) => { if (i == 1) throw new InvalidDataException("bad"); await Task.Delay(Timeout.Infinite, ct); }, default).WaitAsync(limit);
            throw new Exception("The failure was lost");
        }
        catch (InvalidDataException) { }
        try
        {
            await RobloxDeployer.CopyAsync(new StalledStream(), new MemoryStream(), TimeSpan.FromMilliseconds(100), default).WaitAsync(limit);
            throw new Exception("A stalled download didn't fail");
        }
        catch (IOException) { }
        using var cancel = new CancellationTokenSource(100);
        try { await RobloxDeployer.CopyAsync(new StalledStream(), new MemoryStream(), limit, cancel.Token).WaitAsync(limit); throw new Exception("Cancel was ignored"); }
        catch (OperationCanceledException) { }
    }

    internal static async Task AutoExecNewWindowAsync(string dir)
    {
        File.WriteAllText(Path.Combine(dir, "a.lua"), "print(1)");
        var session = new FakeSession(); var vm = Create(session, autoAttach: true, autoExec: dir);
        try
        {
            typeof(MainViewModel).GetProperty("Backend")!.SetValue(vm, vm.Backend with { Capabilities = vm.Backend.Capabilities | BackendCapabilities.PerClientRun });
            await vm.AttachCommand.ExecuteAsync(null);
            await Task.Delay(100); await Poll(vm);
            Require(session.Runs.SequenceEqual(["all"]), "First attach: " + string.Join(";", session.Runs));
            session.Pids.Add(2);
            await Poll(vm); await Poll(vm);
            Require(session.Runs.SequenceEqual(["all", "2"]), "Second window: " + string.Join(";", session.Runs));
        }
        finally { vm.StopBackgroundWork(); }
    }

    sealed class FakeSession : IRunSession
    {
        readonly HashSet<int> _attached = [];
        public List<int> Pids { get; } = [1];
        public List<string> Runs { get; } = [];
        public bool SwallowCancel; public int Attaches;
        public string StatusText => "fake";
        public bool IsAttached => _attached.Count > 0;
        public bool IsTargetRunning => true;
        public event Action<LogLine>? LogReceived { add { } remove { } }
        public async Task<IReadOnlyList<LogLine>> AttachAsync(CancellationToken ct = default)
        {
            Attaches++;
            if (SwallowCancel) try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { return []; }
            _attached.UnionWith(Pids);
            return [];
        }
        public void Detach() => _attached.Clear();
        public IReadOnlyList<ClientInfo> GetClients() => Pids.Select(p => new ClientInfo(p, "Roblox", "", _attached.Contains(p))).ToList();
        public Task<IReadOnlyList<LogLine>> RunAsync(string source, CancellationToken ct = default) => RunOnAsync(source, null, ct);
        public Task<IReadOnlyList<LogLine>> RunOnAsync(string source, IReadOnlyCollection<int>? pids, CancellationToken ct = default)
        { Runs.Add(pids is null ? "all" : string.Join(",", pids)); return Task.FromResult<IReadOnlyList<LogLine>>([]); }
    }
}
