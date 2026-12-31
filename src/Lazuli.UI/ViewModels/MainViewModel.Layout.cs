using System.ComponentModel;

namespace Lazuli.UI.ViewModels;

/// <summary>O que aparece em cada tela, derivado do estado. Só leitura: quem muda são HomeOpen, SettingsOpen, ConsoleOpen etc.</summary>
public partial class MainViewModel
{
    // As Configurações ocupam a área toda: painéis abertos somem por baixo e voltam ao fechá-las.
    public bool ConsoleVisible => ConsoleOpen && !SettingsOpen;
    public bool LibraryVisible => LibraryOpen && !SettingsOpen;
    public bool ClientsVisible => ClientsOpen && !SettingsOpen;
    public bool SideVisible => SideOpen && !SettingsOpen;

    /// <summary>A imagem de fundo só aparece na Home e, mais discreta, atrás do código.</summary>
    public bool BackgroundShown => HomeVisible || EditorShown;

    /// <summary>Verificação de estrutura e lista de funções no rodapé: só com o editor à mostra, no layout detalhado.</summary>
    public bool ShowEditorTools => EditorShown && !IsSimple;
    public bool HasEditorFunctions => EditorFunctions.Count > 1; // o primeiro item é só o texto "Jump to function…"

    /// <summary>Encerrar fica no painel de clientes; vai para o topo só quando esse painel não existe.</summary>
    public bool ShowTopKill => CanKill && (IsSimple || !CanListClients);

    /// <summary>Com o editor à mostra, o botão Attach já diz o estado: o rodapé não repete o mesmo texto.</summary>
    public bool ShowConnectionText => !EditorShown || IsAttaching || ConnectionText != AttachLabel;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(SettingsOpen):
                OnPropertyChanged(nameof(ConsoleVisible));
                OnPropertyChanged(nameof(LibraryVisible));
                OnPropertyChanged(nameof(ClientsVisible));
                OnPropertyChanged(nameof(SideVisible));
                break;
            case nameof(ConsoleOpen): OnPropertyChanged(nameof(ConsoleVisible)); break;
            case nameof(LibraryOpen): OnPropertyChanged(nameof(LibraryVisible)); break;
            case nameof(ClientsOpen): OnPropertyChanged(nameof(ClientsVisible)); break;
            case nameof(SideOpen): OnPropertyChanged(nameof(SideVisible)); break;
            case nameof(HomeVisible): OnPropertyChanged(nameof(BackgroundShown)); break;
            case nameof(EditorShown):
                OnPropertyChanged(nameof(BackgroundShown));
                OnPropertyChanged(nameof(ShowEditorTools));
                OnPropertyChanged(nameof(ShowConnectionText));
                break;
            case nameof(ConnectionText) or nameof(AttachLabel): OnPropertyChanged(nameof(ShowConnectionText)); break;
        }
    }
}
