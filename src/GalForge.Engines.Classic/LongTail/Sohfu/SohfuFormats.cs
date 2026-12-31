// Format references (MIT): GARbro-Mod ArcFormats/Sohfu/ArcSKA.cs & ImageDTL.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SohfuSkaArchive()
    : ClassicArchive("archive.sohfu.ska", "Sohfu SKA", "Sohfu", ".ska")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("IPF2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 8 || !Magic(s, "IPF2"u8))
            return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x18L;
        return indexBytes <= l.MaxIndexBytes && 8L + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x18;
            ReadOnlySpan<byte> nameBuf = table.AsSpan(p, 0x10);
            int nameEnd = nameBuf.IndexOf((byte)0);
            if (nameEnd < 0) nameEnd = nameBuf.Length;
            string entryName = Sjis.GetString(nameBuf[..nameEnd]);
            if (nameEnd + 1 < nameBuf.Length)
            {
                string ext = Wave7Batch4Helper.ReadCString(nameBuf[(nameEnd + 1)..]);
                if (!string.IsNullOrEmpty(ext))
                    entryName = Path.ChangeExtension(entryName, ext);
            }
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName),
                "Invalid Sohfu SKA entry name.");
            long off = U32(table, p + 0x10);
            long size = U32(table, p + 0x14);
            Bounds(off, size, s.Length);

            if (size >= 0x0C && Magic(s, "LS8B"u8, off))
            {
                long unpacked = s.ReadUInt32LE(off + 4);
                items.Add(new Item(safeName, off, size, unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(unpacked, max);
                    byte[] packed = Bytes(s, off + 0x0C, size - 0x0C, max, ctx.CancellationToken);
                    return LzssUnpack(packed, outLen, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(safeName, off, size, size));
            }
        }
        return items;
    }

    private static byte[] LzssUnpack(ReadOnlySpan<byte> input, int unpackedSize, CancellationToken ct)
    {
        byte[] frame = new byte[0x1000];
        byte[] output = new byte[unpackedSize];
        int framePos = 0xFFF;
        int src = 0;
        int dst = 0;
        int ctl = 1;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (ctl == 1)
            {
                if (src >= input.Length) break;
                ctl = input[src++] | 0x100;
            }
            if ((ctl & 1) == 0)
            {
                if (src >= input.Length) break;
                byte b = input[src++];
                frame[++framePos & 0xFFF] = b;
                output[dst++] = b;
            }
            else
            {
                if (src + 2 > input.Length) break;
                int lo = input[src++];
                int hi = input[src++];
                int offset = (hi << 4) | (lo >> 4);
                int count = 3 + (lo & 0xF);
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte v = frame[(offset + framePos++ - 0xFFF) & 0xFFF];
                    frame[framePos & 0xFFF] = v;
                    output[dst++] = v;
                }
            }
            ctl >>= 1;
        }
        return output;
    }
}

internal sealed class SohfuDtlImage()
    : ClassicImage("image.sohfu.dtl", "Sohfu DTL Image", "Sohfu", ".ls8b", ".ls8")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DTL_"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x18 || !Magic(s, "DTL_"u8))
            return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(12);
        int bpp = s.ReadInt32LE(16);
        int stride = s.ReadInt32LE(20);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        if (bpp is not (4 or 8 or 24 or 32) || stride <= 0) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        long minStride = ((long)w * bpp + 7) / 8;
        return stride >= minStride && 0x18L + (long)stride * h <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(16);
        int stride = s.ReadInt32LE(20);
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] raw = Bytes(s, 0x18, checked((long)stride * h), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        byte[] rgba;
        if (bpp == 4)
        {
            rgba = new byte[rgbaLen];
            for (int y = 0; y < h; y++)
            {
                if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int sr = y * stride;
                int dr = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    byte b = raw[sr + (x >> 1)];
                    int v = ((x & 1) == 0 ? (b >> 4) : (b & 0xF)) * 17;
                    int dp = dr + x * 4;
                    rgba[dp] = (byte)v;
                    rgba[dp + 1] = (byte)v;
                    rgba[dp + 2] = (byte)v;
                    rgba[dp + 3] = 255;
                }
            }
        }
        else if (bpp == 8)
        {
            rgba = ClassicWave4Helper.Gray8ToRgba(raw, w, h, stride);
        }
        else
        {
            rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, h, bpp, stride, hasAlpha: bpp == 32, flipped: false);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class SohfuDtlcImage()
    : ClassicImage("image.sohfu.dtlc", "Sohfu DTLC/DTLA Image", "Sohfu", ".ls8b", ".ls8")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("DTLC"u8, 0), U32("DTLA"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x18) return false;
        if (!Magic(s, "DTLC"u8) && !Magic(s, "DTLA"u8)) return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(12);
        int bpp = s.ReadInt32LE(16);
        int stride = s.ReadInt32LE(20);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        if (bpp is not (24 or 32) || stride <= 0) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        return stride >= (long)w * (bpp / 8) && 0x18L + h * 4L + (long)stride * h <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(16);
        int stride = s.ReadInt32LE(20);
        Pixels(w, h, c.Limits);

        long pos = 0x18;
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            int spanCount = s.ReadInt32LE(pos);
            Require(spanCount >= 0, "Invalid DTLC row span count.");
            pos = checked(pos + 4L + (long)spanCount * 8L);
            Require(pos <= s.Length, "DTLC row span table exceeds file length.");
        }

        byte[] raw = Bytes(s, pos, checked((long)stride * h), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, h, bpp, stride, hasAlpha: bpp == 32, flipped: false);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
