using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Lazuli.Contracts;
using Lazuli.UI.Mocks;

namespace Lazuli.UI.Backends;

/// <summary>Resultado da escolha do backend no início do app.</summary>
/// <param name="Info">O backend que está valendo (o de demonstração, se nada mais carregou).</param>
/// <param name="Session">A sessão pronta para a UI.</param>
/// <param name="Warnings">Avisos para mostrar no Output (backend não achado, falha ao carregar, pastas ignoradas).</param>
/// <param name="Discovery">O que existe em backends\ (alimenta o seletor das Configurações).</param>
public sealed record BackendSelection(BackendInfo Info, IRunSession Session, IReadOnlyList<string> Warnings, BackendDiscovery Discovery);

/// <summary>
/// Escolha do backend. Acontece uma vez, no início do app (sem troca em execução).
/// Regra: id salvo → esse backend; sem id salvo → o único backend instalado, ou a demonstração se houver zero ou vários.
/// Qualquer falha cai na demonstração (<see cref="MockRunSession"/>), com um aviso.
/// </summary>
public static class BackendHost
{
    /// <summary>O backend em uso (para telas como Configurações → Sobre).</summary>
    public static BackendInfo Current { get; private set; } = BackendInfo.Demo;

    /// <summary>Descoberta feita no início (para o seletor das Configurações).</summary>
    public static BackendDiscovery Discovery { get; private set; } = BackendDiscovery.Empty;

    /// <summary>Ordem de preferência quando há vários backends e nenhum foi escolhido.</summary>
    public static readonly string[] DefaultOrder = ["solara", "madium", "xeno"];

    /// <summary>Decide qual backend usar, sem carregar nada. null = demonstração.</summary>
    public static BackendEntry? Pick(string? requestedId, BackendDiscovery discovery, ICollection<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(requestedId))
        {
            if (discovery.Backends.Count == 1) return discovery.Backends[0];
            if (discovery.Backends.Count > 1)
            {
                // vários e nenhum escolhido: usa o primeiro da ordem de preferência (sem administrador antes; o Xeno, que pede UAC, por último).
                // Quem atualiza de um app só com Solara continua no Solara. Só backends fora da lista conhecida ficam sem palpite: demonstração, com aviso.
                var preferred = DefaultOrder.Select(id => discovery.Backends.FirstOrDefault(e => e.Manifest.Id == id)).FirstOrDefault(e => e is not null);
                if (preferred is not null) return preferred;
                warnings.Add($"{discovery.Backends.Count} backends are installed ({string.Join(", ", discovery.Backends.Select(e => e.Manifest.Id))}) and none is chosen. Pick one in Settings > Backend. Using demo.");
            }
            return null;
        }
        if (requestedId == BackendInfo.DemoId) return null;
        var hit = discovery.Backends.FirstOrDefault(e => e.Manifest.Id == requestedId);
        if (hit is null) warnings.Add($"Backend \"{requestedId}\" not found in backends\\. Using demo.");
        return hit;
    }

    /// <summary>Ordem do modo Auto: <see cref="DefaultOrder"/> (o mais estável primeiro; o que pede administrador por último), depois os desconhecidos, na ordem das pastas.</summary>
    public static List<BackendEntry> AutoOrder(BackendDiscovery discovery) =>
        discovery.Backends
            .OrderBy(e => { var i = Array.IndexOf(DefaultOrder, e.Manifest.Id); return i < 0 ? int.MaxValue : i; })
            .ToList();

    public static BackendSelection Resolve(string? requestedId, string root, Version hostVersion, string dataRoot)
    {
        var warnings = new List<string>();
        var discovery = BackendCatalog.Discover(root);
        warnings.AddRange(discovery.Problems.Select(p => p.Message));

        // Auto: tenta o mais estável primeiro e cai para os outros se não carregar. Escolha explícita: só aquele (não troca sozinho).
        var auto = string.IsNullOrWhiteSpace(requestedId);
        var candidates = auto ? AutoOrder(discovery) : Pick(requestedId, discovery, warnings) is { } one ? [one] : [];
        BackendSelection? result = null;
        for (var i = 0; i < candidates.Count && result is null; i++)
        {
            var pick = candidates[i];
            try
            {
                var loaded = BackendCatalog.Load(pick);
                var dataDir = Path.Combine(dataRoot, loaded.Info.Id);
                Directory.CreateDirectory(dataDir);
                var session = loaded.Factory.Create(new BackendContext(Path.GetFullPath(pick.Directory), dataDir, hostVersion));
                result = new BackendSelection(loaded.Info, session, warnings, discovery);
            }
            catch (Exception ex)
            {
                var next = i + 1 < candidates.Count ? $" Trying {candidates[i + 1].Manifest.DisplayName}." : " Using demo.";
                warnings.Add($"Couldn't load backend \"{pick.Manifest.Id}\": {ex.Message}{next}");
            }
        }
        result ??= new BackendSelection(BackendInfo.Demo, new MockRunSession(), warnings, discovery);
        Current = result.Info;
        Discovery = discovery;
        return result;
    }
}

/// <summary>
/// Um backend que exige administrador, com o app sem elevação: relança o app elevado (um pedido do UAC) e deixa este processo sair.
/// No build do canal xeno o manifesto já pede administrador; então este caminho não dispara nele.
/// </summary>
public static class ElevationGate
{
    public const string ElevatedFlag = "--elevated";

    /// <summary>Só decide; não faz nada. Não relança em laço: se já foi relançado e ainda não é admin, segue sem elevar.</summary>
    public static bool ShouldRelaunch(bool backendRequiresAdmin, bool isAdmin, bool alreadyRelaunched) =>
        backendRequiresAdmin && !isAdmin && !alreadyRelaunched;

    public static bool IsAdmin()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>Relança elevado. true = o novo processo foi iniciado (este deve sair). false = não relançou (UAC recusado ou erro).</summary>
    public static bool TryRelaunchElevated(string exePath, string workingDir, IEnumerable<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(exePath) { UseShellExecute = true, Verb = "runas", WorkingDirectory = workingDir };
            foreach (var a in args) psi.ArgumentList.Add(a);
            if (!psi.ArgumentList.Contains("--wait-pid")) { psi.ArgumentList.Add("--wait-pid"); psi.ArgumentList.Add(Environment.ProcessId.ToString()); }
            psi.ArgumentList.Add(ElevatedFlag);
            using var child = Process.Start(psi);
            return child is not null;
        }
        catch (Win32Exception) { return false; } // o usuário recusou o UAC (erro 1223) ou o Windows não deixou
        catch { return false; }
    }
}
