using Avalonia;
using Avalonia.Win32;
using System.Diagnostics;
using Lazuli.UI.Services;

namespace Lazuli.UI;

internal static class Program
{
    private static AppSettings? _settings;

    /// <summary>Configurações lidas uma vez, cedo: o modo de desempenho decide o renderizador antes de iniciar o Avalonia.</summary>
    public static AppSettings EarlySettings => _settings ??= Storage.LoadSettings();

    /// <summary>true quando o app está usando renderização por software (modo leve).</summary>
    public static bool UsingSoftware { get; private set; }
    public static bool UiReady { get; private set; }
    private static bool _previousStartupFailed;
    private static string StartupMarker => Path.Combine(Storage.LocalRoot, ".startup-pending");
    private static bool IsTestRun => Environment.GetEnvironmentVariable("LAZULI_SHOT") is { Length: > 0 }
        || Environment.GetEnvironmentVariable("LAZULI_SELFTEST") is { Length: > 0 }
        || Environment.GetEnvironmentVariable("LAZULI_EDITTEST") == "1"
        || Environment.GetEnvironmentVariable("LAZULI_PREVIEW") == "1";

    [STAThread]
    public static void Main(string[] args)
    {
        // exe de lançamento aberto fora da pasta de instalação: instala em %LOCALAPPDATA%\Programs\Lazuli e abre a cópia instalada
        if (Installer.TryRelocate(args)) return;
        CrashLog.Hook();
        CrashLog.Trace($"início pid={Environment.ProcessId} args=[{string.Join(' ', args)}]");
        // aberto por uma atualização: espera o processo anterior terminar antes de mexer em configurações/arquivos
        Updates.UpdateService.WaitForPreviousInstance(args);
        CrashLog.Trace("espera do processo anterior terminou");
        // Debug preview is isolated and uses an in-memory settings/library instance,
        // so it can run beside the user's normal window for side-by-side testing.
        if (Environment.GetEnvironmentVariable("LAZULI_PREVIEW") != "1"
            && !SingleInstance.TryAcquire(waitForPrevious: args.Contains("--wait-pid")))
        { CrashLog.Trace("já havia outra instância: saindo"); return; } // a janela existente veio para a frente
        CrashLog.Trace("instância única adquirida");
        if (!IsTestRun) Storage.MigrateLegacyData();
        if (!Prerequisites.EnsureReady()) return;
        if (RelaunchElevatedIfNeeded(args)) { CrashLog.Trace("relançado como administrador: saindo"); return; }
        if (!IsTestRun)
        {
            if (!Updates.FileDeployment.TryRecover(Updates.AppInfo.AppDir, out var repairError))
                CrashLog.Write("startup recovery", new IOException(repairError));
            _previousStartupFailed = File.Exists(StartupMarker);
            try { AtomicFile.WriteText(StartupMarker, Environment.ProcessId.ToString(), keepBackup: false); }
            catch (Exception ex) { CrashLog.Write("startup health record", ex); }
        }
        if (Environment.GetEnvironmentVariable("LAZULI_PREVIEW") != "1") Installer.CleanStalePluginFiles();
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        catch (Exception ex)
        {
            CrashLog.Write("inicialização", ex);
            if (ShouldRetryInSoftware(UiReady, UsingSoftware, args.Contains("--software-retry")) && TrySoftwareRestart(args)) return;
            Prerequisites.ShowStartupFailure("Lazuli couldn't start. Please send the error log to support:\n" + CrashLog.FilePath);
        }
    }

    internal static bool ShouldRetryInSoftware(bool uiReady, bool usingSoftware, bool alreadyRetried) =>
        !uiReady && !usingSoftware && !alreadyRetried;

    public static void MarkUiReady()
    {
        if (UiReady) return;
        UiReady = true;
        if (IsTestRun) return;
        try { File.Delete(StartupMarker); } catch { }
        Updates.UpdateService.CleanupLeftovers();
    }

    private static bool TrySoftwareRestart(string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(Updates.AppInfo.ExePath)
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Updates.AppInfo.AppDir };
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--wait-pid") { i++; continue; }
                start.ArgumentList.Add(args[i]);
            }
            start.ArgumentList.Add("--software-retry"); start.ArgumentList.Add("--wait-pid");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.Environment["LAZULI_RENDER"] = "software";
            using var child = Process.Start(start);
            return child is not null;
        }
        catch (Exception ex) { CrashLog.Write("software renderer restart", ex); return false; }
    }

    /// <summary>
    /// Se o backend escolhido exige administrador e o app não está elevado, abre outra cópia elevada (um pedido do UAC) e este processo sai.
    /// Recusar o UAC não impede de abrir: o app segue sem elevação e o próprio backend avisa que falta permissão.
    /// </summary>
    private static bool RelaunchElevatedIfNeeded(string[] args)
    {
        try
        {
            if (Environment.GetEnvironmentVariable("LAZULI_SHOT") is { Length: > 0 }
                || Environment.GetEnvironmentVariable("LAZULI_SELFTEST") is { Length: > 0 }
                || Environment.GetEnvironmentVariable("LAZULI_EDITTEST") == "1"
                || Environment.GetEnvironmentVariable("LAZULI_PREVIEW") == "1") return false;
            var pick = Backends.BackendHost.Pick(EarlySettings.BackendId, Backends.BackendCatalog.Discover(Backends.BackendCatalog.DefaultRoot), []);
            if (pick is null) return false;
            var again = args.Contains(Backends.ElevationGate.ElevatedFlag);
            if (!Backends.ElevationGate.ShouldRelaunch(pick.Manifest.RequiresAdmin, Backends.ElevationGate.IsAdmin(), again)) return false;
            CrashLog.Trace($"backend '{pick.Manifest.Id}' exige administrador: relançando elevado");
            return Backends.ElevationGate.TryRelaunchElevated(Updates.AppInfo.ExePath, Updates.AppInfo.AppDir, args);
        }
        catch (Exception ex) { CrashLog.Trace("relançar elevado falhou: " + ex.Message); return false; }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();

        // LAZULI_RENDER=software|gpu força o modo (testes); senão vale o modo de desempenho das configurações.
        var forced = Environment.GetEnvironmentVariable("LAZULI_RENDER");
        UsingSoftware = forced == "software" || (forced != "gpu" && (_previousStartupFailed || Perf.IsLite(EarlySettings)));
        if (UsingSoftware)
            builder = builder.With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] });
        return builder;
    }
}
