using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class ExtensionlessAudioExtractionTests
{
    [Fact]
    public async Task ExtensionlessOggIsClassifiedAsAudioAndExportedWithOggExtension()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-voice-{Guid.NewGuid():N}");
        string srcDir = Path.Combine(tmpDir, "voice");
        string outDecoded = Path.Combine(tmpDir, "out-decoded");
        string outRaw = Path.Combine(tmpDir, "out-raw");
        Directory.CreateDirectory(srcDir);

        try
        {
            byte[] ogg = OggSample();
            await File.WriteAllBytesAsync(Path.Combine(srcDir, "inr-A01-0003"), ogg);

            using var sp = GalForgeServices.BuildServiceProvider();
            var registry = sp.GetRequiredService<FormatRegistry>();
            var orchestrator = sp.GetRequiredService<ExtractionOrchestrator>();
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(srcDir, registry, OperationContext.Default)).Value;
            var children = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            var node = Assert.Single(children, n => n.Name == "inr-A01-0003");
            Assert.True((node.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0);

            var decoded = await orchestrator.ExtractNodesAsync(
                vfs, [node], outDecoded,
                new ExtractionOptions(DecodeImagesToPng: true, DecodeAudioToStandard: true),
                OperationContext.Default);
            Assert.Equal(1, decoded.Succeeded);
            Assert.Equal(0, decoded.Failed);
            string decodedPath = Path.Combine(outDecoded, "inr-A01-0003.ogg");
            Assert.True(File.Exists(decodedPath));
            Assert.Equal(ogg, await File.ReadAllBytesAsync(decodedPath));

            var raw = await orchestrator.ExtractNodesAsync(
                vfs, [node], outRaw,
                new ExtractionOptions(DecodeImagesToPng: false, DecodeAudioToStandard: false),
                OperationContext.Default);
            Assert.Equal(1, raw.Succeeded);
            Assert.Equal(0, raw.Failed);
            string rawPath = Path.Combine(outRaw, "inr-A01-0003");
            Assert.True(File.Exists(rawPath));
            Assert.Equal(ogg, await File.ReadAllBytesAsync(rawPath));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static byte[] OggSample()
    {
        byte[] data = new byte[128];
        "OggS"u8.CopyTo(data);
        data[4] = 0;
        data[5] = 2;
        "\x01vorbis"u8.CopyTo(data.AsSpan(28));
        for (int i = 40; i < data.Length; i++) data[i] = (byte)(i * 13 + 5);
        return data;
    }
}
