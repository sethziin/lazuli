using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lazuli.UI.Services;

/// <summary>
/// Informações de versão só para MOSTRAR ao usuário (nada aqui decide segurança, caminho ou o que é executado):
/// a versão atual (LIVE) do Roblox, pela API do próprio Roblox, e o que o rastreador comunitário weao.xyz diz de cada executor.
/// Só leitura; nenhum dado nosso é enviado. O resultado fica em cache por 10 minutos (o rastreador pede para não consultar em excesso)
/// e qualquer falha (sem rede, 429, formato inesperado) vira "não sei", nunca um erro.
/// </summary>
public static partial class RobloxIntel
{
    private const string LiveUrl = "https://clientsettings.roblox.com/v2/client-version/WindowsPlayer/channel/LIVE";
    private const string TrackerUrl = "https://weao.xyz/api/status/exploits";
    private const int MaxBytes = 512 * 1024;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    /// <summary>O que o rastreador diz de um executor (todos os campos validados).</summary>
    public sealed record Tracker(string Title, string Version, string? RobloxVersion, bool? Updated, string? UpdatedDate);

    [GeneratedRegex("^version-[0-9a-f]{16}$", RegexOptions.IgnoreCase)] private static partial Regex RobloxVersionRx();
    [GeneratedRegex(@"^[0-9A-Za-z.\-+]{1,24}$")] private static partial Regex ShortVersionRx();

    private static readonly HttpClient RobloxHttp = Create(null);
    // o weao.xyz documenta este User-Agent como obrigatório para serviços de terceiros
    private static readonly HttpClient TrackerHttp = Create("WEAO-3PService");

    private static HttpClient Create(string? userAgent)
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return h;
    }

    private static readonly object CacheLock = new();
    private static (DateTime At, string? Live)? _live;
    private static (DateTime At, string Json)? _tracker;

    private static async Task<string?> GetAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is > MaxBytes) return null;
            await using var s = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[MaxBytes + 1]; var n = 0;
            while (n < buf.Length) { var r = await s.ReadAsync(buf.AsMemory(n), ct); if (r <= 0) break; n += r; }
            return n > MaxBytes ? null : System.Text.Encoding.UTF8.GetString(buf, 0, n);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { return null; }
    }

    /// <summary>Versão LIVE do Roblox para Windows ("version-xxxxxxxxxxxxxxxx"), pela API oficial. null = não leu.</summary>
    public static async Task<string?> LiveVersionAsync(CancellationToken ct)
    {
        lock (CacheLock) if (_live is { } c && DateTime.UtcNow - c.At < CacheFor) return c.Live;
        var live = ParseLive(await GetAsync(RobloxHttp, LiveUrl, ct));
        if (live is not null) lock (CacheLock) _live = (DateTime.UtcNow, live); // não guarda falha
        return live;
    }

    /// <summary>O que o weao.xyz diz do executor de nome <paramref name="title"/> (ex.: "Solara"). null = sem rede ou não listado.</summary>
    public static async Task<Tracker?> TrackerAsync(string title, CancellationToken ct)
    {
        string? json;
        lock (CacheLock) json = _tracker is { } c && DateTime.UtcNow - c.At < CacheFor ? c.Json : null;
        if (json is null)
        {
            json = await GetAsync(TrackerHttp, TrackerUrl, ct);
            if (json is not null) lock (CacheLock) _tracker = (DateTime.UtcNow, json);
        }
        return ParseTracker(json, title);
    }

    internal static string? ParseLive(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("clientVersionUpload", out var v) || v.ValueKind != JsonValueKind.String) return null;
            var s = v.GetString();
            return s is not null && RobloxVersionRx().IsMatch(s) ? s.ToLowerInvariant() : null;
        }
        catch (JsonException) { return null; }
    }

    internal static Tracker? ParseTracker(string? json, string title)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(title)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                if (Str(e, "title") is not { } t || !t.Equals(title, StringComparison.OrdinalIgnoreCase)) continue;
                if (e.TryGetProperty("platform", out var pl) && pl.ValueKind == JsonValueKind.String && !string.Equals(pl.GetString(), "Windows", StringComparison.OrdinalIgnoreCase)) continue;
                var version = Str(e, "version");
                if (version is null || !ShortVersionRx().IsMatch(version)) continue;
                var rbx = Str(e, "rbxversion");
                bool? updated = null;
                if (e.TryGetProperty("updateStatus", out var us) && (us.ValueKind == JsonValueKind.True || us.ValueKind == JsonValueKind.False)) updated = us.GetBoolean();
                var date = Str(e, "updatedDate");
                return new Tracker(t, version, rbx is not null && RobloxVersionRx().IsMatch(rbx) ? rbx.ToLowerInvariant() : null, updated,
                    date is { Length: <= 40 } ? date : null);
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string? Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
