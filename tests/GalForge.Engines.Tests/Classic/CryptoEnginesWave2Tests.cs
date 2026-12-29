using System.Buffers.Binary;
using System.Numerics;

namespace GalForge.Engines.Tests.Classic;

public class CryptoEnginesWave2Tests
{
    private static async Task Verify(IArchiveFormat format, byte[] bytes, string path, byte[] expected)
    {
        using var source = new MemoryBinarySource(bytes);
        string name = "file" + format.KnownExtensions[0];
        Assert.True(format.Probe(name, source, Default.Limits).IsMatch);
        var opened = await format.OpenAsync(name, source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
        var single = Assert.Single(entries);
        Assert.Equal(path, single.NormalizedPath);
        Assert.Equal((long?)expected.Length, single.UnpackedSize);
        var read = await session.OpenEntrySourceAsync(single.Id, Default);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var entrySource = read.Value;
        Assert.Equal(expected, await entrySource.ReadAllBytesBoundedAsync(1024));
    }

    private static async Task Reject(IArchiveFormat format, byte[] bytes,
        DiagnosticCode error = DiagnosticCode.MalformedData, ResourceLimits? limits = null)
    {
        using var source = new MemoryBinarySource(bytes);
        var context = new OperationContext { Limits = limits ?? Default.Limits };
        var result = await format.OpenAsync("file" + format.KnownExtensions[0], source, context);
        Assert.False(result.IsSuccess);
        Assert.Equal(error, result.Error!.Code);
    }

    private static async Task RejectPayload(IArchiveFormat format, byte[] bytes,
        DiagnosticCode error = DiagnosticCode.MalformedData, ResourceLimits? limits = null)
    {
        using var source = new MemoryBinarySource(bytes);
        var opened = await format.OpenAsync("file" + format.KnownExtensions[0], source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var result = await session.OpenEntrySourceAsync(new(0), new() { Limits = limits ?? Default.Limits });
        Assert.False(result.IsSuccess);
        Assert.Equal(error, result.Error!.Code);
    }

    private static byte[] Pac(int method, byte[] payload, int length, int width = 32, byte marker = 0) =>
        [.. "PAC"u8, marker, .. I(1), .. I(method), (byte)'a', .. new byte[width - 1], .. I(24 + width),
            .. I(length), .. I(payload.Length), .. payload];

    [Fact]
    public async Task PacCoversBothFixedWidthsAndLegacyNames()
    {
        var format = new NexasPacArchiveFormat();
        foreach (byte marker in new byte[] { 0, 1, 0x7f, 0x75, 0x76, 0x77 })
        foreach (int width in new[] { 32, 64 })
            await Verify(format, Pac(0, "abc"u8.ToArray(), 3, width, marker), "a", "abc"u8.ToArray());

        byte[] legacy = Convert.FromHexString("504143150000009ed18b878b0000000000040000009e9d9c64");
        await Verify(format, legacy, "a.txt", "abcd"u8.ToArray());
        await Reject(format, legacy[..^1]);
        byte[] other = [.. "PAC \0\0\0\0"u8, .. I(1), .. new byte[2100], .. "EOF "u8];
        using var softPal = new MemoryBinarySource(other);
        Assert.False(format.Probe("data.pac", softPal, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task PacDecodesInvertedHuffmanDirectoryAndRejectsDamagedTrees()
    {
        // One 76-byte record for "a", offset 12, both sizes 3.
        byte[] directory = Convert.FromHexString("3fffc7cf3c7ffffffffffffffffffffffffffffffeff7f7f");
        byte[] file = [.. "PAC\0"u8, .. I(1), .. I(0), .. "abc"u8, .. directory, .. I(directory.Length)];
        var format = new NexasPacArchiveFormat();
        await Verify(format, file, "a", "abc"u8.ToArray());
        await Reject(format, file[..^1]);
        await Reject(format, file, DiagnosticCode.ResourceLimitExceeded, new() { MaxIndexBytes = 75 });
        Array.Clear(file, 15, directory.Length);
        await Reject(format, file);
    }

    [Fact]
    public async Task PacHandlesRawFallbackAndCompression()
    {
        var format = new NexasPacArchiveFormat();
        byte[] data = "hello world"u8.ToArray();
        // Generated with libzstd ZSTD_compress at level 3.
        byte[] frame = Convert.FromHexString("28b52ffd200b59000068656c6c6f20776f726c64");
        foreach (int method in new[] { 0, 4, 5, 7 })
            await Verify(format, Pac(method, data, data.Length), "a", data);
        foreach (int method in new[] { 3, 4 })
            await Verify(format, Pac(method, Z(data), data.Length), "a", data);
        foreach (int method in new[] { 6, 7 })
            await Verify(format, Pac(method, frame, data.Length), "a", data);
        await Verify(format, Pac(1, [7, 97, 98, 99, 0xee, 0xf3], 9), "a", "abcabcabc"u8.ToArray());
        await Verify(format, Pac(2, Convert.FromHexString("9866231ad0"), 5), "a", "abcab"u8.ToArray());
        await RejectPayload(format, Pac(1, [0, 0], 3));
        await RejectPayload(format, Pac(2, [0xff, 0xff], 5));
        await RejectPayload(format, Pac(3, Z(data)[..^1], data.Length));
        await RejectPayload(format, Pac(7, frame[..^1], data.Length));
        await RejectPayload(format, Pac(7, frame, data.Length - 1));
        await RejectPayload(format, Pac(7, frame, data.Length + 1));
        await RejectPayload(format, Pac(7, frame, -1), DiagnosticCode.ResourceLimitExceeded);
        await RejectPayload(format, Pac(7, frame, data.Length), DiagnosticCode.ResourceLimitExceeded,
            new() { MaxMemoryCacheBytes = 10 });
        await RejectPayload(format, Pac(0, data, data.Length), DiagnosticCode.ResourceLimitExceeded,
            new() { MaxExtractionBytes = 10 });
    }

    [Fact]
    public async Task PacLzssToleratesTrailingAlignmentPadding()
    {
        var format = new NexasPacArchiveFormat();
        // 64-byte-name records (stride 76): 9-byte output from a 6-byte LZSS stream plus 7 trailing pad bytes.
        byte[] payload = [7, 97, 98, 99, 0xee, 0xf3, 0, 0, 0, 0, 0, 0, 0];
        await Verify(format, Pac(1, payload, 9, width: 64), "a", "abcabcabc"u8.ToArray());
    }

    [Fact]
    public async Task PacRecoversTruncatedHuffmanTailAndDecodesGbkNames()
    {
        var format = new NexasPacArchiveFormat();
        byte[] record0 = new byte[64];
        Encoding.ASCII.GetBytes("a.txt").CopyTo(record0, 0);
        byte[] record1 = new byte[64];
        CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes("测试.txt").CopyTo(record1, 0);
        byte[] record2 = new byte[64];
        Encoding.ASCII.GetBytes("d.txt").CopyTo(record2, 0);
        byte[] record3 = new byte[64];
        Encoding.ASCII.GetBytes("e.txt").CopyTo(record3, 0);
        byte[] record4 = new byte[64];
        Encoding.ASCII.GetBytes("f.txt").CopyTo(record4, 0);
        byte[] payload = "aaaaabbbbcccddeeeeee"u8.ToArray();

        var directory = new List<byte>();
        void AddRecord(byte[] name, uint offset, uint size)
        {
            directory.AddRange(name);
            directory.AddRange(BitConverter.GetBytes(offset));
            directory.AddRange(BitConverter.GetBytes(size));
            directory.AddRange(BitConverter.GetBytes(size));
        }
        AddRecord(record0, 12, 5);
        AddRecord(record1, 17, 4);
        AddRecord(record2, 21, 3);
        AddRecord(record3, 24, 2);
        AddRecord(record4, 26, 6);

        byte[] encoded = EncodeFixedHuffman(directory.ToArray());
        encoded = encoded[..^4];
        byte[] archive = [.. "PACK"u8, .. I(5), .. I(0), .. payload, .. encoded, .. I(encoded.Length)];

        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("update.pac", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
        Assert.Equal(5, entries.Count);
        Assert.Equal("a.txt", entries[0].NormalizedPath);
        Assert.Equal("测试.txt", entries[1].NormalizedPath);
        Assert.Equal("d.txt", entries[2].NormalizedPath);
        Assert.Equal("e.txt", entries[3].NormalizedPath);
        Assert.Equal("f.txt", entries[4].NormalizedPath);

        var expected = new[] { "aaaaa"u8.ToArray(), "bbbb"u8.ToArray(), "ccc"u8.ToArray(), "dd"u8.ToArray(), "eeeeee"u8.ToArray() };
        for (int i = 0; i < entries.Count; i++)
        {
            var read = await session.OpenEntrySourceAsync(entries[i].Id, Default);
            Assert.True(read.IsSuccess, read.Error?.Message);
            using var data = read.Value;
            Assert.Equal(expected[i], data.ReadBytesAt(0, expected[i].Length));
        }
    }

    private static byte[] EncodeFixedHuffman(byte[] plain)
    {
        var bits = new List<bool>();
        void WriteBit(int bit) => bits.Add(bit != 0);
        void WriteByte(int value)
        {
            for (int i = 7; i >= 0; i--) WriteBit((value >> i) & 1);
        }
        void WriteTree(int low, int high)
        {
            if (low == high)
            {
                WriteBit(0);
                WriteByte(low);
                return;
            }
            WriteBit(1);
            int mid = (low + high) / 2;
            WriteTree(low, mid);
            WriteTree(mid + 1, high);
        }

        WriteTree(0, 255);
        foreach (byte value in plain)
        {
            for (int i = 7; i >= 0; i--) WriteBit((value >> i) & 1);
        }

        byte[] output = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i]) output[i >> 3] |= (byte)(1 << (7 - (i & 7)));
        }
        for (int i = 0; i < output.Length; i++) output[i] ^= 0xFF;
        return output;
    }

    [Fact]
    public async Task PacChecksRangesAndLimits()
    {
        var format = new NexasPacArchiveFormat();
        byte[] data = Pac(0, "abc"u8.ToArray(), 3);
        await Reject(format, data[..^1]);
        await Reject(format, data, DiagnosticCode.ResourceLimitExceeded, new() { MaxEntryCount = 0 });
        await Reject(format, data, DiagnosticCode.ResourceLimitExceeded, new() { MaxIndexBytes = 43 });
        I(-1).CopyTo(data, 44);
        await Reject(format, data);
        I(-1).CopyTo(data, 4);
        I(2).CopyTo(data, data.Length - 4);
        await Reject(format, data, DiagnosticCode.ResourceLimitExceeded);
    }

    private static async Task VerifyWithContext(IArchiveFormat format, byte[] bytes, string path,
        byte[] expected, OperationContext context)
    {
        using var source = new MemoryBinarySource(bytes);
        string name = "file" + format.KnownExtensions[0];
        Assert.True(format.Probe(name, source, context.Limits).IsMatch);
        var opened = await format.OpenAsync(name, source, context);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(context)) entries.Add(entry);
        var single = Assert.Single(entries);
        Assert.Equal(path, single.NormalizedPath);
        Assert.Equal((long?)expected.Length, single.UnpackedSize);
        var read = await session.OpenEntrySourceAsync(single.Id, context);
        Assert.True(read.IsSuccess, read.Error?.Message);
        using var entrySource = read.Value;
        Assert.Equal(expected, await entrySource.ReadAllBytesBoundedAsync(1024));
    }

    private static async Task RejectWithContext(IArchiveFormat format, byte[] bytes,
        OperationContext context, DiagnosticCode error = DiagnosticCode.MalformedData)
    {
        using var source = new MemoryBinarySource(bytes);
        var result = await format.OpenAsync("file" + format.KnownExtensions[0], source, context);
        Assert.False(result.IsSuccess);
        Assert.Equal(error, result.Error!.Code);
    }

    private static byte[] EncryptTzBlock(byte[] plain, ushort key)
    {
        byte[] buf = plain.ToArray();
        uint k = key;
        for (int i = 0; i + 2 <= buf.Length; i += 2)
        {
            unchecked
            {
                k = k * 0x1465D9u + 0x0FB5u;
                ushort value = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i, 2));
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(i, 2), (ushort)(value + (ushort)(k >> 16)));
            }
        }
        return buf;
    }

    private static byte[] BuildTzStream(bool compressed, byte[] dirBytes, ushort key = 0x1234)
    {
        byte[] blockPlain;
        ushort kind;
        if (compressed)
        {
            kind = 0x745A;
            Assert.InRange(dirBytes.Length, 1, 127);
            blockPlain = [(byte)dirBytes.Length, .. dirBytes, 0];
        }
        else
        {
            kind = 0x7453;
            blockPlain = dirBytes;
        }
        byte[] enc = EncryptTzBlock(blockPlain, key);
        byte[] stream = new byte[6 + 8 + enc.Length];
        "tZ"u8.CopyTo(stream);
        BinaryPrimitives.WriteUInt32LittleEndian(stream.AsSpan(2), (uint)dirBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(6), kind);
        BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(8), (ushort)enc.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(10), (ushort)dirBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(12), key);
        enc.CopyTo(stream, 14);
        return stream;
    }

    private static byte[] BuildArc4(string entryName, byte[][] segments, bool compressedDir)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(entryName);
        int paddedNameLen = (nameBytes.Length + 1 + 1) & ~1;
        byte[] names = new byte[paddedNameLen];
        nameBytes.CopyTo(names, 0);

        byte[] segTable = segments.Length > 1 ? new byte[segments.Length * 3] : [];
        var segBlobs = new List<byte[]>();
        int rel = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments.Length > 1)
            {
                segTable[i * 3] = (byte)(rel >> 16);
                segTable[i * 3 + 1] = (byte)(rel >> 8);
                segTable[i * 3 + 2] = (byte)rel;
            }
            int alignedLen = (16 + segments[i].Length + 15) & ~15;
            byte[] blob = new byte[alignedLen];
            BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(4), (uint)segments[i].Length);
            segments[i].CopyTo(blob, 16);
            segBlobs.Add(blob);
            rel += alignedLen / 16;
        }

        byte[] dirRec = new byte[8];
        dirRec[3] = (byte)nameBytes.Length;
        dirRec[4] = (byte)segments.Length;
        byte[] expanded = [.. dirRec, .. names, .. segTable];
        byte[] tzIndex = BuildTzStream(compressedDir, expanded);

        int start = 48;
        int end = start + tzIndex.Length;
        int dataOffset = (end + 15) & ~15;
        int baseCluster = dataOffset / 16;
        byte[] header =
        [
            .. "ARC4"u8, .. I(0x10000), .. I(end), .. I(16), .. I(1), .. I(start), .. I(8),
            .. I(start + 8), .. I(names.Length), .. I(start + 8 + names.Length), .. I(segTable.Length),
            .. I(baseCluster)
        ];
        byte[] pad = new byte[dataOffset - end];
        return [.. header, .. tzIndex, .. pad, .. segBlobs.SelectMany(b => b)];
    }

    [Fact]
    public async Task WarcAndCpzValidateHeadersAndRejectUnknownSchemes()
    {
        var warc = new ShiinaRioWarcArchiveFormat();
        foreach (string magic in new[] { "WARC 1.4", "WARC 1.5", "WARC 1.6", "WARC 1.7" })
        {
            byte[] file = [.. Encoding.ASCII.GetBytes(magic), .. I(unchecked((int)(12u ^ 0xF182AD82u))), .. new byte[92]];
            using var source = new MemoryBinarySource(file);
            var probe = warc.Probe("file.war", source, Default.Limits);
            Assert.True(probe.IsMatch);
            Assert.True(probe.IsProtected);
            await RejectWithContext(warc, file, With("warc_scheme", "nonexistent-scheme"),
                DiagnosticCode.ProtectedResource);
            await Reject(warc, file[..12]);
            byte[] badOffset = [.. Encoding.ASCII.GetBytes(magic), .. new byte[96]];
            await Reject(warc, badOffset);
            file[magic.Length - 1] = (byte)'9';
            await Reject(warc, file);
        }

        var cpz = new CmvsCpzArchiveFormat();
        foreach (var (magic, headerSize) in new[] { ("CPZ5", 64), ("CPZ6", 64), ("CPZ7", 72) })
        {
            byte[] file = [.. Encoding.ASCII.GetBytes(magic), .. new byte[96]];
            using var source = new MemoryBinarySource(file);
            var probe = cpz.Probe("file.cpz", source, Default.Limits);
            Assert.True(probe.IsMatch);
            Assert.True(probe.IsProtected);
            await Reject(cpz, file); // invalid header checksum
            await Reject(cpz, file[..headerSize]);
            file[magic.Length - 1] = (byte)'9';
            await Reject(cpz, file);
        }
    }

    [Fact]
    public async Task Warc17DecryptsIndexAndYpkEntryWithCallerScheme()
    {
        // Synthetic WARC 1.7 archive (key=0..63, image=0x01*64, entry "hi.txt" = "hello warc 1.7!").
        byte[] file = Convert.FromHexString(
            "5741524320312e37a9ad82f1d4fdc9010f000000ca28a50f9b67609d11f8478057e405b62c64a3a7ef9a827e" +
            "55502f062f1c6db34c5ef03ac6cead441b89880e7e3e55475770322b4580eaa8");
        string cryptKey = Convert.ToBase64String(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray());
        string image = Convert.ToBase64String(Enumerable.Repeat((byte)1, 64).ToArray());
        string scheme = $"{{\"Name\":\"syn\",\"Version\":2300,\"EntryNameSize\":32,\"CryptKey\":\"{cryptKey}\"," +
                        $"\"HelperKey\":[0,0,0,0,0],\"Region\":\"\",\"DecodeBin\":null," +
                        $"\"ShiinaImageCommon\":\"{image}\",\"ShiinaImageExtra\":\"\",\"ExtraCrypt\":null}}";
        string wrongKey = Convert.ToBase64String(Enumerable.Repeat((byte)0x55, 64).ToArray());
        string wrongScheme = scheme.Replace(cryptKey, wrongKey, StringComparison.Ordinal);

        var format = new ShiinaRioWarcArchiveFormat();
        await VerifyWithContext(format, file, "hi.txt", "hello warc 1.7!"u8.ToArray(), With("warc_scheme", scheme));
        await RejectWithContext(format, file, With("warc_scheme", wrongScheme), DiagnosticCode.ProtectedResource);
        await RejectWithContext(format, file[..^1], With("warc_scheme", scheme), DiagnosticCode.ProtectedResource);

        // Corrupt YPK Adler-32 trailer byte on the existing unencrypted payload (byte 42 = last byte before index at 43).
        byte[] badAdler = file.ToArray();
        badAdler[42] ^= 0xFF;
        using var badSource = new MemoryBinarySource(badAdler);
        await using var badSession = (await format.OpenAsync("file.war", badSource, With("warc_scheme", scheme))).Value;
        Assert.Equal(DiagnosticCode.MalformedData, (await badSession.OpenEntrySourceAsync(new(0), With("warc_scheme", scheme))).Error?.Code);
    }

    private static byte[] BuildWarc17(string entryName, byte[] payload, uint dirUnpacked, out string schemeJson)
    {
        const uint headerOffsetMask = 0xF182AD82u;
        const int entryNameSize = 32;
        const uint maxIndexLen = (entryNameSize + 24) * 8192u;
        byte[] cryptKey = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        string cryptKeyB64 = Convert.ToBase64String(cryptKey);
        string imageB64 = Convert.ToBase64String(Enumerable.Repeat((byte)1, 64).ToArray());
        schemeJson = $"{{\"Name\":\"syn\",\"Version\":2300,\"EntryNameSize\":{entryNameSize},\"CryptKey\":\"{cryptKeyB64}\"," +
                     $"\"HelperKey\":[0,0,0,0,0],\"Region\":\"\",\"DecodeBin\":null," +
                     $"\"ShiinaImageCommon\":\"{imageB64}\",\"ShiinaImageExtra\":\"\",\"ExtraCrypt\":null}}";

        byte[] plainIndex = new byte[entryNameSize + 24];
        Encoding.ASCII.GetBytes(entryName).CopyTo(plainIndex, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(plainIndex.AsSpan(entryNameSize), 12u);
        BinaryPrimitives.WriteUInt32LittleEndian(plainIndex.AsSpan(entryNameSize + 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(plainIndex.AsSpan(entryNameSize + 8), dirUnpacked);

        byte[] zIndex = Z(plainIndex);
        uint indexOffset = (uint)(12 + payload.Length);
        byte[] indexBuf = new byte[8 + zIndex.Length];
        zIndex.CopyTo(indexBuf, 8);
        for (int i = 0; i < indexBuf.Length; i++) indexBuf[i] ^= unchecked((byte)~170);
        for (int i = 0; i < indexBuf.Length; i++)
            indexBuf[i] ^= (byte)(indexOffset >> ((i & 3) * 8));

        // Choose indexBuf[0..2] so (a, b) = (0, 2) => token = 90.0 (avoids Helper2 a == 0 singularity).
        indexBuf[0] = 0;
        indexBuf[1] = 2;
        uint rand = maxIndexLen;
        uint NextRand() { rand = unchecked(1566083941u * rand + 1u); return rand; }
        double v0 = Math.Sqrt(90.0 * 2.0 - 1.0), v1, v2, v3;
        for (; ; )
        {
            v1 = 1.0 - (double)NextRand() / 4294967296.0;
            v2 = 2.0 * (double)NextRand() / 4294967296.0 - 1.0;
            if (v1 * v1 + v2 * v2 > 1.0) continue;
            v2 /= v1;
            v3 = v2 * v0 + 89.0;
            if (v3 <= 0) continue;
            v1 = 89.0 * Math.Log(v3 / 89.0) - v2 * v0;
            if (v1 < -50.0) continue;
            if ((double)NextRand() / 4294967296.0 <= Math.Exp(v1) * (v2 * v2 + 1.0)) break;
        }
        int x = (int)((byte)unchecked((uint)(long)(v3 * 256.0)) % (uint)cryptKey.Length);
        int n = 0;
        for (int i = 2; i < indexBuf.Length; i++)
        {
            byte plain = indexBuf[i];
            byte enc = (byte)(plain ^ cryptKey[n++] ^ cryptKey[x]);
            enc = (byte)((enc << 1) | (enc >> 7));
            enc ^= (byte)((double)NextRand() / 16777216.0);
            indexBuf[i] = enc;
            x = plain % cryptKey.Length;
            if (n >= cryptKey.Length) n = 0;
        }

        return [.. "WARC 1.7"u8, .. I(unchecked((int)(indexOffset ^ headerOffsetMask))), .. payload, .. indexBuf];
    }

    [Fact]
    public async Task WarcEnforcesPayloadBudgetsAndRejectsTruncatedYlzAndBadYpk()
    {
        const uint packedSigMask = 0x0082AD82u;
        const uint sigYlz = 0x5A4C59u;
        const uint sigYpk = 0x4B5059u;
        var format = new ShiinaRioWarcArchiveFormat();

        // H4: directory unpacked = 0, payload YLZ header claims 100 bytes.
        uint ylz100Sig = sigYlz ^ ((100u ^ packedSigMask) & 0xFFFFFFu);
        byte[] ylz100 = [.. I(unchecked((int)ylz100Sig)), .. I(100), 0, 0, 0, 0, 0xFF];
        byte[] warcH4 = BuildWarc17("big.bin", ylz100, dirUnpacked: 0, out string scheme);
        var ctx = With("warc_scheme", scheme);
        using (var s = new MemoryBinarySource(warcH4))
        {
            await using var session = (await format.OpenAsync("file.war", s, ctx)).Value;
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await session.OpenEntrySourceAsync(new(0), new OperationContext
                {
                    Keys = ctx.Keys,
                    Limits = Default.Limits with { MaxExtractionBytes = 50 }
                })).Error?.Code);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await session.OpenEntrySourceAsync(new(0), new OperationContext
                {
                    Keys = ctx.Keys,
                    Limits = Default.Limits with { MaxExtractionBytes = 200, MaxMemoryCacheBytes = 80 }
                })).Error?.Code);
        }

        // H5: YLZ end marker emitted before dst reaches output.Length (16).
        uint ylz16Sig = sigYlz ^ ((16u ^ packedSigMask) & 0xFFFFFFu);
        byte[] ylz16 = [.. I(unchecked((int)ylz16Sig)), .. I(16), 0, 0, 0, 0, 0xFF];
        byte[] warcH5 = BuildWarc17("trunc.bin", ylz16, dirUnpacked: 16, out _);
        using (var s = new MemoryBinarySource(warcH5))
        {
            await using var session = (await format.OpenAsync("file.war", s, ctx)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), ctx)).Error?.Code);
        }

        // M5: YPK excess uncompressed bytes (16 bytes > declared 15) and truncated payload (< 14 bytes).
        uint ypk15Sig = sigYpk ^ ((15u ^ packedSigMask) & 0xFFFFFFu);
        byte[] ypkOver = [.. I(unchecked((int)ypk15Sig)), .. I(15), .. Z("0123456789abcdef"u8.ToArray())];
        byte[] warcOver = BuildWarc17("over.bin", ypkOver, dirUnpacked: 15, out _);
        using (var s = new MemoryBinarySource(warcOver))
        {
            await using var session = (await format.OpenAsync("file.war", s, ctx)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), ctx)).Error?.Code);
        }

        byte[] ypkTiny = [.. I(unchecked((int)ypk15Sig)), .. I(15), 0x78, 0x9C, 0, 0];
        byte[] warcTiny = BuildWarc17("tiny.bin", ypkTiny, dirUnpacked: 15, out _);
        using (var s = new MemoryBinarySource(warcTiny))
        {
            await using var session = (await format.OpenAsync("file.war", s, ctx)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), ctx)).Error?.Code);
        }
    }

    [Fact]
    public async Task Cpz6AndCpz7DecryptIndexAndEntriesAndRejectBadScheme()
    {
        const string cpz6Scheme =
            "{\"Version\":6,\"Cpz5Secret\":[100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,115,116,117,118,119,120,121,122,123]," +
            "\"Md5Variant\":\"Chrono\",\"DecoderFactor\":443820885,\"EntryInitKey\":625445138,\"EntrySubKey\":1546250363," +
            "\"EntryTailKey\":171,\"EntryKeyPos\":9,\"IndexSeed\":711314254,\"IndexAddend\":2018269538," +
            "\"IndexSubtrahend\":121,\"DirKeyAddend\":[0,1122867,0,874874725]}";
        const string cpz7Scheme =
            "{\"Version\":7,\"Cpz5Secret\":[100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,115,116,117,118,119,120,121,122,123]," +
            "\"Md5Variant\":\"Aoi\",\"DecoderFactor\":443820885,\"EntryInitKey\":625445138,\"EntrySubKey\":1546250363," +
            "\"EntryTailKey\":171,\"EntryKeyPos\":9,\"IndexSeed\":711314254,\"IndexAddend\":2018269538," +
            "\"IndexSubtrahend\":121,\"DirKeyAddend\":[0,1122867,0,874874725]}";
        byte[] cpz6 = Convert.FromHexString(
            "43505a36db533afefd98f237333a6f7a005e6a902c3495bc0a9f87d4dc14b4120b6dcf5234d647ee0e9a25e3" +
            "dffee7d3cf6f49bc57a973fb9b334138993c8f950ae0d6e55cb07c0d0e327d408ee5ce646404d919c8f408d7" +
            "efa73227e32bc71479fb605af11bc27bd84b9bc0297755201019a3ac70cf7ed55f327991d29a");
        byte[] cpz7 = Convert.FromHexString(
            "43505a37db533afefd98f2370f3a6f7a4b85eba3e03ec9fa9e7b41f394af559a0b6dcf5234d647ee0e9a25e3" +
            "dffee7d3cf6f49bc57a973fb9b33413800000000f399ef65b37f8ff449dbd49d3e07f2fb8ae23b22d64a93b4" +
            "88bf95281ce681760fc368d08fe06a8a9fca6938abbb385c8a1aaa86d63d50fa5d91561ad9fb220590cfa45c" +
            "4ef74dd29802");

        var format = new CmvsCpzArchiveFormat();
        await VerifyWithContext(format, cpz6, "a.txt", "hello cpz6!"u8.ToArray(), With("cpz_scheme", cpz6Scheme));
        await RejectWithContext(format, cpz6, With("cpz_scheme", cpz6Scheme.Replace("Chrono", "A", StringComparison.Ordinal)),
            DiagnosticCode.ProtectedResource);
        await RejectWithContext(format, cpz6[..^1], With("cpz_scheme", cpz6Scheme), DiagnosticCode.ProtectedResource);
        await RejectWithContext(format, cpz6[..100], With("cpz_scheme", cpz6Scheme));

        var keys = new DictionaryKeyMaterialProvider();
        keys.Set("cpz_scheme", cpz7Scheme);
        keys.Set("cpz_archive_key", "0x10203040,0x20304050,0x30405060,0x40506070");
        var cpz7Ctx = new OperationContext { Keys = keys };
        await VerifyWithContext(format, cpz7, "b.txt", "hello cpz7!"u8.ToArray(), cpz7Ctx);
        await RejectWithContext(format, cpz7, With("cpz_scheme", cpz7Scheme), DiagnosticCode.ProtectedResource);
        await RejectWithContext(format, cpz7[..^1], cpz7Ctx, DiagnosticCode.ProtectedResource);
        await RejectWithContext(format, cpz7[..100], cpz7Ctx);
    }

    private static byte[] BuildCpz6Unencrypted(byte[] dirEntries, byte[] fileEntries, byte[] payload, int version = 6)
    {
        uint[] secret = Enumerable.Range(100, 24).Select(i => (uint)i).ToArray();
        const uint decoderFactor = 443820885u;
        const uint indexSeed = 711314254u;
        const uint indexAddend = 2018269538u;
        uint[] dirAddend = [0u, 1122867u, 0u, 874874725u];

        byte[,] shifts = { { 7, 12, 17, 22 }, { 5, 9, 14, 20 }, { 4, 11, 16, 23 }, { 6, 10, 15, 21 } };
        uint[] sine =
        [
            0xD76AA478u, 0xE8C7B756u, 0x242070DBu, 0xC1BDCEEEu, 0xF57C0FAFu, 0x4787C62Au, 0xA8304613u, 0xFD469501u,
            0x698098D8u, 0x8B44F7AFu, 0xFFFF5BB1u, 0x895CD7BEu, 0x6B901122u, 0xFD987193u, 0xA679438Eu, 0x49B40821u,
            0xF61E2562u, 0xC040B340u, 0x265E5A51u, 0xE9B6C7AAu, 0xD62F105Du, 0x02441453u, 0xD8A1E681u, 0xE7D3FBC8u,
            0x21E1CDE6u, 0xC33707D6u, 0xF4D50D87u, 0x455A14EDu, 0xA9E3E905u, 0xFCEFA3F8u, 0x676F02D9u, 0x8D2A4C8Au,
            0xFFFA3942u, 0x8771F681u, 0x6D9D6122u, 0xFDE5380Cu, 0xA4BEEA44u, 0x4BDECFA9u, 0xF6BB4B60u, 0xBEBFBC70u,
            0x289B7EC6u, 0xEAA127FAu, 0xD4EF3085u, 0x04881D05u, 0xD9D4D039u, 0xE6DB99E5u, 0x1FA27CF8u, 0xC4AC5665u,
            0xF4292244u, 0x432AFF97u, 0xAB9423A7u, 0xFC93A039u, 0x655B59C3u, 0x8F0CCC92u, 0xFFEFF47Du, 0x85845DD1u,
            0x6FA87E4Fu, 0xFE2CE6E0u, 0xA3014314u, 0x4E0811A1u, 0xF7537E82u, 0xBD3AF235u, 0x2AD7D2BBu, 0xEB86D391u
        ];

        uint s0 = 0xC74A2B01u, s1 = 0xE7C8AB8Fu, s2 = 0xD8BEDC4Eu, s3 = 0x7302A4C5u;
        uint[] buf = new uint[16];
        buf[4] = 0x80u;
        buf[14] = 0x80u;
        uint a = s0, b = s1, c = s2, d = s3;
        for (int i = 0; i < 64; i++)
        {
            uint f;
            int g;
            if (i < 16) { f = d ^ (b & (c ^ d)); g = i; }
            else if (i < 32) { f = c ^ (d & (b ^ c)); g = (5 * i + 1) & 0xF; }
            else if (i < 48) { f = b ^ c ^ d; g = (3 * i + 5) & 0xF; }
            else { f = c ^ (b | ~d); g = (7 * i) & 0xF; }
            uint t = d; d = c; c = b;
            b = unchecked(b + BitOperations.RotateLeft(unchecked(a + f + buf[g] + sine[i]), shifts[i >> 4, i & 3]));
            a = t;
        }
        s0 = unchecked(s0 + a); s1 = unchecked(s1 + b); s2 = unchecked(s2 + c); s3 = unchecked(s3 + d);
        uint[] md5 = [s2 ^ 0x45A76C2Fu, unchecked(s1 - 0x5BA17FCBu), s0 ^ 0x79ABE8ADu, unchecked(s3 - 0x1C08561Bu)];

        static byte[] BuildInverseTable(uint key, uint summand)
        {
            byte[] tbl = new byte[256];
            for (int i = 0; i < 256; i++) tbl[i] = (byte)i;
            for (int i = 0; i < 256; i++)
            {
                uint i0 = (key >> 16) & 0xFF, i1 = key & 0xFF;
                (tbl[i0], tbl[i1]) = (tbl[i1], tbl[i0]);
                i0 = (key >> 8) & 0xFF; i1 = key >> 24;
                (tbl[i0], tbl[i1]) = (tbl[i1], tbl[i0]);
                key = unchecked(summand + decoderFactor * BitOperations.RotateRight(key, 2));
            }
            byte[] inv = new byte[256];
            for (int i = 0; i < 256; i++) inv[tbl[i]] = (byte)i;
            return inv;
        }

        byte[] table = new byte[dirEntries.Length + fileEntries.Length];
        dirEntries.CopyTo(table, 0);
        fileEntries.CopyTo(table, dirEntries.Length);

        // Encrypt file entries (inverse of DecryptIndexEntry + DecodeWithTable 0x7E).
        uint seed = indexSeed;
        uint[] entryKey = [md5[0] ^ dirAddend[0], md5[1] ^ dirAddend[1], md5[2] ^ dirAddend[2], md5[3] ^ dirAddend[3]];
        for (int p = dirEntries.Length, word = 0; p + 4 <= table.Length; p += 4, word++)
        {
            uint plain = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(p, 4));
            uint enc = unchecked(BitOperations.RotateRight(unchecked(plain - 0x37A19E8Bu), 2) + seed) ^ entryKey[word & 3];
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(p, 4), enc);
            seed = unchecked(seed - 0x139FA9Bu);
        }
        byte[] invEntry = BuildInverseTable(0, md5[2]);
        for (int i = dirEntries.Length; i < table.Length; i++)
            table[i] = (byte)(invEntry[table[i]] ^ 0x7E);

        // Encrypt directory entries (inverse of DecryptIndexDirectory + DecodeWithTable 0x3A).
        seed = 0x76548AEFu;
        uint[] dirKey = [md5[0] ^ 0x76A3BF29u, md5[1], md5[2] ^ 0x10000000u, md5[3]];
        for (int p = 0, word = 0; p + 4 <= dirEntries.Length; p += 4, word++)
        {
            uint plain = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(p, 4));
            uint enc = unchecked(BitOperations.RotateRight(unchecked(plain + seed), 3) + 0x4A91C262u) ^ dirKey[word & 3];
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(p, 4), enc);
            seed = unchecked(seed + 0x10FB562Au);
        }
        byte[] invDir = BuildInverseTable(0, md5[1]);
        for (int i = 0; i < dirEntries.Length; i++)
            table[i] = (byte)(invDir[table[i]] ^ 0x3A);

        // Encrypt stage 1 (inverse of DecryptIndexStage1).
        const uint stageKey = 0x3795B39Au;
        uint[] secretKey = secret.Select(v => unchecked(v - stageKey)).ToArray();
        int shift = (int)(((stageKey >> 24) ^ (stageKey >> 16) ^ (stageKey >> 8) ^ stageKey ^ 0xB) & 0xF) + 7;
        for (int p = 0, si = 5; p + 4 <= table.Length; p += 4, si = (si + 1) % 24)
        {
            uint plain = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(p, 4));
            uint enc = unchecked(BitOperations.RotateLeft(unchecked(plain - 0x01010101u), shift) - indexAddend) ^ secretKey[si];
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(p, 4), enc);
        }

        byte[] header = new byte[0x40];
        header[0] = (byte)'C';
        header[1] = (byte)'P';
        header[2] = (byte)'Z';
        header[3] = (byte)('0' + version);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x04),
            (version < 6 ? -0x1C5AC27 : -0x1C5AC26) ^ 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x08),
            (version < 6 ? 0x37F298E7 : 0x37F298E8) ^ dirEntries.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x0C),
            (version < 6 ? 0x7A6F3A2C : 0x7A6F3A2D) ^ fileEntries.Length);
        System.Security.Cryptography.MD5.HashData(table).CopyTo(header, 0x10);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x20), version < 6 ? 0x43DE7C19u : 0x43DE7C1Au);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x24), version < 6 ? 0xCC65F415u : 0xCC65F416u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x28), version < 6 ? 0xD016A93Cu : 0xD016A93Du);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x2C), version < 6 ? 0x97A3BA9Au : 0x97A3BA9Bu);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x30), version < 6 ? 0xAE7D39BFu : 0xAE7D39B7u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x34), version < 6 ? 0xFB73A955u : 0xFB73A956u);
        if (version >= 6)
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x38), 0x37ACF832u);
        uint crc = 0x923A564Cu;
        for (int i = 0; i < 0x3C; i += 4)
            crc = unchecked(crc + BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(i, 4)));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x3C), crc);
        return [.. header, .. table, .. payload];
    }

    [Fact]
    public async Task Cpz5DecryptsIndexAndEntries()
    {
        const string cpz5Scheme =
            "{\"Version\":5,\"Cpz5Secret\":[100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,115,116,117,118,119,120,121,122,123]," +
            "\"Md5Variant\":\"Chrono\",\"DecoderFactor\":443820885,\"EntryInitKey\":625445138,\"EntrySubKey\":1546250363," +
            "\"EntryTailKey\":171,\"EntryKeyPos\":9,\"IndexSeed\":711314254,\"IndexAddend\":2018269538," +
            "\"IndexSubtrahend\":121,\"DirKeyAddend\":[0,1122867,0,874874725]}";
        byte[] payload = "hello cpz5!"u8.ToArray();
        byte[] dir = [.. I(0x18), .. I(1), .. I(0), .. I(0), .. "root\0\0\0\0"u8];
        byte[] files = [.. I(0x20), .. I(0), .. I(0), .. I(payload.Length), .. I(0), .. I(0), .. "a.txt\0\0\0"u8];
        byte[] cpz5 = BuildCpz6Unencrypted(dir, files, payload, version: 5);
        var format = new CmvsCpzArchiveFormat();
        await VerifyWithContext(format, cpz5, "a.txt", payload, With("cpz_scheme", cpz5Scheme));
    }

    [Fact]
    public async Task Cpz6RejectsTruncatedPs2aAndRecordOverflowingFileName()
    {
        const string cpz6Scheme =
            "{\"Version\":6,\"Cpz5Secret\":[100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,115,116,117,118,119,120,121,122,123]," +
            "\"Md5Variant\":\"Chrono\",\"DecoderFactor\":443820885,\"EntryInitKey\":625445138,\"EntrySubKey\":1546250363," +
            "\"EntryTailKey\":171,\"EntryKeyPos\":9,\"IndexSeed\":711314254,\"IndexAddend\":2018269538," +
            "\"IndexSubtrahend\":121,\"DirKeyAddend\":[0,1122867,0,874874725]}";
        var format = new CmvsCpzArchiveFormat();
        var ctx = With("cpz_scheme", cpz6Scheme);

        // H5: PS2A entry claims unpackedSize = 32 but ends after 2 bytes.
        byte[] dir1 = [.. I(0x18), .. I(1), .. I(0), .. I(0), .. "root\0\0\0\0"u8];
        byte[] ps2Payload = [.. "PS2A"u8, .. new byte[0x24], .. I(32), .. new byte[4], 0, 0];
        byte[] file1 = [.. I(0x20), .. I(0), .. I(0), .. I(ps2Payload.Length), .. I(0), .. I(0), .. "a.ps2\0\0\0"u8];
        byte[] cpzTrunc = BuildCpz6Unencrypted(dir1, file1, ps2Payload);
        using (var s = new MemoryBinarySource(cpzTrunc))
        {
            await using var session = (await format.OpenAsync("file.cpz", s, ctx)).Value;
            Assert.Equal(DiagnosticCode.MalformedData, (await session.OpenEntrySourceAsync(new(0), ctx)).Error?.Code);
        }

        // M4: entry 0 has entrySize = 0x1C with 4 non-NUL name bytes ("abcd") followed by entry 1 containing NULs.
        byte[] dir2 = [.. I(0x18), .. I(2), .. I(0), .. I(0), .. "root\0\0\0\0"u8];
        byte[] files2 =
        [
            .. I(0x1C), .. I(0), .. I(0), .. I(4), .. I(0), .. I(0), .. "abcd"u8,
            .. I(0x20), .. I(4), .. I(0), .. I(4), .. I(0), .. I(0), .. "ok.txt\0\0"u8
        ];
        byte[] cpzNoNul = BuildCpz6Unencrypted(dir2, files2, new byte[8]);
        await RejectWithContext(format, cpzNoNul, ctx, DiagnosticCode.ProtectedResource);
    }

    [Fact]
    public async Task Arc4UnpacksTsAndTzDirectoriesEntriesAndSegments()
    {
        var format = new CaramelBoxArc4ArchiveFormat();
        byte[] tsArc = BuildArc4("raw.txt", ["hello raw"u8.ToArray()], compressedDir: false);
        using (var source = new MemoryBinarySource(tsArc))
            Assert.False(format.Probe("a.bin", source, Default.Limits).IsProtected);
        await Verify(format, tsArc, "raw.txt", "hello raw"u8.ToArray());

        byte[] tzEntry = Convert.FromHexString("745a170000005a741100170034125adbec13b98eaa6d5f1a55230c6915e200");
        byte[] tzArc = BuildArc4("msg.txt", [tzEntry], compressedDir: true);
        await Verify(format, tzArc, "msg.txt", "hello world hello world"u8.ToArray());

        byte[] multiArc = BuildArc4("split.txt", ["first-"u8.ToArray(), "second"u8.ToArray()], compressedDir: true);
        await Verify(format, multiArc, "split.txt", "first-second"u8.ToArray());

        await Reject(format, tsArc[..47]);
        await Reject(format, tzArc, DiagnosticCode.ResourceLimitExceeded, new() { MaxIndexBytes = 4 });
        await Reject(format, tzArc, DiagnosticCode.ResourceLimitExceeded, new() { MaxEntryCount = 0 });
        await RejectPayload(format, tzArc, DiagnosticCode.ResourceLimitExceeded, new() { MaxExtractionBytes = 4 });

        byte[] bad = tzArc.ToArray();
        bad[54] = 0x7F; // corrupt tZ block signature
        await Reject(format, bad);

        byte[] truncatedEntry = BuildArc4("bad.txt", [tzEntry[..^1]], compressedDir: true);
        await RejectPayload(format, truncatedEntry);
    }

    private static byte[] Arc3(byte[] payload)
    {
        byte[] file = new byte[96 + payload.Length];
        "arc3"u8.CopyTo(file);
        file[7] = 2;
        file[11] = 32;
        file[15] = 2;
        file[27] = 1;
        file[31] = 8;
        file[32] = 4;
        "txta"u8.CopyTo(file.AsSpan(33));
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(72), payload.Length);
        payload.CopyTo(file, 96);
        return file;
    }

    [Fact]
    public async Task Arc3LongNamesAndIncrementedNamesUseDifferentPayloads()
    {
        byte[] table = [0xfb, .. "$$$longinfo"u8, .. new byte[6], 4, .. "txta"u8, 0, 0, 2, 255, 0, 0, 4];
        byte[] names = [.. I(1), .. I(0), .. I(6), .. "a.txt\0renamed.txt\0"u8];
        byte[] file = Arc3(names);
        Array.Resize(ref file, 225);
        file[31] = (byte)table.Length;
        table.CopyTo(file, 32);
        file[139] = file[203] = 1;
        file[160] = 6;
        file[224] = 7;
        var format = new CaramelBoxArc3ArchiveFormat();
        await Reject(format, file, DiagnosticCode.ResourceLimitExceeded, new() { MaxMetadataBytes = 5 });
        using var source = new MemoryBinarySource(file);
        await using var session = (await format.OpenAsync("data.bin", source, Default)).Value;
        var paths = new List<string>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) paths.Add(entry.OriginalName);
        Assert.Equal(new[] { "longinfo.$$$", "renamed.txt", "b.txt" }, paths);
        using var first = (await session.OpenEntrySourceAsync(new(1), Default)).Value;
        using var second = (await session.OpenEntrySourceAsync(new(2), Default)).Value;
        Assert.Equal((byte)6, first.ReadUInt8(0));
        Assert.Equal((byte)7, second.ReadUInt8(0));
    }

    [Fact]
    public async Task CancellationIsPropagatedBeforeReadingAnyHeader()
    {
        using var source = new MemoryBinarySource(Array.Empty<byte>());
        var cancelled = new OperationContext { CancellationToken = new CancellationToken(true) };
        IArchiveFormat[] formats = [new NexasPacArchiveFormat(), new CaramelBoxArc3ArchiveFormat(),
            new CaramelBoxArc4ArchiveFormat(), new CmvsCpzArchiveFormat(), new ShiinaRioWarcArchiveFormat()];
        foreach (var format in formats)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => format.OpenAsync("data.bin", source, cancelled).AsTask());
    }

    [Fact]
    public async Task Arc3ChecksLzeChunksAndOverlappingMatches()
    {
        var format = new CaramelBoxArc3ArchiveFormat();
        await Verify(format, Arc3("raw"u8.ToArray()), "a.txt", "raw"u8.ToArray());
        byte[] data = [.. "lz"u8, 0, 0, 0, 9, .. "ze"u8, 0, 9, .. Convert.FromHexString("230b131b3000")];
        byte[] file = Arc3(data);
        await Verify(format, file, "a.txt", "abcabcabc"u8.ToArray());
        await Reject(format, file[..^1]);
        await Reject(format, file, DiagnosticCode.ResourceLimitExceeded, new() { MaxIndexBytes = 7 });
        await RejectPayload(format, Arc3(data[..^1]));
        await RejectPayload(format, file, DiagnosticCode.ResourceLimitExceeded, new() { MaxMemoryCacheBytes = 8 });
        data[9] = 0;
        await RejectPayload(format, Arc3(data));
        file[32] = 0xff;
        await Reject(format, file);
        file = Arc3([]);
        I(-1).CopyTo(file, 8);
        I(-1).CopyTo(file, 24);
        await Reject(format, file);
    }

    [Fact]
    public async Task NexasPacWithDirectoryCollisionIsNotClaimedByDigitalWorks()
    {
        var archives = new List<IArchiveFormat>();
        ClassicEngineRegistration.Register(archives.Add, _ => { }, _ => { });

        // 100 raw NeXAS records: DigitalWorks would read the NeXAS count as a UTF-16 name
        // offset and the 4 byte method field as its entry count.
        const int count = 100;
        const int stride = 44;
        int dataOffset = 12 + count * stride;
        byte[] directory = new byte[count * stride];
        for (int i = 0; i < count; i++)
        {
            Encoding.ASCII.GetBytes($"entry{i:D3}_0123456789abcdef012345").CopyTo(directory, i * stride);
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(i * stride + 32), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(i * stride + 36), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(i * stride + 40), 1);
        }
        byte[] file = [.. "PAC\0"u8, .. I(count), .. I(4), .. directory, (byte)'x'];
        using var source = new MemoryBinarySource(file);
        IArchiveFormat format = Assert.Single(archives, a => a.Probe("Face.pac", source, Default.Limits).IsMatch);
        Assert.Equal("archive.nexas.pac", format.FormatId);
        var opened = await format.OpenAsync("Face.pac", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default)) entries.Add(entry);
        Assert.Equal(count, entries.Count);
        using var entrySource = (await session.OpenEntrySourceAsync(entries[0].Id, Default)).Value;
        Assert.Equal("x"u8.ToArray(), await entrySource.ReadAllBytesBoundedAsync(16));
    }
}
