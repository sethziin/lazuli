using System.Text;

namespace Lazuli.UI.Services;

internal static class BoundedHttp
{
    public static async Task<byte[]> ReadBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } length && length > maxBytes)
            throw new InvalidDataException("The server response is too large.");
        await using var source = await content.ReadAsStreamAsync(ct);
        using var result = new MemoryStream();
        var buffer = new byte[81920]; int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (result.Length + read > maxBytes) throw new InvalidDataException("The server response is too large.");
            await result.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return result.ToArray();
    }

    public static async Task<string> ReadTextAsync(HttpContent content, int maxBytes, CancellationToken ct) =>
        Encoding.UTF8.GetString(await ReadBytesAsync(content, maxBytes, ct)).TrimStart('\uFEFF');
}
