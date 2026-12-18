using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Lazuli.Contracts;
using Lazuli.Diagnostics;
using Lazuli.UI.Services;
using Lazuli.UI.Updates;

namespace Lazuli.UI.ViewModels;

public partial class MainViewModel
{
    private DiagnosticStore? _diagnosticStore;
    private DiagnosticServer? _diagnosticServer;
    [ObservableProperty] private string _diagnosticsMcpStatus = "Off";

    private void InitializeMcpDiagnostics()
    {
        Settings.PropertyChanged += OnDiagnosticsSettingChanged;
        ConfigureMcpDiagnostics();
    }

    private void OnDiagnosticsSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.DiagnosticsMcpEnabled)) ConfigureMcpDiagnostics();
    }

    private void ConfigureMcpDiagnostics()
    {
        StopDiagnosticServer();
        DiagnosticsMcpStatus = "Off";
        if (!Settings.DiagnosticsMcpEnabled) return;
        try
        {
            var store = new DiagnosticStore(AppInfo.VersionText, AppInfo.Channel);
            _diagnosticStore = store;
            _diagnosticServer = new DiagnosticServer(store, AppInfo.Channel, ex => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_diagnosticStore, store)) return;
                CrashLog.Write("MCP diagnostics", ex);
                Settings.DiagnosticsMcpEnabled = false;
                DiagnosticsMcpStatus = "Unavailable";
                Log(LogLevel.Warning, "MCP diagnostics stopped. Application Output remains available.");
            }));
            DiagnosticsMcpStatus = "On — local clients can read new Output messages";
            Log(LogLevel.Info, "MCP diagnostics enabled. Local MCP clients can read application status and new Output messages.");
        }
        catch (Exception ex)
        {
            StopDiagnosticServer();
            Settings.DiagnosticsMcpEnabled = false;
            DiagnosticsMcpStatus = "Unavailable";
            CrashLog.Write("MCP diagnostics startup", ex);
            Log(LogLevel.Warning, "MCP diagnostics could not start. Application Output remains available.");
        }
    }

    private void StopDiagnosticServer()
    {
        _diagnosticServer?.Dispose();
        _diagnosticServer = null;
        _diagnosticStore?.ClearOutput();
        _diagnosticStore = null;
    }

    private void StopMcpDiagnostics()
    {
        Settings.PropertyChanged -= OnDiagnosticsSettingChanged;
        StopDiagnosticServer();
        DiagnosticsMcpStatus = "Off";
    }
}
