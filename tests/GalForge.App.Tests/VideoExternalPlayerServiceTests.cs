using System.Buffers.Binary;
using System.Text;
using GalForge.App.Services;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Tests;

public sealed class VideoExternalPlayerServiceTests
{
    [Fact]
    public async Task PrepareUsesSignatureExtensionAndStreamsExactBytes()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-video-service-{Guid.NewGuid():N}");
        try
        {
            byte[] payload = BuildMp4();
            var service = new VideoExternalPlayerService(root, TimeSpan.FromDays(1));
            await using var source = new MemoryBinarySource(payload);

            PreparedVideoFile prepared = await service.PrepareAsync(source, "../../movie.bin");

            Assert.Equal(".mp4", prepared.Extension);
            Assert.Equal("video.mp4", prepared.FormatId);
            Assert.Equal(payload.LongLength, prepared.Length);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(prepared.Path), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(payload, await File.ReadAllBytesAsync(prepared.Path));
            Assert.Equal(38, Path.GetFileNameWithoutExtension(prepared.Path).Length);
            Assert.StartsWith("gfvid-", Path.GetFileName(prepared.Path), StringComparison.Ordinal);
            Assert.False(service.DeletePrepared(Path.Combine(root, "outside.mp4")));
            Assert.True(service.DeletePrepared(prepared.Path));
            Assert.False(File.Exists(prepared.Path));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CleanupOnlyRemovesExpiredOwnedFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-video-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var service = new VideoExternalPlayerService(root, TimeSpan.FromDays(1));
            string expired = Path.Combine(root, $"gfvid-{Guid.NewGuid():N}.mp4");
            string recent = Path.Combine(root, $"gfvid-{Guid.NewGuid():N}.mkv");
            string unrelated = Path.Combine(root, "keep.txt");
            string legacyHexText = Path.Combine(root, $"{Guid.NewGuid():N}.txt");
            string legacyHexExe = Path.Combine(root, $"{Guid.NewGuid():N}.exe");
            string legacyHexDb = Path.Combine(root, $"{Guid.NewGuid():N}.db");
            File.WriteAllBytes(expired, [1]);
            File.WriteAllBytes(recent, [2]);
            File.WriteAllBytes(unrelated, [3]);
            File.WriteAllBytes(legacyHexText, [4]);
            File.WriteAllBytes(legacyHexExe, [5]);
            File.WriteAllBytes(legacyHexDb, [6]);
            DateTime now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(expired, now.AddDays(-2));
            File.SetLastWriteTimeUtc(recent, now.AddHours(-1));
            File.SetLastWriteTimeUtc(unrelated, now.AddDays(-2));
            File.SetLastWriteTimeUtc(legacyHexText, now.AddDays(-2));
            File.SetLastWriteTimeUtc(legacyHexExe, now.AddDays(-2));
            File.SetLastWriteTimeUtc(legacyHexDb, now.AddDays(-2));

            int removed = service.CleanupExpiredFiles(now);

            Assert.Equal(1, removed);
            Assert.False(File.Exists(expired));
            Assert.True(File.Exists(recent));
            Assert.True(File.Exists(unrelated));
            Assert.True(File.Exists(legacyHexText));
            Assert.True(File.Exists(legacyHexExe));
            Assert.True(File.Exists(legacyHexDb));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareNeverUsesArbitraryExecutableExtension()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-video-fallback-{Guid.NewGuid():N}");
        try
        {
            var service = new VideoExternalPlayerService(root, TimeSpan.Zero);
            await using var source = new MemoryBinarySource(Encoding.UTF8.GetBytes("not a recognized container"));

            PreparedVideoFile prepared = await service.PrepareAsync(source, "movie.mp4;cmd.exe");

            Assert.Equal(".bin", prepared.Extension);
            Assert.Equal("video.unknown", prepared.FormatId);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(prepared.Path), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareSupportsExpandedGalVideoFormatsAndCleansUp()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-video-formats-{Guid.NewGuid():N}");
        try
        {
            var service = new VideoExternalPlayerService(root, TimeSpan.FromDays(1));
            await using (var psmf = new MemoryBinarySource("PSMFdemo"u8.ToArray()))
            {
                PreparedVideoFile prepared = await service.PrepareAsync(psmf, "opening.pmf");
                Assert.Equal("video.psmf", prepared.FormatId);
                Assert.Equal(".mpg", prepared.Extension);
                Assert.True(service.DeletePrepared(prepared.Path));
            }
            await using (var thp = new MemoryBinarySource("THP\0demo"u8.ToArray()))
            {
                PreparedVideoFile prepared = await service.PrepareAsync(thp, "opening.thp");
                Assert.Equal("video.thp", prepared.FormatId);
                Assert.Equal(".thp", prepared.Extension);
                Assert.True(service.DeletePrepared(prepared.Path));
            }
            await using (var sfd = new MemoryBinarySource(new byte[] { 0, 0, 1, 0xBA, 0, 0, 0, 0 }))
            {
                PreparedVideoFile prepared = await service.PrepareAsync(sfd, "opening.sfd");
                Assert.Equal("video.sfd", prepared.FormatId);
                Assert.Equal(".mpg", prepared.Extension);
                Assert.True(service.DeletePrepared(prepared.Path));
            }
            Assert.Empty(Directory.EnumerateFiles(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareCancellationLeavesNoTemporaryFile()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-video-cancel-{Guid.NewGuid():N}");
        try
        {
            var service = new VideoExternalPlayerService(root, TimeSpan.Zero);
            await using var source = new MemoryBinarySource(BuildMp4());
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.PrepareAsync(source, "movie.mp4", cts.Token));

            Assert.Empty(Directory.EnumerateFiles(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConstructorRejectsDirectoryOutsideSystemTempRoot()
    {
        string outside = Path.Combine(
            Path.GetPathRoot(Path.GetTempPath())!,
            $"GalForge-video-outside-{Guid.NewGuid():N}");

        Assert.Throws<ArgumentException>(
            () => new VideoExternalPlayerService(outside, TimeSpan.FromDays(1)));
        Assert.False(Directory.Exists(outside));
    }

    private static byte[] BuildMp4()
    {
        byte[] payload = new byte[1024];
        BinaryPrimitives.WriteUInt32BigEndian(payload, 24);
        "ftyp"u8.CopyTo(payload.AsSpan(4));
        Encoding.ASCII.GetBytes("isom").CopyTo(payload, 8);
        for (int i = 12; i < payload.Length; i++) payload[i] = (byte)(i & 0xFF);
        return payload;
    }
}
