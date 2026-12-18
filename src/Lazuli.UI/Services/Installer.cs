using System.Diagnostics;
using System.Reflection;
using Lazuli.UI.Updates;

namespace Lazuli.UI.Services;

/// <summary>
/// Instalação por usuário, sem instalador: o Lazuli.exe de lançamento carrega o plugin do backend dentro de si
/// (recursos "plugin/...") e, ao ser aberto de qualquer outra pasta (Downloads, Área de Trabalho…), copia-se para
/// %LOCALAPPDATA%\Programs\Lazuli, extrai o plugin em backends\ e abre a cópia instalada. É o mesmo padrão de apps como
/// o VS Code e o Discord: em %LOCALAPPDATA% a pasta é gravável sem administrador, e é isso que permite a atualização automática.
/// Builds de desenvolvimento (sem o plugin embutido) nunca se mudam de lugar.
/// </summary>
internal static class Installer
{
    private const string ResourcePrefix = "plugin/";
    internal static string? StartupWarning { get; private set; }

    /// <summary>Pasta de instalação. LAZULI_INSTALL_DIR troca (testes).</summary>
    public static string InstallDir =>
        Environment.GetEnvironmentVariable("LAZULI_INSTALL_DIR") is { Length: > 0 } e
            ? e
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Lazuli");

    private static string[] PluginResources =>
        typeof(Installer).Assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).ToArray();

    /// <summary>
    /// Se este exe não está na pasta de instalação, instala e abre a cópia instalada (true = este processo deve sair).
    /// Qualquer falha devolve false: o app abre normalmente de onde está (modo portátil), sem perder nada.
    /// LAZULI_PORTABLE=1 desliga a instalação.
    /// </summary>
    public static bool TryRelocate(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LAZULI_PORTABLE") == "1") return false;
            var resources = PluginResources;
            if (resources.Length == 0) return false; // build de desenvolvimento
            var self = Environment.ProcessPath;
            if (self is null) return false;

            var installDir = Path.GetFullPath(InstallDir).TrimEnd('\\');
            if (string.Equals(Path.GetFullPath(Path.GetDirectoryName(self)!).TrimEnd('\\'), installDir, StringComparison.OrdinalIgnoreCase))
                return false; // já é a cópia instalada

            var target = Path.Combine(installDir, "Lazuli.exe");
            SafePaths.EnsureNoLinks(installDir, installDir);
            Directory.CreateDirectory(installDir);
            var installerLockPath = Path.Combine(installDir, ".installer.lock");
            SafePaths.EnsureNoLinks(installerLockPath, installDir);
            using var installerLock = new FileStream(installerLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

            var firstInstall = !File.Exists(target);
            var installed = firstInstall ? null : ReadVersion(target);
            // instala/atualiza só se não houver cópia, ou se esta for mais nova (a instalada pode ter se atualizado sozinha para algo mais novo)
            if (!IsRunning(target) && !FileDeployment.TryRecover(installDir, out var recoveryError))
                throw new UpdateException("Installation recovery failed: " + recoveryError);
            if (!IsRunning(target) && (installed is null || installed < AppInfo.Version
                || installed == AppInfo.Version && !EmbeddedPluginsMatch(installDir, resources)))
            {
                InstallBundle(installDir, self, stage => ExtractPlugin(stage, resources));
                if (firstInstall) CreateStartMenuShortcut(target);
            }

            var psi = new ProcessStartInfo(target) { UseShellExecute = true, WorkingDirectory = installDir };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            return p is not null;
        }
        catch (Exception ex) { CrashLog.Write("installation", ex); StartupWarning = "Lazuli could not install itself: " + ex.Message + " The editor can open here, but the embedded plugins were not installed."; return false; }
    }

    internal static void InstallBundle(string installDir, string sourceExe, Action<string> extract)
    {
        var stage = Path.Combine(installDir, ".update", "installer-" + Guid.NewGuid().ToString("N"));
        SafePaths.EnsureNoLinks(stage, installDir);
        try
        {
            Directory.CreateDirectory(stage);
            File.Copy(sourceExe, Path.Combine(stage, "Lazuli.exe"));
            extract(stage);
            var root = Path.Combine(stage, "backends");
            var discovery = Backends.BackendCatalog.Discover(root);
            if (discovery.Backends.Count == 0 || discovery.Problems.Count > 0)
                throw new UpdateException("Embedded plugins are missing or invalid.");
            foreach (var entry in discovery.Backends) Backends.BackendCatalog.VerifyIntegrity(entry);
            FileDeployment.Apply(stage, installDir, "Lazuli.exe");
        }
        finally { try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { } }
    }

    private static bool EmbeddedPluginsMatch(string installDir, string[] resources)
    {
        try
        {
            foreach (var name in resources)
            {
                if (!TryParsePluginResource(name, out var id, out var file)) return false;
                var path = Path.Combine(installDir, "backends", id, file);
                SafePaths.EnsureNoLinks(path, installDir);
                using var embedded = typeof(Installer).Assembly.GetManifestResourceStream(name)!;
                using var installed = File.OpenRead(path);
                if (!System.Security.Cryptography.SHA256.HashData(embedded).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(installed))) return false;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Apaga de backends\<id>\ os .dll e .deps.json que o backend.json NÃO lista (sobras de versões anteriores, como um plugin com nome antigo).
    /// A atualização só troca/adiciona arquivos, e o app recusa plugin com binário fora do manifesto, então sem isso uma sobra derrubaria o backend.
    /// </summary>
    public static void CleanStalePluginFiles()
    {
        try
        {
            var root = Path.Combine(Updates.AppInfo.AppDir, "backends");
            if (File.Exists(Path.Combine(Updates.AppInfo.AppDir, FileDeployment.RecoveryMarker))) return;
            if (!Directory.Exists(root)) return;
            SafePaths.EnsureNoLinks(root, Updates.AppInfo.AppDir);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                SafePaths.EnsureNoLinks(dir, root);
                var manifest = Path.Combine(dir, "backend.json");
                if (!File.Exists(manifest)) continue;
                SafePaths.EnsureNoLinks(manifest, root);
                var parsed = Backends.BackendManifest.Parse(File.ReadAllText(manifest));
                var listed = parsed.Files.Keys.Select(p => p.Replace('/', '\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(f);
                    if (listed.Contains(name) || name.Equals("backend.json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
                        try { File.Delete(f); } catch { }
                }
            }
        }
        catch { /* limpeza é só higiene: nunca impede de abrir */ }
    }

    /// <summary>
    /// Nome de recurso "plugin/&lt;id&gt;/&lt;arquivo&gt;" → (id, arquivo). Recusa id fora do padrão dos backends e nome de arquivo com caminho:
    /// o que vem do nome do recurso nunca escolhe uma pasta fora de backends\&lt;id&gt;\.
    /// </summary>
    internal static bool TryParsePluginResource(string name, out string id, out string file)
    {
        id = file = "";
        if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal)) return false;
        var parts = name[ResourcePrefix.Length..].Split('/');
        if (parts.Length != 2 || !Backends.BackendManifest.IsValidId(parts[0])) return false;
        if (parts[1].Length == 0 || parts[1] is "." or ".." || parts[1].IndexOfAny(['\\', ':', '/']) >= 0 || parts[1] != Path.GetFileName(parts[1])) return false;
        id = parts[0]; file = parts[1];
        return true;
    }

    /// <summary>Extrai todos os plugins embutidos para backends\&lt;id&gt;\ (um exe único leva Solara, Xeno e Madium).</summary>
    private static void ExtractPlugin(string installDir, string[] resources)
    {
        foreach (var name in resources)
        {
            if (!TryParsePluginResource(name, out var id, out var fileName)) throw new InvalidDataException("Invalid embedded plugin path.");
            var dir = Path.Combine(installDir, "backends", id);
            Directory.CreateDirectory(dir);
            using var s = typeof(Installer).Assembly.GetManifestResourceStream(name)!;
            using var fs = File.Create(Path.Combine(dir, fileName));
            s.CopyTo(fs);
        }
    }

    private static Version? ReadVersion(string exe)
    {
        try
        {
            var text = FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+', '-')[0];
            return Version.TryParse(text, out var v) ? v : null;
        }
        catch { return null; }
    }

    private static bool IsRunning(string exe)
    {
        foreach (var p in Process.GetProcessesByName("Lazuli"))
            using (p)
                try { if (string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true; } catch { }
        return false;
    }

    /// <summary>Atalho no Menu Iniciar (só na primeira instalação e só na instalação padrão, não nos testes).</summary>
    private static void CreateStartMenuShortcut(string target)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (Environment.GetEnvironmentVariable("LAZULI_INSTALL_DIR") is { Length: > 0 }) return;
            var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Lazuli.lnk");
            if (File.Exists(lnk)) return;
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic link = shell.CreateShortcut(lnk);
            link.TargetPath = target;
            link.WorkingDirectory = Path.GetDirectoryName(target);
            link.IconLocation = target + ",0";
            link.Description = "Lazuli";
            link.Save();
        }
        catch { /* o atalho é só conveniência */ }
    }
}
