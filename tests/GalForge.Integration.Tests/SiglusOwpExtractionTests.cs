using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class SiglusOwpExtractionTests
{
    [Fact]
    public async Task ExtractOwpDecodesToOggWhenEnabledAndPreservesRawWhenDisabled()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-owp-{Guid.NewGuid():N}");
        string srcDir = Path.Combine(tmpDir, "bgm");
        string outDecoded = Path.Combine(tmpDir, "out-decoded");
        string outRaw = Path.Combine(tmpDir, "out-raw");
        Directory.CreateDirectory(srcDir);

        try
        {
            byte[] rawOgg = [.. "OggS"u8, 0x00, 0x02, .. Enumerable.Range(0, 128).Select(i => (byte)((i * 13 + 5) & 0xFF))];
            byte[] xored = rawOgg.Select(b => (byte)(b ^ 0x39)).ToArray();
            string owpPath = Path.Combine(srcDir, "bgm01.owp");
            await File.WriteAllBytesAsync(owpPath, xored);

            using var sp = GalForgeServices.BuildServiceProvider();
            var registry = sp.GetRequiredService<FormatRegistry>();
            var orchestrator = sp.GetRequiredService<ExtractionOrchestrator>();

            await using var vfs = (await VirtualFileSystem.OpenPathAsync(srcDir, registry, OperationContext.Default)).Value;
            var children = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            var owpNode = Assert.Single(children, n => n.Name == "bgm01.owp");
            Assert.True((owpNode.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0);

            var summaryDecoded = await orchestrator.ExtractNodesAsync(
                vfs, [owpNode], outDecoded,
                new ExtractionOptions(DecodeImagesToPng: true, DecodeAudioToStandard: true),
                OperationContext.Default);
            Assert.Equal(1, summaryDecoded.Succeeded);
            Assert.Equal(0, summaryDecoded.Failed);
            string oggOut = Path.Combine(outDecoded, "bgm01.ogg");
            Assert.True(File.Exists(oggOut));
            Assert.Equal(rawOgg, await File.ReadAllBytesAsync(oggOut));

            var summaryRaw = await orchestrator.ExtractNodesAsync(
                vfs, [owpNode], outRaw,
                new ExtractionOptions(DecodeImagesToPng: false, DecodeAudioToStandard: false),
                OperationContext.Default);
            Assert.Equal(1, summaryRaw.Succeeded);
            Assert.Equal(0, summaryRaw.Failed);
            string rawOut = Path.Combine(outRaw, "bgm01.owp");
            Assert.True(File.Exists(rawOut));
            Assert.Equal(xored, await File.ReadAllBytesAsync(rawOut));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
