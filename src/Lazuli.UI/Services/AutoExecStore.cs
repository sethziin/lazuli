using System.Text;

namespace Lazuli.UI.Services;

/// <summary>Um script da pasta Autoexec.</summary>
public sealed record AutoExecFile(string Name, string Path);

/// <summary>
/// A pasta Autoexec: arquivos .lua/.luau/.txt do nível de cima, em ordem alfabética (use prefixos como "01-" para controlar a ordem).
/// Só lê; nunca segue links simbólicos, ignora arquivos grandes demais e devolve o texto só se for UTF-8 legível.
/// </summary>
public static class AutoExecStore
{
    public const long MaxBytes = 512 * 1024;
    private static readonly string[] Extensions = [".lua", ".luau", ".txt"];

    public static IReadOnlyList<AutoExecFile> List(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return [];
            return new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => Extensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase)
                            && !f.Attributes.HasFlag(FileAttributes.ReparsePoint) && !f.Attributes.HasFlag(FileAttributes.Hidden)
                            && f.Length > 0 && f.Length <= MaxBytes)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(f => new AutoExecFile(f.Name, f.FullName))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Texto do script, ou null (com o motivo em <paramref name="error"/>) se não deu para ler.</summary>
    public static string? Read(string path, out string? error)
    {
        error = null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) { error = "file is gone"; return null; }
            if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) { error = "links aren't accepted"; return null; }
            if (fi.Length > MaxBytes) { error = $"larger than {MaxBytes / 1024} KB"; return null; }
            var bytes = File.ReadAllBytes(path);
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return text.TrimStart('﻿');
        }
        catch (DecoderFallbackException) { error = "not valid UTF-8 text"; return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; return null; }
    }
}
