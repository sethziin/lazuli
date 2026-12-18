using System.Text;

namespace Lazuli.UI.Services;

internal static class AtomicFile
{
    // The temporary file is on the same volume. A failed write leaves the original untouched.
    public static void WriteText(string path, string text, bool keepBackup = true)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                { writer.Write(text); writer.Flush(); }
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Choose the original file instead of a symbolic link.");
                if (keepBackup && File.Exists(path + ".bak") && (File.GetAttributes(path + ".bak") & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The backup path is a symbolic link. Choose another destination.");
                File.Replace(temp, path, keepBackup ? path + ".bak" : null, ignoreMetadataErrors: true);
            }
            else File.Move(temp, path);
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    public static string ReadText(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > maxBytes) throw new InvalidDataException("The file exceeds the supported size.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var result = new StringBuilder(); var buffer = new char[8192]; int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            if (result.Length + read > maxBytes) throw new InvalidDataException("The file exceeds the supported size.");
            result.Append(buffer, 0, read);
        }
        return result.ToString();
    }
}
