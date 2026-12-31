// Format references (MIT): GARbro-Mod ArcFormats/Aoi/ArcBOX.cs & ImageAGF.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class AoiShared
{
    internal static byte KeyFromOffset(uint offset)
    {
        uint v1 = unchecked(offset - 0x5CC8E9D7u + (0xA3371629u >> (int)((offset & 0xF) + 1)) - (0x5CC8E9D7u << (int)(31 - (offset & 0xF))));
        uint v3 = unchecked(v1 << (int)(31 - ((offset >> 4) & 0xF)));
        uint v4 = v1 >> (int)(((offset >> 4) & 0xF) + 1);
        uint t5 = unchecked(offset - 0x5CC8E9D7u + v3 + v4);
        uint v5 = unchecked(offset - 0x5CC8E9D7u
            + (t5 << (int)(31 - ((offset >> 8) & 0xF)))
            + (t5 >> (int)(((offset >> 8) & 0xF) + 1)));
        uint v6 = unchecked(offset - 0x5CC8E9D7u
            + (v5 << (int)(31 - ((offset >> 12) & 0xF)))
            + (v5 >> (int)(((offset >> 12) & 0xF) + 1)));
        uint v7 = unchecked(offset - 0x5CC8E9D7u
            + (v6 << (int)(31 - ((offset >> 16) & 0xF)))
            + (v6 >> (int)(((offset >> 16) & 0xF) + 1)));
        int v8 = (int)(offset >> 20) & 0xF;
        uint t9 = unchecked(offset - 0x5CC8E9D7u + (v7 << (31 - v8)) + (v7 >> (v8 + 1)));
        uint v9 = unchecked(offset - 0x5CC8E9D7u
            + (t9 << (int)(31 - ((offset >> 24) & 0xF)))
            + (t9 >> (int)(((offset >> 24) & 0xF) + 1)));
        uint key = unchecked(offset - 0x5CC8E9D7u
            + (v9 << (int)(31 - (offset >> 28)))
            + (v9 >> (int)((offset >> 28) + 1))) >> (int)(offset & 0xF);
        return unchecked((byte)key);
    }
}

internal sealed class AoiBoxArchive()
    : LongTailArchive("Aoi", "BOX", ".box")
{
    private static bool TryParseVersion(IBinarySource s, out int version, out byte key)
    {
        version = 0;
        key = 0;
        if (s.Length < 12 || !Magic(s, "AOIB"u8)) return false;
        byte[] tag = s.ReadBytesAt(4, 4);
        if (tag.AsSpan(0, 3).SequenceEqual("X10"u8)) { version = 10; key = 0xB2; return true; }
        if (tag.AsSpan(0, 3).SequenceEqual("X12"u8)) { version = 12; key = 0xA5; return true; }
        if (tag.AsSpan().SequenceEqual("OX7\0"u8)) { version = 7; key = 0xB4; return true; }
        if (tag.AsSpan().SequenceEqual("OX6\0"u8)) { version = 6; key = 0xB4; return true; }
        if (tag.AsSpan().SequenceEqual("OX5 "u8)) { version = 5; key = 0xAD; return true; }
        if (tag.AsSpan().SequenceEqual("OX4 "u8)) { version = 4; key = 0xAD; return true; }
        return false;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !TryParseVersion(s, out int version, out _)) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = version > 5 ? (long)count * 0x18L : (long)count * 4L;
        long start = version > 5 ? 0x10L : 0x0CL;
        return indexBytes <= l.MaxIndexBytes && start + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseVersion(s, out int version, out byte key), "Invalid Aoi BOX header.");
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        var items = new List<Item>(count);

        if (version > 5)
        {
            long floor = Table(s, c.Limits, 0x10, count, 0x18);
            byte[] index = Bytes(s, 0x10, (long)count * 0x18L, c.Limits.MaxIndexBytes, c.CancellationToken);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int p = i * 0x18;
                string entryName = Name(index.AsSpan(p, 0x10));
                Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid Aoi BOX entry name.");
                uint offset = U32(index, p + 0x10);
                uint size = U32(index, p + 0x14);
                Require(offset >= floor, "Aoi BOX entry overlaps index.");
                Bounds(offset, size, s.Length);
                items.Add(MakeXorItem(s, entryName, offset, size, key));
            }
        }
        else
        {
            long floor = Table(s, c.Limits, 0x0C, count, 4);
            byte[] table = Bytes(s, 0x0C, (long)count * 4L, c.Limits.MaxIndexBytes, c.CancellationToken);
            string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                long offset = U32(table, i * 4);
                long end = i + 1 == count ? s.Length : U32(table, (i + 1) * 4);
                Require(offset >= floor && end >= offset, "Invalid Aoi BOX v5 entry range.");
                long size = end - offset;
                Bounds(offset, size, s.Length);
                items.Add(MakeXorItem(s, $"{stem}#{i:D2}.evt", offset, size, key));
            }
        }
        return items;
    }

    private static Item MakeXorItem(IBinarySource s, string path, long offset, long size, byte key) =>
        new(path, offset, size, size, ctx =>
        {
            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
            byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
            for (int i = 0; i < data.Length; i++)
            {
                if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                data[i] ^= key;
            }
            return data;
        });
}

internal sealed class AoiMyArchive()
    : LongTailArchive("Aoi", "AOIMY", ".box")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AOIMY01\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 12 || !Magic(s, "AOIMY01\0"u8)) return false;
        int count = Wave7Batch4Helper.ReadInt32BE(s, 8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x18L;
        return indexBytes <= l.MaxIndexBytes && 0x10L + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(Wave7Batch4Helper.ReadInt32BE(s, 8), c.Limits.MaxEntryCount);
        long floor = Table(s, c.Limits, 0x10, count, 0x18);
        byte[] index = Bytes(s, 0x10, (long)count * 0x18L, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x18;
            string entryName = Name(index.AsSpan(p, 0x10));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid AOIMY entry name.");
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(p + 0x10, 4));
            uint size = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(p + 0x14, 4));
            Require(offset >= floor, "AOIMY entry overlaps index.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size, size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                uint cur = offset;
                for (int j = 0; j < data.Length; j++)
                {
                    if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[j] ^= AoiShared.KeyFromOffset(cur++);
                }
                return data;
            }));
        }
        return items;
    }
}

internal sealed class AoiMyUnicodeArchive()
    : LongTailArchive("Aoi", "AOIMYUNICODE", ".box")
{
    private static ReadOnlySpan<byte> HeaderMagic =>
        [(byte)'A', 0, (byte)'O', 0, (byte)'I', 0, (byte)'M', 0, (byte)'Y', 0, (byte)'0', 0, (byte)'1', 0, 0, 0];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(HeaderMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x16 || !Magic(s, HeaderMagic)) return false;
        int count = Wave7Batch4Helper.ReadInt32BE(s, 0x10);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x28L;
        return indexBytes <= l.MaxIndexBytes && 0x18L + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(Wave7Batch4Helper.ReadInt32BE(s, 0x10), c.Limits.MaxEntryCount);
        long floor = Table(s, c.Limits, 0x18, count, 0x28);
        byte[] index = Bytes(s, 0x18, (long)count * 0x28L, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x28;
            string entryName = Wave7Batch4Helper.ReadUtf16CString(index.AsSpan(p, 0x20));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid AOIMY Unicode entry name.");
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(p + 0x20, 4));
            uint size = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(p + 0x24, 4));
            Require(offset >= floor, "AOIMY Unicode entry overlaps index.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size, size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                uint cur = offset;
                for (int j = 0; j < data.Length; j++)
                {
                    if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[j] ^= AoiShared.KeyFromOffset(cur++);
                }
                return data;
            }));
        }
        return items;
    }
}

internal sealed class AoiAgfImage()
    : ClassicImage("image.aoi.agf", "Aoi AGF", "Aoi", ".agf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AGF\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x80 || l.MaxProbeBytes < 0x80 || !Magic(s, "AGF\0"u8)) return false;
        int version = s.ReadInt32LE(4);
        if (version is not (1 or 2)) return false;
        uint w = s.ReadUInt32LE(0x1C);
        uint h = s.ReadUInt32LE(0x20);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        uint dataOff = s.ReadUInt32LE(version == 1 ? 0x0C : 0x10);
        return dataOff >= 0x80 && dataOff <= s.Length;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var (w, h, bgra) = await DecodeBgraAsync(name, s, c, depth: 0).ConfigureAwait(false);
        return new DecodedImageSet([new DecodedImage(w, h, Wave6Batch4Helper.Bgra32ToRgba(bgra))]);
    }

    private async ValueTask<(int Width, int Height, byte[] Bgra)> DecodeBgraAsync(
        string name, IBinarySource s, OperationContext c, int depth)
    {
        int version = s.ReadInt32LE(4);
        int width = Size(s.ReadUInt32LE(0x1C), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(0x20), c.Limits.MaxImageDimension);
        int totalLen = Pixels(width, height, c.Limits);
        uint dataOff = s.ReadUInt32LE(version == 1 ? 0x0C : 0x10);
        uint flags = version == 2 ? s.ReadUInt32LE(0x54) : 0;
        uint baseNameOff = version == 2 ? s.ReadUInt32LE(0x6C) : 0;
        Bounds(dataOff, 0, s.Length);

        byte[] input = Bytes(s, dataOff, s.Length - dataOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgra = new byte[totalLen];
        int src = 0, dst = 0;
        while (dst < bgra.Length)
        {
            if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(src + 4 <= input.Length, "Truncated Aoi AGF stream.");
            uint op = U32(input, src);
            src += 4;
            int count = (int)(op >> 8);
            switch (op & 0xFF)
            {
                case 1:
                {
                    int bytes = checked(count * 4);
                    Require(bytes >= 0 && src + bytes <= input.Length && dst + bytes <= bgra.Length, "Invalid AGF op 1.");
                    Buffer.BlockCopy(input, src, bgra, dst, bytes);
                    src += bytes;
                    dst += bytes;
                    break;
                }
                case 2:
                {
                    int bytes = checked(count * 4);
                    Require(bytes >= 4 && src + 4 <= input.Length && dst + bytes <= bgra.Length, "Invalid AGF op 2.");
                    Buffer.BlockCopy(input, src, bgra, dst, 4);
                    src += 4;
                    if (bytes > 4)
                        Wave7Batch1Helper.CopyOverlapped(bgra, dst, dst + 4, bytes - 4);
                    dst += bytes;
                    break;
                }
                case 3:
                {
                    int chunkSize = checked((count >> 8) * 4);
                    int repeats = count & 0xFF;
                    int bytes = checked(repeats * chunkSize);
                    Require(chunkSize > 0 && repeats > 0 && src + chunkSize <= input.Length && dst + bytes <= bgra.Length,
                        "Invalid AGF op 3.");
                    Buffer.BlockCopy(input, src, bgra, dst, chunkSize);
                    src += chunkSize;
                    if (bytes > chunkSize)
                        Wave7Batch1Helper.CopyOverlapped(bgra, dst, dst + chunkSize, bytes - chunkSize);
                    dst += bytes;
                    break;
                }
                case 4:
                {
                    int backOff = checked((count & 0xFFF) * 4);
                    int bytes = checked((count >> 12) * 4);
                    Require(backOff > 0 && dst - backOff >= 0 && bytes >= 0 && dst + bytes <= bgra.Length,
                        "Invalid AGF op 4.");
                    Wave7Batch1Helper.CopyOverlapped(bgra, dst - backOff, dst, bytes);
                    dst += bytes;
                    break;
                }
                case 5:
                {
                    int pixels = (count >> 8) & 0xFF;
                    int skipBytes = (pixels - pixels / 4) * 4;
                    Require(src + skipBytes <= input.Length && dst + pixels * 4 <= bgra.Length, "Invalid AGF op 5.");
                    src += skipBytes;
                    dst += pixels * 4;
                    break;
                }
                default:
                    throw new InvalidDataException($"Unknown Aoi AGF opcode {op & 0xFF}.");
            }
        }

        if (depth == 0 && (flags & 0x10) != 0 && baseNameOff != 0 && c.CompanionResolver is not null && baseNameOff < input.Length)
        {
            string baseFile = Wave7Batch4Helper.ReadUtf16CString(input.AsSpan((int)baseNameOff));
            if (!string.IsNullOrWhiteSpace(baseFile))
            {
                using IBinarySource? baseSrc = await Wave7Batch1Helper
                    .TryOpenCompanionCaseAsync(c.CompanionResolver, baseFile, c)
                    .ConfigureAwait(false);
                if (baseSrc is not null && Matches(baseFile, baseSrc, c.Limits))
                {
                    try
                    {
                        var (bw, bh, baseBgra) = await DecodeBgraAsync(baseFile, baseSrc, c, depth + 1).ConfigureAwait(false);
                        if (bw == width && bh == height)
                        {
                            for (int i = 0; i < bgra.Length; i += 4)
                            {
                                if ((bgra[i] | bgra[i + 1] | bgra[i + 2] | bgra[i + 3]) == 0)
                                {
                                    bgra[i] = baseBgra[i];
                                    bgra[i + 1] = baseBgra[i + 1];
                                    bgra[i + 2] = baseBgra[i + 2];
                                    bgra[i + 3] = baseBgra[i + 3];
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
                    {
                        // Ignore malformed differential base image.
                    }
                }
            }
        }
        return (width, height, bgra);
    }
}
