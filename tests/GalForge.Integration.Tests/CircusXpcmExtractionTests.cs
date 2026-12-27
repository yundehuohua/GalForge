using System.Buffers.Binary;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class CircusXpcmExtractionTests
{
    [Fact]
    public async Task PcmEntryIsClassifiedAsAudioAndExportsAsWav()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-xpcm-{Guid.NewGuid():N}");
        string srcDir = Path.Combine(tmpDir, "SE");
        string outDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            byte[] pcm = [.. Enumerable.Range(0, 48).Select(i => (byte)(i * 5 + 3))];
            byte[] xpcm = BuildRawPcm(pcm, channels: 2, sampleRate: 44100, bits: 16);
            await File.WriteAllBytesAsync(Path.Combine(srcDir, "001.pcm"), xpcm);

            using var sp = GalForgeServices.BuildServiceProvider();
            var registry = sp.GetRequiredService<FormatRegistry>();
            var orchestrator = sp.GetRequiredService<ExtractionOrchestrator>();
            await using var vfs = (await VirtualFileSystem.OpenPathAsync(srcDir, registry, OperationContext.Default)).Value;
            var children = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            var node = Assert.Single(children, n => n.Name == "001.pcm");
            Assert.True((node.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0);

            var summary = await orchestrator.ExtractNodesAsync(
                vfs, [node], outDir,
                new ExtractionOptions(DecodeImagesToPng: true, DecodeAudioToStandard: true),
                OperationContext.Default);
            Assert.Equal(1, summary.Succeeded);
            Assert.Equal(0, summary.Failed);
            string output = Path.Combine(outDir, "001.wav");
            Assert.True(File.Exists(output));
            byte[] wav = await File.ReadAllBytesAsync(output);
            Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
            Assert.Equal("WAVE"u8.ToArray(), wav[8..12]);
            Assert.Equal(pcm, wav[44..]);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static byte[] BuildRawPcm(byte[] pcm, int channels, int sampleRate, int bits)
    {
        byte[] data = new byte[28 + pcm.Length];
        "XPCM"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)pcm.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), (uint)(sampleRate * channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(24), (ushort)(channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), (ushort)bits);
        pcm.CopyTo(data, 28);
        return data;
    }
}
