using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lazuli.UI.Editing;
using Lazuli.UI.Services;

namespace Lazuli.UI.ViewModels;

public sealed record EditorFunctionItem(string Name, int Line, int Offset)
{
    public string Label => $"{Name}  ·  {Line}";
}

public sealed record ScriptInspectionItem(string Category, string Indicator, string Lines, string Detail);

public partial class MainViewModel
{
    public ObservableCollection<EditorFunctionItem> EditorFunctions { get; } = [];
    public ObservableCollection<LuauIssue> EditorIssues { get; } = [];
    public ObservableCollection<ScriptInspectionItem> ScriptInspectionFindings { get; } = [];

    [ObservableProperty] private string _editorDiagnosticsSummary = "Luau structure check is ready";
    [ObservableProperty] private bool _scriptInspectorOpen;
    [ObservableProperty] private bool _editorIssuesOpen;
    [ObservableProperty] private string _inspectionOrigin = "";
    [ObservableProperty] private string _inspectionHash = "";
    [ObservableProperty] private string _inspectionSummary = "";
    [ObservableProperty] private string _attachProgressText = "Ready";
    [ObservableProperty] private bool _hasAttachReport;

    public bool HasEditorIssues => EditorIssues.Count > 0;
    public bool HasInspectionFindings => ScriptInspectionFindings.Count > 0;

    public event Action<string>? CopyAttachReportRequested;
    public event Action<int>? NavigateToLineRequested;

    internal void SetAttachStage(string stage, string detail = "")
    {
        AttachProgressText = stage;
        CrashLog.AttachEvent(stage, detail);
        HasAttachReport = File.Exists(CrashLog.AttachTracePath);
    }

    [RelayCommand] private void CopyAttachReport() => CopyAttachReportRequested?.Invoke(CrashLog.ReadAttachReport());

    public void UpdateEditorAnalysis(string source)
    {
        ApplyEditorAnalysis(LuauEditorAnalysis.Analyze(source));
    }

    public void ApplyEditorAnalysis(LuauEditorReport report)
    {
        EditorIssues.Clear();
        foreach (var issue in report.Issues.Take(100)) EditorIssues.Add(issue);
        EditorFunctions.Clear();
        EditorFunctions.Add(new EditorFunctionItem("Jump to function…", 0, 0));
        foreach (var function in report.Functions) EditorFunctions.Add(new(function.Name, function.Line, function.Offset));
        EditorDiagnosticsSummary = report.Issues.Count switch
        {
            0 => "Luau structure: no obvious issues",
            1 => "Luau structure: 1 possible issue",
            _ => $"Luau structure: {report.Issues.Count} possible issues",
        };
        OnPropertyChanged(nameof(HasEditorIssues));
    }

    [RelayCommand]
    private async Task InspectScriptAsync()
    {
        var tab = SelectedTab;
        var source = tab?.Content ?? "";
        var report = await Task.Run(() => ScriptRiskScanner.Analyze(source));
        if (!ReferenceEquals(tab, SelectedTab)) return;
        InspectionOrigin = string.IsNullOrWhiteSpace(tab?.FilePath) ? (tab?.Title ?? "Unsaved script") : tab!.FilePath!;
        InspectionHash = report.Sha256;
        InspectionSummary = report.Findings.Count == 0
            ? "No listed indicators found. This scan cannot establish that a script is safe."
            : $"Found {report.Findings.Count} indicator(s). This is a static scan; it did not run the script or contact any address.";
        ScriptInspectionFindings.Clear();
        foreach (var finding in report.Findings)
            ScriptInspectionFindings.Add(new(finding.Category, finding.Indicator, finding.Lines, finding.Detail));
        OnPropertyChanged(nameof(HasInspectionFindings));
        ScriptInspectorOpen = true;
    }

    [RelayCommand] private void CloseScriptInspector() => ScriptInspectorOpen = false;

    [RelayCommand] private void ShowEditorIssues() => EditorIssuesOpen = true;
    [RelayCommand] private void CloseEditorIssues() => EditorIssuesOpen = false;
    [RelayCommand] private void NavigateToIssue(LuauIssue? issue)
    {
        if (issue is null) return;
        EditorIssuesOpen = false;
        NavigateToLineRequested?.Invoke(issue.Line);
    }
}
