using System.Buffers.Binary;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class MioAudioPipelineTests
{
    [Fact]
    public async Task MioEntryIsAudioCapableAndExtractsAsWav()
    {
        string root = Path.Combine(Path.GetTempPath(), $"galforge-mio-pipeline-{Guid.NewGuid():N}");
        string output = Path.Combine(root, "out");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(root, "bgm01.mio"), BuildMio());
            using var sp = GalForgeServices.BuildServiceProvider();
            FormatRegistry registry = sp.GetRequiredService<FormatRegistry>();
            ExtractionOrchestrator orchestrator = sp.GetRequiredService<ExtractionOrchestrator>();
            var context = new OperationContext();
            var opened = await VirtualFileSystem.OpenPathAsync(root, registry, context);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            await using var vfs = opened.Value;

            var listed = await vfs.ListChildrenAsync(vfs.Root.Id, context);
            Assert.True(listed.IsSuccess, listed.Error?.Message);
            VfsNode node = Assert.Single(listed.Value, n => n.Name == "bgm01.mio");
            Assert.True((node.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0);

            var summary = await orchestrator.ExtractNodesAsync(
                vfs,
                [node],
                output,
                new ExtractionOptions(DecodeImagesToPng: false, DecodeScriptsToText: false),
                context);
            Assert.Equal(0, summary.Failed);
            byte[] wav = await File.ReadAllBytesAsync(Path.Combine(output, "bgm01.wav"));
            Assert.Equal(44 + 16, wav.Length);
            Assert.Equal("RIFF"u8, wav.AsSpan(0, 4));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
            Assert.Equal(44100u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] BuildMio()
    {
        byte[] data = new byte[0xb3];
        "Entis\x1a"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 0x03000100);
        "Music Interleaved and Orthogonal"u8.CopyTo(data.AsSpan(0x10));
        "Header  "u8.CopyTo(data.AsSpan(0x40));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x48, 8), 0x38);
        "SoundInf"u8.CopyTo(data.AsSpan(0x50));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x58, 8), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x60, 4), 0x00020300);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x64, 4), 0x03020000);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x68, 4), -4);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x6c, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x70, 4), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x74, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x78, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x7c, 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x80, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x84, 4), 8);
        "Stream  "u8.CopyTo(data.AsSpan(0x88));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x90, 8), 27);
        "SoundStm"u8.CopyTo(data.AsSpan(0x98));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0xa0, 8), 11);
        data[0xa8] = 1;
        data[0xa9] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0xac, 4), 16);
        data[0xb1] = 0xaa;
        return data;
    }
}
