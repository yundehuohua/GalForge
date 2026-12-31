// Format references (MIT): GARbro-Mod ArcFormats/Tanaka/ImageBC.cs & ArcSMV.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class TanakaTxReader
{
    internal static byte[] Unpack(ReadOnlySpan<byte> input, int width, int height, int bpp, int stride, CancellationToken ct)
    {
        int alignedStride = checked((stride + 3) & ~3);
        byte[] output = new byte[checked(alignedStride * height)];
        if (output.Length == 0) return output;

        int src = 0;
        int initCopy = Math.Min(2, Math.Min(input.Length, output.Length));
        input.Slice(0, initCopy).CopyTo(output.AsSpan(0, initCopy));
        src += initCopy;
        int dst = initCopy;

        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            if ((ctl & 0xE0) == 0xE0)
            {
                int count = Math.Min((ctl & 0x1F) + 1, output.Length - dst);
                Require(src + count <= input.Length, "Truncated TX04 literal run.");
                input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
                continue;
            }
            int offset, count2, back;
            if ((ctl & 0xE0) == 0xC0)
            {
                Require(src + 1 < input.Length, "Truncated TX04 short match.");
                offset = (ctl + (input[src++] << 5)) & 0x1F;
                count2 = input[src++];
                back = dst - 1 - offset;
            }
            else if ((ctl & 0xC0) == 0)
            {
                offset = (ctl >> 3) & 7;
                count2 = ctl & 7;
                if (count2 != 7) count2 += 2;
                else { Require(src < input.Length, "Truncated TX04 count."); count2 = input[src++]; }
                back = dst - 1 - offset;
            }
            else if ((ctl & 0xC0) == 0x40)
            {
                offset = (ctl >> 2) & 0x0F;
                count2 = ctl & 3;
                if (count2 != 3) count2 += 2;
                else { Require(src < input.Length, "Truncated TX04 count."); count2 = input[src++]; }
                back = dst - stride + offset - 8;
            }
            else
            {
                offset = (ctl >> 2) & 0x0F;
                count2 = ctl & 3;
                if (count2 != 3) count2 += 2;
                else { Require(src < input.Length, "Truncated TX04 count."); count2 = input[src++]; }
                back = dst - stride * 2 + offset - 8;
            }
            count2 = Math.Min(count2, output.Length - dst);
            if (count2 > 0)
            {
                Wave7Batch1Helper.CopyOverlapped(output, back, dst, count2);
                dst += count2;
            }
        }

        int pixelSize = bpp / 8;
        if (pixelSize > 1)
        {
            int length = stride * height;
            for (int row = 0; row < length; row += stride)
            {
                int p = row;
                for (int x = 1; x < width; x++)
                {
                    for (int i = 0; i < pixelSize; i++)
                        output[p + pixelSize + i] = unchecked((byte)(output[p + pixelSize + i] + output[p + i]));
                    p += pixelSize;
                }
            }
        }
        return output;
    }
}

internal sealed class TanakaBcImage()
    : ClassicImage("image.tanaka.bc", "Tanaka Tatsuhiro BC Image", "Tanaka", ".bc", ".bmp")
{
    private const uint Tx04Magic = 0x34305854u; // "TX04"

    private static bool TryReadHeader(
        IBinarySource s, ResourceLimits l, out int w, out int h, out int bpp,
        out int colors, out int stride, out long dataOffset)
    {
        w = h = bpp = colors = stride = 0;
        dataOffset = 0;
        if (s.Length < 0x3E || l.MaxProbeBytes < 0x36 || !Magic(s, "BC"u8)) return false;
        long txOff = s.ReadUInt32LE(0x0A);
        if (txOff < 0x36 || txOff + 8 > s.Length) return false;
        w = s.ReadInt32LE(0x12);
        h = s.ReadInt32LE(0x16);
        bpp = s.ReadUInt16LE(0x1C);
        colors = s.ReadInt32LE(0x2E);
        if (colors <= 0) colors = 256;
        if (bpp is not (8 or 16 or 24 or 32) || colors > 256) return false;
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (s.ReadUInt32LE(txOff) != Tx04Magic) return false;
        stride = s.ReadUInt16LE(txOff + 4);
        int txHeight = s.ReadUInt16LE(txOff + 6);
        if (txHeight != h || stride < w * (bpp / 8)) return false;
        dataOffset = txOff + 8;
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadHeader(s, l, out _, out _, out _, out _, out _, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, c.Limits, out int width, out int height, out int bpp,
            out int colors, out int stride, out long dataOff), "Invalid BC header.");
        Pixels(width, height, c.Limits);

        byte[] palette = bpp == 8 ? Bytes(s, 0x36, colors * 4L, 1024) : [];
        byte[] packed = Bytes(s, dataOff, s.Length - dataOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] raw = TanakaTxReader.Unpack(packed, width, height, bpp, stride, c.CancellationToken);
        int alignedStride = (stride + 3) & ~3;

        byte[] rgba = bpp == 16
            ? Wave7Batch1Helper.Bgr555ToRgba(raw, width, height, alignedStride, flipVertical: true)
            : Wave7Batch4Helper.PixelsToRgba(raw, width, height, bpp, alignedStride, hasAlpha: bpp == 32, flipped: true, palette);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}

internal sealed class TanakaSmvArchive()
    : ClassicArchive("archive.tanaka.smv", "Tanaka Tatsuhiro SMV1", "Tanaka", ".smv")
{
    private const uint Tx04Magic = 0x34305854u;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SMV1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x460 || l.MaxProbeBytes < 0x54 || !Magic(s, "SMV1"u8)) return false;
        if (s.ReadUInt32LE(4) != s.Length) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint headerSize = s.ReadUInt32LE(0x40);
        int bpp = s.ReadInt32LE(0x4E);
        if (bpp != 8) return false;
        long palOff = 0x40L + headerSize + 4;
        long indexOff = palOff + 0x400L;
        long indexBytes = (long)count * 0x10L;
        return indexBytes <= l.MaxIndexBytes && indexOff + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long palOff = 0x40L + s.ReadUInt32LE(0x40) + 4;
        byte[] palette = Bytes(s, palOff, 0x400, 0x400);
        long indexOff = palOff + 0x400L;
        byte[] table = Bytes(s, indexOff, (long)count * 0x10L, c.Limits.MaxIndexBytes, c.CancellationToken);
        string stem = Path.GetFileNameWithoutExtension(name);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x10;
            long off = U32(table, p);
            long size = U32(table, p + 4);
            Bounds(off, size, s.Length);
            Require(size >= 8 && s.ReadUInt32LE(off) == Tx04Magic, "Invalid SMV1 frame header.");

            long capOff = off, capSize = size;
            items.Add(new Item($"{stem}#{i:D2}.png", capOff, capSize, Decode: ctx =>
            {
                int w = s.ReadUInt16LE(capOff + 4);
                int h = s.ReadUInt16LE(capOff + 6);
                Pixels(w, h, ctx.Limits);
                byte[] packed = Bytes(s, capOff + 8, capSize - 8, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                byte[] raw = TanakaTxReader.Unpack(packed, w, h, 8, w, ctx.CancellationToken);
                int alignedStride = (w + 3) & ~3;
                byte[] rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, h, 8, alignedStride, hasAlpha: false, flipped: true, palette);
                return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
            }));
        }
        return items;
    }
}
