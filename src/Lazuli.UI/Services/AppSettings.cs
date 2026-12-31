using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Lazuli.UI.Services;

/// <summary>Preferências do usuário. Salvas em %APPDATA%\Lazuli\settings.json a cada mudança.</summary>
public partial class AppSettings : ObservableObject
{
    [ObservableProperty] private double _editorFontSize = 13;
    [ObservableProperty] private string _syntaxTheme = "DarkPlus";
    [ObservableProperty] private bool _wordWrap;
    [ObservableProperty] private bool _showLineNumbers = true;
    [ObservableProperty] private bool _highlightCurrentLine = true;
    [ObservableProperty] private int _tabSize = 4;
    [ObservableProperty] private bool _alwaysOnTop;
    [ObservableProperty] private bool _showOutputOnStart;
    [ObservableProperty] private bool _diagnosticsMcpEnabled;
    [ObservableProperty] private bool _restoreTabs = true;
    [ObservableProperty] private bool _showSplash = true;
    [ObservableProperty] private string _performanceMode = "Auto";
    [ObservableProperty] private bool _autoPairs = true;
    [ObservableProperty] private bool _smartBlocks = true;
    /// <summary>Layout simples: abas, editor, ações e rodapé compacto (sem barra lateral e painéis de navegação).</summary>
    [ObservableProperty] private bool _simpleLayout = true;

    // ---- Clientes ----
    [ObservableProperty] private bool _autoAttach;
    [ObservableProperty] private bool _autoSelectClients = true;
    /// <summary>Segura o mutex de instância única do Roblox para permitir várias janelas (veja Services\MultiClient.cs).</summary>
    [ObservableProperty] private bool _multiClient;

    // ---- Auto-execute: scripts da pasta Autoexec que rodam sozinhos depois do Attach ----
    [ObservableProperty] private bool _autoExecEnabled = true;
    /// <summary>Nomes de arquivo desligados na página Auto-execute (o resto da pasta roda). Não entra em CopyFrom: "Restaurar padrões" não liga scripts por conta própria.</summary>
    public List<string> AutoExecDisabled { get; set; } = [];

    // ---- Atualizações ----
    [ObservableProperty] private bool _autoUpdate = true;
    [ObservableProperty] private bool _showChangelogs = true;

    /// <summary>Barra lateral do layout detalhado só com ícones.</summary>
    [ObservableProperty] private bool _sidebarCollapsed;

    // ---- Aparência (veja Services\ThemeManager.cs) ----
    /// <summary>Nome de um tema pronto, ou "Custom" para usar CustomBackground/CustomAccent.</summary>
    [ObservableProperty] private string _themeName = "Lazuli";
    [ObservableProperty] private string _customBackground = "#131315";
    [ObservableProperty] private string _customAccent = "#3A76BD";
    /// <summary>Nome do arquivo da imagem de fundo (copiada para %LOCALAPPDATA%\Lazuli); null = sem imagem.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBackgroundImage))] private string? _backgroundImage = Services.ThemeManager.BuiltinBackground;
    /// <summary>Força do véu por cima da imagem na Home (0,70–0,97); atrás do código ele é ainda mais forte.</summary>
    [ObservableProperty] private double _imageDim = 0.85;
    [ObservableProperty] private double _imageBlur;
    [System.Text.Json.Serialization.JsonIgnore] public bool HasBackgroundImage => !string.IsNullOrEmpty(BackgroundImage);

    /// <summary>Id do backend escolhido (ex.: "xeno", "demo"). null = automático (o único instalado, senão a demonstração). Vale na próxima abertura do app.</summary>
    [ObservableProperty] private string? _backendId;

    // Geometria da janela (0 = ainda não salva). Guardada ao fechar.
    [ObservableProperty] private double _windowWidth;
    [ObservableProperty] private double _windowHeight;
    [ObservableProperty] private int _windowX;
    [ObservableProperty] private int _windowY;
    [ObservableProperty] private bool _hasWindowPos;
    [ObservableProperty] private bool _windowMaximized;

    public void CopyWindowFrom(AppSettings o)
    {
        WindowWidth = o.WindowWidth; WindowHeight = o.WindowHeight; WindowX = o.WindowX; WindowY = o.WindowY;
        HasWindowPos = o.HasWindowPos; WindowMaximized = o.WindowMaximized;
    }

    /// <summary>Copia só as preferências (não a geometria da janela).</summary>
    public void CopyFrom(AppSettings o)
    {
        EditorFontSize = o.EditorFontSize; SyntaxTheme = o.SyntaxTheme; WordWrap = o.WordWrap;
        ShowLineNumbers = o.ShowLineNumbers; HighlightCurrentLine = o.HighlightCurrentLine; TabSize = o.TabSize;
        AlwaysOnTop = o.AlwaysOnTop; ShowOutputOnStart = o.ShowOutputOnStart; RestoreTabs = o.RestoreTabs; ShowSplash = o.ShowSplash; PerformanceMode = o.PerformanceMode; AutoPairs = o.AutoPairs; SmartBlocks = o.SmartBlocks; SimpleLayout = o.SimpleLayout; SidebarCollapsed = o.SidebarCollapsed;
        DiagnosticsMcpEnabled = o.DiagnosticsMcpEnabled;
        AutoAttach = o.AutoAttach; AutoSelectClients = o.AutoSelectClients; MultiClient = o.MultiClient;
        AutoUpdate = o.AutoUpdate; ShowChangelogs = o.ShowChangelogs;
        ThemeName = o.ThemeName; CustomBackground = o.CustomBackground; CustomAccent = o.CustomAccent;
        BackgroundImage = o.BackgroundImage; ImageDim = o.ImageDim; ImageBlur = o.ImageBlur;
    }

    internal void Normalize()
    {
        TabSize = Math.Clamp(TabSize, 1, 16);
        EditorFontSize = double.IsFinite(EditorFontSize) ? Math.Clamp(EditorFontSize, 8, 72) : 13;
        ImageDim = double.IsFinite(ImageDim) ? Math.Clamp(ImageDim, 0.70, 0.97) : 0.85;
        ImageBlur = double.IsFinite(ImageBlur) ? Math.Clamp(ImageBlur, 0, 16) : 0;
        WindowWidth = double.IsFinite(WindowWidth) ? Math.Clamp(WindowWidth, 0, 16384) : 0;
        WindowHeight = double.IsFinite(WindowHeight) ? Math.Clamp(WindowHeight, 0, 16384) : 0;
        SyntaxTheme = string.IsNullOrWhiteSpace(SyntaxTheme) ? "DarkPlus" : SyntaxTheme;
        if (!Enum.TryParse<TextMateSharp.Grammars.ThemeName>(SyntaxTheme, out var syntax) || !Enum.IsDefined(syntax)) SyntaxTheme = "DarkPlus";
        PerformanceMode = PerformanceMode is "Auto" or "Normal" or "Lite" ? PerformanceMode : "Auto";
        ThemeName ??= "Lazuli"; CustomBackground ??= "#131315"; CustomAccent ??= "#3A76BD";
        if (BackgroundImage is { } image && !ThemeManager.IsBuiltin(image)
            && (image != Path.GetFileName(image) || !image.StartsWith("background-", StringComparison.OrdinalIgnoreCase)))
            BackgroundImage = null;
        AutoExecDisabled = (AutoExecDisabled ?? []).Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(10000).ToList();
    }
}

public sealed record SavedTab(string Title, string Content, bool IsMain, string? FilePath = null, string? SavedContent = null, bool Selected = false);

/// <summary>Leitura e escrita dos arquivos de configuração e sessão.</summary>
public static class Storage
{
    // Padrão do Windows: configurações pequenas em %APPDATA% (roaming); o que é grande ou específico desta máquina
    // (cache, DLL baixada do backend, logs) em %LOCALAPPDATA%. O app em si fica em %LOCALAPPDATA%\Programs\Lazuli.
    private static string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lazuli");
    internal static string LocalRoot => LocalDir;
    private static string LocalDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lazuli");
    private static string LegacyDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Executor");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Onde cada backend pode gravar dados próprios (%LOCALAPPDATA%\Lazuli\backends\&lt;id&gt;).</summary>
    public static string BackendDataRoot => Path.Combine(LocalDir, "backends");

    /// <summary>Cache de dados baixados (nomes e ícones de jogos): %LOCALAPPDATA%\Lazuli\cache. Pode ser apagado à vontade.</summary>
    public static string CacheDir => Path.Combine(LocalDir, "cache");

    /// <summary>Logs de erro: %LOCALAPPDATA%\Lazuli\logs.</summary>
    public static string LogDir => Path.Combine(LocalDir, "logs");

    /// <summary>Scripts do usuário: %APPDATA%\Lazuli\Scripts.</summary>
    public static string ScriptsDir => Path.Combine(Dir, "Scripts");

    /// <summary>Scripts que rodam depois do Attach: %APPDATA%\Lazuli\Autoexec.</summary>
    public static string AutoExecDir => Path.Combine(Dir, "Autoexec");

    /// <summary>Redireciona todos os dados dos testes antes de criar view models ou gravar logs.</summary>
    internal static void UseTestDirectory(string directory)
    {
        var root = Path.GetFullPath(directory);
        Dir = Path.Combine(root, "roaming");
        LocalDir = Path.Combine(root, "local");
        LegacyDir = Path.Combine(root, "legacy");
    }

    /// <summary>Versões anteriores (com outro nome) guardavam tudo em %APPDATA%\Executor. Na primeira abertura do Lazuli, move para os lugares novos (uma vez).</summary>
    internal static void MigrateLegacyData() => MigrateLegacyData(LegacyDir, Dir, LocalDir);

    internal static void MigrateLegacyData(string old, string roamingDirectory, string localDirectory)
    {
        try
        {
            if (!Directory.Exists(old)) return;
            Directory.CreateDirectory(roamingDirectory);
            Directory.CreateDirectory(localDirectory);
            // item por item: só move o que ainda não existe no destino (nunca sobrescreve nada do Lazuli)
            void Move(string name, string destDir)
            {
                var from = Path.Combine(old, name);
                var to = Path.Combine(destDir, name);
                try
                {
                    if (File.Exists(from) && !File.Exists(to))
                    {
                        try { File.Move(from, to); }
                        catch (IOException) { File.Copy(from, to, overwrite: false); } // redirected roaming profile may be on another volume
                    }
                    else if (Directory.Exists(from) && !Directory.Exists(to))
                    {
                        try { Directory.Move(from, to); }
                        catch (IOException) { CopyMigrationDirectory(from, to); }
                    }
                }
                catch (Exception ex) { CrashLog.Write("data migration: " + name, ex); }
            }
            foreach (var n in new[] { "settings.json", "session.json", "Scripts" }) Move(n, roamingDirectory);
            foreach (var n in new[] { "backends", "cache", "logs" }) Move(n, localDirectory);
            if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
        }
        catch { /* sem migração, o app começa com padrões: nunca impede de abrir */ }
    }

    internal static void CopyMigrationDirectory(string source, string destination)
    {
        var stage = destination + ".migration-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(stage);
            foreach (var file in SafePaths.FilesWithoutLinks(source))
            {
                var target = Path.Combine(stage, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            Directory.Move(stage, destination);
            // Keep the source as a backup when a cross-volume move required copying.
        }
        finally { try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { } }
    }

    private static string SettingsFile => Path.Combine(Dir, "settings.json");
    private static string SessionFile => Path.Combine(Dir, "session.json");

    public static string? LastError { get; private set; }

    public static AppSettings LoadSettings() => LoadSettings(SettingsFile);

    internal static AppSettings LoadSettings(string file)
    {
        var settings = ReadJson<AppSettings>(file, 1024 * 1024) ?? new AppSettings();
        // Loading preserves every preference. CopyFrom intentionally has different semantics for reset.
        settings.Normalize();
        return settings;
    }

    public static bool SaveSettings(AppSettings s) => SaveSettings(SettingsFile, s);

    internal static bool SaveSettings(string file, AppSettings settings) => TryWrite(file, () =>
    {
        settings.Normalize();
        var json = JsonSerializer.Serialize(settings, Json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 1024 * 1024) throw new IOException("The settings file is too large.");
        return json;
    });

    public static List<SavedTab> LoadSession() => LoadSession(SessionFile);

    internal static List<SavedTab> LoadSession(string file)
    {
        var raw = ReadJson<List<SavedTab?>>(file, 64 * 1024 * 1024) ?? [];
        var normalized = NormalizeSession(raw);
        if (raw.Count > 0 && normalized.Count == 0)
        {
            ReportError(new InvalidDataException("The saved session contained no valid tabs; trying its backup."));
            return NormalizeSession(ReadJson<List<SavedTab?>>(file + ".bak", 64 * 1024 * 1024) ?? []);
        }
        return normalized;
    }

    internal static List<SavedTab> NormalizeSession(IEnumerable<SavedTab?> tabs)
    {
        var result = new List<SavedTab>(); long total = 0; var hasMain = false;
        foreach (var tab in tabs)
        {
            if (tab is null || tab.Content is null || tab.Content.Length > 5 * 1024 * 1024) continue;
            if (result.Count >= 100 || total + tab.Content.Length > 32 * 1024 * 1024) break;
            var main = tab.IsMain && !hasMain; hasMain |= main;
            var path = tab.FilePath;
            if (path is not null)
            {
                try { path = Path.GetFullPath(path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { path = null; }
            }
            result.Add(tab with { Title = string.IsNullOrWhiteSpace(tab.Title) ? "Untitled" : tab.Title[..Math.Min(tab.Title.Length, 256)], IsMain = main, FilePath = path });
            total += tab.Content.Length;
        }
        return result;
    }

    public static bool SaveSession(IEnumerable<SavedTab> tabs) => SaveSession(SessionFile, tabs);

    internal static bool SaveSession(string file, IEnumerable<SavedTab> tabs) => TryWrite(file, () =>
    {
        var snapshot = tabs.ToList();
        // Never silently truncate the user's current editing session.
        if (snapshot.Count > 100 || snapshot.Any(t => t.Content.Length > 5 * 1024 * 1024)
            || snapshot.Sum(t => (long)t.Content.Length) > 32 * 1024 * 1024)
            throw new IOException("This session is too large to restore automatically. Save the open scripts to files before closing.");
        var json = JsonSerializer.Serialize(snapshot, Json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 64 * 1024 * 1024)
            throw new IOException("This session is too large to restore automatically. Save the open scripts to files before closing.");
        return json;
    });

    public static bool ClearSession()
    {
        try { File.Delete(SessionFile); File.Delete(SessionFile + ".bak"); return true; }
        catch (Exception ex) { ReportError(ex); return false; }
    }

    private static T? ReadJson<T>(string file, int maxBytes) where T : class
    {
        foreach (var candidate in new[] { file, file + ".bak" })
        {
            try
            {
                if (File.Exists(candidate) && JsonSerializer.Deserialize<T>(AtomicFile.ReadText(candidate, maxBytes)) is { } value) return value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { ReportError(ex); }
        }
        return null;
    }

    private static bool TryWrite(string file, Func<string> serialize)
    {
        try { AtomicFile.WriteText(file, serialize()); LastError = null; return true; }
        catch (Exception ex) { ReportError(ex); return false; }
    }

    private static void ReportError(Exception ex)
    {
        LastError = ex.Message;
        CrashLog.Write("storage", ex);
    }
}
