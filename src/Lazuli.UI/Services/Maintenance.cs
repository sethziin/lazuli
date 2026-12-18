using System.Diagnostics;

namespace Lazuli.UI.Services;

/// <summary>
/// Faxina de arquivos temporários da própria máquina do usuário: o que o Lazuli/o backend criam em disco para
/// funcionar (cache de ícones/nomes de jogos, dados baixados do backend, a pasta de trabalho com o log da DLL) e o
/// histórico de logs do Roblox. NÃO toca nos scripts do usuário, nas configurações do app, nem no plugin instalado.
/// Cada item é apagado em try/catch: o que estiver em uso (ex.: a DLL já carregada) é pulado, não quebra o resto.
/// </summary>
public static class Maintenance
{
    private const string RobloxProcess = "RobloxPlayerBeta";

    public sealed record CleanResult(int Files, long Bytes)
    {
        public string Human => Bytes >= 1048576 ? $"{Bytes / 1048576.0:0.#} MB"
            : Bytes >= 1024 ? $"{Bytes / 1024.0:0} KB" : $"{Bytes} B";
    }

    /// <summary>Apaga os arquivos que o Lazuli e o backend criaram para funcionar (mantém scripts e configurações).</summary>
    public static CleanResult CleanAppData()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        var targets = new List<string> { Storage.CacheDir, Storage.BackendDataRoot };
        if (exeDir is not null) targets.Add(Path.Combine(exeDir, "bin")); // CHRS/PLTBL/DLCTBL_FRTS/DEBUG.txt e DLLs copiadas
        return ClearAll(targets);
    }

    /// <summary>Apaga o histórico de logs do Roblox (onde ficam os jogos e servidores por onde o usuário passou).</summary>
    public static CleanResult CleanRobloxHistory()
    {
        var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");
        return ClearAll([logs]);
    }

    /// <summary>Fecha o Roblox, faz as duas limpezas e reabre o Roblox do zero.</summary>
    public static CleanResult StartRobloxClean()
    {
        CloseRoblox();
        var a = CleanRobloxHistory();
        var b = CleanAppData();
        RobloxRecent.OpenRoblox();
        return new CleanResult(a.Files + b.Files, a.Bytes + b.Bytes);
    }

    public static bool RobloxRunning
    {
        get
        {
            var ps = Process.GetProcessesByName(RobloxProcess);
            foreach (var p in ps) p.Dispose();
            return ps.Length > 0;
        }
    }

    private static void CloseRoblox()
    {
        foreach (var p in Process.GetProcessesByName(RobloxProcess))
            using (p)
                try { p.Kill(); p.WaitForExit(3000); } catch { }
    }

    /// <summary>Esvazia o conteúdo das pastas (mantém a pasta em si); conta e soma só o que conseguiu apagar.</summary>
    internal static CleanResult ClearAll(IEnumerable<string> dirs)
    {
        var files = 0;
        long bytes = 0;
        foreach (var dir in dirs)
        {
            string root;
            try
            {
                root = Path.GetFullPath(dir);
                SafePaths.EnsureNoLinks(root);
                if (!Directory.Exists(root)) continue;
            }
            catch { continue; }

            var pending = new Stack<string>();
            var visited = new List<string>();
            pending.Push(root);
            while (pending.TryPop(out var current))
            {
                string[] entries;
                try
                {
                    EnsureCleanupPath(current, root);
                    entries = Directory.GetFileSystemEntries(current);
                }
                catch { continue; }
                visited.Add(current);
                foreach (var entry in entries)
                {
                    try
                    {
                        EnsureCleanupPath(entry, root);
                        if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                        {
                            pending.Push(entry);
                            continue;
                        }
                        var len = new FileInfo(entry).Length;
                        EnsureCleanupPath(entry, root);
                        File.SetAttributes(entry, FileAttributes.Normal);
                        File.Delete(entry);
                        files++; bytes += len;
                    }
                    catch { /* link, arquivo em uso ou sem permissão: pula */ }
                }
            }
            // Apenas diretórios vazios já visitados; nunca remove a raiz nem segue um link.
            for (var i = visited.Count - 1; i >= 0; i--)
            {
                var sub = visited[i];
                if (sub == root) continue;
                try { EnsureCleanupPath(sub, root); Directory.Delete(sub, recursive: false); }
                catch { /* ainda contém arquivos, virou link ou está em uso */ }
            }
        }
        return new CleanResult(files, bytes);
    }

    private static void EnsureCleanupPath(string path, string root)
    {
        SafePaths.EnsureNoLinks(path, root);
        // Também recusa uma raiz cujo ancestral seja uma junction ou um link.
        SafePaths.EnsureNoLinks(root);
    }
}
