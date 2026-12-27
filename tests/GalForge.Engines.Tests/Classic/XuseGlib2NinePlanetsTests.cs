using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;
using Xunit;

namespace GalForge.Engines.Tests.Classic;

public sealed class XuseGlib2NinePlanetsTests
{
    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(
        932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    private static readonly byte[] MinimalPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    private static async Task<Dictionary<string, byte[]>> ExtractAllAsync(IArchiveSession session, OperationContext context)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var entry in session.EnumerateEntriesAsync(context))
        {
            var opened = await session.OpenEntrySourceAsync(entry.Id, context);
            Assert.True(opened.IsSuccess, $"Failed to open entry '{entry.NormalizedPath}': {opened.Error?.Message}");
            using var src = opened.Value;
            result[entry.NormalizedPath] = src.ReadBytesAt(0, checked((int)src.Length));
        }
        return result;
    }

    private static ushort Crc16Xmodem(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }

    private static void WriteCrc16BE(List<byte> target, int startOffset)
    {
        var buf = new byte[target.Count - startOffset];
        target.CopyTo(startOffset, buf, 0, buf.Length);
        ushort crc = Crc16Xmodem(buf);
        target.Add((byte)(crc >> 8));
        target.Add((byte)(crc & 0xFF));
    }

    private static byte[] BuildXarc(params (byte[] Tag, string Name, byte[] Data)[] entries)
    {
        var header = new List<byte>();
        header.AddRange("XARC"u8.ToArray());
        var cntBuf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(cntBuf, (uint)entries.Length);
        header.AddRange(cntBuf);
        int offsetsPos = header.Count;
        header.AddRange(new byte[entries.Length * 4]);
        int headerEnd = header.Count + 2;

        var body = new List<byte>();
        var offBuf = new byte[4];
        for (int i = 0; i < entries.Length; i++)
        {
            var (tag, name, data) = entries[i];
            BinaryPrimitives.WriteUInt32LittleEndian(offBuf, (uint)(headerEnd + body.Count));
            for (int j = 0; j < 4; j++) header[offsetsPos + i * 4 + j] = offBuf[j];

            int entryStart = body.Count;
            body.AddRange(tag);
            // SYSTEMTIME fields: 2024-05-06 12:34:56.789
            ushort[] ts = [2024, 5, 6, 12, 34, 56, 789, 0];
            var tsBuf = new byte[16];
            for (int j = 0; j < ts.Length; j++) BinaryPrimitives.WriteUInt16LittleEndian(tsBuf.AsSpan(j * 2), ts[j]);
            body.AddRange(tsBuf);

            byte[] nameBytes = Sjis.GetBytes(name);
            var lenBuf = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)nameBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf.AsSpan(4), (uint)data.Length);
            body.AddRange(lenBuf);

            foreach (byte b in nameBytes)
                body.Add((byte)((b >> 4) | (b << 4)));
            WriteCrc16BE(body, entryStart);

            int dataStart = body.Count;
            body.AddRange(data);
            WriteCrc16BE(body, dataStart);
        }

        WriteCrc16BE(header, 0);
        header.AddRange(body);
        return [.. header];
    }

    private static byte[] DeriveGaf4Key(ReadOnlySpan<byte> input)
    {
        int n = input.Length;
        ushort h = 0;
        for (int i = 0; i < n; i++)
            h = unchecked((ushort)((unchecked((ushort)((sbyte)input[i] + i)) ^ h) + n));
        int keyTotal = (h & 0xFF) + 0x40;
        for (int i = 0; i < n; i++)
            h = unchecked((ushort)(h + (sbyte)input[i]));
        var key = new byte[keyTotal];
        byte bl = (byte)(h & 0x0F);
        key[0] = bl;
        key[1] = (byte)(h >> 8);
        key[2] = 0x46;
        key[3] = 0x88;
        for (int i = 4; i < keyTotal - 1; i++)
        {
            byte dl = unchecked((byte)((input[i % n] ^ bl) + i));
            bl = unchecked((byte)(bl + dl));
            key[i] = bl;
        }
        return key;
    }

    private static (int Pad0, int Pad1) ComputeGaf4Pads(ReadOnlySpan<byte> keyWithNul)
    {
        uint s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        int i = 0;
        while (i + 1 < keyWithNul.Length)
        {
            uint a = keyWithNul[i];
            uint b = keyWithNul[i + 1];
            s3 = unchecked(s3 + a);
            s0 = unchecked(s0 - a);
            s2 = unchecked(s2 + b);
            s1 = unchecked(s1 - b);
            i += 2;
        }
        uint edi = 0x200u, esi = 0x200u;
        if (i < keyWithNul.Length)
        {
            uint last = keyWithNul[i];
            edi = unchecked(last + 0x200u);
            esi = unchecked(0x200u - last);
        }
        esi = unchecked(esi + s0 + s1);
        edi = unchecked(edi + s2 + s3);
        foreach (byte b in keyWithNul)
        {
            edi = System.Numerics.BitOperations.RotateRight(b ^ edi, 1);
            esi = System.Numerics.BitOperations.RotateRight(esi, b & 0x1F);
        }
        foreach (byte b in keyWithNul)
        {
            edi = System.Numerics.BitOperations.RotateRight(b ^ edi, 1);
            esi = System.Numerics.BitOperations.RotateRight((~((uint)b)) ^ esi, 1);
        }
        return ((int)(edi % 0x401u), (int)(esi % 0x401u));
    }

    private static byte[] BuildGaf4(
        string keyFilename,
        string title,
        ushort version,
        params (string Tag, byte[] Payload)[][] entries)
    {
        byte[] fkey = DeriveGaf4Key(Sjis.GetBytes(keyFilename.ToLowerInvariant()));
        byte[] titleBytes = Sjis.GetBytes(title);
        byte[] ckey = DeriveGaf4Key(titleBytes);
        byte[] ck = ckey[..^1];
        (int pad0, int pad1) = ComputeGaf4Pads(fkey);

        var buf = new List<byte>();
        buf.AddRange("GAF4"u8.ToArray());
        var verBuf = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(verBuf, version);
        buf.AddRange(verBuf);

        var titleField = new byte[0x40];
        titleBytes.CopyTo(titleField, 0);
        // Trailing non-zero garbage after NUL verifies CRC covers the whole 64-byte slot.
        if (titleBytes.Length + 2 < titleField.Length)
            titleField[titleBytes.Length + 1] = 0xAB;
        buf.AddRange(titleField);

        var cntBuf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(cntBuf, (uint)entries.Length);
        buf.AddRange(cntBuf);

        for (int i = 0; i < pad0; i++) buf.Add((byte)(i * 3));
        int tableBase = buf.Count;
        buf.AddRange(new byte[entries.Length * 4]);
        for (int i = 0; i < pad1; i++) buf.Add((byte)(i * 5 + 1));
        int headerEnd = buf.Count + 2;
        buf.AddRange([0, 0]);

        var mask = new byte[entries.Length * 4];
        for (int i = 0; i < mask.Length; i++)
        {
            byte bl = unchecked((byte)(fkey[i % fkey.Length] + i));
            mask[i] = unchecked((byte)((fkey[(i + 1) % fkey.Length] ^ bl) + entries.Length));
        }
        int mlen = mask.Length - 1;

        var rawOffsets = new uint[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            rawOffsets[i] = (uint)buf.Count;
            var dset = new byte[8];
            "DSET"u8.CopyTo(dset);
            BinaryPrimitives.WriteUInt32LittleEndian(dset.AsSpan(4), (uint)entries[i].Length);
            AppendGaf4EncryptedWithCrc(buf, dset, ck);

            foreach (var (tag, payload) in entries[i])
            {
                var ch = new byte[8];
                Encoding.ASCII.GetBytes(tag, ch.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(ch.AsSpan(4), (uint)payload.Length);
                AppendGaf4EncryptedWithCrc(buf, ch, ck);

                int startPos = buf.Count;
                for (int j = 0; j < payload.Length; j++)
                    buf.Add((byte)(payload[j] ^ ck[(startPos + j) % ck.Length]));
            }
        }

        var offBuf = new byte[4];
        for (int i = 0; i < rawOffsets.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(offBuf, rawOffsets[i]);
            int edi = tableBase + i * 4;
            for (int j = 0; j < 4; j++)
                buf[edi + j] = (byte)(offBuf[j] ^ mask[(edi + j) % mlen]);
        }

        byte[] full = [.. buf];
        ushort hdrCrc = Crc16Xmodem(full.AsSpan(0, headerEnd - 2));
        full[headerEnd - 2] = (byte)(hdrCrc >> 8);
        full[headerEnd - 1] = (byte)(hdrCrc & 0xFF);
        return full;
    }

    private static void AppendGaf4EncryptedWithCrc(List<byte> buf, ReadOnlySpan<byte> plain8, byte[] ck)
    {
        int start = buf.Count;
        var enc = new byte[8];
        for (int j = 0; j < 8; j++)
            enc[j] = (byte)(plain8[j] ^ ck[(start + j) % ck.Length]);
        ushort crc = Crc16Xmodem(enc);
        buf.AddRange(enc);
        buf.Add((byte)(crc >> 8));
        buf.Add((byte)(crc & 0xFF));
    }

    private static byte[] BuildNinePlanetsDat(
        int baseOffset,
        byte[] key,
        params (string Name, byte[] Data, byte Prefix, uint Flags, uint Reserved)[] entries)
    {
        var plain = new List<byte>();
        plain.AddRange(new byte[0x24]);
        "ARCHIVE\0"u8.CopyTo(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(plain)[..8]);
        var u32 = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0x24u);
        for (int i = 0; i < 4; i++) plain[0x0C + i] = u32[i];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0x114u);
        for (int i = 0; i < 4; i++) plain[0x14 + i] = u32[i];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)entries.Length);
        for (int i = 0; i < 4; i++) plain[0x20 + i] = u32[i];

        var index = new List<byte>();
        for (int i = 0; i < entries.Length; i++)
        {
            var (name, data, prefix, flags, reserved) = entries[i];
            uint relOff = (uint)plain.Count;
            plain.AddRange(data);

            var rec = new byte[0x114];
            rec[0] = prefix;
            byte[] nameBytes = Sjis.GetBytes(name);
            nameBytes.CopyTo(rec, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x104), flags);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x108), relOff);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x10C), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0x110), reserved);
            index.AddRange(rec);
        }

        uint idxRel = (uint)plain.Count;
        BinaryPrimitives.WriteUInt32LittleEndian(u32, idxRel);
        for (int i = 0; i < 4; i++) plain[0x10 + i] = u32[i];
        plain.AddRange(index);

        var file = new byte[baseOffset + plain.Count];
        for (int i = 0; i < baseOffset; i++) file[i] = (byte)(0x41 + (i % 26));
        for (int i = 0; i < plain.Count; i++) file[baseOffset + i] = (byte)(plain[i] ^ key[i & 7]);
        return file;
    }

    private sealed class TrackingBinarySource(byte[] data) : IBinarySource
    {
        private readonly MemoryBinarySource _inner = new(data);
        public long TotalBytesRead { get; private set; }
        public long Length => _inner.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            int read = _inner.ReadAt(offset, destination);
            TotalBytesRead += read;
            return read;
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public IBinarySource Slice(long offset, long length) => _inner.Slice(offset, length);
        public Stream OpenRead() => new BinarySourceReadStream(this);
        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    [Fact]
    public async Task Xarc_RoundTripsBothDataTagsJapaneseNamesEmptyAndDuplicates()
    {
        byte[] payload1 = [1, 2, 3, 4, 5];
        byte[] payload2 = [9, 8, 7];
        byte[] arc = BuildXarc(
            ("DATA \0\0\0"u8.ToArray(), "画像\\背景.png", payload1),
            ("DATA  \0\0"u8.ToArray(), "画像\\背景.png", payload2),
            ("DATA \0\0\0"u8.ToArray(), "empty.bin", []));

        var fmt = new XuseXarcArchiveFormat();
        using var src = new TrackingBinarySource(arc);
        Assert.True(fmt.Probe("env.arc", src, Default.Limits).IsMatch);

        var opened = await fmt.OpenAsync("env.arc", src, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var files = await ExtractAllAsync(session, Default);
        Assert.Equal(3, files.Count);
        Assert.Equal(payload1, files["画像/背景.png"]);
        Assert.Equal(payload2, files["画像/背景_2.png"]);
        Assert.Empty(files["empty.bin"]);
    }

    [Fact]
    public async Task Xarc_RejectsCorruptCrcUnsafePathLimitsProbeAndCancellation()
    {
        var fmt = new XuseXarcArchiveFormat();
        byte[] valid = BuildXarc(("DATA \0\0\0"u8.ToArray(), "a.bin", [1, 2, 3, 4]));

        // MaxProbeBytes = 1
        using (var src = new TrackingBinarySource(valid))
        {
            Assert.False(fmt.Probe("a.arc", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1);
        }

        // False positive
        using (var junk = new MemoryBinarySource("NOT_XARC_DATA_0000"u8.ToArray()))
            Assert.False(fmt.Probe("a.arc", junk, Default.Limits).IsMatch);

        // Corrupt header CRC
        byte[] badHdr = (byte[])valid.Clone();
        badHdr[12] ^= 0xFF;
        using (var src = new MemoryBinarySource(badHdr))
            Assert.False((await fmt.OpenAsync("a.arc", src, Default)).IsSuccess);

        // Corrupt payload CRC
        byte[] badData = (byte[])valid.Clone();
        badData[^3] ^= 0xFF;
        using (var src = new MemoryBinarySource(badData))
        {
            await using var session = (await fmt.OpenAsync("a.arc", src, Default)).Value;
            var res = await session.OpenEntrySourceAsync(new ArchiveEntryId(0), Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Unsafe paths
        foreach (string unsafePath in new[] { "../evil.bin", "C:\\evil.bin", "/root.bin", "a\x01b.bin" })
        {
            byte[] badPath = BuildXarc(("DATA \0\0\0"u8.ToArray(), unsafePath, [1]));
            using var src = new MemoryBinarySource(badPath);
            Assert.False((await fmt.OpenAsync("a.arc", src, Default)).IsSuccess);
        }

        // ResourceLimits & Cancellation
        using (var src = new MemoryBinarySource(valid))
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await fmt.OpenAsync("a.arc", src, new() { Limits = new() { MaxIndexBytes = 4 } })).Error?.Code);
        using (var src = new MemoryBinarySource(valid))
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await fmt.OpenAsync("a.arc", src, new() { Limits = new() { MaxMemoryCacheBytes = 4 } })).Error?.Code);

        using (var src = new MemoryBinarySource(valid))
        {
            await using var session = (await fmt.OpenAsync("a.arc", src, Default)).Value;
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), new() { Limits = new() { MaxExtractionBytes = 2 } })).Error?.Code);
        }

        using (var src = new MemoryBinarySource(valid))
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await fmt.OpenAsync("a.arc", src, new() { CancellationToken = cts.Token }));
        }
    }

    [Fact]
    public async Task Gaf4_RoundTripsGenericAndMixedCaseTitlesExalAndRenameKey()
    {
        var fmt = new XuseGafArchiveFormat();

        byte[] pictPayload = [0, 0, 0, 0, .. MinimalPng];
        byte[] exalPayload = [0, 0, 0, 0, .. MinimalPng];
        byte[] customPayload = [0xAA, 0xBB, 0xCC];
        byte[] gaf = BuildGaf4(
            "bu0000.004", // interior NUL byte exists in this key schedule (matches real sample behavior)
            "Farthest",
            0x0300,
            [
                ("PICT", pictPayload),
                ("EXAL", exalPayload),
                ("META", customPayload),
                ("FTAG", Sjis.GetBytes("立ち絵\\背景01.png"))
            ]);

        using (var src = new MemoryBinarySource(gaf))
        {
            Assert.True(fmt.Probe("bu0000.004", src, Default.Limits).IsMatch);
            await using var session = (await fmt.OpenAsync("bu0000.004", src, Default)).Value;
            var files = await ExtractAllAsync(session, Default);
            Assert.Equal(3, files.Count);
            Assert.Equal(MinimalPng, files["立ち絵/背景01.png"]);
            Assert.Equal(MinimalPng, files["立ち絵/背景01.exal.png"]);
            Assert.Equal(customPayload, files["立ち絵/背景01.meta"]);
        }

        // Rename without key fails; with xuse_gaf_key succeeds.
        using (var src = new MemoryBinarySource(gaf))
            Assert.False((await fmt.OpenAsync("renamed.004", src, Default)).IsSuccess);

        using (var src = new MemoryBinarySource(gaf))
        {
            var withKey = await fmt.OpenAsync("renamed.004", src, With("xuse_gaf_key", "bu0000.004"));
            Assert.True(withKey.IsSuccess, withKey.Error?.Message);
            await using var s = withKey.Value;
            Assert.Equal(MinimalPng, (await ExtractAllAsync(s, Default))["立ち絵/背景01.png"]);
        }

        // Lowercase title ("generic") also works.
        byte[] generic = BuildGaf4(
            "LensFlare.004",
            "generic",
            0x0300,
            [("PICT", pictPayload), ("FTAG", Sjis.GetBytes("flare01.png"))]);
        using var gSrc = new MemoryBinarySource(generic);
        await using var gSession = (await fmt.OpenAsync("LensFlare.004", gSrc, Default)).Value;
        Assert.Equal(MinimalPng, (await ExtractAllAsync(gSession, Default))["flare01.png"]);
    }

    [Fact]
    public async Task Gaf4_RejectsBadVersionBadCrcUnsafeFtagLimitsProbeAndCancellation()
    {
        var fmt = new XuseGafArchiveFormat();
        byte[] pictPayload = [0, 0, 0, 0, .. MinimalPng];

        // Bad version
        byte[] badVer = BuildGaf4("a.004", "Test", 0x0200, [("PICT", pictPayload), ("FTAG", Sjis.GetBytes("a.png"))]);
        using (var src = new MemoryBinarySource(badVer))
            Assert.False(fmt.Probe("a.004", src, Default.Limits).IsMatch);

        // False positive
        using (var junk = new MemoryBinarySource(new byte[128]))
            Assert.False(fmt.Probe("a.004", junk, Default.Limits).IsMatch);

        byte[] valid = BuildGaf4("a.004", "Test", 0x0300, [("PICT", pictPayload), ("FTAG", Sjis.GetBytes("a.png"))]);
        using (var src = new TrackingBinarySource(valid))
        {
            Assert.False(fmt.Probe("a.004", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1);
        }

        // Corrupt header CRC
        byte[] badCrc = (byte[])valid.Clone();
        badCrc[0x4A] ^= 0xFF;
        using (var src = new MemoryBinarySource(badCrc))
            Assert.False((await fmt.OpenAsync("a.004", src, Default)).IsSuccess);

        // Unsafe FTAG path
        byte[] evil = BuildGaf4("a.004", "Test", 0x0300, [("PICT", pictPayload), ("FTAG", Sjis.GetBytes("../escape.png"))]);
        using (var src = new MemoryBinarySource(evil))
            Assert.False((await fmt.OpenAsync("a.004", src, Default)).IsSuccess);

        // Limits & Cancellation
        using (var src = new MemoryBinarySource(valid))
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await fmt.OpenAsync("a.004", src, new() { Limits = new() { MaxIndexBytes = 16 } })).Error?.Code);
        using (var src = new MemoryBinarySource(valid))
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await fmt.OpenAsync("a.004", src, new() { Limits = new() { MaxMemoryCacheBytes = 16 } })).Error?.Code);

        using (var src = new MemoryBinarySource(valid))
        {
            await using var session = (await fmt.OpenAsync("a.004", src, Default)).Value;
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), new() { Limits = new() { MaxExtractionBytes = 4 } })).Error?.Code);
        }

        using (var src = new MemoryBinarySource(valid))
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await fmt.OpenAsync("a.004", src, new() { CancellationToken = cts.Token }));
        }
    }

    [Fact]
    public async Task Gaf4_H6_EnforcesMaxEntryCountAcrossMultiChunkDsets()
    {
        var fmt = new XuseGafArchiveFormat();
        byte[] pictPayload = [0, 0, 0, 0, .. MinimalPng];
        byte[] exalPayload = [0, 0, 0, 0, .. MinimalPng];
        // 2 DSET records emitting 4 items total (PICT + EXAL each).
        byte[] gaf = BuildGaf4(
            "multi.004",
            "Test",
            0x0300,
            [("PICT", pictPayload), ("EXAL", exalPayload), ("FTAG", Sjis.GetBytes("a.png"))],
            [("PICT", pictPayload), ("EXAL", exalPayload), ("FTAG", Sjis.GetBytes("b.png"))]);

        using var src = new MemoryBinarySource(gaf);
        var res = await fmt.OpenAsync("multi.004", src, new() { Limits = new() { MaxEntryCount = 3 } });
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
    }

    [Fact]
    public void XuseSupport_O1_DeduplicatePathHandlesManyDuplicatesAndPreexistingSuffix()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();

        // Pre-seed _2 and _5 to ensure no collision even with skipped suffixes.
        results.Add(XuseSupport.DeduplicatePath("cg/pic.png", used, nextSuffix));
        results.Add(XuseSupport.DeduplicatePath("cg/pic_2.png", used, nextSuffix));
        results.Add(XuseSupport.DeduplicatePath("cg/pic_5.png", used, nextSuffix));

        for (int i = 0; i < 200; i++)
            results.Add(XuseSupport.DeduplicatePath("cg/pic.png", used, nextSuffix));

        Assert.Equal(203, results.Count);
        Assert.Equal(results.Count, results.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("cg/pic.png", results[0]);
        Assert.Equal("cg/pic_2.png", results[1]);
        Assert.Equal("cg/pic_5.png", results[2]);
        Assert.Equal("cg/pic_3.png", results[3]);
        Assert.Equal("cg/pic_4.png", results[4]);
        Assert.Equal("cg/pic_6.png", results[5]);
    }

    [Fact]
    public async Task Glib2G2_RejectsInvalidAndTruncatedHeaders()
    {
        var fmt = new Glib2G2ArchiveFormat();
        var data = new byte[0x80];

        using var src = new TrackingBinarySource(data);
        Assert.False(fmt.Probe("scenario.g2", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
        Assert.True(src.TotalBytesRead <= 1);
        Assert.False(fmt.Probe("scenario.g2", src, new ResourceLimits { MaxProbeBytes = 19 }).IsMatch);
        Assert.True(src.TotalBytesRead <= 19);
        Assert.False(fmt.Probe("scenario.g2", src, Default.Limits).IsMatch);
        Assert.False(fmt.Probe("scenario.bin", src, Default.Limits).IsMatch);

        var opened = await fmt.OpenAsync("scenario.g2", src, Default);
        Assert.False(opened.IsSuccess);

        using var tooShort = new MemoryBinarySource(new byte[0x20]);
        Assert.False(fmt.Probe("scenario.g2", tooShort, Default.Limits).IsMatch);
    }

    [Theory]
    [InlineData(0x08)]
    [InlineData(0x10)]
    [InlineData(0x46)]
    [InlineData(0x51)]
    public async Task NinePlanetsDat_RoundTripsAllObservedBaseOffsets(int baseOffset)
    {
        byte[] key = [0xD8, 0x61, 0x00, 0x00, 0x46, 0x16, 0x00, 0x00];
        byte[] oddPayload = Enumerable.Range(0, 37).Select(i => (byte)(i * 7 + 3)).ToArray();
        byte[] dat = BuildNinePlanetsDat(
            baseOffset,
            key,
            ("BG01 屋敷外観.png", MinimalPng, 0, 0, 0),
            ("audio/test.ogg", oddPayload, 0, 0, 0));

        var fmt = new NinePlanetsDatArchiveFormat();
        using var src = new TrackingBinarySource(dat);
        Assert.True(fmt.Probe("GRP.dat", src, Default.Limits).IsMatch);
        Assert.True(src.TotalBytesRead <= 256);

        await using var session = (await fmt.OpenAsync("GRP.dat", src, Default)).Value;
        var files = await ExtractAllAsync(session, Default);
        Assert.Equal(2, files.Count);
        Assert.Equal(MinimalPng, files["BG01 屋敷外観.png"]);
        Assert.Equal(oddPayload, files["audio/test.ogg"]);

        // Random access mid-stream read preserves XOR alignment.
        using var entrySrc = (await session.OpenEntrySourceAsync(new ArchiveEntryId(1), Default)).Value;
        Assert.Equal(oddPayload[11..26], entrySrc.ReadBytesAt(11, 15));
    }

    [Fact]
    public async Task NinePlanetsDat_RejectsFalsePositivesUnsafePathsTruncatedLimitsAndCancellation()
    {
        var fmt = new NinePlanetsDatArchiveFormat();
        byte[] key = [0xA7, 0x5B, 0x00, 0x00, 0x21, 0x25, 0x00, 0x00];
        byte[] valid = BuildNinePlanetsDat(0x10, key, ("ok.png", MinimalPng, 0, 0, 0));

        // MaxProbeBytes = 1 and below baseOffset + 0x24
        using (var src = new TrackingBinarySource(valid))
        {
            Assert.False(fmt.Probe("grp.dat", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1);
            Assert.False(fmt.Probe("grp.dat", src, new ResourceLimits { MaxProbeBytes = 0x2B }).IsMatch);
            Assert.True(src.TotalBytesRead <= 0x2B);
        }

        // False positive random bytes & truncated file (fails exact EOF invariant)
        using (var junk = new MemoryBinarySource(Enumerable.Range(0, 512).Select(i => (byte)i).ToArray()))
            Assert.False(fmt.Probe("random.dat", junk, Default.Limits).IsMatch);
        using (var trunc = new MemoryBinarySource(valid[..^1]))
            Assert.False(fmt.Probe("grp.dat", trunc, Default.Limits).IsMatch);

        // Unsafe path
        byte[] unsafeDat = BuildNinePlanetsDat(0x08, key, ("../evil.png", [1, 2, 3], 0, 0, 0));
        using (var src = new MemoryBinarySource(unsafeDat))
            Assert.False((await fmt.OpenAsync("grp.dat", src, Default)).IsSuccess);

        // Non-zero flags rejected
        byte[] badFlag = BuildNinePlanetsDat(0x08, key, ("ok.png", [1, 2, 3], 0, 1, 0));
        using (var src = new MemoryBinarySource(badFlag))
            Assert.False((await fmt.OpenAsync("grp.dat", src, Default)).IsSuccess);

        // ResourceLimits & Cancellation
        using (var src = new MemoryBinarySource(valid))
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await fmt.OpenAsync("grp.dat", src, new() { Limits = new() { MaxIndexBytes = 16 } })).Error?.Code);
        using (var src = new MemoryBinarySource(valid))
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await fmt.OpenAsync("grp.dat", src, new() { Limits = new() { MaxMemoryCacheBytes = 16 } })).Error?.Code);

        using (var src = new MemoryBinarySource(valid))
        {
            await using var session = (await fmt.OpenAsync("grp.dat", src, Default)).Value;
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded,
                (await session.OpenEntrySourceAsync(new ArchiveEntryId(0), new() { Limits = new() { MaxExtractionBytes = 8 } })).Error?.Code);
        }

        using (var src = new MemoryBinarySource(valid))
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await fmt.OpenAsync("grp.dat", src, new() { CancellationToken = cts.Token }));
        }
    }
}
