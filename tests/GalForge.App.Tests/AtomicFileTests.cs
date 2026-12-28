using GalForge.App.Services;

namespace GalForge.App.Tests;

public sealed class AtomicFileTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("GalForge-Atomic-");

    [Fact]
    public async Task LongExportNameCanBeCreatedAndReplaced()
    {
        string path = Path.Combine(_directory.FullName, new string('a', 230) + ".png");
        await AtomicFile.WriteBytesAsync(path, [1, 2, 3], CancellationToken.None);
        await AtomicFile.WriteBytesAsync(path, [4, 5], CancellationToken.None);

        Assert.Equal(new byte[] { 4, 5 }, await File.ReadAllBytesAsync(path));
        Assert.Single(_directory.GetFiles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedWritePreservesDestinationAndRemovesPartialFile(bool cancel)
    {
        string path = Path.Combine(_directory.FullName, "original.txt");
        await File.WriteAllTextAsync(path, "original");
        using var stop = new CancellationTokenSource();

        async Task WritePartialAsync(Stream stream, CancellationToken token)
        {
            await stream.WriteAsync("partial"u8.ToArray(), token);
            if (cancel) stop.Cancel();
            else throw new IOException("Simulated write failure");
        }

        Task Save() => AtomicFile.WriteAsync(path, WritePartialAsync, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Save);
        else await Assert.ThrowsAsync<IOException>(Save);

        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.Single(_directory.GetFiles());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
