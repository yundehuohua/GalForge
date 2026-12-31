using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class AdditionalClassicExplorerTests
{
    [Fact]
    public void FormatsHaveUniqueIdsAndExpectedCounts()
    {
        using var provider = GalForgeServices.BuildServiceProvider();
        var registry = provider.GetRequiredService<FormatRegistry>();
        Assert.Equal(498, registry.ArchiveFormats.Count);
        Assert.Equal(313, registry.ImageDecoders.Count);
        Assert.Equal(66, registry.AudioDecoders.Count);
        Assert.Equal(20, registry.ArchiveWriters.Count);
        Assert.Equal(6, registry.ImageEncoders.Count);
        Assert.Equal(5, registry.TextEncoders.Count);
        Assert.Equal(13, registry.TextDecoders.Count);
        IEnumerable<IFormatProbe> all = registry.ArchiveFormats.Cast<IFormatProbe>()
            .Concat(registry.ImageDecoders).Concat(registry.AudioDecoders);
        Assert.DoesNotContain(all.GroupBy(p => p.FormatId, StringComparer.OrdinalIgnoreCase), g => g.Count() > 1);
    }

    [Theory]
    [InlineData("c24")]
    [InlineData("c25")]
    public async Task SparseFrameExtractionDoesNotCreateRecursiveArchive(string ext)
    {
        var folder = Directory.CreateTempSubdirectory("galforge-frames-");
        try
        {
            byte[] file = new byte[45];
            System.Text.Encoding.ASCII.GetBytes(ext.ToUpperInvariant()).CopyTo(file, 0);
            file[4] = 2;
            file[12] = 20;
            file[20] = file[24] = 1;
            file[36] = 40;
            byte[] row = ext == "c24" ? [0,1,3,2,1] : [0xf1,3,2,1,127];
            row.CopyTo(file, 40);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "frames." + ext), file);
            using var provider = GalForgeServices.BuildServiceProvider();
            var registry = provider.GetRequiredService<FormatRegistry>();
            var ctx = OperationContext.Default;
            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(folder.FullName, registry, ctx)).Value;
            var archive = Assert.Single((await vfs.ListChildrenAsync(vfs.Root.Id, ctx)).Value);
            Assert.Equal("archive.foster." + ext, archive.FormatId);
            var frame = Assert.Single((await vfs.ListChildrenAsync(archive.Id, ctx)).Value);
            Assert.Equal("frames@0001." + ext, frame.Name);
            Assert.Equal("image.foster." + ext, frame.ContentFormatId);
            Assert.Equal(VfsNodeKind.ArchiveEntry, frame.Kind);
            Assert.True(frame.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage));
            Assert.False(frame.Capabilities.HasFlag(ArchiveEntryCapabilities.NestedArchive));
        }
        finally { folder.Delete(recursive: true); }
    }
}
