namespace Lazuli.Contracts;

/// <summary>Um script salvo na biblioteca.</summary>
public sealed record ScriptEntry(string Name, string Content, string Tag = "", string? Path = null)
{
    /// <summary>Leitores de tela e listas leem isto: sem o override apareceria "ScriptEntry { Name = ..., Content = ... }".</summary>
    public override string ToString() => Name;
}

/// <summary>Linha do console exibida na UI.</summary>
public enum LogLevel { Info, Success, Warning, Error }

public sealed record LogLine(DateTime Time, LogLevel Level, string Text);

/// <summary>Um processo do alvo (ex.: um Roblox aberto) como o backend o enxerga.</summary>
/// <param name="Pid">Id do processo.</param>
/// <param name="Title">Nome para exibir.</param>
/// <param name="Detail">Linha de detalhes (estado, memória, tempo aberto).</param>
/// <param name="Attached">true se o backend está conectado a este processo.</param>
/// <param name="Tip">Texto de ajuda/diagnóstico mostrado ao passar o mouse.</param>
public sealed record ClientInfo(int Pid, string Title, string Detail, bool Attached, string Tip = "");

/// <summary>Biblioteca de scripts exibida no painel lateral.</summary>
public interface IScriptLibrary
{
    IReadOnlyList<ScriptEntry> GetAll();
}

/// <summary>
/// Ponto de ligação da UI com qualquer backend .NET.
/// A UI só conhece esta interface; a implementação fica fora deste projeto.
/// </summary>
public interface IRunSession
{
    string StatusText { get; }

    /// <summary>true quando o backend está conectado ao alvo (pode mudar sozinho, ex.: o alvo foi fechado).</summary>
    bool IsAttached { get; }

    /// <summary>true quando o alvo (ex.: o Roblox) está aberto e dá para anexar. Backends sem alvo real deixam true.</summary>
    bool IsTargetRunning => true;

    /// <summary>Linhas que o backend gera por conta própria (saída do alvo etc.); pode vir de qualquer thread.</summary>
    event Action<LogLine>? LogReceived;

    /// <summary>Conecta ao alvo. Depois de voltar, <see cref="IsAttached"/> diz se deu certo.</summary>
    Task<IReadOnlyList<LogLine>> AttachAsync(CancellationToken ct = default);

    /// <summary>Solta a conexão do lado da UI.</summary>
    void Detach();

    Task<IReadOnlyList<LogLine>> RunAsync(string source, CancellationToken ct = default);

    /// <summary>Processos do alvo abertos agora (anexados ou não). Chamado de qualquer thread, de tempos em tempos.</summary>
    IReadOnlyList<ClientInfo> GetClients() => [];

    /// <summary>Executa só nos clientes indicados (null = todos os anexados).</summary>
    Task<IReadOnlyList<LogLine>> RunOnAsync(string source, IReadOnlyCollection<int>? pids, CancellationToken ct = default) =>
        RunAsync(source, ct);

    /// <summary>Versão do alvo que este backend suporta (no Roblox, o nome da pasta: "version-xxxxxxxxxxxxxxxx"), ou null se não sabe. Pode consultar a rede.</summary>
    Task<string?> GetSupportedTargetVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>
    /// Pasta onde a versão suportada JÁ está instalada, quando só o backend sabe onde (ex.: um Roblox que o fornecedor do backend patchou).
    /// null = não sabe (o app procura na própria pasta de downloads). O app confere o caminho antes de usá-lo.
    /// </summary>
    string? FindTargetInstall(string version) => null;

    /// <summary>
    /// false = o app NÃO pode baixar a versão oficial para este backend, porque ela não serviria (precisa de um preparo que só o fornecedor faz,
    /// como um patch). Nesse caso a UI mostra <see cref="TargetVersionHelp"/> em vez de oferecer o download.
    /// </summary>
    bool CanDownloadTargetVersion => true;

    /// <summary>Texto para quando a versão suportada não está instalada e <see cref="CanDownloadTargetVersion"/> é false.</summary>
    string? TargetVersionHelp => null;

    /// <summary>
    /// true se a pasta do alvo que o app baixou já está pronta para este backend. A pasta é compartilhada entre os backends (o app guarda uma versão só), então o padrão é
    /// "a versão oficial, sem patch de terceiros" (sem RobloxPlayerBeta_old.dll nem Madium.dll): uma pasta patchada por outro backend não serve.
    /// Um backend que precisa de um preparo (como um patch) devolve false até prepará-la; o app então chama <see cref="PrepareTargetInstallAsync"/>
    /// e, se a pasta continuar sem servir, baixa a versão oficial de novo.
    /// </summary>
    bool IsTargetInstallReady(string installDir) =>
        !File.Exists(Path.Combine(installDir, "RobloxPlayerBeta_old.dll")) && !File.Exists(Path.Combine(installDir, "Madium.dll"));

    /// <summary>
    /// Termina de preparar a pasta que o app baixou (ex.: aplicar um patch), numa pasta do próprio app. Deve ser repetível, conferir tudo o que baixar
    /// e lançar uma exceção com mensagem clara se falhar. <paramref name="progress"/> recebe (texto, fração 0..1).
    /// </summary>
    Task PrepareTargetInstallAsync(string installDir, string version, IProgress<(string Text, double Fraction)>? progress, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Encerra processos do alvo (null = todos). Só pode mexer no processo do alvo, nunca em outros programas.</summary>
    Task<IReadOnlyList<LogLine>> KillAsync(IReadOnlyCollection<int>? pids, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<LogLine>>([new(DateTime.Now, LogLevel.Warning, "This backend can't close the target.")]);
}
