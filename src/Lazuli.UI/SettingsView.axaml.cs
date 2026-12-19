using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Automation;
using Avalonia.Platform.Storage;
using Avalonia.Media;
using Lazuli.UI.Services;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Lazuli.Contracts;

namespace Lazuli.UI;

/// <summary>Configurações dentro da janela principal (cobre a área de trabalho). Abre/fecha por MainViewModel.SettingsOpen.</summary>
public partial class SettingsView : UserControl
{
    private ViewModels.MainViewModel? Vm => DataContext as ViewModels.MainViewModel;
    private void CloseView() { if (Vm is { } m) m.SettingsOpen = false; }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.NewValue is true)
        {
            MemoryText.Text = $"{System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)} MB";
            Motion.FadeIn(this, 130);
            if (!IsSimple) Avalonia.Threading.Dispatcher.UIThread.Post(() => SearchBox.Focus(), Avalonia.Threading.DispatcherPriority.Background);
            else Focus();
        }
    }

    public SettingsView()
    {
        InitializeComponent();
        DetailedBackBtn.Click += (_, _) => CloseView();
        SimpleBackBtn.Click += (_, _) => CloseView();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = ""; // primeiro Esc limpa a busca, o segundo fecha
                else CloseView();
                e.Handled = true;
            }
            else if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control && !IsSimple) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; }
        };

        // diagnóstico na página Sobre: como o app está renderizando e quanta memória usa agora
        BackendText.Text = Updates.AppInfo.BackendName;
        DataContextChanged += (_, _) =>
        {
            FillBackendChoices();
            if (DataContext is ViewModels.MainViewModel m) { WireLayout(m); WireAppearance(m); ApplyLayoutMode(m.IsSimple); }
        };
        Focusable = true;
        RenderText.Text = Program.UsingSoftware ? "Software (lite mode)" : "GPU (accelerated)";
        MemoryText.Text = $"{System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)} MB";

        CheckNowBtn.Click += async (_, _) =>
        {
            CheckNowBtn.IsEnabled = false;
            CheckNowText.Text = "Checking…";
            CheckNowText.Text = await App.CheckNowAsync();
            CheckNowBtn.IsEnabled = true;
        };

        _pages = [PgAppearance, PgInterface, PgEditor, PgLazuli, PgAbout];
        Nav.SelectionChanged += (_, _) => { if (Nav.SelectedIndex >= 0) ShowTab(animate: true); };
        SearchBox.TextChanged += (_, _) => ApplyFilter(SearchBox.Text ?? "");
        ShowTab(animate: false);
    }

    // ---------- Abas e busca ----------

    private Control[] _pages = [];

    private bool IsSimple => Classes.Contains("simple");

    /// <summary>O layout é definido na abertura do app e só muda após reiniciar.</summary>
    private void ApplyLayoutMode(bool simple)
    {
        Classes.Set("simple", simple);
        // Deixa a imagem/papel de parede da janela continuar visível sob as configurações.
        Background = Brushes.Transparent;
        ThemeLabel.Text = simple ? "Theme" : "Choose a color theme";
        ThemeDescription.IsVisible = !simple;
        SimpleThemeChoices.IsVisible = simple;
        ThemeSwatches.IsVisible = !simple;
        _refreshAppearance?.Invoke();
        SidePanel.IsVisible = !simple;
        SettingsGrid.ColumnDefinitions[0].Width = simple ? new GridLength(0) : new GridLength(208);
        TopBar.IsVisible = !simple;
        SimpleBackBtn.IsVisible = simple;
        FooterSurface.IsVisible = !simple;
        // Reserva espaço para Voltar mesmo na largura mínima da janela.
        Body.Margin = simple ? new Avalonia.Thickness(52, 10, 52, 0) : new Avalonia.Thickness(28, 20, 28, 12);
        Body.MaxWidth = simple ? 680 : 820;
        if (simple) ArrangeSimpleRows();
        ApplyFilter(SearchBox.Text ?? "");
    }

    private void ArrangeSimpleRows()
    {
        if (SimpleRows.IsVisible) return;

        Border[] rows =
        [
            ThemeRow, BackgroundRow, LayoutRow, AlwaysOnTopRow,
            RobloxVersionRow, BackendRow, AutoAttachRow, MultiClientRow,
            AutoUpdateRow, McpRow
        ];
        foreach (var row in rows)
        {
            if (row.Parent is Panel group) group.Children.Remove(row);
            row.IsVisible = true;
            SimpleRows.Children.Add(row);
        }
        foreach (var page in _pages) page.IsVisible = false;
        SimpleRows.IsVisible = true;
    }

    /// <summary>Mostra a aba escolhida (limpando a busca, se houver).</summary>
    private void ShowTab(bool animate)
    {
        if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = "";
        ApplyFilter("");
        if (animate && Nav.SelectedIndex >= 0 && Nav.SelectedIndex < _pages.Length) Motion.FadeIn(_pages[Nav.SelectedIndex], 130);
    }

    /// <summary>Com texto na busca, mostra as opções que combinam de todas as abas; sem texto, só a aba escolhida.</summary>
    private void ApplyFilter(string query)
    {
        if (IsSimple) return;

        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant()).ToArray();
        var searching = tokens.Length > 0;
        SectionTitle.Text = searching ? "Search results" : (Nav.SelectedItem as ListBoxItem)?.Content?.ToString() ?? "Appearance";
        var any = false;
        for (var i = 0; i < _pages.Length; i++)
        {
            var tab = (Nav.Items.OfType<ListBoxItem>().ElementAt(i).Content?.ToString() ?? "").ToLowerInvariant();
            var pageShown = 0;
            foreach (var group in _pages[i].GetLogicalDescendants().OfType<Border>().Where(b => b.Classes.Contains("group")))
            {
                var head = (group.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("section"))?.Text ?? "").ToLowerInvariant();
                var shown = 0;
                foreach (var row in group.GetLogicalDescendants().OfType<Border>().Where(b => b.Classes.Contains("srow")))
                {
                    var hay = $"{tab} {head} {row.Tag}";
                    var ok = tokens.All(t => hay.Contains(t, StringComparison.Ordinal));
                    row.IsVisible = ok;
                    if (ok) shown++;
                }
                group.IsVisible = !searching || shown > 0;
                pageShown += shown;
            }
            _pages[i].IsVisible = searching ? pageShown > 0 : i == Math.Max(0, Nav.SelectedIndex);
            any |= pageShown > 0;
        }
        NoResults.IsVisible = searching && !any;
        Scroll.Offset = default;
    }

    // ---------- Appearance ----------

    private bool _appearanceWired;
    private sealed record ThemeTile(string Name, Border Card, Border Preview,
        TextBlock Label, Border Check, Border NavSurface, Border TopSurface, Border SampleLine, Border AccentSample,
        RadioButton Option, Border Swatch, string? Background, string? Accent);

    private readonly List<ThemeTile> _tiles = new();
    private bool _syncingColors;
    private Action? _refreshAppearance;

    private void WireAppearance(ViewModels.MainViewModel vm)
    {
        if (_appearanceWired) return;
        _appearanceWired = true;
        var st = vm.Settings;

        foreach (var p in ThemeManager.Presets) AddSwatch(vm, p.Name, p.Background, p.Accent);
        AddSwatch(vm, ThemeManager.Custom, null, null);

        void Refresh()
        {
            var accent = (IBrush)this.FindResource("Accent")!;
            var line = (IBrush)this.FindResource("LineStrong")!;
            foreach (var tile in _tiles)
            {
                var selected = tile.Name == st.ThemeName;
                tile.Option.IsChecked = selected;
                tile.Card.BorderBrush = selected ? accent : line;
                tile.Card.BorderThickness = new Avalonia.Thickness(selected ? 2 : 1);
                tile.Label.Foreground = selected ? accent : (IBrush)this.FindResource("Muted")!;
                tile.Check.IsVisible = selected;
                var previewBg = tile.Name == ThemeManager.Custom
                    ? ThemeManager.TryParse(st.CustomBackground) ?? Color.Parse("#131315")
                    : ThemeManager.TryParse(tile.Background) ?? Color.Parse("#131315");
                var previewAccent = tile.Name == ThemeManager.Custom
                    ? ThemeManager.TryParse(st.CustomAccent) ?? Color.Parse("#6C8CFF")
                    : ThemeManager.TryParse(tile.Accent) ?? Color.Parse("#6C8CFF");
                ApplyPreviewColors(tile, previewBg, previewAccent);
            }
            CustomPanel.IsVisible = st.ThemeName == ThemeManager.Custom;
            CustomDivider.IsVisible = !IsSimple && st.ThemeName == ThemeManager.Custom;
            ImageNote.Text = ThemeManager.IsBuiltin(st.BackgroundImage)
                ? "Using the monthly default. Adjust readability and blur below."
                : st.HasBackgroundImage ? "Adjust readability and blur below." : "PNG, JPG, BMP, WebP or GIF, up to 25 MB. GIFs stay static on modest PCs.";
        }
        _refreshAppearance = Refresh;

        _syncingColors = true;
        CustomBgBox.Text = st.CustomBackground; CustomAccentBox.Text = st.CustomAccent;
        UpdateChip(CustomBgBox, CustomBgChip); UpdateChip(CustomAccentBox, CustomAccentChip);
        _syncingColors = false;

        CustomBgBox.TextChanged += (_, _) =>
        {
            UpdateChip(CustomBgBox, CustomBgChip);
            if (!_syncingColors && ThemeManager.TryParse(CustomBgBox.Text) is { } c) st.CustomBackground = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        };
        CustomAccentBox.TextChanged += (_, _) =>
        {
            UpdateChip(CustomAccentBox, CustomAccentChip);
            if (!_syncingColors && ThemeManager.TryParse(CustomAccentBox.Text) is { } c) st.CustomAccent = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        };

        // seletor embutido: clicar no quadradinho abre o painel para aquela cor; clicar de novo fecha
        TextBox? padTarget = null;
        var fromPad = false;
        void OpenPad(TextBox box, Border chip)
        {
            var line = (IBrush)this.FindResource("LineStrong")!;
            CustomBgChip.BorderBrush = line; CustomAccentChip.BorderBrush = line;
            if (padTarget == box && Pad.IsVisible) { Pad.IsVisible = false; padTarget = null; return; }
            padTarget = box;
            chip.BorderBrush = (IBrush)this.FindResource("Text")!;
            Pad.SetColor(ThemeManager.TryParse(box.Text) ?? Colors.Gray);
            Pad.IsVisible = true;
        }
        CustomBgChip.PointerPressed += (_, e) => { OpenPad(CustomBgBox, CustomBgChip); e.Handled = true; };
        CustomAccentChip.PointerPressed += (_, e) => { OpenPad(CustomAccentBox, CustomAccentChip); e.Handled = true; };
        Pad.ColorChanged += c =>
        {
            if (padTarget is null) return;
            fromPad = true;
            padTarget.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            fromPad = false;
        };
        // digitar o hex com o painel aberto move os marcadores junto
        foreach (var box in new[] { CustomBgBox, CustomAccentBox })
            box.TextChanged += (_, _) => { if (!fromPad && padTarget == box && ThemeManager.TryParse(box.Text) is { } c) Pad.SetColor(c); };

        void ShowImageError(string? message)
        {
            ImageError.Text = message;
            ImageError.IsVisible = message is not null;
        }

        void SetImage(string? name)
        {
            st.BackgroundImage = name;
            if (vm.FlushSettings()) ThemeManager.CleanOldImages(name);
        }

        MonthlyImageBtn.Click += (_, _) =>
        {
            ShowImageError(null);
            SetImage(ThemeManager.BuiltinBackground);
        };

        ChooseImageBtn.Click += async (_, _) =>
        {
            ShowImageError(null);
            ImageActions.IsEnabled = false;
            try
            {
                if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
                {
                    ShowImageError("The file picker is unavailable.");
                    return;
                }

                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Choose a background image",
                    AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.gif"] }],
                });
                if (files.Count == 0) return;
                using var file = files[0];
                if (file.TryGetLocalPath() is not { } path)
                {
                    ShowImageError("Choose an image stored on this PC.");
                    return;
                }

                var (name, error) = await Task.Run(() =>
                {
                    var imported = ThemeManager.ImportImage(path, out var importError);
                    return (imported, importError);
                });
                if (name is not null) SetImage(name);
                else ShowImageError(error ?? "Couldn't open that image.");
            }
            catch (Exception ex)
            {
                CrashLog.Write("background image picker", ex);
                ShowImageError("Couldn't choose a background image.");
            }
            finally
            {
                ImageActions.IsEnabled = true;
            }
        };
        RemoveImageBtn.Click += (_, _) =>
        {
            ShowImageError(null);
            SetImage(null);
        };

        st.PropertyChanged += (_, _) => Refresh();
        Refresh();
    }

    private void UpdateChip(TextBox box, Border chip)
    {
        var c = ThemeManager.TryParse(box.Text);
        chip.Background = c is { } v ? new SolidColorBrush(v) : Brushes.Transparent;
        box.Foreground = c is null ? new SolidColorBrush(Color.Parse("#E8837B")) : (IBrush)this.FindResource("Text")!;
    }

    private void AddSwatch(ViewModels.MainViewModel vm, string name, string? bg, string? accent)
    {
        var previewBg = ThemeManager.TryParse(bg) ?? Color.Parse("#131315");
        var previewAccent = ThemeManager.TryParse(accent) ?? Color.Parse("#6C8CFF");
        var nav = new Border { Background = new SolidColorBrush(Blend(previewBg, Colors.White, 0.075)), CornerRadius = new Avalonia.CornerRadius(6, 0, 0, 6) };
        var top = new Border { Background = new SolidColorBrush(Blend(previewBg, Colors.White, 0.055)), CornerRadius = new Avalonia.CornerRadius(0, 6, 0, 0) };
        var sampleLine = new Border { Height = 4, Width = 34, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            CornerRadius = new Avalonia.CornerRadius(2), Background = new SolidColorBrush(Blend(previewBg, Colors.White, 0.42)) };
        var accentSample = new Border { Height = 8, Width = 24, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            CornerRadius = new Avalonia.CornerRadius(3), Background = new SolidColorBrush(previewAccent) };
        var mini = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions { new(new GridLength(22, GridUnitType.Pixel)), new(new GridLength(1, GridUnitType.Star)) },
            RowDefinitions = new RowDefinitions { new(new GridLength(14, GridUnitType.Pixel)), new(new GridLength(1, GridUnitType.Star)) },
        };
        Grid.SetRowSpan(nav, 2);
        mini.Children.Add(nav);
        Grid.SetColumn(top, 1);
        mini.Children.Add(top);
        var sample = new StackPanel { Spacing = 5, Margin = new Avalonia.Thickness(7, 5, 6, 4), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        sample.Children.Add(sampleLine);
        sample.Children.Add(new Border { Height = 3, Width = 54, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            CornerRadius = new Avalonia.CornerRadius(2), Background = new SolidColorBrush(Blend(previewBg, Colors.White, 0.22)) });
        sample.Children.Add(accentSample);
        Grid.SetColumn(sample, 1);
        Grid.SetRow(sample, 1);
        mini.Children.Add(sample);
        var check = new Border
        {
            Width = 18, Height = 18, CornerRadius = new Avalonia.CornerRadius(9), Background = new SolidColorBrush(previewAccent),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Avalonia.Thickness(4), IsVisible = false,
            Child = new TextBlock { Text = "✓", FontSize = 11, FontWeight = Avalonia.Media.FontWeight.Bold,
                Foreground = new SolidColorBrush(ContrastColor(previewAccent)), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextAlignment = Avalonia.Media.TextAlignment.Center },
        };
        var preview = new Border
        {
            Width = 148, Height = 62, CornerRadius = new Avalonia.CornerRadius(7), BorderThickness = new Avalonia.Thickness(1),
            BorderBrush = new SolidColorBrush(Blend(previewBg, Colors.White, 0.13)), Background = new SolidColorBrush(previewBg),
            Child = new Grid { Children = { mini, check } },
        };
        var label = new TextBlock
        {
            Text = name, FontSize = 12, FontWeight = Avalonia.Media.FontWeight.SemiBold, Classes = { "muted" }, Margin = new Avalonia.Thickness(1, 7, 0, 0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var card = new Border
        {
            Width = 164, Height = 116, CornerRadius = new Avalonia.CornerRadius(10), BorderThickness = new Avalonia.Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#303035")), Background = (IBrush)this.FindResource("Lift")!, Padding = new Avalonia.Thickness(7),
            Child = new StackPanel { Spacing = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Children = { preview, label } },
        };
        var btn = new Button
        {
            Classes = { "ghost", "theme-card" }, Width = 164, Height = 116, Padding = new Avalonia.Thickness(0), Margin = new Avalonia.Thickness(0, 0, 8, 8),
            CornerRadius = new Avalonia.CornerRadius(10), Content = card,
        };
        AutomationProperties.SetName(btn, $"{name} color theme");
        btn.Click += (_, _) => vm.Settings.ThemeName = name;
        ThemeSwatches.Children.Add(btn);

        var swatch = new Border
        {
            Width = 13, Height = 13, CornerRadius = new Avalonia.CornerRadius(3),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var option = new RadioButton
        {
            GroupName = "simpleThemes",
            Theme = (Avalonia.Styling.ControlTheme)this.FindResource("SimpleThemeChoice")!,
            Content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 7,
                Children =
                {
                    swatch,
                    new TextBlock { Text = name, FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
                }
            }
        };
        AutomationProperties.SetName(option, $"{name} color theme");
        option.Click += (_, _) => vm.Settings.ThemeName = name;
        SimpleThemeChoices.Children.Add(option);
        _tiles.Add(new ThemeTile(name, card, preview, label, check, nav, top, sampleLine, accentSample, option, swatch, bg, accent));
    }

    private static Color Blend(Color baseColor, Color tint, double amount) => Color.FromRgb(
        (byte)Math.Clamp(baseColor.R + (tint.R - baseColor.R) * amount, 0, 255),
        (byte)Math.Clamp(baseColor.G + (tint.G - baseColor.G) * amount, 0, 255),
        (byte)Math.Clamp(baseColor.B + (tint.B - baseColor.B) * amount, 0, 255));

    private static void ApplyPreviewColors(ThemeTile tile, Color bg, Color accent)
    {
        tile.Preview.Background = new SolidColorBrush(bg);
        tile.Preview.BorderBrush = new SolidColorBrush(Blend(bg, Colors.White, 0.13));
        tile.NavSurface.Background = new SolidColorBrush(Blend(bg, Colors.White, 0.075));
        tile.TopSurface.Background = new SolidColorBrush(Blend(bg, Colors.White, 0.055));
        tile.SampleLine.Background = new SolidColorBrush(Blend(bg, Colors.White, 0.42));
        tile.AccentSample.Background = new SolidColorBrush(accent);
        tile.Swatch.Background = tile.AccentSample.Background;
        if (tile.Check.Child is TextBlock checkmark)
            checkmark.Foreground = new SolidColorBrush(ContrastColor(accent));
        tile.Check.Background = new SolidColorBrush(accent);
    }

    private static Color ContrastColor(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        var luminance = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        return luminance > 0.42 ? Color.Parse("#0E0E10") : Color.Parse("#F5F5F7");
    }

    private bool _layoutWired;

    /// <summary>Trocar o layout pede confirmação e reinicia o app (o layout é fixo durante a execução).</summary>
    private void WireLayout(ViewModels.MainViewModel vm)
    {
        if (_layoutWired) return;
        _layoutWired = true;
        void Sync() { SimpleRadio.IsChecked = vm.Settings.SimpleLayout; DetailedRadio.IsChecked = !vm.Settings.SimpleLayout; }
        Sync();
        async void Pick(bool simple)
        {
            if (simple == vm.Settings.SimpleLayout) return;
            var layout = simple ? "Simple" : "Detailed";
            var ok = await ConfirmAndRestart(vm, $"Switch to {layout} layout?", "Lazuli needs to restart to change the layout. Your tabs are saved.",
                () => vm.Settings.SimpleLayout = simple);
            if (!ok) Sync();
        }
        SimpleRadio.Click += (_, _) => Pick(true);
        DetailedRadio.Click += (_, _) => Pick(false);
    }

    /// <summary>
    /// Pergunta, aplica a mudança, salva e reinicia o app (layout e backend só valem ao abrir). false = o usuário cancelou ou o reinício falhou
    /// (nesse caso a mudança já ficou salva e vale na próxima abertura). Quando devolve true o processo está saindo.
    /// </summary>
    private async Task<bool> ConfirmAndRestart(ViewModels.MainViewModel vm, string title, string message, Action apply)
    {
        if (!await ConfirmRestart(title, message)) return false;
        if (!vm.Settings.RestoreTabs && !await vm.ConfirmExitAsync()) return false;
        apply();
        if (!vm.FlushSettings() || !vm.SaveSession())
        { vm.ShowToast("Couldn't save your data. Restart was cancelled."); return false; }
        if (!Updates.UpdateService.StartNewVersion(verify: false)) { vm.ShowToast("Couldn't restart: reopen the app manually"); return false; }
        // fecha na hora: some com as janelas primeiro e encerra o processo sem esperar nada
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
        {
            foreach (var w in d.Windows.ToList()) w.Hide();
            Environment.Exit(0);
        }
        return true;
    }

    private Task<bool> ConfirmRestart(string title, string message)
    {
        var dlg = new Window
        {
            Width = 360, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = "Lazuli",
            Background = (Avalonia.Media.IBrush)this.FindResource("ChromeSolid")!,
        };
        var cancel = new Button { Content = "Cancel", Classes = { "secondary" } };
        var restart = new Button { Content = "Restart", Classes = { "secondary", "default" } };
        cancel.Click += (_, _) => dlg.Close(false);
        restart.Click += (_, _) => dlg.Close(true);
        dlg.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(22), Spacing = 6,
            Children =
            {
                new TextBlock { Text = title, FontSize = 15, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" } },
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Spacing = 8, Margin = new Avalonia.Thickness(0, 18, 0, 0), Children = { cancel, restart } },
            },
        };
        return TopLevel.GetTopLevel(this) is Window owner ? dlg.ShowDialog<bool>(owner) : Task.FromResult(false);
    }

    private bool _backendWired;

    public void ShowPage(int index) { if (index >= 0 && index < _pages.Length) Nav.SelectedIndex = index; }

    /// <summary>Opções do seletor de backend: Automático, Demonstração e cada pasta válida de backends\. A escolha fica em Settings.BackendId.</summary>
    private void FillBackendChoices()
    {
        if (_backendWired || DataContext is not ViewModels.MainViewModel vm) return;
        _backendWired = true;
        // "demo" não é mais uma opção do usuário (sobra de versões antigas vale como Auto)
        var current = vm.Settings.BackendId == Contracts.BackendInfo.DemoId ? null : vm.Settings.BackendId;
        var quorumBases = new[] { "SupQ", "Xeno", "Velocity", "WeAreDevs", "WutWare", "Tricore", "Rosemary" };
        var baseFile = System.IO.Path.Combine(AppContext.BaseDirectory, "quorum-base.txt");
        string ReadQuorumBase()
        {
            try
            {
                var saved = System.IO.File.ReadAllText(baseFile).Trim();
                return quorumBases.FirstOrDefault(b => b.Equals(saved, StringComparison.OrdinalIgnoreCase)) ?? "Xeno";
            }
            catch (System.IO.IOException) { return "Xeno"; }
            catch (UnauthorizedAccessException) { return "Xeno"; }
        }
        var currentBase = ReadQuorumBase();
        var items = new List<(string? Id, string Text, string? Base)> { (null, "Auto", null) };
        foreach (var entry in Backends.BackendHost.Discovery.Backends)
        {
            if (entry.Manifest.Id == "quorum-test")
                items.AddRange(quorumBases.Select(b => ((string?)entry.Manifest.Id, $"Quorum · {b}", (string?)b)));
            else items.Add((entry.Manifest.Id, entry.Manifest.DisplayName, null));
        }
        if (current is not null && items.All(i => i.Id != current)) items.Add((current, $"{current} (not found)", null));
        int CurrentIndex() => items.FindIndex(i => i.Id == current && (i.Base is null || i.Base == currentBase));

        BackendCombo.ItemsSource = items.Select(i => new ComboBoxItem { Content = i.Text }).ToList();
        BackendCombo.SelectedIndex = CurrentIndex();
        var reverting = false; // evita que desfazer a seleção (cancelou) dispare outra pergunta
        BackendCombo.SelectionChanged += async (_, _) =>
        {
            if (reverting || BackendCombo.SelectedItem is not ComboBoxItem it) return;
            if (BackendCombo.SelectedIndex < 0 || BackendCombo.SelectedIndex >= items.Count) return;
            var choice = items[BackendCombo.SelectedIndex];
            var id = choice.Id;
            if (id == vm.Settings.BackendId && (choice.Base is null || choice.Base == currentBase)) return;
            var name = it.Content?.ToString() ?? "this backend";
            var admin = id is not null && Backends.BackendHost.Discovery.Backends.FirstOrDefault(e => e.Manifest.Id == id)?.Manifest.RequiresAdmin == true;
            var message = "Lazuli needs to restart to load the backend. Your tabs are saved."
                + (admin ? " This backend needs administrator rights, so Windows will ask for permission." : "")
                + (id is null ? " With \"Auto\", Lazuli uses the most stable backend that loads (Solara, then Madium, then Xeno)." : "");
            var ok = false;
            try
            {
                ok = await ConfirmAndRestart(vm, id is null ? "Switch to Auto?" : $"Switch to {name}?", message,
                    () =>
                    {
                        if (choice.Base is not null) System.IO.File.WriteAllText(baseFile, choice.Base);
                        vm.Settings.BackendId = id;
                    });
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                vm.ShowToast($"Couldn't save the backend choice: {ex.Message}");
            }
            if (!ok)
            {
                current = vm.Settings.BackendId;
                currentBase = ReadQuorumBase();
                reverting = true;
                BackendCombo.SelectedIndex = CurrentIndex();
                reverting = false;
            }
        };
    }

}
