using Lazuli.Contracts;

namespace Lazuli.XenoBackend;

/// <summary>Ponto de entrada do backend Xeno (apontado por "factory" em backend.json).</summary>
public sealed class XenoFactory : IBackendFactory
{
    public int ContractVersion => ContractInfo.Version;

    public BackendInfo Info { get; } = new(
        Id: "xeno",
        DisplayName: "Xeno",
        Version: "1.3.65",
        TargetName: "Roblox",
        RequiresAdmin: true,
        Capabilities: BackendCapabilities.ListClients | BackendCapabilities.PerClientRun | BackendCapabilities.KillTarget);

    // Só cria o objeto: Xeno.dll continua sendo carregado (e o hash conferido) no primeiro Attach.
    public IRunSession Create(BackendContext context) => new XenoRunSession(context.BackendDirectory, context.DataDirectory);
}
