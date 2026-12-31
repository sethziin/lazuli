using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lazuli.UI.Services;

/// <summary>Uma entrada num servidor, lida do log do Roblox.</summary>
public sealed record RobloxJoin(DateTime Time, long PlaceId, string JobId, long? UniverseId);

/// <summary>Nome, criador e ícone de um jogo (API pública do Roblox, com cache em disco).</summary>
public sealed record RobloxGameInfo(long UniverseId, string Name, string Creator, long Playing, string? IconPath);

/// <summary>
/// Jogos recentes do Roblox, lidos dos logs locais (%LOCALAPPDATA%\Roblox\logs): cada entrada num servidor gera
/// "! Joining game '&lt;jobId&gt;' place &lt;placeId&gt;" e "game_join_loadtime: placeid:…, universeid:…".
/// Nada é enviado a lugar nenhum para isso; só o nome/ícone do jogo vêm da API pública do Roblox (por id do jogo).
/// </summary>
public static partial class RobloxRecent
{
    [GeneratedRegex(@"^(?<ts>\S+?),.*! Joining game '(?<job>[0-9a-fA-F-]{36})' place (?<place>\d+)")]
    private static partial Regex JoinLine();

    [GeneratedRegex(@"placeid:(?<place>\d+),.*?universeid:(?<uni>\d+)")]
    private static partial Regex UniverseLine();

    private static string LogDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");

    private sealed record ParsedLog(long Length, List<RobloxJoin> Joins, Dictionary<long, long> Universes);
    private static readonly object CacheGate = new();
    private static Dictionary<string, ParsedLog> _parsed = [];

    /// <summary>Entradas mais recentes primeiro (só as do Player), no máximo <paramref name="max"/> logs lidos.</summary>
    public static List<RobloxJoin> ReadJoins(int max = 25)
    {
        lock (CacheGate) return ReadJoinsCore(max);
    }

    // Um log do mesmo tamanho não é relido (a Home confere a cada 15 s e os logs podem ter vários MB).
    private static List<RobloxJoin> ReadJoinsCore(int max)
    {
        var joins = new List<RobloxJoin>();
        if (!Directory.Exists(LogDir)) return joins;
        var parsed = new Dictionary<string, ParsedLog>();
        var universes = new Dictionary<long, long>();
        var files = new DirectoryInfo(LogDir).GetFiles("*_Player_*.log")
            .Where(f => !f.Name.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc).Take(max);
        foreach (var f in files)
        {
            try
            {
                // o Roblox mantém o log aberto: leitura compartilhada
                using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = fs.Length; // o tamanho listado pela pasta fica velho com o arquivo aberto; este é o real
                if (_parsed.TryGetValue(f.FullName, out var log) && log.Length == length) { Merge(log); continue; }
                log = new ParsedLog(length, [], []);
                using var sr = new StreamReader(fs);
                while (sr.ReadLine() is { } line)
                {
                    if (line.Contains("! Joining game", StringComparison.Ordinal))
                    {
                        var m = JoinLine().Match(line);
                        if (!m.Success || !long.TryParse(m.Groups["place"].Value, out var place)) continue;
                        var time = DateTime.TryParse(m.Groups["ts"].Value, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t.ToLocalTime() : f.LastWriteTime;
                        log.Joins.Add(new RobloxJoin(time, place, m.Groups["job"].Value, null));
                    }
                    else if (line.Contains("game_join_loadtime", StringComparison.Ordinal))
                    {
                        var m = UniverseLine().Match(line);
                        if (m.Success && long.TryParse(m.Groups["place"].Value, out var p) && long.TryParse(m.Groups["uni"].Value, out var u))
                            log.Universes[p] = u;
                    }
                }
                Merge(log);
            }
            catch { /* log em uso/apagado: pula */ }

            void Merge(ParsedLog log)
            {
                parsed[f.FullName] = log;
                joins.AddRange(log.Joins);
                foreach (var (place, universe) in log.Universes) universes[place] = universe;
            }
        }
        _parsed = parsed;
        return joins
            .Select(j => j with { UniverseId = universes.TryGetValue(j.PlaceId, out var u) ? u : null })
            .OrderByDescending(j => j.Time).ToList();
    }

    /// <summary>Abre o Roblox (tela inicial do app).</summary>
    public static void OpenRoblox() => Shell("roblox://");

    /// <summary>Entra no jogo; com <paramref name="jobId"/>, tenta o mesmo servidor (se ainda existir e tiver vaga).</summary>
    public static void Join(long placeId, string? jobId = null) =>
        Shell(jobId is { Length: > 0 }
            ? $"roblox://experiences/start?placeId={placeId}&gameInstanceId={jobId}"
            : $"roblox://experiences/start?placeId={placeId}");

    private static void Shell(string uri) => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();
}

/// <summary>Busca nome/criador/jogadores e o ícone de um universo. Cache: dados por 1 h, ícone por 7 dias.</summary>
public static class RobloxGames
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return h;
    }

    private static string Dir => Path.Combine(Storage.CacheDir, "games");

    private static async Task<string> SmallResponseAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await BoundedHttp.ReadTextAsync(response.Content, 256 * 1024, timeout.Token);
    }

    public static async Task<long?> UniverseOfAsync(long placeId, CancellationToken ct)
    {
        var file = Path.Combine(Dir, $"place-{placeId}.txt");
        try { if (File.Exists(file) && long.TryParse(AtomicFile.ReadText(file, 64), out var cached) && cached > 0) return cached; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            using var doc = JsonDocument.Parse(await SmallResponseAsync($"https://apis.roblox.com/universes/v1/places/{placeId}/universe", ct));
            if (doc.RootElement.TryGetProperty("universeId", out var u) && u.TryGetInt64(out var id))
            {
                try { AtomicFile.WriteText(file, id.ToString(CultureInfo.InvariantCulture), keepBackup: false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return id;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return null;
    }

    public static async Task<RobloxGameInfo?> GetAsync(long universeId, CancellationToken ct)
    {
        var json = Path.Combine(Dir, $"{universeId}.json");
        var icon = Path.Combine(Dir, $"{universeId}.png");

        RobloxGameInfo? info = null;
        if (File.Exists(json))
            try { info = JsonSerializer.Deserialize<RobloxGameInfo>(AtomicFile.ReadText(json, 256 * 1024)); } catch { }
        if (info is not null && (info.Name is null || info.Creator is null)) info = null;

        if (info is null || File.GetLastWriteTimeUtc(json) < DateTime.UtcNow.AddHours(-1))
        {
            try
            {
                using var doc = JsonDocument.Parse(await SmallResponseAsync($"https://games.roblox.com/v1/games?universeIds={universeId}", ct));
                var g = doc.RootElement.GetProperty("data")[0];
                info = new RobloxGameInfo(universeId,
                    g.GetProperty("name").GetString() ?? "",
                    g.TryGetProperty("creator", out var c) && c.TryGetProperty("name", out var cn) ? cn.GetString() ?? "" : "",
                    g.TryGetProperty("playing", out var pl) && pl.TryGetInt64(out var n) ? n : 0,
                    null);
                AtomicFile.WriteText(json, JsonSerializer.Serialize(info), keepBackup: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* sem rede: fica com o cache, se houver */ }
        }
        if (info is null) return null;

        if (!File.Exists(icon) || File.GetLastWriteTimeUtc(icon) < DateTime.UtcNow.AddDays(-7))
        {
            try
            {
                using var doc = JsonDocument.Parse(await SmallResponseAsync(
                    $"https://thumbnails.roblox.com/v1/games/icons?universeIds={universeId}&size=256x256&format=Png&isCircular=false", ct));
                var url = doc.RootElement.GetProperty("data")[0].GetProperty("imageUrl").GetString();
                if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    using var response = await Http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    var bytes = await BoundedHttp.ReadBytesAsync(response.Content, 3_000_000, timeout.Token);
                    Directory.CreateDirectory(Dir);
                    var temp = icon + "." + Guid.NewGuid().ToString("N") + ".part";
                    try { await File.WriteAllBytesAsync(temp, bytes, ct); File.Move(temp, icon, overwrite: true); }
                    finally { try { File.Delete(temp); } catch { } }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return info with { IconPath = File.Exists(icon) ? icon : null };
    }
}
