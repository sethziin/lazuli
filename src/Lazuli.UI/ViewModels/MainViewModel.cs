using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lazuli.Contracts;
using Lazuli.UI.Services;

namespace Lazuli.UI.ViewModels;

public partial class ScriptTab : ObservableObject
{
    [ObservableProperty] private string _title;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDirty), nameof(ShowDirty))] private string _content;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDirty), nameof(ShowDirty))] private string _savedContent;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDirty))] private string? _filePath;
    [ObservableProperty] private bool _isRenaming;
    [ObservableProperty] private string _editTitle = "";

    public bool IsMain { get; }
    public bool CanClose => !IsMain;

    /// <summary>Nome da aba para leitores de tela e listas (sem isto aparecia "Lazuli.UI.ViewModels.ScriptTab").</summary>
    public override string ToString() => Title;

    /// <summary>Conteúdo diferente do último salvo.</summary>
    public bool IsDirty => Content != SavedContent;

    /// <summary>Bolinha de "não salvo": a aba Main (rascunho) só mostra se estiver ligada a um arquivo.</summary>
    public bool ShowDirty => IsDirty && (!IsMain || FilePath is not null);

    public ScriptTab(string title, string content, bool isMain = false, string? filePath = null, string? savedContent = null)
    {
        _title = title; _content = content; IsMain = isMain;
        _filePath = filePath; _savedContent = savedContent ?? content;
    }
}

public sealed record ConsoleItem(string Time, string Text, string Level);
public sealed record Option<T>(T Key, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Uma linha da paleta de comandos (Ctrl+K).</summary>
public sealed record PaletteCommand(string Title, string Shortcut, Action Run);

public partial class MainViewModel : ObservableObject
{
    private readonly IRunSession _session;
    private readonly IScriptLibrary _libraryProvider;
    private List<ScriptEntry> _library = new();
    private readonly List<ConsoleItem> _allLog = new();
    private int _logTextLength;
    private List<PaletteCommand> _commands = new();

    public AppSettings Settings { get; }
    public string Version => Updates.AppInfo.VersionText;

    public ObservableCollection<ScriptTab> Tabs { get; } = new();
    public ObservableCollection<ScriptEntry> FilteredLibrary { get; } = new();
    /// <summary>Linhas do Output já filtradas pelos chips Info / Avisos / Erros.</summary>
    public ObservableCollection<ConsoleItem> Console { get; } = new();
    public ObservableCollection<PaletteCommand> PaletteItems { get; } = new();

    public IReadOnlyList<Option<string>> ThemeOptions { get; } =
    [
        new("DarkPlus", "Dark+"), new("VisualStudioDark", "Visual Studio"), new("OneDark", "One Dark"),
        new("AtomOneDark", "Atom One"), new("Dracula", "Dracula"), new("Monokai", "Monokai"),
    ];
    public IReadOnlyList<int> TabSizes { get; } = [2, 4, 8];
    public IReadOnlyList<double> FontSizes { get; } = [10, 11, 12, 13, 14, 15, 16, 18, 20, 22];

    [ObservableProperty] private ScriptTab? _selectedTab;
    [ObservableProperty] private bool _libraryOpen;
    [ObservableProperty] private bool _consoleOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRun))] private bool _isRunning;
    [ObservableProperty] private string _searchText = "";

    // Estado puramente visual do botão Attach (sem backend).
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AttachLabel), nameof(StatusDot), nameof(CanRun), nameof(CanAttach), nameof(ConnectionText), nameof(ConnectionBrush))] private bool _isAttached;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AttachLabel), nameof(StatusDot), nameof(CanAttach), nameof(CanCancelAttach), nameof(ConnectionText), nameof(ConnectionBrush))] private bool _isAttaching;
    /// <summary>O último Attach falhou (ou a conexão caiu com o Roblox aberto): mostra o status em vermelho até a próxima tentativa.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AttachLabel), nameof(StatusDot), nameof(CanAttach), nameof(ConnectionText), nameof(ConnectionBrush))] private bool _hasError;

    /// <summary>O alvo (Roblox) está aberto? Atualizado a cada ~2 s por <see cref="StartTargetWatch"/>.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AttachLabel), nameof(StatusDot), nameof(CanAttach), nameof(ConnectionText), nameof(ConnectionBrush))] private bool _isTargetRunning = true;

    /// <summary>Indicador do rodapé.</summary>
    public string ConnectionText => IsAttaching ? "Attaching…" : IsAttached ? "Attached" : !IsTargetRunning ? "Roblox closed" : HasError ? "Error" : "Ready";
    // cinza = Roblox fechado · amarelo = aberto, sem Attach · azul = anexando · verde = anexado · vermelho = erro
    public string ConnectionBrush => IsAttaching ? "#7FB6F5" : IsAttached ? "#86E6A0" : !IsTargetRunning ? "#8E8E97" : HasError ? "#E8837B" : "#E8C46B";

    /// <summary>Executar só habilita depois do Attach e fora de uma execução.</summary>
    public bool CanRun => IsAttached && !IsRunning;

    /// <summary>Attach só habilita com o Roblox aberto (ou para soltar um Attach já feito).</summary>
    /// <summary>Cancelar foi pedido e o backend ainda está parando.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCancelAttach), nameof(CancelAttachLabel))] private bool _attachCancelling;
    public bool CanCancelAttach => IsAttaching && !AttachCancelling;
    public string CancelAttachLabel => AttachCancelling ? "Cancelling…" : "Cancel";
    public bool CanAttach => !IsAttaching && (IsAttached || IsTargetRunning);

    public string AttachLabel => IsAttaching ? "Attaching…" : IsAttached ? "Attached" : !IsTargetRunning ? "Roblox closed" : "Attach";
    // vermelho = Roblox fechado · âmbar = Roblox aberto, sem Attach · azul = anexando · verde = anexado
    public string StatusDot => IsAttaching ? "#4C9BE8" : IsAttached ? "#3FB950" : !IsTargetRunning ? "#6B6B73" : HasError ? "#E5534B" : "#E0B458";

    private Avalonia.Threading.DispatcherTimer? _targetTimer;
    private int _watching;
    private Task<(bool Running, bool Attached)>? _pendingStateRead;

    /// <summary>Começa a vigiar o alvo: habilita/desabilita o Attach e desfaz o Attach se o Roblox fechar.</summary>
    public void StartTargetWatch()
    {
        if (_targetTimer is not null) return;
        ApplyMultiClient(announce: false);
        _ = PollTarget();
        _targetTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _targetTimer.Tick += async (_, _) => await PollTarget();
        _targetTimer.Start();
    }

    private async Task PollTarget()
    {
        if (System.Threading.Interlocked.Exchange(ref _watching, 1) == 1) return;
        try
        {
            if (IsAttaching) OnPropertyChanged(nameof(Status)); // o backend descreve a etapa enquanto anexa
            if (IsAttaching || IsRunning || IsKilling) return;
            if (_pendingStateRead is null || _pendingStateRead.IsCompleted)
                _pendingStateRead = Task.Run(() =>
                {
                    var running = UsesRobloxProcessControl ? RobloxProcesses.IsRunning : _session.IsTargetRunning;
                    return (running, running && IsAttached && _session.IsAttached);
                });
            var (running, attached) = await _pendingStateRead.WaitAsync(TimeSpan.FromSeconds(1));
            IsTargetRunning = running;
            if (!running) HasError = false;
            if (IsAttached && (!running || !attached))
            {
                IsAttached = false;
                HasError = running;
                Log(LogLevel.Warning, running ? "Connection lost." : "Roblox closed: detached.");
                OnPropertyChanged(nameof(Status));
            }
            if (Settings.MultiClient && !Services.MultiClient.IsHeld) ApplyMultiClient(announce: true); // um Roblox já aberto segurava o mutex: tenta de novo agora
            await RefreshClients();
            if (Settings.AutoAttach) await AutoAttachNew();
        }
        catch { /* próxima volta tenta de novo */ }
        finally { System.Threading.Volatile.Write(ref _watching, 0); }
    }

    private bool _multiWaitLogged;

    /// <summary>Liga/desliga o mutex de várias janelas conforme a configuração.</summary>
    private void ApplyMultiClient(bool announce)
    {
        if (!Settings.MultiClient)
        {
            Services.MultiClient.Disable();
            _multiWaitLogged = false;
            return;
        }
        if (Services.MultiClient.Enable())
        {
            if (announce) Log(LogLevel.Info, "Multi client on: new Roblox windows can open alongside the others.");
            _multiWaitLogged = false;
        }
        else if (!_multiWaitLogged)
        {
            _multiWaitLogged = true;
            Log(LogLevel.Warning, "Multi client: a Roblox window is already open and holds the single-instance lock. Close all Roblox windows; it turns on by itself.");
        }
    }

    private readonly HashSet<int> _autoAttachDone = [];
    private readonly Dictionary<int, int> _autoAttachTries = [];

    /// <summary>Auto attach: anexa clientes novos sozinho (até 3 tentativas por janela). Se você soltar o attach manualmente, não volta a anexar essa janela.</summary>
    private async Task AutoAttachNew()
    {
        // esquece janelas que já fecharam (o Windows reaproveita PIDs; sem isso uma janela nova poderia nunca ser anexada)
        var alive = Clients.Select(c => c.Pid).ToHashSet();
        _autoAttachDone.RemoveWhere(p => !alive.Contains(p));
        foreach (var gone in _autoAttachTries.Keys.Where(p => !alive.Contains(p)).ToList()) _autoAttachTries.Remove(gone);
        if (IsAttaching || IsRunning || !IsTargetRunning) return;
        var fresh = Clients.Where(c => !c.IsAttached && !_autoAttachDone.Contains(c.Pid)).Select(c => c.Pid).ToList();
        if (fresh.Count == 0) return;
        foreach (var pid in fresh)
        {
            var n = _autoAttachTries.GetValueOrDefault(pid) + 1;
            _autoAttachTries[pid] = n;
            if (n >= 3) _autoAttachDone.Add(pid);
        }
        if (!IsAttached) { await AttachCommand.ExecuteAsync(null); }
        else
        {
            var ct = BeginAttach();
            try { foreach (var l in await Task.Run(() => _session.AttachAsync(ct))) Log(l.Level, l.Text, l.Time); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { OnAttachCancelled(); }
            catch (Exception ex) { Log(LogLevel.Error, ex.Message); }
            finally { EndAttach(); OnPropertyChanged(nameof(Status)); }
            await RefreshClients();
            // só nas janelas novas: nas que já estavam anexadas os scripts já rodaram
            var added = Clients.Where(c => c.IsAttached && fresh.Contains(c.Pid)).Select(c => c.Pid).ToArray();
            if (added.Length > 0 && Backend.Has(BackendCapabilities.PerClientRun)) await RunAutoExecAsync(added);
        }
        foreach (var c in Clients.Where(c => c.IsAttached)) _autoAttachDone.Add(c.Pid);
    }

    public string Status
    {
        get
        {
            var text = _session.StatusText;
            var prefix = Backend.Id == BackendInfo.DemoId ? "Demo" : Backend.DisplayName;
            var backendPrefix = prefix + " · ";
            return text.StartsWith(backendPrefix, StringComparison.OrdinalIgnoreCase)
                ? text[backendPrefix.Length..]
                : text;
        }
    }
    public string BackendStatusLabel => Backend.Id == BackendInfo.DemoId ? "" : Backend.DisplayName;
    public bool ShowBackendStatusLabel => Backend.Id != BackendInfo.DemoId;

    /// <summary>Pasta da biblioteca, quando ela é uma pasta de verdade.</summary>
    public string? LibraryFolder => (_libraryProvider as FolderScriptLibrary)?.Folder;
    public bool HasLibraryFolder => LibraryFolder is not null;

    // ---------- Eventos para a janela ----------

    /// <summary>Disparado quando o editor precisa recarregar o texto da aba atual.</summary>
    public event Action? EditorReloadRequested;
    public event Action? OpenFileRequested;
    public event Action? FindRequested;
    public event Action? ToggleCommentRequested;
    /// <summary>A aba entrou em modo de renomear: a janela dá foco à caixa de texto.</summary>
    public event Action<ScriptTab>? RenameStarted;
    public event Action? PaletteOpened;

    /// <summary>Quem sabe mostrar o diálogo de salvar: (aba, forçarSalvarComo) → salvou?</summary>
    public Func<ScriptTab, bool, Task<bool>>? SaveHandler { get; set; }

    /// <summary>O backend em uso. Define o que a UI oferece (veja <see cref="BackendCapabilities"/>). Sem informar, vale a demonstração.</summary>
    public BackendInfo Backend { get; init; } = BackendInfo.Demo;

    public bool CanListClients => Backend.Has(BackendCapabilities.ListClients);
    private bool UsesRobloxProcessControl => Backend.Id != BackendInfo.DemoId &&
        Backend.TargetName.Equals("Roblox", StringComparison.OrdinalIgnoreCase);
    public bool CanKill => UsesRobloxProcessControl || Backend.Has(BackendCapabilities.KillTarget);

    public MainViewModel(IScriptLibrary library, IRunSession session, AppSettings settings)
    {
        _session = session;
        _libraryProvider = library;
        _session.LogReceived += OnSessionLog;
        Settings = settings;
        HasAttachReport = File.Exists(CrashLog.AttachTracePath);
        if (HasAttachReport) AttachProgressText = "Previous attach trace available";
        // grava as configurações agrupando mudanças seguidas (menos escrita em disco, bom em HD lento)
        Settings.PropertyChanged += (_, _) => { if (PersistenceEnabled) ScheduleSettingsSave(); };
        Settings.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AppSettings.MultiClient)) ApplyMultiClient(announce: true); };
        BuildCommands(); // a lista de scripts só é lida quando a barra Scripts abre (EnsureLibrary)

        // layout simples: sem Início e sem painéis laterais (só abas, editor e ações)
        IsSimple = Settings.SimpleLayout; // fixo até reiniciar
        ApplyLayoutOverride();
        ApplyLayout();

        ConsoleOpen = Settings.ShowOutputOnStart;
        RestoreSession();
        InitializeMcpDiagnostics();
        Log(LogLevel.Info, "Ready.");
    }

    // ---------- Sessão ----------

    private readonly object _sessionLogGate = new();
    private readonly Queue<LogLine> _pendingSessionLogs = new();
    private bool _sessionLogPosted;
    private bool _backgroundStopped;

    private void OnSessionLog(LogLine line)
    {
        var bounded = line with { Text = LimitLogText(line.Text) };
        lock (_sessionLogGate)
        {
            if (_backgroundStopped) return;
            if (_pendingSessionLogs.Count >= MaxLogLines) _pendingSessionLogs.Dequeue();
            _pendingSessionLogs.Enqueue(bounded);
            if (_sessionLogPosted) return;
            _sessionLogPosted = true;
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(DrainSessionLogs, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void DrainSessionLogs()
    {
        LogLine[] batch;
        lock (_sessionLogGate)
        {
            if (_backgroundStopped) { _pendingSessionLogs.Clear(); _sessionLogPosted = false; return; }
            batch = new LogLine[Math.Min(64, _pendingSessionLogs.Count)];
            for (var i = 0; i < batch.Length; i++) batch[i] = _pendingSessionLogs.Dequeue();
        }
        foreach (var line in batch) Log(line.Level, line.Text, line.Time);
        lock (_sessionLogGate)
        {
            if (_pendingSessionLogs.Count == 0) { _sessionLogPosted = false; return; }
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(DrainSessionLogs, Avalonia.Threading.DispatcherPriority.Background);
    }

    public void StopBackgroundWork()
    {
        lock (_sessionLogGate) { _backgroundStopped = true; _pendingSessionLogs.Clear(); }
        StopMcpDiagnostics();
        _targetTimer?.Stop(); _autosave?.Stop(); _homeTimer?.Stop();
        _saveCts?.Cancel(); _hubCts?.Cancel(); _hubDebounce?.Cancel(); _versionCts?.Cancel();
        _attachCts?.Cancel();
        _killCts?.Cancel(); _killCts?.Dispose(); _killCts = null;
        _session.LogReceived -= OnSessionLog;
    }

    private void RestoreSession()
    {
        var saved = Settings.RestoreTabs ? Storage.LoadSession() : [];
        var main = saved.FirstOrDefault(t => t.IsMain);
        Tabs.Add(new ScriptTab(string.IsNullOrWhiteSpace(main?.Title) ? "Main" : main!.Title, main?.Content ?? "", isMain: true, main?.FilePath, main?.SavedContent));
        foreach (var t in saved.Where(t => !t.IsMain)) Tabs.Add(new ScriptTab(t.Title, t.Content, false, t.FilePath, t.SavedContent));
        var sel = saved.Where(t => !t.IsMain).ToList().FindIndex(t => t.Selected);
        SelectedTab = sel >= 0 ? Tabs[sel + 1] : Tabs[0];
        // salva sozinho a cada 3 s se algo mudou: abas, nomes e conteúdo sobrevivem até a um fechamento forçado
        _autosave = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _autosave.Tick += (_, _) => SaveSessionIfChanged();
        _autosave.Start();
    }

    private Avalonia.Threading.DispatcherTimer? _autosave;
    private SavedTab[]? _lastSessionSnapshot;

    internal void SaveSessionIfChanged()
    {
        if (!PersistenceEnabled || !Settings.RestoreTabs) return;
        var snapshot = CaptureSession();
        if (_lastSessionSnapshot is not null && snapshot.SequenceEqual(_lastSessionSnapshot)) return;
        SaveSession(snapshot);
    }

    private SavedTab[] CaptureSession() => Tabs.Select(t =>
        new SavedTab(t.Title, t.Content, t.IsMain, t.FilePath, t.SavedContent, t == SelectedTab)).ToArray();

    /// <summary>Desligado no modo de captura de tela, para não tocar nos arquivos do usuário.</summary>
    public bool PersistenceEnabled { get; set; } = true;

    public bool SaveSession() => SaveSession(CaptureSession());

    private bool SaveSession(SavedTab[] snapshot)
    {
        if (!PersistenceEnabled) return true;
        var saved = Settings.RestoreTabs
            ? Storage.SaveSession(snapshot)
            : Storage.ClearSession();
        if (saved) _lastSessionSnapshot = Settings.RestoreTabs ? snapshot : null;
        else WarnStorage();
        return saved;
    }

    private string? _lastStorageError;
    private void WarnStorage()
    {
        var error = Storage.LastError ?? "The data couldn't be saved.";
        if (_lastStorageError == error) return;
        _lastStorageError = error;
        Log(LogLevel.Error, "Couldn't save local data: " + error);
        ConsoleOpen = true;
        ShowToast("Couldn't save. Check Output before closing.");
    }

    // ---------- Navegação ----------

    [RelayCommand] private void ToggleLibrary() => LibraryOpen = !LibraryOpen;
    [RelayCommand] private void ToggleSidebar() => Settings.SidebarCollapsed = !Settings.SidebarCollapsed;
    [RelayCommand] private void ToggleConsole() => ConsoleOpen = !ConsoleOpen;
    [RelayCommand] private void OpenSettings() => SettingsOpen = !SettingsOpen;

    // ---------- Biblioteca ----------

    // ---------- Configurações: gravação agrupada ----------

    private CancellationTokenSource? _saveCts;

    private async void ScheduleSettingsSave()
    {
        _saveCts?.Cancel();
        var cts = _saveCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(400, cts.Token);
            // confere de novo: o modo captura desliga a gravação depois de criar o VM, e uma gravação já agendada sobrescrevia as configurações reais
            if (PersistenceEnabled && !Storage.SaveSettings(Settings)) WarnStorage();
        }
        catch (TaskCanceledException) { /* uma mudança mais nova reagendou */ }
        finally { if (ReferenceEquals(_saveCts, cts)) _saveCts = null; cts.Dispose(); }
    }

    /// <summary>Grava já (ao fechar o app), cancelando qualquer gravação agendada.</summary>
    public bool FlushSettings()
    {
        _saveCts?.Cancel();
        var saved = !PersistenceEnabled || Storage.SaveSettings(Settings);
        if (!saved) WarnStorage();
        return saved;
    }

    public IReadOnlyList<Option<string>> PerformanceOptions { get; } =
    [
        new("Auto", "Auto (recommended)"), new("Normal", "Normal"), new("Lite", "Lite (low-end PC)"),
    ];

    // ---------- Biblioteca: leitura preguiçosa ----------

    private bool _libraryLoaded;

    /// <summary>Lê a lista de scripts na primeira vez que precisa (não atrasa a abertura do app).</summary>
    public void EnsureLibrary()
    {
        if (_libraryLoaded) return;
        _libraryLoaded = true;
        _library = _libraryProvider.GetAll().ToList();
        ApplyFilter();
    }

    partial void OnLibraryOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(SideOpen));
        if (!value) return;
        ClientsOpen = false; // Scripts e Clientes dividem o mesmo espaço
        EnsureLibrary();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        FilteredLibrary.Clear();
        foreach (var s in _library.Where(s => s.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase)))
            FilteredLibrary.Add(s);
    }

    [RelayCommand]
    private void ReloadLibrary() => ReloadLibraryCore(announce: true);

    private void ReloadLibraryCore(bool announce)
    {
        _libraryLoaded = true;
        _library = _libraryProvider.GetAll().ToList();
        ApplyFilter();
        if (announce) ShowToast($"List refreshed · {_library.Count} script(s)");
    }

    [RelayCommand]
    private void OpenLibraryFolder()
    {
        if (LibraryFolder is not { } dir) return;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log(LogLevel.Error, $"Couldn't open the folder: {ex.Message}"); }
    }

    private bool IsInLibrary(string path) =>
        LibraryFolder is { } dir && Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void OpenScript(ScriptEntry entry)
    {
        if (entry.Path is not null) { OpenFromPath(entry.Path); return; }
        var existing = Tabs.FirstOrDefault(t => !t.IsMain && t.Title == entry.Name);
        if (existing is not null) { SelectedTab = existing; return; }
        var tab = new ScriptTab(entry.Name, entry.Content);
        Tabs.Add(tab);
        SelectedTab = tab;
    }

    // ---------- Arquivos ----------

    [RelayCommand] private void OpenFile() => OpenFileRequested?.Invoke();

    [RelayCommand]
    private async Task Save()
    {
        if (SelectedTab is { } tab && SaveHandler is { } h) await h(tab, false);
    }

    [RelayCommand]
    private async Task SaveAs()
    {
        if (SelectedTab is { } tab && SaveHandler is { } h) await h(tab, true);
    }

    /// <summary>Abre um arquivo de texto numa aba (ou seleciona a aba que já o tem aberto).</summary>
    public void OpenFromPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var existing = Tabs.FirstOrDefault(t => t.FilePath is { } p && string.Equals(Path.GetFullPath(p), full, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) { SelectedTab = existing; ShowToast($"Already open · {existing.Title}"); return; }
            if (new FileInfo(full).Length > 5 * 1024 * 1024) { ShowToast("File too large (max 5 MB)"); return; }
            var tab = new ScriptTab(Path.GetFileName(full), AtomicFile.ReadScript(full), false, full);
            Tabs.Add(tab);
            SelectedTab = tab;
            ShowToast($"Opened · {tab.Title}");
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, $"Failed to open: {ex.Message}");
            ShowToast("Couldn't open the file");
        }
    }

    // ---------- Arquivo alterado por outro programa ----------

    private enum DiskChoice { Cancel, Reload, Overwrite }
    private TaskCompletionSource<DiskChoice>? _diskDecision;
    [ObservableProperty] private bool _diskConflictOpen;
    [ObservableProperty] private string _diskConflictText = "";

    /// <summary>Salva no próprio arquivo da aba; se outro programa o mudou desde a última leitura ou gravação, pergunta antes de passar por cima.</summary>
    /// <returns>true só se o conteúdo da aba foi gravado.</returns>
    public async Task<bool> SaveExistingAsync(ScriptTab tab)
    {
        if (tab.FilePath is not { } path || _diskDecision is not null) return false;
        string? disk = null;
        try { if (File.Exists(path)) disk = AtomicFile.ReadScript(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a gravação abaixo mostra o erro */ }
        if (disk is null || disk == tab.SavedContent || disk == tab.Content) return WriteTab(tab, path);

        _diskDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DiskConflictText = $"“{Path.GetFileName(path)}” was changed by another program. Overwrite it with this tab, or reload it and lose the changes made here?";
        DiskConflictOpen = true;
        var choice = await _diskDecision.Task;
        _diskDecision = null;
        DiskConflictOpen = false;
        if (choice == DiskChoice.Overwrite) return WriteTab(tab, path);
        if (choice == DiskChoice.Reload)
        {
            tab.Content = tab.SavedContent = disk;
            if (tab == SelectedTab) EditorReloadRequested?.Invoke();
            ShowToast($"Reloaded · {tab.Title}");
        }
        return false;
    }

    [RelayCommand] private void DiskConflictCancel() => _diskDecision?.TrySetResult(DiskChoice.Cancel);
    [RelayCommand] private void DiskConflictReload() => _diskDecision?.TrySetResult(DiskChoice.Reload);
    [RelayCommand] private void DiskConflictOverwrite() => _diskDecision?.TrySetResult(DiskChoice.Overwrite);

    /// <summary>Grava a aba no caminho dado e a marca como salva.</summary>
    public bool WriteTab(ScriptTab tab, string path)
    {
        try
        {
            if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path)))) throw new DirectoryNotFoundException("The destination folder doesn't exist.");
            AtomicFile.WriteText(path, tab.Content);
            tab.FilePath = path;
            if (!tab.IsMain) tab.Title = Path.GetFileName(path);
            tab.SavedContent = tab.Content;
            ShowToast($"Saved · {Path.GetFileName(path)}");
            if (IsInLibrary(path)) ReloadLibraryCore(announce: false);
            return true;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, $"Couldn't save: {ex.Message}");
            ConsoleOpen = true;
            ShowToast("Couldn't save");
            return false;
        }
    }

    // ---------- Abas ----------

    [RelayCommand]
    private void NewTab()
    {
        var n = 1;
        while (Tabs.Any(t => t.Title == $"Script {n}")) n++;
        var tab = new ScriptTab($"Script {n}", "");
        Tabs.Add(tab);
        SelectedTab = tab;
    }

    private static bool NeedsConfirm(ScriptTab tab) => tab.IsDirty;

    [RelayCommand]
    private void CloseTab(ScriptTab? tab)
    {
        tab ??= SelectedTab;
        if (tab is null || tab.IsMain) return;
        if (NeedsConfirm(tab)) { AskCloseConfirm(tab); return; }
        ForceClose(tab);
    }

    private void ForceClose(ScriptTab tab)
    {
        var i = Tabs.IndexOf(tab);
        if (i < 0) return;
        Tabs.Remove(tab);
        if (SelectedTab == tab || SelectedTab is null) SelectedTab = Tabs[Math.Min(i, Tabs.Count - 1)];
    }

    private void DuplicateTab(ScriptTab tab)
    {
        var baseName = tab.Title.EndsWith(" (copy)") ? tab.Title : tab.Title + " (copy)";
        var name = baseName; var n = 2;
        while (Tabs.Any(t => t.Title == name)) name = $"{baseName} {n++}";
        var copy = new ScriptTab(name, tab.Content);
        Tabs.Insert(Tabs.IndexOf(tab) + 1, copy);
        SelectedTab = copy;
    }

    private void CloseOthers(ScriptTab keep)
    {
        var kept = 0;
        foreach (var t in Tabs.Where(t => t != keep && !t.IsMain).ToList())
        {
            if (NeedsConfirm(t)) { kept++; continue; }
            Tabs.Remove(t);
        }
        SelectedTab = keep;
        if (kept > 0) ShowToast($"{kept} tab(s) with changes were kept");
    }

    // Renomear
    [RelayCommand]
    private void BeginRename(ScriptTab? tab)
    {
        tab ??= SelectedTab;
        if (tab is null || tab.IsMain) return;
        SelectedTab = tab;
        tab.EditTitle = tab.Title;
        tab.IsRenaming = true;
        RenameStarted?.Invoke(tab);
    }

    public void CommitRename(ScriptTab tab)
    {
        if (!tab.IsRenaming) return;
        var t = tab.EditTitle.Trim();
        tab.IsRenaming = false;
        if (t.Length > 0 && t != tab.Title) tab.Title = t;
    }

    public void CancelRename(ScriptTab tab) => tab.IsRenaming = false;

    /// <summary>Próxima/anterior aba (Ctrl+Tab), circular.</summary>
    public void CycleTab(int dir)
    {
        if (Tabs.Count < 2) return;
        var i = SelectedTab is null ? 0 : Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[(i + dir + Tabs.Count) % Tabs.Count];
    }

    // ---------- Menu de contexto da aba (desenhado dentro da janela) ----------

    private ScriptTab? _menuTab;
    [ObservableProperty] private bool _tabMenuOpen;
    [ObservableProperty] private Thickness _tabMenuMargin;
    [ObservableProperty] private bool _menuCanEdit;

    public void OpenTabMenu(ScriptTab tab, double x, double y)
    {
        _menuTab = tab;
        MenuCanEdit = !tab.IsMain;
        TabMenuMargin = new Thickness(x, y, 0, 0);
        TabMenuOpen = true;
    }

    [RelayCommand] private void CloseTabMenu() => TabMenuOpen = false;

    [RelayCommand]
    private void MenuRename() { var t = _menuTab; TabMenuOpen = false; if (t is not null) BeginRename(t); }

    [RelayCommand]
    private void MenuDuplicate() { var t = _menuTab; TabMenuOpen = false; if (t is not null) DuplicateTab(t); }

    [RelayCommand]
    private async Task MenuSave()
    {
        var t = _menuTab; TabMenuOpen = false;
        if (t is not null && SaveHandler is { } h) await h(t, false);
    }

    [RelayCommand]
    private void MenuClose() { var t = _menuTab; TabMenuOpen = false; if (t is not null) CloseTab(t); }

    [RelayCommand]
    private void MenuCloseOthers() { var t = _menuTab; TabMenuOpen = false; if (t is not null) CloseOthers(t); }

    // ---------- Confirmação ao fechar aba com alterações ----------

    private ScriptTab? _confirmTab;
    private TaskCompletionSource<bool>? _exitDecision;
    [ObservableProperty] private bool _confirmOpen;
    [ObservableProperty] private string _confirmTitle = "";
    [ObservableProperty] private string _confirmText = "";

    private void AskCloseConfirm(ScriptTab tab)
    {
        _confirmTab = tab;
        ConfirmTitle = "Save changes?";
        ConfirmText = $"“{tab.Title}” has unsaved changes.";
        ConfirmOpen = true;
    }

    public Task<bool> ConfirmExitAsync()
    {
        if (!Tabs.Any(t => t.IsDirty)) return Task.FromResult(true);
        if (_exitDecision is not null) return _exitDecision.Task;
        _confirmTab = null;
        _exitDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfirmTitle = "Save changes before closing?";
        ConfirmText = "Some changes haven't been saved to files. Save them, discard them, or cancel closing.";
        ConfirmOpen = true;
        return _exitDecision.Task;
    }

    private void FinishExitDecision(bool close)
    {
        var pending = _exitDecision; _exitDecision = null; ConfirmOpen = false;
        pending?.TrySetResult(close);
    }

    [RelayCommand]
    private async Task ConfirmSave()
    {
        if (_exitDecision is not null)
        {
            foreach (var tab in Tabs.Where(t => t.IsDirty).ToList())
                if (SaveHandler is not { } save || !await save(tab, false)) return;
            FinishExitDecision(true);
            return;
        }
        var t = _confirmTab;
        if (t is null) { ConfirmOpen = false; return; }
        var ok = SaveHandler is { } h && await h(t, false);
        if (!ok) return; // cancelou o diálogo de arquivo: mantém a confirmação aberta
        ConfirmOpen = false; _confirmTab = null;
        ForceClose(t);
    }

    [RelayCommand]
    private void ConfirmDiscard()
    {
        if (_exitDecision is not null) { FinishExitDecision(true); return; }
        var t = _confirmTab; ConfirmOpen = false; _confirmTab = null;
        if (t is not null) ForceClose(t);
    }

    [RelayCommand]
    private void ConfirmCancel() { if (_exitDecision is not null) FinishExitDecision(false); ConfirmOpen = false; _confirmTab = null; }

    // ---------- Paleta de comandos (Ctrl+K) ----------

    [ObservableProperty] private bool _paletteOpen;
    [ObservableProperty] private string _paletteQuery = "";
    [ObservableProperty] private PaletteCommand? _selectedPaletteItem;

    private void BuildCommands()
    {
        _commands =
        [
            new("New script", "Ctrl+T", () => NewTab()),
            new("Open file…", "Ctrl+O", () => OpenFileRequested?.Invoke()),
            new("Save", "Ctrl+S", () => _ = Save()),
            new("Save as…", "Ctrl+Shift+S", () => _ = SaveAs()),
            new("Execute script", "Ctrl+Enter", () => _ = Run()),
            new("Attach / Detach", "", () => _ = Attach()),
            new("Toggle Clients", "", () => ToggleClients()),
            new("Kill all Roblox", "", () => _ = KillCore(null)),
            new("Find in editor", "Ctrl+F", () => FindRequested?.Invoke()),
            new("Toggle comment", "Ctrl+/", () => ToggleCommentRequested?.Invoke()),
            new("Rename tab", "F2", () => BeginRename(null)),
            new("Close tab", "Ctrl+W", () => CloseTab(null)),
            new("Next tab", "Ctrl+Tab", () => CycleTab(1)),
            new("Toggle Scripts", "Ctrl+B", () => ToggleLibrary()),
            new("Toggle Output", "Ctrl+J", () => ToggleConsole()),
            new("Refresh scripts", "", () => ReloadLibraryCore(announce: true)),
            new("Open scripts folder", "", () => OpenLibraryFolder()),
            new("Clear editor", "", () => ClearEditor()),
            new("Clear output", "", () => ClearConsole()),
            new("Copy output", "", () => CopyConsoleRequested?.Invoke()),
            new("Copy attach report", "", () => CopyAttachReport()),
            new("Editor diagnostics", "", () => EditorIssuesOpen = true),
            new("Increase font", "Ctrl +", () => Zoom(+1)),
            new("Decrease font", "Ctrl -", () => Zoom(-1)),
            new("Reset font", "Ctrl 0", () => ZoomReset()),
            new("Settings", "Ctrl+,", () => SettingsOpen = true),
        ];
    }

    public void OpenPalette()
    {
        TabMenuOpen = false;
        PaletteQuery = "";
        RefreshPalette();
        PaletteOpen = true;
        PaletteOpened?.Invoke();
    }

    [RelayCommand] public void ClosePalette() => PaletteOpen = false;

    partial void OnPaletteQueryChanged(string value) => RefreshPalette();

    private void RefreshPalette()
    {
        var terms = PaletteQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        PaletteItems.Clear();
        foreach (var c in _commands.Where(c => terms.All(t => c.Title.Contains(t, StringComparison.OrdinalIgnoreCase))))
            PaletteItems.Add(c);
        SelectedPaletteItem = PaletteItems.FirstOrDefault();
    }

    public void MovePalette(int dir)
    {
        if (PaletteItems.Count == 0) return;
        var i = SelectedPaletteItem is null ? -1 : PaletteItems.IndexOf(SelectedPaletteItem);
        SelectedPaletteItem = PaletteItems[(i + dir + PaletteItems.Count) % PaletteItems.Count];
    }

    public void RunPaletteItem(PaletteCommand? item = null)
    {
        item ??= SelectedPaletteItem;
        PaletteOpen = false;
        item?.Run();
    }

    // ---------- Zoom do editor ----------

    public void Zoom(int dir)
    {
        var cur = Settings.EditorFontSize;
        var next = dir > 0
            ? FontSizes.Where(s => s > cur).DefaultIfEmpty(cur).Min()
            : FontSizes.Where(s => s < cur).DefaultIfEmpty(cur).Max();
        if (next == cur) return;
        Settings.EditorFontSize = next;
        ShowToast($"Font {next:0}");
    }

    public void ZoomReset()
    {
        Settings.EditorFontSize = new AppSettings().EditorFontSize;
        ShowToast($"Font {Settings.EditorFontSize:0}");
    }

    // ---------- Toast ----------

    [ObservableProperty] private string _toastText = "";
    [ObservableProperty] private bool _toastVisible;
    private CancellationTokenSource? _toastCts;

    public async void ShowToast(string text)
    {
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        ToastText = text;
        ToastVisible = true;
        try
        {
            await Task.Delay(2200, cts.Token);
            ToastVisible = false;
        }
        catch (TaskCanceledException) { /* um toast mais novo assumiu */ }
    }

    // ---------- Arrastar e soltar ----------

    [ObservableProperty] private bool _dropHint;

    // ---------- Editor / Output ----------

    [RelayCommand]
    private void ClearEditor()
    {
        if (SelectedTab is null) return;
        SelectedTab.Content = "";
        EditorReloadRequested?.Invoke();
    }

    // Filtro do Output (chips)
    [ObservableProperty] private bool _showInfo = true;
    [ObservableProperty] private bool _showWarn = true;
    [ObservableProperty] private bool _showError = true;

    public int WarnCount { get; private set; }
    public int ErrorCount { get; private set; }

    /// <summary>Contadores mantidos a cada linha que entra ou sai (recontar tudo a cada mensagem pesava com o Output cheio).</summary>
    private void CountLog(ConsoleItem item, int delta)
    {
        if (item.Level == nameof(LogLevel.Warning)) WarnCount += delta;
        else if (item.Level == nameof(LogLevel.Error)) ErrorCount += delta;
    }

    partial void OnShowInfoChanged(bool value) => RebuildConsole();
    partial void OnShowWarnChanged(bool value) => RebuildConsole();
    partial void OnShowErrorChanged(bool value) => RebuildConsole();

    [RelayCommand] private void ToggleInfo() => ShowInfo = !ShowInfo;
    [RelayCommand] private void ToggleWarn() => ShowWarn = !ShowWarn;
    [RelayCommand] private void ToggleError() => ShowError = !ShowError;

    private bool Passes(ConsoleItem i) => i.Level switch
    {
        nameof(LogLevel.Warning) => ShowWarn,
        nameof(LogLevel.Error) => ShowError,
        _ => ShowInfo,
    };

    private void RebuildConsole()
    {
        Console.Clear();
        foreach (var i in _allLog.Where(Passes)) Console.Add(i);
    }

    [RelayCommand]
    private void ClearConsole()
    {
        _diagnosticStore?.ClearOutput();
        _allLog.Clear();
        _logTextLength = 0;
        WarnCount = ErrorCount = 0;
        Console.Clear();
        OnPropertyChanged(nameof(WarnCount));
        OnPropertyChanged(nameof(ErrorCount));
    }

    /// <summary>A janela copia o texto do Output (visível) para a área de transferência.</summary>
    public event Action? CopyConsoleRequested;
    [RelayCommand] private void CopyConsole() => CopyConsoleRequested?.Invoke();
    public string ConsoleText => string.Join(Environment.NewLine, Console.Select(c => $"{c.Time}  {c.Text}"));

    // ---------- Attach / Executar ----------

    private CancellationTokenSource? _attachCts;
    private readonly Stopwatch _attachClock = new();

    private CancellationToken BeginAttach()
    {
        _attachCts?.Dispose();
        _attachCts = new CancellationTokenSource();
        _attachClock.Restart();
        IsAttaching = true;
        return _attachCts.Token;
    }

    private void EndAttach()
    {
        IsAttaching = false;
        AttachCancelling = false;
    }

    private void OnAttachCancelled()
    {
        foreach (var c in Clients) _autoAttachDone.Add(c.Pid); // o Auto attach não recomeça o que o usuário cancelou
        Log(LogLevel.Info, "Attach cancelled.");
    }

    [RelayCommand]
    private void CancelAttach()
    {
        // o botão aparece no lugar do Attach: o segundo clique de um clique duplo não cancela
        if (!CanCancelAttach || _attachClock.ElapsedMilliseconds < 600) return;
        AttachCancelling = true;
        _attachCts?.Cancel();
    }

    [RelayCommand]
    private async Task Attach()
    {
        if (IsAttaching) return;
        if (IsAttached)
        {
            await Task.Run(() => _session.Detach());
            IsAttached = false;
            foreach (var c in Clients) _autoAttachDone.Add(c.Pid); // o Auto attach não desfaz um Detach do usuário
            Log(LogLevel.Info, UsesRobloxProcessControl ? $"Detached. {Backend.DisplayName} may stay loaded in Roblox until it closes." : "Detached.");
            OnPropertyChanged(nameof(Status));
            return;
        }
        if (!await Task.Run(() => UsesRobloxProcessControl ? RobloxProcesses.IsRunning : _session.IsTargetRunning))
        {
            IsTargetRunning = false;
            SetAttachStage("Target check failed", "Roblox was not running.");
            Log(LogLevel.Warning, "Roblox isn't open. Open the game and try again.");
            ShowToast("Open Roblox first");
            return;
        }
        var ct = BeginAttach();
        var cancelled = false;
        HasError = false;
        var timer = Stopwatch.StartNew();
        var stage = "Checking target";
        SetAttachStage(stage, $"backend={Backend.Id}; targetRunning=true");
        try
        {
            stage = "Calling backend";
            SetAttachStage(stage, $"backend={Backend.Id}; status={_session.StatusText}");
            foreach (var l in await Task.Run(() => _session.AttachAsync(ct)))
                Log(l.Level, l.Text, l.Time);
            stage = "Reading connection state";
            var attached = await Task.Run(() => _session.IsAttached);
            if (!attached) ct.ThrowIfCancellationRequested(); // backend que só devolve o que tem ao ser cancelado
            SetAttachStage(stage, $"backend={Backend.Id}; backendAttached={attached}");
            IsAttached = attached;
            HasError = !IsAttached; // não anexou: vermelho até a próxima tentativa
            stage = IsAttached ? "Attach succeeded" : "Backend returned without attaching";
            SetAttachStage(stage, $"backend={Backend.Id}; elapsedMs={timer.ElapsedMilliseconds}");
            if (IsAttached) _ = RunAutoExecAsync(); // scripts da pasta Autoexec
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
            OnAttachCancelled();
        }
        catch (Exception ex)
        {
            HasError = true;
            SetAttachStage("Attach threw", $"backend={Backend.Id}; stage={stage}; error={ex.GetType().Name}: {ex.Message}");
            Log(LogLevel.Error, ex.Message);
        }
        finally
        {
            EndAttach();
            OnPropertyChanged(nameof(Status));
            SetAttachStage(IsAttached ? "Ready — attached" : cancelled ? "Attach cancelled" : HasError ? "Attach failed — copy report for details" : "Ready",
                $"backend={Backend.Id}; elapsedMs={timer.ElapsedMilliseconds}");
            _ = RefreshClients();
            if (!IsAttached && !cancelled) _ = CheckVersionAfterAttach();
        }
    }

    [RelayCommand]
    private async Task Run()
    {
        if (SelectedTab is null || IsRunning) return;
        if (!IsAttached)
        {
            Log(LogLevel.Warning, "Attach before executing.");
            ShowToast("Attach before executing");
            return;
        }
        IsRunning = true;
        ConsoleOpen = true;
        try
        {
            // clientes marcados no painel = alvo; nenhum marcado = todos os anexados
            var source = SelectedTab.Content;
            var pids = SelectedPids();
            foreach (var l in await Task.Run(() => _session.RunOnAsync(source, pids)))
                Log(l.Level, l.Text, l.Time);
        }
        catch (Exception ex) { Log(LogLevel.Error, ex.Message); }
        finally
        {
            IsRunning = false;
            if (!await Task.Run(() => _session.IsAttached)) IsAttached = false;
            OnPropertyChanged(nameof(Status));
        }
    }

    // ---------- Configurações ----------
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ResetLabel))] private bool _resetArmed;
    public string ResetLabel => ResetArmed ? "Confirm restore?" : "Restore defaults";

    /// <summary>O primeiro clique pede confirmação por 3 s. A imagem de fundo do usuário fica no disco; só outra imagem escolhida a substitui.</summary>
    [RelayCommand]
    private void ResetSettings()
    {
        if (!ResetArmed) { ResetArmed = true; _ = DisarmResetLater(); return; }
        ResetArmed = false;
        Settings.CopyFrom(new AppSettings());
    }

    private async Task DisarmResetLater() { await Task.Delay(3000); ResetArmed = false; }

    [RelayCommand]
    private void ClearSavedSession()
    {
        Storage.ClearSession();
        Log(LogLevel.Info, "Saved session cleared.");
    }

    /// <summary>Limites de linhas, texto por mensagem e texto total retido no Output.</summary>
    internal const int MaxLogLines = 1000;
    internal const int MaxLogTextLength = 16 * 1024;
    internal const int MaxLogCharacters = 2 * 1024 * 1024;

    private static string LimitLogText(string text)
    {
        if (text.Length <= MaxLogTextLength) return text;
        const string suffix = "… [truncated]";
        var length = MaxLogTextLength - suffix.Length;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + suffix;
    }

    internal void Log(LogLevel level, string text, DateTime? time = null)
    {
        _diagnosticStore?.Append(level.ToString(), text, new DateTimeOffset(time ?? DateTime.Now));
        text = LimitLogText(text);
        var item = new ConsoleItem((time ?? DateTime.Now).ToString("HH:mm:ss"), text, level.ToString());
        _allLog.Add(item);
        CountLog(item, 1);
        _logTextLength += text.Length;
        // Poda linhas curtas em lotes; mensagens longas respeitam o orçamento a cada inclusão.
        if (_allLog.Count > MaxLogLines + 200 || _logTextLength > MaxLogCharacters)
        {
            var removed = 0;
            while (_allLog.Count - removed > MaxLogLines || _logTextLength > MaxLogCharacters)
            {
                var old = _allLog[removed++];
                _logTextLength -= old.Text.Length;
                CountLog(old, -1);
            }
            _allLog.RemoveRange(0, removed);
            RebuildConsole();
        }
        else if (Passes(item)) Console.Add(item);
        OnPropertyChanged(nameof(WarnCount));
        OnPropertyChanged(nameof(ErrorCount));
    }
}
