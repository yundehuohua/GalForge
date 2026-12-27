using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Collections;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Diagnostics state
    public BulkObservableCollection<DiagnosticMessage> Diagnostics { get; } = [];
    public BulkObservableCollection<DiagnosticMessage> FilteredDiagnostics { get; } = [];
    [ObservableProperty] private int _diagnosticsFilterIndex;
    [ObservableProperty] private int _errorCount;
    [ObservableProperty] private int _warningCount;
    public bool HasDiagnostics => Diagnostics.Count > 0;
    public bool HasFilteredDiagnostics => FilteredDiagnostics.Count > 0;
    public bool HasErrors => ErrorCount > 0;
    public int TotalDiagnosticIssues => ErrorCount + WarningCount;
    public bool HasWarningsOrErrors => TotalDiagnosticIssues > 0;
    public string DiagnosticsBadgeText => ErrorCount > 0 && WarningCount > 0
        ? $"{ErrorCount} 错误 · {WarningCount} 警告"
        : ErrorCount > 0 ? $"{ErrorCount} 错误" : $"{WarningCount} 警告";
    public string DiagnosticsRailTooltip => $"错误 {ErrorCount} · 警告 {WarningCount}";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDiagnosticsSearchQuery))]
    private string _diagnosticsSearchQuery = string.Empty;
    [ObservableProperty] private string _diagnosticsResultCountText = string.Empty;
    [ObservableProperty] private string _diagnosticsEmptyText = "暂无诊断日志";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedDiagnosticDetailText))]
    private DiagnosticMessage? _selectedDiagnostic;
    public bool HasDiagnosticsSearchQuery => !string.IsNullOrEmpty(DiagnosticsSearchQuery);
    public string SelectedDiagnosticDetailText => SelectedDiagnostic is { } item ? BuildDiagnosticText(item) : string.Empty;

    partial void OnDiagnosticsSearchQueryChanged(string value) => ApplyDiagnosticsFilter();

    [RelayCommand]
    private void ClearDiagnosticsSearch() => DiagnosticsSearchQuery = string.Empty;

    [RelayCommand(CanExecute = nameof(HasDiagnostics))]
    private void ClearDiagnostics()
    {
        Diagnostics.Clear();
        RecountDiagnostics();
        ApplyDiagnosticsFilter();
    }

    public string BuildDiagnosticText(DiagnosticMessage item)
    {
        var sb = new StringBuilder().Append('[').Append(item.Severity).Append("][").Append(item.Code).Append(']');
        if (!string.IsNullOrEmpty(item.Source)) sb.Append(' ').Append(item.Source);
        sb.Append(": ").Append(item.Message);
        if (!string.IsNullOrEmpty(item.Detail)) sb.AppendLine().Append("  ").Append(item.Detail);
        return sb.ToString();
    }

    public string BuildDiagnosticsDumpText() => string.Join(Environment.NewLine, FilteredDiagnostics.Select(BuildDiagnosticText));

    private sealed class ForwardingDiagnosticSink(MainWindowViewModel owner) : IDiagnosticSink
    {
        public void Report(DiagnosticMessage message)
        {
            if (message is null || Volatile.Read(ref owner._disposed) != 0) return;
            if (Dispatcher.UIThread.CheckAccess())
            {
                owner.AddDiagnosticIfNotDuplicate(message);
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref owner._disposed) == 0)
                    {
                        owner.AddDiagnosticIfNotDuplicate(message);
                    }
                }, DispatcherPriority.Background);
            }
        }
    }

    private static (DiagnosticCode, DiagnosticSeverity, string?, string) DiagnosticKey(DiagnosticMessage d) =>
        (d.Code, d.Severity, d.Source, d.Message);

    private void AddDiagnosticIfNotDuplicate(DiagnosticMessage d)
    {
        var key = DiagnosticKey(d);
        if (!Diagnostics.Take(8).Any(existing => DiagnosticKey(existing) == key)) AddDiagnostic(d);
    }

    private void AddDiagnostic(DiagnosticMessage d)
    {
        Diagnostics.Insert(0, d);
        if (Diagnostics.Count > MaxDiagnosticsCount)
        {
            var expired = Diagnostics[^1];
            Diagnostics.RemoveAt(Diagnostics.Count - 1);
            if (expired.Severity == DiagnosticSeverity.Error) ErrorCount--;
            if (expired.Severity == DiagnosticSeverity.Warning) WarningCount--;
            if (FilteredDiagnostics.Count > 0 && ReferenceEquals(FilteredDiagnostics[^1], expired))
                FilteredDiagnostics.RemoveAt(FilteredDiagnostics.Count - 1);
            if (ReferenceEquals(SelectedDiagnostic, expired)) SelectedDiagnostic = null;
        }
        if (d.Severity == DiagnosticSeverity.Error) ErrorCount++;
        if (d.Severity == DiagnosticSeverity.Warning) WarningCount++;
        NotifyDiagnosticCounters();
        if (MatchesDiagnostic(d, DiagnosticsSearchQuery.Trim())) FilteredDiagnostics.Insert(0, d);
        UpdateDiagnosticResult();
    }

    internal void AddDiagnostics(IReadOnlyList<DiagnosticMessage> messages)
    {
        if (messages.Count == 0) return;
        if (messages.Count == 1) { AddDiagnosticIfNotDuplicate(messages[0]); return; }
        var seen = Diagnostics.Take(8).Select(DiagnosticKey).ToHashSet();
        var unique = messages.Where(d => seen.Add(DiagnosticKey(d))).TakeLast(MaxDiagnosticsCount).ToArray();
        if (unique.Length == 0) return;
        Diagnostics.PrependRangeCapped(unique, MaxDiagnosticsCount);
        RecountDiagnostics();
        ApplyDiagnosticsFilter();
    }

    private bool MatchesDiagnostic(DiagnosticMessage d, string query) =>
        (DiagnosticsFilterIndex switch
        {
            1 => d.Severity == DiagnosticSeverity.Error,
            2 => d.Severity == DiagnosticSeverity.Warning,
            3 => d.Severity == DiagnosticSeverity.Info,
            _ => true
        }) && (query.Length == 0 || BuildDiagnosticText(d).Contains(query, StringComparison.OrdinalIgnoreCase));

    private void ApplyDiagnosticsFilter()
    {
        string query = DiagnosticsSearchQuery.Trim();
        var selected = SelectedDiagnostic;
        FilteredDiagnostics.ReplaceAll(Diagnostics.Where(d => MatchesDiagnostic(d, query)));
        SelectedDiagnostic = selected is not null && FilteredDiagnostics.Contains(selected) ? selected : null;
        UpdateDiagnosticResult();
    }

    private void UpdateDiagnosticResult()
    {
        DiagnosticsResultCountText = $"{FilteredDiagnostics.Count:N0} / {Diagnostics.Count:N0}";
        DiagnosticsEmptyText = HasDiagnostics ? "没有符合筛选条件的诊断日志" : "暂无诊断日志";
    }

    private void RecountDiagnostics()
    {
        int errors = 0, warnings = 0;
        for (int i = 0; i < Diagnostics.Count; i++)
        {
            var sev = Diagnostics[i].Severity;
            if (sev == DiagnosticSeverity.Error) errors++;
            else if (sev == DiagnosticSeverity.Warning) warnings++;
        }
        ErrorCount = errors;
        WarningCount = warnings;
        NotifyDiagnosticCounters();
    }

    private void NotifyDiagnosticCounters()
    {
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(TotalDiagnosticIssues));
        OnPropertyChanged(nameof(HasWarningsOrErrors));
        OnPropertyChanged(nameof(DiagnosticsBadgeText));
        OnPropertyChanged(nameof(DiagnosticsRailTooltip));
    }
}
