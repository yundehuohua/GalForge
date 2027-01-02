using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Collections;
using GalForge.Core.Studio;

namespace GalForge.App.ViewModels;

public sealed record StudioTemplateTokenViewModel(string Display, string Token);

public sealed partial class StudioVariantChoiceViewModel : ObservableObject
{
    public string Key { get; }
    public string DisplayName { get; }
    public string? Outfit { get; }
    public bool IsEmpty { get; }
    public IReadOnlyList<string> LayerIds { get; }
    private readonly Action? _onBatchChanged;

    [ObservableProperty] private bool _isIncludedInBatch = true;

    public StudioVariantChoiceViewModel(SpriteVariantOptionInfo info, Action? onBatchChanged = null)
    {
        Key = info.Key;
        DisplayName = info.DisplayName;
        Outfit = info.Outfit;
        IsEmpty = info.IsEmpty;
        LayerIds = info.LayerIds;
        _onBatchChanged = onBatchChanged;
    }

    partial void OnIsIncludedInBatchChanged(bool value) => _onBatchChanged?.Invoke();

    public override string ToString() => DisplayName;
}

public sealed partial class StudioVariantAxisViewModel : ObservableObject
{
    private readonly List<StudioVariantChoiceViewModel> _allOptions;
    private readonly List<StudioVariantChoiceViewModel> _allBatchChoices;
    private readonly Action<StudioVariantAxisViewModel> _onSelectionChanged;
    private readonly Action _onBatchFilterChanged;
    private bool _suppressSelectionCallback;
    private bool _suppressBatchCallback;

    public string Id { get; }
    public string TokenName { get; }
    public string DisplayName { get; }
    public bool IsOptional { get; }
    public bool ScopedByOutfit { get; }
    public string AxisHeader => $"{DisplayName} ({AvailableOptions.Count})";

    public BulkObservableCollection<StudioVariantChoiceViewModel> AvailableOptions { get; } = [];
    public BulkObservableCollection<StudioVariantChoiceViewModel> FilteredBatchChoices { get; } = [];

    [ObservableProperty] private StudioVariantChoiceViewModel? _selectedOption;
    [ObservableProperty] private bool _isBatchFilterExpanded;
    [ObservableProperty] private string _filterQuery = string.Empty;

    public bool HasSubsetFilter => _allBatchChoices.Any(c => !c.IsIncludedInBatch);
    public int IncludedBatchCount => _allBatchChoices.Count(c => c.IsIncludedInBatch);
    public int TotalBatchCount => _allBatchChoices.Count;
    public string BatchSelectionBadge => HasSubsetFilter
        ? $"已选 {IncludedBatchCount}/{TotalBatchCount}"
        : $"全选 ({TotalBatchCount})";
    public bool CanCycleOptions => AvailableOptions.Count > 1;

    public bool MatchesDefinition(SpriteVariantAxisInfo info) =>
        string.Equals(Id, info.Id, StringComparison.Ordinal) &&
        string.Equals(TokenName, info.TokenName, StringComparison.Ordinal) &&
        string.Equals(DisplayName, info.DisplayName, StringComparison.Ordinal) &&
        IsOptional == info.IsOptional &&
        ScopedByOutfit == info.ScopedByOutfit &&
        _allOptions.Count == info.Options.Count &&
        _allOptions.Zip(info.Options).All(pair =>
            string.Equals(pair.First.Key, pair.Second.Key, StringComparison.Ordinal) &&
            string.Equals(pair.First.DisplayName, pair.Second.DisplayName, StringComparison.Ordinal) &&
            string.Equals(pair.First.Outfit, pair.Second.Outfit, StringComparison.Ordinal) &&
            pair.First.IsEmpty == pair.Second.IsEmpty &&
            pair.First.LayerIds.SequenceEqual(pair.Second.LayerIds, StringComparer.Ordinal));

    public StudioVariantAxisViewModel(
        SpriteVariantAxisInfo info,
        Action<StudioVariantAxisViewModel> onSelectionChanged,
        Action onBatchFilterChanged)
    {
        Id = info.Id;
        TokenName = info.TokenName;
        DisplayName = info.DisplayName;
        IsOptional = info.IsOptional;
        ScopedByOutfit = info.ScopedByOutfit;
        _onSelectionChanged = onSelectionChanged;
        _onBatchFilterChanged = onBatchFilterChanged;

        _allOptions = info.Options.Select(o => new StudioVariantChoiceViewModel(o)).ToList();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        _allBatchChoices = [];
        foreach (var opt in info.Options)
        {
            if (unique.Add(opt.Key))
                _allBatchChoices.Add(new StudioVariantChoiceViewModel(opt, NotifyBatchChoiceChanged));
        }

        AvailableOptions.ReplaceAll(_allOptions);
        ApplyBatchChoiceFilter();
    }

    partial void OnSelectedOptionChanged(StudioVariantChoiceViewModel? value)
    {
        if (_suppressSelectionCallback || value is null) return;
        _onSelectionChanged(this);
    }

    partial void OnFilterQueryChanged(string value) => ApplyBatchChoiceFilter();

    private void NotifyBatchChoiceChanged()
    {
        if (_suppressBatchCallback) return;
        OnPropertyChanged(nameof(HasSubsetFilter));
        OnPropertyChanged(nameof(IncludedBatchCount));
        OnPropertyChanged(nameof(BatchSelectionBadge));
        _onBatchFilterChanged();
    }

    private void ApplyBatchChoiceFilter()
    {
        string q = FilterQuery.Trim();
        var items = q.Length == 0
            ? _allBatchChoices
            : _allBatchChoices.Where(c =>
                c.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Key.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        FilteredBatchChoices.ReplaceAll(items);
    }

    public void UpdateActiveOutfit(string? outfit)
    {
        var next = ScopedByOutfit && outfit is not null
            ? _allOptions.Where(o => string.Equals(o.Outfit, outfit, StringComparison.Ordinal)).ToList()
            : _allOptions;
        if (next.Count == 0) next = _allOptions;

        string? currentKey = SelectedOption?.Key;
        _suppressSelectionCallback = true;
        try
        {
            AvailableOptions.ReplaceAll(next);
            SelectedOption = (currentKey is not null
                                 ? next.FirstOrDefault(o => string.Equals(o.Key, currentKey, StringComparison.Ordinal))
                                 : null)
                             ?? next.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionCallback = false;
        }
        OnPropertyChanged(nameof(AxisHeader));
        OnPropertyChanged(nameof(CanCycleOptions));
        PreviousOptionCommand.NotifyCanExecuteChanged();
        NextOptionCommand.NotifyCanExecuteChanged();
    }

    public void SetSelectedKeySilently(string? key, string? activeOutfit = null)
    {
        _suppressSelectionCallback = true;
        try
        {
            if (ScopedByOutfit && activeOutfit is not null)
            {
                var next = _allOptions.Where(o => string.Equals(o.Outfit, activeOutfit, StringComparison.Ordinal)).ToList();
                if (next.Count == 0) next = _allOptions;
                AvailableOptions.ReplaceAll(next);
                OnPropertyChanged(nameof(AxisHeader));
                OnPropertyChanged(nameof(CanCycleOptions));
                PreviousOptionCommand.NotifyCanExecuteChanged();
                NextOptionCommand.NotifyCanExecuteChanged();
            }

            SelectedOption = (key is not null
                                 ? AvailableOptions.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.Ordinal))
                                 : null)
                             ?? AvailableOptions.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionCallback = false;
        }
    }

    public IReadOnlySet<string>? GetAllowedBatchKeys() =>
        HasSubsetFilter
            ? _allBatchChoices.Where(c => c.IsIncludedInBatch).Select(c => c.Key).ToHashSet(StringComparer.Ordinal)
            : null;

    public void ResetBatchSelectionSilently()
    {
        _suppressBatchCallback = true;
        try
        {
            foreach (var c in _allBatchChoices) c.IsIncludedInBatch = true;
        }
        finally
        {
            _suppressBatchCallback = false;
        }
        OnPropertyChanged(nameof(HasSubsetFilter));
        OnPropertyChanged(nameof(IncludedBatchCount));
        OnPropertyChanged(nameof(BatchSelectionBadge));
    }

    [RelayCommand(CanExecute = nameof(CanCycleOptions))]
    private void PreviousOption() => StepOption(-1);

    [RelayCommand(CanExecute = nameof(CanCycleOptions))]
    private void NextOption() => StepOption(1);

    private void StepOption(int delta)
    {
        if (AvailableOptions.Count <= 1) return;
        int current = SelectedOption is null ? 0 : AvailableOptions.IndexOf(SelectedOption);
        if (current < 0) current = 0;
        int next = (current + delta + AvailableOptions.Count) % AvailableOptions.Count;
        SelectedOption = AvailableOptions[next];
    }

    [RelayCommand]
    private void SelectAllForBatch() => ApplyBatchPredicate(_ => true);

    [RelayCommand]
    private void SelectOnlyCurrentForBatch()
    {
        string? currentKey = SelectedOption?.Key;
        if (currentKey is null) return;
        ApplyBatchPredicate(c => string.Equals(c.Key, currentKey, StringComparison.Ordinal));
    }

    [RelayCommand]
    private void InvertBatchSelection() => ApplyBatchPredicate(c => !c.IsIncludedInBatch);

    [RelayCommand]
    private void ClearBatchSelection() => ApplyBatchPredicate(_ => false);

    private void ApplyBatchPredicate(Func<StudioVariantChoiceViewModel, bool> predicate)
    {
        bool changed = false;
        _suppressBatchCallback = true;
        try
        {
            foreach (var choice in _allBatchChoices)
            {
                bool next = predicate(choice);
                if (choice.IsIncludedInBatch == next) continue;
                choice.IsIncludedInBatch = next;
                changed = true;
            }
        }
        finally
        {
            _suppressBatchCallback = false;
        }
        if (changed) NotifyBatchChoiceChanged();
    }
}
