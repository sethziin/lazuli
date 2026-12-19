using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Lazuli.UI.Services;

/// <summary>Um tema pronto: cor de fundo e cor de destaque. Todo o resto da paleta é calculado a partir delas.</summary>
public sealed record ThemePreset(string Name, string Background, string Accent);

/// <summary>
/// Temas do app (valem nos dois layouts). Os pincéis do Theme.axaml são instâncias únicas compartilhadas por todo o app,
/// então trocar a cor deles muda a interface inteira na hora, sem reiniciar.
/// Legibilidade: o fundo é sempre mantido escuro (cor muito clara é escurecida), o destaque ganha contraste mínimo com o
/// fundo, e com imagem de fundo as superfícies ficam entre 70% e 97% opacas por cima dela.
/// </summary>
public static class ThemeManager
{
    /// <summary>Experimental setting used only by the isolated Debug preview.</summary>
    public static bool ExperimentalTransparentPreview { get; set; }
    public static readonly IReadOnlyList<ThemePreset> Presets =
    [
        new("Graphite", "#131315", "#E4E4E7"),
        new("Lazuli", "#0F1424", "#6C8CFF"),
        new("Ocean", "#0B171B", "#4FD1C5"),
        new("Forest", "#0E1710", "#6FCF97"),
        new("Plum", "#17101D", "#C792EA"),
        new("Ember", "#1A1311", "#FF8A5B"),
        new("Rose", "#1B1115", "#F28CA6"),
    ];

    public const string Custom = "Custom";

    /// <summary>Padrão mensal embutido; preserva o identificador das preferências existentes.</summary>
    public const string BuiltinBackground = "builtin:default";
    internal static Uri MonthlyBackgroundUri(DateTime date) => new(date.Month switch
    {
        12 => "avares://Lazuli/Assets/Monthly/december.jpg",
        _ => "avares://Lazuli/Assets/default-background.jpg"
    });
    public static bool IsBuiltin(string? name) => name == BuiltinBackground;

    /// <summary>A imagem existe? (embutida sempre; arquivo, se ainda está na pasta de dados)</summary>
    private static bool ImageExists(string name)
    {
        if (IsBuiltin(name)) return true;
        try { return File.Exists(ImagePath(name)); } catch { return false; }
    }
    public const double MinDim = 0.70, MaxDim = 0.97;

    /// <summary>Imagem de fundo carregada (reduzida), ou null.</summary>
    public static Bitmap? Background { get; private set; }

    /// <summary>Disparado (na thread da interface) quando a imagem ou o desfoque mudam.</summary>
    public static event Action? BackgroundChanged;

    private static AppSettings? _settings;
    private static string? _imageDirectory;
    private static string? _loadedImage;
    private static int _imageRequest;
    private static string? _failedImage;
    private static Avalonia.Threading.DispatcherTimer? _monthTimer;
    private static GifBackground? _gif;
    private static Avalonia.Threading.DispatcherTimer? _gifTimer;
    private static bool _gifBusy;
    private static bool _animationVisible = true;
    private static CancellationTokenSource? _imageLoadCts;
    private sealed record LoadedBackground(Bitmap Image, GifBackground? Gif = null, int DelayMs = 100) : IDisposable
    {
        public void Dispose() { Image.Dispose(); Gif?.Dispose(); }
    }

    public static void Attach(AppSettings settings, string? imageDirectory = null)
    {
        if (_settings is not null) _settings.PropertyChanged -= OnSettingsChanged;
        _settings = settings;
        _imageDirectory = imageDirectory;
        settings.PropertyChanged += OnSettingsChanged;
        Apply(settings);
        if (_monthTimer is null)
        {
            _monthTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(1) };
            _monthTimer.Tick += (_, _) =>
            {
                if (_settings is { } current && IsBuiltin(current.BackgroundImage)) Apply(current);
            };
            _monthTimer.Start();
        }
    }

    private static void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettings.ThemeName) or nameof(AppSettings.CustomBackground) or nameof(AppSettings.CustomAccent)
            or nameof(AppSettings.BackgroundImage) or nameof(AppSettings.ImageDim) or nameof(AppSettings.ImageBlur)
            or nameof(AppSettings.PerformanceMode))
            Apply((AppSettings)sender!);
    }

    // ---------- paleta ----------

    public static (Color Bg, Color Accent) Resolve(AppSettings s)
    {
        var preset = Presets.FirstOrDefault(p => p.Name == s.ThemeName);
        var bgHex = preset?.Background ?? s.CustomBackground;
        var acHex = preset?.Accent ?? s.CustomAccent;
        var bg = TryParse(bgHex) ?? Color.Parse("#131315");
        var ac = TryParse(acHex) ?? Color.Parse("#E4E4E7");
        return (EnsureDark(bg), EnsureContrast(ac, bg));
    }

    public static Color? TryParse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var t = hex.Trim();
        if (!t.StartsWith('#')) t = "#" + t;
        return t.Length is 4 or 7 && Color.TryParse(t, out var c) ? Color.FromRgb(c.R, c.G, c.B) : null;
    }

    private static double Lum(Color c)
    {
        static double L(byte v) { var x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B);
    }

    private static Color Mix(Color a, Color b, double t, byte alpha = 255) => Color.FromArgb(alpha,
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    /// <summary>Texto claro precisa de fundo escuro: cores claras demais são escurecidas até ficarem legíveis.</summary>
    private static Color EnsureDark(Color c)
    {
        for (var i = 0; i < 40 && Lum(c) > 0.045; i++) c = Mix(c, Colors.Black, 0.12);
        return c;
    }

    /// <summary>O destaque (botão principal) precisa se separar do fundo: contraste mínimo 3:1.</summary>
    private static Color EnsureContrast(Color accent, Color bg)
    {
        for (var i = 0; i < 40 && (Lum(accent) + 0.05) / (Lum(bg) + 0.05) < 3.0; i++) accent = Mix(accent, Colors.White, 0.12);
        return accent;
    }

    public static void Apply(AppSettings s)
    {
        if (Application.Current is null) return;
        var (bg, accent) = Resolve(s);
        var white = Colors.White;
        // só trata como "com imagem" se o arquivo existe e não falhou ao abrir (senão as superfícies ficariam translúcidas sobre nada)
        var useImage = s.HasBackgroundImage && s.BackgroundImage != _failedImage && ImageExists(s.BackgroundImage!);
        var dim = double.IsFinite(s.ImageDim) ? Math.Clamp(s.ImageDim, MinDim, MaxDim) : 0.85;
        byte A(double v) => (byte)Math.Round(255 * v);

        var chrome = Mix(bg, white, 0.0);
        var editor = Mix(bg, Colors.Black, 0.26);
        var hover = Mix(bg, white, 0.04);

        Set("Chrome", Mix(bg, white, 0, useImage ? A(dim) : (byte)255));
        Set("Panel", Mix(bg, white, 0, useImage ? A(dim) : (byte)255));
        Set("Editor", Mix(editor, editor, 0, useImage ? A(Math.Min(1, dim + 0.04)) : (byte)255));
        Set("ChromeSolid", chrome);
        Set("Lift", useImage ? Color.FromArgb(10, 255, 255, 255) : bg);
        Set("EditorSolid", editor);
        Set("Hover", hover);
        Set("Clear", Mix(hover, hover, 0, 0)); // transparente, mas com o RGB do Hover: sem "flash" cinza nas transições
        Set("Active", Mix(bg, white, 0.08));
        Set("Line", Mix(bg, white, 0.068));
        Set("LineStrong", Mix(bg, white, 0.123));
        Set("Text", Mix(bg, white, 0.89));
        Set("Muted", Mix(bg, white, 0.55));
        Set("Faint", Mix(bg, white, 0.34));
        Set("Accent", accent);
        Set("AccentHover", Mix(accent, white, 0.5));
        Set("AccentPress", Mix(accent, Colors.Black, 0.12));
        Set("AccentLine", Mix(bg, accent, 0.4));
        Set("OnAccent", Lum(accent) > 0.35 ? Color.FromRgb(0x0E, 0x0E, 0x10) : Color.FromRgb(0xF5, 0xF5, 0xF7));

        if (ExperimentalTransparentPreview)
        {
            Set("Chrome", Color.FromArgb(150, bg.R, bg.G, bg.B));
            Set("Panel", Color.FromArgb(136, bg.R, bg.G, bg.B));
            Set("Editor", Color.FromArgb(112, editor.R, editor.G, editor.B));
            Set("Lift", Color.FromArgb(54, 255, 255, 255));
            Set("EditorSolid", Color.FromArgb(164, editor.R, editor.G, editor.B));
            Set("Hover", Color.FromArgb(48, hover.R, hover.G, hover.B));
            Set("Active", Color.FromArgb(86, bg.R, bg.G, bg.B));
            Set("Line", Color.FromArgb(76, 255, 255, 255));
            Set("LineStrong", Color.FromArgb(112, 255, 255, 255));
        }

        UpdateBackgroundImage(s);
    }

    private static void Set(string key, Color color)
    {
        if (Application.Current!.TryGetResource(key, Application.Current.ActualThemeVariant, out var v) && v is SolidColorBrush b)
            b.Color = color;
    }

    // ---------- imagem de fundo ----------

    private static string ImageDirectory => _imageDirectory ?? Storage.LocalRoot;

    public static string ImagePath(string fileName) => Path.Combine(ImageDirectory, fileName);

    private static void UpdateBackgroundImage(AppSettings s)
    {
        var name = s.BackgroundImage;
        if (string.IsNullOrEmpty(name) || name == _failedImage)
        {
            _imageLoadCts?.Cancel();
            StopGif();
            _loadedImage = null;
            ReplaceBackground(null);
            _imageRequest++;
            return;
        }
        var builtinUri = IsBuiltin(name) ? MonthlyBackgroundUri(DateTime.Now) : null;
        var animate = Perf.AnimateBackground(s);
        var imageKey = (builtinUri?.ToString() ?? name) + (animate ? ":animated" : ":static");
        if (imageKey == _loadedImage) { BackgroundChanged?.Invoke(); return; }
        _loadedImage = imageKey;
        _imageLoadCts?.Cancel();
        _imageLoadCts?.Dispose();
        _imageLoadCts = new CancellationTokenSource();
        var ct = _imageLoadCts.Token;
        StopGif();
        var request = ++_imageRequest;
        Task.Run<LoadedBackground?>(() =>
        {
            try
            {
                if (IsBuiltin(name))
                {
                    using var asset = Avalonia.Platform.AssetLoader.Open(builtinUri!);
                    return new LoadedBackground(new Bitmap(asset));
                }
                var path = ImagePath(name);
                if (!File.Exists(path)) return null;
                if (animate && Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
                {
                    GifBackground? gif = null;
                    try
                    {
                        gif = new GifBackground(path);
                        using var frame = gif.ReadNextFrame(ct) ?? throw new InvalidDataException("Empty GIF.");
                        return new LoadedBackground(ToBitmap(frame), gif, frame.DurationMs);
                    }
                    catch (OperationCanceledException) { gif?.Dispose(); return null; }
                    catch { gif?.Dispose(); /* Use a static frame if animation is unsupported. */ }
                }
                ct.ThrowIfCancellationRequested();
                using var fs = File.OpenRead(path);
                return new LoadedBackground(ImageLoader.Decode(fs, 1920));
            }
            catch { return null; }
        }).ContinueWith(t =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (request != _imageRequest) { t.Result?.Dispose(); return; }
                ReplaceBackground(t.Result?.Image);
                if (t.Result is { Gif: { } gif } loaded)
                {
                    _gif = gif;
                    _gifTimer ??= CreateGifTimer();
                    _gifTimer.Interval = TimeSpan.FromMilliseconds(loaded.DelayMs);
                    if (_animationVisible) _gifTimer.Start();
                }
                if (t.Result is null && _settings is not null) { _failedImage = name; Apply(_settings); return; } // imagem sumiu ou está corrompida
            });
        });
    }

    private static Bitmap ToBitmap(GifFrame frame) => new(Avalonia.Platform.PixelFormat.Bgra8888,
        Avalonia.Platform.AlphaFormat.Premul, frame.Pixels.GetPixels(),
        new PixelSize(frame.Pixels.Width, frame.Pixels.Height), new Vector(96, 96), frame.Pixels.RowBytes);

    private static Avalonia.Threading.DispatcherTimer CreateGifTimer()
    {
        var timer = new Avalonia.Threading.DispatcherTimer(Avalonia.Threading.DispatcherPriority.Background);
        timer.Tick += async (_, _) =>
        {
            if (_gifBusy || _gif is not { } gif || !_animationVisible) return;
            _gifBusy = true;
            try
            {
                var loaded = await Task.Run(() =>
                {
                    using var frame = gif.ReadNextFrame();
                    return frame is null ? null : new LoadedBackground(ToBitmap(frame), DelayMs: frame.DurationMs);
                });
                if (!ReferenceEquals(gif, _gif)) { loaded?.Dispose(); return; }
                if (loaded is null) { StopGif(); return; }
                ReplaceBackground(loaded.Image);
                timer.Interval = TimeSpan.FromMilliseconds(loaded.DelayMs);
            }
            catch { if (ReferenceEquals(gif, _gif)) StopGif(); }
            finally { _gifBusy = false; }
        };
        return timer;
    }

    public static void SetBackgroundAnimationVisible(bool visible)
    {
        _animationVisible = visible;
        if (!visible) _gifTimer?.Stop();
        else if (_gif is not null) _gifTimer?.Start();
    }

    public static void ReleaseBackground()
    {
        _imageRequest++;
        _imageLoadCts?.Cancel();
        _imageLoadCts?.Dispose();
        _imageLoadCts = null;
        StopGif();
        _monthTimer?.Stop();
        _monthTimer = null;
        if (_settings is not null) _settings.PropertyChanged -= OnSettingsChanged;
        _settings = null;
        _loadedImage = null;
        _failedImage = null;
        ReplaceBackground(null);
    }

    private static void StopGif()
    {
        _gifTimer?.Stop();
        var previous = _gif;
        _gif = null;
        if (previous is not null) _ = Task.Run(previous.Dispose);
    }

    private static void ReplaceBackground(Bitmap? next)
    {
        var previous = Background;
        Background = next;
        // Subscribers replace the displayed source synchronously, before releasing the old bitmap.
        BackgroundChanged?.Invoke();
        if (previous is not null && !ReferenceEquals(previous, next))
            Avalonia.Threading.Dispatcher.UIThread.Post(previous.Dispose, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>Valida e copia a imagem escolhida para a pasta de dados (o original pode ser movido depois). Devolve o nome do arquivo.</summary>
    public static string? ImportImage(string sourcePath, out string? error)
    {
        error = null;
        try
        {
            var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif")) { error = "Use a PNG, JPG, BMP, WebP or GIF image."; return null; }
            var info = new FileInfo(sourcePath);
            if (!info.Exists) { error = "That file doesn't exist anymore."; return null; }
            if (info.Length > 25L * 1024 * 1024) { error = "That image is too big (max 25 MB)."; return null; }
            using (var test = File.OpenRead(sourcePath)) using (ImageLoader.Decode(test, 64)) { }

            Directory.CreateDirectory(ImageDirectory);
            var name = $"background-{Guid.NewGuid():N}{ext}";
            File.Copy(sourcePath, ImagePath(name));
            return name;
        }
        catch { error = "Couldn't open that image."; return null; }
    }

    /// <summary>Apaga as imagens de fundo que não são mais a atual.</summary>
    public static void CleanOldImages(string? keep)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(ImageDirectory, "background-*"))
                if (!string.Equals(Path.GetFileName(f), keep, StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(f); } catch { }
        }
        catch { }
    }
}
