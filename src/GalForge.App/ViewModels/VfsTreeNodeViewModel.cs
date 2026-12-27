using GalForge.App.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using GalForge.Core.Archives;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class VfsTreeNodeViewModel : ObservableObject
{
    private static readonly VfsNode PlaceholderNode = new(
        new VfsNodeId("\0placeholder"), null, "加载中…", string.Empty, VfsNodeKind.File, null, ArchiveEntryCapabilities.None);

    private readonly Func<VfsTreeNodeViewModel, Task>? _expandRequested;

    public VfsNode Node { get; }
    public VfsTreeNodeViewModel? Parent { get; }
    public bool IsPlaceholder { get; }
    public bool IsSelectable => !IsPlaceholder;
    public string Name => Node.Name;
    public string KindLabel => Node.Kind switch
    {
        VfsNodeKind.Directory => "目录",
        VfsNodeKind.Archive => "包",
        VfsNodeKind.ArchiveEntry => "资源",
        _ => "文件"
    };
    public bool IsDirectory => !IsPlaceholder && Node.Kind == VfsNodeKind.Directory;
    public bool IsArchive => !IsPlaceholder && (Node.Kind == VfsNodeKind.Archive || (Node.Capabilities & ArchiveEntryCapabilities.NestedArchive) != 0);
    public bool CanExpand => IsDirectory || IsArchive;
    public bool IsLoaded { get; set; }
    public BulkObservableCollection<VfsTreeNodeViewModel> Children { get; } = [];

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLock))] private bool _needsKey;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ToolTipText))] private string? _loadError;

    public bool ShowLock => NeedsKey || (!IsPlaceholder && (Node.Capabilities & ArchiveEntryCapabilities.Protected) != 0);
    public string ToolTipText => LoadError ?? Node.DisplayPath;

    public VfsTreeNodeViewModel(VfsNode node, VfsTreeNodeViewModel? parent = null, Func<VfsTreeNodeViewModel, Task>? expandRequested = null)
    {
        Node = node;
        Parent = parent;
        _expandRequested = expandRequested;
        if (CanExpand) Children.Add(new VfsTreeNodeViewModel(this));
    }

    private VfsTreeNodeViewModel(VfsTreeNodeViewModel parent)
    {
        Node = PlaceholderNode;
        Parent = parent;
        IsPlaceholder = true;
        IsLoaded = true;
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !IsLoaded && !IsPlaceholder && _expandRequested is { } cb)
        {
            _ = cb(this);
        }
    }

    /// <summary>Clears a prior failure so the next expand/navigate re-attempts (VFS does not cache failed sessions).</summary>
    public void ResetForRetry()
    {
        NeedsKey = false;
        LoadError = null;
        IsLoaded = false;
        Children.Clear();
        if (CanExpand) Children.Add(new VfsTreeNodeViewModel(this));
    }
}
