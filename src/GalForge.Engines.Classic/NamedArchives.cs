namespace GalForge.Engines.Classic;

public sealed class MajiroArcArchiveFormat() : ClassicArchive("archive.majiro.arc", "Majiro ARC", "Majiro", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MajiroArcV"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 28 && limits.MaxProbeBytes >= 16 && Magic(s, "MajiroArcV"u8) && s.ReadUInt8(10) is >= 49 and <= 51 &&
        Magic(s, ".000\0"u8, 11);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(10) - '0', stride = 4 * (version + 1);
        int count = Size(s.ReadUInt32LE(16), c.Limits.MaxEntryCount);
        long names = s.ReadUInt32LE(20), data = s.ReadUInt32LE(24);
        Require(names >= 28 + (count + (version == 1 ? 1L : 0L)) * stride && names < data);
        var index = Bytes(s, 28, data - 28, c.Limits.MaxIndexBytes);
        int at = (int)(names - 28);
        for (int i = 0; i < count; i++)
        {
            int length = index.AsSpan(at).IndexOf((byte)0);
            Require(length is > 0 and <= 32768);
            string path = Sjis.GetString(index, at, length);
            at += length + 1;
            int p = i * stride + (version == 3 ? 8 : 4);
            long pos = U32(index, p);
            Require(pos >= data);
            yield return new(path, pos, version == 1 ? U32(index, p + stride) - pos : U32(index, p + 4));
        }
    }
}

public sealed class YukaYkcArchiveFormat() : ClassicArchive("archive.yuka.ykc", "Yuka YKC", "Yuka", ".ykc", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("YKC001\0\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 44 && limits.MaxProbeBytes >= 12 && Magic(s, "YKC001\0\0"u8) && s.ReadUInt32LE(8) == 24;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long start = s.ReadUInt32LE(16), size = s.ReadUInt32LE(20);
        Require(start >= 24 && size % 20 == 0);
        Size(size / 20, c.Limits.MaxEntryCount);
        var table = Bytes(s, start, size, c.Limits.MaxIndexBytes);
        // Updated archives can interleave old name blocks and appended file data.
        // Cache adjacent names without reading the gaps between blocks.
        long window = 0;
        byte[] strings = [];
        long used = size;
        for (int p = 0; p < table.Length; p += 20)
        {
            long at = U32(table, p);
            int length = Size(U32(table, p + 4), 32768);
            Size(used += length, c.Limits.MaxIndexBytes);
            Require(at >= 24 && length > 0);
            Bounds(at, length, start);
            if (at < window || at + length > window + strings.Length)
            {
                window = at;
                strings = Bytes(s, at, Math.Min(start - at, Math.Min(65536, c.Limits.MaxIndexBytes)), c.Limits.MaxIndexBytes);
            }
            long offset = U32(table, p + 8), len = U32(table, p + 12);
            Require(offset >= 24);
            Require(offset + len <= start || offset >= start + size);
            yield return new(Name(strings.AsSpan((int)(at - window), length)), offset, len);
        }
    }
}

public sealed class GameDatArchiveFormat() : ClassicArchive("archive.gamedat.pac2", "GAMEDAT PACK / PAC2", "GAMEDAT", ".dat", ".pak")
{
    private static ReadOnlySpan<byte> EncryptedTextSig => [0x95, 0x6B, 0x3C, 0x9D, 0x63];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GAME"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 40 && limits.MaxProbeBytes >= 12 &&
        (Magic(s, "GAMEDAT PACK"u8) || Magic(s, "GAMEDAT PAC2"u8));

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int nameLen = Magic(s, "GAMEDAT PACK"u8) ? 16 : 32;
        int count = Size(s.ReadUInt32LE(12), c.Limits.MaxEntryCount);
        var t = Bytes(s, 16, (long)count * (nameLen + 8), c.Limits.MaxIndexBytes);
        long baseOffset = 16L + t.Length;
        for (int i = 0; i < count; i++)
        {
            string entryName = Name(t.AsSpan(i * nameLen, nameLen));
            int p = nameLen * count + 8 * i;
            long pos = baseOffset + U32(t, p);
            long len = U32(t, p + 4);
            Bounds(pos, len, s.Length);
            bool decryptText = entryName.EndsWith("textdata.bin", StringComparison.OrdinalIgnoreCase) &&
                               len >= 5 && Magic(s, EncryptedTextSig, pos);
            if (decryptText)
            {
                long capturedPos = pos, capturedLen = len;
                yield return new(entryName, capturedPos, capturedLen, capturedLen, ctx =>
                {
                    byte[] data = Bytes(s, capturedPos, capturedLen, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    byte key = 0xC5;
                    for (int k = 0; k < data.Length; k++)
                    {
                        data[k] ^= key;
                        key = unchecked((byte)(key + 0x5C));
                    }
                    return data;
                });
            }
            else
            {
                yield return new(entryName, pos, len);
            }
        }
    }
}

public sealed class CrmArchiveFormat() : ClassicArchive("archive.circus.crm", "Circus CRXB", "Circus", ".crm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CRXB"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 48 && limits.MaxProbeBytes >= 8 && Magic(s, "CRXB"u8) && s.ReadUInt32LE(4) == 1;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        var t = Bytes(s, 16, 32L * count, c.Limits.MaxIndexBytes);
        // The name table is not in physical order. A frame ends at the next distinct offset.
        var offsets = new SortedSet<long> { s.Length };
        for (int p = 0; p < t.Length; p += 32)
        {
            long pos = U32(t, p);
            Require(pos >= 16L + t.Length && pos < s.Length);
            offsets.Add(pos);
        }
        var sorted = offsets.ToArray();
        for (int p = 0; p < t.Length; p += 32)
        {
            long pos = U32(t, p);
            long end = sorted[Array.BinarySearch(sorted, pos) + 1];
            yield return new(Name(t.AsSpan(p + 8, 24)), pos, end - pos, Metadata: new Dictionary<string, string>
            {
                ["archiveOffset"] = pos.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        }
    }
}

public sealed class NScripterArchiveFormat() : ClassicArchive(
    "archive.nscripter", "NScripter NSA / SAR", "NScripter / ONScripter", ".nsa", ".sar")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        return Extension(name) && s.Length >= 16 && limits.MaxProbeBytes >= 9 && Prefix(s, limits) >= 0;
    }

    private static int Prefix(IBinarySource s, ResourceLimits limits)
    {
        for (int i = 0; i <= 2; i++)
        {
            if (i > 0 && s.ReadUInt8(i - 1) != 0) break;
            int count = BinaryPrimitives.ReverseEndianness(s.ReadUInt16LE(i));
            long data = BinaryPrimitives.ReverseEndianness(s.ReadUInt32LE(i + 2));
            if (count > 0 && count <= limits.MaxEntryCount && data >= 6L + count * 10 &&
                data + i <= s.Length && data <= 6L + count * 32782L && s.ReadUInt8(i + 6) >= 32)
                return i;
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool nsa = name.EndsWith(".nsa", StringComparison.OrdinalIgnoreCase);
        int prefix = Prefix(s, c.Limits);
        int count = BinaryPrimitives.ReverseEndianness(s.ReadUInt16LE(prefix));
        long data = prefix + (long)BinaryPrimitives.ReverseEndianness(s.ReadUInt32LE(prefix + 2));
        var t = Bytes(s, prefix + 6, data - prefix - 6, c.Limits.MaxIndexBytes);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            int length = t.AsSpan(p).IndexOf((byte)0);
            Require(length is > 0 and <= 32768);
            string path = Sjis.GetString(t, p, length);
            p += length + 1;
            int mode = nsa ? t[p++] : 0;
            long pos = data + BinaryPrimitives.ReadUInt32BigEndian(t.AsSpan(p));
            long len = BinaryPrimitives.ReadUInt32BigEndian(t.AsSpan(p + 4));
            long unpacked = nsa ? BinaryPrimitives.ReadUInt32BigEndian(t.AsSpan(p + 8)) : len;
            if (mode == 0) Require(len == unpacked);
            p += nsa ? 12 : 8;
            yield return mode switch
            {
                0 => new(path, pos, len),
                1 => new(path, pos, len, unpacked, ctx => ExpandSpb(s, pos, len, unpacked, ctx)),
                2 => new(path, pos, len, unpacked, ctx => ExpandLzss(s, pos, len, unpacked, ctx)),
                4 => new(path, pos, len, unpacked, ctx => ExpandNbz(s, pos, len, unpacked, ctx)),
                _ => new(path, pos, len, unpacked, UnavailableReason: $"Unsupported NSA compression {mode}.")
            };
        }
        Require(p == t.Length);
    }

    private static byte[] ExpandLzss(IBinarySource s, long pos, long size, long unpacked, OperationContext context)
    {
        long budget = context.Limits.MaxMemoryCacheBytes;
        Size(checked(size + unpacked), budget);
        Size(unpacked, context.Limits.MaxExtractionBytes);
        byte[] input = Bytes(s, pos, size, budget, context.CancellationToken);
        byte[] output = new byte[(int)unpacked], ring = new byte[256];
        long bit = 0;
        int Read(int n)
        {
            Require(bit + n <= input.LongLength * 8, "Truncated NSA LZSS data.");
            int value = 0;
            for (int i = 0; i < n; i++, bit++)
                value = (value << 1) | ((input[bit >> 3] >> (7 - (int)(bit & 7))) & 1);
            return value;
        }
        int written = 0;
        while (written < output.Length)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            bool literal = Read(1) != 0;
            int code = Read(8), length = literal ? 1 : Read(4) + 2;
            Require(length <= output.Length - written);
            for (int i = 0; i < length; i++)
            {
                byte b = literal ? (byte)code : ring[(code + i) & 255];
                ring[(239 + written) & 255] = b;
                output[written++] = b;
            }
        }
        Require(written == output.Length, "Truncated NSA LZSS output.");
        return output;
    }

    private static byte[] ExpandSpb(IBinarySource s, long pos, long size, long unpacked, OperationContext context)
    {
        Require(size >= 4, "Truncated NSA SPB header.");
        long budget = context.Limits.MaxMemoryCacheBytes;
        Size(size, budget);
        byte[] input = Bytes(s, pos, size, budget, context.CancellationToken);
        int width = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(0, 2));
        int height = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(2, 2));
        Pixels(width, height, context.Limits);

        long rowBytes = checked((long)width * 3L);
        long stride = checked((rowBytes + 3L) & ~3L);
        long pixelDataBytes = checked(stride * height);
        long bmpSize = checked(54L + pixelDataBytes);
        Size(bmpSize, context.Limits.MaxDecodedImageBytes);
        Size(bmpSize, context.Limits.MaxExtractionBytes);
        Size(checked(size + bmpSize), budget);
        Require(unpacked == 0 || unpacked == bmpSize, "SPB unpacked size mismatch.");

        byte[] output = new byte[(int)bmpSize];
        output[0] = (byte)'B';
        output[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(2, 4), (uint)bmpSize);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(10, 4), 54u);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(14, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(34, 4), (uint)pixelDataBytes);

        long bit = 32;
        long totalBits = input.LongLength * 8L;
        int ReadBits(int count)
        {
            Require(bit + count <= totalBits, "Truncated NSA SPB bitstream.");
            int value = 0;
            for (int i = 0; i < count; i++, bit++)
                value = (value << 1) | ((input[bit >> 3] >> (7 - (int)(bit & 7))) & 1);
            return value;
        }

        long pixelCount = checked((long)width * height);
        long writtenSamples = 0;
        int strideInt = (int)stride;

        int iter = 0;
        for (int channel = 0; channel < 3; channel++)
        {
            int val = ReadBits(8);
            long pixelIndex = 0;

            void WritePixel(long index, byte sample)
            {
                int row = (int)(index / width);
                int col = (int)(index % width);
                int x = (row & 1) == 0 ? col : width - 1 - col;
                int bmpRow = height - 1 - row;
                output[54 + bmpRow * strideInt + x * 3 + channel] = sample;
                writtenSamples++;
            }

            WritePixel(pixelIndex++, (byte)val);

            while (pixelIndex < pixelCount)
            {
                if ((++iter & 0x3FF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int n = ReadBits(3);
                if (n == 0)
                {
                    for (int k = 0; k < 4 && pixelIndex < pixelCount; k++)
                        WritePixel(pixelIndex++, (byte)val);
                    continue;
                }

                int m = n == 7 ? ReadBits(1) + 1 : n + 2;
                for (int k = 0; k < 4 && pixelIndex < pixelCount; k++)
                {
                    if (m == 8)
                    {
                        val = ReadBits(8);
                    }
                    else
                    {
                        int delta = ReadBits(m);
                        if ((delta & 1) != 0)
                            val = (val + (delta >> 1) + 1) & 0xFF;
                        else
                            val = (val - (delta >> 1)) & 0xFF;
                    }
                    WritePixel(pixelIndex++, (byte)val);
                }
            }
        }

        Require(writtenSamples == checked(pixelCount * 3L), "Truncated NSA SPB pixel output.");
        return output;
    }

    private static byte[] ExpandNbz(IBinarySource s, long pos, long size, long unpacked, OperationContext context)
    {
        Require(size >= 8, "Truncated NSA NBZ header.");
        long budget = context.Limits.MaxMemoryCacheBytes;
        Size(size, budget);
        byte[] input = Bytes(s, pos, size, budget, context.CancellationToken);
        long headerUnpacked = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(0, 4));
        Require(unpacked == 0 || unpacked == headerUnpacked, "NBZ unpacked size mismatch.");
        Size(headerUnpacked, context.Limits.MaxExtractionBytes);
        Size(checked(size + headerUnpacked), budget);
        Require(input[4] == (byte)'B' && input[5] == (byte)'Z' && input[6] == (byte)'h' &&
            input[7] is >= (byte)'1' and <= (byte)'9', "Invalid NSA NBZ bzip2 header.");

        byte[] output = new byte[(int)headerUnpacked];
        using var rawStream = new MemoryStream(input, 4, input.Length - 4, writable: false);
        using var bzip = new Org.BouncyCastle.Utilities.Bzip2.CBZip2InputStream(rawStream);
        int dst = 0;
        while (dst < output.Length)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int read = bzip.Read(output, dst, Math.Min(65536, output.Length - dst));
            if (read <= 0) break;
            dst += read;
        }
        Require(dst == output.Length, "Truncated NSA NBZ bzip2 output.");
        Require(bzip.ReadByte() == -1, "NSA NBZ bzip2 stream exceeds declared unpacked size.");
        return output;
    }
}
