using Lazuli.Contracts;

namespace Lazuli.MadiumBackend;

/// <summary>Ponto de entrada do backend Madium (apontado por "factory" em backend.json).</summary>
public sealed class MadiumFactory : IBackendFactory
{
    public int ContractVersion => ContractInfo.Version;

    public BackendInfo Info { get; } = new(
        Id: "madium",
        DisplayName: "Madium",
        Version: "3.0.0",
        TargetName: "Roblox",
        RequiresAdmin: false,
        Capabilities: BackendCapabilities.ListClients | BackendCapabilities.PerClientRun |
                      BackendCapabilities.KillTarget | BackendCapabilities.LogStream);

    // Só cria o objeto: o servidor do pipe sobe no primeiro Attach.
    public IRunSession Create(BackendContext context) => new MadiumRunSession();
}
