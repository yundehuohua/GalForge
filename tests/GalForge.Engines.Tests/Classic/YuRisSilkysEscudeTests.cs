using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class YuRisSilkysEscudeTests
{
    private static readonly Encoding Gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(54936)!;

    private static readonly byte[] YpfSwap04 =
    [
        0x0C, 0x10, 0x11, 0x19, 0x1C, 0x1E,
        0x09, 0x0B, 0x0D, 0x13, 0x15, 0x1B,
        0x20, 0x23, 0x26, 0x29, 0x2C, 0x2F, 0x2E, 0x32
    ];

    private static readonly byte[] YpfSwap1F4 =
    [
        0x03, 0x0A, 0x06, 0x35,
        0x0C, 0x10, 0x11, 0x18, 0x1C, 0x1E,
        0x09, 0x0B, 0x0D, 0x13, 0x15, 0x1B,
        0x20, 0x23, 0x26, 0x29, 0x2C, 0x2F, 0x14, 0x2E
    ];

    private static byte SwapByte(byte[] table, byte value)
    {
        int idx = Array.IndexOf(table, value);
        if (idx < 0) return value;
        return (idx & 1) != 0 ? table[idx - 1] : table[idx + 1];
    }

    private static byte[] BuildYpf(
        uint version,
        byte[] swapTable,
        byte nameKey,
        bool extraHeader4,
        bool dirSizeIncludesHeader,
        params (string Name, byte[] Plain, bool Packed, Encoding? Encoding)[] entries)
    {
        var indexRecords = new List<(byte[] EncName, byte[] Payload, uint Unpacked, bool Packed)>();
        int indexSize = 0;
        int tailSize = 0x12 + (extraHeader4 ? 4 : 0);

        foreach (var (name, plain, packed, enc) in entries)
        {
            byte[] nameBytes = (enc ?? Encoding.ASCII).GetBytes(name);
            for (int i = 0; i < nameBytes.Length; i++)
                nameBytes[i] ^= nameKey;

            byte[] payload = packed ? Z(plain) : plain;
            indexRecords.Add((nameBytes, payload, (uint)plain.Length, packed));
            indexSize += 5 + nameBytes.Length + tailSize;
        }

        int dataOffset = 32 + indexSize;
        int headerDirSize = dirSizeIncludesHeader ? dataOffset : indexSize;
        var outBuf = new List<byte>();
        outBuf.AddRange("YPF\0"u8.ToArray());
        outBuf.AddRange(BitConverter.GetBytes(version));
        outBuf.AddRange(BitConverter.GetBytes(entries.Length));
        outBuf.AddRange(BitConverter.GetBytes(headerDirSize));
        outBuf.AddRange(new byte[16]);

        int cursor = dataOffset;
        foreach (var rec in indexRecords)
        {
            outBuf.AddRange(BitConverter.GetBytes(0x12345678u)); // name hash
            outBuf.Add((byte)(SwapByte(swapTable, (byte)rec.EncName.Length) ^ 0xFF));
            outBuf.AddRange(rec.EncName);
            outBuf.Add(0); // file type
            outBuf.Add((byte)(rec.Packed ? 1 : 0));
            outBuf.AddRange(BitConverter.GetBytes(rec.Unpacked));
            outBuf.AddRange(BitConverter.GetBytes((uint)rec.Payload.Length));
            if (extraHeader4)
                outBuf.AddRange(BitConverter.GetBytes((ulong)cursor));
            else
                outBuf.AddRange(BitConverter.GetBytes((uint)cursor));
            outBuf.AddRange(BitConverter.GetBytes(0u)); // checksum
            cursor += rec.Payload.Length;
        }

        foreach (var rec in indexRecords)
            outBuf.AddRange(rec.Payload);

        return outBuf.ToArray();
    }

    [Fact]
    public async Task ChsUsesVerifiedScriptBoundariesForStaleSizes()
    {
        byte[] script = [.. "SCRE"u8, .. L(0), .. I(20), .. I(20), 12, 0, 50, 0, 0, 0, 10, 23, 0];
        var file = BuildSilkysArc(("A.SCRIPT", script, false, null), ("B.SCRIPT", script, false, null));
        int p = 4;
        foreach (uint extra in new uint[] { 5, 288 })
        {
            p += 1 + file[p];
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(p), (uint)script.Length + extra);
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(p + 4), (uint)script.Length + extra);
            p += 12;
        }
        var format = new SilkysArcArchiveFormat();
        var map = await OpenAllAsync(format, "patch.chs", file);
        Assert.Equal(script, map["A.SCRIPT"]);
        Assert.Equal(script, map["B.SCRIPT"]);
        using var arc = new MemoryBinarySource(file);
        Assert.False((await format.OpenAsync("patch.arc", arc, Default)).IsSuccess);
        foreach (int at in new[] { p, p + 16, p + script.Length - 1, p + script.Length, file.Length - 1 })
        {
            byte[] corrupt = file.ToArray();
            corrupt[at] ^= 1;
            using var bad = new MemoryBinarySource(corrupt);
            Assert.False((await format.OpenAsync("patch.chs", bad, Default)).IsSuccess);
        }
    }

    [Fact]
    public async Task ChsEmptyRecordsCannotTruncateScripts()
    {
        byte[] frame = [.. "SCRE"u8, .. L(0), .. I(20), .. I(20), 0, 50, 0, 0, 0, 10, 23, 0];
        byte[] payload = [.. frame, .. frame];
        var file = BuildSilkysArc(("A.SCRIPT", payload, false, null), ("B.SCRIPT", [], false, null),
            ("C.SCRIPT", [], false, null));
        int start = file.Length - payload.Length;
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(start - 25), (uint)(start + frame.Length));
        var map = await OpenAllAsync(new SilkysArcArchiveFormat(), "test.chs", file);
        Assert.Equal(payload, map["A.SCRIPT"]);
        Assert.Empty(map["B.SCRIPT"]);
        Assert.Empty(map["C.SCRIPT"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public void ChsDoesNotTrustOversizedRecordsWithoutScriptHeader(int length)
    {
        var file = BuildSilkysArc(("A.SCRIPT", new byte[length], false, null));
        file.AsSpan(13, 8).Fill(255);
        using var src = new CountingBinarySource(file);
        Assert.False(new SilkysArcArchiveFormat().Probe("a.chs", src, new() { MaxProbeBytes = 29 }).IsMatch);
        Assert.True(src.TotalBytesRead <= 29);
    }

    private static byte[] EncodeSilkysName(string name, Encoding? encoding = null)
    {
        byte[] raw = (encoding ?? Encoding.ASCII).GetBytes(name);
        for (int i = 0; i < raw.Length; i++)
            raw[i] = (byte)(raw[i] - (raw.Length - i));
        return raw;
    }

    // Minimal valid Okumura/Ai6Win LZSS encoder (ring 0x1000, init 0x0FEE, bit 1=literal, bit 0=back-ref).
    private static byte[] CompressSilkysLzss(byte[] input)
    {
        byte[] ring = new byte[0x1000];
        int ringPos = 0x0FEE;
        var output = new List<byte>();
        int src = 0;

        while (src < input.Length)
        {
            int flagPos = output.Count;
            output.Add(0);
            byte flags = 0;

            for (int bit = 0; bit < 8 && src < input.Length; bit++)
            {
                int bestLen = 0;
                int bestOff = 0;
                int maxLen = Math.Min(18, input.Length - src);
                if (maxLen >= 3)
                {
                    for (int dist = 1; dist <= 64; dist++)
                    {
                        int off = (ringPos - dist) & 0x0FFF;
                        int len = 0;
                        while (len < maxLen && ring[(off + len) & 0x0FFF] == input[src + len])
                        {
                            if (((off + len) & 0x0FFF) == ringPos) break;
                            len++;
                        }

                        if (len > bestLen)
                        {
                            bestLen = len;
                            bestOff = off;
                            if (len == maxLen) break;
                        }
                    }
                }

                if (bestLen >= 3)
                {
                    output.Add((byte)(bestOff & 0xFF));
                    output.Add((byte)(((bestOff >> 4) & 0xF0) | (bestLen - 3)));
                    for (int i = 0; i < bestLen; i++)
                    {
                        ring[ringPos] = input[src++];
                        ringPos = (ringPos + 1) & 0x0FFF;
                    }
                }
                else
                {
                    flags |= (byte)(1 << bit);
                    byte b = input[src++];
                    output.Add(b);
                    ring[ringPos] = b;
                    ringPos = (ringPos + 1) & 0x0FFF;
                }
            }

            output[flagPos] = flags;
        }

        return output.ToArray();
    }

    private static byte[] BuildSilkysArc(params (string Name, byte[] Plain, bool Packed, Encoding? Encoding)[] entries)
    {
        var meta = new List<(byte[] EncName, byte[] Payload, uint Unpacked)>();
        int indexSize = 0;

        foreach (var (name, plain, packed, enc) in entries)
        {
            byte[] encName = EncodeSilkysName(name, enc);
            byte[] payload = packed ? CompressSilkysLzss(plain) : plain;
            meta.Add((encName, payload, (uint)plain.Length));
            indexSize += 1 + encName.Length + 12;
        }

        var output = new List<byte>();
        output.AddRange(BitConverter.GetBytes(indexSize));
        int offset = 4 + indexSize;
        byte[] be = new byte[4];

        foreach (var item in meta)
        {
            output.Add((byte)item.EncName.Length);
            output.AddRange(item.EncName);
            BinaryPrimitives.WriteUInt32BigEndian(be, (uint)item.Payload.Length);
            output.AddRange(be);
            BinaryPrimitives.WriteUInt32BigEndian(be, item.Unpacked);
            output.AddRange(be);
            BinaryPrimitives.WriteUInt32BigEndian(be, (uint)offset);
            output.AddRange(be);
            offset += item.Payload.Length;
        }

        foreach (var item in meta)
            output.AddRange(item.Payload);

        return output.ToArray();
    }

    private static uint EscudeNextKey(ref uint seed)
    {
        seed ^= 0x65AC9365u;
        seed ^= (((seed >> 1) ^ seed) >> 3) ^ (((seed << 1) ^ seed) << 3);
        return seed;
    }

    private static void EscudeXorDwords(byte[] data, ref uint seed)
    {
        for (int i = 0; i + 4 <= data.Length; i += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4)) ^ EscudeNextKey(ref seed);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i, 4), v);
        }
    }

    // Minimal MSB-first variable-width LZW encoder matching Escu:de acp\0 (0x100=EOF, 0x101=inc bits, 0x102=reset, 0x103=first dict).
    private static byte[] CompressEscudeAcp(byte[] input, int resetAfterCodes = int.MaxValue)
    {
        var output = new List<byte>("acp\0"u8.ToArray());
        byte[] lenBe = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBe, (uint)input.Length);
        output.AddRange(lenBe);

        ulong bitBuf = 0;
        int bitCount = 0;
        void WriteBits(int code, int bits)
        {
            bitBuf = (bitBuf << bits) | (uint)code;
            bitCount += bits;
            while (bitCount >= 8)
            {
                bitCount -= 8;
                output.Add((byte)((bitBuf >> bitCount) & 0xFF));
            }
        }

        var dict = new Dictionary<string, int>(StringComparer.Ordinal);
        int nextCode = 0x103;
        int codeBits = 9;
        int emitted = 0;

        void Reset()
        {
            dict.Clear();
            nextCode = 0x103;
            codeBits = 9;
        }

        int pos = 0;
        while (pos < input.Length)
        {
            string current = ((char)input[pos++]).ToString();
            while (pos < input.Length)
            {
                string next = current + (char)input[pos];
                if (dict.ContainsKey(next))
                {
                    current = next;
                    pos++;
                }
                else
                {
                    break;
                }
            }

            int code = current.Length == 1 ? current[0] : dict[current];
            WriteBits(code, codeBits);
            emitted++;

            if (pos < input.Length)
            {
                if (emitted >= resetAfterCodes)
                {
                    WriteBits(0x102, codeBits);
                    Reset();
                    emitted = 0;
                    continue;
                }

                string added = current + (char)input[pos];
                dict[added] = nextCode++;
                if (nextCode >= (1 << codeBits))
                {
                    WriteBits(0x101, codeBits);
                    codeBits++;
                }
            }
        }

        WriteBits(0x100, codeBits);
        if (bitCount > 0)
            output.Add((byte)((bitBuf << (8 - bitCount)) & 0xFF));

        return output.ToArray();
    }

    private static byte[] BuildEscudeV2(uint initialSeed, params (string Name, byte[] Data)[] entries)
    {
        var names = new List<byte>();
        var offsets = new int[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            offsets[i] = names.Count;
            names.AddRange(Encoding.ASCII.GetBytes(entries[i].Name));
            names.Add(0);
        }

        byte[] table = new byte[entries.Length * 12];
        int dataOffset = 20 + table.Length + names.Count;
        for (int i = 0; i < entries.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(i * 12), offsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 12 + 4), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 12 + 8), (uint)entries[i].Data.Length);
            dataOffset += entries[i].Data.Length;
        }

        uint seed = initialSeed;
        uint encCount = (uint)entries.Length ^ EscudeNextKey(ref seed);
        uint encNamesSize = (uint)names.Count ^ EscudeNextKey(ref seed);
        EscudeXorDwords(table, ref seed);

        var output = new List<byte>("ESC-ARC2"u8.ToArray());
        output.AddRange(BitConverter.GetBytes(initialSeed));
        output.AddRange(BitConverter.GetBytes(encCount));
        output.AddRange(BitConverter.GetBytes(encNamesSize));
        output.AddRange(table);
        output.AddRange(names);
        foreach (var (_, data) in entries)
            output.AddRange(data);

        return output.ToArray();
    }

    private static byte[] BuildEscudeV1(uint initialSeed, params (string Name, byte[] Data)[] entries)
    {
        byte[] table = new byte[entries.Length * 0x88];
        int dataOffset = 16 + table.Length;
        for (int i = 0; i < entries.Length; i++)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes(entries[i].Name);
            Buffer.BlockCopy(nameBytes, 0, table, i * 0x88, nameBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 0x88 + 0x80), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 0x88 + 0x84), (uint)entries[i].Data.Length);
            dataOffset += entries[i].Data.Length;
        }

        uint seed = initialSeed;
        uint encCount = (uint)entries.Length ^ EscudeNextKey(ref seed);
        EscudeXorDwords(table, ref seed);

        var output = new List<byte>("ESC-ARC1"u8.ToArray());
        output.AddRange(BitConverter.GetBytes(initialSeed));
        output.AddRange(BitConverter.GetBytes(encCount));
        output.AddRange(table);
        foreach (var (_, data) in entries)
            output.AddRange(data);

        return output.ToArray();
    }

    private static async Task<Dictionary<string, byte[]>> OpenAllAsync(
        IArchiveFormat format,
        string name,
        byte[] bytes,
        OperationContext? context = null)
    {
        OperationContext ctx = context ?? Default;
        using var source = new MemoryBinarySource(bytes);
        Assert.True(format.Probe(name, source, ctx.Limits).IsMatch, format.FormatId);
        var result = await format.OpenAsync(name, source, ctx);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var session = result.Value;

        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await foreach (var entry in session.EnumerateEntriesAsync(ctx))
        {
            var opened = await session.OpenEntrySourceAsync(entry.Id, ctx);
            Assert.True(opened.IsSuccess, opened.Error?.Message);
            using var entrySource = opened.Value;
            map[entry.NormalizedPath] = await entrySource.ReadAllBytesBoundedAsync(1024 * 1024);
        }

        return map;
    }

    [Fact]
    public async Task YuRisSupportsV263V290V500PackedAndGb18030()
    {
        var format = new YuRisYpfArchiveFormat();
        byte[] script = Encoding.UTF8.GetBytes("YSTB_TEST_SCRIPT_PAYLOAD_0123456789_0123456789");
        byte[] raw = [1, 2, 3, 4, 5, 6, 7, 8];

        // v263 (0x107) with SwapTable04 and 32-bit offsets.
        byte[] v263 = BuildYpf(0x107, YpfSwap04, 0xBF, extraHeader4: false, dirSizeIncludesHeader: false,
            (@"cg\test.png", raw, false, null),
            (@"ysbin\yst00001.ybn", script, true, null));
        var map263 = await OpenAllAsync(format, "data.ypf", v263);
        Assert.Equal(raw, map263["cg/test.png"]);
        Assert.Equal(script, map263["ysbin/yst00001.ybn"]);

        // v290 (0x122) with SwapTable04 and 32-bit offsets.
        byte[] v290 = BuildYpf(0x122, YpfSwap04, 0xBF, extraHeader4: false, dirSizeIncludesHeader: false,
            (@"vo\line001.ogg", raw, false, null));
        Assert.Equal(raw, (await OpenAllAsync(format, "vo.ypf", v290))["vo/line001.ogg"]);

        // v500 (0x1F4) with SwapTable1F4, 64-bit offsets, dirSize including 32B header, and GB18030 name.
        byte[] v500 = BuildYpf(0x1F4, YpfSwap1F4, 0xC9, extraHeader4: true, dirSizeIncludesHeader: true,
            (@"cgsysf\更纱黑体\font.webp", raw, false, Gb18030),
            (@"cg\item\光線銃.png", raw, false, Gb18030),
            (@"scenario\prologue.txt", script, true, null));
        var map500 = await OpenAllAsync(format, "cg.ypf", v500);
        Assert.Equal(raw, map500["cgsysf/更纱黑体/font.webp"]);
        Assert.Equal(raw, map500["cg/item/光線銃.png"]);
        Assert.Equal(script, map500["scenario/prologue.txt"]);
    }

    [Fact]
    public async Task YuRisRejectsFakeVideosTruncationNonZlibAndLimits()
    {
        var format = new YuRisYpfArchiveFormat();

        // MPEG/WMV/MP4 disguised as .ypf must never match.
        foreach (byte[] fake in new byte[][]
        {
            [0x00, 0x00, 0x01, 0xBA, .. new byte[48]],
            [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, .. new byte[48]],
            [0x00, 0x00, 0x00, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', .. new byte[48]]
        })
        {
            using var s = new MemoryBinarySource(fake);
            Assert.False(format.Probe("op.ypf", s, Default.Limits).IsMatch);
        }

        // Truncated valid archive fails OpenAsync.
        byte[] valid = BuildYpf(0x1F4, YpfSwap1F4, 0xC9, true, true, (@"a\test.bin", [1, 2, 3, 4], false, null));
        using (var truncated = new MemoryBinarySource(valid[..^1]))
            Assert.False((await format.OpenAsync("a.ypf", truncated, Default)).IsSuccess);

        // Resource limit rejection (MaxEntryCount = 1 vs 2 entries).
        byte[] two = BuildYpf(0x107, YpfSwap04, 0xBF, false, false,
            (@"a\one.bin", [1], false, null),
            (@"a\two.bin", [2], false, null));
        var tinyLimits = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 1 } };
        using (var s = new MemoryBinarySource(two))
            Assert.False(format.Probe("two.ypf", s, tinyLimits.Limits).IsMatch);

        // Non-zlib packed entry reports UnsupportedVariant cleanly.
        byte[] customPacked = BuildYpf(0x1F4, YpfSwap1F4, 0xC9, true, true, (@"ysbin\a.ybn", [0x5A, 0x21, 1, 2, 3, 4, 5, 6], false, null));
        // Flip packFlag byte of the first (only) entry to 1.
        int packFlagPos = 32 + 5 + @"ysbin\a.ybn".Length + 1;
        customPacked[packFlagPos] = 1;
        using var cs = new MemoryBinarySource(customPacked);
        var openRes = await format.OpenAsync("bn.ypf", cs, Default);
        Assert.True(openRes.IsSuccess);
        await using var session = openRes.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        var readRes = await session.OpenEntrySourceAsync(entries[0].Id, Default);
        Assert.False(readRes.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, readRes.Error!.Code);
    }

    [Fact]
    public async Task SilkysSupportsStoredLzssAndRejectsGarbageAndTruncation()
    {
        var format = new SilkysArcArchiveFormat();
        byte[] plainScript = Encoding.ASCII.GetBytes(
            "SILKY_SCRIPT_BLOCK_AAAA_BBBB_CCCC_SILKY_SCRIPT_BLOCK_AAAA_BBBB_CCCC_END!");
        byte[] rawOgg = [.. "OggS"u8, 0x00, 0x02, 0x00, 0x00, .. "DATA"u8];

        byte[] arc = BuildSilkysArc(
            ("00.BIN", plainScript, true, null),
            ("VOICE01.OGG", rawOgg, false, null));

        var map = await OpenAllAsync(format, "data.arc", arc);
        Assert.Equal(plainScript, map["00.BIN"]);
        Assert.Equal(rawOgg, map["VOICE01.OGG"]);

        // Also supports .chs extension.
        var chsMap = await OpenAllAsync(format, "image.chs", arc);
        Assert.Equal(plainScript, chsMap["00.BIN"]);

        // Rejects truncated archive.
        using (var trunc = new MemoryBinarySource(arc[..^1]))
            Assert.False((await format.OpenAsync("data.arc", trunc, Default)).IsSuccess);

        // Rejects other engines' .arc files / random bytes.
        foreach (byte[] foreign in new byte[][]
        {
            [.. "BURIKO ARC20"u8, .. new byte[64]],
            [.. "ARC"u8, 0x1A, 0x01, 0x00, 0x00, 0x00, .. new byte[64]],
            [.. I(32), .. new byte[96]]
        })
        {
            using var fs = new MemoryBinarySource(foreign);
            Assert.False(format.Probe("other.arc", fs, Default.Limits).IsMatch);
        }

        // Rejects index larger than MaxIndexBytes.
        var tinyCtx = new OperationContext { Limits = new ResourceLimits { MaxIndexBytes = 8 } };
        using (var s = new MemoryBinarySource(arc))
            Assert.False(format.Probe("data.arc", s, tinyCtx.Limits).IsMatch);

        // Rejects extraction exceeding MaxExtractionBytes.
        var smallExtract = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 16 } };
        using var es = new MemoryBinarySource(arc);
        var openRes = await format.OpenAsync("data.arc", es, smallExtract);
        Assert.True(openRes.IsSuccess);
        await using var session = openRes.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(smallExtract)) entries.Add(e);
        var readRes = await session.OpenEntrySourceAsync(entries[0].Id, smallExtract);
        Assert.False(readRes.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, readRes.Error!.Code);
    }

    [Fact]
    public async Task EscudeSupportsV1V2AcpLzwWithBitGrowAndReset()
    {
        var format = new EscudeArcArchiveFormat();
        // Large repetitive payload triggers LZW bit-width increase (0x101); resetAfterCodes exercises reset (0x102).
        string text = string.Concat(Enumerable.Range(0, 120).Select(i => $"Line_{i:D3}_ABCDEFGHIJKLMNOP\r\n"));
        byte[] plainText = Encoding.ASCII.GetBytes(text);
        byte[] acpReset = CompressEscudeAcp(plainText, resetAfterCodes: 80);
        byte[] acpGrow = CompressEscudeAcp(plainText);
        byte[] raw = [0xDE, 0xAD, 0xBE, 0xEF];

        // ESC-ARC2 with seed 0 and non-zero seed.
        byte[] v2 = BuildEscudeV2(0x130C2628u,
            (@"0\script_grow.txt", acpGrow),
            (@"0\script_reset.txt", acpReset),
            (@"raw\data.bin", raw));
        var mapV2 = await OpenAllAsync(format, "script.bin", v2);
        Assert.Equal(plainText, mapV2["0/script_grow.txt"]);
        Assert.Equal(plainText, mapV2["0/script_reset.txt"]);
        Assert.Equal(raw, mapV2["raw/data.bin"]);

        byte[] v2ZeroSeed = BuildEscudeV2(0u, (@"a\test.txt", acpGrow));
        Assert.Equal(plainText, (await OpenAllAsync(format, "gfx.bin", v2ZeroSeed))["a/test.txt"]);

        // ESC-ARC1.
        byte[] v1 = BuildEscudeV1(0x0032F226u, (@"legacy.txt", acpGrow), (@"plain.dat", raw));
        var mapV1 = await OpenAllAsync(format, "old.bin", v1);
        Assert.Equal(plainText, mapV1["legacy.txt"]);
        Assert.Equal(raw, mapV1["plain.dat"]);

        // Rejects non-ESC-ARC .bin (e.g. EVB\0) and truncated archives.
        using (var evb = new MemoryBinarySource((byte[])[.. "EVB\0@\0\0\0"u8, .. new byte[64]]))
            Assert.False(format.Probe("patch.bin", evb, Default.Limits).IsMatch);

        using (var trunc = new MemoryBinarySource(v2[..^1]))
            Assert.False((await format.OpenAsync("script.bin", trunc, Default)).IsSuccess);

        // Rejects MaxEntryCount overflow / limit and acp extraction budget limit.
        var tinyEntries = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 1 } };
        using (var es = new MemoryBinarySource(v2))
            Assert.False((await format.OpenAsync("script.bin", es, tinyEntries)).IsSuccess);

        var tinyExtract = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 32 } };
        using (var bs = new MemoryBinarySource(v2))
        {
            var openRes = await format.OpenAsync("script.bin", bs, tinyExtract);
            Assert.True(openRes.IsSuccess);
            await using var session = openRes.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(tinyExtract)) entries.Add(e);
            var readRes = await session.OpenEntrySourceAsync(entries[0].Id, tinyExtract);
            Assert.False(readRes.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, readRes.Error!.Code);
        }
    }

    [Fact]
    public void ShortReadCancellationStopsImmediately()
    {
        using var cts = new CancellationTokenSource();
        using var source = new CountingBinarySource(new byte[100], cts);
        Assert.Throws<OperationCanceledException>(() =>
            GalForge.Engines.Classic.Binary.Bytes(source, 0, 100, 100, cts.Token));
        Assert.Equal(1, source.TotalBytesRead);
    }

    private sealed class CountingBinarySource(byte[] data, CancellationTokenSource? stop = null) : IBinarySource
    {
        private readonly MemoryBinarySource _inner = new(data);
        public long TotalBytesRead { get; private set; }
        public long Length => _inner.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            int read = _inner.ReadAt(offset, stop == null ? destination : destination[..1]);
            stop?.Cancel();
            TotalBytesRead += read;
            return read;
        }

        public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            int read = await _inner.ReadAtAsync(offset, destination, cancellationToken).ConfigureAwait(false);
            TotalBytesRead += read;
            return read;
        }

        public IBinarySource Slice(long offset, long length) => _inner.Slice(offset, length);
        public Stream OpenRead() => _inner.OpenRead();
        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private static byte[] BuildEscudeV2RepeatedOffset(int entryCount, int nameLength)
    {
        byte[] names = [.. Enumerable.Repeat((byte)'x', nameLength), 0];
        byte[] table = new byte[entryCount * 12];
        int dataOffset = 20 + table.Length + names.Length;
        for (int i = 0; i < entryCount; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(i * 12), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 12 + 4), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i * 12 + 8), 0u);
        }

        const uint initialSeed = 0x12345678u;
        uint seed = initialSeed;
        uint encCount = (uint)entryCount ^ EscudeNextKey(ref seed);
        uint encNamesSize = (uint)names.Length ^ EscudeNextKey(ref seed);
        EscudeXorDwords(table, ref seed);

        var output = new List<byte>("ESC-ARC2"u8.ToArray());
        output.AddRange(BitConverter.GetBytes(initialSeed));
        output.AddRange(BitConverter.GetBytes(encCount));
        output.AddRange(BitConverter.GetBytes(encNamesSize));
        output.AddRange(table);
        output.AddRange(names);
        return output.ToArray();
    }

    [Fact]
    public async Task MemoryCacheBudgetRejectsCombinedPackedAndUnpackedSizes()
    {
        byte[] plain = Encoding.ASCII.GetBytes(new string('A', 64));

        // Silky's ARC (H1).
        var silkys = new SilkysArcArchiveFormat();
        byte[] silkysArc = BuildSilkysArc(("BIG.BIN", plain, true, null));
        using (var src = new MemoryBinarySource(silkysArc))
        {
            var open = await silkys.OpenAsync("data.arc", src, Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
            long cacheLimit = Math.Max(entries[0].PackedSize!.Value, entries[0].UnpackedSize!.Value);
            var tight = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 1024, MaxMemoryCacheBytes = cacheLimit } };
            var read = await session.OpenEntrySourceAsync(entries[0].Id, tight);
            Assert.False(read.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, read.Error!.Code);
        }

        // Escu:de acp\0 (H1).
        var escude = new EscudeArcArchiveFormat();
        byte[] escudeArc = BuildEscudeV2(0x11223344u, ("big.txt", CompressEscudeAcp(plain)));
        using (var src = new MemoryBinarySource(escudeArc))
        {
            var open = await escude.OpenAsync("script.bin", src, Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
            long cacheLimit = Math.Max(entries[0].PackedSize!.Value, entries[0].UnpackedSize!.Value);
            var tight = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 1024, MaxMemoryCacheBytes = cacheLimit } };
            var read = await session.OpenEntrySourceAsync(entries[0].Id, tight);
            Assert.False(read.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, read.Error!.Code);
        }

        // YU-RIS YPF (H1).
        var yuris = new YuRisYpfArchiveFormat();
        byte[] ypf = BuildYpf(0x107, YpfSwap04, 0xBF, false, false, (@"a\big.bin", plain, true, null));
        using (var src = new MemoryBinarySource(ypf))
        {
            var open = await yuris.OpenAsync("data.ypf", src, Default);
            Assert.True(open.IsSuccess, open.Error?.Message);
            await using var session = open.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
            long cacheLimit = Math.Max(entries[0].PackedSize!.Value, entries[0].UnpackedSize!.Value);
            var tight = new OperationContext { Limits = new ResourceLimits { MaxExtractionBytes = 1024, MaxMemoryCacheBytes = cacheLimit } };
            var read = await session.OpenEntrySourceAsync(entries[0].Id, tight);
            Assert.False(read.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, read.Error!.Code);
        }
    }

    [Fact]
    public void SilkysMaxProbeBytesOneReturnsNoMatchWithoutOverReading()
    {
        var format = new SilkysArcArchiveFormat();
        byte[] arc = BuildSilkysArc(("00.BIN", [1, 2, 3, 4], false, null));
        using var src = new CountingBinarySource(arc);

        var probe = format.Probe("data.arc", src, new ResourceLimits { MaxProbeBytes = 1 });
        Assert.False(probe.IsMatch);
        Assert.True(src.TotalBytesRead <= 1, $"Read {src.TotalBytesRead} bytes with MaxProbeBytes=1.");
    }

    [Fact]
    public async Task EscudeV2EnforcesNameLengthCapAndRepeatedOffsetMetadataBudget()
    {
        var format = new EscudeArcArchiveFormat();
        byte[] repeated = BuildEscudeV2RepeatedOffset(entryCount: 20, nameLength: 500);

        using (var src = new MemoryBinarySource(repeated))
        {
            var tightMeta = new OperationContext { Limits = new ResourceLimits { MaxMetadataBytes = 4096 } };
            var fail = await format.OpenAsync("names.bin", src, tightMeta);
            Assert.False(fail.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, fail.Error!.Code);

            var allowMeta = new OperationContext { Limits = new ResourceLimits { MaxMetadataBytes = 16_384 } };
            var ok = await format.OpenAsync("names.bin", src, allowMeta);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            await using var session = ok.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(allowMeta)) entries.Add(e);
            Assert.Equal(20, entries.Count);
            Assert.Same(entries[0].OriginalName, entries[19].OriginalName);
        }

        byte[] tooLong = BuildEscudeV2RepeatedOffset(entryCount: 1, nameLength: 1025);
        using (var src = new MemoryBinarySource(tooLong))
        {
            var fail = await format.OpenAsync("toolong.bin", src, Default);
            Assert.False(fail.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, fail.Error!.Code);
        }
    }
}
