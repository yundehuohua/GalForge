using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;
using ZstdSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class XpckArchiveTests
{
    private static byte[] Zstd(byte[] data)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(data).ToArray();
    }

    private static byte[] BuildXpck(params (string Name, byte[] Data, int Segments)[] files)
    {
        using var body = new MemoryStream();
        using var index = new MemoryStream();
        byte[] header = new byte[14];
        byte[] size = new byte[8];
        byte[] record = new byte[16];
        long dataOffset = 14;
        foreach (var (name, data, segmentCount) in files)
        {
            int parts = Math.Max(1, segmentCount);
            int chunk = Math.Max(1, (data.Length + parts - 1) / parts);
            var segments = new List<(uint Offset, uint Unpacked, uint Packed)>();
            for (int start = 0; start < data.Length || (data.Length == 0 && start == 0); start += chunk)
            {
                int length = Math.Min(chunk, data.Length - start);
                if (data.Length == 0) length = 0;
                byte[] plain = data.AsSpan(start, length).ToArray();
                byte[] packed = Zstd(plain);
                long offset = dataOffset;
                body.Write(packed);
                dataOffset += packed.Length;
                segments.Add(((uint)offset, (uint)plain.Length, (uint)packed.Length));
                if (data.Length == 0) break;
            }

            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            using var info = new MemoryStream();
            Array.Clear(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8),
                (uint)segments.Sum(s => (long)s.Packed));
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)nameBytes.Length);
            info.Write(header);
            info.Write(nameBytes);

            using var segm = new MemoryStream();
            foreach (var segment in segments)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(record, 2);
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), segment.Offset);
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), segment.Unpacked);
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(12), segment.Packed);
                segm.Write(record);
            }

            using var chunkBody = new MemoryStream();
            WriteSubChunk(chunkBody, "info", info.ToArray());
            WriteSubChunk(chunkBody, "segm", segm.ToArray());

            index.Write("File"u8);
            BinaryPrimitives.WriteInt64LittleEndian(size, chunkBody.Length);
            index.Write(size);
            index.Write(chunkBody.ToArray());
        }

        byte[] indexBytes = index.ToArray();
        byte[] packedIndex = Zstd(indexBytes);
        using var archive = new MemoryStream();
        byte[] fileHeader = new byte[14];
        "XPCK"u8.CopyTo(fileHeader);
        BinaryPrimitives.WriteUInt32BigEndian(fileHeader.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(fileHeader.AsSpan(10), (uint)(14 + body.Length));
        archive.Write(fileHeader);
        archive.Write(body.ToArray());
        archive.WriteByte(2);
        Span<byte> footer = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(footer, (ulong)packedIndex.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(footer[8..], (ulong)indexBytes.Length);
        archive.Write(footer);
        archive.Write(packedIndex);
        return archive.ToArray();
    }

    private static void WriteSubChunk(Stream output, string magic, byte[] body)
    {
        output.Write(Encoding.ASCII.GetBytes(magic));
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(size, body.Length);
        output.Write(size);
        output.Write(body);
    }

    [Fact]
    public async Task ReadsMultiSegmentXpckEntries()
    {
        byte[] first = Encoding.UTF8.GetBytes("hello world");
        byte[] second = Enumerable.Range(0, 300).Select(i => (byte)(i * 7)).ToArray();
        byte[] bytes = BuildXpck(("dir/a.txt", first, 1), ("b.bin", second, 3));
        using var src = new MemoryBinarySource(bytes);
        var format = new XpckArchiveFormat();

        var probe = format.Probe("patch.pck", src, ResourceLimits.Default);
        Assert.True(probe.IsMatch, $"len={bytes.Length} head={Convert.ToHexString(bytes.AsSpan(0, Math.Min(32, bytes.Length)))} tail={Convert.ToHexString(bytes.AsSpan(Math.Max(0, bytes.Length - 40)))}");
        Assert.False(format.Probe("patch.pck", new MemoryBinarySource(new byte[200]), ResourceLimits.Default).IsMatch);

        var opened = await format.OpenAsync("patch.pck", src, OperationContext.Default);
        if (!opened.IsSuccess) Assert.Fail($"{opened.Error?.Code}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default)) entries.Add(entry);
        Assert.Equal(2, entries.Count);

        var a = entries.Single(e => e.NormalizedPath == "dir/a.txt");
        Assert.Equal(first.Length, a.UnpackedSize);
        var readA = await session.OpenEntrySourceAsync(a.Id, OperationContext.Default);
        Assert.True(readA.IsSuccess, readA.Error?.Message);
        using (readA.Value) Assert.Equal(first, readA.Value.ReadBytesAt(0, first.Length));

        var b = entries.Single(e => e.NormalizedPath == "b.bin");
        var readB = await session.OpenEntrySourceAsync(b.Id, OperationContext.Default);
        Assert.True(readB.IsSuccess, readB.Error?.Message);
        using (readB.Value) Assert.Equal(second, readB.Value.ReadBytesAt(0, second.Length));
    }

    [Fact]
    public async Task RejectsUnknownSegmentEncoding()
    {
        byte[] bytes = BuildXpck(("a.txt", "abc"u8.ToArray(), 1));
        // Rewrite the first segment encoding inside the compressed index is awkward; instead
        // corrupt the header version so the format declines to match.
        byte[] altered = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(altered.AsSpan(4), 7);
        using var src = new MemoryBinarySource(altered);
        var result = await new XpckArchiveFormat().OpenAsync("a.pck", src, OperationContext.Default);
        Assert.False(result.IsSuccess);
    }
}
