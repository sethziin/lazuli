using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lazuli.Contracts;
using Lazuli.UI.Services;

namespace Lazuli.UI.ViewModels;

/// <summary>
/// Versão do Roblox: quando o backend diz qual versão suporta e o Roblox aberto é outra, oferece baixar a suportada
/// (da CDN oficial, numa pasta do Lazuli) e abrir o Roblox nela. Serve para downgrade e upgrade.
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty] private bool _versionOpen;
    [ObservableProperty] private string _versionTitle = "";
    [ObservableProperty] private string _versionText = "";
    [ObservableProperty] private string _versionPrimaryLabel = "";
    [ObservableProperty] private bool _versionCanPrimary;
    [ObservableProperty] private bool _versionBusy;
    [ObservableProperty] private double _versionProgress;
    [ObservableProperty] private string _versionProgressText = "";
    [ObservableProperty] private string _versionError = "";

    private string? _supportedVersion;
    private CancellationTokenSource? _versionCts;
    private readonly HashSet<string> _versionPrompted = new(StringComparer.OrdinalIgnoreCase);

    public string VersionCloseLabel => VersionBusy ? "Cancel" : "OK";
    partial void OnVersionBusyChanged(bool value) => OnPropertyChanged(nameof(VersionCloseLabel));

    /// <summary>Configurações → Roblox version: abre o diálogo mesmo sem diferença de versão.</summary>
    [RelayCommand]
    private async Task OpenRobloxVersion()
    {
        VersionError = "";
        VersionTitle = "Roblox version";
        VersionText = "Checking which version is supported…";
        VersionCanPrimary = false;
        VersionOpen = true;
        await LoadSupportedVersion();
        ComposeVersionDialog(mismatch: false);
    }

    /// <summary>Depois de um Attach que não deu certo: se o Roblox aberto não é a versão suportada, mostra o aviso (uma vez por versão).</summary>
    private async Task CheckVersionAfterAttach()
    {
        try
        {
            if (VersionOpen) return;
            await LoadSupportedVersion();
            if (_supportedVersion is null) return;
            var running = RobloxDeployer.RunningVersions();
            var wrong = running.FirstOrDefault(v => !v.Equals(_supportedVersion, StringComparison.OrdinalIgnoreCase));
            if (wrong is null || !_versionPrompted.Add(wrong)) return;
            VersionError = "";
            ComposeVersionDialog(mismatch: true);
            VersionOpen = true;
        }
        catch { /* aviso opcional: nunca atrapalha o Attach */ }
    }

    private string? _liveVersion;
    private RobloxIntel.Tracker? _tracker;

    private async Task LoadSupportedVersion()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var v = await _session.GetSupportedTargetVersionAsync(cts.Token);
            if (RobloxDeployer.IsValidVersion(v)) _supportedVersion = v!.ToLowerInvariant();
        }
        catch { /* sem rede: fica com o que já sabia */ }
        // só informação para o usuário (versão atual do Roblox e rastreador): falha = não mostra, nunca atrapalha
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var live = RobloxIntel.LiveVersionAsync(cts.Token);
            var tracker = RobloxIntel.TrackerAsync(Backend.DisplayName, cts.Token);
            _liveVersion = await live ?? _liveVersion;
            _tracker = await tracker ?? _tracker;
        }
        catch { }
    }

    /// <summary>Linhas informativas do diálogo: versão atual do Roblox, o que o rastreador diz do backend e o que fazer se o Roblox exigir atualização.</summary>
    private string IntelText(string supported, string? wrongRunning)
    {
        var lines = new List<string>();
        var live = _liveVersion;
        if (live is not null)
            lines.Add($"Roblox's current version: {live}" + (live.Equals(supported, StringComparison.OrdinalIgnoreCase) ? " (the one this backend supports)" : " (not the one this backend supports)"));
        if (_tracker is { } t)
        {
            var rbx = t.RobloxVersion is null ? "" : $", Roblox {t.RobloxVersion}";
            lines.Add($"{Backend.DisplayName} on weao.xyz (community tracker): v{t.Version}{rbx}, " + (t.Updated == true ? "marked as updated" : t.Updated == false ? "NOT marked as updated" : "update status unknown"));
            if (t.RobloxVersion is not null && !t.RobloxVersion.Equals(supported, StringComparison.OrdinalIgnoreCase))
                lines.Add($"The tracker lists {t.RobloxVersion} for {Backend.DisplayName}, but this backend reports {supported}: a {Backend.DisplayName} update may be out.");
        }
        var behind = (live is not null && !live.Equals(supported, StringComparison.OrdinalIgnoreCase)) || wrongRunning is not null;
        if (behind)
            lines.Add($"If Roblox says it must update, don't let it: updating breaks the injection. Stay on the supported version above, or wait for the {Backend.DisplayName} update.");
        return string.Join("\n", lines);
    }

    private void ComposeVersionDialog(bool mismatch)
    {
        var supported = _supportedVersion;
        if (supported is null)
        {
            VersionTitle = "Roblox version";
            VersionText = "The current backend doesn't say which Roblox version it supports (or it couldn't be checked right now).";
            VersionCanPrimary = false;
            return;
        }
        var running = RobloxDeployer.RunningVersions();
        var wrong = running.FirstOrDefault(v => !v.Equals(supported, StringComparison.OrdinalIgnoreCase));
        var installed = InstallDirOf(supported) is not null;

        VersionTitle = mismatch || wrong is not null ? "Version mismatch" : "Roblox version";
        VersionText = wrong is not null
            ? $"Your Roblox client ({wrong}) isn't supported by this build.\n\nSupported client: {supported}"
            : $"Supported client: {supported}" + (running.Count > 0 ? "\nThe open Roblox already matches." : "");
        if (installed) VersionText += "\n\nThis version is already on this PC.";
        else if (!_session.CanDownloadTargetVersion && !RobloxDeployer.IsInstalled(supported))
        {
            // o download oficial não serviria (falta o preparo do fornecedor do backend): explica em vez de oferecer
            VersionText += "\n\nThis version isn't on this PC yet. " + (_session.TargetVersionHelp ?? "This backend can't download it for you.");
            if (IntelText(supported, wrong) is { Length: > 0 } extra0) VersionText += "\n\n" + extra0;
            VersionCanPrimary = false;
            return;
        }
        if (IntelText(supported, wrong) is { Length: > 0 } extra) VersionText += "\n\n" + extra;
        VersionPrimaryLabel = !installed ? "Install supported version"
            : wrong is not null ? "Restart Roblox on it" : "Open Roblox on it";
        VersionCanPrimary = true;
    }

    /// <summary>Pasta onde a versão já está: a que o backend indica (conferida pelo app) ou a de downloads do Lazuli. null = não está no PC.</summary>
    private string? InstallDirOf(string version)
    {
        string? fromBackend = null;
        try { fromBackend = _session.FindTargetInstall(version); } catch { /* backend com defeito: ignora */ }
        if (fromBackend is not null && RobloxDeployer.IsSafeInstallDir(fromBackend, version)) return Path.GetFullPath(fromBackend);
        if (!RobloxDeployer.IsInstalled(version)) return null;
        var own = Path.GetDirectoryName(RobloxDeployer.PlayerPath(version))!;
        // a versão oficial baixada só conta como pronta se o backend não precisar de preparo (ex.: patch) ou já o tiver feito
        try { return _session.IsTargetInstallReady(own) ? own : null; }
        catch { return null; }
    }

    [RelayCommand]
    private async Task VersionPrimary()
    {
        var supported = _supportedVersion;
        if (supported is null || VersionBusy) return;
        VersionError = "";
        var installDir = InstallDirOf(supported);
        var officialHere = RobloxDeployer.IsInstalled(supported);
        if (installDir is null && !officialHere && !_session.CanDownloadTargetVersion) { ComposeVersionDialog(mismatch: false); return; }
        if (installDir is null)
        {
            VersionBusy = true;
            VersionProgress = 0;
            VersionProgressText = "Starting…";
            _versionCts = new CancellationTokenSource();
            var progress = new Progress<(string Text, double Fraction)>(p =>
            {
                VersionProgressText = p.Text;
                VersionProgress = Math.Clamp(p.Fraction * 100, 0, 100);
            });
            try
            {
                var own = Path.GetDirectoryName(RobloxDeployer.PlayerPath(supported))!;
                // alguns backends precisam preparar a versão baixada (ex.: aplicar um patch), numa pasta nossa; o Roblox instalado não é tocado
                async Task PrepareAsync()
                {
                    Log(LogLevel.Info, $"Preparing Roblox {supported} for {Backend.DisplayName}…");
                    await _session.PrepareTargetInstallAsync(own, supported, progress, _versionCts!.Token);
                }
                if (officialHere && !_session.IsTargetInstallReady(own))
                {
                    // a pasta que já existe não serve a este backend: tenta preparar; se continuar sem servir (ex.: foi patchada por outro backend), baixa a oficial de novo
                    await PrepareAsync();
                    if (!_session.IsTargetInstallReady(own)) { Log(LogLevel.Info, "The downloaded Roblox was prepared for another backend; downloading a clean copy."); officialHere = false; }
                }
                if (!officialHere)
                {
                    Log(LogLevel.Info, $"Downloading Roblox {supported} from Roblox's servers…");
                    await RobloxDeployer.InstallAsync(supported, progress, _versionCts.Token);
                    Log(LogLevel.Success, $"Roblox {supported} is ready.");
                }
                if (!_session.IsTargetInstallReady(own))
                {
                    await PrepareAsync();
                    if (!_session.IsTargetInstallReady(own)) throw new InvalidOperationException($"{Backend.DisplayName} couldn't prepare this Roblox version.");
                    Log(LogLevel.Success, $"Roblox {supported} is ready for {Backend.DisplayName}.");
                }
            }
            catch (OperationCanceledException) when (_versionCts.IsCancellationRequested)
            {
                Log(LogLevel.Warning, "Canceled.");
                VersionBusy = false;
                return;
            }
            catch (Exception ex)
            {
                VersionError = ex.Message;
                Log(LogLevel.Error, "Couldn't install Roblox: " + ex.Message);
                VersionBusy = false;
                return;
            }
            finally { _versionCts?.Dispose(); _versionCts = null; }
            VersionBusy = false;
            ComposeVersionDialog(mismatch: false);
            return;
        }

        try
        {
            if (RobloxDeployer.RunningVersions().Any(v => !v.Equals(supported, StringComparison.OrdinalIgnoreCase)))
            {
                if (IsAttached) { await Task.Run(() => _session.Detach()); IsAttached = false; }
                await RobloxDeployer.CloseRunningAsync();
            }
            RobloxDeployer.LaunchFrom(installDir!);
            Log(LogLevel.Info, $"Opening Roblox {supported}. Join a game, then attach.");
            VersionOpen = false;
            ShowToast("Opening Roblox…");
            _ = RefreshClients();
        }
        catch (Exception ex)
        {
            VersionError = "Couldn't open Roblox: " + ex.Message;
            Log(LogLevel.Error, VersionError);
        }
    }

    [RelayCommand]
    private void VersionClose()
    {
        if (VersionBusy) { _versionCts?.Cancel(); return; }
        VersionOpen = false;
    }
}
