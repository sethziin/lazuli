using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Lazuli.Contracts;
using Lazuli.UI.Backends;
using Lazuli.UI.Mocks;
using Lazuli.UI.Services;
using Lazuli.UI.Updates;
using Lazuli.UI.ViewModels;

namespace Lazuli.UI;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // erro numa ação da tela: registra e segue (um clique com problema não deve derrubar o app inteiro)
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            CrashLog.Write("interface", e.Exception);
            e.Handled = Program.UiReady; // initialization failures must reach the startup recovery path
            if (e.Handled && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime
                && lifetime.MainWindow?.DataContext is MainViewModel vm)
            {
                vm.Log(LogLevel.Error, "An interface action failed. Your open scripts are still available; save them before restarting.");
                vm.ConsoleOpen = true;
            }
        };
#if DEBUG
        // Prévia isolada: a interface e o tema compartilham as preferências em memória.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime previewDesktop
            && Environment.GetEnvironmentVariable("LAZULI_PREVIEW") == "1")
        {
            var previewSettings = new AppSettings
            {
                RestoreTabs = false,
                SimpleLayout = Environment.GetEnvironmentVariable("LAZULI_LAYOUT") == "simple",
                ShowSplash = false
            };
            ThemeManager.ExperimentalTransparentPreview =
                Environment.GetEnvironmentVariable("LAZULI_TRANSPARENT_PREVIEW") == "1";
            if (ThemeManager.ExperimentalTransparentPreview) previewSettings.BackgroundImage = null;
            var previewImages = Path.Combine(Path.GetTempPath(), $"Lazuli-preview-{Guid.NewGuid():N}");
            ThemeManager.Attach(previewSettings, previewImages);
            // LAZULI_PREVIEW_IMAGE=<arquivo>: prévia com esta imagem de fundo (medir GIF); LAZULI_PREVIEW_EDITOR=1 abre no editor
            if (Environment.GetEnvironmentVariable("LAZULI_PREVIEW_IMAGE") is { Length: > 0 } previewImage)
                previewSettings.BackgroundImage = ThemeManager.ImportImage(previewImage, out _);
            previewDesktop.Exit += (_, _) =>
            {
                ThemeManager.CleanOldImages(null);
                try { Directory.Delete(previewImages); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            };
            var previewVm = new MainViewModel(new MockScriptLibrary(), new MockRunSession(), previewSettings)
                { PersistenceEnabled = false };
            if (Environment.GetEnvironmentVariable("LAZULI_PREVIEW_SETTINGS") == "1") previewVm.SettingsOpen = true;
            if (Environment.GetEnvironmentVariable("LAZULI_PREVIEW_EDITOR") == "1") previewVm.HomeOpen = false;
            previewDesktop.MainWindow = new MainWindow { DataContext = previewVm };
            base.OnFrameworkInitializationCompleted();
            return;
        }
#endif
        ThemeManager.Attach(Program.EarlySettings);
#if DEBUG
        // LAZULI_SHOT_DEFAULTS=1: captura com o tema e a imagem padrão (como numa instalação nova)
        if (Environment.GetEnvironmentVariable("LAZULI_SHOT_DEFAULTS") == "1") ThemeManager.Attach(new AppSettings());
#endif
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
#if DEBUG
            // autoteste da lógica (sem janela)
            if (Environment.GetEnvironmentVariable("LAZULI_SELFTEST") is { Length: > 0 } testDir)
            {
                _ = Task.Run(async () =>
                {
                    try { Environment.ExitCode = await SelfTest.RunAsync(testDir); }
                    catch (Exception ex) { Console.WriteLine("ERRO NO AUTOTESTE: " + ex); Environment.ExitCode = 2; }
                    Dispatcher.UIThread.Post(() => desktop.Shutdown());
                });
                base.OnFrameworkInitializationCompleted();
                return;
            }
            // teste de integração do editor: digita no editor real, fora da tela
            if (Environment.GetEnvironmentVariable("LAZULI_EDITTEST") == "1")
            {
                var vmT = new MainViewModel(new MockScriptLibrary(), new MockRunSession(), new AppSettings { RestoreTabs = false })
                    { PersistenceEnabled = false };
                var wT = new MainWindow { DataContext = vmT };
                desktop.MainWindow = wT;
                wT.WindowStartupLocation = WindowStartupLocation.Manual;
                wT.Position = new PixelPoint(-30000, -30000);
                wT.ShowActivated = false;
                wT.ShowInTaskbar = false;
                wT.Opened += async (_, _) =>
                {
                    try { await EditTest.RunAsync(wT); }
                    catch (Exception ex) { Environment.ExitCode = 1; Console.WriteLine("ERRO NO TESTE DO EDITOR: " + ex); }
                    Dispatcher.UIThread.Post(() => desktop.Shutdown());
                };
                base.OnFrameworkInitializationCompleted();
                return;
            }
#endif
#if DEBUG
            var shot = Environment.GetEnvironmentVariable("LAZULI_SHOT");
            // no modo captura usa configurações padrão e não toca nos arquivos do usuário
            var settings = string.IsNullOrEmpty(shot) ? Program.EarlySettings : new AppSettings { RestoreTabs = false };
            if (!string.IsNullOrEmpty(shot) && Environment.GetEnvironmentVariable("LAZULI_SHOT_DETAILED") == "1") settings.SimpleLayout = false;
            // LAZULI_SHOT_GEOM=1: simula uma janela salva (820x520 na posição 100,100) para testar a restauração
            if (!string.IsNullOrEmpty(shot) && Environment.GetEnvironmentVariable("LAZULI_SHOT_LITE") == "1")
                settings.PerformanceMode = "Lite";
            if (!string.IsNullOrEmpty(shot) && Environment.GetEnvironmentVariable("LAZULI_SHOT_GEOM") == "1")
                settings.CopyWindowFrom(new AppSettings { WindowWidth = 820, WindowHeight = 520, WindowX = 100, WindowY = 100, HasWindowPos = true });
#else
            var settings = Program.EarlySettings;
#endif
            // Biblioteca = pasta de verdade (%APPDATA%\Lazuli\Scripts). Troque MockRunSession por um backend real aqui.
            IScriptLibrary library = new FolderScriptLibrary();
#if DEBUG
            // captura de tela: dados fixos, sem criar nem ler arquivos do usuário
            if (!string.IsNullOrEmpty(shot)) library = new MockScriptLibrary();
#endif
            // Backend: escolhido uma vez, aqui, pelas configurações (BackendId) e pelo que existe em backends\. Qualquer falha cai na demonstração.
            var requestedBackend = settings.BackendId == BackendInfo.DemoId ? null : settings.BackendId; // "demo" antigo vale como Auto (o modo demonstração só aparece se nada carregar)
            var recoveryRequired = File.Exists(Path.Combine(AppInfo.AppDir, FileDeployment.RecoveryMarker));
            if (recoveryRequired) requestedBackend = BackendInfo.DemoId;
#if DEBUG
            if (!string.IsNullOrEmpty(shot)) requestedBackend = BackendInfo.DemoId; // captura de tela: nunca carrega plugin
#endif
            var backend = BackendHost.Resolve(requestedBackend, BackendCatalog.DefaultRoot, AppInfo.Version, Storage.BackendDataRoot);
            var session = backend.Session;
            MainWindow BuildMain() =>
                new() { DataContext = CreateVm() };
            MainViewModel CreateVm()
            {
                var vm = new MainViewModel(library, session, settings) { Backend = backend.Info };
                foreach (var w in backend.Warnings) vm.Log(LogLevel.Warning, w);
                if (Installer.StartupWarning is { } installWarning) vm.Log(LogLevel.Error, installWarning);
                if (Storage.LastError is { } storageError) vm.Log(LogLevel.Warning, "Local data needed recovery: " + storageError);
                if (recoveryRequired) vm.Log(LogLevel.Error, "An installation needs recovery. Plugins are disabled; keep the .old backups and repair Lazuli before updating again.");
                vm.StartTargetWatch();
                vm.StartHome();
                return vm;
            }
#if DEBUG
            if (!string.IsNullOrEmpty(shot))
            {
                // captura de tela: sem splash
                var window = BuildMain();
                desktop.MainWindow = window;
                SetupOffscreenShot(desktop, window, (MainViewModel)window.DataContext!, shot);
                base.OnFrameworkInitializationCompleted();
                return;
            }
#endif
            // LAZULI_NOSPLASH=1: abre direto (usado para medir o tempo real de abertura)
            if (settings.ShowSplash && Environment.GetEnvironmentVariable("LAZULI_NOSPLASH") != "1") ShowWithSplash(desktop, BuildMain);
            else
            {
                desktop.MainWindow = BuildMain();
                if (AutoCheckEnabled) // sem splash: procura depois de abrir e oferece por cima
                    desktop.MainWindow.Opened += (_, _) => _ = OfferWhenReadyAsync(desktop, CheckForUpdateAsync());
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Abre a splash primeiro; a janela principal é montada por trás e entra quando fica pronta
    /// (a splash fica pelo menos ~0,35 s para não piscar), então a splash some com fade.
    /// </summary>
    private static void ShowWithSplash(IClassicDesktopStyleApplicationLifetime desktop, Func<MainWindow> build)
    {
        var splash = new SplashWindow();
        desktop.MainWindow = splash;
        splash.Opened += async (_, _) =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(50); // deixa a splash desenhar antes do trabalho pesado

            // procura atualização em paralelo com a montagem da janela principal (não atrasa a abertura)
            Task<UpdateInfo?>? check = null;
            if (AutoCheckEnabled)
            {
                splash.SetStatus("Checking for updates…");
                check = CheckForUpdateAsync();
            }
            var main = build();
            var wait = 350 - (int)clock.ElapsedMilliseconds;
            if (wait > 0) await Task.Delay(wait);

            // resposta que já chegou é oferecida antes de abrir; senão o app abre sem esperar a rede e a oferta aparece por cima
            var late = false;
            if (check is not null)
            {
                if (check.IsCompleted)
                {
                    if (check.Result is { } info)
                    {
                        splash.Hide(); // a janela de atualização fica sozinha; a splash some quando o app abrir
                        if (await RunUpdateWindowAsync(info) is UpdateOutcome.Restarting or UpdateOutcome.Quit)
                        {
                            desktop.Shutdown();
                            return;
                        }
                    }
                }
                else late = true;
            }
            splash.SetStatus("Starting…");
            desktop.MainWindow = main;
            main.Show();
            if (late) _ = OfferWhenReadyAsync(desktop, check!);
            await Motion.FadeOutAsync(splash, 220);
            splash.Close();
        };
    }

    private static readonly Lazy<UpdateService> UpdateSvc = new(() => new UpdateService());

    /// <summary>Procura atualização ao abrir só se a configuração "Auto update" estiver ligada.</summary>
    private static bool AutoCheckEnabled => UpdateConfig.Enabled && Program.EarlySettings.AutoUpdate;

    /// <summary>Botão "Check now" das configurações: procura agora e, se houver versão nova, abre a janela de atualização. Devolve o texto do resultado.</summary>
    internal static async Task<string> CheckNowAsync()
    {
        if (!UpdateConfig.Enabled) return "Updates are turned off in this build.";
        try
        {
            var info = await UpdateSvc.Value.CheckAsync(CancellationToken.None);
            if (info is null) return "You're up to date.";
            if (await RunUpdateWindowAsync(info) is UpdateOutcome.Restarting or UpdateOutcome.Quit
                && Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
                d.Shutdown();
            return $"Version {info.VersionText} is available.";
        }
        catch (Exception ex) { return "Couldn't check for updates: " + ex.Message; }
    }

    /// <summary>Procura atualização sem nunca atrapalhar a abertura: qualquer falha (sem internet, servidor fora) vira "nada novo".</summary>
    private static async Task<UpdateInfo?> CheckForUpdateAsync()
    {
        try { return await UpdateSvc.Value.CheckAsync(CancellationToken.None); }
        catch (Exception ex) { Console.Error.WriteLine("[update] " + ex.Message); return null; }
    }

    /// <summary>Espera a verificação e, se houver novidade, abre a janela de atualização por cima do app.</summary>
    private static async Task OfferWhenReadyAsync(IClassicDesktopStyleApplicationLifetime desktop, Task<UpdateInfo?> check)
    {
        var info = await check;
        if (info is not null && await RunUpdateWindowAsync(info) is UpdateOutcome.Restarting or UpdateOutcome.Quit)
            desktop.Shutdown();
    }

    private static Task<UpdateOutcome>? _updateWindowTask;

    private static Task<UpdateOutcome> RunUpdateWindowAsync(UpdateInfo info)
    {
        if (_updateWindowTask is { IsCompleted: false }) return _updateWindowTask;
        return _updateWindowTask = RunSingleUpdateWindowAsync(info);
    }

    private static async Task<UpdateOutcome> RunSingleUpdateWindowAsync(UpdateInfo info)
    {
        var desktop = Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var main = desktop?.MainWindow as MainWindow;
        if (main?.DataContext is MainViewModel vm)
        {
            if (!vm.FlushSettings()) return UpdateOutcome.Continue;
            var preserved = vm.SaveSession();
            if ((!vm.Settings.RestoreTabs || !preserved) && !await vm.ConfirmExitAsync()) return UpdateOutcome.Continue;
        }
        var wasEnabled = main?.IsEnabled ?? false;
        if (main is not null) main.IsEnabled = false;
        try
        {
            var win = new UpdateWindow(UpdateSvc.Value, info);
#if DEBUG
            // teste automatizado: aceita sozinho (só existe em build de desenvolvimento)
            if (Environment.GetEnvironmentVariable("LAZULI_UPDATE_AUTO") == "1")
                win.Opened += async (_, _) => await win.StartForTest();
#endif
            return await win.RunAsync();
        }
        finally { if (main is not null) main.IsEnabled = wasEnabled; }
    }

#if DEBUG
    // Só para desenvolvimento: renderiza fora da tela, salva PNG e fecha. Não rouba foco nem salva nada.
    private static void SetupOffscreenShot(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, MainViewModel vm, string path)
    {
        vm.PersistenceEnabled = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new PixelPoint(-30000, -30000);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Opened += async (_, _) =>
        {
            vm.EnsureLibrary();
            vm.OpenScriptCommand.Execute(vm.FilteredLibrary[2]);
            vm.OpenScriptCommand.Execute(vm.FilteredLibrary[1]);

            // LAZULI_SHOT_VIEW = lista separada por vírgula: attach, open, tabs12, dirty, palette, menu, confirm,
            // drop, toast, search, rename, settingsN. Só para conferir o visual de cada estado.
            var views = (Environment.GetEnvironmentVariable("LAZULI_SHOT_VIEW") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            bool Has(string v) => views.Contains(v);
            if (Has("tabs12")) for (var i = 0; i < 12; i++) vm.NewTabCommand.Execute(null);
            if (Has("attach")) await vm.AttachCommand.ExecuteAsync(null);
            if (Has("open")) { vm.LibraryOpen = true; vm.ConsoleOpen = true; }
            if (Has("clients"))
            {
                vm.ClientsOpen = true;
                await vm.RefreshClientsNowCommand.ExecuteAsync(null);
                if (vm.Clients.Count > 0) vm.Clients[0].IsSelected = true;
            }
            if (Has("killarmed")) { _ = vm.KillAllCommand.ExecuteAsync(null); await Task.Delay(500); }
            if (Has("dirty") || Has("confirm")) { var t = vm.Tabs[1]; t.Content += "-- editado\n"; }
            await vm.RunCommand.ExecuteAsync(null);
            if (Has("diskconflict")) { vm.DiskConflictText = "“loops.lua” was changed by another program. Overwrite it with this tab, or reload it and lose the changes made here?"; vm.DiskConflictOpen = true; }
            if (Has("attaching")) vm.IsAttaching = true;
            if (Has("collapsed")) vm.Settings.SidebarCollapsed = true;
            if (Has("palette")) vm.OpenPalette();
            if (Has("menu")) vm.OpenTabMenu(vm.Tabs[1], 170, 46);
            if (Has("confirm")) vm.CloseTabCommand.Execute(vm.Tabs[1]);
            if (Has("drop")) vm.DropHint = true;
            if (Has("version") || Has("versionbusy"))
            {
                vm.VersionTitle = "Version mismatch";
                vm.VersionText = "Your Roblox client (version-1a2b3c4d5e6f7a8b) isn't supported by this build.\n\nSupported client: version-2c6fd5e09aaf4cfa";
                vm.VersionPrimaryLabel = "Install supported version";
                vm.VersionCanPrimary = true;
                if (Has("versionbusy")) { vm.VersionBusy = true; vm.VersionProgress = 42; vm.VersionProgressText = "Downloading… 95 of 226 MB"; }
                vm.VersionOpen = true;
            }
            if (Has("toast")) vm.ShowToast("Saved · loops.lua");
            if (Has("search")) window.OpenSearch();
            if (Has("rename")) vm.BeginRenameCommand.Execute(vm.Tabs[1]);
            if (Has("home")) { vm.HomeOpen = true; await vm.RefreshHomeCommand.ExecuteAsync(null); await Task.Delay(300); }

            if (Has("hub")) { vm.ShowHubCommand.Execute(null); await Task.Delay(4000); }
            if (Has("autoexec")) vm.ShowAutoExecCommand.Execute(null);

            Window target = window;
            if (Has("splash"))
            {
                var sp = new SplashWindow
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-30000, -30000), ShowActivated = false,
                };
                sp.Show();
                target = sp;
            }
            if (views.FirstOrDefault(v => v.StartsWith("update")) is { } uview)
            {
                var info = new UpdateInfo(new Version(0, 2, 0), uview == "updatemandatory",
                    ["Automatic update check on startup", "Centered status bar and smoother hover", "Faster animations"],
                    new Uri("https://example.invalid/x.zip"), new string('a', 64), 52_900_000, "2026-11-21");
                var uw = new UpdateWindow(new UpdateService(), info)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-30000, -30000), ShowActivated = false,
                };
                uw.Show();
                uw.Preview(uview);
                target = uw;
            }
            if (views.FirstOrDefault(v => v.StartsWith("settings")) is { } view)
            {
                vm.SettingsOpen = true;
                if (int.TryParse(view.AsSpan("settings".Length), out var page)) window.SettingsPanel.ShowPage(page);
            }
            await Task.Delay(1200);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var size = new PixelSize((int)target.Bounds.Width, (int)target.Bounds.Height);
                using var bmp = new RenderTargetBitmap(size);
                bmp.Render(target);
                bmp.Save(path, PngBitmapEncoderOptions.Default);
            });
            desktop.Shutdown();
        };
    }
#endif
}
