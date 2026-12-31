using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Search;
using Lazuli.UI.Editing;
using AvaloniaEdit.TextMate;
using Lazuli.Contracts;
using Lazuli.UI.Services;
using Lazuli.UI.ViewModels;
using TextMateSharp.Grammars;

namespace Lazuli.UI;

public static class Converters
{
    private static readonly IBrush Info = new SolidColorBrush(Color.Parse("#A1A1AA"));
    private static readonly IBrush Ok = new SolidColorBrush(Color.Parse("#7FD69B"));
    private static readonly IBrush Warn = new SolidColorBrush(Color.Parse("#E0B458"));
    private static readonly IBrush Err = new SolidColorBrush(Color.Parse("#F07B7B"));

    public static readonly FuncValueConverter<string?, IBrush?> LevelBrush = new(level => level switch
    {
        nameof(LogLevel.Success) => Ok,
        nameof(LogLevel.Warning) => Warn,
        nameof(LogLevel.Error) => Err,
        _ => Info,
    });
}

public sealed record CodeCompletionSuggestion(string Label, string InsertText, string Detail);

public partial class MainWindow : Window
{

    private static readonly FilePickerFileType LuaFiles = new("Scripts Lua") { Patterns = ["*.lua"] };
    private static readonly FilePickerFileType AllFiles = new("Todos os arquivos") { Patterns = ["*"] };

    // realce de sintaxe: criado depois do 1º frame (a janela abre ~150 ms mais rápido)
    private RegistryOptions? _registry;
    private TextMate.Installation? _textMate;
    private SearchPanel? _search;
    private LuaEditorBehavior? _lua;
    private readonly DispatcherTimer _editorAnalysisTimer;
    private readonly DispatcherTimer _editorContentSyncTimer;
    private CancellationTokenSource? _editorAnalysisCancellation;
    private ScriptTab? _loadedTab;
    private bool _syncing;
    private MainViewModel? _vm;

    // geometria "normal" (não maximizada) para lembrar entre execuções
    private Size _normalSize;
    private PixelPoint _normalPos;
    private bool _windowRestored;
    private bool _closeApproved;
    private bool _closingPending;
    private bool _completionOpen;
    private int _completionStart;
    private int _completionLength;
    private static readonly CodeCompletionSuggestion[] CompletionCatalog =
    [
        new("and", "and", "Keyword"), new("assert", "assert", "Lua function"), new("break", "break", "Keyword"),
        new("buffer", "buffer", "Luau library"), new("CFrame", "CFrame", "Roblox datatype"), new("Color3", "Color3", "Roblox datatype"),
        new("ColorSequence", "ColorSequence", "Roblox datatype"), new("continue", "continue", "Luau keyword"), new("coroutine", "coroutine", "Lua library"),
        new("debug", "debug", "Luau library"), new("Debris", "Debris", "Roblox service"), new("do", "do", "Keyword"),
        new("else", "else", "Keyword"), new("elseif", "elseif", "Keyword"), new("end", "end", "Keyword"),
        new("Enum", "Enum", "Roblox datatype"), new("error", "error", "Lua function"), new("export", "export", "Luau keyword"),
        new("false", "false", "Keyword"), new("for", "for", "Keyword"), new("function", "function", "Keyword"),
        new("game", "game", "Roblox DataModel"), new("getmetatable", "getmetatable", "Lua function"), new("if", "if", "Keyword"),
        new("Instance", "Instance", "Roblox datatype"), new("ipairs", "ipairs", "Lua function"), new("in", "in", "Keyword"),
        new("Lighting", "Lighting", "Roblox service"), new("local", "local", "Keyword"), new("math", "math", "Lua library"),
        new("nil", "nil", "Keyword"), new("not", "not", "Keyword"), new("NumberSequence", "NumberSequence", "Roblox datatype"),
        new("or", "or", "Keyword"), new("pairs", "pairs", "Lua function"), new("pcall", "pcall", "Lua function"),
        new("Players", "Players", "Roblox service"), new("print", "print", "Lua function"), new("ReplicatedFirst", "ReplicatedFirst", "Roblox service"),
        new("ReplicatedStorage", "ReplicatedStorage", "Roblox service"), new("require", "require", "Lua function"), new("return", "return", "Keyword"),
        new("repeat", "repeat", "Keyword"), new("RunService", "RunService", "Roblox service"), new("script", "script", "Roblox script instance"),
        new("select", "select", "Lua function"), new("ServerStorage", "ServerStorage", "Roblox service"), new("setmetatable", "setmetatable", "Lua function"),
        new("SoundService", "SoundService", "Roblox service"), new("string", "string", "Lua library"), new("table", "table", "Lua library"),
        new("task", "task", "Luau library"), new("then", "then", "Keyword"), new("true", "true", "Keyword"),
        new("TweenInfo", "TweenInfo", "Roblox datatype"), new("TweenService", "TweenService", "Roblox service"), new("type", "type", "Luau function"),
        new("typeof", "typeof", "Roblox function"), new("UDim", "UDim", "Roblox datatype"), new("UDim2", "UDim2", "Roblox datatype"),
        new("until", "until", "Keyword"), new("UserInputService", "UserInputService", "Roblox service"), new("Vector2", "Vector2", "Roblox datatype"),
        new("Vector3", "Vector3", "Roblox datatype"), new("warn", "warn", "Lua function"), new("while", "while", "Keyword"), new("workspace", "workspace", "Roblox Workspace"),
    ];

    public MainWindow()
    {
        InitializeComponent();
        if (ThemeManager.ExperimentalTransparentPreview)
        {
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            TransparencyBackgroundFallback = new SolidColorBrush(Color.Parse("#FF0E0E10"));
            Background = Brushes.Transparent;
            Title = "Lazuli · transparent preview";
        }
        Opened += (_, _) => Motion.WindowOpen(this);
        Opened += (_, _) => Program.MarkUiReady();
        ThemeManager.BackgroundChanged += UpdateBackground;
        Opened += (_, _) => SyncBackgroundAnimation();
        Activated += (_, _) => SyncBackgroundAnimation();
        Deactivated += (_, _) => SyncBackgroundAnimation();
        PropertyChanged += (_, change) =>
        {
            if (change.Property == WindowStateProperty || change.Property == IsVisibleProperty) SyncBackgroundAnimation();
        };
        Closed += (_, _) => ThemeManager.SetBackgroundAnimationVisible(false);
        Closed += (_, _) =>
        {
            ThemeManager.BackgroundChanged -= UpdateBackground;
            ThemeManager.ReleaseBackground();
        };
        Closed += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmChanged;
                _vm.Settings.PropertyChanged -= OnSettingsChanged;
                _vm.StopBackgroundWork();
            }
            _editorAnalysisCancellation?.Cancel();
            _textMate?.Dispose();
        };
        Opened += (_, _) => UpdateBackground();
        Opened += (_, _) => UpdateTaskbarBadge();

        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.ConvertTabsToSpaces = true;
        _search = SearchPanel.Install(Editor); // Ctrl+F, F3 / Shift+F3
        // edição de Lua: fecha ( [ { e aspas, indenta blocos, escreve o end, Ctrl+/ comenta
        _lua = new LuaEditorBehavior(Editor, () => new string(' ', _vm?.Settings.TabSize ?? 4),
            () => _vm?.Settings.AutoPairs ?? true, () => _vm?.Settings.SmartBlocks ?? true);
        _editorAnalysisTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _editorAnalysisTimer.Tick += (_, _) =>
        {
            _editorAnalysisTimer.Stop();
            if (_vm is not null) _ = RunEditorAnalysisAsync(Editor.Text, _vm);
        };
        _editorContentSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _editorContentSyncTimer.Tick += (_, _) =>
        {
            _editorContentSyncTimer.Stop();
            SyncEditorContent();
        };

        var area = Editor.TextArea;
        area.Caret.PositionChanged += (_, _) =>
        {
            var position = $"Ln {area.Caret.Line}, Col {area.Caret.Column}";
            CaretText.Text = position;
        };
        Editor.TextChanged += (_, _) =>
        {
            if (!_syncing && _loadedTab is not null)
            {
                _editorContentSyncTimer.Stop();
                _editorContentSyncTimer.Start();
            }
            ScheduleEditorAnalysis();
        };
        FunctionPicker.SelectionChanged += (_, _) =>
        {
            if (FunctionPicker.SelectedItem is not EditorFunctionItem { Offset: > 0 } target) return;
            Editor.TextArea.Caret.Offset = Math.Min(target.Offset, Editor.Document.TextLength);
            Editor.TextArea.Caret.BringCaretToView();
            Editor.Focus();
            FunctionPicker.SelectedIndex = 0;
        };
        ActionBar.SizeChanged += (_, e) => ActionBar.Classes.Set("compact", e.NewSize.Width < 780);
        CompletionBox.TextChanged += (_, _) => RefreshCompletions();
        CompletionBox.KeyDown += OnCompletionKeyDown;
        CompletionList.Tapped += (_, _) => ApplySelectedCompletion();
        CompletionScrim.PointerPressed += (_, _) => CloseCompletion();
        // Ctrl + roda do mouse = zoom
        Editor.AddHandler(PointerWheelChangedEvent, OnEditorWheel, RoutingStrategies.Tunnel);

        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        MaxBtn.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseBtn.Click += (_, _) => Close();

        // o "+" fica colado na última aba; a lista só rola quando não cabe mais
        TabsHost.SizeChanged += (_, _) => UpdateTabsMaxWidth();
        NewTabBtn.SizeChanged += (_, _) => UpdateTabsMaxWidth();
        TabsList.PointerWheelChanged += OnTabsWheel;

        // abas: botão direito = menu, botão do meio = fechar, duplo clique / F2 = renomear
        TabsList.AddHandler(PointerPressedEvent, OnTabsPointer, RoutingStrategies.Tunnel);
        TabsList.DoubleTapped += OnTabsDoubleTapped;
        TabsList.AddHandler(KeyDownEvent, OnTabsKey, RoutingStrategies.Tunnel);
        TabsList.AddHandler(LostFocusEvent, OnTabsLostFocus);

        LibraryList.SelectionChanged += (_, _) =>
        {
            if (LibraryList.SelectedItem is ScriptEntry entry) _vm?.OpenScriptCommand.Execute(entry);
            LibraryList.SelectedItem = null;
        };

        // paleta de comandos e camadas
        PaletteBtn.Click += (_, _) => _vm?.OpenPalette();
        PaletteBox.AddHandler(KeyDownEvent, OnPaletteKey, RoutingStrategies.Tunnel);
        PaletteScrim.PointerPressed += (_, _) => { _vm?.ClosePalette(); FocusEditor(); };
        TabMenuScrim.PointerPressed += (_, _) => _vm?.CloseTabMenuCommand.Execute(null);
        PaletteList.Tapped += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(true)?.DataContext is PaletteCommand cmd)
                _vm?.RunPaletteItem(cmd);
        };

        // arrastar e soltar arquivos
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // atalhos em túnel: funcionam mesmo com o foco dentro do editor
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);

        // geometria da janela
        Resized += (_, e) => { if (WindowState == WindowState.Normal) _normalSize = e.ClientSize; };
        PositionChanged += (_, _) => { if (WindowState == WindowState.Normal) _normalPos = Position; };
        Opened += (_, _) =>
        {
            if (WindowState == WindowState.Normal) { _normalSize = new Size(Width, Height); _normalPos = Position; }
            // só depois que a janela já apareceu: carrega o realce de sintaxe (é o que mais pesa na abertura)
            Dispatcher.UIThread.Post(InitHighlighting, DispatcherPriority.Background);
        };
        Closing += OnWindowClosing;

        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) { _vm.PropertyChanged -= OnVmChanged; _vm.Settings.PropertyChanged -= OnSettingsChanged; }
            _vm = DataContext as MainViewModel;
            if (_vm is null) return;
            _vm.PropertyChanged += OnVmChanged;
            _vm.Settings.PropertyChanged += OnSettingsChanged;
            // a lista é refeita a cada análise e isso limpa a seleção: volta ao "Jump to function…" em vez de ficar em branco
            _vm.EditorFunctions.CollectionChanged += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (FunctionPicker.SelectedIndex < 0 && FunctionPicker.ItemCount > 0) FunctionPicker.SelectedIndex = 0;
            });
            UpdateConsoleRows();
            _vm.EditorReloadRequested += () => LoadTab(_vm.SelectedTab, syncCurrentContent: false);
            _vm.OpenFileRequested += () => _ = OpenFilesAsync();
            _vm.FindRequested += OpenSearch;
            _vm.ToggleCommentRequested += () => { Editor.Focus(); _lua?.ToggleComment(); };
            _vm.RenameStarted += OnRenameStarted;
            _vm.PaletteOpened += OnPaletteOpened;
            _vm.CopyConsoleRequested += () => _ = CopyConsoleAsync();
            _vm.CopyAttachReportRequested += text => _ = CopyTextAsync(text, "Attach report copied");
            _vm.NavigateToLineRequested += NavigateToLine;
            _vm.SaveHandler = SaveTabAsync;
            _vm.Console.CollectionChanged += (_, _) => ScrollConsoleToEnd();
            Perf.Apply(this, _vm.Settings);
            UpdateEditorWorkIntervals();
            RestoreWindowState();
            ApplyAllSettings();
            LoadTab(_vm.SelectedTab);
            ScheduleEditorAnalysis();
        };
    }


    private void FocusEditor() => Dispatcher.UIThread.Post(() => Editor.Focus(), DispatcherPriority.Background);

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved) return;
        e.Cancel = true;
        if (_closingPending) return;
        _closingPending = true;
        try
        {
            SaveWindowState();
            if (_vm is { } vm)
            {
                vm.FlushSettings();
                var sessionSaved = vm.SaveSession();
                if (vm.PersistenceEnabled && (!vm.Settings.RestoreTabs || !sessionSaved) && !await vm.ConfirmExitAsync()) return;
            }
            _closeApproved = true;
            Dispatcher.UIThread.Post(Close);
        }
        catch (Exception ex) { CrashLog.Write("closing", ex); _vm?.ShowToast("Couldn't close safely. Save your files and try again."); }
        finally { _closingPending = false; }
    }

    /// <summary>Abre o painel de busca do editor (Ctrl+F).</summary>
    public void OpenSearch()
    {
        _search?.Open();
        Editor.Focus();
    }

    // ---------- Atalhos ----------

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        // Esc fecha a camada aberta (paleta, confirmação ou menu)
        if (e.Key == Key.Escape)
        {
            if (_completionOpen) CloseCompletion();
            else if (_vm.PaletteOpen) { _vm.ClosePalette(); FocusEditor(); }
            else if (_vm.DiskConflictOpen) _vm.DiskConflictCancelCommand.Execute(null);
            else if (_vm.ConfirmOpen) _vm.ConfirmCancelCommand.Execute(null);
            else if (_vm.VersionOpen) { if (!_vm.VersionBusy) _vm.VersionCloseCommand.Execute(null); }
            else if (_vm.TabMenuOpen) _vm.CloseTabMenuCommand.Execute(null);
            else if (_vm.ScriptInspectorOpen) _vm.CloseScriptInspectorCommand.Execute(null);
            else if (_vm.EditorIssuesOpen) _vm.CloseEditorIssuesCommand.Execute(null);
            else return;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2 && !ctrl) { _vm.BeginRenameCommand.Execute(null); e.Handled = true; return; }
        if (!ctrl || _vm.DiskConflictOpen || _vm.ConfirmOpen || _vm.VersionOpen) return;

        SyncEditorContent();

        switch (e.Key)
        {
            case Key.Space: OpenCompletion(); break;
            case Key.Enter: _vm.RunCommand.Execute(null); break;
            case Key.T:
            case Key.N: _vm.NewTabCommand.Execute(null); break;
            case Key.W: _vm.CloseTabCommand.Execute(null); break;
            case Key.O: _vm.OpenFileCommand.Execute(null); break;
            case Key.S: (shift ? _vm.SaveAsCommand : _vm.SaveCommand).Execute(null); break;
            case Key.B: _vm.ToggleLibraryCommand.Execute(null); break;
            case Key.J: _vm.ToggleConsoleCommand.Execute(null); break;
            case Key.K: if (_vm.PaletteOpen) { _vm.ClosePalette(); FocusEditor(); } else _vm.OpenPalette(); break;
            case Key.P when shift: _vm.OpenPalette(); break;
            case Key.OemComma: _vm.OpenSettingsCommand.Execute(null); break;
            case Key.OemPlus:
            case Key.Add: _vm.Zoom(+1); break;
            case Key.OemMinus:
            case Key.Subtract: _vm.Zoom(-1); break;
            case Key.D0:
            case Key.NumPad0: _vm.ZoomReset(); break;
            case Key.Tab: _vm.CycleTab(shift ? -1 : 1); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnEditorWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_vm is null || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Delta.Y == 0) return;
        _vm.Zoom(e.Delta.Y > 0 ? +1 : -1);
        e.Handled = true;
    }

    // ---------- Paleta de comandos ----------

    private void OnPaletteOpened()
    {
        Dispatcher.UIThread.Post(() =>
        {
            Motion.FadeIn(PaletteLayer, 110);
            PaletteBox.Focus();
            PaletteBox.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void OnPaletteKey(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        switch (e.Key)
        {
            case Key.Down: _vm.MovePalette(+1); break;
            case Key.Up: _vm.MovePalette(-1); break;
            case Key.Enter: _vm.RunPaletteItem(); FocusEditor(); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---------- Arquivos ----------

    private async Task<IStorageFolder?> StartFolderAsync()
    {
        try
        {
            if (_vm?.LibraryFolder is { } d && Directory.Exists(d)) return await StorageProvider.TryGetFolderFromPathAsync(d);
        }
        catch { /* sem pasta inicial: o sistema escolhe */ }
        return null;
    }

    private async Task OpenFilesAsync()
    {
        if (_vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open script",
            AllowMultiple = true,
            FileTypeFilter = [LuaFiles, AllFiles],
            SuggestedStartLocation = await StartFolderAsync(),
        });
        foreach (var f in files)
            if (f.TryGetLocalPath() is { } path) _vm.OpenFromPath(path);
    }

    private static string SafeFileName(string title)
    {
        var bad = System.IO.Path.GetInvalidFileNameChars();
        var s = new string(title.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        return s.Length == 0 ? "script" : s;
    }

    /// <summary>Salva direto se a aba já tem arquivo; senão (ou com forceDialog) pergunta onde.</summary>
    private async Task<bool> SaveTabAsync(ScriptTab tab, bool forceDialog)
    {
        if (_vm is null) return false;
        if (ReferenceEquals(_loadedTab, tab)) SyncEditorContent();
        if (!forceDialog && tab.FilePath is { } existing) return await _vm.SaveExistingAsync(tab);

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save script",
            SuggestedFileName = tab.FilePath is { } p ? System.IO.Path.GetFileName(p) : SafeFileName(tab.Title) + ".lua",
            DefaultExtension = "lua",
            FileTypeChoices = [LuaFiles, AllFiles],
            SuggestedStartLocation = await StartFolderAsync(),
        });
        return file?.TryGetLocalPath() is { } path && _vm.WriteTab(tab, path);
    }

    private async Task CopyConsoleAsync()
    {
        if (_vm is null || Clipboard is not { } cb) return;
        await cb.SetTextAsync(_vm.ConsoleText);
        _vm.ShowToast("Output copied");
    }

    private async Task CopyTextAsync(string text, string toast)
    {
        if (Clipboard is not { } cb) return;
        await cb.SetTextAsync(text);
        _vm?.ShowToast(toast);
    }

    private void ScheduleEditorAnalysis()
    {
        if (_vm is null) return;
        // Stop stale scans as soon as input changes; waiting for the debounce leaves
        // old whole-document scans consuming a core while the user is still typing.
        _editorAnalysisCancellation?.Cancel();
        _editorAnalysisTimer.Stop();
        _editorAnalysisTimer.Start();
    }

    private void UpdateEditorWorkIntervals()
    {
        var lite = _vm is null ? Perf.IsLowEndHardware() : Perf.IsLite(_vm.Settings);
        _editorAnalysisTimer.Interval = TimeSpan.FromMilliseconds(lite ? 650 : 350);
        // Editor.Text materializes the document; avoid rebuilding that snapshot
        // several times per second on low-memory or low-core machines.
        _editorContentSyncTimer.Interval = TimeSpan.FromMilliseconds(lite ? 300 : 140);
    }

    private void SyncEditorContent()
    {
        _editorContentSyncTimer.Stop();
        if (!_syncing && _loadedTab is { } tab) tab.Content = Editor.Text;
    }

    private async Task RunEditorAnalysisAsync(string source, MainViewModel vm)
    {
        var cancellation = new CancellationTokenSource();
        var previous = _editorAnalysisCancellation;
        _editorAnalysisCancellation = cancellation;
        previous?.Cancel();
        try
        {
            var report = await Task.Run(() => LuauEditorAnalysis.Analyze(source, cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!cancellation.IsCancellationRequested && ReferenceEquals(_vm, vm)) vm.ApplyEditorAnalysis(report);
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_editorAnalysisCancellation, cancellation)) _editorAnalysisCancellation = null;
            cancellation.Dispose();
        }
    }

    private void NavigateToLine(int lineNumber)
    {
        if (Editor.Document.LineCount == 0) return;
        var line = Editor.Document.GetLineByNumber(Math.Clamp(lineNumber, 1, Editor.Document.LineCount));
        Editor.TextArea.Caret.Offset = line.Offset;
        Editor.TextArea.Caret.BringCaretToView();
        Editor.Focus();
    }

    private void OpenCompletion()
    {
        var text = Editor.Text;
        var caret = Editor.TextArea.Caret.Offset;
        var start = caret;
        while (start > 0 && LuaEditing.IsWordChar(text[start - 1])) start--;
        _completionStart = start;
        _completionLength = caret - start;
        _completionOpen = true;
        CompletionLayer.IsVisible = true;
        CompletionBox.Text = text[start..caret];
        RefreshCompletions();
        CompletionBox.Focus();
        CompletionBox.SelectAll();
    }

    private void RefreshCompletions()
    {
        if (!_completionOpen) return;
        var query = CompletionBox.Text?.Trim() ?? "";
        var matches = CompletionCatalog.Where(item => query.Length == 0
                || item.Label.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                || item.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(40).ToList();
        CompletionList.ItemsSource = matches;
        CompletionList.SelectedIndex = matches.Count > 0 ? 0 : -1;
    }

    private void OnCompletionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseCompletion(); e.Handled = true; }
        else if (e.Key is Key.Enter or Key.Tab) { ApplySelectedCompletion(); e.Handled = true; }
        else if ((e.Key is Key.Down or Key.Up) && CompletionList.ItemCount > 0)
        {
            var delta = e.Key == Key.Down ? 1 : -1;
            CompletionList.SelectedIndex = (CompletionList.SelectedIndex + delta + CompletionList.ItemCount) % CompletionList.ItemCount;
            if (CompletionList.SelectedItem is { } selected) CompletionList.ScrollIntoView(selected);
            e.Handled = true;
        }
    }

    private void ApplySelectedCompletion()
    {
        if (CompletionList.SelectedItem is not CodeCompletionSuggestion suggestion) return;
        var doc = Editor.Document;
        if (_completionStart < 0 || _completionStart > doc.TextLength) { CloseCompletion(); return; }
        var length = Math.Min(_completionLength, doc.TextLength - _completionStart);
        doc.Replace(_completionStart, length, suggestion.InsertText);
        Editor.TextArea.Caret.Offset = _completionStart + suggestion.InsertText.Length;
        CloseCompletion();
        Editor.TextArea.Caret.BringCaretToView();
        Editor.Focus();
    }

    private void CloseCompletion()
    {
        _completionOpen = false;
        CompletionLayer.IsVisible = false;
        Editor.Focus();
    }

    // ---------- Arrastar e soltar ----------

    private static bool HasFiles(DragEventArgs e) => e.DataTransfer.Contains(DataFormat.File);

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (_vm is null || !HasFiles(e)) return;
        _vm.DropHint = true;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = HasFiles(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (_vm is not null) _vm.DropHint = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (_vm is null) return;
        _vm.DropHint = false;
        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        foreach (var f in files)
            if (f.TryGetLocalPath() is { } path && File.Exists(path)) _vm.OpenFromPath(path);
        e.Handled = true;
    }

    // ---------- Geometria da janela ----------

    /// <summary>Mostra (ou esconde) a imagem de fundo e aplica o desfoque escolhido.</summary>
    private void UpdateBackground()
    {
        var img = ThemeManager.Background;
        BgImage.Source = img;
        var shown = img is not null && _vm?.BackgroundShown == true;
        BgHost.IsVisible = shown;
        // atrás do código o véu deixa passar só um terço do que a Home mostra: a imagem vira só um clima
        var dim = Math.Clamp(double.IsFinite(_vm?.Settings.ImageDim ?? 0.85) ? _vm?.Settings.ImageDim ?? 0.85 : 0.85, ThemeManager.MinDim, ThemeManager.MaxDim);
        BgVeil.Opacity = 1 - (1 - dim) * (_vm?.EditorShown == true ? 0.2 : 0.6);
        SyncBackgroundAnimation();
        var blur = Math.Clamp(double.IsFinite(_vm?.Settings.ImageBlur ?? 0) ? _vm?.Settings.ImageBlur ?? 0 : 0, 0, 16);
        if (blur > 0.5)
        {
            if (BgImage.Effect is Avalonia.Media.BlurEffect effect)
            {
                if (effect.Radius != blur) effect.Radius = blur;
            }
            else BgImage.Effect = new Avalonia.Media.BlurEffect { Radius = blur };
        }
        else if (BgImage.Effect is not null) BgImage.Effect = null;
    }

    /// <summary>GIF só anima na Home e com a janela em foco: atrás do código ele mal aparece, e durante o jogo só gastaria CPU.</summary>
    private void SyncBackgroundAnimation()
    {
#if DEBUG
        // LAZULI_PREVIEW_ANIMATE=1: anima mesmo sem foco (medir memória do GIF)
        if (Environment.GetEnvironmentVariable("LAZULI_PREVIEW_ANIMATE") == "1") { ThemeManager.SetBackgroundAnimationVisible(true); return; }
#endif
        ThemeManager.SetBackgroundAnimationVisible(IsVisible && WindowState != WindowState.Minimized && IsActive && _vm?.HomeVisible == true);
    }

    private bool _consoleScrollQueued;

    /// <summary>Uma rolagem por quadro, por mais linhas que cheguem juntas; com o Output fechado, nenhuma.</summary>
    private void ScrollConsoleToEnd()
    {
        if (_consoleScrollQueued || _vm?.ConsoleVisible != true) return;
        _consoleScrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _consoleScrollQueued = false;
            if (_vm is { ConsoleVisible: true, Console.Count: > 0 } vm) ConsoleList.ScrollIntoView(vm.Console.Count - 1);
            ConsoleScroll.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private double _consoleHeight = 170;

    /// <summary>Output fechado = divisor e painel com altura 0 (uma linha de altura fixa continuaria reservando o espaço). Ao reabrir, volta à altura que o usuário deixou.</summary>
    private void UpdateConsoleRows()
    {
        var open = _vm?.ConsoleVisible == true;
        var splitter = WorkGrid.RowDefinitions[1];
        var row = WorkGrid.RowDefinitions[2];
        if (!open && row.Height is { IsAbsolute: true, Value: > 0 }) _consoleHeight = row.Height.Value;
        splitter.Height = new GridLength(open ? 1 : 0);
        row.MinHeight = open ? 90 : 0;
        row.Height = new GridLength(open ? _consoleHeight : 0);
        WorkGrid.RowDefinitions[0].MinHeight = open ? 120 : 0;
    }

    private void UpdateTaskbarBadge()
    {
        if (_vm is null || TryGetPlatformHandle()?.Handle is not { } h) return;
        TaskbarBadge.Set(h, _vm.StatusDot, _vm.ConnectionText);
    }

    private void RestoreWindowState()
    {
        if (_vm is null || _windowRestored) return;
        _windowRestored = true;
        var s = _vm.Settings;
        var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary;
        var scale = screen?.Scaling ?? 1;
        var availableWidth = screen is null ? 1920 : screen.WorkingArea.Width / scale;
        var availableHeight = screen is null ? 1080 : screen.WorkingArea.Height / scale;
        var size = FitWindow(s.WindowWidth, s.WindowHeight, _vm.IsSimple, availableWidth, availableHeight);
        MinWidth = Math.Min(_vm.IsSimple ? 560 : 960, Math.Max(200, availableWidth - 24));
        MinHeight = Math.Min(_vm.IsSimple ? 340 : 600, Math.Max(160, availableHeight - 24));
        Width = size.Width; Height = size.Height;
        // sempre abre centralizada (só o tamanho é lembrado)
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    internal static Size FitWindow(double savedWidth, double savedHeight, bool simple, double availableWidth, double availableHeight)
    {
        var maxWidth = Math.Max(200, availableWidth - 24);
        var maxHeight = Math.Max(160, availableHeight - 24);
        var minWidth = Math.Min(simple ? 560 : 960, maxWidth);
        var minHeight = Math.Min(simple ? 340 : 600, maxHeight);
        var width = double.IsFinite(savedWidth) && savedWidth > 0 ? savedWidth : simple ? 900 : 1120;
        var height = double.IsFinite(savedHeight) && savedHeight > 0 ? savedHeight : simple ? 600 : 700;
        return new Size(Math.Clamp(width, minWidth, maxWidth), Math.Clamp(height, minHeight, maxHeight));
    }

    private void SaveWindowState()
    {
        if (_vm is null || !_vm.PersistenceEnabled) return;
        var s = _vm.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (_normalSize.Width > 0)
        {
            s.WindowWidth = _normalSize.Width;
            s.WindowHeight = _normalSize.Height;
            s.WindowX = _normalPos.X;
            s.WindowY = _normalPos.Y;
            s.HasWindowPos = true;
        }
    }

    // ---------- Configurações aplicadas ao editor ----------

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.SyntaxTheme): ApplyTheme(); break;
            case nameof(AppSettings.PerformanceMode):
                Perf.Apply(this, _vm!.Settings);
                UpdateEditorWorkIntervals();
                break;
            case nameof(AppSettings.HighlightCurrentLine):
            case nameof(AppSettings.TabSize): ApplyOptions(); break;
            case nameof(AppSettings.ShowLineNumbers): Dispatcher.UIThread.Post(CleanMargins); break;
        }
    }

    private void ApplyAllSettings()
    {
        ApplyTheme();
        ApplyOptions();
        // o editor cria a margem de números depois do binding; limpa depois disso
        Dispatcher.UIThread.Post(CleanMargins, DispatcherPriority.Loaded);
    }

    private ThemeName SyntaxThemeName() =>
        Enum.TryParse<ThemeName>(_vm?.Settings.SyntaxTheme, out var t) ? t : ThemeName.DarkPlus;

    /// <summary>Instala o realce de sintaxe (Lua). Roda uma vez, depois do 1º frame.</summary>
    private void InitHighlighting()
    {
        if (_textMate is not null) return;
        _registry = new RegistryOptions(SyntaxThemeName());
        _textMate = Editor.InstallTextMate(_registry);
        _textMate.SetGrammar(_registry.GetScopeByLanguageId(_registry.GetLanguageByExtension(".lua").Id));
        ApplyTheme(); // reaplica as cores do app por cima do tema do TextMate
    }

    private void ApplyTheme()
    {
        if (_textMate is not null && _registry is not null) _textMate.SetTheme(_registry.LoadTheme(SyntaxThemeName()));
        // o tema TextMate troca cores do editor; reaplica as nossas por cima
        // pincéis do tema (instâncias compartilhadas): mudar o tema muda o editor na hora
        Editor.Background = Brushes.Transparent; // quem pinta o fundo é o painel atrás (uma camada só: veja ThemeManager)
        var area = Editor.TextArea;
        area.SelectionBrush = (IBrush)this.FindResource("LineStrong")!;
        area.SelectionForeground = null;
        area.SelectionBorder = null;
        area.SelectionCornerRadius = 2;
        area.TextView.CurrentLineBackground = (IBrush)this.FindResource("Hover")!;
        area.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        area.Caret.CaretBrush = (IBrush)this.FindResource("Text")!;
    }

    private void ApplyOptions()
    {
        if (_vm is null) return;
        Editor.Options.HighlightCurrentLine = _vm.Settings.HighlightCurrentLine;
        Editor.Options.IndentationSize = _vm.Settings.TabSize;
    }

    /// <summary>Remove a linha vertical entre números e código e dá respiro às margens.</summary>
    private void CleanMargins()
    {
        var margins = Editor.TextArea.LeftMargins;
        foreach (var line in margins.OfType<Line>().ToList()) margins.Remove(line);
        foreach (var spacer in margins.OfType<Border>().Where(b => b.Tag as string == "spacer").ToList()) margins.Remove(spacer);
        if (margins.FirstOrDefault() is Control numbers) numbers.Margin = new Avalonia.Thickness(14, 0, 0, 0);
        margins.Add(new Border { Width = 16, Tag = "spacer" });
    }

    // ---------- Abas ----------

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        var vm = _vm!;
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.StatusDot):
                UpdateTaskbarBadge();
                break;
            case nameof(MainViewModel.ConsoleVisible): UpdateConsoleRows(); ScrollConsoleToEnd(); break;
            case nameof(MainViewModel.BackgroundShown): UpdateBackground(); break;
            case nameof(MainViewModel.EditorShown): UpdateBackground(); break;
            case nameof(MainViewModel.LibraryOpen) when vm.LibraryOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(LibraryPanel, 140), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.ClientsOpen) when vm.ClientsOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(ClientsPanel, 140), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.ConsoleOpen) when vm.ConsoleOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(ConsolePanel, 140), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.DiskConflictOpen) when vm.DiskConflictOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(DiskConflictLayer, 110), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.ConfirmOpen) when vm.ConfirmOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(ConfirmLayer, 110), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.VersionOpen) when vm.VersionOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(VersionLayer, 110), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.ScriptInspectorOpen) when vm.ScriptInspectorOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(InspectorLayer, 110), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.EditorIssuesOpen) when vm.EditorIssuesOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(EditorIssuesLayer, 110), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.TabMenuOpen) when vm.TabMenuOpen:
                Dispatcher.UIThread.Post(() => Motion.FadeIn(TabMenuLayer, 90), DispatcherPriority.Loaded);
                break;
            case nameof(MainViewModel.SelectedPaletteItem) when vm.SelectedPaletteItem is { } item:
                PaletteList.ScrollIntoView(item);
                break;
            case nameof(MainViewModel.SelectedTab):
                var tab = vm.SelectedTab;
                LoadTab(tab);
                // depois do layout, garante que a aba ativa (ex.: recém-criada) esteja visível
                if (tab is not null) Dispatcher.UIThread.Post(() => TabsList.ScrollIntoView(tab), DispatcherPriority.Loaded);
                break;
        }
    }

    private static ScriptTab? TabOf(object? source) =>
        (source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext as ScriptTab;

    private void OnTabsPointer(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || TabOf(e.Source) is not { } tab || e.Source is TextBox) return;
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsMiddleButtonPressed)
        {
            _vm.CloseTabCommand.Execute(tab);
            e.Handled = true;
        }
        else if (props.IsRightButtonPressed)
        {
            _vm.SelectedTab = tab;
            var pos = e.GetPosition(RootGrid);
            _vm.OpenTabMenu(tab, Math.Clamp(pos.X, 6, Math.Max(6, RootGrid.Bounds.Width - 220)), 46);
            e.Handled = true;
        }
    }

    private void OnTabsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is null || e.Source is TextBox || e.Source is Button) return;
        if (TabOf(e.Source) is { } tab) _vm.BeginRenameCommand.Execute(tab);
    }

    private void OnTabsKey(object? sender, KeyEventArgs e)
    {
        if (_vm is null || e.Source is not TextBox { DataContext: ScriptTab tab }) return;
        if (e.Key == Key.Enter) { _vm.CommitRename(tab); FocusEditor(); e.Handled = true; }
        else if (e.Key == Key.Escape) { _vm.CancelRename(tab); FocusEditor(); e.Handled = true; }
    }

    private void OnTabsLostFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is TextBox { DataContext: ScriptTab tab }) _vm?.CommitRename(tab);
    }

    private void OnRenameStarted(ScriptTab tab)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var box = TabsList.ContainerFromItem(tab)?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
            if (box is null) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void UpdateTabsMaxWidth()
    {
        var plus = NewTabBtn.Bounds.Width + NewTabBtn.Margin.Left + NewTabBtn.Margin.Right + TabsHost.Padding.Left;
        TabsList.MaxWidth = Math.Max(0, TabsHost.Bounds.Width - plus);
    }

    /// <summary>Roda do mouse sobre as abas rola na horizontal.</summary>
    private void OnTabsWheel(object? sender, PointerWheelEventArgs e)
    {
        var sv = TabsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (sv is null) return;
        var delta = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
        var max = Math.Max(0, sv.Extent.Width - sv.Viewport.Width);
        sv.Offset = new Vector(Math.Clamp(sv.Offset.X - delta * 60, 0, max), sv.Offset.Y);
        e.Handled = true;
    }

    // cada aba tem o seu documento: trocar de aba ou limpar o script não perde o Ctrl+Z
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ScriptTab, AvaloniaEdit.Document.TextDocument> _documents = new();

    private void LoadTab(ScriptTab? tab, bool syncCurrentContent = true)
    {
        // Reload requests already changed the model; stale editor text must not overwrite it.
        if (syncCurrentContent) SyncEditorContent();
        _editorContentSyncTimer.Stop();
        _syncing = true;
        var content = tab?.Content ?? "";
        if (tab is null) Editor.Document = new AvaloniaEdit.Document.TextDocument();
        else
        {
            if (!_documents.TryGetValue(tab, out var document)) _documents.Add(tab, document = new AvaloniaEdit.Document.TextDocument(content));
            if (document.Text != content) document.Text = content; // mudança feita fora do editor (Clear, Reload): também entra no Ctrl+Z
            if (!ReferenceEquals(Editor.Document, document)) { Editor.Document = document; Editor.CaretOffset = 0; }
        }
        _loadedTab = tab;
        _syncing = false;
        ScheduleEditorAnalysis();
    }
}
