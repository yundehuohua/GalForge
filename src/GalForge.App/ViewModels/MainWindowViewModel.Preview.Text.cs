using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private byte[]? _currentPreviewTextBytes;
    private bool _currentPreviewTextTruncated;
    private string? _currentPreviewTextBaseName;
    private long? _currentPreviewTextFileSize;
    private string? _currentPreviewTextDetectedEncoding;
    private bool _suppressPreviewTextSearchRefresh;
    private bool _suppressPreviewTextEncodingReload;
    private readonly List<(int Start, int Length)> _previewTextMatches = [];
    private (VfsNodeId NodeId, string Query, bool CaseSensitive, int? LineNumber)? _pendingPreviewTextJump;

    public IReadOnlyList<string> PreviewTextEncodingOptions { get; } =
        ["自动", "UTF-8", "Shift-JIS", "GBK", "UTF-16 LE", "UTF-16 BE"];

    [ObservableProperty] private bool _canSwitchPreviewTextEncoding;
    [ObservableProperty] private int _previewTextEncodingIndex;
    [ObservableProperty] private bool _isPreviewTextSearchOpen;
    [ObservableProperty] private string _previewTextSearchQuery = string.Empty;
    [ObservableProperty] private bool _previewTextSearchCaseSensitive;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewTextMatchStatus), nameof(HasPreviewTextMatches)),
     NotifyCanExecuteChangedFor(nameof(NextPreviewTextMatchCommand)),
     NotifyCanExecuteChangedFor(nameof(PrevPreviewTextMatchCommand))]
    private int _previewTextMatchCount;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewTextMatchStatus))]
    private int _previewTextMatchIndex = -1;

    public bool HasPreviewTextMatches => PreviewTextMatchCount > 0;

    public string PreviewTextMatchStatus
    {
        get
        {
            if (string.IsNullOrEmpty(PreviewTextSearchQuery)) return string.Empty;
            if (PreviewTextMatchCount == 0) return "无匹配";
            return $"{PreviewTextMatchIndex + 1} / {PreviewTextMatchCount}";
        }
    }

    public event EventHandler<(int Start, int Length)>? PreviewTextSelectionRequested;
    public event EventHandler? PreviewTextSearchFocusRequested;

    partial void OnPreviewTextEncodingIndexChanged(int value)
    {
        if (_suppressPreviewTextEncodingReload || !CanSwitchPreviewTextEncoding || _currentPreviewTextBytes is null)
            return;
        if (value is < 0 or > 5) return;

        var choice = (TextPreviewEncoding)value;
        string decoded = ResourcePreviewLoader.DecodeTextWithEncoding(
            _currentPreviewTextBytes, _currentPreviewTextTruncated, choice, out string encodingName);
        PreviewText = decoded;
        string label = _currentPreviewTextBaseName ?? SelectedFileNode?.Name ?? "text";
        PreviewInfo = $"{label} · 编码={encodingName} · {UiFormat.Size(_currentPreviewTextFileSize)}";
        RefreshPreviewTextMatches(jumpToFirst: false);
    }

    partial void OnPreviewTextSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(PreviewTextMatchStatus));
        if (_suppressPreviewTextSearchRefresh) return;
        RefreshPreviewTextMatches(jumpToFirst: true);
    }

    partial void OnPreviewTextSearchCaseSensitiveChanged(bool value)
    {
        if (_suppressPreviewTextSearchRefresh) return;
        RefreshPreviewTextMatches(jumpToFirst: true);
    }

    [RelayCommand]
    private void OpenPreviewTextSearch()
    {
        IsPreviewTextSearchOpen = true;
        if (!string.IsNullOrEmpty(PreviewTextSearchQuery))
            RefreshPreviewTextMatches(jumpToFirst: false);
        PreviewTextSearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ClosePreviewTextSearch()
    {
        IsPreviewTextSearchOpen = false;
    }

    [RelayCommand(CanExecute = nameof(HasPreviewTextMatches))]
    private void NextPreviewTextMatch()
    {
        if (_previewTextMatches.Count == 0) return;
        PreviewTextMatchIndex = (PreviewTextMatchIndex + 1) % _previewTextMatches.Count;
        RequestMatchSelection(_previewTextMatches[PreviewTextMatchIndex]);
    }

    [RelayCommand(CanExecute = nameof(HasPreviewTextMatches))]
    private void PrevPreviewTextMatch()
    {
        if (_previewTextMatches.Count == 0) return;
        PreviewTextMatchIndex = (PreviewTextMatchIndex - 1 + _previewTextMatches.Count) % _previewTextMatches.Count;
        RequestMatchSelection(_previewTextMatches[PreviewTextMatchIndex]);
    }

    internal void SetPendingPreviewTextJump(VfsNodeId nodeId, string query, bool caseSensitive, int? lineNumber)
    {
        _pendingPreviewTextJump = (nodeId, query, caseSensitive, lineNumber);
    }

    internal void ClearPendingPreviewTextJump()
    {
        _pendingPreviewTextJump = null;
    }

    private void ResetTextPreviewState()
    {
        _currentPreviewTextBytes = null;
        _currentPreviewTextTruncated = false;
        _currentPreviewTextBaseName = null;
        _currentPreviewTextFileSize = null;
        _currentPreviewTextDetectedEncoding = null;
        CanSwitchPreviewTextEncoding = false;
        _suppressPreviewTextEncodingReload = true;
        try { PreviewTextEncodingIndex = 0; }
        finally { _suppressPreviewTextEncodingReload = false; }
        _previewTextMatches.Clear();
        PreviewTextMatchCount = 0;
        PreviewTextMatchIndex = -1;
        IsPreviewTextSearchOpen = false;
        _suppressPreviewTextSearchRefresh = true;
        try { PreviewTextSearchQuery = string.Empty; }
        finally { _suppressPreviewTextSearchRefresh = false; }
        OnPropertyChanged(nameof(PreviewTextMatchStatus));
    }

    private void AttachTextPreviewState(VfsNode node, ResourcePreview.Text text)
    {
        _currentPreviewTextBytes = text.CanSwitchEncoding ? text.RawBytes : null;
        _currentPreviewTextTruncated = text.Truncated;
        _currentPreviewTextBaseName = node.Name;
        _currentPreviewTextFileSize = node.Size;
        _currentPreviewTextDetectedEncoding = text.DetectedEncoding;
        CanSwitchPreviewTextEncoding = text.CanSwitchEncoding && text.RawBytes is not null;

        _suppressPreviewTextEncodingReload = true;
        try { PreviewTextEncodingIndex = 0; }
        finally { _suppressPreviewTextEncodingReload = false; }

        if (_pendingPreviewTextJump is { } jump && jump.NodeId == node.Id)
        {
            _pendingPreviewTextJump = null;
            IsPreviewTextSearchOpen = true;
            _suppressPreviewTextSearchRefresh = true;
            try
            {
                PreviewTextSearchCaseSensitive = jump.CaseSensitive;
                PreviewTextSearchQuery = jump.Query;
            }
            finally { _suppressPreviewTextSearchRefresh = false; }

            RefreshPreviewTextMatches(jumpToFirst: false);
            if (jump.LineNumber is int lineNo && lineNo > 0)
            {
                // An explicit line number must never fall back to a match on another line.
                int? targetMatch = _previewTextMatches.Count > 0 ? FindPreviewTextMatchForLine(lineNo) : null;
                if (targetMatch is int selectedIndex)
                {
                    PreviewTextMatchIndex = selectedIndex;
                    RequestMatchSelection(_previewTextMatches[selectedIndex]);
                }
                else
                {
                    PreviewTextMatchIndex = -1;
                    // The line may still be in the preview even when its match is absent from the
                    // (possibly truncated) match list: select the real token on the line, or the line.
                    if (FindTargetLineSelection(lineNo) is { } lineSelection)
                        RequestMatchSelection(lineSelection);
                }
            }
            else if (_previewTextMatches.Count > 0)
            {
                PreviewTextMatchIndex = 0;
                RequestMatchSelection(_previewTextMatches[0]);
            }
        }
        else if (IsPreviewTextSearchOpen && !string.IsNullOrEmpty(PreviewTextSearchQuery))
        {
            RefreshPreviewTextMatches(jumpToFirst: false);
        }
    }

    private void RefreshPreviewTextMatches(bool jumpToFirst)
    {
        _previewTextMatches.Clear();
        string query = PreviewTextSearchQuery;
        string content = PreviewText;
        if (!string.IsNullOrEmpty(query) && !string.IsNullOrEmpty(content))
        {
            StringComparison comparison = PreviewTextSearchCaseSensitive
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
            const int MaxMatches = 10_000;
            int pos = 0;
            while (_previewTextMatches.Count < MaxMatches)
            {
                int idx = content.IndexOf(query, pos, comparison);
                if (idx < 0) break;
                _previewTextMatches.Add((idx, query.Length));
                pos = idx + Math.Max(1, query.Length);
            }
        }

        PreviewTextMatchCount = _previewTextMatches.Count;
        if (_previewTextMatches.Count == 0)
        {
            PreviewTextMatchIndex = -1;
        }
        else if (jumpToFirst || PreviewTextMatchIndex < 0 || PreviewTextMatchIndex >= _previewTextMatches.Count)
        {
            PreviewTextMatchIndex = 0;
            if (jumpToFirst) RequestMatchSelection(_previewTextMatches[0]);
        }
        OnPropertyChanged(nameof(PreviewTextMatchStatus));
    }

    private void RequestMatchSelection((int Start, int Length) match) =>
        PreviewTextSelectionRequested?.Invoke(this, match);

    private int? FindPreviewTextMatchForLine(int oneBasedLine)
    {
        string content = PreviewText;
        int lineStart = GetLineStartOffset(content, oneBasedLine);
        // Target line is beyond the (possibly truncated) preview: never jump to an unrelated earlier match.
        if (lineStart >= content.Length) return null;
        int lineEnd = GetLineEndOffset(content, lineStart);

        // Only accept a match that starts inside the target line; never jump to another line.
        for (int i = 0; i < _previewTextMatches.Count; i++)
        {
            int start = _previewTextMatches[i].Start;
            if (start >= lineStart && start < lineEnd) return i;
        }
        return null;
    }

    // Selects the real query occurrence inside the target line (e.g. when the match list hit its
    // cap before reaching this line), or otherwise the whole target line. Returns null when the
    // line lies beyond the (possibly truncated) preview.
    private (int Start, int Length)? FindTargetLineSelection(int oneBasedLine)
    {
        string content = PreviewText;
        int lineStart = GetLineStartOffset(content, oneBasedLine);
        if (lineStart >= content.Length) return null;
        int lineEnd = GetLineEndOffset(content, lineStart);

        string query = PreviewTextSearchQuery;
        if (!string.IsNullOrEmpty(query) && lineEnd - lineStart >= query.Length)
        {
            StringComparison comparison = PreviewTextSearchCaseSensitive
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
            int idx = content.IndexOf(query, lineStart, lineEnd - lineStart, comparison);
            if (idx >= 0) return (idx, query.Length);
        }

        int length = lineEnd - lineStart;
        return length > 0 ? (lineStart, length) : null;
    }

    private static int GetLineStartOffset(string text, int oneBasedLine)
    {
        if (oneBasedLine <= 1 || text.Length == 0) return 0;
        int line = 1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                line++;
                if (line == oneBasedLine) return i + 1;
            }
        }
        return text.Length;
    }

    private static int GetLineEndOffset(string text, int lineStart)
    {
        for (int i = lineStart; i < text.Length; i++)
            if (text[i] is '\r' or '\n') return i;
        return text.Length;
    }

}
