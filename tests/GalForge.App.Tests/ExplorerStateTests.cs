using System.IO.Compression;
using System.Text;
using GalForge.App.ViewModels;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class ExplorerStateTests(ViewModelHost host)
{
    [Fact]
    public Task ClearingFiltersPreservesTheChosenOrderAndNavigationIndex() => host.Run(async (vm, dir) =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(dir, "items")).FullName;
        foreach (string name in new[] { "a", "ccc", "bb" })
            await File.WriteAllTextAsync(Path.Combine(folder, name + ".txt"), name);

        Assert.True(await vm.OpenPathAsync(folder));
        vm.SelectedFileNode = vm.VisibleEntries[1];
        vm.SearchQuery = "b";
        Assert.Equal("1 / 1", vm.PreviewEntryPositionText);
        vm.SortByCommand.Execute(EntrySortColumn.Size);
        vm.ResetEntryFiltersCommand.Execute(null);
        Assert.Equal(new[] { "ccc.txt", "bb.txt", "a.txt" }, vm.VisibleEntries.Select(n => n.Name));
        Assert.Equal("2 / 3", vm.PreviewEntryPositionText);
        vm.NextEntryCommand.Execute(null);
        Assert.Equal("a.txt", vm.SelectedFileNode?.Name);
        Assert.False(vm.CanNextEntry);

        vm.SortByCommand.Execute(EntrySortColumn.Size);
        Assert.Equal("1 / 3", vm.PreviewEntryPositionText);
        Assert.False(vm.CanPreviousEntry);
        await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "now the largest");
        await vm.RefreshCurrentFolderCommand.ExecuteAsync(null);
        Assert.Equal("a.txt", vm.VisibleEntries[^1].Name);
    });

    [Fact]
    public Task SelectionExpandsFoldersOnceWhileCurrentListStaysFlat() => host.Run(async (vm, dir) =>
    {
        var input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(input, "parts")).FullName;
        await File.WriteAllTextAsync(Path.Combine(child, "body.txt"), "body");
        await File.WriteAllTextAsync(Path.Combine(input, "title.txt"), "title");
        Assert.True(await vm.OpenPathAsync(input));
        vm.DecodeImagesOnExtract = false;
        var folder = vm.VisibleEntries.Single(item => item.Name == "parts");
        vm.UpdateSelectedFileNodes([folder, folder]);

        var selected = Path.Combine(dir, "selected");
        await vm.ExtractSelectedAsync(selected);
        Assert.Equal("body", await File.ReadAllTextAsync(Path.Combine(selected, "parts", "body.txt")));
        Assert.False(File.Exists(Path.Combine(selected, "title.txt")));
        Assert.Contains("成功 1, 失败 0", vm.StatusText);
        Assert.False(vm.IsBusy);

        var listed = Path.Combine(dir, "listed");
        await vm.ExtractCurrentListAsync(listed);
        Assert.Equal("title", await File.ReadAllTextAsync(Path.Combine(listed, "title.txt")));
        Assert.False(Directory.Exists(Path.Combine(listed, "parts")));
        Assert.False(vm.IsBusy);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OverwriteDecisionAppliesOnlyToTheCurrentExport(bool allow) => host.Run(async (vm, dir) =>
    {
        var input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(dir, "output")).FullName;
        foreach (var name in new[] { "a.txt", "b.txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(input, name), "new");
            await File.WriteAllTextAsync(Path.Combine(output, name), "keep");
        }
        Assert.True(await vm.OpenPathAsync(input));
        vm.DecodeImagesOnExtract = false;
        var confirm = new TestConfirmation(allow);
        vm.InteractionService = confirm;
        await vm.ExtractCurrentListAsync(output);
        Assert.Equal(1, confirm.Count);
        Assert.Equal(allow ? "new" : "keep", await File.ReadAllTextAsync(Path.Combine(output, "a.txt")));
        Assert.Equal(allow ? "new" : "keep", await File.ReadAllTextAsync(Path.Combine(output, "b.txt")));
        Assert.False(vm.IsBusy);
        await vm.ExtractCurrentListAsync(output);
        Assert.Equal(2, confirm.Count);
    });

    [Fact]
    public Task RecentPathsStayClearedAfterRapidOpenAndClear() => host.Run(async (vm, dir) =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
        Assert.True(await vm.OpenPathAsync(folder + Path.DirectorySeparatorChar));
        await vm.ClearRecentPathsCommand.ExecuteAsync(null);
        Assert.Empty(vm.RecentPaths);
        Assert.True(await vm.OpenPathAsync(folder));
        Assert.Equal(folder, Assert.Single(vm.RecentPaths).FullPath);
    });

    [Fact]
    public Task BadOutputSubfolderDoesNotAbortTheRestOfTheBatch() => host.Run(async (vm, dir) =>
    {
        var zip = Path.Combine(dir, "two.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "blocked/a.txt", "z.txt" })
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(name);
            }
        }

        var output = Directory.CreateDirectory(Path.Combine(dir, "output")).FullName;
        var blocker = Path.Combine(output, "blocked");
        await File.WriteAllTextAsync(blocker, "keep");
        Assert.True(await vm.OpenPathAsync(zip));
        vm.DecodeImagesOnExtract = false;
        await vm.ExtractCurrentListAsync(output);
        Assert.Equal("keep", await File.ReadAllTextAsync(blocker));
        Assert.Equal("z.txt", await File.ReadAllTextAsync(Path.Combine(output, "z.txt")));
        Assert.Contains("失败 1", vm.StatusText);
        Assert.False(vm.IsBusy);
        Assert.Empty(Directory.GetFiles(output, "*.tmp"));
    });

    [Fact]
    public Task RefreshIsDisabledDuringExportAndCancellationPreservesTheListing() => host.Run(async (vm, dir) =>
    {
        var input = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        await File.WriteAllTextAsync(Path.Combine(input, "readme.txt"), "text");
        Assert.True(await vm.OpenPathAsync(input));
        var item = Assert.Single(vm.VisibleEntries);
        var output = Path.Combine(dir, "output");
        bool? refreshDuringExport = null;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(vm.IsBusy) || !vm.IsBusy) return;
            refreshDuringExport = vm.RefreshCurrentFolderCommand.CanExecute(null);
            vm.CancelActiveOperationCommand.Execute(null);
        };
        await vm.ExtractCurrentListAsync(output);
        Assert.False(refreshDuringExport);
        Assert.True(vm.RefreshCurrentFolderCommand.CanExecute(null));
        Assert.Same(item, Assert.Single(vm.VisibleEntries));
        Assert.False(Directory.Exists(output));
        Assert.Contains("取消", vm.StatusText);
    });

    [Fact]
    public Task FailedOpenAndBusyOpenPreservePreviousSession() => host.Run(async (vm, dir) =>
    {
        string folder = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "hello");
        Assert.True(await vm.OpenPathAsync(folder));
        Assert.Equal(folder, Assert.Single(vm.RecentPaths).FullPath);
        var root = vm.SelectedTreeNode;
        vm.SelectedFileNode = Assert.Single(vm.VisibleEntries);
        vm.IsBusy = true;
        Assert.False(await vm.OpenPathAsync(dir));
        Assert.True(vm.IsBusy);
        vm.IsBusy = false;
        Assert.False(await vm.OpenPathAsync(Path.Combine(dir, "missing")));
        Assert.Same(root, vm.SelectedTreeNode);
        Assert.Equal(folder, vm.OpenedRootPath);
        Assert.True(vm.TryGetSelectedHostPath(out var path));
        Assert.Equal(Path.Combine(folder, "a.txt"), path);
        await vm.CloseRootCommand.ExecuteAsync(null);
        Assert.False(vm.HasOpenedRoot);
        Assert.Empty(vm.TreeRoots);
        Assert.Empty(vm.VisibleEntries);
        Assert.Null(vm.SelectedFileNode);
        Assert.False(vm.CanRevealSelectedInExplorer);
    });

    [Fact]
    public Task CancellationAndPlaceholderSelectionDoNotDisturbNavigation() => host.Run(async (vm, dir) =>
    {
        var root = Directory.CreateDirectory(Path.Combine(dir, "game"));
        root.CreateSubdirectory("images");
        Assert.True(await vm.OpenPathAsync(root.FullName));
        var committed = vm.SelectedTreeNode!;
        var folder = Assert.Single(committed.Children);
        var placeholder = Assert.Single(folder.Children);
        Assert.False(placeholder.IsSelectable);
        vm.SelectedTreeNode = placeholder;
        Assert.Same(committed, vm.SelectedTreeNode);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy) vm.CancelActiveOperationCommand.Execute(null);
        };
        Assert.False(await vm.OpenPathAsync(dir));
        Assert.Same(committed, vm.SelectedTreeNode);
        Assert.True(vm.CanOpenRoot);
        await vm.OpenEntryAsync(Assert.Single(vm.VisibleEntries));
        Assert.Same(folder, vm.SelectedTreeNode);
        Assert.True(vm.CanNavigateBack);
        vm.NavigateUpCommand.Execute(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.SelectedFileNode is null) await Task.Delay(5, timeout.Token);
        Assert.Equal("images", vm.SelectedFileNode.Name);
    });

    [Fact]
    public Task SortAndFilterRetainVisibleSelectionsAndNotifyOnce() => host.Run(async (vm, dir) =>
    {
        string folder = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
        foreach (var name in new[] { "a", "ab", "b" }) await File.WriteAllTextAsync(Path.Combine(folder, name + ".txt"), name);
        Assert.True(await vm.OpenPathAsync(folder));
        vm.SelectedFileNode = vm.VisibleEntries[0];
        vm.UpdateSelectedFileNodes(vm.VisibleEntries.ToArray());
        int resets = 0;
        vm.VisibleEntries.CollectionChanged += (_, _) => resets++;
        vm.SortByCommand.Execute(EntrySortColumn.Size);
        Assert.Equal(1, resets);
        Assert.Equal(3, vm.SelectedEntryCount);
        Assert.Equal("a.txt", vm.SelectedFileNode!.Name);
        vm.SearchQuery = "ab";
        Assert.Equal("ab.txt", vm.SelectedFileNode!.Name);
        Assert.Equal(1, vm.SelectedEntryCount);
        Assert.Equal("1 / 1", vm.PreviewEntryPositionText);
        vm.MediaFilterIndex = 1;
        Assert.Empty(vm.VisibleEntries);
        Assert.Null(vm.SelectedFileNode);
        vm.ResetEntryFiltersCommand.Execute(null);
        Assert.False(vm.HasActiveEntryFilter);
        vm.SelectedFileNode = vm.VisibleEntries[0];
        vm.NextEntryCommand.Execute(null);
        Assert.Equal("2 / 3", vm.PreviewEntryPositionText);
        vm.PreviousEntryCommand.Execute(null);
        Assert.False(vm.PreviousEntryCommand.CanExecute(null));
    });

    [Fact]
    public Task VirtualArchiveRowsNeverRevealHostFiles() => host.Run(async (vm, dir) =>
    {
        var zip = Path.Combine(dir, "game.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("a.txt").Open());
            writer.Write("test");
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "a.txt"), "other");
        Assert.True(await vm.OpenPathAsync(zip), vm.StatusText);
        vm.SelectedFileNode = Assert.Single(vm.VisibleEntries);
        Assert.False(vm.TryGetSelectedHostPath(out _));
    });

    [Fact]
    public Task Utf8CutInsideCharacterDoesNotSwitchEncoding() => host.Run(async (vm, dir) =>
    {
        var path = Path.Combine(dir, "text.txt");
        await File.WriteAllTextAsync(path, new string('a', 256 * 1024 - 1) + "字符", new UTF8Encoding(false));
        Assert.True(await vm.OpenPathAsync(path));
        await ViewModelHost.WaitForPreview(vm);
        Assert.True(vm.PreviewTruncated);
        Assert.Contains("UTF-8", vm.PreviewInfo);
        Assert.Equal(256 * 1024 - 1, vm.PreviewText.Length);
        Assert.Contains("256 KB", vm.PreviewNote);
    });
}
