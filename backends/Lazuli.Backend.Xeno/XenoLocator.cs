using System.IO.Compression;

namespace Lazuli.XenoBackend;

/// <summary>
/// Acha o Xeno oficial (xeno.now) no PC, sem baixar nada e sem raspar site: o Xeno.dll é de terceiros e os antivírus o marcam como ferramenta de injeção,
/// então não vai dentro do Lazuli. O usuário baixa o pacote do site oficial; aqui procuramos a pasta extraída ou o .zip em lugares comuns,
/// conferimos o SHA-256 de cada arquivo contra as versões conhecidas (<see cref="Xeno.KnownDllHashes"/>) e guardamos uma cópia conferida na pasta de dados do backend.
/// </summary>
internal static class XenoLocator
{
    internal sealed record Result(string? DllPath, string Version, string Message, bool IsError);

    public static string StoreDir(string dataDir) => Path.Combine(dataDir, "dll");

    private static IEnumerable<string> RequiredNames => Xeno.KnownNativeHashes.Keys.Prepend(Xeno.DllName);

    /// <summary>true se a pasta tem o Xeno.dll conhecido e todos os nativos com hash conferido.</summary>
    internal static bool IsVerifiedFolder(string dir, out string version)
    {
        version = "";
        try
        {
            var dll = Path.Combine(dir, Xeno.DllName);
            if (!File.Exists(dll) || Xeno.KnownVersionOf(dll) is not { } v) return false;
            foreach (var (name, hash) in Xeno.KnownNativeHashes)
            {
                var p = Path.Combine(dir, name);
                if (!File.Exists(p) || !Xeno.HashOf(p).Equals(hash, StringComparison.OrdinalIgnoreCase)) return false;
            }
            version = v;
            return true;
        }
        catch { return false; }
    }

    /// <summary>Lugares onde o usuário costuma deixar o Xeno extraído.</summary>
    internal static IEnumerable<string> DefaultFolderCandidates(string backendDir)
    {
        yield return backendDir; // canal de desenvolvimento: arquivos ao lado do plugin
        string Env(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var local = Env(Environment.SpecialFolder.LocalApplicationData);
        foreach (var f in new[]
        {
            Path.Combine(local, "Xeno"), Path.Combine(local, "Programs", "Xeno"), Path.Combine(Env(Environment.SpecialFolder.ApplicationData), "Xeno"),
            Path.Combine(Env(Environment.SpecialFolder.ProgramFiles), "Xeno"), Path.Combine(Env(Environment.SpecialFolder.ProgramFilesX86), "Xeno"),
        }) yield return f;
        foreach (var root in DefaultSearchRoots())
            foreach (var d in SafeDirs(root).Where(d => Path.GetFileName(d).Contains("xeno", StringComparison.OrdinalIgnoreCase)))
            {
                yield return d;
                foreach (var sub in SafeDirs(d)) yield return sub; // zip extraído com uma pasta dentro
            }
    }

    internal static IEnumerable<string> DefaultSearchRoots()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return [Path.Combine(user, "Downloads"), Path.Combine(user, "Desktop"), Path.Combine(user, "Documents")];
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).ToList() : []; }
        catch { return []; }
    }

    private static IEnumerable<string> SafeZips(string dir)
    {
        try
        {
            return Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir, "*.zip").Where(f => Path.GetFileName(f).Contains("xeno", StringComparison.OrdinalIgnoreCase)).ToList()
                : [];
        }
        catch { return []; }
    }

    /// <summary>
    /// Devolve o caminho de um Xeno.dll conferido, pronto para carregar. Ordem: cópia conferida já guardada, pastas conhecidas, .zip em Downloads/Desktop/Documents.
    /// <paramref name="folders"/> / <paramref name="zipRoots"/> existem para teste; no uso normal ficam null.
    /// </summary>
    public static Result Resolve(string backendDir, string dataDir, IEnumerable<string>? folders = null, IEnumerable<string>? zipRoots = null)
    {
        var store = StoreDir(dataDir);
        if (IsVerifiedFolder(store, out var cachedVersion))
            return new(Path.Combine(store, Xeno.DllName), cachedVersion, "", false);

        var unknown = new List<string>();
        foreach (var dir in (folders ?? DefaultFolderCandidates(backendDir)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (IsVerifiedFolder(dir, out var v))
                {
                    Install(store, name => File.OpenRead(Path.Combine(dir, name)));
                    return new(Path.Combine(store, Xeno.DllName), v, $"Found Xeno {v} in {dir}.", false);
                }
                var dll = Path.Combine(dir, Xeno.DllName);
                if (File.Exists(dll)) unknown.Add(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { /* pasta ilegível: tenta a próxima */ }
        }

        foreach (var root in zipRoots ?? DefaultSearchRoots())
            foreach (var zip in SafeZips(root))
            {
                try
                {
                    var v = TryInstallFromZip(zip, store);
                    if (v is not null) return new(Path.Combine(store, Xeno.DllName), v, $"Installed Xeno {v} from {Path.GetFileName(zip)}.", false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { /* zip ilegível ou em uso */ }
            }

        var hint = "Lazuli doesn't include Xeno (it's a third-party tool). Download the official Xeno from xeno.now, then press Attach again: "
                 + "Lazuli finds the .zip in Downloads, Desktop or Documents (or the extracted folder) and checks it before using it.";
        if (unknown.Count > 0)
            hint = $"Found Xeno.dll in {unknown[0]}, but it isn't a version Lazuli has verified (or its other files are missing or changed). "
                 + "Download the current official Xeno from xeno.now, or update Lazuli if a newer Xeno is supported.";
        return new(null, "", hint, true);
    }

    /// <summary>Copia os arquivos de uma pasta já conferida para a pasta guardada (por arquivo temporário, depois renomeia).</summary>
    private static void Install(string store, Func<string, Stream> open)
    {
        Directory.CreateDirectory(store);
        foreach (var name in RequiredNames)
        {
            var dest = Path.Combine(store, name); var tmp = dest + ".part";
            using (var src = open(name)) using (var dst = File.Create(tmp)) src.CopyTo(dst);
            File.Move(tmp, dest, overwrite: true);
        }
        if (!IsVerifiedFolder(store, out _)) throw new InvalidDataException("copy didn't verify");
    }

    /// <summary>Lê só os arquivos esperados do .zip (nunca extrai caminhos do zip), confere os hashes e instala. null = o zip não é um Xeno conhecido.</summary>
    private static string? TryInstallFromZip(string zipPath, string store)
    {
        if (new FileInfo(zipPath).Length > 100L * 1024 * 1024) return null;
        using var zip = ZipFile.OpenRead(zipPath);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
            if (!string.IsNullOrEmpty(e.Name) && RequiredNames.Contains(e.Name, StringComparer.OrdinalIgnoreCase) && e.Length < 64L * 1024 * 1024)
                entries.TryAdd(e.Name, e); // se houver duas cópias do mesmo nome, vale a primeira; o hash decide
        if (RequiredNames.Any(n => !entries.ContainsKey(n))) return null;

        var tmpDir = store + ".staging";
        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        Directory.CreateDirectory(tmpDir);
        try
        {
            foreach (var n in RequiredNames)
            {
                var p = Path.Combine(tmpDir, n);
                using (var src = entries[n].Open()) using (var dst = File.Create(p)) src.CopyTo(dst);
            }
            if (!IsVerifiedFolder(tmpDir, out var version)) return null;
            Install(store, n => File.OpenRead(Path.Combine(tmpDir, n)));
            return version;
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }
}
