using System.Collections.ObjectModel;
using System.Diagnostics;
using Lazuli.Contracts;
using Lazuli.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Lazuli.UI.ViewModels;

/// <summary>Um script da pasta Autoexec na página Auto-execute; ligar/desligar fica salvo nas configurações.</summary>
public partial class AutoExecItem : ObservableObject
{
    public AutoExecItem(string name, string path, bool on) { Name = name; Path = path; _enabled = on; }
    public string Name { get; }
    public string Path { get; }
    [ObservableProperty] private bool _enabled;
    public override string ToString() => Name;
}

/// <summary>Páginas extras do layout detalhado. O Script Hub está em MainViewModel.Hub.cs; o Auto-execute roda os scripts da pasta Autoexec depois do Attach.</summary>
public partial class MainViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EditorActive)), NotifyPropertyChangedFor(nameof(EditorShown)), NotifyPropertyChangedFor(nameof(HubVisible))] private bool _hubOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EditorActive)), NotifyPropertyChangedFor(nameof(EditorShown)), NotifyPropertyChangedFor(nameof(AutoExecVisible))] private bool _autoExecOpen;

    // As Configurações cobrem a área de trabalho; as páginas da UI ficam ocultas enquanto a preferência está aberta.
    // HubOpen/AutoExecOpen/HomeOpen seguem valendo e reaparecem ao voltar ao editor.
    public bool HubVisible => HubOpen && !SettingsOpen;
    public bool AutoExecVisible => AutoExecOpen && !SettingsOpen;

    // ---------- Auto-execute: scripts da pasta Autoexec rodam depois de cada Attach ----------

    public ObservableCollection<AutoExecItem> AutoExecScripts { get; } = [];
    public bool HasAutoExecScripts => AutoExecScripts.Count > 0;
    public bool NoAutoExecScripts => AutoExecScripts.Count == 0;

    /// <summary>Pasta lida (troca só nos testes).</summary>
    internal string AutoExecFolder { get; set; } = Storage.AutoExecDir;

    [RelayCommand]
    private void RefreshAutoExec()
    {
        AutoExecScripts.Clear();
        foreach (var f in AutoExecStore.List(AutoExecFolder))
        {
            var item = new AutoExecItem(f.Name, f.Path, !Settings.AutoExecDisabled.Contains(f.Name, StringComparer.OrdinalIgnoreCase));
            item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AutoExecItem.Enabled)) SaveAutoExecChoice(item); };
            AutoExecScripts.Add(item);
        }
        OnPropertyChanged(nameof(HasAutoExecScripts));
        OnPropertyChanged(nameof(NoAutoExecScripts));
    }

    private void SaveAutoExecChoice(AutoExecItem item)
    {
        Settings.AutoExecDisabled.RemoveAll(n => n.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        if (!item.Enabled) Settings.AutoExecDisabled.Add(item.Name);
        FlushSettings();
    }

    [RelayCommand]
    private void OpenAutoExecFolder()
    {
        try
        {
            Directory.CreateDirectory(AutoExecFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AutoExecFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log(LogLevel.Error, $"Couldn't open the folder: {ex.Message}"); }
    }

    /// <summary>Roda, em ordem alfabética, os scripts ligados da pasta Autoexec nos clientes dados (null = todos os anexados). Um que falha não impede os outros.</summary>
    internal async Task RunAutoExecAsync(IReadOnlyCollection<int>? pids = null)
    {
        if (!Settings.AutoExecEnabled) return;
        var files = AutoExecStore.List(AutoExecFolder)
            .Where(f => !Settings.AutoExecDisabled.Contains(f.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (files.Count == 0) return;
        Log(LogLevel.Info, $"Auto-execute: running {files.Count} script{(files.Count == 1 ? "" : "s")}…");
        foreach (var f in files)
        {
            if (!IsAttached) break; // o Roblox fechou no meio
            var text = AutoExecStore.Read(f.Path, out var err);
            if (text is null) { Log(LogLevel.Warning, $"Auto-execute: skipped {f.Name} ({err})."); continue; }
            try
            {
                foreach (var l in await Task.Run(() => _session.RunOnAsync(text, pids)))
                    if (l.Level != LogLevel.Success) Log(l.Level, $"{f.Name}: {l.Text}", l.Time);
            }
            catch (Exception ex) { Log(LogLevel.Error, $"Auto-execute: {f.Name} failed ({ex.Message})."); }
        }
    }

    /// <summary>Configurações dentro da janela: cobre a área de trabalho sem trocar de página (ao fechar, volta ao que estava).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EditorShown), nameof(HomeVisible), nameof(HubVisible), nameof(AutoExecVisible), nameof(ShowActivityRail))] private bool _settingsOpen;

    /// <summary>
    /// Fecha as páginas extras e também as Configurações: qualquer botão de página (Home, Hub, Auto-execute, Editor), abrir um script ou trocar de aba precisa mostrar o que o
    /// usuário pediu. Com as Configurações abertas por cima o clique parecia "morto" e, ao fechá-las, aparecia uma página que o usuário nem viu.
    /// </summary>
    private void ClosePages() { HubOpen = false; AutoExecOpen = false; SettingsOpen = false; }

    [RelayCommand] private void ShowHub() { ClosePages(); HomeOpen = false; HubOpen = true; EnsureHubLoaded(); }
    [RelayCommand] private void ShowAutoExec() { ClosePages(); HomeOpen = false; AutoExecOpen = true; RefreshAutoExec(); }

    [RelayCommand] private void Placeholder() => ShowToast("Coming soon");
}
