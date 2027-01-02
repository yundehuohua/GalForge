// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// LiLiM AOS v1 (linked-block structural archive)
public sealed class LilimAosV1ArchiveFormat() : ClassicArchive("archive.lilim.aos1", "LiLiM AOS v1", "LiLiM", ".aos")
{
    private static bool AllEqual(ReadOnlySpan<byte> span, byte val)
    {
        foreach (byte b in span) if (b != val) return false;
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x40 || l.MaxProbeBytes < 0x20 || s.ReadUInt8(0) == 0) return false;
        long firstOff = s.ReadUInt32LE(0x10);
        if (firstOff < 0x20 || firstOff + 0x10 > s.Length || (firstOff & 0x1F) != 0) return false;
        byte[] marker = Bytes(s, firstOff, 0x10, 0x10);
        if (!AllEqual(marker, 0xFF) && !AllEqual(marker, 0x00)) return false;
        byte[] firstName = Bytes(s, 0, 0x10, 0x10);
        int len = Wave5Shared.ReadCStringLength(firstName, 0, 0x10);
        if (len <= 0) return false;
        long size = s.ReadUInt32LE(0x14);
        return 0x20L + firstOff + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var visited = new HashSet<long>();
        long pos = 0;
        string? lastName = null;
        while (pos + 0x20 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(visited.Add(pos), "Cycle detected in LiLiM AOS v1 index.");
            byte[] entryBuf = Bytes(s, pos, 0x20, 0x20);
            var nameSpan = entryBuf.AsSpan(0, 0x10);
            if (AllEqual(nameSpan, 0xFF))
            {
                long skip = U32(entryBuf, 0x10);
                pos = checked(pos + 0x20 + skip);
                continue;
            }
            int len = Wave5Shared.ReadCStringLength(nameSpan, 0, 0x10);
            if (len == 0) break;
            string entryName = NameLenient(nameSpan[..len]);
            Require(entryName != lastName && Wave5Shared.IsCleanRelativeName(entryName), "Invalid LiLiM AOS v1 entry name.");
            lastName = entryName;
            long relOff = U32(entryBuf, 0x10);
            long size = U32(entryBuf, 0x14);
            pos += 0x20;
            long off = checked(pos + relOff);
            Bounds(off, size, s.Length);
            Require(items.Count < c.Limits.MaxEntryCount, "LiLiM AOS v1 entry count exceeds limit.");
            bool isScript = entryName.EndsWith(".scr", StringComparison.OrdinalIgnoreCase);
            if (isScript && size >= 4)
            {
                long unpacked = s.ReadUInt32LE(off);
                items.Add(new(entryName, off, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, off + 4, size - 4, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackHuffman(raw, 0, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new(entryName, off, size));
            }
        }
        return items;
    }
}

// LiLiM Multi-frame ABM (ref ArcFormats/Lilim/ArcABM.cs) — STRUCTURAL
public sealed class LilimAbmArchiveFormat()
    : ClassicArchive("archive.lilim.abm", "LiLiM ABM Multi-Frame", "LiLiM", ".abm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x46 || l.MaxProbeBytes < 0x46 || !Magic(s, "BM"u8)) return false;
        int type = (sbyte)s.ReadUInt8(0x1C);
        if (type is not (1 or 2)) return false;
        if (type == 1 && Wave6Batch4Helper.IsStandardOneBitBmp(s)) return false;
        int count = s.ReadInt16LE(0x3A);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableBytes = (long)count * 4L;
        if (tableBytes > l.MaxIndexBytes || 0x42L + tableBytes >= s.Length) return false;
        uint w = s.ReadUInt32LE(0x12);
        uint h = s.ReadUInt32LE(0x16);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4L > l.MaxDecodedImageBytes) return false;
        long firstOff = s.ReadUInt32LE(0x42);
        if (firstOff < 0x42L + tableBytes || firstOff >= s.Length) return false;
        if (type == 1 && checked(firstOff + (long)w * h * 3L) > s.Length) return false;
        long prev = firstOff;
        for (int i = 1; i < count; i++)
        {
            long offPos = 0x42 + i * 4L;
            if (offPos + 4L > l.MaxProbeBytes) break;
            long next = s.ReadUInt32LE(offPos);
            if (next <= prev || next >= s.Length) return false;
            prev = next;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int type = (sbyte)s.ReadUInt8(0x1C);
        int count = Size(s.ReadInt16LE(0x3A), c.Limits.MaxEntryCount);
        int w = Size(s.ReadUInt32LE(0x12), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x16), c.Limits.MaxImageDimension);
        int bgraLen = Pixels(w, h, c.Limits);
        byte[] offsetTable = Bytes(s, 0x42, (long)count * 4L, c.Limits.MaxIndexBytes);
        long baseOff = U32(offsetTable, 0);
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "frame";

        for (int i = 0; i < count; i++)
        {
            long start = U32(offsetTable, i * 4);
            long end = i + 1 < count ? U32(offsetTable, (i + 1) * 4) : s.Length;
            Require(end > start && end <= s.Length, "Invalid ABM frame offset table.");
            long frameSize = end - start;
            int frameIdx = i;
            yield return new($"{baseName}#{i:D4}.png", start, frameSize, bgraLen, ctx =>
            {
                byte[] full = Bytes(s, 0, s.Length, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if (type == 1)
                {
                    int bgrLen = checked(w * h * 3);
                    Bounds(baseOff, bgrLen, full.Length);
                    byte[] bgr = new byte[bgrLen];
                    Buffer.BlockCopy(full, (int)baseOff, bgr, 0, bgrLen);
                    if (frameIdx != 0)
                        Wave6Batch4Helper.ReadAbmStream24(full, (int)start, bgr, bgrLen, ctx.CancellationToken);
                    byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }
                else
                {
                    byte[] canvas = new byte[bgraLen];
                    var baseFrame = Wave6Batch4Helper.ReadAbmV2Frame(full, (int)baseOff, ctx.Limits, ctx.CancellationToken);
                    Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, baseFrame.X, baseFrame.Y, baseFrame.W, baseFrame.H, baseFrame.Bgra);
                    if (frameIdx != 0)
                    {
                        var delta = Wave6Batch4Helper.ReadAbmV2Frame(full, (int)start, ctx.Limits, ctx.CancellationToken);
                        Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, delta.X, delta.Y, delta.W, delta.H, delta.Bgra);
                    }
                    byte[] rgba = Wave6Batch4Helper.Bgra32ToRgba(canvas);
                    return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
                }
            });
        }
    }
}

// LiLiM / SFA FGA (ref ArcFormats/Lilim/ArcFGA.cs) — STRUCTURAL
public sealed class LilimFgaArchiveFormat()
    : ClassicArchive("archive.lilim.fga", "LiLiM FGA", "LiLiM", ".fga")
{
    private const int BlockSize = 0x318;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < BlockSize || l.MaxProbeBytes < 0x18) return false;
        byte[] first = Bytes(s, 0, 0x18, 0x18);
        if (first[0] == 0) return false;
        if (first[0] == 0xFF)
        {
            long nextOff = U32(first, 0x0C);
            return nextOff > 0 && checked(nextOff + BlockSize) <= s.Length;
        }
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(first.AsSpan(0, 0x0C))) return false;
        long off = U32(first, 0x0C);
        long size = U32(first, 0x10);
        return off >= BlockSize && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var visited = new HashSet<long>();
        long indexOff = 0;
        long indexBytesRead = 0;
        byte[] buf = new byte[BlockSize];

        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(visited.Add(indexOff), "Cyclic FGA index link.");
            indexBytesRead = checked(indexBytesRead + BlockSize);
            Size(indexBytesRead, c.Limits.MaxIndexBytes);
            Bounds(indexOff, BlockSize, s.Length);
            s.ReadExactlyAt(indexOff, buf);

            bool linked = false;
            for (int pos = 0; pos + 0x18 <= BlockSize; pos += 0x18)
            {
                if (buf[pos] == 0) break;
                if (buf[pos] == 0xFF)
                {
                    long nextOff = U32(buf, pos + 0x0C);
                    Require(nextOff > indexOff && checked(nextOff + BlockSize) <= s.Length, "Invalid FGA link offset.");
                    indexOff = nextOff;
                    linked = true;
                    break;
                }
                string entryName = Wave6Batch4Helper.ReadCString(buf, pos, 0x0C);
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid FGA entry name.");
                long off = U32(buf, pos + 0x0C);
                long size = U32(buf, pos + 0x10);
                Bounds(off, size, s.Length);
                if (safeName.EndsWith(".scr", StringComparison.OrdinalIgnoreCase))
                {
                    Require(size >= 4, "Truncated FGA packed script.");
                    long unpacked = s.ReadUInt32LE(off);
                    items.Add(new(safeName, off, size, unpacked, ctx =>
                    {
                        long budget = ctx.Limits.MaxMemoryCacheBytes;
                        Size(checked(size - 4 + unpacked), budget);
                        byte[] packed = Bytes(s, off + 4, size - 4, budget, ctx.CancellationToken);
                        return Wave5Shared.UnpackHuffman(packed, 0, (int)unpacked, budget, ctx.CancellationToken);
                    }));
                }
                else
                {
                    items.Add(new(safeName, off, size));
                }
            }
            if (!linked) break;
        }
        return items;
    }
}

// LiLiM ABM single image (ref ArcFormats/Lilim/ImageABM.cs)
public sealed class LilimAbmImageDecoder()
    : ClassicImage("image.lilim.abm", "LiLiM ABM", "LiLiM", ".abm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("BM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x46 || l.MaxProbeBytes < 0x46 || !Magic(s, "BM"u8)) return false;
        int type = s.ReadInt16LE(0x1C);
        uint w = s.ReadUInt32LE(0x12);
        uint h = s.ReadUInt32LE(0x16);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4L > l.MaxDecodedImageBytes) return false;

        long frameOffset;
        if (type is 1 or 2)
        {
            if (!Extension(name)) return false;
            if (type == 1 && Wave6Batch4Helper.IsStandardOneBitBmp(s)) return false;
            int count = s.ReadUInt16LE(0x3A);
            if (count == 0 || count > 0xFF) return false;
            frameOffset = s.ReadUInt32LE(0x42);
            if (frameOffset < 0x42L + count * 4L || frameOffset >= s.Length) return false;
            if (type == 1 && checked(frameOffset + (long)w * h * 3L) > s.Length) return false;
            return true;
        }
        if (type is 32 or 24 or 8 or -8)
        {
            uint bfSize = s.ReadUInt32LE(2);
            if (bfSize == 0 || bfSize == s.Length) return false;
            frameOffset = s.ReadUInt32LE(0x0A);
            if (frameOffset < (type is 8 or -8 ? 0x436L : 0x36L) || frameOffset >= s.Length) return false;
            return true;
        }
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int type = s.ReadInt16LE(0x1C);
        int w = Size(s.ReadUInt32LE(0x12), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x16), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(w, h, c.Limits);
        long baseOff = type is 1 or 2 ? s.ReadUInt32LE(0x42) : s.ReadUInt32LE(0x0A);
        byte[] file = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba;

        switch (type)
        {
            case 8:
            case -8:
            {
                Bounds(0x36, 1024, file.Length);
                int count = checked(w * h);
                byte[] indices = new byte[count];
                byte[] alpha = new byte[count];
                if (type == 8)
                {
                    Bounds(baseOff, count, file.Length);
                    Buffer.BlockCopy(file, (int)baseOff, indices, 0, count);
                    Array.Fill(alpha, (byte)0xFF);
                }
                else
                {
                    Wave6Batch4Helper.ReadAbmStream8(file, (int)baseOff, indices, alpha, c.CancellationToken);
                }
                rgba = new byte[rgbaLen];
                for (int i = 0; i < count; i++)
                {
                    int pi = 0x36 + indices[i] * 4;
                    int di = i * 4;
                    rgba[di] = file[pi + 2];
                    rgba[di + 1] = file[pi + 1];
                    rgba[di + 2] = file[pi];
                    rgba[di + 3] = alpha[i];
                }
                break;
            }
            case 1:
            {
                int bgrLen = checked(w * h * 3);
                Bounds(baseOff, bgrLen, file.Length);
                byte[] bgr = new byte[bgrLen];
                Buffer.BlockCopy(file, (int)baseOff, bgr, 0, bgrLen);
                rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
                break;
            }
            case 24:
            {
                int bgrLen = checked(w * h * 3);
                byte[] bgr = new byte[bgrLen];
                Wave6Batch4Helper.ReadAbmStream24(file, (int)baseOff, bgr, bgrLen, c.CancellationToken);
                rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
                break;
            }
            case 2:
            {
                byte[] canvas = new byte[rgbaLen];
                var frame = Wave6Batch4Helper.ReadAbmV2Frame(file, (int)baseOff, c.Limits, c.CancellationToken);
                Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, frame.X, frame.Y, frame.W, frame.H, frame.Bgra);
                rgba = Wave6Batch4Helper.Bgra32ToRgba(canvas);
                break;
            }
            case 32:
            {
                byte[] bgra = new byte[rgbaLen];
                int p = (int)baseOff;
                Wave6Batch4Helper.ReadAbmStream32(file, ref p, bgra, rgbaLen, c.CancellationToken);
                rgba = Wave6Batch4Helper.Bgra32ToRgba(bgra);
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported ABM mode {type}.");
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// LiLiM obfuscated BMP (ref ArcFormats/Lilim/ImageIMG.cs)
public sealed class LilimImgBmpImageDecoder()
    : ClassicImage("image.lilim.imgbmp", "LiLiM IMG/BMP", "LiLiM", ".img")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x36 || l.MaxProbeBytes < 0x20) return false;
        byte[] h = Bytes(s, 0, 0x20, 0x20);
        for (int i = 0; i < h.Length; i++) h[i] ^= 0xFF;
        if (h[0] != (byte)'B' || h[1] != (byte)'M') return false;
        uint bfSize = U32(h, 2);
        uint bfOffBits = U32(h, 10);
        uint biSize = U32(h, 14);
        int w = I32(h, 18);
        int ht = Math.Abs(I32(h, 22));
        int planes = U16(h, 26);
        int bpp = U16(h, 28);
        return bfSize >= 0x36 && bfSize <= s.Length && bfOffBits >= 0x36 && bfOffBits < s.Length &&
               biSize is 40 or 52 or 56 or 108 or 124 &&
               w > 0 && ht > 0 && w <= l.MaxImageDimension && ht <= l.MaxImageDimension &&
               planes == 1 && bpp is 1 or 4 or 8 or 16 or 24 or 32;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(data.Length >= 0x20, "Truncated IMG/BMP header.");
        for (int i = 0; i < 0x20; i++) data[i] ^= 0xFF;
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// LiLiM obfuscated PNG (ref ArcFormats/Lilim/ImageIMG.cs)
public sealed class LilimImgPngImageDecoder()
    : ClassicImage("image.lilim.imgpng", "LiLiM IMG/PNG", "LiLiM", ".img")
{
    private static readonly byte[] InvertedPngMagic = [0x76, 0xAF, 0xB1, 0xB8, 0xF2, 0xF5, 0xE5, 0xF5];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        s.Length >= 0x20 && l.MaxProbeBytes >= InvertedPngMagic.Length && Magic(s, InvertedPngMagic);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(data.Length >= 0x20, "Truncated IMG/PNG header.");
        for (int i = 0; i < 0x20; i++) data[i] ^= 0xFF;
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
