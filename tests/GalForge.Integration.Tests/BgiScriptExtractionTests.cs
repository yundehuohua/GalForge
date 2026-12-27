using System.Buffers.Binary;
using System.Text;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Integration.Tests;

public sealed class BgiScriptExtractionTests
{
    private const uint InitialKey = 0x4C554D50;

    [Fact]
    public async Task ArcScriptEntriesArePreviewableAndExtractAsReadableText()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"galforge-bgi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] script = BuildScript();
            byte[] scriptDsc = BuildLiteralDsc(script);
            byte[] bitmapDsc = BuildLiteralDsc(BuildBitmapNameDb("bg01.png", "ev01.png"));
            byte[] bp = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(bp.AsSpan(0), 0x10);
            BinaryPrimitives.WriteUInt32LittleEndian(bp.AsSpan(4), 16);
            "ABC\0"u8.CopyTo(bp.AsSpan(16));
            byte[] bpDsc = BuildLiteralDsc(bp);
            byte[] ogg = [.. "OggS"u8, 0x00, 0x02, .. Enumerable.Range(0, 64).Select(i => (byte)(i * 5 + 1))];
            string arcPath = Path.Combine(tmpDir, "data010.arc");
            await File.WriteAllBytesAsync(arcPath, BuildPackFile(
                ("Scenario0000", scriptDsc),
                ("Scenario0000._bp", bpDsc),
                ("se_000", BuildBw(ogg)),
                ("BitmapNameDB", bitmapDsc)));

            using var sp = GalForgeServices.BuildServiceProvider();
            var registry = sp.GetRequiredService<FormatRegistry>();
            var orchestrator = sp.GetRequiredService<ExtractionOrchestrator>();

            await using var vfs = (await VirtualFileSystem.OpenPathAsync(
                arcPath, registry, OperationContext.Default)).Value;
            var children = (await vfs.ListChildrenAsync(vfs.Root.Id, OperationContext.Default)).Value;
            var scriptNode = Assert.Single(children, n => n.Name == "Scenario0000");
            var bpNode = Assert.Single(children, n => n.Name == "Scenario0000._bp");
            var audioNode = Assert.Single(children, n => n.Name == "se_000");
            var bitmapNode = Assert.Single(children, n => n.Name == "BitmapNameDB");
            Assert.True((scriptNode.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0);
            Assert.True((bitmapNode.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0);
            Assert.True((audioNode.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0);

            string outDecoded = Path.Combine(tmpDir, "out-decoded");
            var decodedSummary = await orchestrator.ExtractNodesAsync(
                vfs,
                [scriptNode, bpNode, audioNode, bitmapNode],
                outDecoded,
                new ExtractionOptions(DecodeImagesToPng: true, DecodeAudioToStandard: true),
                OperationContext.Default);

            Assert.Equal(4, decodedSummary.Succeeded);
            Assert.Equal(0, decodedSummary.Failed);
            string scriptTextPath = Path.Combine(outDecoded, "Scenario0000.txt");
            Assert.True(File.Exists(scriptTextPath));
            Assert.Contains("push_string(\"#Test\")", await File.ReadAllTextAsync(scriptTextPath));
            string bitmapTextPath = Path.Combine(outDecoded, "BitmapNameDB.txt");
            Assert.True(File.Exists(bitmapTextPath));
            Assert.Contains("bg01.png", await File.ReadAllTextAsync(bitmapTextPath));
            string bpTextPath = Path.Combine(outDecoded, "Scenario0000._bp.txt");
            Assert.True(File.Exists(bpTextPath));
            Assert.Contains("ABC", await File.ReadAllTextAsync(bpTextPath));
            string oggPath = Path.Combine(outDecoded, "se_000.ogg");
            Assert.True(File.Exists(oggPath));
            Assert.Equal(ogg, await File.ReadAllBytesAsync(oggPath));

            string outRaw = Path.Combine(tmpDir, "out-raw");
            var rawSummary = await orchestrator.ExtractNodesAsync(
                vfs,
                [scriptNode],
                outRaw,
                new ExtractionOptions(
                    DecodeImagesToPng: false,
                    DecodeAudioToStandard: false,
                    DecodeScriptsToText: false),
                OperationContext.Default);

            Assert.Equal(1, rawSummary.Succeeded);
            Assert.Equal(0, rawSummary.Failed);
            string rawPath = Path.Combine(outRaw, "Scenario0000");
            Assert.True(File.Exists(rawPath));
            Assert.Equal(script, await File.ReadAllBytesAsync(rawPath));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static byte[] BuildScript()
    {
        using var stream = new MemoryStream();
        WriteU32(stream, 0x10);   // load_base
        WriteU32(stream, 0x03);   // push_string
        WriteU32(stream, 16);     // string table starts right after code
        WriteU32(stream, 0x1B);   // ret
        stream.Write("#Test\0"u8);
        return stream.ToArray();
    }

    private static byte[] BuildBitmapNameDb(params string[] names)
    {
        byte[] data = new byte[4 + names.Length * 32];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            int record = 4 + i * 32;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(record), 0x3F800000);
            Encoding.ASCII.GetBytes(names[i], data.AsSpan(record + 4, 28));
        }
        return data;
    }

    private static byte[] BuildPackFile(params (string Name, byte[] Data)[] entries)
    {
        using var stream = new MemoryStream();
        stream.Write("PackFile    "u8);
        WriteU32(stream, (uint)entries.Length);
        int offset = 0;
        foreach (var (name, data) in entries)
        {
            byte[] nameField = new byte[16];
            Encoding.ASCII.GetBytes(name, nameField.AsSpan(0, 16));
            stream.Write(nameField);
            WriteU32(stream, (uint)offset);
            WriteU32(stream, (uint)data.Length);
            WriteU32(stream, 0);
            WriteU32(stream, 0);
            offset += data.Length;
        }
        foreach (var (_, data) in entries) stream.Write(data);
        return stream.ToArray();
    }

    private static byte[] BuildLiteralDsc(byte[] payload)
    {
        const int bitStreamOffset = 0x220;
        const int headerSize = 0x20;
        byte[] result = new byte[bitStreamOffset + payload.Length];
        Encoding.ASCII.GetBytes("DSC FORMAT 1.00\0", result.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x10), InitialKey);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x14), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x18), (uint)payload.Length);

        uint key = InitialKey;
        uint magic = (uint)BinaryPrimitives.ReadUInt16LittleEndian(result) << 16;
        for (int symbol = 0; symbol < 512; symbol++)
        {
            byte depth = symbol < 256 ? (byte)8 : (byte)0;
            result[headerSize + symbol] = (byte)(depth + NextKey(ref key, magic));
        }
        payload.CopyTo(result, bitStreamOffset);
        return result;
    }

    private static byte[] BuildBw(byte[] ogg)
    {
        byte[] data = new byte[0x40 + ogg.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x40);
        "bw  "u8.CopyTo(data.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x08), (uint)ogg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x0C), (uint)ogg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x10), 44100);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x14), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x30), 3);
        ogg.CopyTo(data, 0x40);
        return data;
    }

    private static byte NextKey(ref uint key, uint magic)
    {
        unchecked
        {
            uint low = 20021u * (key & 0xffff);
            uint high = magic | (key >> 16);
            high = high * 20021u + key * 346u;
            high = (high + (low >> 16)) & 0xffff;
            key = (high << 16) + (low & 0xffff) + 1;
            return (byte)high;
        }
    }

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }
}
