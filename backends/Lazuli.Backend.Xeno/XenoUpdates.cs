using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lazuli.XenoBackend;

/// <summary>
/// Os dois arquivos de texto que o próprio app oficial do Xeno consulta (só leitura, nenhum dado nosso é enviado):
/// <c>version.txt</c> (versão mais nova do Xeno) e <c>supportedVersions.json</c> (versões do Roblox suportadas; a última é a mais nova).
/// Tudo é validado pelo formato e limitado em tamanho: o que vem da rede nunca vira caminho, comando ou texto sem filtro.
/// </summary>
internal static partial class XenoUpdates
{
    private const string BaseUrl = "https://x3no.pages.dev";
    private const int MaxBytes = 16 * 1024;

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return h;
    }

    [GeneratedRegex(@"^\d{1,3}\.\d{1,3}\.\d{1,3}$")] private static partial Regex VersionRx();
    [GeneratedRegex("^version-[0-9a-f]{16}$", RegexOptions.IgnoreCase)] private static partial Regex RobloxVersionRx();

    private static async Task<string?> GetSmallAsync(string path, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(BaseUrl + path, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is > MaxBytes) return null;
            await using var s = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[MaxBytes + 1]; var n = 0;
            while (n < buf.Length) { var r = await s.ReadAsync(buf.AsMemory(n), ct); if (r <= 0) break; n += r; }
            return n > MaxBytes ? null : System.Text.Encoding.UTF8.GetString(buf, 0, n);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { return null; }
    }

    /// <summary>Versão mais nova do Xeno segundo o site oficial, ou null (sem rede ou formato inesperado).</summary>
    public static async Task<string?> LatestVersionAsync(CancellationToken ct) =>
        ParseVersion(await GetSmallAsync("/version.txt", ct));

    /// <summary>Versões do Roblox que o Xeno suporta (nome da pasta), da mais antiga para a mais nova. Vazio se não leu.</summary>
    public static async Task<IReadOnlyList<string>> SupportedRobloxAsync(CancellationToken ct) =>
        ParseSupported(await GetSmallAsync("/supportedVersions.json", ct));

    internal static string? ParseVersion(string? text)
    {
        var t = text?.Trim();
        return t is not null && VersionRx().IsMatch(t) ? t : null;
    }

    internal static IReadOnlyList<string> ParseSupported(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            return doc.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => RobloxVersionRx().IsMatch(s)) // o primeiro item do site é "Content" (não é versão): descartado
                .Select(s => s.ToLowerInvariant())
                .ToList();
        }
        catch (JsonException) { return []; }
    }

    /// <summary>true se <paramref name="candidate"/> é uma versão maior que <paramref name="baseline"/>.</summary>
    internal static bool IsNewer(string candidate, string baseline) =>
        Version.TryParse(candidate, out var a) && Version.TryParse(baseline, out var b) && a > b;
}
