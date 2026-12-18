using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lazuli.Diagnostics;

public sealed record DiagnosticRequest(string Operation, long AfterSequence = 0, int Limit = DiagnosticStore.MaxPageSize);
public sealed record DiagnosticReply(JsonElement? Data, string? Error = null);

public static class DiagnosticProtocol
{
    public const int MaxRequestBytes = 1024;
    public const int MaxReplyBytes = 2 * 1024 * 1024;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
    };

    public static string PipeName(string channel)
    {
        if (string.IsNullOrEmpty(channel) || channel.Length > 32
            || channel.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new ArgumentException("Channel must contain 1-32 ASCII letters, digits or hyphens.", nameof(channel));
        var identity = Environment.UserDomainName + "\\" + Environment.UserName;
        var user = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        return $"Lazuli.Diagnostics.{user}.{channel}";
    }

    public static async Task<T> ReadAsync<T>(Stream stream, int maximumBytes, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > maximumBytes) throw new InvalidDataException("Diagnostic frame size is invalid.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Diagnostic frame is null.");
    }

    public static async Task WriteAsync<T>(Stream stream, T value, int maximumBytes, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > maximumBytes) throw new InvalidDataException("Diagnostic reply is too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
