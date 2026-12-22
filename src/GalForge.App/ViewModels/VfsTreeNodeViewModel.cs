using System.Collections.ObjectModel;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed class VfsTreeNodeViewModel
{
    public VfsNode Node { get; }
    public string Name => Node.Name;
    public string KindLabel => Node.Kind switch
    {
        VfsNodeKind.Directory => "目录",
        VfsNodeKind.Archive => "包",
        VfsNodeKind.ArchiveEntry => "资源",
        _ => "文件"
    };
    public bool IsLoaded { get; set; }
    public bool CanExpand => Node.Kind is VfsNodeKind.Directory or VfsNodeKind.Archive;
    public ObservableCollection<VfsTreeNodeViewModel> Children { get; } = [];

    public VfsTreeNodeViewModel(VfsNode node)
    {
        Node = node;
    }
}
