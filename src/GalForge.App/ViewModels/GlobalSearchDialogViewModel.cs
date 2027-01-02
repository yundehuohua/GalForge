using System.Collections.Concurrent;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Collections;
using GalForge.Application;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public sealed partial class GlobalSearchDialogViewModel : ObservableObject
{
    private readonly GlobalSearchService _searchService;
    private readonly Func<string?> _getRootPath;
    private readonly Func<IReadOnlyList<string>> _getCurrentContainerSegments;
    private readonly Func<string> _getCurrentLocationLabel;
    private readonly Func<string?, CancellationToken, OperationContext> _buildContext;
    private readonly Func<GlobalSearchHit, string, bool, bool, Task> _navigateToHitAsync;
    private CancellationTokenSource? _active;
    private GlobalSearchOptions? _resultOptions;
    private bool _scopeTouchedByUser;
    private bool _settingDefaultScope;

    public GlobalSearchDialogViewModel(
        GlobalSearchService searchService,
        Func<string?> getRootPath,
        Func<IReadOnlyList<string>> getCurrentContainerSegments,
        Func<string> getCurrentLocationLabel,
        Func<string?, CancellationToken, OperationContext> buildContext,
        Func<GlobalSearchHit, string, bool, bool, Task> navigateToHitAsync)
    {
        _searchService = searchService;
        _getRootPath = getRootPath;
        _getCurrentContainerSegments = getCurrentContainerSegments;
        _getCurrentLocationLabel = getCurrentLocationLabel;
        _buildContext = buildContext;
        _navigateToHitAsync = navigateToHitAsync;
        Results.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasResults));
            ClearResultsCommand.NotifyCanExecuteChanged();
        };
    }

    public IReadOnlyList<string> ModeOptions { get; } = ["文件名跨包检索", "脚本全文检索"];
    public IReadOnlyList<string> ScopeOptions { get; } = ["整个根目录", "当前目录/封包"];
    public BulkObservableCollection<GlobalSearchHit> Results { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanStartSearch))]
    [NotifyCanExecuteChangedFor(nameof(StartSearchCommand))]
    private string _query = string.Empty;

    [ObservableProperty] private int _selectedModeIndex;
    [ObservableProperty] private int _selectedScopeIndex;
    [ObservableProperty] private bool _useRegex;
    [ObservableProperty] private bool _caseSensitive;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanStartSearch))]
    [NotifyCanExecuteChangedFor(nameof(StartSearchCommand), nameof(CancelSearchCommand), nameof(ClearResultsCommand))]
    private bool _isSearching;

    [ObservableProperty] private string _statusText = "输入关键词，按 Enter 开始查找";
    [ObservableProperty] private string _currentLocationLabel = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanNavigateSelectedHit))]
    [NotifyCanExecuteChangedFor(nameof(NavigateSelectedHitCommand))]
    private GlobalSearchHit? _selectedHit;

    public bool HasResults => Results.Count != 0;
    public bool CanStartSearch => !IsSearching && !string.IsNullOrWhiteSpace(Query) && !string.IsNullOrWhiteSpace(_getRootPath());
    public bool CanNavigateSelectedHit => SelectedHit is not null;
    private bool CanClearResults => HasResults && !IsSearching;

    partial void OnSelectedModeIndexChanged(int value)
    {
        if (_scopeTouchedByUser) return;
        _settingDefaultScope = true;
        try { SelectedScopeIndex = value == 1 ? 1 : 0; }
        finally { _settingDefaultScope = false; }
    }

    partial void OnSelectedScopeIndexChanged(int value)
    {
        if (!_settingDefaultScope && value >= 0) _scopeTouchedByUser = true;
    }

    public void RefreshLocationContext()
    {
        CurrentLocationLabel = _getCurrentLocationLabel();
        OnPropertyChanged(nameof(CanStartSearch));
        StartSearchCommand.NotifyCanExecuteChanged();
    }

    public void CancelActiveSearch() => _active?.Cancel();

    [RelayCommand(CanExecute = nameof(IsSearching))]
    private void CancelSearch() => CancelActiveSearch();

    [RelayCommand(CanExecute = nameof(CanClearResults))]
    private void ClearResults()
    {
        SelectedHit = null;
        Results.Clear();
        _resultOptions = null;
        StatusText = "已清除查找结果";
    }

    [RelayCommand(CanExecute = nameof(CanStartSearch))]
    private async Task StartSearchAsync()
    {
        var root = _getRootPath();
        if (IsSearching || string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(Query)) return;
        RefreshLocationContext();
        var segments = _getCurrentContainerSegments().ToArray();
        var options = new GlobalSearchOptions(Query, (GlobalSearchMode)SelectedModeIndex,
            (GlobalSearchScope)SelectedScopeIndex, UseRegex, CaseSensitive);
        using var cancellation = new CancellationTokenSource();
        _active = cancellation;
        IsSearching = true;
        SelectedHit = null;
        Results.Clear();
        _resultOptions = options;
        StatusText = "正在查找…";

        var pending = new ConcurrentQueue<GlobalSearchHit>();
        bool useDispatcher = Avalonia.Application.Current is not null && Dispatcher.UIThread.CheckAccess();
        void Flush()
        {
            if (_active != cancellation || pending.IsEmpty) return;
            var selected = SelectedHit;
            var combined = Results.ToList();
            while (pending.TryDequeue(out var item)) combined.Add(item);
            Results.ReplaceAll(combined);
            if (selected is not null) SelectedHit = selected;
        }

        void Enqueue(GlobalSearchHit hit)
        {
            pending.Enqueue(hit);
            if (useDispatcher && pending.Count == 25)
                Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background);
        }

        using var timer = useDispatcher ? DispatcherTimer.Run(() =>
        {
            Flush();
            return _active == cancellation;
        }, TimeSpan.FromMilliseconds(50), DispatcherPriority.Background) : null;
        var progress = new Progress<GlobalSearchProgress>(p =>
        {
            if (_active == cancellation && !cancellation.IsCancellationRequested)
                StatusText = $"已扫描 {p.FilesScanned:N0} 个文件 · {p.MatchesFound:N0} 条结果 · {p.CurrentLocation}";
        });
        try
        {
            var context = _buildContext(root, cancellation.Token);
            var result = await _searchService.SearchAsync(root, segments, options, context, Enqueue, progress);
            Flush();
            if (!result.IsSuccess)
            {
                StatusText = result.Error?.Message ?? "查找失败";
                return;
            }

            var summary = result.Value;
            string skipped = summary.ProtectedArchivesSkipped == 0 ? "" : $" · 跳过 {summary.ProtectedArchivesSkipped:N0} 个受保护封包";
            string limit = summary.Truncated ? " · 已达到查找上限" : "";
            StatusText = $"{summary.MatchesFound:N0} 条结果 · {summary.FilesScanned:N0} 个文件 · {summary.ArchivesOpened:N0} 个封包{skipped}{limit}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Flush();
            StatusText = $"已取消 · 保留 {Results.Count:N0} 条结果";
        }
        catch (Exception ex)
        {
            Flush();
            StatusText = $"查找失败：{ex.Message}";
        }
        finally
        {
            _active = null;
            IsSearching = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanNavigateSelectedHit))]
    private Task NavigateSelectedHitAsync() => NavigateToHitAsync(SelectedHit);

    [RelayCommand]
    private async Task NavigateToHitAsync(GlobalSearchHit? hit)
    {
        if (hit is null || _resultOptions is not { } options) return;
        try
        {
            await _navigateToHitAsync(hit, options.Query, options.UseRegex, options.CaseSensitive);
        }
        catch (Exception ex)
        {
            StatusText = $"定位失败：{ex.Message}";
        }
    }
}
