using System.Buffers.Binary;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.Catalog;
using Microsoft.Extensions.DependencyInjection;
using VGAudio.Codecs.CriHca;
using VGAudio.Containers.Hca;
using VGAudio.Formats.Pcm16;

namespace GalForge.Integration.Tests;

public sealed class CriHcaExtractionTests
{
    [Fact]
    public async Task HcaKeyIsScopedToSelectedFolderAndUsedForWavExport()
    {
        var temp = Directory.CreateTempSubdirectory("galforge-hca-");
        try
        {
            var dir = temp.CreateSubdirectory("ExampleAudio");
            var userFile = Path.Combine(temp.FullName, "schemes.user.json");
            var catalog = new JsonSchemeCatalog(Path.Combine(AppContext.BaseDirectory, "data", "schemes.builtin.json"), userFile);
            await catalog.ReloadAsync();
            var scheme = Assert.Single(catalog.BuiltIn.Schemes, s => s.FormatId == "audio.cri.hca");
            var parameter = Assert.Single(scheme.Parameters);
            Assert.Equal("hca_key", parameter.KeyName);
            Assert.True(parameter.IsSecret);
            await catalog.SaveUserOverrideAsync(new UserKeyOverride("test-hca", "Sample", scheme.FormatId, dir.Name,
                new() { [parameter.KeyName] = "0x123456789" }, ExactFolderMatch: true));
            await catalog.ReloadAsync();
            var ctx = new OperationContext { Keys = catalog.BuildKeyProvider(dir.FullName) };
            var elsewhere = new OperationContext { Keys = catalog.BuildKeyProvider(temp.FullName) };
            Assert.False(elsewhere.Keys.TryGetValue(scheme.FormatId, parameter.KeyName, out _));

            byte[] data = BuildImpulse();
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName, "test.hca"), data);
            using var services = GalForgeServices.BuildServiceProvider();
            var registry = services.GetRequiredService<FormatRegistry>();
            var exporter = services.GetRequiredService<ExtractionOrchestrator>();
            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(dir.FullName, registry, ctx)).Value;
            var node = Assert.Single((await vfs.ListChildrenAsync(vfs.Root.Id, ctx)).Value);
            Assert.True(node.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewAudio));
            Assert.Equal(scheme.FormatId, node.FormatId);
            string output = Path.Combine(temp.FullName, "output");
            var result = await exporter.ExtractNodesAsync(vfs, [node], output, new ExtractionOptions(), ctx);
            Assert.Empty(result.Diagnostics);
            Assert.Equal(1, result.Succeeded);
            byte[] wav = await File.ReadAllBytesAsync(Path.Combine(output, "test.wav"));
            Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
            Assert.Equal(44 + 2048, wav.Length);
            Assert.Contains(wav[44..], b => b != 0);

            string fallback = Path.Combine(temp.FullName, "fallback");
            var noKey = await exporter.ExtractNodesAsync(vfs, [node], fallback, new ExtractionOptions(), elsewhere);
            var diagnostic = Assert.Single(noKey.Diagnostics);
            Assert.Equal(DiagnosticCode.KeyRequired, diagnostic.Code);
            Assert.Equal(scheme.FormatId, diagnostic.Requirement?.EngineId);
            Assert.False(File.Exists(Path.Combine(fallback, "test.wav")));
            Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(fallback, "test.hca")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task HcaType56ExtractionRecoversKeyAutomaticallyFromGameFolder()
    {
        const ulong key = 0x1122334455667788UL;
        var temp = Directory.CreateTempSubdirectory("galforge-hca-auto-");
        try
        {
            var dir = temp.CreateSubdirectory("AutoAudio");
            byte[] data = EncodeHca(1, 1500, key);
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName, "sample.hca"), data);
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "key.txt"), $"0x{key:X}");

            using var services = GalForgeServices.BuildServiceProvider();
            var registry = services.GetRequiredService<FormatRegistry>();
            var exporter = services.GetRequiredService<ExtractionOrchestrator>();
            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(
                dir.FullName, registry, new OperationContext())).Value;
            var node = Assert.Single((await vfs.ListChildrenAsync(vfs.Root.Id, new OperationContext())).Value,
                n => n.Name == "sample.hca");
            string output = Path.Combine(temp.FullName, "output");
            var result = await exporter.ExtractNodesAsync(
                vfs, [node], output, new ExtractionOptions(), new OperationContext());
            Assert.Equal(1, result.Succeeded);
            Assert.Contains(result.Diagnostics, d => d.Message.Contains("自动离线恢复", StringComparison.Ordinal));
            byte[] wav = await File.ReadAllBytesAsync(Path.Combine(output, "sample.wav"));
            Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
            Assert.Equal(44 + 1500 * 2, wav.Length);
            Assert.Contains(wav[44..], b => b != 0);

            // A second extraction uses the cached folder result without rescanning.
            string output2 = Path.Combine(temp.FullName, "output2");
            var again = await exporter.ExtractNodesAsync(
                vfs, [node], output2, new ExtractionOptions(), new OperationContext());
            Assert.Equal(1, again.Succeeded);
            Assert.Equal(wav, await File.ReadAllBytesAsync(Path.Combine(output2, "sample.wav")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task HcaType56ExtractionRecoversKnownPublicKeyWithoutFolderConfig()
    {
        const ulong key = 0x4C8UL;
        var temp = Directory.CreateTempSubdirectory("galforge-hca-known-");
        try
        {
            var dir = temp.CreateSubdirectory("KnownAudio");
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName, "sample.hca"), EncodeHca(1, 1200, key));

            using var services = GalForgeServices.BuildServiceProvider();
            var registry = services.GetRequiredService<FormatRegistry>();
            var exporter = services.GetRequiredService<ExtractionOrchestrator>();
            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(
                dir.FullName, registry, new OperationContext())).Value;
            var node = Assert.Single((await vfs.ListChildrenAsync(vfs.Root.Id, new OperationContext())).Value);
            string output = Path.Combine(temp.FullName, "output");
            var result = await exporter.ExtractNodesAsync(
                vfs, [node], output, new ExtractionOptions(), new OperationContext());
            Assert.Equal(1, result.Succeeded);
            byte[] wav = await File.ReadAllBytesAsync(Path.Combine(output, "sample.wav"));
            Assert.Equal(44 + 1200 * 2, wav.Length);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task HcaAutoRecoveryFindsKeyInSubGameWhenOpeningLibraryRoot()
    {
        const ulong key = 0x1122334455667788UL;
        var temp = Directory.CreateTempSubdirectory("galforge-hca-lib-");
        try
        {
            var unrelated = temp.CreateSubdirectory("UnrelatedA");
            await File.WriteAllTextAsync(Path.Combine(unrelated.FullName, "readme.txt"), "dummy");
            await File.WriteAllBytesAsync(Path.Combine(unrelated.FullName, "dummy.exe"), new byte[64]);

            var gameDir = temp.CreateSubdirectory("TargetGame");
            byte[] exe = new byte[0x400];
            for (int i = 0; i < exe.Length; i++) exe[i] = (byte)(i * 23 + 5);
            BinaryPrimitives.WriteUInt64LittleEndian(exe.AsSpan(0x184), key); // 4-byte aligned, not 8-byte aligned
            await File.WriteAllBytesAsync(Path.Combine(gameDir.FullName, "game.exe"), exe);

            var dataDir = gameDir.CreateSubdirectory("data");
            await File.WriteAllBytesAsync(Path.Combine(dataDir.FullName, "sample.hca"), EncodeHca(1, 1500, key));

            using var services = GalForgeServices.BuildServiceProvider();
            var registry = services.GetRequiredService<FormatRegistry>();
            var exporter = services.GetRequiredService<ExtractionOrchestrator>();
            var ctx = new OperationContext();
            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(temp.FullName, registry, ctx)).Value;
            var rootChildren = (await vfs.ListChildrenAsync(vfs.Root.Id, ctx)).Value;
            var gameNode = Assert.Single(rootChildren, n => n.Name == "TargetGame");
            var gameChildren = (await vfs.ListChildrenAsync(gameNode.Id, ctx)).Value;
            var dataNode = Assert.Single(gameChildren, n => n.Name == "data");
            var sampleNode = Assert.Single((await vfs.ListChildrenAsync(dataNode.Id, ctx)).Value, n => n.Name == "sample.hca");

            string output = Path.Combine(temp.FullName, "output");
            var result = await exporter.ExtractNodesAsync(vfs, [sampleNode], output, new ExtractionOptions(), ctx);
            Assert.Equal(1, result.Succeeded);
            Assert.Contains(result.Diagnostics, d => d.Message.Contains("自动离线恢复", StringComparison.Ordinal));
            byte[] wav = await File.ReadAllBytesAsync(Path.Combine(output, "TargetGame", "data", "sample.wav"));
            Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
            Assert.Equal(44 + 1500 * 2, wav.Length);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task HcaAutoRecoveryCachesMultipleKeysPerFolder()
    {
        const ulong key1 = 0x00A1B2C3D4E5F607UL; // 14 unprefixed hex digits
        const ulong key2 = 0x0022334455667799UL; // 4-byte-aligned binary qword
        var temp = Directory.CreateTempSubdirectory("galforge-hca-multi-");
        try
        {
            var gameDir = temp.CreateSubdirectory("MultiKeyGame");
            await File.WriteAllTextAsync(Path.Combine(gameDir.FullName, "key.txt"), $"audio_key={key1:X14}\r\n");
            byte[] exe = new byte[0x400];
            for (int i = 0; i < exe.Length; i++) exe[i] = (byte)(i * 19 + 7);
            BinaryPrimitives.WriteUInt64LittleEndian(exe.AsSpan(0x184), key2);
            await File.WriteAllBytesAsync(Path.Combine(gameDir.FullName, "game.exe"), exe);
            await File.WriteAllBytesAsync(Path.Combine(gameDir.FullName, "one.hca"), EncodeHca(1, 1400, key1));
            await File.WriteAllBytesAsync(Path.Combine(gameDir.FullName, "two.hca"), EncodeHca(1, 1400, key2));

            using var services = GalForgeServices.BuildServiceProvider();
            var registry = services.GetRequiredService<FormatRegistry>();
            var exporter = services.GetRequiredService<ExtractionOrchestrator>();
            var ctx = new OperationContext();
            await using var vfs = (await VirtualFileSystem.OpenForExplorerAsync(gameDir.FullName, registry, ctx)).Value;
            var children = (await vfs.ListChildrenAsync(vfs.Root.Id, ctx)).Value;
            var oneNode = Assert.Single(children, n => n.Name == "one.hca");
            var twoNode = Assert.Single(children, n => n.Name == "two.hca");

            string out1 = Path.Combine(temp.FullName, "out1");
            string out2 = Path.Combine(temp.FullName, "out2");
            string out1Again = Path.Combine(temp.FullName, "out1_again");
            Assert.Equal(1, (await exporter.ExtractNodesAsync(vfs, [oneNode], out1, new ExtractionOptions(), ctx)).Succeeded);
            Assert.Equal(1, (await exporter.ExtractNodesAsync(vfs, [twoNode], out2, new ExtractionOptions(), ctx)).Succeeded);
            Assert.Equal(1, (await exporter.ExtractNodesAsync(vfs, [oneNode], out1Again, new ExtractionOptions(), ctx)).Succeeded);

            byte[] wav1 = await File.ReadAllBytesAsync(Path.Combine(out1, "one.wav"));
            byte[] wav2 = await File.ReadAllBytesAsync(Path.Combine(out2, "two.wav"));
            byte[] wav1Again = await File.ReadAllBytesAsync(Path.Combine(out1Again, "one.wav"));
            Assert.Equal("RIFF"u8.ToArray(), wav1[..4]);
            Assert.Equal("RIFF"u8.ToArray(), wav2[..4]);
            Assert.Equal(wav1, wav1Again);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static byte[] EncodeHca(int channels, int sampleCount, ulong key)
    {
        var rng = new Random(12345);
        short[][] input = new short[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            input[ch] = new short[sampleCount];
            for (int i = 0; i < sampleCount; i++)
                input[ch][i] = (short)rng.Next(-18000, 18000);
        }
        byte[] data = new HcaWriter().GetFile(new Pcm16Format(input, 44100), new HcaConfiguration());
        int headerSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        int frameSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(28));
        int ciph = data.AsSpan(0, headerSize).IndexOf("ciph"u8);
        Assert.True(ciph > 0);
        data[ciph + 5] = 56;
        SetCrc(data.AsSpan(0, headerSize));
        byte[] table = new CriHcaKey(key).EncryptionTable;
        for (int p = headerSize; p < data.Length; p += frameSize)
        {
            var frame = data.AsSpan(p, frameSize);
            for (int i = 0; i < frame.Length - 2; i++) frame[i] = table[frame[i]];
            SetCrc(frame);
        }
        return data;

        static void SetCrc(Span<byte> bytes) =>
            BinaryPrimitives.WriteUInt16BigEndian(bytes[^2..], CriHcaAudioDecoder.ComputeChecksum(bytes[..^2]));
    }

    private static byte[] BuildImpulse()
    {
        byte[] data = new byte[80];
        "HCA\0"u8.CopyTo(data);
        data[4] = 2;
        data[7] = 48;
        "fmt\0"u8.CopyTo(data.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), (1u << 24) | 44100);
        data[19] = 1;
        "comp"u8.CopyTo(data.AsSpan(24));
        data[29] = 32;
        data[30] = data[32] = data[34] = data[35] = 1;
        data[31] = 15;
        "ciph"u8.CopyTo(data.AsSpan(40));
        data[45] = 56;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(46), CriHcaAudioDecoder.ComputeChecksum(data.AsSpan(0, 46)));
        var frame = data.AsSpan(48);
        frame[0] = frame[1] = 255;
        frame[4] = 0xDF;
        frame[5] = 0xC0;
        byte[] table = new CriHcaKey(0x123456789UL).EncryptionTable;
        for (int i = 0; i < frame.Length - 2; i++) frame[i] = table[frame[i]];
        BinaryPrimitives.WriteUInt16BigEndian(frame[^2..], CriHcaAudioDecoder.ComputeChecksum(frame[..^2]));
        return data;
    }
}
