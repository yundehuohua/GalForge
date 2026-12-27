using System.Buffers.Binary;
using System.Text;

namespace GalForge.Engines.Tests.Classic;

public sealed class LeafKcapLacTests
{
    private static byte[] LiteralLzss(byte[] plain)
    {
        var output = new List<byte>();
        for (int offset = 0; offset < plain.Length; offset += 8)
        {
            int count = Math.Min(8, plain.Length - offset);
            output.Add((byte)((1 << count) - 1));
            for (int i = 0; i < count; i++)
                output.Add(plain[offset + i]);
        }
        return [.. output];
    }

    private static async Task<(string Name, byte[] Data)> ExtractSingleAsync(
        IArchiveFormat format,
        string fileName,
        byte[] archive)
    {
        using var source = new MemoryBinarySource(archive);
        var open = await format.OpenAsync(fileName, source, OperationContext.Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);
        var item = Assert.Single(entries);
        var result = await session.OpenEntrySourceAsync(item.Id, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var data = result.Value;
        return (item.NormalizedPath, data.ReadBytesAt(0, checked((int)data.Length)));
    }

    [Fact]
    public async Task KcapV2PackedEntryUsesPrefixAndOkumuraLzss()
    {
        byte[] plain = Encoding.ASCII.GetBytes("synthetic packed KCAP v2 payload");
        byte[] lzss = LiteralLzss(plain);
        byte[] payload = new byte[8 + lzss.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)plain.Length);
        lzss.CopyTo(payload, 8);

        const int indexOffset = 16;
        const int stride = 0x2C;
        const int dataOffset = indexOffset + stride;
        byte[] archive = new byte[dataOffset + payload.Length];
        "KCAP"u8.CopyTo(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(12), 1);
        int record = indexOffset;
        archive[record] = 1;
        Encoding.ASCII.GetBytes("packed.txt").CopyTo(archive, record + 4);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x20), (uint)plain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x24), dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x28), (uint)payload.Length);
        payload.CopyTo(archive, dataOffset);

        var extracted = await ExtractSingleAsync(new LeafKcapArchiveFormat(), "test.pak", archive);
        Assert.Equal("packed.txt", extracted.Name);
        Assert.Equal(plain, extracted.Data);
    }

    [Fact]
    public async Task LacPakPackedEntryDecodesXorNameAndSizePrefix()
    {
        byte[] plain = Encoding.ASCII.GetBytes("synthetic packed LAC/Pak payload");
        byte[] lzss = LiteralLzss(plain);
        byte[] payload = new byte[8 + lzss.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)plain.Length);
        lzss.CopyTo(payload, 8);

        const int indexOffset = 8;
        const int stride = 0x28;
        const int dataOffset = indexOffset + stride;
        byte[] archive = new byte[dataOffset + payload.Length];
        "LAC\0"u8.CopyTo(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4), 1);
        int record = indexOffset;
        archive.AsSpan(record, 0x1F).Clear();
        byte[] rawName = Encoding.ASCII.GetBytes("packed.bin");
        for (int i = 0; i < rawName.Length; i++)
            archive[record + i] = (byte)~rawName[i];
        archive[record + 0x1F] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x20), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(record + 0x24), dataOffset);
        payload.CopyTo(archive, dataOffset);

        var extracted = await ExtractSingleAsync(new LeafLacPakArchiveFormat(), "test.pak", archive);
        Assert.Equal("packed.bin", extracted.Name);
        Assert.Equal(plain, extracted.Data);
    }
}
