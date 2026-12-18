using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lazuli.MadiumBackend;

/// <summary>
/// Faz o que o app do Madium faz para preparar o Roblox, numa pasta do Lazuli (o Roblox instalado nunca é tocado):
/// lê o manifesto PÚBLICO do Madium (<c>/manifest.json</c>: nome, tamanho e SHA-256 de Madium.dll, RobloxPlayerBeta.dll e cache.bin) e a versão do Roblox
/// que o patch serve (<c>/endpoints/madiumversion</c>), baixa os três arquivos conferindo tamanho e hash, guarda o RobloxPlayerBeta.dll original como
/// RobloxPlayerBeta_old.dll e põe os arquivos novos no lugar. Conferido contra uma instalação feita pelo próprio Madium 3.0.0: os mesmos 3 arquivos, o mesmo hash, o mesmo
/// <c>_old.dll</c> e os marcadores Madium.version e Madium.cache-added.
/// Limites de confiança: o manifesto e os arquivos vêm do mesmo servidor, então o hash garante INTEGRIDADE (download completo e sem corrupção), não autoria.
/// É a mesma confiança de usar o Madium. Só aceitamos URLs do mesmo host do manifesto, sem seguir redirecionamentos.
/// </summary>
internal sealed partial class MadiumPatcher
{
    public const string DefaultBase = "https://165.245.199.89";
    internal static readonly string[] RequiredFiles = ["Madium.dll", "RobloxPlayerBeta.dll", "cache.bin"];
    /// <summary>Além do host do manifesto, o único destino de redirecionamento aceito: a CDN de downloads do Madium (visto ao vivo: 302 de /Madium.dll para ela).</summary>
    internal static readonly string[] AllowedRedirectHosts = ["madiumdownloads.b-cdn.net"];
    private const long MaxFileBytes = 200L * 1024 * 1024;
    private const int MaxJsonBytes = 64 * 1024;

    internal sealed record FileEntry(string Name, long Size, string Sha256, Uri Url);
    internal sealed record Manifest(string Version, IReadOnlyList<FileEntry> Files);
    internal sealed record VersionInfo(string Software, string Roblox);

    [GeneratedRegex(@"^\d{1,3}\.\d{1,3}\.\d{1,3}$")] private static partial Regex SemverRx();
    [GeneratedRegex("^version-[0-9a-f]{16}$", RegexOptions.IgnoreCase)] private static partial Regex RobloxVersionRx();
    [GeneratedRegex("^[0-9a-fA-F]{64}$")] private static partial Regex Sha256Rx();

    private readonly Uri _base;
    private readonly bool _allowLoopbackHttp; // só para teste (servidor local)
    private readonly HttpClient _http;

    public MadiumPatcher(string? baseUrl = null, bool allowLoopbackHttpForTests = false)
    {
        _base = new Uri(baseUrl ?? DefaultBase);
        _allowLoopbackHttp = allowLoopbackHttpForTests;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
    }

    // ---------- leitura (rede) ----------

    private async Task<string?> GetJsonAsync(string path, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(new Uri(_base, path), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is > MaxJsonBytes) return null;
            await using var s = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[MaxJsonBytes + 1]; var n = 0;
            while (n < buf.Length) { var r = await s.ReadAsync(buf.AsMemory(n), ct); if (r <= 0) break; n += r; }
            return n > MaxJsonBytes ? null : System.Text.Encoding.UTF8.GetString(buf, 0, n);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UriFormatException) { return null; }
    }

    /// <summary>Versão do app do Madium e do Roblox que o patch serve. null = sem rede ou formato inesperado.</summary>
    public async Task<VersionInfo?> GetVersionInfoAsync(CancellationToken ct) => ParseVersionInfo(await GetJsonAsync("endpoints/madiumversion", ct));

    public async Task<Manifest> GetManifestAsync(CancellationToken ct)
    {
        var json = await GetJsonAsync("manifest.json", ct) ?? throw new InvalidOperationException("Couldn't read Madium's manifest (no internet, or Madium's server is down).");
        return ParseManifest(json, _base, _allowLoopbackHttp);
    }

    internal static VersionInfo? ParseVersionInfo(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Versions", out var v) || v.ValueKind != JsonValueKind.Object) return null;
            var sw = Str(v, "Software"); var rb = Str(v, "Roblox");
            return sw is not null && SemverRx().IsMatch(sw) && rb is not null && RobloxVersionRx().IsMatch(rb) ? new VersionInfo(sw, rb.ToLowerInvariant()) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Valida o manifesto: versão, os 3 arquivos esperados, tamanho dentro do limite, SHA-256 válido e URL do mesmo host (sem redirecionar para outro lugar).</summary>
    internal static Manifest ParseManifest(string json, Uri baseUri, bool allowLoopbackHttp = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("not an object");
            var version = Str(root, "version");
            if (version is null || !SemverRx().IsMatch(version)) throw new InvalidDataException("bad version");
            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) throw new InvalidDataException("no files list");
            var found = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object) continue;
                var name = Str(f, "name");
                if (name is null || !RequiredFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue; // só os arquivos conhecidos; o resto é ignorado
                var canonical = RequiredFiles.First(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (!f.TryGetProperty("size", out var sz) || sz.ValueKind != JsonValueKind.Number || !sz.TryGetInt64(out var size) || size <= 0 || size > MaxFileBytes)
                    throw new InvalidDataException($"bad size for {canonical}");
                var hash = Str(f, "sha256");
                if (hash is null || !Sha256Rx().IsMatch(hash)) throw new InvalidDataException($"bad SHA-256 for {canonical}");
                var url = Str(f, "url");
                if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u)) throw new InvalidDataException($"bad URL for {canonical}");
                var okScheme = u.Scheme == Uri.UriSchemeHttps || (allowLoopbackHttp && u.Scheme == Uri.UriSchemeHttp && u.IsLoopback);
                if (!okScheme || !u.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase) || u.Port != baseUri.Port)
                    throw new InvalidDataException($"URL for {canonical} points somewhere other than Madium's server");
                if (!Path.GetFileName(u.AbsolutePath).Equals(canonical, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"URL for {canonical} doesn't name that file");
                found[canonical] = new FileEntry(canonical, size, hash.ToLowerInvariant(), u);
            }
            var missing = RequiredFiles.Where(n => !found.ContainsKey(n)).ToList();
            if (missing.Count > 0) throw new InvalidDataException("missing " + string.Join(", ", missing));
            return new Manifest(version, RequiredFiles.Select(n => found[n]).ToList());
        }
        catch (JsonException ex) { throw new InvalidDataException("Madium's manifest isn't valid JSON: " + ex.Message); }
        catch (InvalidDataException ex) { throw new InvalidDataException("Madium's manifest has an unexpected format (" + ex.Message + "). Lazuli may need an update."); }
    }

    private static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------- aplicar ----------

    /// <summary>
    /// Baixa e confere os 3 arquivos para uma pasta de preparo DENTRO de <paramref name="dir"/>; só depois de tudo conferido mexe na pasta do Roblox.
    /// Repetível: se já está patchada, refaz com os arquivos atuais. Se algo falha no meio, o RobloxPlayerBeta.dll original volta ao lugar.
    /// </summary>
    public async Task ApplyAsync(string dir, IProgress<(string Text, double Fraction)>? progress, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe"))) throw new InvalidOperationException("This isn't a Roblox folder (RobloxPlayerBeta.exe is missing).");
        progress?.Report(("Reading Madium's manifest…", 0));
        var manifest = await GetManifestAsync(ct);

        var stage = Path.Combine(dir, ".madium-staging");
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);
        try
        {
            var total = manifest.Files.Sum(f => f.Size); long done = 0;
            foreach (var f in manifest.Files)
            {
                var target = Path.Combine(stage, f.Name);
                await DownloadAsync(f, target, n =>
                {
                    var d = done + n;
                    progress?.Report(($"Downloading Madium files… {d / 1048576} of {total / 1048576} MB", (double)d / total));
                }, ct);
                done += f.Size;
            }

            progress?.Report(("Applying the patch…", 1));
            var dll = Path.Combine(dir, "RobloxPlayerBeta.dll"); var old = Path.Combine(dir, "RobloxPlayerBeta_old.dll");
            var createdOld = false;
            if (!File.Exists(old))
            {
                if (!File.Exists(dll)) throw new InvalidOperationException("The original RobloxPlayerBeta.dll is missing from this Roblox folder.");
                File.Move(dll, old); createdOld = true;
            }
            try
            {
                foreach (var f in manifest.Files) File.Move(Path.Combine(stage, f.Name), Path.Combine(dir, f.Name), overwrite: true);
                File.WriteAllText(Path.Combine(dir, "Madium.version"), manifest.Version);
                File.WriteAllBytes(Path.Combine(dir, "Madium.cache-added"), []);
            }
            catch
            {
                if (createdOld) { try { File.Move(old, dll, overwrite: true); } catch { } } // volta ao original
                throw;
            }

            // um antivírus pode apagar o Madium.dll logo depois: confere de novo para o erro ser claro
            foreach (var f in manifest.Files)
            {
                var p = Path.Combine(dir, f.Name);
                if (!File.Exists(p) || new FileInfo(p).Length != f.Size || await Sha256Async(p, ct) != f.Sha256)
                    throw new InvalidDataException($"{f.Name} was removed or changed right after the patch (antivirus?). Allow the Lazuli folder in your antivirus and try again.");
            }
        }
        finally { try { Directory.Delete(stage, true); } catch { } }
    }

    private async Task DownloadAsync(FileEntry f, string target, Action<long> onBytes, CancellationToken ct)
    {
        // o servidor do Madium responde 302 para a CDN dele: segue só para hosts da lista fixa, em https, no máximo 3 saltos, e o arquivo tem que ter o nome esperado
        var url = f.Url; HttpResponseMessage resp;
        for (var hop = 0; ; hop++)
        {
            resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is < 300 or >= 400) break;
            var loc = resp.Headers.Location; resp.Dispose();
            if (hop >= 3 || loc is null) throw new InvalidDataException($"{f.Name}: too many redirects.");
            var next = loc.IsAbsoluteUri ? loc : new Uri(url, loc);
            var okHost = next.Host.Equals(_base.Host, StringComparison.OrdinalIgnoreCase) || AllowedRedirectHosts.Contains(next.Host, StringComparer.OrdinalIgnoreCase);
            var okScheme = next.Scheme == Uri.UriSchemeHttps || (_allowLoopbackHttp && next.Scheme == Uri.UriSchemeHttp && next.IsLoopback);
            if (!okHost || !okScheme || !Path.GetFileName(next.AbsolutePath).Equals(f.Name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{f.Name}: the server tried to redirect to {next.Host}, which isn't Madium's download host; refusing.");
            url = next;
        }
        using var _ = resp;
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentLength is { } cl && cl != f.Size) throw new InvalidDataException($"{f.Name}: the server announced {cl} bytes, the manifest says {f.Size}.");
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(target);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[1 << 20]; long got = 0; int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            got += n;
            if (got > f.Size) throw new InvalidDataException($"{f.Name}: more data than the manifest says.");
            hash.AppendData(buf, 0, n); await dst.WriteAsync(buf.AsMemory(0, n), ct);
            onBytes(got);
        }
        if (got != f.Size) throw new InvalidDataException($"{f.Name}: incomplete download ({got} of {f.Size} bytes).");
        var hex = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (hex != f.Sha256) throw new InvalidDataException($"{f.Name}: SHA-256 doesn't match the manifest. The download was discarded.");
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }
}
