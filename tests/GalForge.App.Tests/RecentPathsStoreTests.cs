using GalForge.App.Services;
using GalForge.App.ViewModels;

namespace GalForge.App.Tests;

public sealed class RecentPathsStoreTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("GalForge-History-");
    private string StorePath => Path.Combine(_directory.FullName, "state", "recent.json");

    [Fact]
    public async Task HistoryIsNewestFirstDeduplicatedAndBounded()
    {
        var store = new RecentPathsStore(StorePath);
        Assert.Empty(await store.LoadAsync());
        var folders = Enumerable.Range(0, 10).Select(i => _directory.CreateSubdirectory($"游戏{i}").FullName).ToArray();
        foreach (var path in folders) await store.AddAsync(path);
        var updated = await store.AddAsync(folders[5] + Path.DirectorySeparatorChar);
        Assert.Equal(RecentPathsStore.MaxEntries, updated.Count);
        Assert.Equal("游戏5", updated[0].DisplayName);
        Assert.Equal(folders[9], updated[1].FullPath);
        Assert.Equal(updated.Count, updated.DistinctBy(e => e.FullPath).Count());
        Assert.DoesNotContain(updated, e => e.FullPath == folders[1]);
        Assert.Equal(updated, await new RecentPathsStore(StorePath).LoadAsync());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(StorePath)!, "*.tmp"));
    }

    [Fact]
    public async Task HandlesCorruptionRemovalAndDisconnectedPaths()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        await File.WriteAllTextAsync(StorePath, "{");
        var store = new RecentPathsStore(StorePath);
        Assert.Empty(await store.LoadAsync());
        var path = Path.Combine(_directory.FullName, "测试.zip");
        await File.WriteAllBytesAsync(path, []);
        var item = Assert.Single(await store.AddAsync(path));
        Assert.False(item.IsDirectory);
        Assert.Equal("测试.zip", item.DisplayName);
        Assert.Single(await store.AddAsync(path + ".missing"));
        Assert.Empty(await store.RemoveAsync(path.ToUpperInvariant()));
        await store.AddAsync(path);
        File.Delete(path);
        Assert.Empty(await store.LoadAsync());
        await store.AddAsync(_directory.FullName);
        await store.ClearAsync();
        Assert.Empty(await store.LoadAsync());
    }

    [Fact]
    public async Task DisplayAndRecordingDoNotReprobePreviouslyOpenedPaths()
    {
        var store = new RecentPathsStore(StorePath);
        var path = _directory.CreateSubdirectory("external").FullName;
        await store.AddAsync(path);
        Directory.Delete(path);
        Assert.Equal(path, Assert.Single(await store.LoadForDisplayAsync(default)).FullPath);
        var opened = new RecentPathEntry(_directory.FullName, true, DateTimeOffset.UtcNow);
        Assert.Equal(2, (await store.RecordOpenedAsync(opened, default)).Count);
        Assert.Single(await store.LoadAsync());
    }

    [Fact]
    public async Task ConcurrentStoresKeepAllAddsAndCancellationLeavesJsonIntact()
    {
        var paths = Enumerable.Range(1, 8).Select(i => _directory.CreateSubdirectory($"dir{i}").FullName).ToArray();
        await Task.WhenAll(paths.Select(path => new RecentPathsStore(StorePath).AddAsync(path)));
        var store = new RecentPathsStore(StorePath);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ClearAsync(new CancellationToken(true)));
        Assert.Equal(paths.Order(), (await store.LoadAsync()).Select(e => e.FullPath).Order());
    }

    [Fact]
    public async Task SkipsInvalidRecordsAndRechecksActualPathType()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        RecentPathEntry?[] data =
        [
            null,
            new("bad\0path", false, DateTimeOffset.UtcNow),
            new(_directory.FullName, false, DateTimeOffset.UtcNow),
            new(_directory.FullName, true, DateTimeOffset.UtcNow),
        ];
        await File.WriteAllTextAsync(StorePath, System.Text.Json.JsonSerializer.Serialize(data));
        var entry = Assert.Single(await new RecentPathsStore(StorePath).LoadAsync());
        Assert.True(entry.IsDirectory);
        Assert.Equal(_directory.Name, entry.DisplayName);
    }

    [Fact]
    public async Task CleansAndDeduplicatesBeforeTakingEightAndRetainsOfflineDrive()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        var paths = Enumerable.Range(0, 8).Select(i => _directory.CreateSubdirectory($"folder{i}").FullName).ToArray();
        var now = DateTimeOffset.UtcNow;
        var rows = Enumerable.Repeat(new RecentPathEntry(paths[0], true, now), 10)
            .Concat(paths.Select(p => new RecentPathEntry(p, true, now))).ToList();
        await File.WriteAllTextAsync(StorePath, System.Text.Json.JsonSerializer.Serialize(rows));
        var store = new RecentPathsStore(StorePath);
        Assert.Equal(paths, (await store.LoadAsync()).Select(r => r.FullPath));

        string? offlineRoot = Enumerable.Range('D', 23).Select(n => $"{(char)n}:\\")
            .Except(Directory.GetLogicalDrives(), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (offlineRoot is null) return;
        var offline = new RecentPathEntry(Path.Combine(offlineRoot, "temporarily-offline"), true, now);
        await File.WriteAllTextAsync(StorePath, System.Text.Json.JsonSerializer.Serialize(new[] { offline }));
        await store.AddAsync(paths[1]);
        Assert.Contains(offline, await store.LoadAsync());
        await store.RemoveAsync(offline.FullPath);
        Assert.DoesNotContain(offline, await store.LoadAsync());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
