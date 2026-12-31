namespace GalForge.Engines.Classic;

internal sealed class PspGimImage() : ClassicImage("image.psp.gim", "PSP GIM", "PSP", ".gim", ".mig")
{
    private readonly record struct Section(long Start, long End, int Format);
    private sealed record Layout(bool Little, int Width, int Height, int Bits, bool Tiled, Section Image, Section? Palette);

    public override FormatProbeHints ProbeHints => new(MagicWordsLE: [0x494D, 0x4947]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 48 || s.Length < 64 || (!Magic(s, "MIG"u8) && !Magic(s, "GIM"u8))) return false;
        return Parse(s, l).Bits > 0;
    }

    private static Layout Parse(IBinarySource s, ResourceLimits limits)
    {
        bool little = Magic(s, "MIG"u8);
        int Short(long p) => little ? s.ReadUInt16LE(p) : BinaryPrimitives.ReverseEndianness(s.ReadUInt16LE(p));
        uint Word(long p) => little ? s.ReadUInt32LE(p) : BinaryPrimitives.ReverseEndianness(s.ReadUInt32LE(p));
        Section? image = null, palette = null;
        int width = 0, height = 0, order = 0, bits = 0;
        long p = 16, budget = 0;
        for (int i = 0; i < 128 && p <= s.Length - 16; i++)
        {
            Size(budget += 16, Math.Min(limits.MaxProbeBytes, limits.MaxIndexBytes));
            int type = Short(p);
            if (type == 255) break;
            long length = Word(p + 4), next = Word(p + 8), header = Word(p + 12);
            Require(header >= 16 && length >= header && length <= s.Length - p);
            if ((type == 4 && image is null) || (type == 5 && palette is null))
            {
                Size(budget += 32, Math.Min(limits.MaxProbeBytes, limits.MaxIndexBytes));
                long meta = p + header;
                Bounds(meta, 32, p + length);
                long start = meta + Word(meta + 28);
                Require(start >= meta + 32 && start < p + length);
                var section = new Section(start, p + length, Short(meta + 4));
                if (type == 4)
                {
                    order = Short(meta + 6);
                    width = Short(meta + 8);
                    height = Short(meta + 10);
                    bits = Short(meta + 12);
                    Require(order is 0 or 1 && bits == (section.Format switch
                    {
                        0 or 1 or 2 => 16, 3 => 32, 4 => 4, 5 => 8, _ => -1
                    }));
                    Pixels(width, height, limits);
                    image = section;
                }
                else
                {
                    Require(section.Format is >= 0 and <= 3);
                    palette = section;
                }
            }
            if (image != null && (bits >= 16 || palette != null)) break;
            if (next == 0) next = length;
            Require(next >= 16 && next <= s.Length - p);
            p += next;
        }
        if (image is not { } img || (bits < 16 && palette == null)) throw new InvalidDataException("Missing GIM image or palette.");
        return new(little, width, height, bits, order == 1, img, palette);
    }

    private static void Color(ReadOnlySpan<byte> data, Span<byte> rgba, int format, bool little, bool palette)
    {
        if (format == 3)
        {
            rgba[0] = data[palette ? 0 : 2];
            rgba[1] = data[1];
            rgba[2] = data[palette ? 2 : 0];
            rgba[3] = data[3];
            return;
        }
        int v = little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);
        if (format == 2)
        {
            rgba[0] = (byte)(((v >> 8) & 15) * 17);
            rgba[1] = (byte)(((v >> 4) & 15) * 17);
            rgba[2] = (byte)((v & 15) * 17);
            rgba[3] = (byte)((v >> 12) * 17);
        }
        else
        {
            rgba[0] = (byte)(((v >> (format == 0 ? 11 : 10)) & 31) * 255 / 31);
            rgba[1] = (byte)(format == 0 ? ((v >> 5) & 63) * 255 / 63 : ((v >> 5) & 31) * 255 / 31);
            rgba[2] = (byte)((v & 31) * 255 / 31);
            rgba[3] = (byte)(format == 0 || (v & 32768) != 0 ? 255 : 0);
        }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var layout = Parse(s, c.Limits);
        int bits = layout.Bits, w = layout.Width, h = layout.Height;
        int tileBytes = bits >= 16 ? 32 : 16, tileHeight = 128 / tileBytes;
        int row = (w * bits + 7) / 8;
        int stride = layout.Tiled ? (row + tileBytes - 1) / tileBytes * tileBytes : (row + 15) & ~15;
        long required = layout.Tiled
            ? (h - 1L) / tileHeight * tileHeight * stride + (row - 1L) / tileBytes * 128 +
              ((h - 1) % tileHeight) * tileBytes + (row - 1) % tileBytes + 1
            : (h - 1L) * stride + row;
        Bounds(layout.Image.Start, required, layout.Image.End);
        byte[] raw = Bytes(s, layout.Image.Start, required, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[]? clut = null;
        if (bits < 16 && layout.Palette is { } pal)
        {
            int size = pal.Format == 3 ? 4 : 2;
            int count = (int)Math.Min(1 << bits, (pal.End - pal.Start) / size);
            byte[] colors = Bytes(s, pal.Start, count * size, c.Limits.MaxMetadataBytes);
            clut = new byte[count * 4];
            for (int i = 0; i < count; i++) Color(colors.AsSpan(i * size), clut.AsSpan(i * 4), pal.Format, layout.Little, true);
        }
        byte[] rgba = new byte[Pixels(w, h, c.Limits)];
        for (int y = 0; y < h; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int column = x * bits / 8;
                int src = layout.Tiled
                    ? y / tileHeight * tileHeight * stride + column / tileBytes * 128 + y % tileHeight * tileBytes + column % tileBytes
                    : y * stride + column;
                Span<byte> pixel = rgba.AsSpan((y * w + x) * 4, 4);
                if (clut == null) Color(raw.AsSpan(src), pixel, layout.Image.Format, layout.Little, false);
                else
                {
                    int index = bits == 4 ? (raw[src] >> (4 * (x & 1))) & 15 : raw[src];
                    clut.AsSpan(index * 4, 4).CopyTo(pixel);
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
