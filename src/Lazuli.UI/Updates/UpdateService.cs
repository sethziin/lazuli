using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lazuli.UI.Services;

namespace Lazuli.UI.Updates;

/// <summary>
/// Verifica, baixa, confere e instala atualizações.
/// Segurança: o manifesto é assinado (ECDSA P-256) e traz o SHA-256 do pacote; nada é instalado sem as duas conferências.
/// Instalação: prepara tudo antes da troca, restaura em caso de falha e preserva backups se a restauração falhar.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private static readonly SemaphoreSlim FileGate = new(1, 1);
    private readonly string _stageRoot;
    private readonly HttpClient _http;

    public UpdateService() : this(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(6),
    }) { Timeout = TimeSpan.FromMinutes(10) }, AppInfo.AppDir) { }

    internal UpdateService(HttpClient http, string appDir)
    {
        _http = http;
        _stageRoot = Path.Combine(Path.GetFullPath(appDir), ".update");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Lazuli/{AppInfo.VersionText}");
        _http.DefaultRequestHeaders.CacheControl = new() { NoCache = true };
    }

    // ---------- verificar ----------

    /// <summary>Devolve a atualização (ou null se já está na última). Lança <see cref="UpdateException"/> se não deu para conferir.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        var uri = UpdateConfig.ManifestUri;
        if (!UpdateConfig.IsAllowed(uri)) throw new UpdateException("The update address must be HTTPS.");

        string json;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await GetAllowedAsync(uri, cts.Token);
            if (!resp.IsSuccessStatusCode) throw new UpdateException($"Update server returned {(int)resp.StatusCode}.");
            if (resp.Content.Headers.ContentLength is > 64 * 1024) throw new UpdateException("The update manifest is too large.");
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[64 * 1024 + 1];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count), cts.Token);
                if (read == 0) break;
                count += read;
            }
            if (count > 64 * 1024) throw new UpdateException("The update manifest is too large.");
            json = Encoding.UTF8.GetString(buffer, 0, count).TrimStart('\uFEFF');
        }
        catch (UpdateException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new UpdateException("Update check timed out."); }
        catch (HttpRequestException ex) { throw new UpdateException("Can't reach the update server.", ex); }

        return Parse(json, uri);
    }

    /// <summary>Confere assinatura, canal e versão. Devolve null se não há nada novo para este canal.</summary>
    public static UpdateInfo? Parse(string manifestJson, Uri manifestUri)
    {
        if (Encoding.UTF8.GetByteCount(manifestJson) > 64 * 1024) throw new UpdateException("The update manifest is too large.");
        try
        {
            using var env = JsonDocument.Parse(manifestJson);
            var payload = env.RootElement.GetProperty("payload").GetString() ?? throw new UpdateException("Manifest has no content.");
            var sig = Convert.FromBase64String(env.RootElement.GetProperty("signature").GetString() ?? "");

            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateConfig.PublicKeySpki), out _);
            if (!ec.VerifyData(Encoding.UTF8.GetBytes(payload), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new UpdateException("Invalid update signature. Nothing was installed.");

            using var doc = JsonDocument.Parse(payload);
            var r = doc.RootElement;
            if (r.GetProperty("channel").GetString() != AppInfo.Channel) return null;
            if (!Version.TryParse(r.GetProperty("version").GetString(), out var ver)) throw new UpdateException("Invalid version in the manifest.");
            if (ver <= AppInfo.Version) return null;

            var mandatory = r.TryGetProperty("mandatory", out var m) && m.ValueKind == JsonValueKind.True;
            if (r.TryGetProperty("minVersion", out var mv) && mv.ValueKind == JsonValueKind.String
                && Version.TryParse(mv.GetString(), out var min) && AppInfo.Version < min) mandatory = true;

            var notes = r.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Array
                ? n.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).Take(12).ToArray()
                : [];

            var pkg = r.GetProperty("package").GetString() ?? "";
            if (pkg.Length == 0 || pkg.Contains("..") || pkg.Contains('\\') || pkg.StartsWith('/'))
                throw new UpdateException("Invalid package name in the manifest.");
            var pkgUri = new Uri(manifestUri, pkg);
            if (!UpdateConfig.IsAllowed(pkgUri)) throw new UpdateException("The update package must be HTTPS.");

            var sha = (r.GetProperty("sha256").GetString() ?? "").ToLowerInvariant();
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit)) throw new UpdateException("Invalid hash in the manifest.");
            var size = r.GetProperty("size").GetInt64();
            if (size <= 0 || size > 1L << 30) throw new UpdateException("Invalid size in the manifest.");
            var released = r.TryGetProperty("released", out var rel) ? rel.GetString() ?? "" : "";

            // pacote grande: o servidor (Cloudflare) limita cada arquivo a 25 MiB, então vem em partes <pkg>.001, .002… (a soma é conferida pelo SHA-256 acima)
            var parts = r.TryGetProperty("parts", out var pp) && pp.TryGetInt32(out var pn) ? pn : 1;
            if (parts < 1 || parts > 40) throw new UpdateException("Invalid package parts in the manifest.");

            return new UpdateInfo(ver, mandatory, notes, pkgUri, sha, size, released, parts);
        }
        catch (UpdateException) { throw; }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or CryptographicException or OverflowException or ArgumentException)
        {
            throw new UpdateException("Invalid update manifest.", ex);
        }
    }

    // ---------- baixar ----------

    /// <summary>Baixa para a pasta .update, conferindo tamanho e SHA-256 enquanto grava. Devolve o caminho do zip.</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, IProgress<(long Done, long Total)> progress, CancellationToken ct)
    {
        await FileGate.WaitAsync(ct);
        try { return await DownloadCoreAsync(info, progress, ct); }
        finally { FileGate.Release(); }
    }

    private async Task<string> DownloadCoreAsync(UpdateInfo info, IProgress<(long Done, long Total)> progress, CancellationToken ct)
    {
        if (info.Size <= 0 || info.Size > 1L << 30 || info.Parts is < 1 or > 40 || !UpdateConfig.IsAllowed(info.PackageUri))
            throw new UpdateException("Invalid download parameters.");
        SafePaths.EnsureNoLinks(_stageRoot, Path.GetDirectoryName(_stageRoot)!);
        DiskSpace.EnsureAvailable(_stageRoot, info.Size + 8 * 1024 * 1024);
        Directory.CreateDirectory(_stageRoot);
        // An operation owns its own ZIP, including the interval between download and installation.
        var final = Path.Combine(_stageRoot, $"Lazuli-{AppInfo.Channel}-{info.VersionText}-{Guid.NewGuid():N}.zip");
        var part = final + ".part";
        TryDelete(final); TryDelete(part);
        try
        {
            long done = 0;
            var last = Stopwatch.StartNew();
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            {
                for (var i = 1; i <= info.Parts; i++)
                {
                    // pacote em partes: <pkg>.001, .002… ; pacote simples: o próprio endereço
                    var builder = new UriBuilder(info.PackageUri);
                    if (info.Parts > 1) builder.Path += $".{i:000}";
                    var uri = builder.Uri;
                    // cada parte tenta até 3 vezes (queda de rede no meio não derruba a atualização inteira)
                    for (var attempt = 1; ; attempt++)
                    {
                        var startDone = done;
                        var startPos = dst.Position;
                        try
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            timeout.CancelAfter(TimeSpan.FromMinutes(10));
                            var token = timeout.Token;
                            using var resp = await GetAllowedAsync(uri, token);
                            if (!resp.IsSuccessStatusCode) throw new UpdateException($"Download failed ({(int)resp.StatusCode}).");
                            if (resp.Content.Headers.ContentLength is { } length && length > info.Size - done)
                                throw new UpdateException("The downloaded file is larger than expected.");
                            await using var src = await resp.Content.ReadAsStreamAsync(token);
                            var buf = new byte[81920];
                            int n;
                            while ((n = await src.ReadAsync(buf, token)) > 0)
                            {
                                done += n;
                                if (done > info.Size) throw new UpdateException("The downloaded file is larger than expected.");
                                await dst.WriteAsync(buf.AsMemory(0, n), token);
                                if (last.ElapsedMilliseconds >= 80) { progress.Report((done, info.Size)); last.Restart(); }
                            }
                            break;
                        }
                        catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested
                                                   && (ex is HttpRequestException or IOException or OperationCanceledException || ex is UpdateException { Message: var m } && m.StartsWith("Download failed (5")))
                        {
                            // volta ao começo desta parte e tenta de novo
                            done = startDone;
                            dst.SetLength(startPos); dst.Position = startPos;
                            await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                        }
                    }
                }
            }
            progress.Report((done, info.Size));
            if (done != info.Size) throw new UpdateException("Download incomplete.");
            byte[] digest;
            await using (var downloaded = File.OpenRead(part)) digest = await SHA256.HashDataAsync(downloaded, ct);
            if (!Convert.ToHexString(digest).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("Downloaded file is corrupted (hash mismatch). Nothing was installed.");
            File.Move(part, final, true);
            return final;
        }
        catch (HttpRequestException ex) { TryDelete(part); throw new UpdateException("Connection lost during download.", ex); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { TryDelete(part); throw new UpdateException("Update download timed out.", ex); }
        catch (IOException ex) when (ex is not FileNotFoundException) { TryDelete(part); throw new UpdateException("Couldn't save the download (disk full or no permission).", ex); }
        catch { TryDelete(part); throw; }
    }

    // Redirects are checked before following them, including protocol downgrades.
    private async Task<HttpResponseMessage> GetAllowedAsync(Uri uri, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            if (!UpdateConfig.IsAllowed(uri)) throw new UpdateException("The update address must be HTTPS.");
            var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (hop >= 3 || location is null) throw new UpdateException("Invalid update redirect.");
            uri = new Uri(uri, location);
        }
    }
    // ---------- instalar ----------

    /// <summary>A pasta do app aceita gravação? (Program Files, por exemplo, não aceita sem administrador.)</summary>
    public static bool CanWriteToAppDir()
    {
        try
        {
            var probe = Path.Combine(AppInfo.AppDir, $".w{Environment.ProcessId}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Extrai o zip para uma pasta de preparo (mesmo disco) e troca os arquivos. Os que estão em uso (o próprio exe, DLLs
    /// carregadas) são renomeados para .old. Falhas de restauração são informadas, preservando os backups.
    /// </summary>
    public static void Install(string zipPath) => Install(zipPath, AppInfo.AppDir, Path.GetFileName(AppInfo.ExePath));

    internal static void Install(string zipPath, string appDir, string executable)
    {
        FileGate.Wait();
        var stage = Path.Combine(appDir, ".update", "stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            SafePaths.EnsureNoLinks(stage, appDir);
            Directory.CreateDirectory(stage);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                if (zip.Entries.Count > 10000) throw new UpdateException("Too many files in the update package.");
                var needed = zip.Entries.Sum(e => e.Length);
                if (needed < 0 || needed > 2L * 1024 * 1024 * 1024) throw new UpdateException("Expanded update package is too large.");
                DiskSpace.EnsureAvailable(stage, needed + 8 * 1024 * 1024);
                var stageFull = Path.GetFullPath(stage) + Path.DirectorySeparatorChar;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long expanded = 0;
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith('/') || entry.Name.Length == 0) continue;
                    var components = entry.FullName.Replace('\\', '/').Split('/');
                    if (components.Any(c => string.IsNullOrWhiteSpace(c) || c is "." or ".." || c.Contains(':') || c.EndsWith('.') || c.EndsWith(' '))
                        || components[0].StartsWith(".update", StringComparison.OrdinalIgnoreCase)
                        || components[0].Equals(".deployment.lock", StringComparison.OrdinalIgnoreCase)
                        || components[0].Equals(".installer.lock", StringComparison.OrdinalIgnoreCase)
                        || components[^1].EndsWith(".old", StringComparison.OrdinalIgnoreCase))
                        throw new UpdateException("Package contains an invalid path.");
                    var dest = Path.GetFullPath(Path.Combine(stage, entry.FullName));
                    if (!dest.StartsWith(stageFull, StringComparison.OrdinalIgnoreCase) || !seen.Add(dest))
                        throw new UpdateException("Package contains an invalid or duplicate path.");
                    expanded += entry.Length;
                    if (entry.Length < 0 || expanded > 2L * 1024 * 1024 * 1024)
                        throw new UpdateException("Expanded update package is too large.");
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var input = entry.Open();
                    using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    var buffer = new byte[81920]; long written = 0; int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        written += read;
                        if (written > entry.Length) throw new UpdateException("Expanded file exceeds its declared size.");
                        output.Write(buffer, 0, read);
                    }
                    if (written != entry.Length) throw new UpdateException("Incomplete file in the update package.");
                }
            }
            var backendRoot = Path.Combine(stage, "backends");
            if (Directory.Exists(backendRoot))
            {
                var discovery = Backends.BackendCatalog.Discover(backendRoot);
                if (discovery.Problems.Count > 0) throw new UpdateException("The update contains invalid plugin manifests.");
                foreach (var entry in discovery.Backends) Backends.BackendCatalog.VerifyIntegrity(entry);
            }
            FileDeployment.Apply(stage, appDir, executable);
        }
        catch (UpdateException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw new UpdateException("Couldn't install: the package is invalid, a file is in use or the folder isn't writable.", ex);
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            FileGate.Release();
        }
    }

    /// <summary>Abre a versão nova (que espera este processo terminar). Devolve true se conseguiu iniciar.</summary>
    public static bool StartNewVersion(bool verify = true)
    {
        try
        {
            var psi = new ProcessStartInfo(AppInfo.ExePath) { UseShellExecute = true, WorkingDirectory = AppInfo.AppDir };
            psi.ArgumentList.Add("--wait-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            using var child = Process.Start(psi);
            if (child is null) return false;
            if (!verify) return true; // reinício comum: não espera, o chamador fecha na hora e a nova instância aguarda este processo sair
            // a versão nova espera este processo sair; se ela encerrar logo ao abrir, algo deu errado e este app NÃO deve fechar
            for (var i = 0; i < 25; i++)
            {
                if (child.HasExited) return false;
                Thread.Sleep(100);
            }
            return true;
        }
        catch { return false; }
    }

    // ---------- na abertura ----------

    /// <summary>Se este processo foi aberto por uma atualização, espera o anterior terminar (evita dois apps gravando as configurações).</summary>
    public static void WaitForPreviousInstance(string[] args)
    {
        var i = Array.IndexOf(args, "--wait-pid");
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out var pid)) return;
        try { using var p = Process.GetProcessById(pid); p.WaitForExit(15000); } catch { /* já saiu */ }
    }

    /// <summary>Removes a snapshot of old backups; never touches download or staging directories.</summary>
    public static void CleanupLeftovers() => _ = Task.Run(() => CleanupLeftoversAsync(AppInfo.AppDir));

    internal static async Task CleanupLeftoversAsync(string appDir)
    {
        string[] backups;
        await FileGate.WaitAsync();
        try
        {
            if (File.Exists(Path.Combine(appDir, FileDeployment.RecoveryMarker))) return;
            backups = SafePaths.FilesWithoutLinks(appDir).Where(IsUpdateBackup)
                .Where(f => !Path.GetRelativePath(appDir, f).StartsWith(".update" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        catch { return; }
        finally { FileGate.Release(); }
        for (var attempt = 0; attempt < 8 && backups.Length > 0; attempt++)
        {
            await FileGate.WaitAsync();
            try
            {
                if (File.Exists(Path.Combine(appDir, FileDeployment.RecoveryMarker))) return;
                backups = backups.Where(f => !TryDelete(f)).ToArray();
            }
            finally { FileGate.Release(); }
            if (backups.Length > 0) await Task.Delay(2000);
        }
    }

    internal static bool IsUpdateBackup(string file)
    {
        var name = Path.GetFileName(file);
        if (name.Equals("Lazuli.exe.old", StringComparison.OrdinalIgnoreCase)) return true;
        if (!name.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) return false;
        var prefix = name[..^4]; var dot = prefix.LastIndexOf('.');
        return dot >= 0 && Guid.TryParseExact(prefix[(dot + 1)..], "N", out _);
    }

    private static bool TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); return true; } catch { return false; }
    }

    public void Dispose() => _http.Dispose();
}
