using System.Buffers.Binary;
using System.Text;

namespace Lazuli.MadiumBackend;

/// <summary>
/// Protocolo do pipe do Madium 3.0.0 (decodificado por captura; veja re-lab\analysis\madium\NOTES.md).
/// Quadro = u32 tamanho (LE) + payload; payload = u32 tipo + campos. String = u32 n + n bytes UTF-8.
/// </summary>
internal static class MadiumProtocol
{
    public const int MaxFrame = 4 * 1024 * 1024;

    /// <summary>Versões do protocolo (a string do HELLO do Madium.dll) com as quais este backend foi testado ao vivo. Outra versão = aviso ao usuário.</summary>
    public static readonly IReadOnlySet<string> TestedVersions = new HashSet<string> { "2.0.0" };

    // DLL -> servidor
    public const uint TypeOutput = 1;   // pid, nivel, msg
    public const uint TypeHello = 2;    // pid, versao
    public const uint TypeSnapshot = 5; // 1, n, n x (chave, valor)  |  0 (fim)
    // servidor -> DLL
    public const uint TypeExecute = 1;  // script, pid
    public const uint TypeSetting = 2;  // chave, valor

    public readonly record struct Hello(uint Pid, string Version);
    public readonly record struct Output(uint Pid, uint Level, string Message);

    /// <summary>Lê uma string a partir de <paramref name="o"/>; false se o quadro estiver truncado/inconsistente.</summary>
    public static bool TryReadString(ReadOnlySpan<byte> b, ref int o, out string s)
    {
        s = "";
        if (b.Length - o < 4) return false;
        var n = BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
        if (n > (uint)(b.Length - o - 4)) return false;
        s = Encoding.UTF8.GetString(b.Slice(o + 4, (int)n));
        o += 4 + (int)n;
        return true;
    }

    public static bool TryReadU32(ReadOnlySpan<byte> b, ref int o, out uint v)
    {
        v = 0;
        if (b.Length - o < 4) return false;
        v = BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
        o += 4;
        return true;
    }

    public static bool TryParseHello(ReadOnlySpan<byte> p, out Hello h)
    {
        h = default; var o = 4;
        if (!TryReadU32(p, ref o, out var pid) || !TryReadString(p, ref o, out var v)) return false;
        h = new Hello(pid, v); return true;
    }

    public static bool TryParseOutput(ReadOnlySpan<byte> p, out Output r)
    {
        r = default; var o = 4;
        if (!TryReadU32(p, ref o, out var pid) || !TryReadU32(p, ref o, out var lvl) || !TryReadString(p, ref o, out var m)) return false;
        r = new Output(pid, lvl, m); return true;
    }

    /// <summary>Snapshot [1, n, pares]. Tipo 5 com primeiro campo 0 (quadro de 8 bytes) devolve false e settings vazio.</summary>
    public static bool TryParseSnapshot(ReadOnlySpan<byte> p, out List<KeyValuePair<string, string>> settings)
    {
        settings = [];
        var o = 4;
        if (!TryReadU32(p, ref o, out var kind) || kind != 1 || !TryReadU32(p, ref o, out var n) || n > 4096) return false;
        for (var i = 0; i < n; i++)
        {
            if (!TryReadString(p, ref o, out var k) || !TryReadString(p, ref o, out var v)) return false;
            settings.Add(new(k, v));
        }
        return true;
    }

    // ---------- construção de quadros (já com o prefixo de tamanho) ----------

    private static byte[] Frame(Action<BinaryWriter> body)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0u);
        body(w);
        w.Flush();
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)(bytes.Length - 4));
        return bytes;
    }

    private static void Str(BinaryWriter w, string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((uint)b.Length); w.Write(b); }

    public static byte[] BuildSnapshot(IReadOnlyList<KeyValuePair<string, string>> settings) => Frame(w =>
    {
        w.Write(TypeSnapshot); w.Write(1u); w.Write((uint)settings.Count);
        foreach (var kv in settings) { Str(w, kv.Key); Str(w, kv.Value); }
    });

    public static byte[] BuildSetting(string key, string value) => Frame(w => { w.Write(TypeSetting); Str(w, key); Str(w, value); });

    public static byte[] BuildExecute(string script, uint pid) => Frame(w => { w.Write(TypeExecute); Str(w, script); w.Write(pid); });
}
