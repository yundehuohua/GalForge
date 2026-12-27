using GalForge.App.Presentation;
using GalForge.App.ViewModels;
using GalForge.Core.Archives;
using GalForge.Core.Vfs;

namespace GalForge.App.Tests;

public sealed class UiFormatTests
{
    private static VfsNode FileNode(ArchiveEntryCapabilities flags) =>
        new(new("file"), new VfsNodeId("root"), "asset.bin", "/asset.bin", VfsNodeKind.File, 200, flags);

    [Theory]
    [InlineData(ArchiveEntryCapabilities.PreviewImage, true)]
    [InlineData(ArchiveEntryCapabilities.SpriteMetadata, true)]
    [InlineData(ArchiveEntryCapabilities.PreviewAudio, false)]
    [InlineData(ArchiveEntryCapabilities.PreviewText, false)]
    [InlineData(ArchiveEntryCapabilities.None, false)]
    public void StudioAcceptsOnlySupportedMedia(ArchiveEntryCapabilities capabilities, bool allowed)
    {
        var node = FileNode(capabilities);
        Assert.Equal(allowed, UiFormat.CanSendToStudio(node));
        Assert.True(UiFormat.IsListExportable(node));
        Assert.True(UiFormat.IsListExportable(node with { Kind = VfsNodeKind.ArchiveEntry }));
    }

    [Fact]
    public void ModelGroupCanBeOpenedAndExportedAsASingleFileFromParent()
    {
        var group = FileNode(ArchiveEntryCapabilities.NestedArchive | ArchiveEntryCapabilities.CompanionGroup)
            with { Kind = VfsNodeKind.Archive };
        Assert.True(UiFormat.IsContainer(group));
        Assert.True(UiFormat.IsListExportable(group));
        Assert.Equal("模型资源组", UiFormat.KindLabel(group));
    }

    [Fact]
    public void ModelSelectionRetainsDistinctDirectoriesAndSkipsSharedAssets()
    {
        var model = FileNode(ArchiveEntryCapabilities.CompanionGroup) with { DisplayPath = "A/test.moc3" };
        var manifest = model with { Id = new("manifest"), DisplayPath = "A/test.model3.json" };
        var asset = FileNode(ArchiveEntryCapabilities.PreviewImage) with { DisplayPath = "img/tex.png" };
        var selection = new MainWindowViewModel.ModelSelection();
        Assert.True(selection.Include(model, asset));
        Assert.False(selection.Include(manifest, asset with { Id = new("other") }));
        Assert.True(selection.Include(model with { DisplayPath = "B/test.moc3" }, asset));
        Assert.True(selection.Include(model with { ParentId = new("other-package") }, asset));
    }

    [Fact]
    public void UnavailableAndContainerRowsAreExcluded()
    {
        var image = FileNode(ArchiveEntryCapabilities.PreviewImage);
        Assert.False(UiFormat.CanSendToStudio(null));
        foreach (var item in new[]
        {
            image with { Kind = VfsNodeKind.Archive },
            image with { Kind = VfsNodeKind.Directory },
            image with { Capabilities = image.Capabilities | ArchiveEntryCapabilities.NestedArchive },
            image with { Metadata = new Dictionary<string, string> { ["unavailableReason"] = "missing" } }
        })
        {
            Assert.False(UiFormat.IsListExportable(item));
            Assert.False(UiFormat.CanSendToStudio(item));
        }
    }

    [Fact]
    public void FolderPathHandlesDriveRootsAndVirtualSeparators()
    {
        var node = FileNode(ArchiveEntryCapabilities.Directory) with
            { ParentId = null, Name = "Game", DisplayPath = "/", Kind = VfsNodeKind.Directory };
        Assert.Equal("Game", UiFormat.FolderPath(node));
        Assert.Equal(@"D:\Game", UiFormat.FolderPath(node, @"D:\Game\"));
        Assert.Equal(@"D:\", UiFormat.FolderPath(node, @"D:\"));
        Assert.Equal(@"/images", UiFormat.FolderPath(node with { ParentId = new VfsNodeId("root"), DisplayPath = "/images/" }));
        Assert.Equal(@"D:\", new RecentPathEntry(@"D:\", true, DateTimeOffset.UtcNow).DisplayName);
    }

    [Fact]
    public void TextLimitDescribesByteCountAndBlendLabelChangesWithMode()
    {
        Assert.Contains("256 KB", UiFormat.TextPreviewLimit(256 * 1024));
        var layer = new StudioLayerViewModel(new("id", "name", "ref"));
        Assert.Empty(layer.BlendModeShortLabel);
        layer.BlendMode = GalForge.Core.Studio.SpriteBlendMode.Screen;
        Assert.Equal("滤色", layer.BlendModeShortLabel);
    }

    [Fact]
    public void HostFilesAndArchiveEntriesHaveDistinctActions()
    {
        Assert.Equal("导出当前列表 (10)", UiFormat.ExtractListLabel(10, false));
        Assert.Equal("解包当前列表 (10)", UiFormat.ExtractListLabel(10, true));
        Assert.Equal("可导出文件 10", UiFormat.ExtractCountLabel(10, false));
        Assert.Equal("可解包文件 10", UiFormat.ExtractCountLabel(10, true));
    }
}
