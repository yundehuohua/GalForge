using System.Buffers.Binary;
using System.Text;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using Xunit;

namespace GalForge.Engines.Tests.Classic;

public sealed class Glib2G2ArchiveTests
{
    private static readonly uint[] Keys =
    [
        0xE0ADCB7E,
        0xA334EF5A,
        0x959FB7E9,
        0x0606A847
    ];

    [Fact]
    public async Task OpensNestedEntryAndDecryptsAcrossChunks()
    {
        int chunk = Glib2G2Crypto.EntryChunkSize;
        byte[] plain = new byte[chunk * 2 + 123];
        for (int i = 0; i < plain.Length; i++)
            plain[i] = (byte)(i * 37 + (i >> 8) * 11 + 5);
        byte[] archive = BuildArchive(plain, "dir/big.bin");
        var format = new Glib2G2ArchiveFormat();
        using var source = new MemoryBinarySource(archive);

        var probe = format.Probe("sample.g2", source, Default.Limits);
        Assert.True(probe.IsMatch);
        Assert.False(probe.IsProtected);

        var opened = await format.OpenAsync("sample.g2", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var item in session.EnumerateEntriesAsync(Default))
            entries.Add(item);
        var entry = Assert.Single(entries);
        Assert.Equal("dir/big.bin", entry.NormalizedPath);
        Assert.Equal(plain.Length, entry.UnpackedSize);

        var sourceResult = await session.OpenEntrySourceAsync(entry.Id, Default);
        Assert.True(sourceResult.IsSuccess, sourceResult.Error?.Message);
        using var decoded = sourceResult.Value;
        Assert.Equal(plain, decoded.ReadBytesAt(0, plain.Length));

        byte[] syncSlice = new byte[64];
        Assert.Equal(syncSlice.Length, decoded.ReadAt(chunk - 17, syncSlice));
        Assert.Equal(plain.AsSpan(chunk - 17, syncSlice.Length).ToArray(), syncSlice);

        byte[] asyncSlice = new byte[80];
        long asyncOffset = (long)chunk * 2 - 23;
        Assert.Equal(asyncSlice.Length,
            await decoded.ReadAtAsync(asyncOffset, asyncSlice, CancellationToken.None));
        Assert.Equal(plain.AsSpan((int)asyncOffset, asyncSlice.Length).ToArray(), asyncSlice);

        using var slice = decoded.Slice(chunk - 10, 40);
        Assert.Equal(plain.AsSpan(chunk - 10, 40).ToArray(), slice.ReadBytesAt(0, 40));
    }

    [Fact]
    public async Task RejectsTraversalAndUnknownDirectoryKey()
    {
        var format = new Glib2G2ArchiveFormat();

        using (var traversal = new MemoryBinarySource(BuildArchive([1, 2, 3], "../evil.bin")))
        {
            var opened = await format.OpenAsync("sample.g2", traversal, Default);
            Assert.False(opened.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, opened.Error?.Code);
        }

        using (var unknownKey = new MemoryBinarySource(BuildArchive([1, 2, 3], "good.bin", 0x12345678)))
        {
            var opened = await format.OpenAsync("sample.g2", unknownKey, Default);
            Assert.False(opened.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, opened.Error?.Code);
        }
    }

    [Fact]
    public async Task OpensStxExtensionVariant()
    {
        byte[] archive = BuildArchive([9, 8, 7, 6, 5], "layer.pgx");
        var format = new Glib2G2ArchiveFormat();
        using var source = new MemoryBinarySource(archive);

        var probe = format.Probe("layer.STX", source, Default.Limits);
        Assert.True(probe.IsMatch);

        var opened = await format.OpenAsync("layer.STX", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var item in session.EnumerateEntriesAsync(Default))
            entries.Add(item);
        var entry = Assert.Single(entries);
        Assert.Equal("layer.pgx", entry.NormalizedPath);

        var sourceResult = await session.OpenEntrySourceAsync(entry.Id, Default);
        Assert.True(sourceResult.IsSuccess, sourceResult.Error?.Message);
        using var decoded = sourceResult.Value;
        Assert.Equal<byte[]>([9, 8, 7, 6, 5], decoded.ReadBytesAt(0, 5));
    }

    private static byte[] BuildArchive(byte[] plain, string relativeName, uint? badIndexKey = null)
    {
        string[] segments = relativeName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(segments);
        int recordCount = 1 + segments.Length;
        var nameBytes = new List<byte> { 0 };
        var nameOffsets = new int[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            nameOffsets[i] = nameBytes.Count;
            nameBytes.AddRange(Encoding.UTF8.GetBytes(segments[i]));
            nameBytes.Add(0);
        }

        int namesBase = 0x10 + recordCount * 0x18;
        int infoBase = (namesBase + nameBytes.Count + 3) & ~3;
        int indexLength = infoBase + 0x44;
        int dataOffset = 0x5C + indexLength;
        byte[] index = new byte[indexLength];
        "CDBD"u8.CopyTo(index);
        WriteI32(index, 4, recordCount);
        WriteI32(index, 8, infoBase - 0x10);
        nameBytes.CopyTo(index, namesBase);

        WriteI32(index, 0x10, 0);
        WriteI32(index, 0x10 + 8, -1);
        for (int i = 0; i < segments.Length; i++)
        {
            int record = 0x10 + (1 + i) * 0x18;
            WriteI32(index, record, nameOffsets[i]);
            WriteI32(index, record + 8, i == 0 ? 0 : i);
            WriteI32(index, record + 0xC, i == segments.Length - 1 ? 0x100 : 0);
            WriteI32(index, record + 0x10, 0);
        }

        WriteU32(index, infoBase + 8, (uint)plain.Length);
        WriteU32(index, infoBase + 0xC, (uint)dataOffset);
        for (int i = 0; i < 4; i++)
            WriteU32(index, infoBase + 0x10 + 0x10 * i, Keys[i]);

        var schemes = Keys.Select(key => Glib2G2Crypto.Create(key)!).ToArray();
        byte[] encryptedIndex = index;
        for (int pass = Keys.Length - 1; pass >= 0; pass--)
        {
            byte[] next = new byte[index.Length];
            schemes[pass].Encrypt(encryptedIndex, next);
            encryptedIndex = next;
        }

        byte[] encryptedData = new byte[plain.Length];
        int chunk = Glib2G2Crypto.EntryChunkSize;
        for (int position = 0, chunkIndex = 0; position < plain.Length; position += chunk, chunkIndex++)
        {
            int length = Math.Min(chunk, plain.Length - position);
            schemes[chunkIndex & 3].Encrypt(plain.AsSpan(position, length),
                encryptedData.AsSpan(position, length));
        }

        byte[] header = new byte[0x5C];
        "GLibArchiveData2."u8.CopyTo(header);
        header[0x11] = (byte)'1';
        header[0x12] = 0;
        WriteU32(header, 0x44, badIndexKey ?? Keys[0]);
        WriteU32(header, 0x34, Keys[1]);
        WriteU32(header, 0x24, Keys[2]);
        WriteU32(header, 0x14, Keys[3]);
        WriteU32(header, 0x54, 0x5C);
        WriteU32(header, 0x58, (uint)encryptedIndex.Length);
        byte[] encryptedHeader = new byte[0x5C];
        Glib2G2Crypto.Create(Glib2G2Crypto.HeaderKey)!.Encrypt(header, encryptedHeader);

        byte[] archive = new byte[0x5C + encryptedIndex.Length + encryptedData.Length];
        encryptedHeader.CopyTo(archive, 0);
        encryptedIndex.CopyTo(archive, 0x5C);
        encryptedData.CopyTo(archive, 0x5C + encryptedIndex.Length);
        return archive;
    }

    private static void WriteU32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);

    private static void WriteI32(byte[] data, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);
}
