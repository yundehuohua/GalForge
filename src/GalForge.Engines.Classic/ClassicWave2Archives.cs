using System.Globalization;
namespace GalForge.Engines.Classic;

internal static class Wave2
{
    internal static long I64(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadInt64LittleEndian(b[p..]);
    internal static long I64At(IBinarySource s, long p) => BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(p, 8));
    internal static byte RotL8(byte v, int n) => (byte)((v << n) | (v >> (8 - n)));
    internal static byte RotR8(byte v, int n) => (byte)((v >> n) | (v << (8 - n)));

    internal static uint[] MakeCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static readonly uint[] CrcTable = MakeCrc32Table();

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    internal static bool IsCleanName(string s) => s.Length > 0 && !s.Any(char.IsControl);

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47];
    private static readonly byte[] MngMagic = [0x8A, 0x4D, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal static string DetectExt(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[..8].SequenceEqual(MngMagic)) return ".mng";
        if (head.Length >= 4)
        {
            if (head[..4].SequenceEqual("OggS"u8)) return ".ogg";
            if (head[..4].SequenceEqual(PngMagic)) return ".png";
            if (head[..4].SequenceEqual("RIFF"u8))
                return head.Length >= 12 && head[8..12].SequenceEqual("WEBP"u8) ? ".webp" : ".wav";
            if (head[..4].SequenceEqual("GIF8"u8)) return ".gif";
            if (head[..4].SequenceEqual("DDS "u8)) return ".dds";
        }
        if (head.Length >= 2 && head[0] == 'B' && head[1] == 'M') return ".bmp";
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return ".jpg";
        return ".bin";
    }

    // Standard Okumura LZSS (4096-byte ring, init pos 0xFEE, LSB-first control flags).
    internal static byte[] Lzss(byte[] input, int unpacked, byte fill = 0, int initPos = 0xFEE,
        CancellationToken cancellationToken = default)
    {
        Require(unpacked >= 0);
        var frame = new byte[4096];
        if (fill != 0) Array.Fill(frame, fill);
        var output = new byte[unpacked];
        int src = 0, dst = 0, framePos = initPos;
        while (src < input.Length && dst < output.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    Require(input.Length - src >= 2, "Truncated LZSS stream.");
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0xF) + 3;
                    for (int k = 0; k < count && dst < output.Length; k++)
                    {
                        byte v = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        Require(dst == output.Length, "Truncated LZSS stream.");
        return output;
    }

    // KaGuYa WFL1 / LINK MSB-first LZSS (4096-byte ring, init pos 1, zero offset terminates).
    internal static byte[] KaguyaLz(byte[] input, int unpacked, CancellationToken ct)
    {
        Require(unpacked >= 0);
        var frame = new byte[4096];
        var output = new byte[unpacked];
        long bit = 0, total = input.LongLength * 8;
        int ReadBits(int n)
        {
            if (bit + n > total) return -1;
            int value = 0;
            for (int i = 0; i < n; i++, bit++)
                value = (value << 1) | ((input[bit >> 3] >> (7 - (int)(bit & 7))) & 1);
            return value;
        }
        int dst = 0, framePos = 1;
        while (dst < output.Length)
        {
            ct.ThrowIfCancellationRequested();
            int flag = ReadBits(1);
            if (flag < 0) break;
            if (flag != 0)
            {
                int b = ReadBits(8);
                if (b < 0) break;
                output[dst++] = (byte)b;
                frame[framePos] = (byte)b;
                framePos = (framePos + 1) & 0xFFF;
            }
            else
            {
                int off = ReadBits(12);
                if (off <= 0) break;
                int count = ReadBits(4);
                if (count < 0) break;
                count += 2;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte b = frame[(off + i) & 0xFFF];
                    output[dst++] = b;
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                }
            }
        }
        Require(dst == output.Length, "Truncated KaGuYa LZ stream.");
        return output;
    }

    internal static byte[] UnpackBmr(byte[] input, long maxOutputBytes, CancellationToken ct)
    {
        Require(input.Length >= 0x14 && input[0] == (byte)'B' && input[1] == (byte)'M' && input[2] == (byte)'R',
            "Invalid BMR header.");
        int step = input[3];
        int finalSize = Size(I32(input, 4), maxOutputBytes);
        int bwtKey = I32(input, 8);
        int unpackedSize = Size(I32(input, 12), maxOutputBytes);
        Require(unpackedSize > 0 && bwtKey >= 0 && bwtKey < unpackedSize && (step == 0 || finalSize > 0),
            "Invalid BMR dimensions.");

        Require(step != 0 || finalSize == unpackedSize, "Inconsistent BMR output size.");
        // Account for source, Huffman/MTF bytes, 32-bit BWT permutation and both output buffers.
        Size(input.LongLength + 6L * unpackedSize + (step == 0 ? 0 : finalSize), maxOutputBytes);
        int posByte = 0x14, bitBuf = 0, bitCount = 0;
        int ReadBit()
        {
            if (bitCount == 0)
            {
                Require(posByte < input.Length, "Truncated BMR bitstream.");
                bitBuf = input[posByte++];
                bitCount = 8;
            }
            bitCount--;
            return (bitBuf >> bitCount) & 1;
        }

        int ReadByteBits()
        {
            int v = 0;
            for (int i = 0; i < 8; i++)
                v = (v << 1) | ReadBit();
            return v;
        }

        ushort[] tree0 = new ushort[256];
        ushort[] tree1 = new ushort[256];
        int token = 256;
        ushort CreateNode(int depth)
        {
            Require(depth <= 256, "BMR Huffman tree depth exceeded.");
            if (ReadBit() != 0)
            {
                int v = token++;
                Require(v < 512, "BMR Huffman tree overflow.");
                tree0[v - 256] = CreateNode(depth + 1);
                tree1[v - 256] = CreateNode(depth + 1);
                return (ushort)v;
            }
            return (ushort)ReadByteBits();
        }

        ushort root = CreateNode(0);
        byte[] data = new byte[unpackedSize];
        for (int i = 0; i < unpackedSize; i++)
        {
            if ((i & 0x3FFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            ushort sym = root;
            while (sym >= 256)
            {
                int idx = sym - 256;
                sym = ReadBit() == 0 ? tree0[idx] : tree1[idx];
            }
            data[i] = (byte)sym;
        }

        // Inverse Move-To-Front.
        Span<byte> dict = stackalloc byte[256];
        for (int i = 0; i < 256; i++) dict[i] = (byte)i;
        for (int i = 0; i < unpackedSize; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            byte v = data[i];
            byte sym = dict[v];
            data[i] = sym;
            for (int j = v; j > 0; j--) dict[j] = dict[j - 1];
            dict[0] = sym;
        }

        // Inverse Burrows-Wheeler Transform.
        int[] freq = new int[256];
        for (int i = 0; i < unpackedSize; i++) freq[data[i]]++;
        for (int i = 1; i < 256; i++) freq[i] += freq[i - 1];
        int[] distrib = new int[unpackedSize];
        for (int i = unpackedSize - 1; i >= 0; i--)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            distrib[--freq[data[i]]] = i;
        }
        byte[] bwt = new byte[unpackedSize];
        int p = bwtKey;
        for (int i = 0; i < unpackedSize; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            p = distrib[p];
            bwt[i] = data[p];
        }

        if (step == 0) return bwt;

        return ExpandKaguyaRuns(bwt, finalSize, step, ct);
    }

    // BMR and AN21 use the same interleaved run-length encoding.
    internal static byte[] ExpandKaguyaRuns(ReadOnlySpan<byte> input, int finalSize, int step, CancellationToken ct)
    {
        Require(step > 0 && step <= finalSize, "Invalid KaGuYa run stride.");
        byte[] result = new byte[finalSize];
        int src = 0;
        for (int i = 0; i < step; i++)
        {
            ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated KaGuYa RLE stream.");
            byte v1 = input[src++];
            result[i] = v1;
            int dst = i + step;
            while (dst < result.Length)
            {
                if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                Require(src < input.Length, "Truncated KaGuYa RLE stream.");
                byte v2 = input[src++];
                result[dst] = v2;
                dst += step;
                if (v2 == v1)
                {
                    Require(src < input.Length, "Truncated KaGuYa RLE count.");
                    int count = input[src++];
                    if ((count & 0x80) != 0)
                    {
                        Require(src < input.Length, "Truncated KaGuYa RLE long count.");
                        count = input[src++] + ((count & 0x7F) << 8) + 128;
                    }
                    while (count-- > 0 && dst < result.Length)
                    {
                        result[dst] = v2;
                        dst += step;
                    }
                    if (dst < result.Length)
                    {
                        Require(src < input.Length, "Truncated KaGuYa RLE tail literal.");
                        v2 = input[src++];
                        result[dst] = v2;
                        dst += step;
                    }
                }
                v1 = v2;
            }
        }
        return result;
    }

    internal static JsonDocument? TryLoadEmbeddedJson(string logicalName)
    {
        using var stream = typeof(Wave2).Assembly.GetManifestResourceStream(logicalName);
        if (stream is null) return null;
        try { return JsonDocument.Parse(stream); }
        catch (JsonException) { return null; }
    }

    internal static byte[] BuildWav(byte[] raw)
    {
        Require(raw.Length >= 8, "Truncated SAS5 WAV record.");
        uint fmtSize = U32(raw, 0), dataSize = U32(raw, 4);
        Require(fmtSize <= raw.Length - 8 && dataSize <= raw.Length - 8 - fmtSize, "Invalid SAS5 WAV sizes.");
        int headerSize = checked(28 + (int)fmtSize);
        var wav = new byte[checked(headerSize + (int)dataSize)];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), checked((uint)(wav.Length - 8)));
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), fmtSize);
        raw.AsSpan(8, (int)fmtSize).CopyTo(wav.AsSpan(20));
        "data"u8.CopyTo(wav.AsSpan(20 + (int)fmtSize));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24 + (int)fmtSize), dataSize);
        raw.AsSpan(8 + (int)fmtSize, (int)dataSize).CopyTo(wav.AsSpan(headerSize));
        return wav;
    }
}

// 1. AliceSoft System 4 AFA v1/v2 (ref ArcFormats/AliceSoft/ArcAFA.cs)
public sealed class AliceAfaArchiveFormat()
    : ClassicArchive("archive.alicesoft.afa", "AliceSoft AFA", "AliceSoft / System 4", ".afa")
{
    private static readonly byte[] AffKey =
        [0xC8, 0xBB, 0x8F, 0xB7, 0xED, 0x43, 0x99, 0x4A, 0xA2, 0x7E, 0x5B, 0xB0, 0x68, 0x18, 0xF8, 0x88];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x2C && Magic(s, "AFAH"u8) && Magic(s, "AlicArch"u8, 8) && Magic(s, "INFO"u8, 0x1C) &&
        s.ReadUInt32LE(0x10) is 1 or 2 &&
        s.ReadUInt32LE(0x28) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(0x2CL + s.ReadUInt32LE(0x20)) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = (int)s.ReadUInt32LE(0x10);
        long baseOffset = s.ReadUInt32LE(0x18);
        long packedSize = s.ReadUInt32LE(0x20);
        int unpackedSize = Size(s.ReadUInt32LE(0x24), c.Limits.MaxIndexBytes);
        int count = Size(s.ReadUInt32LE(0x28), c.Limits.MaxEntryCount);
        byte[] packed = Bytes(s, 0x2C, packedSize, c.Limits.MaxIndexBytes);
        byte[] index = Inflate(packed, unpackedSize, c.Limits.MaxIndexBytes, allowTrailingPadding: true);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 8 <= index.Length);
            int nameLen = I32(index, p), step = I32(index, p + 4);
            p += 8;
            Require(nameLen > 0 && nameLen <= step && step <= index.Length - p);
            string entryName = NameLenient(index.AsSpan(p, nameLen));
            p += step;
            int tail = version < 2 ? 20 : 16;
            Require(p + tail <= index.Length);
            long offset = checked(baseOffset + U32(index, p + (version < 2 ? 12 : 8)));
            long size = U32(index, p + (version < 2 ? 16 : 12));
            p += tail;
            Bounds(offset, size, s.Length);
            bool isAff = size > 0x10 && Magic(s, "AFF\0"u8, offset);
            yield return isAff
                ? new(entryName, offset, size, size - 0x10, ctx =>
                {
                    byte[] data = Bytes(s, offset + 0x10, size - 0x10, ctx.Limits.MaxMemoryCacheBytes);
                    int n = Math.Min(0x40, data.Length);
                    for (int j = 0; j < n; j++) data[j] ^= AffKey[j & 0xF];
                    return data;
                })
                : new(entryName, offset, size);
        }
    }
}

// 2. KaGuYa WFL1 (ref ArcFormats/Kaguya/ArcKaguya.cs)
public sealed class KaguyaWflArchiveFormat()
    : ClassicArchive("archive.kaguya.wfl1", "KaGuYa WFL1", "KaGuYa", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 15 || !Magic(s, "WFL1"u8)) return false;
        long nameLen = s.ReadUInt32LE(4);
        if (nameLen is <= 0 or > 0x100 || 14 + nameLen > s.Length) return false;
        int mode = s.ReadUInt16LE(8 + nameLen);
        long size = s.ReadUInt32LE(10 + nameLen);
        long start = 14 + nameLen + (mode == 1 ? 4 : 0);
        return mode <= 2 && start + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 4;
        while (pos + 4 < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int nameLen = Size(s.ReadUInt32LE(pos), 0x100);
            Require(nameLen > 0 && pos + 4 + nameLen + 6 <= s.Length);
            byte[] nb = s.ReadBytesAt(pos + 4, nameLen);
            for (int i = 0; i < nb.Length; i++) nb[i] ^= 0xFF;
            string entryName = Sjis.GetString(nb).TrimStart('\\');
            pos += 4 + nameLen;
            int mode = s.ReadUInt16LE(pos);
            long size = s.ReadUInt32LE(pos + 2);
            pos += 6;
            if (mode == 1)
            {
                Require(pos + 4 <= s.Length);
                long unpacked = s.ReadUInt32LE(pos);
                pos += 4;
                long dataPos = pos;
                Bounds(dataPos, size, s.Length);
                yield return new(entryName, dataPos, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpacked), budget);
                    return Wave2.KaguyaLz(Bytes(s, dataPos, size, budget), (int)unpacked, ctx.CancellationToken);
                });
            }
            else
            {
                Bounds(pos, size, s.Length);
                yield return new(entryName, pos, size);
            }
            pos = checked(pos + size);
        }
    }
}

// 3. KaGuYa LINK3/4/5 (ref ArcFormats/Kaguya/ArcLINK.cs)
public sealed class KaguyaLinkArchiveFormat()
    : ClassicArchive("archive.kaguya.link", "KaGuYa LINK", "KaGuYa", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 26 || !Magic(s, "LINK"u8)) return false;
        int ver = s.ReadUInt8(4) - '0';
        if (ver is < 3 or > 5) return false;
        long start = ver < 4 ? 8 : 10;
        if (start + 16 > s.Length) return false;
        long size = s.ReadUInt32LE(start);
        int nameLen = s.ReadUInt8(start + 13);
        return size >= 16 && nameLen > 0 && 16 + nameLen <= size && start + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int ver = s.ReadUInt8(4) - '0';
        long pos = ver < 4 ? 8 : 10;
        while (pos + 4 < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long size = s.ReadUInt32LE(pos);
            if (size == 0) yield break;
            Require(size >= 16 && pos + size <= s.Length);
            int flags = s.ReadUInt16LE(pos + 4);
            int nameLen = s.ReadUInt8(pos + 13);
            Require(nameLen > 0 && 16 + nameLen <= size);
            string entryName = Name(s.ReadBytesAt(pos + 16, nameLen));
            long dataOff = pos + 16 + nameLen;
            long dataLen = size - (dataOff - pos);
            int packType = flags & 3;
            if (packType == 1)
            {
                Require(dataLen >= 4);
                long unpacked = s.ReadUInt32LE(dataOff);
                long payOff = dataOff + 4, payLen = dataLen - 4;
                yield return new(entryName, payOff, payLen, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(payLen + unpacked), budget);
                    return Wave2.KaguyaLz(Bytes(s, payOff, payLen, budget), (int)unpacked, ctx.CancellationToken);
                });
            }
            else if (packType == 2 && dataLen >= 0x14 && Magic(s, "BMR"u8, dataOff))
            {
                long unpackedBmr = s.ReadUInt32LE(dataOff + 4);
                yield return new(entryName, dataOff, dataLen, unpackedBmr, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(dataLen + unpackedBmr), budget);
                    return Wave2.UnpackBmr(Bytes(s, dataOff, dataLen, budget, ctx.CancellationToken), budget, ctx.CancellationToken);
                });
            }
            else if (packType == 2 && dataLen >= 8 && Magic(s, "BMR"u8, dataOff))
            {
                yield return new(entryName, dataOff, dataLen, s.ReadUInt32LE(dataOff + 4),
                    UnavailableReason: "Truncated LINK BMR header.");
            }
            else
            {
                yield return new(entryName, dataOff, dataLen);
            }
            pos = checked(pos + size);
        }
    }
}

// 4a. SAS5 IAR image archive (ref ArcFormats/Sas5/ArcIAR.cs)
public sealed class Sas5IarArchiveFormat()
    : ClassicArchive("archive.sas5.iar", "SAS5 IAR", "SAS5", ".iar")
{
    // A v4 writer counts one extra slot, but the first payload starts immediately
    // after the real table. Only accept that exact layout. Validate all offsets in Index.
    private static int EntryCount(IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 36 || limits.MaxProbeBytes < 36 || !Magic(s, "iar "u8)) return 0;
        int ver = s.ReadUInt16LE(4);
        int stride = ver < 3 ? 4 : 8;
        if (ver is < 1 or > 4 || s.Length < 32 + stride || limits.MaxProbeBytes < 32 + stride) return 0;
        long count = s.ReadUInt32LE(0x1C);
        if (count == 0 || count < s.ReadUInt32LE(0x18) || count > limits.MaxEntryCount) return 0;
        long first = stride == 4 ? s.ReadUInt32LE(32) : Wave2.I64At(s, 32);
        if (first >= s.Length) return 0;
        if (ver == 4 && count > 1 && first == 32 + (count - 1) * stride) count--;
        return first >= 32 + count * stride ? checked((int)count) : 0;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) => EntryCount(s, limits) > 0;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int ver = s.ReadUInt16LE(4);
        int count = EntryCount(s, c.Limits);
        Require(count > 0, "Invalid SAS5 IAR offset table.");
        int stride = ver < 3 ? 4 : 8;
        byte[] table = Bytes(s, 0x20, (long)count * stride, c.Limits.MaxIndexBytes);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "iar";
        long readOff(int i) => stride == 4 ? U32(table, i * 4) : Wave2.I64(table, i * 8);
        long cur = readOff(0);
        Require(cur >= 0x20L + table.Length && cur <= s.Length);
        for (int i = 0; i < count; i++)
        {
            long next = i + 1 == count ? s.Length : readOff(i + 1);
            Require(next >= cur && next <= s.Length);
            // Empty slots share the following offset. Keep the original IDs for delta references.
            if (next > cur) yield return new($"{baseName}#{i:D5}.iarbin", cur, next - cur);
            cur = next;
        }
    }
}

// 4b. SAS5 WAR audio archive (ref ArcFormats/Sas5/ArcWAR.cs)
public sealed class Sas5WarArchiveFormat()
    : ClassicArchive("archive.sas5.war", "SAS5 WAR", "SAS5", ".war")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x28 || !Magic(s, "war "u8)) return false;
        long count = s.ReadUInt32LE(8), stride = s.ReadUInt32LE(12);
        if (count <= 0 || count > limits.MaxEntryCount || stride < 0x18 || 0x10 + count * stride > s.Length)
            return false;
        long off = s.ReadUInt32LE(0x10), size = s.ReadUInt32LE(0x14);
        return off >= 0x10 + count * stride && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        int stride = Size(s.ReadUInt32LE(12), 4096);
        Require(stride >= 0x18);
        byte[] table = Bytes(s, 0x10, (long)count * stride, c.Limits.MaxIndexBytes);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "war";
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            long off = U32(table, p), size = U32(table, p + 4);
            int fmt = table[p + 0x14];
            Require(off >= 0x10L + table.Length);
            Bounds(off, size, s.Length);
            yield return fmt switch
            {
                0 => new($"{baseName}#{i:D5}.wav", off, size, size + 20,
                    ctx => Wave2.BuildWav(Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes))),
                2 => new($"{baseName}#{i:D5}.ogg", off, size),
                _ => new($"{baseName}#{i:D5}.bin", off, size)
            };
        }
    }
}

// 4c. SAS5 GAR video/resource archive (ref ArcFormats/Sas5/ArcGAR.cs)
public sealed class Sas5GarArchiveFormat()
    : ClassicArchive("archive.sas5.gar", "SAS5 GAR", "SAS5", ".gar")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x40 || !Magic(s, "GAR "u8) || s.ReadUInt32LE(4) != 1) return false;
        long indexOff = s.ReadUInt32LE(8);
        if (indexOff < 0x18 || indexOff + 0x20 > s.Length) return false;
        long count = (long)s.ReadUInt32LE(indexOff) - 1;
        return count > 0 && count <= limits.MaxEntryCount && checked(indexOff + 0x20 + count * 0x14) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = s.ReadUInt32LE(8);
        int blockStart = unchecked((int)s.ReadUInt32LE(0x14));
        int count = Size((long)s.ReadUInt32LE(indexOff) - 1, c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, indexOff + 0x20, count * 0x14L, c.Limits.MaxIndexBytes);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "gar";
        for (int i = 0, p = 0; i < count; i++, p += 0x14)
        {
            int block = I32(table, p);
            if (block == blockStart) continue;
            long off = U32(table, p + 4), size = U32(table, p + 12);
            Bounds(off, size, s.Length);
            string ext = block > blockStart ? ".bin" : ".meta";
            yield return new($"{baseName}#{i:D5}{ext}", off, size);
        }
    }
}

// 5. Liar-soft XFL (ref ArcFormats/Liar/ArcXFL.cs)
public sealed class LiarXflArchiveFormat()
    : ClassicArchive("archive.liar.xfl", "Liar-soft XFL", "Liar-soft", ".xfl")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 52 || !Magic(s, "LB\x01\0"u8)) return false;
        long dirSize = s.ReadUInt32LE(4), count = s.ReadUInt32LE(8);
        return count > 0 && count <= limits.MaxEntryCount && dirSize >= count * 40 && 12 + dirSize <= s.Length;
    }

    private const int MaxNestingDepth = 8;
    private const int MaxDirectories = 4096;

    private sealed class XflFrame(byte[] table, int count, long dataOff, long maxOff, string dir, int depth)
    {
        public byte[] Table { get; } = table;
        public int Count { get; } = count;
        public long DataOff { get; } = dataOff;
        public long MaxOff { get; } = maxOff;
        public string Dir { get; } = dir;
        public int Depth { get; } = depth;
        public int NextIndex { get; set; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long used = 0;
        long pathBytes = 0;
        int emitted = 0;
        int visitedDirs = 0;
        var stack = new Stack<XflFrame>();
        stack.Push(LoadDir(s, 0, s.Length, "", 0, c, ref used, ref visitedDirs));
        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (frame.NextIndex >= frame.Count)
            {
                stack.Pop();
                continue;
            }
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = frame.NextIndex++ * 40;
            string rawName = Name(frame.Table.AsSpan(p, 32));
            string full = string.IsNullOrEmpty(frame.Dir) ? rawName : $"{frame.Dir}/{rawName}";
            pathBytes = checked(pathBytes + (long)full.Length * 2L);
            Size(pathBytes, c.Limits.MaxMetadataBytes);
            long off = checked(frame.DataOff + U32(frame.Table, p + 32));
            long size = U32(frame.Table, p + 36);
            Bounds(off, size, frame.MaxOff);
            if (rawName.EndsWith(".xfl", StringComparison.OrdinalIgnoreCase) && size >= 52 && Magic(s, "LB\x01\0"u8, off))
            {
                stack.Push(LoadDir(s, off, off + size, full, frame.Depth + 1, c, ref used, ref visitedDirs));
            }
            else
            {
                Size(emitted + 1L, c.Limits.MaxEntryCount);
                emitted++;
                yield return new(full, off, size);
            }
        }
    }

    private static XflFrame LoadDir(IBinarySource s, long baseOff, long maxOff, string dir, int depth,
        OperationContext c, ref long used, ref int visitedDirs)
    {
        Require(depth <= MaxNestingDepth, "XFL nesting depth exceeded.");
        Require(++visitedDirs <= MaxDirectories, "XFL directory count exceeded.");
        long dirSize = s.ReadUInt32LE(baseOff + 4);
        int count = Size(s.ReadUInt32LE(baseOff + 8), c.Limits.MaxEntryCount);
        long dataOff = checked(baseOff + dirSize + 12);
        Require(dirSize >= count * 40L && dataOff <= maxOff);
        byte[] table = Bytes(s, baseOff + 12, count * 40L, checked(c.Limits.MaxIndexBytes - used));
        used = checked(used + table.Length);
        return new XflFrame(table, count, dataOff, maxOff, dir, depth);
    }
}

// 6. NekoPack NEKOPACK/1 (ref ArcFormats/Nekopack/ArcNEKO.cs)
public sealed class NekoPackArchiveFormat()
    : ClassicArchive("archive.nekopack.dat", "NekoPack DAT", "NekoPack", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x28 || !Magic(s, "NEKOPACK"u8) || s.ReadUInt32LE(0x0C) != 0) return false;
        long len = s.ReadUInt32LE(0x14);
        if (len < 16 || len > limits.MaxIndexBytes || 0x18 + len > s.Length) return false;
        byte[] first = new byte[Math.Min(16, (int)((len + 7) & ~7))];
        s.ReadExactlyAt(0x18, first);
        Decrypt(s.ReadUInt32LE(0x10), first);
        uint dirCount = U32(first, 4);
        return dirCount > 0 && dirCount <= limits.MaxEntryCount;
    }

    private static ulong PAddW(ulong a, ulong b)
    {
        ulong r = 0;
        for (int shift = 0; shift < 64; shift += 16)
            r |= ((((a >> shift) & 0xFFFF) + ((b >> shift) & 0xFFFF)) & 0xFFFF) << shift;
        return r;
    }

    private static void Decrypt(uint hash, byte[] buf)
    {
        uint v2 = hash ^ (hash + 1566083941u);
        uint v3 = v2 ^ (hash - 899497514u);
        ulong lo = v3 ^ (v2 - 1894007588u);
        ulong key = lo | ((lo ^ (v3 + 1812433253u)) << 32);
        for (int p = 0; p + 8 <= buf.Length; p += 8)
        {
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(p)) ^ key;
            key = PAddW(key, v);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(p), v);
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexHash = s.ReadUInt32LE(0x10);
        int indexLen = Size(s.ReadUInt32LE(0x14), c.Limits.MaxIndexBytes);
        int aligned = checked((indexLen + 7) & ~7);
        var buf = new byte[aligned];
        s.ReadExactlyAt(0x18, buf.AsSpan(0, indexLen));
        Decrypt(indexHash, buf);

        int p = 0;
        long cur = 0x18L + indexLen;
        while (p < indexLen)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(p + 8 <= indexLen);
            uint dirHash = U32(buf, p);
            int fileCount = Size(U32(buf, p + 4), c.Limits.MaxEntryCount);
            p += 8;
            for (int i = 0; i < fileCount; i++)
            {
                Require(p + 8 <= indexLen);
                uint fileHash = U32(buf, p);
                long size = U32(buf, p + 4);
                p += 8;
                Bounds(cur, checked(8 + size), s.Length);
                long blockOff = cur;
                cur = checked(cur + size + 8);
                string ext = ".bin";
                if (size >= 4)
                {
                    uint eh = s.ReadUInt32LE(blockOff);
                    var head = new byte[Math.Min(16, (int)((Math.Min(size, 16) + 7) & ~7))];
                    s.ReadExactlyAt(blockOff + 8, head.AsSpan(0, (int)Math.Min(size, head.Length)));
                    if (eh != 0) Decrypt(eh, head);
                    ext = Wave2.DetectExt(head);
                }
                yield return new($"{dirHash:X8}/{fileHash:X8}{ext}", blockOff, size + 8, size, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + 8), budget);
                    uint eh = s.ReadUInt32LE(blockOff);
                    int elen = Size(s.ReadUInt32LE(blockOff + 4), budget);
                    Require(elen == size);
                    int eAligned = checked((elen + 7) & ~7);
                    var data = new byte[eAligned];
                    s.ReadExactlyAt(blockOff + 8, data.AsSpan(0, elen));
                    if (eh != 0) Decrypt(eh, data);
                    return data.Length == elen ? data : data[..elen];
                });
            }
        }
    }
}

// 7. Propeller MPK (tail XOR table, ref ArcFormats/Propeller/ArcMPK.cs; distinct from MAGES MPK)
public sealed class PropellerMpkArchiveFormat()
    : ClassicArchive("archive.propeller.mpk", "Propeller MPK", "Propeller", ".mpk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 48 || Magic(s, "MPK\0\0\0\x02\0"u8)) return false;
        long indexOff = s.ReadUInt32LE(0), count = s.ReadUInt32LE(4);
        if (indexOff < 8 || count <= 0 || count > limits.MaxEntryCount) return false;
        if (checked(indexOff + count * 40L) > s.Length) return false;
        byte[] first = s.ReadBytesAt(indexOff, 40);
        byte key = first[0x1F];
        for (int i = 0; i < first.Length; i++) first[i] ^= key;
        int start = first[0] == '\\' ? 1 : 0;
        int end = first.AsSpan(start, 0x20 - start).IndexOf((byte)0);
        if (end <= 0) return false;
        string entryName = Sjis.GetString(first, start, end);
        long off = U32(first, 0x20), size = U32(first, 0x24);
        return Wave2.IsCleanName(entryName) && off >= 8 && checked(off + size) <= indexOff;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = s.ReadUInt32LE(0);
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, indexOff, count * 40L, c.Limits.MaxIndexBytes);
        byte key = table[0x1F];
        for (int i = 0; i < table.Length; i++) table[i] ^= key;
        for (int i = 0, p = 0; i < count; i++, p += 40)
        {
            int start = table[p] == '\\' ? 1 : 0;
            string entryName = Name(table.AsSpan(p + start, 0x20 - start));
            long off = U32(table, p + 0x20), size = U32(table, p + 0x24);
            Require(off >= 8);
            Bounds(off, size, s.Length);
            bool xorMsc = entryName.EndsWith(".msc", StringComparison.OrdinalIgnoreCase) && size > 0 && s.ReadUInt8(off) == 0x88;
            yield return xorMsc
                ? new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    for (int j = 0; j < data.Length; j++) data[j] ^= 0x88;
                    return data;
                })
                : new(entryName, off, size);
        }
    }
}

// 8. Palette PACK2 (ref ArcFormats/Palette/ArcPAK2.cs)
public sealed class PalettePak2ArchiveFormat()
    : ClassicArchive("archive.palette.pack2", "Palette PACK2", "Palette", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 20 && Magic(s, "\x05PACK2"u8) &&
        s.ReadUInt32LE(6) is > 0 and var count && count <= limits.MaxEntryCount;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(6), c.Limits.MaxEntryCount);
        long pos = 10, used = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 1 <= s.Length);
            int nameLen = s.ReadUInt8(pos++);
            Require(nameLen > 0 && pos + nameLen + 8 <= s.Length);
            Size(used += nameLen + 9L, c.Limits.MaxIndexBytes);
            byte[] nb = s.ReadBytesAt(pos, nameLen);
            for (int j = 0; j < nb.Length; j++) nb[j] ^= 0xFF;
            pos += nameLen;
            string entryName = Sjis.GetString(nb);
            long off = s.ReadUInt32LE(pos), size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// 9. Terios ARCX (ref ArcFormats/ArcARCX.cs)
public sealed class TeriosArcxArchiveFormat()
    : ClassicArchive("archive.terios.arcx", "Terios ARCX", "Terios / ARCX", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x90 && Magic(s, "ARCX"u8) &&
        s.ReadUInt32LE(4) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(0x10L + count * 128L) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x10, count * 128L, c.Limits.MaxIndexBytes);
        for (int i = 0, p = 0; i < count; i++, p += 128)
        {
            string entryName = Name(table.AsSpan(p, 100));
            long off = U32(table, p + 100), size = U32(table, p + 104), unpacked = U32(table, p + 108);
            bool packed = table[p + 119] != 0;
            Bounds(off, size, s.Length);
            yield return packed
                ? new(entryName, off, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpacked), budget);
                    return Wave2.Lzss(Bytes(s, off, size, budget), (int)unpacked);
                })
                : new(entryName, off, size);
        }
    }
}

// 10. GsWin / GsPack DataPack5 / GsPack4/5 (ref ArcFormats/GsPack/ArcGsPack.cs)
public sealed class GsWinDataPack5ArchiveFormat()
    : ClassicArchive("archive.gswin.datapack5", "GsPack DataPack5", "GsWin / GsPack", ".pak", ".dat", ".pa_")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x48 &&
        (Magic(s, "DataPack5"u8) || Magic(s, "GsPack5"u8) || Magic(s, "GsPack4"u8)) &&
        s.ReadUInt32LE(0x34) <= 0xFFFFFF &&
        s.ReadUInt32LE(0x3C) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(s.ReadUInt32LE(0x44) + s.ReadUInt32LE(0x34)) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int verMajor = s.ReadUInt16LE(0x32);
        long indexSize = s.ReadUInt32LE(0x34);
        uint enc = s.ReadUInt32LE(0x38);
        int count = Size(s.ReadUInt32LE(0x3C), c.Limits.MaxEntryCount);
        long dataOff = s.ReadUInt32LE(0x40);
        long indexOff = s.ReadUInt32LE(0x44);
        int stride = verMajor < 5 ? 0x48 : 0x68;
        int unpackedSize = Size((long)count * stride, c.Limits.MaxIndexBytes);
        byte[] index;
        if (indexSize != 0)
        {
            byte[] packed = Bytes(s, indexOff, indexSize, c.Limits.MaxIndexBytes);
            if ((enc & 1) != 0)
                for (int i = 0; i < packed.Length; i++) packed[i] ^= (byte)i;
            index = Wave2.Lzss(packed, unpackedSize);
        }
        else
        {
            index = Bytes(s, indexOff, unpackedSize, c.Limits.MaxIndexBytes);
        }
        bool encData = (enc & 2) != 0;
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            string entryName = Name(index.AsSpan(p, 0x40));
            if (entryName.Length == 0) continue;
            long off = checked(dataOff + U32(index, p + 0x40));
            long size = U32(index, p + 0x44);
            Bounds(off, size, s.Length);
            if (!encData && !entryName.Contains('.') && size >= 4)
                entryName += Wave2.DetectExt(s.ReadBytesAt(off, (int)Math.Min(12, size)));
            yield return encData
                ? new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    uint key = 0;
                    foreach (char ch in entryName)
                        key = unchecked(key * 37u + (uint)(ch | 0x20));
                    for (int j = 0; j + 4 <= data.Length; j += 4)
                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(j), U32(data, j) ^ key);
                    return data;
                })
                : new(entryName, off, size);
        }
    }
}

// 11. DenSDK DAF2 (ref ArcFormats/DenSDK/ArcDAF.cs; also supports 48B MapleColors2 records)
public sealed class CadathDaf2ArchiveFormat()
    : ClassicArchive("archive.densdk.daf2", "DenSDK DAF2", "DenSDK", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x34 || !Magic(s, "DAF2"u8)) return false;
        uint key = ReadKey(s);
        long count = s.ReadUInt32LE(8) ^ key;
        long packed = s.ReadUInt32LE(0x10) ^ key;
        long unpacked = s.ReadUInt32LE(0x14) ^ key;
        return count > 0 && count <= limits.MaxEntryCount && unpacked >= count * 0x18L &&
               checked(0x30L + packed) <= s.Length;
    }

    private static uint ReadKey(IBinarySource s) =>
        ((uint)s.ReadUInt8(0x20) << 24) | ((uint)s.ReadUInt8(0x25) << 16) |
        ((uint)s.ReadUInt8(0x2A) << 8) | s.ReadUInt8(0x2F);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint key = ReadKey(s);
        int count = Size(s.ReadUInt32LE(8) ^ key, c.Limits.MaxEntryCount);
        long packedSize = s.ReadUInt32LE(0x10) ^ key;
        int unpackedSize = Size(s.ReadUInt32LE(0x14) ^ key, c.Limits.MaxIndexBytes);
        bool indexPacked = s.ReadUInt32LE(0x18) == 1;
        long headerBase = s.ReadUInt32LE(0x1C) ^ key;
        long baseOffset = headerBase >= 0x30L + (indexPacked ? packedSize : unpackedSize) && headerBase <= s.Length
            ? headerBase : 0x30L + (indexPacked ? packedSize : unpackedSize);
        byte[] index = indexPacked
            ? Inflate(Bytes(s, 0x30, packedSize, c.Limits.MaxIndexBytes), unpackedSize, c.Limits.MaxIndexBytes, true)
            : Bytes(s, 0x30, unpackedSize, c.Limits.MaxIndexBytes);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x18 <= index.Length);
            int entrySize = Size(U32(index, p) ^ key, index.Length - p);
            /*
             * Two layouts exist:
             *   compact: 0x14-byte header (packed flag at 0x10), then a variable-length name;
             *   legacy : 0x34-byte header (packed flag at 0x30), then a name.
             * MapleColors2 has compact records longer than 0x34 (e.g. 0x38 for a 0x24-byte
             * name), so record length alone cannot identify the layout. Choose the layout
             * whose packed flag is 0/1 and whose name is non-empty printable text.
             */
            Require(entrySize >= 0x18);
            bool compact = entrySize <= 0x34;
            if (entrySize > 0x34)
            {
                bool compactFlag = (U32(index, p + 0x10) ^ key) <= 1;
                bool legacyFlag = (U32(index, p + 0x30) ^ key) <= 1;
                bool compactName = IsPlausibleEntryName(index.AsSpan(p + 0x14, entrySize - 0x14));
                bool legacyName = IsPlausibleEntryName(index.AsSpan(p + 0x34, entrySize - 0x34));
                if (compactFlag && compactName)
                    compact = true;
                else if (legacyFlag && legacyName)
                    compact = false;
                else if (compactName && !legacyName)
                    compact = true;
                else
                    compact = false;
            }
            else
            {
                Require(IsPlausibleEntryName(index.AsSpan(p + 0x14, entrySize - 0x14)));
            }
            long off = checked(baseOffset + (U32(index, p + 4) ^ key));
            long size = U32(index, p + 8) ^ key;
            long unpacked = U32(index, p + 0xC) ^ key;
            bool isPacked = (compact ? U32(index, p + 0x10) : U32(index, p + 0x30)) != 0;
            int nameOff = compact ? 0x14 : 0x34;
            string entryName = Name(index.AsSpan(p + nameOff, entrySize - nameOff));
            p += entrySize;
            Bounds(off, size, s.Length);
            if (isPacked)
            {
                yield return new(entryName, off, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpacked), budget);
                    return Inflate(Bytes(s, off, size, budget), unpacked, budget, true);
                });
            }
            else
            {
                long cleanSize = unpacked > 0 && unpacked <= size ? unpacked : size;
                yield return new(entryName, off, cleanSize);
            }
        }
    }

    private static bool IsPlausibleEntryName(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end == 0) return false;
        ReadOnlySpan<byte> name = end < 0 ? bytes : bytes[..end];
        if (name.IsEmpty) return false;
        foreach (byte value in name)
        {
            if (value < 0x20 || value == 0x7F) return false;
        }
        return true;
    }
}

// 12. Cadath KAR (ref ArcFormats/Cadath/ArcKAR.cs)
public sealed class CadathKarArchiveFormat()
    : FixedRecordArchive("archive.cadath.kar", "Cadath KAR", "Cadath", "KAR\0", 4, 12, 0x28, ".bin")
{
    protected override Item Record(byte[] t, int p, long data, IBinarySource s)
    {
        string entryName = Name(t.AsSpan(p, 0x20));
        long size = U32(t, p + 0x20), off = U32(t, p + 0x24);
        int div = entryName.EndsWith(".ns6", StringComparison.OrdinalIgnoreCase) ? 7
            : entryName.EndsWith(".ns5", StringComparison.OrdinalIgnoreCase) ? 13 : 0;
        if (div == 0) return new(entryName, off, size);
        byte key = (byte)(size / div);
        return new(entryName, off, size, size, ctx =>
        {
            byte[] buf = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
            for (int i = 0; i < buf.Length; i++) buf[i] ^= key;
            return buf;
        });
    }
}

// 13. IKURA GDL / D.O. SM2MPX10 (ref ArcFormats/Ikura/ArcDRS.cs)
public sealed class DoSm2ArchiveFormat()
    : ClassicArchive("archive.ikura.sm2mpx10", "IKURA SM2MPX10", "IKURA GDL / D.O.", "")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x34 && Magic(s, "SM2MPX10"u8) &&
        s.ReadUInt32LE(8) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(0x20L + count * 0x14L) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x20, count * 0x14L, c.Limits.MaxIndexBytes);
        byte[]? isfSecret = null;
        for (int i = 0, p = 0; i < count; i++, p += 0x14)
        {
            string probeName = Name(table.AsSpan(p, 12));
            bool scriptEntry = probeName.EndsWith(".isf", StringComparison.OrdinalIgnoreCase) ||
                               probeName.EndsWith(".snr", StringComparison.OrdinalIgnoreCase);
            long probeOff = U32(table, p + 12), probeSize = U32(table, p + 16);
            if (!scriptEntry || probeSize <= 0x10 || probeOff < 0 || probeOff + probeSize > s.Length)
                continue;
            if (!Magic(s, IkuraIsfCodec.FilterMagic, probeOff + probeSize - 0x10)) continue;
            isfSecret = IkuraIsfCodec.TryRecoverSecretAsync(s, probeOff, probeSize, c).GetAwaiter().GetResult();
            break;
        }
        for (int i = 0, p = 0; i < count; i++, p += 0x14)
        {
            string entryName = Name(table.AsSpan(p, 12)).ToLowerInvariant();
            long off = U32(table, p + 12), size = U32(table, p + 16);
            Bounds(off, size, s.Length);
            bool script = entryName.EndsWith(".isf", StringComparison.Ordinal) || entryName.EndsWith(".snr", StringComparison.Ordinal);
            if (!script || size <= 0x10)
            {
                yield return new(entryName, off, size);
                continue;
            }
            if (Magic(s, IkuraIsfCodec.FilterMagic, off + size - 0x10))
            {
                if (isfSecret is null)
                {
                    yield return new(entryName, off, size,
                        UnavailableReason: "SECRETFILTER100a-encrypted ISF script: no matching ISF secret table was found in a companion executable.");
                    continue;
                }
                byte[] secret = isfSecret;
                yield return new(entryName, off, size, size - 0x10, ctx =>
                {
                    byte[] data = Bytes(s, off, size - 0x10, ctx.Limits.MaxMemoryCacheBytes);
                    IkuraIsfCodec.Decode(secret, data);
                    IkuraIsfCodec.ApplyTransform(data);
                    return data;
                });
                continue;
            }
            int sig = s.ReadUInt16LE(off + 4);
            if (sig is 0x9795 or 0xD197 or 0xCE89)
            {
                yield return new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    IkuraIsfCodec.ApplyTransform(data);
                    return data;
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// 14. G2 GCEX (ref ArcFormats/G2/ArcGCEX.cs)
public sealed class G2GcexArchiveFormat()
    : ClassicArchive("archive.g2.gcex", "G2 GCEX", "G2", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x30 || !Magic(s, "GCEX"u8) || s.ReadUInt32LE(4) != 0) return false;
        long indexOff = Wave2.I64At(s, 8);
        if (indexOff < 0x10 || indexOff + 0x20 > s.Length || !Magic(s, "GCE3"u8, indexOff)) return false;
        long count = s.ReadUInt32LE(indexOff + 0x18);
        return count > 0 && count <= limits.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = Wave2.I64At(s, 8);
        bool indexPacked = s.ReadUInt32LE(indexOff + 4) == 0x11;
        long indexSize = s.ReadUInt32LE(indexOff + 8);
        int count = Size(s.ReadUInt32LE(indexOff + 0x18), c.Limits.MaxEntryCount);
        byte[] index;
        if (indexPacked)
        {
            Require(indexSize >= 0x28);
            int unpacked = Size(s.ReadUInt32LE(indexOff + 0x20), c.Limits.MaxIndexBytes);
            byte[] packed = Bytes(s, indexOff + 0x28, indexSize - 0x28, c.Limits.MaxIndexBytes);
            index = UnpackGce(packed, unpacked, c.CancellationToken);
        }
        else
        {
            Require(indexSize >= 0x20);
            index = Bytes(s, indexOff + 0x20, indexSize - 0x20, c.Limits.MaxIndexBytes);
        }
        int pIdx = 0, pName = checked(0x20 * count);
        long cur = 0x10;
        for (int i = 0; i < count; i++)
        {
            Require(pIdx + 0x20 <= index.Length && pName + 2 <= index.Length);
            int nameLen = U16(index, pName);
            Require(nameLen > 0 && pName + 2 + nameLen <= index.Length);
            long size = U32(index, pIdx + 0x18);
            long unpacked = U32(index, pIdx + 0x10);
            if (size != 0)
            {
                string entryName = Sjis.GetString(index, pName + 2, nameLen);
                long off = cur;
                Bounds(off, size, s.Length);
                bool packed = size != unpacked && size >= 8 && Magic(s, "GCE"u8, off);
                yield return packed
                    ? new(entryName, off, size, unpacked, ctx =>
                    {
                        long budget = ctx.Limits.MaxMemoryCacheBytes;
                        Size(checked(size + unpacked), budget);
                        return UnpackGce(Bytes(s, off, size, budget), (int)unpacked, ctx.CancellationToken);
                    })
                    : new(entryName, off, size);
                cur = checked(cur + size);
            }
            pIdx += 0x20;
            pName += 2 + nameLen;
        }
    }

    internal static byte[] UnpackGce(byte[] src, int unpackedSize, CancellationToken ct)
    {
        Require(unpackedSize >= 0);
        var output = new byte[unpackedSize];
        var frame = new int[0x10000];
        int pos = 0, dst = 0;
        while (src.Length - pos >= 8 && dst < output.Length)
        {
            ct.ThrowIfCancellationRequested();
            uint tag = U32(src, pos);
            int segLen = Size(U32(src, pos + 4), output.Length - dst);
            pos = checked(pos + 8);
            if (tag == 0x30454347u) // "GCE0"
            {
                Require(segLen <= src.Length - pos, "Truncated GCE0 segment.");
                src.AsSpan(pos, segLen).CopyTo(output.AsSpan(dst));
                pos = checked(pos + segLen);
                dst = checked(dst + segLen);
            }
            else if (tag == 0x31454347u) // "GCE1"
            {
                Require(src.Length - pos >= 16, "Truncated GCE1 header.");
                int dataLen = Size(U32(src, pos + 4), src.Length - pos - 16);
                int cmdLen = Size(U32(src, pos + 12), src.Length - pos - 16 - dataLen);
                int dp = checked(pos + 16), cmdBase = checked(dp + dataLen), cmdEnd = checked(cmdBase + cmdLen);
                int cpos = cmdBase, bitPos = 8;
                int GetBit()
                {
                    if (bitPos-- == 0)
                    {
                        cpos++;
                        bitPos = 7;
                        Require(cpos < cmdEnd, "Truncated GCE1 control stream.");
                    }
                    Require(cpos < cmdEnd, "Truncated GCE1 control stream.");
                    return (src[cpos] >> bitPos) & 1;
                }
                int GetLen()
                {
                    if (GetBit() != 0) return 0;
                    int digits = 0;
                    while (GetBit() == 0) { digits++; Require(digits < 31); }
                    int v = 1 << digits;
                    while (digits-- > 0) v |= GetBit() << digits;
                    return v;
                }
                int dstEnd = checked(dst + segLen), framePos = 0;
                while (dst < dstEnd)
                {
                    int n = GetLen();
                    Require(n >= 0 && n <= cmdBase - dp && n <= dstEnd - dst, "GCE1 literal overflow.");
                    for (int k = 0; k < n; k++)
                    {
                        frame[framePos] = dst;
                        byte b = src[dp++];
                        framePos = ((framePos << 8) | b) & 0xFFFF;
                        output[dst++] = b;
                    }
                    if (dst >= dstEnd) break;
                    n = checked(GetLen() + 1);
                    int match = frame[framePos];
                    Require(match >= 0 && match < dst && n > 0 && n <= dstEnd - dst, "GCE1 match overflow.");
                    for (int k = 0; k < n; k++)
                    {
                        frame[framePos] = dst;
                        byte b = output[match++];
                        framePos = ((framePos << 8) | b) & 0xFFFF;
                        output[dst++] = b;
                    }
                }
                pos = cmdEnd;
            }
            else
            {
                throw new InvalidDataException("Unknown GCE compression chunk.");
            }
        }
        Require(dst == output.Length, "Truncated GCE stream.");
        return output;
    }
}

// 15. BasiL MIF (ref ArcFormats/Basil/ArcMIF.cs)
public sealed class BasilMifArchiveFormat()
    : FixedRecordArchive("archive.basil.mif", "BasiL MIF", "BasiL", "MIF\0", 4, 8, 0x18, ".mif")
{
    protected override Item Record(byte[] t, int p, long data, IBinarySource s) =>
        new(Name(t.AsSpan(p, 0x10)), U32(t, p + 0x10), U32(t, p + 0x14));
}

// 16. Flying Shine / S.M.L. PackOnly & PackPlus (tail-indexed CARNIVAL variant + ArcPD.cs header-indexed variant)
public sealed class SmlPackOnlyArchiveFormat()
    : ClassicArchive("archive.flyingshine.pd", "Flying Shine PD", "Flying Shine / S.M.L.", ".pd")
{
    private static bool IsTail(IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x34 + 48) return false;
        long count = s.ReadUInt32LE(0x2C), indexOff = s.ReadUInt32LE(0x30);
        return count > 0 && count <= limits.MaxEntryCount &&
               indexOff >= 0x34 && checked(indexOff + count * 48L) == s.Length;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x48 || (!Magic(s, "PackOnly"u8) && !Magic(s, "PackPlus"u8))) return false;
        if (IsTail(s, limits)) return true;
        long count = s.ReadUInt32LE(0x40);
        return count > 0 && count <= limits.MaxEntryCount && checked(0x48L + count * 0x90L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool plus = Magic(s, "PackPlus"u8);
        if (IsTail(s, c.Limits))
        {
            int count = Size(s.ReadUInt32LE(0x2C), c.Limits.MaxEntryCount);
            long indexOff = s.ReadUInt32LE(0x30);
            byte[] table = Bytes(s, indexOff, count * 48L, c.Limits.MaxIndexBytes);
            for (int i = 0, p = 0; i < count; i++, p += 48)
            {
                string entryName = Name(table.AsSpan(p, 39));
                int shift = unchecked((sbyte)table[p + 39]);
                long off = unchecked((uint)(I32(table, p + 40) - shift));
                long size = unchecked((uint)(I32(table, p + 44) - shift));
                Require(off >= 0x34);
                Bounds(off, size, indexOff);
                yield return new(entryName, off, size);
            }
            yield break;
        }
        int hdrCount = Size(s.ReadUInt32LE(0x40), c.Limits.MaxEntryCount);
        byte[] hdrTable = Bytes(s, 0x48, hdrCount * 0x90L, c.Limits.MaxIndexBytes);
        for (int i = 0, p = 0; i < hdrCount; i++, p += 0x90)
        {
            string entryName = Name(hdrTable.AsSpan(p, 0x80));
            long off = Wave2.I64(hdrTable, p + 0x80);
            long size = U32(hdrTable, p + 0x88);
            Require(off >= 0x48L + hdrTable.Length);
            Bounds(off, size, s.Length);
            yield return plus
                ? new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                    return data;
                })
                : new(entryName, off, size);
        }
    }
}

// 17. YOX ADV+++ (ref ArcFormats/Yox/ArcYOX.cs)
public sealed class YoxArchiveFormat()
    : ClassicArchive("archive.yox.dat", "YOX ADV+++", "YOX", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x18 || !Magic(s, "YOX\0"u8)) return false;
        long indexOff = s.ReadUInt32LE(8), count = s.ReadUInt32LE(0xC);
        return count > 0 && count <= limits.MaxEntryCount && indexOff >= 0x10 &&
               checked(indexOff + count * 8L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = s.ReadUInt32LE(8);
        int count = Size(s.ReadUInt32LE(0xC), c.Limits.MaxEntryCount);
        int stride = TryTable(s, indexOff, count, 8, c.Limits.MaxIndexBytes, out byte[] table) ? 8
            : TryTable(s, indexOff, count, 16, c.Limits.MaxIndexBytes, out table) ? 16
            : throw new InvalidDataException("Invalid YOX entry table.");
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            long off = U32(table, p), size = U32(table, p + 4);
            bool packed = size >= 0x16 && Magic(s, "YOX\0"u8, off) && (s.ReadUInt32LE(off + 4) & 2) != 0;
            if (packed)
            {
                long unpacked = s.ReadUInt32LE(off + 8);
                long payOff = off + 0x10, payLen = size - 0x10;
                yield return new($"{i:D5}.bin", payOff, payLen, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(payLen + unpacked), budget);
                    return Inflate(Bytes(s, payOff, payLen, budget), unpacked, budget, true);
                });
            }
            else
            {
                string ext = size >= 2 ? Wave2.DetectExt(s.ReadBytesAt(off, (int)Math.Min(12, size))) : ".bin";
                yield return new($"{i:D5}{ext}", off, size);
            }
        }
    }

    private static bool TryTable(IBinarySource s, long indexOff, int count, int stride, long maxIndex, out byte[] table)
    {
        table = [];
        if (checked(indexOff + (long)count * stride) > s.Length) return false;
        byte[] buf = Bytes(s, indexOff, (long)count * stride, maxIndex);
        for (int p = 0; p < buf.Length; p += stride)
        {
            long off = U32(buf, p), size = U32(buf, p + 4);
            if (size == 0 || off < 0x10 || checked(off + size) > s.Length) return false;
        }
        table = buf;
        return true;
    }
}

// 18. LunaSoft PAK ("ぱく", magic 82 CF 82 AD, ref ArcFormats/LunaSoft/ArcPAC.cs)
public sealed class LeafPakuArchiveFormat()
    : ClassicArchive("archive.lunasoft.paku", "LunaSoft PAK (ぱく)", "LunaSoft", ".pac")
{
    private static readonly byte[] PakuMagic = [0x82, 0xCF, 0x82, 0xAD];

    // Gracefully probe optional Wave2Schemes.json (PAK/LEAF) without failing when absent.
    private static readonly Lazy<bool> HasOptionalScheme = new(() =>
    {
        using var doc = Wave2.TryLoadEmbeddedJson("GalForge.Wave2Schemes.json");
        return doc is not null && doc.RootElement.TryGetProperty("PAK/LEAF", out _);
    });

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x11C && Magic(s, PakuMagic) &&
        s.ReadUInt32LE(4) is > 0 and var count && count <= limits.MaxEntryCount &&
        s.ReadUInt32LE(8) < s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        _ = HasOptionalScheme.Value;
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        long baseOff = s.ReadUInt32LE(8);
        var items = TryRead(s, count, baseOff, longOffsets: false, c.Limits.MaxIndexBytes)
            ?? TryRead(s, count, baseOff, longOffsets: true, c.Limits.MaxIndexBytes)
            ?? throw new InvalidDataException("Invalid LunaSoft PAK index.");
        return items;
    }

    private static List<Item>? TryRead(IBinarySource s, int count, long baseOff, bool longOffsets, long maxIndex)
    {
        int sizePos = longOffsets ? 0x108 : 0x104;
        int stride = sizePos + 8;
        if (checked(0x10L + (long)count * stride) > s.Length) return null;
        byte[] table = Bytes(s, 0x10, (long)count * stride, maxIndex);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            uint nameLen = U32(table, p + sizePos + 4);
            if (nameLen is 0 or > 0x100) return null;
            string entryName = Name(table.AsSpan(p, (int)nameLen));
            if (!Wave2.IsCleanName(entryName)) return null;
            long relOff = longOffsets ? Wave2.I64(table, p + 0x100) : U32(table, p + 0x100);
            long size = U32(table, p + sizePos);
            if (relOff < 0 || relOff > s.Length - baseOff) return null;
            long off = baseOff + relOff;
            if (size < 0 || size > s.Length - off) return null;
            items.Add(new(entryName, off, size));
        }
        return items;
    }
}

// 19. M no Violet DAT (strict no-magic 76B record table, ref ArcFormats/MnoViolet/ArcMnoViolet.cs)
public sealed class HellGuideDatArchiveFormat()
    : ClassicArchive("archive.mnoviolet.dat", "M no Violet DAT", "M no Violet", ".dat")
{
    private const int NameWidth = 68;
    private const int Stride = 76;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + Stride) return false;
        long count = s.ReadUInt32LE(0);
        if (count <= 0 || count > limits.MaxEntryCount) return false;
        long dataStart = checked(4L + count * Stride);
        if (dataStart >= s.Length) return false;
        byte[] first = s.ReadBytesAt(4, Stride);
        long size0 = U32(first, NameWidth), off0 = U32(first, NameWidth + 4);
        if (off0 != dataStart || checked(off0 + size0) > s.Length) return false;
        int end = first.AsSpan(0, NameWidth).IndexOf((byte)0);
        if (end <= 0) return false;
        string name0 = Sjis.GetString(first, 0, end);
        if (!Wave2.IsCleanName(name0)) return false;
        if (count == 1) return off0 + size0 == s.Length;
        long off1 = s.ReadUInt32LE(4 + Stride + NameWidth + 4);
        return off1 == off0 + size0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(0), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 4, count * (long)Stride, c.Limits.MaxIndexBytes);
        long cur = 4L + table.Length;
        for (int i = 0, p = 0; i < count; i++, p += Stride)
        {
            string entryName = Name(table.AsSpan(p, NameWidth));
            long size = U32(table, p + NameWidth), off = U32(table, p + NameWidth + 4);
            Require(off == cur, "Non-contiguous M no Violet DAT entry offset.");
            Bounds(off, size, s.Length);
            cur = checked(cur + size);
            yield return new(entryName, off, size);
        }
    }
}

// 20. F&C Co. FC01 MRG (ref ArcFormats/FC01/ArcMRG.cs)
public sealed class Fc01MrgArchiveFormat()
    : ClassicArchive("archive.fc01.mrg", "F&C FC01 MRG", "F&C Co.", ".mrg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x50 || !Magic(s, "MRG\0"u8)) return false;
        int k1 = s.ReadUInt16LE(4), k2 = s.ReadUInt16LE(6);
        if (k2 >= 2 || (k2 != 0 && k1 == 0)) return false;
        long indexEnd = s.ReadUInt32LE(8), count = s.ReadUInt32LE(12);
        long indexSize = indexEnd - 0x10;
        return count > 0 && count <= limits.MaxEntryCount &&
               indexSize >= (count + 1) * 0x20 && indexEnd <= s.Length && s.Length <= uint.MaxValue;
    }

    private static byte? GuessKey(byte[] index, uint fileSize)
    {
        if (index.Length < 4) return null;
        byte v = Wave2.RotL8(index[^1], 1);
        byte key = (byte)(v ^ (fileSize >> 24));
        int remaining = 1;
        uint last = (byte)(v ^ key);
        for (int i = index.Length - 2; i >= index.Length - 4; i--)
        {
            key -= (byte)++remaining;
            v = Wave2.RotL8(index[i], 1);
            last = (last << 8) | (uint)(v ^ key);
        }
        if (last != fileSize) return null;
        while (remaining++ < index.Length) key -= (byte)remaining;
        return key;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(12), c.Limits.MaxEntryCount);
        int indexSize = Size((long)s.ReadUInt32LE(8) - 0x10, c.Limits.MaxIndexBytes);
        Require(indexSize >= checked((count + 1) * 0x20));
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes);
        byte key = GuessKey(index, (uint)s.Length) ?? throw new InvalidDataException("Invalid FC01 MRG index key.");
        int rem = index.Length;
        for (int i = 0; i < index.Length; i++)
        {
            index[i] = (byte)(Wave2.RotL8(index[i], 1) ^ key);
            key += (byte)rem--;
        }
        long nextOff = U32(index, 0x1C);
        for (int i = 0, p = 0; i < count; i++, p += 0x20)
        {
            string entryName = Name(index.AsSpan(p, 0x0E));
            long off = nextOff;
            nextOff = U32(index, p + 0x3C);
            long size = nextOff - off;
            long unpacked = U32(index, p + 0x0E);
            int method = index[p + 0x12];
            Require(off >= 0x10L + index.Length && size >= 0);
            Bounds(off, size, s.Length);
            if (method == 0 || method > 3)
            {
                yield return new(entryName, off, size);
                continue;
            }
            yield return new(entryName, off, size, unpacked, ctx =>
            {
                long budget = Math.Min(ctx.Limits.MaxExtractionBytes, ctx.Limits.MaxMemoryCacheBytes);
                Size(size, budget);
                int expected = Size(unpacked, budget);
                Size(checked(size + unpacked), ctx.Limits.MaxMemoryCacheBytes);
                byte[] data = Bytes(s, off, size, budget);
                if (method >= 2)
                {
                    if (data.Length < 0x108)
                    {
                        Require(data.Length == expected, "Truncated MRG range-coded stream.");
                        return data;
                    }
                    data = RangeDecode(data, budget);
                }
                byte[] decoded = method < 3 ? MrgLzss(data, expected) : data;
                Require(decoded.Length == expected, "MRG decoded length mismatch.");
                return decoded;
            });
        }
    }

    private static byte[] MrgLzss(byte[] input, int unpacked)
    {
        Require(unpacked >= 0);
        var output = new byte[unpacked];
        var frame = new byte[0x1000];
        int src = 0, dst = 0, framePos = 0xFEE;
        while (src < input.Length && dst < output.Length)
        {
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    Require(input.Length - src >= 2, "Truncated MRG LZSS stream.");
                    int offset = U16(input, src);
                    src += 2;
                    int count = (offset >> 12) + 3;
                    for (int k = 0; k < count && dst < output.Length; k++)
                    {
                        byte v = frame[offset & 0xFFF];
                        offset++;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        Require(dst == output.Length, "Truncated MRG LZSS stream.");
        return output;
    }

    private static byte[] RangeDecode(byte[] input, long budget)
    {
        Require(input.Length >= 0x108, "Truncated MRG range-coded stream.");
        int unpacked = Size(U32(input, 0) ^ U32(input, 0x104), budget);
        var output = new byte[unpacked];
        var freq = new ushort[0x200];
        var sym = new byte[0xFF00];
        uint total = 0;
        int src = 4, t = 0;
        for (int i = 0; i < 0x100; i++)
        {
            byte c = input[src++];
            freq[i * 2] = (ushort)total;
            freq[i * 2 + 1] = c;
            total += c;
            Require(t + c <= sym.Length && total <= 0x10000);
            for (int j = 0; j < c; j++) sym[t++] = (byte)i;
        }
        Require(total > 0);
        uint d = (total - 1) >> 8, mask = 0xFF;
        while (d > 0) { d >>= 1; mask = (mask << 1) | 1; }
        uint scale = 0x10000u / total;
        uint b = 0, cRange = 0xFFFFFFFFu;
        uint a = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(src));
        src += 4;
        int dst = 0;
        while (dst < output.Length)
        {
            cRange = ((cRange >> 8) * scale) >> 8;
            Require(cRange > 0);
            uint v = (a - b) / cRange;
            Require(v < total);
            byte symbol = sym[v];
            output[dst++] = symbol;
            b += freq[symbol * 2] * cRange;
            cRange *= freq[symbol * 2 + 1];
            while (((cRange + b) ^ b) < 0x01000000u)
            {
                if (src >= input.Length)
                {
                    Require(dst == output.Length, "Truncated MRG range-coded stream.");
                    return output;
                }
                a = (a << 8) | input[src++];
                b <<= 8;
                cRange <<= 8;
            }
            while (cRange <= mask)
            {
                if (src >= input.Length)
                {
                    Require(dst == output.Length, "Truncated MRG range-coded stream.");
                    return output;
                }
                cRange = (~b & mask) << 8;
                a = (a << 8) | input[src++];
                b <<= 8;
            }
        }
        Require(dst == output.Length, "Truncated MRG range-coded stream.");
        return output;
    }
}

// 21. AZ System ARC\x1a (ALcot Triptych, ref ArcFormats/AZSys/ArcAZSys.cs)
public sealed class AlcotTriptychArchiveFormat()
    : ClassicArchive("archive.azsys.arc", "AZ System ARC", "AZ System", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x45 || !Magic(s, "ARC\x1a"u8)) return false;
        long extCount = s.ReadUInt32LE(4), count = s.ReadUInt32LE(8), indexLen = s.ReadUInt32LE(12);
        return extCount is >= 1 and <= 8 && count > 0 && count <= limits.MaxEntryCount &&
               indexLen > 0x14 && checked(0x30L + indexLen) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        int indexLen = Size(s.ReadUInt32LE(12), c.Limits.MaxIndexBytes);
        byte[] packed = Bytes(s, 0x30, indexLen, c.Limits.MaxIndexBytes);
        Require(U32(packed, 0) == Wave2.Crc32(packed.AsSpan(0x14)), "AZ System index CRC32 mismatch.");
        int unpackedSize = Size(count * 0x40L, c.Limits.MaxIndexBytes);
        byte[] index = UnpackIndex(packed, unpackedSize);
        long baseOff = 0x30L + indexLen;
        uint? asbKey = ParseOptionalKey(Key(c, "az_asb_key"));
        for (int i = 0, p = 0; i < count; i++, p += 0x40)
        {
            string entryName = Name(index.AsSpan(p + 0x10, 0x30));
            if (entryName.Length == 0) continue;
            long off = checked(baseOff + U32(index, p)), size = U32(index, p + 4);
            Bounds(off, size, s.Length);
            if (asbKey.HasValue && size >= 20 && entryName.EndsWith(".asb", StringComparison.OrdinalIgnoreCase) &&
                Magic(s, "ASB\x1a"u8, off))
            {
                uint kBase = asbKey.Value;
                yield return new(entryName, off, size, s.ReadUInt32LE(off + 8), ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    uint pk = s.ReadUInt32LE(off + 4), up = s.ReadUInt32LE(off + 8);
                    Require(12L + pk == size);
                    uint key = kBase ^ up;
                    key ^= ((key << 12) | key) << 11;
                    byte[] data = Bytes(s, off + 12, pk, budget);
                    for (int j = 0; j + 4 <= data.Length; j += 4)
                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(j), unchecked(U32(data, j) - key));
                    Require(U32(data, 0) == Wave2.Crc32(data.AsSpan(4)), "ASB checksum mismatch.");
                    return Inflate(data[4..], up, budget, true);
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static uint? ParseOptionalKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? (uint.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint h) ? h : null)
            : (uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint d) ? d : null);
    }

    private static byte[] UnpackIndex(byte[] packed, int unpackedSize)
    {
        Require(packed.Length >= 0x14, "Truncated AZ System index header.");
        int ctlLen = I32(packed, 4), c1Len = I32(packed, 8);
        int bodyLen = packed.Length - 0x14;
        Require(ctlLen >= 0 && c1Len >= 0 && ctlLen <= bodyLen && c1Len <= bodyLen - ctlLen,
            "Invalid AZ System substream lengths.");
        int ctl = 0x14;
        int ctlEnd = checked(ctl + ctlLen);
        int c1 = ctlEnd;
        int c1End = checked(c1 + c1Len);
        int c2 = c1End;
        int c2End = packed.Length;
        var output = new byte[unpackedSize];
        int dst = 0;
        byte mask = 0x80;
        while (dst < output.Length)
        {
            Require(ctl < ctlEnd, "Truncated AZ System control stream.");
            if ((packed[ctl] & mask) != 0)
            {
                Require(c1End - c1 >= 2, "Truncated AZ System back-ref stream.");
                int val = U16(packed, c1);
                c1 = checked(c1 + 2);
                int count = (val >> 13) + 3, off = (val & 0x1FFF) + 1;
                Require(off <= dst && count <= output.Length - dst, "Invalid AZ System back-ref.");
                for (int k = 0; k < count; k++) output[dst + k] = output[dst - off + k];
                dst = checked(dst + count);
            }
            else
            {
                Require(c2 < c2End, "Truncated AZ System literal stream.");
                int count = packed[c2++] + 1;
                Require(count <= c2End - c2 && count <= output.Length - dst, "Invalid AZ System literal run.");
                packed.AsSpan(c2, count).CopyTo(output.AsSpan(dst));
                c2 = checked(c2 + count);
                dst = checked(dst + count);
            }
            mask >>= 1;
            if (mask == 0) { ctl = checked(ctl + 1); mask = 0x80; }
        }
        Require(dst == output.Length, "Truncated AZ System index.");
        return output;
    }
}

// 22. DxLib DXA8 (ref ArcFormats/DxLib/ArcDX8.cs, DxKey.cs, HuffmanDecoder.cs)
public sealed class DxLibDxa8ArchiveFormat()
    : ClassicArchive("archive.dxlib.dxa8", "DxLib DXA8", "DxLib", ".dxa", ".hud", ".usi", ".med", ".dat", ".bin", ".bcx", ".wolf")
{
    private static readonly Lazy<string[]> OptionalKeys = new(LoadOptionalKeys);

    private static string[] LoadOptionalKeys()
    {
        using var doc = Wave2.TryLoadEmbeddedJson("GalForge.Wave1Schemes.json");
        if (doc is null || !doc.RootElement.TryGetProperty("DXA8", out var node)) return [];
        var list = new List<string>();
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var e in node.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } k) list.Add(k);
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var prop in node.EnumerateObject())
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } k) list.Add(k);
        return [.. list];
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x40 || !Magic(s, "DX\x08\0"u8)) return false;
        long indexSize = s.ReadUInt32LE(4);
        long indexOff = Wave2.I64At(s, 0x10);
        long fileTable = Wave2.I64At(s, 0x18);
        long dirTable = Wave2.I64At(s, 0x20);
        return indexOff >= 0x31 && indexOff < s.Length && fileTable >= 0 && dirTable >= 0 &&
               fileTable < indexSize && dirTable < indexSize;
    }

    protected override bool HasProtection(string name, IBinarySource source) =>
        source.Length >= 0x30 && (source.ReadUInt32LE(0x2C) & 1) == 0;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexSize = s.ReadUInt32LE(4);
        long baseOff = Wave2.I64At(s, 8);
        long indexOff = Wave2.I64At(s, 0x10);
        long fileTable = Wave2.I64At(s, 0x18);
        long dirTable = Wave2.I64At(s, 0x20);
        int codePage = unchecked((int)s.ReadUInt32LE(0x28));
        uint flags = s.ReadUInt32LE(0x2C);
        byte huffmanKb = s.ReadUInt8(0x30);
        bool encrypted = (flags & 1) == 0;
        bool headUnpacked = (flags & 2) != 0;

        byte[] rawIndex = Bytes(s, indexOff, checked(s.Length - indexOff), c.Limits.MaxIndexBytes);
        string? password = null;
        byte[] index;
        if (encrypted)
        {
            string? explicitKey = Key(c, "dx_key");
            if (explicitKey is not null)
            {
                if (!TryDecodeHeader(rawIndex, headUnpacked, explicitKey, fileTable, dirTable, codePage, c.Limits.MaxIndexBytes, out index))
                    throw Protected(false, "dx_key");
                password = explicitKey;
            }
            else
            {
                index = [];
                foreach (string candidate in OptionalKeys.Value)
                {
                    if (TryDecodeHeader(rawIndex, headUnpacked, candidate, fileTable, dirTable, codePage, c.Limits.MaxIndexBytes, out index))
                    {
                        password = candidate;
                        break;
                    }
                }
                if (password is null) throw Protected(true, "dx_key");
            }
        }
        else
        {
            index = headUnpacked ? rawIndex : DecodeCompressed(rawIndex, c.Limits.MaxIndexBytes);
        }

        var enc = GetEncoding(codePage);
        var items = new List<Item>();
        var visited = new HashSet<long>();
        ReadDir(s, index, baseOff, fileTable, dirTable, 0, "", huffmanKb, password, codePage, enc, visited, items, c);
        Require(items.Count > 0 && indexSize > 0);
        return items;
    }

    private static Encoding GetEncoding(int codePage)
    {
        try { return codePage == 932 ? Sjis : Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback); }
        catch (ArgumentException) { return Sjis; }
    }

    private static bool TryDecodeHeader(byte[] raw, bool headUnpacked, string password, long fileTable, long dirTable, int codePage, long maxBytes, out byte[] decoded)
    {
        decoded = [];
        try
        {
            var buf = (byte[])raw.Clone();
            byte[] key = DeriveKey8(GetEncoding(codePage).GetBytes(password));
            XorAt(buf, 0, key);
            decoded = headUnpacked ? buf : DecodeCompressed(buf, maxBytes);
            if (decoded.Length < 32 || dirTable < 0 || dirTable + 32 > decoded.Length || fileTable < 0 || fileTable >= decoded.Length)
                return false;
            long dirNameOff = Wave2.I64(decoded, (int)dirTable);
            long parentOff = Wave2.I64(decoded, (int)dirTable + 8);
            long fileCount = Wave2.I64(decoded, (int)dirTable + 16);
            long filesOff = Wave2.I64(decoded, (int)dirTable + 24);
            if (parentOff != -1 || dirNameOff < -1 || fileCount < 0 || filesOff < 0 ||
                fileTable < 0 || fileTable > decoded.Length)
            {
                return false;
            }
            long tableStart = fileTable + filesOff;
            if (tableStart < fileTable || tableStart > decoded.Length)
                return false;
            return fileCount <= (decoded.Length - tableStart) / 0x48L;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    private static byte[] DecodeCompressed(byte[] buf, long maxBytes) =>
        DxUnpackLz(DxHuffmanUnpack(buf, maxBytes), maxBytes);

    private const int MaxDirDepth = 64;
    private const int MaxVisitedDirs = 4096;

    private sealed class DxaDirFrame(long relDir, string root, long cur, int remaining, int depth)
    {
        public long RelDir { get; } = relDir;
        public string Root { get; } = root;
        public long Cur { get; set; } = cur;
        public int Remaining { get; set; } = remaining;
        public int Depth { get; } = depth;
    }

    private static void ReadDir(IBinarySource s, byte[] index, long baseOff, long fileTable, long dirTable,
        long rootRelDir, string initialRoot, byte huffmanKb, string? password, int codePage, Encoding enc,
        HashSet<long> visited, List<Item> items, OperationContext c)
    {
        long pathBytes = 0;
        DxaDirFrame LoadFrame(long relDir, string parentRoot, int depth)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(depth <= MaxDirDepth, "DXA8 directory nesting depth exceeded.");
            Require(visited.Add(relDir) && visited.Count <= MaxVisitedDirs, "Cyclic or excessive DXA8 directory table.");
            int dp = Size(checked(dirTable + relDir), index.Length);
            Require(index.Length - dp >= 32);
            long dirNameOff = Wave2.I64(index, dp);
            long parentOff = Wave2.I64(index, dp + 8);
            int fileCount = Size(Wave2.I64(index, dp + 16), c.Limits.MaxEntryCount);
            long filesOff = Wave2.I64(index, dp + 24);
            string root = parentRoot;
            if (dirNameOff != -1 && parentOff != -1)
            {
                int dnp = Size(checked(fileTable + dirNameOff), index.Length);
                Require(index.Length - dnp >= 8);
                string sub = ExtractName(index, Wave2.I64(index, dnp), enc);
                root = string.IsNullOrEmpty(root) ? sub : $"{root}/{sub}";
                pathBytes = checked(pathBytes + (long)root.Length * 2L);
                Size(pathBytes, c.Limits.MaxMetadataBytes);
            }
            long cur = checked(fileTable + filesOff);
            Require(fileCount == 0 || (filesOff >= 0 && cur >= 0 && index.Length - cur >= (long)fileCount * 0x48L));
            return new DxaDirFrame(relDir, root, cur, fileCount, depth);
        }

        var stack = new Stack<DxaDirFrame>();
        stack.Push(LoadFrame(rootRelDir, initialRoot, 0));
        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (frame.Remaining == 0)
            {
                stack.Pop();
                continue;
            }
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = Size(frame.Cur, index.Length);
            Require(index.Length - p >= 0x48);
            frame.Cur = checked(frame.Cur + 0x48);
            frame.Remaining--;
            long nameOff = Wave2.I64(index, p);
            uint attr = (uint)Wave2.I64(index, p + 8);
            long off = Wave2.I64(index, p + 0x28);
            if ((attr & 0x10) != 0)
            {
                Require(off != 0 && off != frame.RelDir, "Infinite DXA8 directory recursion.");
                stack.Push(LoadFrame(off, frame.Root, frame.Depth + 1));
                continue;
            }
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            long unpacked = Wave2.I64(index, p + 0x30);
            long lzSize = Wave2.I64(index, p + 0x38);
            long hufSize = Wave2.I64(index, p + 0x40);
            Require(unpacked >= 0 && lzSize >= -1 && hufSize >= -1);
            bool isLz = lzSize != -1, isHuf = hufSize != -1;
            long stored = unpacked;
            if (isHuf)
            {
                long outSize = isLz ? lzSize : unpacked;
                long window = (long)huffmanKb * 1024 * 2;
                stored = huffmanKb != 0xFF && outSize > window ? checked(hufSize + (outSize - window)) : hufSize;
            }
            else if (isLz)
            {
                stored = lzSize;
            }
            string entryName = ExtractName(index, nameOff, enc);
            string full = string.IsNullOrEmpty(frame.Root) ? entryName : $"{frame.Root}/{entryName}";
            pathBytes = checked(pathBytes + (long)full.Length * 2L);
            Size(pathBytes, c.Limits.MaxMetadataBytes);
            long absOff = checked(baseOff + off);
            Bounds(absOff, stored, s.Length);
            if (password is null && !isHuf && !isLz)
            {
                items.Add(new(full, absOff, stored));
                continue;
            }
            items.Add(new(full, absOff, stored, unpacked, ctx =>
            {
                long budget = Math.Min(ctx.Limits.MaxExtractionBytes, ctx.Limits.MaxMemoryCacheBytes);
                Size(stored, budget);
                int expected = Size(unpacked, budget);
                if (isLz) Size(lzSize, budget);
                if (isHuf) Size(hufSize, budget);
                Size(checked(stored + unpacked), ctx.Limits.MaxMemoryCacheBytes);
                byte[] buf = Bytes(s, absOff, stored, budget);
                if (password is not null)
                {
                    byte[] eKey = DeriveEntryKey8(password, full, enc);
                    XorAt(buf, unpacked, eKey);
                }
                if (isHuf)
                {
                    int hLen = Size(hufSize, buf.Length);
                    long outSize = isLz ? lzSize : unpacked;
                    byte[] part = DxHuffmanUnpack(buf[..hLen], budget);
                    int win = huffmanKb * 1024;
                    if (huffmanKb != 0xFF && outSize > win * 2L)
                    {
                        int fullLen = Size(outSize, budget);
                        Require(part.Length == win * 2, "DXA8 Huffman window size mismatch.");
                        Require(buf.Length - hLen == fullLen - win * 2, "DXA8 Huffman middle span mismatch.");
                        var fullBuf = new byte[fullLen];
                        part.AsSpan(0, win).CopyTo(fullBuf);
                        part.AsSpan(win, win).CopyTo(fullBuf.AsSpan(fullBuf.Length - win));
                        buf.AsSpan(hLen, fullBuf.Length - win * 2).CopyTo(fullBuf.AsSpan(win));
                        buf = fullBuf;
                    }
                    else
                    {
                        Require(part.Length == outSize, "DXA8 Huffman decoded length mismatch.");
                        buf = part;
                    }
                }
                byte[] decoded = isLz ? DxUnpackLz(buf, budget) : buf;
                Require(decoded.Length == expected, "DXA8 decoded length mismatch.");
                return decoded;
            }));
        }
    }

    private static string ExtractName(byte[] index, long tableOff, Encoding enc)
    {
        int p = Size(tableOff, index.Length);
        Require(p + 2 <= index.Length);
        int nameAt = checked(p + U16(index, p) * 4 + 4);
        Require(nameAt < index.Length);
        int end = index.AsSpan(nameAt).IndexOf((byte)0);
        Require(end > 0);
        return enc.GetString(index, nameAt, end);
    }

    private static byte[] DeriveEntryKey8(string password, string name, Encoding enc)
    {
        string[] parts = name.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(password);
        for (int i = parts.Length - 1; i >= 0; i--) sb.Append(parts[i].ToUpperInvariant());
        return DeriveKey8(enc.GetBytes(sb.ToString()));
    }

    private static byte[] DeriveKey8(byte[] keyword)
    {
        if (keyword.Length < 4)
        {
            int old = keyword.Length;
            Array.Resize(ref keyword, old + 8);
            "DXLIBARC"u8.CopyTo(keyword.AsSpan(old));
        }
        var odd = new byte[(keyword.Length + 1) / 2];
        var even = new byte[keyword.Length / 2];
        int oi = 0, ei = 0;
        for (int i = 0; i < keyword.Length; i++)
            if ((i & 1) == 0) odd[oi++] = keyword[i]; else even[ei++] = keyword[i];
        uint c0 = Wave2.Crc32(odd.AsSpan(0, oi)), c1 = Wave2.Crc32(even.AsSpan(0, ei));
        return [(byte)c0, (byte)(c0 >> 8), (byte)(c0 >> 16), (byte)(c0 >> 24),
                (byte)c1, (byte)(c1 >> 8), (byte)(c1 >> 16)];
    }

    private static void XorAt(byte[] data, long offset, byte[] key)
    {
        if (key.Length == 0) return;
        int kp = (int)(offset % key.Length);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= key[kp++];
            if (kp == key.Length) kp = 0;
        }
    }

    private static byte[] DxUnpackLz(byte[] src, long maxBytes)
    {
        Require(src.Length >= 9, "Truncated DX LZ stream.");
        int unpacked = Size(U32(src, 0), maxBytes);
        int remaining = checked(I32(src, 4) - 9);
        Require(remaining >= 0 && remaining <= src.Length - 9, "Invalid DX LZ length.");
        var output = new byte[unpacked];
        byte ctl = src[8];
        int sp = 9, dst = 0;
        while (remaining > 0 && dst < output.Length)
        {
            byte b = src[sp++]; remaining--;
            if (b != ctl) { output[dst++] = b; continue; }
            Require(remaining > 0);
            b = src[sp++]; remaining--;
            if (b == ctl) { output[dst++] = b; continue; }
            if (b > ctl) b--;
            int count = b >> 3;
            if ((b & 4) != 0)
            {
                Require(remaining > 0);
                count |= src[sp++] << 5;
                remaining--;
            }
            count += 4;
            int off;
            switch (b & 3)
            {
                case 0: Require(remaining >= 1); off = src[sp++]; remaining--; break;
                case 1: Require(remaining >= 2); off = U16(src, sp); sp += 2; remaining -= 2; break;
                case 2: Require(remaining >= 3); off = U16(src, sp) | (src[sp + 2] << 16); sp += 3; remaining -= 3; break;
                default: throw new InvalidDataException("Invalid DX LZ offset mode.");
            }
            off++;
            Require(off <= dst && count <= output.Length - dst, "DX LZ back-ref out of bounds.");
            for (int k = 0; k < count; k++) output[dst + k] = output[dst - off + k];
            dst += count;
        }
        Require(dst == output.Length, "Truncated DX LZ stream.");
        return output;
    }

    private static byte[] DxHuffmanUnpack(byte[] src, long maxBytes)
    {
        int mSrc = 0, bitCount = 0;
        byte mBits = 0;
        ulong readBytes = 0;
        byte readBits = 0;
        ulong GetBits(int n)
        {
            ulong val = 0;
            for (int i = 0; i < n; i++)
            {
                if (bitCount == 0)
                {
                    Require(mSrc < src.Length, "Truncated DXA8 Huffman header.");
                    mBits = src[mSrc++];
                    bitCount = 8;
                }
                val |= ((ulong)((mBits >> (7 - readBits)) & 1)) << (n - 1 - i);
                bitCount--;
                if (++readBits == 8) { readBits = 0; readBytes++; }
            }
            return val;
        }
        int sizeA = (int)GetBits(6) + 1;
        ulong origSize = GetBits(sizeA);
        int sizeB = (int)GetBits(6) + 1;
        ulong compSize = GetBits(sizeB);
        var weights = new ulong[256];
        for (int i = 0; i < 256; i++)
        {
            int bitNum = ((int)GetBits(3) + 1) * 2;
            ulong minus = GetBits(1);
            ushort delta = (ushort)GetBits(bitNum);
            weights[i] = i == 0 ? delta : (ushort)(minus == 1 ? weights[i - 1] - delta : weights[i - 1] + delta);
        }
        ulong headerSize = readBytes + (readBits != 0 ? 1UL : 0UL);
        Require(compSize <= (ulong)src.Length && headerSize == (ulong)src.Length - compSize, "DXA8 Huffman size mismatch.");
        if (origSize > (ulong)maxBytes || origSize > (ulong)Array.MaxLength)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Size {origSize} exceeds the configured limit.");
        int outLen = (int)origSize;
        int compLen = Size((long)compSize, src.Length);
        var weight = new ulong[511];
        var parent = new int[511];
        var child0 = new int[511];
        var child1 = new int[511];
        var index = new int[511];
        Array.Fill(parent, -1);
        Array.Fill(child0, -1);
        Array.Fill(child1, -1);
        for (int i = 0; i < 256; i++) weight[i] = weights[i];
        int nodeNum = 256, dataNum = 256;
        while (dataNum > 1)
        {
            int m1 = -1, m2 = -1, idx = 0;
            for (int i = 0; i < dataNum; idx++)
            {
                if (parent[idx] != -1) continue;
                i++;
                if (m1 == -1 || weight[m1] > weight[idx]) { m2 = m1; m1 = idx; }
                else if (m2 == -1 || weight[m2] > weight[idx]) { m2 = idx; }
            }
            weight[nodeNum] = weight[m1] + weight[m2];
            child0[nodeNum] = m1; child1[nodeNum] = m2;
            index[m1] = 0; index[m2] = 1;
            parent[m1] = nodeNum; parent[m2] = nodeNum;
            nodeNum++; dataNum--;
        }
        var bitLen = new int[510];
        var bitCode = new ushort[510];
        var scratch = new byte[32];
        for (int i = 0; i < 510; i++)
        {
            int ti = 0, tc = 0;
            scratch[0] = 0;
            for (int j = i; parent[j] != -1; j = parent[j])
            {
                if (tc == 8) { tc = 0; scratch[++ti] = 0; }
                scratch[ti] = (byte)((scratch[ti] << 1) | index[j]);
                tc++;
                bitLen[i]++;
            }
            if (bitLen[i] <= 9)
            {
                int bc = 0, code = 0;
                while (ti >= 0)
                {
                    if (bc <= 9) code |= (scratch[ti] & 1) << bc;
                    scratch[ti] >>= 1;
                    if (--tc == 0) { ti--; tc = 8; }
                    bc++;
                }
                bitCode[i] = (ushort)code;
            }
        }
        var lut = new int[512];
        Array.Fill(lut, -1);
        for (int i = 0; i < 512; i++)
        {
            for (int j = 0; j < 510; j++)
            {
                int bl = bitLen[j];
                if (bl is < 1 or > 9) continue;
                int mask = (1 << bl) - 1;
                if ((i & mask) == (bitCode[j] & mask)) { lut[i] = j; break; }
            }
        }
        var comp = new byte[compLen + 2];
        src.AsSpan((int)headerSize, compLen).CopyTo(comp);
        var output = new byte[outLen];
        int pByte = 0, pBit = 0, bits = compLen > 0 ? comp[0] : 0;
        for (int o = 0; o < outLen; o++)
        {
            int node;
            if (outLen < 17 || o >= outLen - 17)
            {
                node = 510;
            }
            else
            {
                if (pBit == 8) { Require(++pByte < compLen); bits = comp[pByte]; pBit = 0; }
                bits = (bits | (comp[pByte + 1] << (8 - pBit))) & 0x1FF;
                node = lut[bits];
                Require(node >= 0, "Invalid DXA8 Huffman code.");
                pBit += bitLen[node];
                if (pBit >= 16) { pByte += 2; pBit -= 16; Require(pByte < comp.Length); bits = comp[pByte] >> pBit; }
                else if (pBit >= 8) { pByte++; pBit -= 8; Require(pByte < comp.Length); bits = comp[pByte] >> pBit; }
                else bits >>= bitLen[node];
            }
            while (node > 255)
            {
                if (pBit == 8) { Require(++pByte < compLen); bits = comp[pByte]; pBit = 0; }
                int branch = bits & 1;
                bits >>= 1; pBit++;
                node = branch == 0 ? child0[node] : child1[node];
                Require(node >= 0, "Invalid DXA8 Huffman tree traversal.");
            }
            output[o] = (byte)node;
        }
        return output;
    }
}

// 23a. BlackRainbow / Melty tail-indexed UTF-16LE PAK (LOVE VAMPIRE FLOWERS, ref ArcFormats/BlackRainbow/ArcPAK.cs)
public sealed class BlackRainbowPakArchiveFormat()
    : ClassicArchive("archive.blackrainbow.pak", "BlackRainbow PAK", "BlackRainbow", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length <= 24) return false;
        long count = s.ReadUInt32LE(s.Length - 8);
        long indexSize = s.ReadUInt32LE(s.Length - 4);
        if (count <= 0 || count > limits.MaxEntryCount || indexSize < 18 || indexSize >= s.Length - 8)
            return false;
        long indexOff = s.Length - 8 - indexSize;
        byte[] head = s.ReadBytesAt(indexOff, 16);
        long off = U32(head, 0), packed = U32(head, 4);
        int nameChars = I32(head, 12);
        if (nameChars is <= 0 or > 0x100 || 16L + nameChars * 2L > indexSize || checked(off + packed) > indexOff)
            return false;
        string first = Wide.GetString(s.ReadBytesAt(indexOff + 16, nameChars * 2));
        return Wave2.IsCleanName(first) && (first.Contains('/') || first.Contains('\\') || first.Contains('.'));
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(s.Length - 8), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(s.Length - 4), c.Limits.MaxIndexBytes);
        long indexOff = s.Length - 8 - indexSize;
        byte[] index = Bytes(s, indexOff, indexSize, c.Limits.MaxIndexBytes);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 16 <= index.Length);
            long off = U32(index, p), packed = U32(index, p + 4);
            uint unpackedRaw = U32(index, p + 8);
            int nameChars = I32(index, p + 12);
            p += 16;
            Require(nameChars is > 0 and <= 0x100 && p + nameChars * 2 <= index.Length);
            string entryName = Wide.GetString(index, p, nameChars * 2);
            p += nameChars * 2;
            Bounds(off, packed, indexOff);
            yield return unpackedRaw == uint.MaxValue
                ? new(entryName, off, packed)
                : new(entryName, off, packed, unpackedRaw, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(packed + unpackedRaw), budget);
                    return Inflate(Bytes(s, off, packed, budget), unpackedRaw, budget, true);
                });
        }
        Require(p == index.Length, "Trailing bytes in BlackRainbow PAK index.");
    }
}

// 23b. DEEP BLUE AC (3LDK, ref ArcFormats/DeepBlue/ArcAC.cs)
public sealed class DeepBlueAcArchiveFormat()
    : ClassicArchive("archive.deepblue.ac", "DEEP BLUE AC", "DEEP BLUE", ".ac1", ".ac2", ".ac3", ".ac4", ".ac5")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 12 + 0x64) return false;
        long count = s.ReadUInt32LE(0), indexOff = s.ReadUInt32LE(4), dataOff = s.ReadUInt32LE(8);
        if (count <= 0 || count > limits.MaxEntryCount || indexOff < 12 ||
            checked(indexOff + count * 0x64L) != dataOff || dataOff > s.Length)
            return false;
        byte[] first = s.ReadBytesAt(indexOff, 0x64);
        for (int i = 0; i < first.Length; i++) first[i] = Wave2.RotL8((byte)(first[i] ^ 0xFF), 4);
        int end = first.AsSpan(0, 0x40).IndexOf((byte)0);
        if (end <= 0) return false;
        string entryName = Sjis.GetString(first, 0, end);
        long size = U32(first, 0x40), off = checked(dataOff + U32(first, 0x44));
        return Wave2.IsCleanName(entryName) && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(0), c.Limits.MaxEntryCount);
        long indexOff = s.ReadUInt32LE(4), dataOff = s.ReadUInt32LE(8);
        byte[] index = Bytes(s, indexOff, count * 0x64L, c.Limits.MaxIndexBytes);
        for (int i = 0; i < index.Length; i++) index[i] = Wave2.RotL8((byte)(index[i] ^ 0xFF), 4);
        for (int i = 0, p = 0; i < count; i++, p += 0x64)
        {
            string entryName = Name(index.AsSpan(p, 0x40));
            long size = U32(index, p + 0x40), off = checked(dataOff + U32(index, p + 0x44));
            bool packed = U32(index, p + 0x48) == 1;
            long unpacked = U32(index, p + 0x4C);
            Bounds(off, size, s.Length);
            yield return packed
                ? new(entryName, off, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpacked), budget);
                    return Wave2.Lzss(Bytes(s, off, size, budget), (int)unpacked);
                })
                : new(entryName, off, size);
        }
    }
}
