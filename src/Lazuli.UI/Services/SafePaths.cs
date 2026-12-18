namespace Lazuli.UI.Services;

/// <summary>Rejects existing links anywhere in a path before file operations.</summary>
internal static class SafePaths
{
    public static void EnsureNoLinks(string path, string? trustedRoot = null)
    {
        var root = trustedRoot is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedRoot));
        var full = Path.GetFullPath(path);
        if (root is not null && !full.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The path is outside the selected folder.");
        for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Symbolic links and junctions aren't accepted: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (current.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
    }

    public static IEnumerable<string> FilesWithoutLinks(string root) => FilesWithoutLinks(root, root);

    private static IEnumerable<string> FilesWithoutLinks(string root, string trustedRoot)
    {
        EnsureNoLinks(root, trustedRoot);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            EnsureNoLinks(entry, trustedRoot);
            if (Directory.Exists(entry))
            {
                foreach (var file in FilesWithoutLinks(entry, trustedRoot)) yield return file;
            }
            else yield return entry;
        }
    }
}
