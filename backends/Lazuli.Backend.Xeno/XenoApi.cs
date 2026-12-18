using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lazuli.XenoBackend;

internal enum Setting { AutoAttach = 0, DiscordRpc = 1 }

internal sealed record Client(int Id, string Name, string Version, int State);

/// <summary>
/// Wrapper mínimo sobre os exports do Xeno.dll oficial (xeno.now): Initialize, Attach, GetClients, Version, Execute, SetSetting.
/// Assinaturas vindas do IL do XenoUI.dll oficial. A DLL só carrega se o SHA-256 estiver na lista de versões conferidas
/// (<see cref="KnownDllHashes"/>): qualquer outro arquivo é recusado.
/// </summary>
internal static class Xeno
{
    /// <summary>SHA-256 do Xeno.dll → versão. Cada versão nova do Xeno entra aqui só depois de conferida (veja backends\README.md).</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownDllHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // pacote oficial em .zip (Xeno-v1.3.65.zip de xeno.now: WPF, XenoUI.dll), conferido contra o relatório em re-lab\analysis\xeno-official
        ["64CF85638D35D5FA741DC67866A31FA8A2F9606E501B22DC266214041A52B07A"] = "1.3.65",
    };

    /// <summary>Arquivos nativos que vêm com o Xeno.dll no pacote oficial e a DLL precisa ao lado dela (hash conferido igual ao Xeno.dll).</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownNativeHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["libcurl.dll"] = "8645F1B6BEC48F061E54941EC1D9C5E4B8096CE1A80D8EA0A0353E4CB557F8F5",
        ["libcrypto-3-x64.dll"] = "16E85806333AA3B3A4FE8C31C9402B78EE01A4A143E9031DB165C48386DD6289",
        ["libssl-3-x64.dll"] = "BFC059E16951FA90CC14489A8263F35C6703E762F2F5413682B4F7935BBCED57",
        ["zlib1.dll"] = "F6B58FDDE3BFEF2C25C7254FADFED12D86D81C4A5C962262715868C48063FC76",
    };

    public const string DllName = "Xeno.dll";
    private const string Lib = DllName;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void Initialize([MarshalAs(UnmanagedType.I1)] bool arg);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void Attach();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr GetClients();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr Version();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void Execute(byte[] script, int[] pids, int count);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void SetSetting(int setting, int value);

    private static bool _loaded;

    public static string HashOf(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>Versão conhecida desse Xeno.dll (pelo hash), ou null se o arquivo não é uma versão conferida.</summary>
    public static string? KnownVersionOf(string dllPath)
    {
        try { return KnownDllHashes.TryGetValue(HashOf(dllPath), out var v) ? v : null; }
        catch { return null; }
    }

    /// <summary>Confere o hash e carrega a DLL do caminho dado. Chame antes de qualquer outra coisa. Devolve a versão conferida.</summary>
    public static string Load(string dllPath)
    {
        var full = Path.GetFullPath(dllPath);
        var hash = HashOf(full);
        if (!KnownDllHashes.TryGetValue(hash, out var version))
            throw new InvalidOperationException($"Xeno.dll refused: its hash {hash[..16]}… isn't a version Lazuli has verified.");
        if (_loaded) return version;
        var handle = NativeLibrary.Load(full);
        NativeLibrary.SetDllImportResolver(typeof(Xeno).Assembly, (n, _, _) => n == Lib ? handle : IntPtr.Zero);
        _loaded = true;
        return version;
    }

    private static void Need() { if (!_loaded) throw new InvalidOperationException("Call Xeno.Load(path) first."); }

    public static string GetVersion() { Need(); var p = Version(); return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p) ?? ""; }
    public static void Init(bool flag = false) { Need(); Initialize(flag); }
    public static void AttachAll() { Need(); Attach(); }
    public static void Set(Setting s, bool on) { Need(); SetSetting((int)s, on ? 1 : 0); }

    /// <summary>Lista clientes anexados. A DLL devolve JSON: [[id, nome, versao, estado], ...].</summary>
    public static List<Client> Clients()
    {
        Need();
        var list = new List<Client>();
        var p = GetClients();
        if (p == IntPtr.Zero) return list;
        var json = Marshal.PtrToStringAnsi(p);
        if (string.IsNullOrEmpty(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 4) continue;
                if (row[0].ValueKind != JsonValueKind.Number || row[3].ValueKind != JsonValueKind.Number) continue;
                list.Add(new Client(row[0].GetInt32(), row[1].GetString() ?? "", row[2].GetString() ?? "", row[3].GetInt32()));
            }
        }
        catch (JsonException) { /* resposta ilegível: lista vazia, a próxima consulta tenta de novo */ }
        return list;
    }

    /// <summary>Executa um script Lua nos PIDs indicados (UTF-8 terminado em nulo, como o UI oficial faz).</summary>
    public static void Run(string lua, params int[] pids)
    {
        Need();
        if (pids.Length == 0) return;
        Execute(Encoding.UTF8.GetBytes(lua + "\0"), pids, pids.Length);
    }
}
