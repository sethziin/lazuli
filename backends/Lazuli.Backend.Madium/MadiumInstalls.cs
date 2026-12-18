using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lazuli.MadiumBackend;

/// <summary>
/// Acha o Roblox que o Madium patchou, sem rede e sem tocar em nada (só lê). O Madium troca o RobloxPlayerBeta.dll por um dele,
/// guarda o original como RobloxPlayerBeta_old.dll e põe Madium.dll e cache.bin ao lado do exe, dentro de %LOCALAPPDATA%\Roblox\Versions\version-*.
/// A versão que ele suporta fica em %LOCALAPPDATA%\Madium\install-state.json ("robloxVersion").
/// </summary>
internal static class MadiumInstalls
{
    private static readonly Regex VersionRx = new("^version-[0-9a-f]{16}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string VersionsDir => Path.Combine(Local, "Roblox", "Versions");
    public static string StatePath => Path.Combine(Local, "Madium", "install-state.json");

    public static bool IsValidVersion(string? v) => v is not null && VersionRx.IsMatch(v);

    /// <summary>Esta pasta é um Roblox patchado pelo Madium? (os três arquivos que o patch deixa)</summary>
    public static bool IsPatchedDir(string? dir)
    {
        try
        {
            return !string.IsNullOrEmpty(dir)
                && File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe"))
                && File.Exists(Path.Combine(dir, "Madium.dll"))
                && File.Exists(Path.Combine(dir, "RobloxPlayerBeta_old.dll"));
        }
        catch { return false; }
    }

    /// <summary>Versão que o Madium instalado diz suportar, ou a pasta patchada mais recente, ou null.</summary>
    public static string? SupportedVersion(string? versionsDir = null, string? statePath = null)
    {
        try
        {
            var state = statePath ?? StatePath;
            if (File.Exists(state) && new FileInfo(state).Length < 64 * 1024)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(state));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("robloxVersion", out var v) && v.ValueKind == JsonValueKind.String
                    && IsValidVersion(v.GetString()))
                    return v.GetString()!.ToLowerInvariant();
            }
        }
        catch { /* arquivo ilegível: cai no plano B */ }
        return NewestPatched(versionsDir ?? VersionsDir);
    }

    /// <summary>Pasta patchada mais recente (pela data do Madium.dll) em <paramref name="versionsDir"/>.</summary>
    public static string? NewestPatched(string versionsDir)
    {
        try
        {
            if (!Directory.Exists(versionsDir)) return null;
            return Directory.EnumerateDirectories(versionsDir)
                .Where(d => IsValidVersion(Path.GetFileName(d)) && IsPatchedDir(d))
                .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "Madium.dll")))
                .Select(d => Path.GetFileName(d).ToLowerInvariant())
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>Pasta dessa versão, se existir e estiver patchada; senão null.</summary>
    public static string? FindInstall(string version, string? versionsDir = null)
    {
        if (!IsValidVersion(version)) return null;
        var dir = Path.Combine(versionsDir ?? VersionsDir, version);
        return IsPatchedDir(dir) ? dir : null;
    }
}
