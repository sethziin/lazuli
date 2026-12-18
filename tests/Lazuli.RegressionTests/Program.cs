using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lazuli.SolaraBackend;
using Lazuli.UI.Backends;
using Lazuli.UI.Services;
using Lazuli.UI.Updates;

var root = Path.Combine(Path.GetTempPath(), "Lazuli-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Storage.UseTestDirectory(root);
var failed = 0;
var passed = 0;
string Work() { var path = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
void Require(bool ok, string message) { if (!ok) throw new Exception(message); }
async Task Test(string name, Func<Task> action)
{
    try { await action(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + ": " + ex); }
}
void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
void Plugin(string parent, string value)
{
    var dir = Path.Combine(parent, "backends", "fixture"); Directory.CreateDirectory(dir);
    var bytes = Encoding.UTF8.GetBytes(value);
    File.WriteAllBytes(Path.Combine(dir, "fixture.dll"), bytes);
    File.WriteAllText(Path.Combine(dir, "backend.json"), JsonSerializer.Serialize(new {
        id = "fixture", displayName = "Fixture", assembly = "fixture.dll", factory = "Fixture", contractVersion = 1,
        files = new Dictionary<string, string> { ["fixture.dll"] = Convert.ToHexString(SHA256.HashData(bytes)) }
    }));
}
string Zip(params (string Name, string Value)[] entries)
{
    var path = Path.Combine(Work(), "update.zip");
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var entry in entries) { using var writer = new StreamWriter(zip.CreateEntry(entry.Name).Open()); writer.Write(entry.Value); }
    return path;
}
UpdateInfo Info(byte[] bytes, int parts = 1) => new(new Version(99, 0, 0), false, [], new Uri("https://updates.example/package.zip?token=test"),
    Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, "", parts);
var progress = new Progress<(long Done, long Total)>();

await Test("every main-window button command resolves to an executable command", () =>
{
    var markup = System.Xml.Linq.XDocument.Load(Path.Combine(Directory.GetCurrentDirectory(), "src", "Lazuli.UI", "MainWindow.axaml"));
    var buttons = markup.Descendants().Where(element => element.Name.LocalName == "Button");
    var checkedCount = 0;
    foreach (var button in buttons)
    {
        var binding = (string?)button.Attribute("Command");
        if (binding is null) continue;
        var match = System.Text.RegularExpressions.Regex.Match(binding, @"([A-Za-z0-9_]+Command)\}");
        Require(match.Success, "Unrecognized button command binding: " + binding);
        var property = typeof(Lazuli.UI.ViewModels.MainViewModel).GetProperty(match.Groups[1].Value);
        Require(property is not null && typeof(System.Windows.Input.ICommand).IsAssignableFrom(property.PropertyType),
            "Button command does not resolve: " + binding);
        checkedCount++;
    }
    Require(checkedCount > 0, "No button commands were checked");
    Console.WriteLine($"Checked {checkedCount} main-window button command bindings");
    return Task.CompletedTask;
});

await Test("horizontal drag selection keeps caret scrolling margin-free", () =>
{
    var handlerPath = Path.Combine(Directory.GetCurrentDirectory(), "vendor", "AvaloniaEdit", "src", "AvaloniaEdit", "Editing", "SelectionMouseHandler.cs");
    Require(File.Exists(handlerPath), "Vendored AvaloniaEdit selection handler was not found from the repository root");
    var source = File.ReadAllText(handlerPath);
    var marker = "private void ExtendSelectionToMouse(Point pointerPosition)";
    var start = source.IndexOf(marker, StringComparison.Ordinal);
    Require(start >= 0, "Selection drag handler was not found");
    var end = source.IndexOf("#endregion", start, StringComparison.Ordinal);
    Require(end > start, "Selection drag handler boundary was not found");
    var dragHandler = source[start..end];
    Require(dragHandler.Contains("TextArea.Caret.BringCaretToView();", StringComparison.Ordinal), "Selection drag must keep caret visible without a scroll margin");
    Require(!dragHandler.Contains("BringCaretToView(5.0)", StringComparison.Ordinal), "A scroll margin reintroduces the horizontal drag reentrancy loop");
    return Task.CompletedTask;
});

await Test("storage and error logs stay in temporary roots without implicit migration", () => ReliabilityTests.StorageIsolationAsync(root));
await Test("explicit legacy migration preserves existing destination data", () => ReliabilityTests.MigrationAsync(Work()));
await Test("cleanup preserves linked targets and cleans ordinary nested files", () => ReliabilityTests.CleanupAsync(Work()));
await Test("Output bounds message size and total retained text including hidden lines", ReliabilityTests.OutputAsync);
await Test("autosave persists the saved baseline and skips unchanged sessions", () => ReliabilityTests.AutoSaveAsync(root, Work()));
await Test("autosave retries the same session after a failed write", () => ReliabilityTests.AutoSaveRetryAsync(root));

await Test("MCP output retention, pagination and Unicode limits", DiagnosticsTests.OutputAsync);
await Test("MCP cursor gaps, clear and independent sessions", DiagnosticsTests.CursorsAsync);
await Test("MCP diagnostic protocol rejects invalid frames and commands", DiagnosticsTests.ProtocolAsync);
await Test("MCP diagnostic settings are opt-in and resettable", DiagnosticsTests.SettingsAsync);
await Test("MCP stdio negotiates and reads a synthetic application session", DiagnosticsTests.McpAsync);

await Test("failed plugin extraction leaves installed EXE and plugins intact", () => {
    var dir = Work(); var source = Path.Combine(Work(), "new.exe"); File.WriteAllText(source, "new");
    File.WriteAllText(Path.Combine(dir, "Lazuli.exe"), "old"); Plugin(dir, "old plugin");
    Throws<IOException>(() => Installer.InstallBundle(dir, source, stage => { Plugin(stage, "new plugin"); throw new IOException("extract failure"); }));
    Require(File.ReadAllText(Path.Combine(dir, "Lazuli.exe")) == "old", "EXE was changed");
    Require(File.ReadAllText(Path.Combine(dir, "backends", "fixture", "fixture.dll")) == "old plugin", "Plugin was changed");
    return Task.CompletedTask;
});
await Test("invalid staged plugin is rejected before replacing the EXE", () => {
    var dir = Work(); var source = Path.Combine(Work(), "new.exe"); File.WriteAllText(source, "new");
    File.WriteAllText(Path.Combine(dir, "Lazuli.exe"), "old");
    Throws<BackendLoadException>(() => Installer.InstallBundle(dir, source, stage => { Plugin(stage, "valid"); File.WriteAllText(Path.Combine(stage, "backends", "fixture", "fixture.dll"), "corrupt"); }));
    Require(File.ReadAllText(Path.Combine(dir, "Lazuli.exe")) == "old", "EXE was changed"); return Task.CompletedTask;
});
await Test("locked EXE rolls back plugins already replaced", () => {
    var dir = Work(); var source = Path.Combine(Work(), "new.exe"); File.WriteAllText(source, "new");
    var exe = Path.Combine(dir, "Lazuli.exe"); File.WriteAllText(exe, "old"); Plugin(dir, "old plugin");
    using var locked = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
    Throws<UpdateException>(() => Installer.InstallBundle(dir, source, stage => Plugin(stage, "new plugin")));
    Require(File.ReadAllText(Path.Combine(dir, "backends", "fixture", "fixture.dll")) == "old plugin", "Plugin wasn't restored");
    Require(!File.Exists(Path.Combine(dir, FileDeployment.RecoveryMarker)), "Successful rollback left a recovery marker");
    return Task.CompletedTask;
});
await Test("successful deployment installs a consistent bundle", () => {
    var dir = Work(); var source = Path.Combine(Work(), "new.exe"); File.WriteAllText(source, "new");
    File.WriteAllText(Path.Combine(dir, "Lazuli.exe"), "old"); Plugin(dir, "old plugin");
    Installer.InstallBundle(dir, source, stage => Plugin(stage, "new plugin"));
    Require(File.ReadAllText(Path.Combine(dir, "Lazuli.exe")) == "new", "EXE wasn't installed");
    foreach (var entry in BackendCatalog.Discover(Path.Combine(dir, "backends")).Backends) BackendCatalog.VerifyIntegrity(entry);
    return Task.CompletedTask;
});
await Test("startup cleanup preserves pending downloads and recovery backups", async () => {
    var dir = Work(); var staging = Path.Combine(dir, ".update"); Directory.CreateDirectory(staging);
    var active = Path.Combine(staging, "pending.part"); File.WriteAllText(active, "active");
    var backup = Path.Combine(dir, "Lazuli.exe.old"); File.WriteAllText(backup, "backup");
    var unrelated = Path.Combine(dir, "notes.old"); File.WriteAllText(unrelated, "user data");
    await UpdateService.CleanupLeftoversAsync(dir);
    Require(File.Exists(active) && !File.Exists(backup), "Cleanup deleted staging or missed a backup");
    Require(File.Exists(unrelated), "Cleanup deleted an unrelated .old file");
    File.WriteAllText(backup, "backup"); File.WriteAllText(Path.Combine(dir, FileDeployment.RecoveryMarker), "repair");
    await UpdateService.CleanupLeftoversAsync(dir);
    Require(File.Exists(backup), "Recovery backup was deleted");
});
await Test("update rejects unsafe and duplicate archive paths", () => {
    foreach (var name in new[] { "../escape.txt", "file:stream", ".update/stage.txt", "folder./file", "app.old", ".deployment.lock" })
    {
        var dir = Work();
        Throws<UpdateException>(() => UpdateService.Install(Zip(("Lazuli.exe", "new"), (name, "bad")), dir, "Lazuli.exe"));
        Require(!File.Exists(Path.Combine(dir, "Lazuli.exe")), "Invalid archive changed installation");
    }
    Throws<UpdateException>(() => UpdateService.Install(Zip(("Lazuli.exe", "one"), ("lazuli.EXE", "two")), Work(), "Lazuli.exe"));
    return Task.CompletedTask;
});
await Test("failed update restores overwritten files and removes added files", () => {
    var dir = Work(); File.WriteAllText(Path.Combine(dir, "Lazuli.exe"), "old");
    File.WriteAllText(Path.Combine(dir, "a.txt"), "old data");
    var blocking = Path.Combine(dir, "z.txt"); File.WriteAllText(blocking, "locked");
    using var locked = new FileStream(blocking, FileMode.Open, FileAccess.Read, FileShare.Read);
    Throws<UpdateException>(() => UpdateService.Install(Zip(("Lazuli.exe", "new"), ("a.txt", "new data"), ("b.txt", "added"), ("z.txt", "new")), dir, "Lazuli.exe"));
    Require(File.ReadAllText(Path.Combine(dir, "a.txt")) == "old data" && !File.Exists(Path.Combine(dir, "b.txt")), "Incomplete rollback");
    Require(File.ReadAllText(Path.Combine(dir, "Lazuli.exe")) == "old", "EXE changed before other files committed");
    return Task.CompletedTask;
});
await Test("manifest limit applies without Content-Length", async () => {
    using var svc = new UpdateService(new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
        Content = new StreamContent(new UnknownLengthStream(new byte[64 * 1024 + 1]))
    })), Work());
    try { await svc.CheckAsync(default); throw new Exception("Oversized manifest accepted"); }
    catch (UpdateException ex) { Require(ex.Message.Contains("grande"), "Size wasn't rejected before parsing"); }
});
await Test("multipart retry discards partially received bytes and preserves query", async () => {
    var data = Encoding.UTF8.GetBytes("abcdef"); var calls = 0; var paths = new List<string>();
    using var svc = new UpdateService(new HttpClient(new FakeHandler(request => {
        paths.Add(request.RequestUri!.PathAndQuery); calls++;
        Stream body = calls == 1 ? new FailingStream() : new MemoryStream(Encoding.UTF8.GetBytes(calls == 2 ? "abc" : "def"));
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
    })), Work());
    var zip = await svc.DownloadAsync(Info(data, 2), progress, default);
    Require(File.ReadAllBytes(zip).SequenceEqual(data) && calls == 3, "Retry damaged content");
    Require(paths.SequenceEqual(new[] { "/package.zip.001?token=test", "/package.zip.001?token=test", "/package.zip.002?token=test" }), "Multipart URL lost its query");
});
await Test("concurrent downloads produce distinct verified ZIPs", async () => {
    var data = Encoding.UTF8.GetBytes("content"); var dir = Work();
    using var svc = new UpdateService(new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) })), dir);
    var results = await Task.WhenAll(svc.DownloadAsync(Info(data), progress, default), svc.DownloadAsync(Info(data), progress, default));
    await UpdateService.CleanupLeftoversAsync(dir);
    Require(results.Distinct().Count() == 2 && results.All(File.Exists), "Downloads collided or cleanup removed ZIPs");
});
await Test("oversized or corrupted download leaves no partial file", async () => {
    var data = Encoding.UTF8.GetBytes("content");
    foreach (var info in new[] { Info(data) with { Size = 1 }, Info(data) with { Sha256 = new string('0', 64) } })
    {
        var dir = Work();
        using var svc = new UpdateService(new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) })), dir);
        await ThrowsAsync<UpdateException>(() => svc.DownloadAsync(info, progress, default));
        Require(!Directory.EnumerateFiles(Path.Combine(dir, ".update")).Any(), "Partial file remained");
    }
});
await Test("HTTPS redirect to remote HTTP is rejected before sending", async () => {
    var calls = 0;
    using var svc = new UpdateService(new HttpClient(new FakeHandler(_ => {
        calls++; var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri("http://untrusted.example/file"); return response;
    })), Work());
    await ThrowsAsync<UpdateException>(() => svc.DownloadAsync(Info([1]), progress, default));
    Require(calls == 1, "Followed an insecure redirect");
});
await Test("Solara cache revalidates hash and rejects external paths", () => {
    var dir = Work(); var bytes = Encoding.UTF8.GetBytes("test bytes, never loaded");
    var path = Path.Combine(dir, "SolaraV3-" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + ".dll");
    File.WriteAllBytes(path, bytes); File.WriteAllText(Path.Combine(dir, "current.txt"), path);
    var updater = new SolaraUpdater(Path.Combine(dir, "missing.dll"), dir);
    var last = typeof(SolaraUpdater).GetMethod("LastVerified", BindingFlags.Instance | BindingFlags.NonPublic)!;
    Require((string?)last.Invoke(updater, null) == path, "Valid cache was rejected");
    File.WriteAllText(path, "corrupted"); Require(last.Invoke(updater, null) is null, "Corrupted cache was accepted");
    var external = Path.Combine(Work(), Path.GetFileName(path)); File.WriteAllBytes(external, bytes);
    File.WriteAllText(Path.Combine(dir, "current.txt"), external); Require(last.Invoke(updater, null) is null, "External DLL was accepted");
    return Task.CompletedTask;
});
await Test("backend discovery and integrity reject directory links", () => {
    var parent = Work(); Plugin(parent, "data"); var linked = Path.Combine(Work(), "linked");
    try { Directory.CreateSymbolicLink(linked, Path.Combine(parent, "backends")); }
    catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
    {
        // Junction creation needs no symbolic-link privilege on Windows.
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-NonInteractive"); psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("New-Item -ItemType Junction -Path $env:LAZULI_TEST_LINK -Target $env:LAZULI_TEST_TARGET -ErrorAction Stop | Out-Null");
        psi.Environment["LAZULI_TEST_LINK"] = linked; psi.Environment["LAZULI_TEST_TARGET"] = Path.Combine(parent, "backends");
        using var process = Process.Start(psi)!;
        if (!process.WaitForExit(10000)) { process.Kill(); throw new Exception("Junction creation timed out"); }
        Require(process.ExitCode == 0, "Couldn't create junction");
    }
    var discovery = BackendCatalog.Discover(linked);
    Require(discovery.Backends.Count == 0 && discovery.Problems.Count == 1, "Linked discovery root accepted");
    var manifest = BackendManifest.Parse(File.ReadAllText(Path.Combine(parent, "backends", "fixture", "backend.json")));
    Throws<BackendLoadException>(() => BackendCatalog.VerifyIntegrity(new BackendEntry(Path.Combine(linked, "fixture"), manifest)));
    return Task.CompletedTask;
});
await Test("pending recovery prevents another deployment and preserves files", () => {
    var dir = Work(); var stage = Path.Combine(dir, ".update", "stage-test"); Directory.CreateDirectory(stage);
    File.WriteAllText(Path.Combine(dir, "Lazuli.exe"), "old"); File.WriteAllText(Path.Combine(stage, "Lazuli.exe"), "new");
    File.WriteAllText(Path.Combine(dir, FileDeployment.RecoveryMarker), "repair required");
    Throws<UpdateException>(() => FileDeployment.Apply(stage, dir, "Lazuli.exe"));
    Require(File.ReadAllText(Path.Combine(dir, "Lazuli.exe")) == "old", "Recovery state was overwritten"); return Task.CompletedTask;
});
await Test("cancellation releases download gate for the next operation", async () => {
    var data = new byte[] { 1, 2, 3 };
    using var svc = new UpdateService(new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) })), Work());
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => svc.DownloadAsync(Info(data), progress, cancelled.Token));
    var result = await svc.DownloadAsync(Info(data), progress, default);
    Require(File.ReadAllBytes(result).SequenceEqual(data), "Download gate wasn't released");
});
await Test("settings load preserves disabled automation and normalizes invalid values", () => {
    var file = Path.Combine(Work(), "settings.json");
    File.WriteAllText(file, "{\"AutoExecEnabled\":false,\"AutoExecDisabled\":[\"disabled.lua\"],\"TabSize\":-1,\"EditorFontSize\":-100,\"ImageBlur\":1000}");
    var settings = Storage.LoadSettings(file);
    Require(!settings.AutoExecEnabled && settings.AutoExecDisabled.SequenceEqual(new[] { "disabled.lua" }), "Disabled preferences were lost");
    Require(settings.TabSize == 1 && settings.EditorFontSize == 8 && settings.ImageBlur == 16, "Invalid numeric values weren't normalized");
    settings.CopyFrom(new AppSettings());
    Require(!settings.AutoExecEnabled && settings.AutoExecDisabled.Count == 1, "Reset re-enabled disabled automation");
    return Task.CompletedTask;
});
await Test("atomic saves preserve originals when replacement fails", () => {
    var file = Path.Combine(Work(), "script.lua"); AtomicFile.WriteText(file, "first"); AtomicFile.WriteText(file, "second");
    Require(File.ReadAllText(file) == "second" && File.ReadAllText(file + ".bak") == "first", "Backup wasn't preserved");
    using (var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        Throws<IOException>(() => AtomicFile.WriteText(file, "third"));
    Require(File.ReadAllText(file) == "second" && !Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.tmp").Any(), "Failed save changed the original or left temporary files");
    Throws<InvalidDataException>(() => AtomicFile.ReadText(file, 2));
    return Task.CompletedTask;
});
await Test("corrupted settings and session recover from a validated backup", () => {
    var dir = Work(); var settings = Path.Combine(dir, "settings.json");
    AtomicFile.WriteText(settings, "{\"TabSize\":2,\"AutoExecEnabled\":false}");
    AtomicFile.WriteText(settings, "{\"TabSize\":4}"); File.WriteAllText(settings, "{broken");
    Require(Storage.LoadSettings(settings).TabSize == 2 && !Storage.LoadSettings(settings).AutoExecEnabled, "Settings backup wasn't loaded");
    var session = Path.Combine(dir, "session.json");
    File.WriteAllText(session, "[null,{\"Title\":null,\"Content\":null},{\"Title\":\"Valid\",\"Content\":\"draft\",\"IsMain\":true},{\"Title\":\"Other\",\"Content\":\"text\",\"IsMain\":true}]");
    var restored = Storage.LoadSession(session);
    Require(restored.Count == 2 && restored.Count(t => t.IsMain) == 1 && restored[0].Content == "draft", "Invalid session entries weren't filtered");
    return Task.CompletedTask;
});
await Test("migration copy retains the original and commits the complete directory", () => {
    var source = Work(); var destination = Path.Combine(Work(), "migrated");
    Directory.CreateDirectory(Path.Combine(source, "nested")); File.WriteAllText(Path.Combine(source, "nested", "draft.lua"), "draft");
    Storage.CopyMigrationDirectory(source, destination);
    Require(File.ReadAllText(Path.Combine(destination, "nested", "draft.lua")) == "draft" && File.Exists(Path.Combine(source, "nested", "draft.lua")), "Migration lost source data");
    return Task.CompletedTask;
});
await Test("interrupted deployment is recovered idempotently", () => {
    var dir = Work(); var exe = Path.Combine(dir, "Lazuli.exe"); var backup = "Lazuli.exe." + Guid.NewGuid().ToString("N") + ".old";
    File.WriteAllText(exe, "new exe"); File.WriteAllText(Path.Combine(dir, backup), "old exe"); File.WriteAllText(Path.Combine(dir, "added.txt"), "new file");
    string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    var plan = new[] {
        new FileDeployment.RecoveryEntry("Lazuli.exe", backup, Digest("old exe"), Digest("new exe")),
        new FileDeployment.RecoveryEntry("added.txt", null, null, Digest("new file"))
    };
    File.WriteAllText(Path.Combine(dir, FileDeployment.RecoveryMarker), JsonSerializer.Serialize(plan));
    Require(FileDeployment.TryRecover(dir, out var error), "Recovery failed: " + error);
    Require(File.ReadAllText(exe) == "old exe" && !File.Exists(Path.Combine(dir, "added.txt")), "Recovery didn't restore the previous state");
    Require(FileDeployment.TryRecover(dir, out _), "Repeating recovery wasn't safe"); return Task.CompletedTask;
});
await Test("recovery preserves post-install user changes and rejects unsafe records", () => {
    var dir = Work(); var target = Path.Combine(dir, "data.txt"); var backup = "data.txt." + Guid.NewGuid().ToString("N") + ".old";
    string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    File.WriteAllText(target, "user changed this"); File.WriteAllText(Path.Combine(dir, backup), "old");
    var record = Path.Combine(dir, FileDeployment.RecoveryMarker);
    File.WriteAllText(record, JsonSerializer.Serialize(new[] { new FileDeployment.RecoveryEntry("data.txt", backup, Digest("old"), Digest("new")) }));
    Require(!FileDeployment.TryRecover(dir, out _) && File.ReadAllText(target) == "user changed this" && File.Exists(Path.Combine(dir, backup)), "Recovery overwrote newer user data");
    File.WriteAllText(record, JsonSerializer.Serialize(new[] { new FileDeployment.RecoveryEntry("../outside.txt", null, null, Digest("new")) }));
    Require(!FileDeployment.TryRecover(dir, out _) && File.Exists(record), "Unsafe recovery record was accepted"); return Task.CompletedTask;
});
await Test("small displays and saved geometry stay within the working area", () => {
    var small = Lazuli.UI.MainWindow.FitWindow(1120, 700, false, 800, 450);
    Require(small.Width <= 776 && small.Height <= 426, "Window doesn't fit the working area");
    var saved = Lazuli.UI.MainWindow.FitWindow(900, 600, true, 1920, 1080);
    Require(saved.Width == 900 && saved.Height == 600, "Simple layout discarded saved dimensions");
    return Task.CompletedTask;
});
await Test("bounded HTTP reads enforce stream limits and cancellation", async () => {
    using (var content = new StreamContent(new UnknownLengthStream(new byte[100])))
        await ThrowsAsync<InvalidDataException>(() => BoundedHttp.ReadBytesAsync(content, 99, default));
    using var stalled = new StreamContent(new StalledStream());
    using var timeout = new CancellationTokenSource(100);
    await ThrowsAsync<OperationCanceledException>(() => BoundedHttp.ReadBytesAsync(stalled, 100, timeout.Token));
});
await Test("prerequisite download is bounded and can be cancelled during the body", async () => {
    var file = Path.Combine(Work(), "vc.exe");
    using var http = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }));
    using var timeout = new CancellationTokenSource(100);
    await ThrowsAsync<OperationCanceledException>(() => Prerequisites.DownloadVcAsync(http, file, timeout.Token));
    Require(!File.Exists(file), "Cancelled prerequisite download left a partial file");
    using var tooLarge = new HttpClient(new FakeHandler(_ => {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
        response.Content.Headers.ContentLength = 65L * 1024 * 1024; return response;
    }));
    await ThrowsAsync<InvalidDataException>(() => Prerequisites.DownloadVcAsync(tooLarge, Path.Combine(Work(), "vc.exe"), default));
});
await Test("disk preflight rejects an impossible allocation before writing", () => {
    Throws<IOException>(() => DiskSpace.EnsureAvailable(Work(), long.MaxValue)); return Task.CompletedTask;
});
await Test("window close can be cancelled or explicitly discarded", async () => {
    var vm = new Lazuli.UI.ViewModels.MainViewModel(new Lazuli.UI.Mocks.MockScriptLibrary(), new Lazuli.UI.Mocks.MockRunSession(),
        new AppSettings { RestoreTabs = false }) { PersistenceEnabled = false };
    vm.SelectedTab!.Content = "unsaved text";
    var close = vm.ConfirmExitAsync(); Require(vm.ConfirmOpen && !close.IsCompleted, "Dirty editor wasn't protected");
    vm.ConfirmCancelCommand.Execute(null); Require(!await close, "Cancel allowed closing");
    close = vm.ConfirmExitAsync(); vm.ConfirmDiscardCommand.Execute(null); Require(await close, "Explicit discard didn't allow closing");
    vm.StopBackgroundWork();
});
await Test("failed persistence is reported and doesn't destroy the last session", () => {
    var file = Path.Combine(Work(), "session.json");
    Require(Storage.SaveSession(file, new[] { new SavedTab("Main", "draft", true) }), "Initial session wasn't saved");
    var original = File.ReadAllText(file);
    Require(!Storage.SaveSession(file, new[] { new SavedTab("Too big", new string('x', 5 * 1024 * 1024 + 1), true) })
        && File.ReadAllText(file) == original && Storage.LastError is not null, "An unrestorable session replaced the previous data");
    using var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
    Require(!Storage.SaveSession(file, new[] { new SavedTab("Main", "new draft", true) }) && Storage.LastError is not null, "Failed save wasn't reported");
    return Task.CompletedTask;
});
await Test("image headers reject excessive dimensions and invalid image data", () => {
    using var source = new SkiaSharp.SKBitmap(20000, 1);
    using var encoded = source.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
    using var stream = encoded.AsStream();
    Throws<InvalidDataException>(() => ImageLoader.Decode(stream, 256));
    using var invalid = new MemoryStream(Encoding.UTF8.GetBytes("not an image"));
    Throws<InvalidDataException>(() => ImageLoader.Decode(invalid, 256));
    return Task.CompletedTask;
});
await Test("save-before-close keeps the window open after a failed or cancelled save", async () => {
    var vm = new Lazuli.UI.ViewModels.MainViewModel(new Lazuli.UI.Mocks.MockScriptLibrary(), new Lazuli.UI.Mocks.MockRunSession(),
        new AppSettings { RestoreTabs = false }) { PersistenceEnabled = false };
    vm.SelectedTab!.Content = "important draft";
    vm.SaveHandler = (_, _) => Task.FromResult(false);
    var pending = vm.ConfirmExitAsync(); await vm.ConfirmSaveCommand.ExecuteAsync(null);
    Require(vm.ConfirmOpen && !pending.IsCompleted, "A failed save allowed closing");
    var file = Path.Combine(Work(), "draft.lua");
    vm.SaveHandler = (tab, _) => Task.FromResult(vm.WriteTab(tab, file));
    await vm.ConfirmSaveCommand.ExecuteAsync(null);
    Require(await pending && File.ReadAllText(file) == "important draft", "Close didn't wait for a successful save");
    vm.StopBackgroundWork();
});
await Test("graphics startup retry only happens once and before the UI is ready", () => {
    Require(Lazuli.UI.Program.ShouldRetryInSoftware(false, false, false), "Initial GPU failure wasn't eligible for fallback");
    Require(!Lazuli.UI.Program.ShouldRetryInSoftware(false, true, false)
        && !Lazuli.UI.Program.ShouldRetryInSoftware(false, false, true)
        && !Lazuli.UI.Program.ShouldRetryInSoftware(true, false, false), "Graphics restart could loop or restart a running editor");
    return Task.CompletedTask;
});
await Test("Authenticode accepts a Microsoft signer and rejects unsigned or altered files", () => {
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
    if (string.IsNullOrEmpty(host) || !File.Exists(host))
        host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
    Require(File.Exists(host), "A Microsoft-signed dotnet.exe is required for this Windows test");
    Require(Prerequisites.IsSignedByMicrosoft(host, out var why), "Microsoft signer was rejected: " + why);
    var dir = Work(); var unsigned = Path.Combine(dir, "unsigned.exe"); File.WriteAllText(unsigned, "unsigned test data");
    Require(!Prerequisites.IsSignedByMicrosoft(unsigned, out _), "Unsigned file was accepted");
    var altered = Path.Combine(dir, "altered.exe"); var bytes = File.ReadAllBytes(host); bytes[512] ^= 1; File.WriteAllBytes(altered, bytes);
    Require(!Prerequisites.IsSignedByMicrosoft(altered, out _), "Altered signed file was accepted");
    return Task.CompletedTask;
});
#if DEBUG
await Test("existing application and backend contract suites", async () => {
    var result = await Lazuli.UI.SelfTest.RunAsync(Work());
    Require(result == 0, "Existing application tests failed");
    var field = typeof(Lazuli.UI.SelfTest).GetField("_fail", BindingFlags.Static | BindingFlags.NonPublic)!;
    Require((int)field.GetValue(null)! == 0, "Existing backend tests failed");
});
#endif
Console.WriteLine($"Regression groups: {passed} passed, {failed} failed. Artifacts: {root}");
return failed == 0 ? 0 : 1;

sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return Task.FromResult(respond(request)); }
}
class UnknownLengthStream(byte[] data) : MemoryStream(data)
{
    public override bool CanSeek => false;
}
sealed class FailingStream() : UnknownLengthStream(Encoding.UTF8.GetBytes("ab"))
{
    private bool _read;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_read) throw new IOException("Simulated mid-response disconnect");
        _read = true; return base.ReadAsync(buffer, ct);
    }
}

sealed class StalledStream() : UnknownLengthStream([])
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    { await Task.Delay(Timeout.Infinite, ct); return 0; }
}
