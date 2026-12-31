namespace GalForge.Engines.Classic;

internal sealed class ArtdinkImage(string tag)
    : ClassicImage("image.artdink." + tag.ToLowerInvariant(), "Artdink " + tag, "Artdink", "." + tag.ToLowerInvariant())
{
    private readonly record struct Strip(int Width, int Height, int Bits, long Data, long Palette = -1)
    {
        internal int RowBytes => checked((Width * Bits + 7) / 8);
    }

    private sealed record Layout(int Width, int Height, IReadOnlyList<Strip> Strips);

    public override FormatProbeHints ProbeHints =>
        tag == "TEX" ? FormatProbeHints.FromMagic("TEX "u8) : FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 28 || l.MaxProbeBytes < 28) return false;
        if (tag == "TEX" ? !Magic(s, "TEX "u8) : !Extension(name)) return false;
        return Parse(s, l).Strips.Count > 0;
    }

    private Layout Parse(IBinarySource s, ResourceLimits limits)
    {
        var layout = tag switch
        {
            "FAC" => ReadFac(s, limits),
            "TXF" => ReadTxf(s, limits),
            "TEX" => ReadTex(s, limits),
            "AGI" => ReadAgi(s, limits),
            "TAG" => ReadTag(s, limits),
            _ => throw new InvalidDataException()
        };
        Pixels(layout.Width, layout.Height, limits);
        foreach (var part in layout.Strips)
        {
            Require(part.Width > 0 && part.Height > 0);
            Bounds(part.Data, (long)part.RowBytes * part.Height, s.Length);
            if (part.Bits <= 8) Bounds(part.Palette, 4L << part.Bits, s.Length);
        }
        return layout;
    }

    private static Layout ReadFac(IBinarySource s, ResourceLimits l)
    {
        ReadOnlySpan<byte> mark = [0,0,0,0, 1,0,0,0, 0,0,0,0, 16,0,16,0];
        int length = Size(Math.Min(s.Length, Math.Min(l.MaxProbeBytes, 1024 * 1024)), l.MaxMetadataBytes);
        Require(length >= 80);
        byte[] prefix = s.ReadBytesAt(0, length);
        int at = prefix.AsSpan(64).IndexOf(mark);
        Require(at >= 0);
        int w = U16(prefix, at + 56), h = U16(prefix, at + 58);
        long pos = at + 80;
        return new(w, h, [new(w, h, 8, pos, pos + (long)w * h)]);
    }

    private static Layout ReadTxf(IBinarySource s, ResourceLimits l)
    {
        Require(l.MaxProbeBytes >= 64 && s.Length >= 1024 + 64);
        long glyph = s.ReadUInt32LE(48);
        Bounds(glyph, 32, s.Length);
        Require(s.ReadUInt16LE(glyph + 4) > 0 && s.ReadUInt8(glyph + 14) is 0x13 or 0x1b);
        long pos = glyph + s.ReadInt32LE(glyph + 8);
        int w = s.ReadUInt16LE(glyph + 24), h = s.ReadUInt16LE(glyph + 26);
        Bounds(pos, (long)w * h, s.Length - 1024);
        return new(w, h, [new(w, h, 8, pos, s.Length - 1024)]);
    }

    private static Layout ReadAgi(IBinarySource s, ResourceLimits l)
    {
        int count = s.ReadUInt16LE(4);
        bool indexed = s.ReadUInt16LE(6) != 0;
        Require(count > 0 && count <= l.MaxEntryCount);
        long table = 8 + 20L * count;
        Bounds(0, table + (indexed ? 20 : 0), Math.Min(s.Length, l.MaxIndexBytes));
        int w = s.ReadUInt16LE(24), h = s.ReadUInt16LE(26);
        int bits = (indexed, s.ReadUInt8(14) & 7) switch
        {
            (true, 3) => 8, (true, 4) => 4, (false, 1) => 24, (false, 2) => 16,
            _ => throw new InvalidDataException("Unknown AGI mode.")
        };
        long data = s.ReadUInt32LE(8), palette = indexed ? s.ReadUInt32LE(table) : -1L;
        Require(data >= table && (!indexed || palette >= table));
        return new(w, h, [new(w, h, bits, data, palette)]);
    }

    private static Layout ReadTex(IBinarySource s, ResourceLimits l)
    {
        int count = s.ReadUInt16LE(36);
        bool clut = s.ReadUInt16LE(38) != 0;
        Require(count is > 0 and <= 4096 && count <= l.MaxEntryCount);
        long tableEnd = 40 + 20L * count;
        Bounds(0, tableEnd + (clut ? 4 : 0), Math.Min(s.Length, Math.Min(l.MaxIndexBytes, l.MaxProbeBytes)));
        long start = s.ReadUInt32LE(32);
        long palette = clut ? start + s.ReadUInt32LE(tableEnd) : -1;
        var strips = new List<Strip>(count);
        for (int i = 0; i < count; i++)
        {
            int p = 40 + 20 * i;
            int w = s.ReadUInt16LE(p + 16), h = s.ReadUInt16LE(p + 18);
            if (w == 0 || h == 0) continue;
            int bits = s.ReadUInt8(p + 6) switch
            {
                0 => 32, 1 => 24, 2 => 16, 0x13 => 8, 0x14 => 4,
                _ => throw new InvalidDataException("Unsupported TEX pixel mode.")
            };
            long data = start + s.ReadUInt32LE(p);
            Require(data >= tableEnd && (bits > 8 || palette >= tableEnd));
            strips.Add(new(w, h, bits, data, palette));
        }
        return new(s.ReadInt32LE(20), s.ReadInt32LE(24), strips);
    }

    private readonly record struct Transfer(long Address, int Length, int Width, int Height);

    private static Layout ReadTag(IBinarySource s, ResourceLimits l)
    {
        long p = s.ReadUInt32LE(4), used = 8;
        int w = 0, h = 0, width = 0, height = 0;
        var stack = new Stack<long>();
        var seen = new HashSet<long>();
        var strips = new List<Strip>();
        Transfer? palette = null;
        // Follow transfer records iteratively. Cyclic pointers cannot grow the call stack.
        while (true)
        {
            if (p == s.Length && stack.Count == 0) break;
            Bounds(p, 16, s.Length);
            Require(seen.Add(p), "Cycle in TAG transfer list.");
            Size(used += 16, Math.Min(l.MaxProbeBytes, l.MaxIndexBytes));
            uint word = s.ReadUInt32LE(p), address = s.ReadUInt32LE(p + 4);
            int length = (int)(word & 65535) * 16;
            long next = p + length + 16;
            switch ((word >> 28) & 7)
            {
                case 1:
                    Bounds(p + 16, length, s.Length);
                    if (length != 0)
                    {
                        int n = s.ReadUInt16LE(p + 16);
                        Require(16L + n * 16L <= length);
                        Size(used += length, Math.Min(l.MaxProbeBytes, l.MaxIndexBytes));
                        for (long r = p + 32; n-- > 0; r += 16)
                        {
                            if (s.ReadUInt32LE(r + 12) != 0x52) continue;
                            w = s.ReadInt32LE(r + 4);
                            h = s.ReadInt32LE(r + 8);
                        }
                    }
                    p = next;
                    break;
                case 2: p = address; break;
                case 5: stack.Push(next); p = address; break;
                case 3:
                case 4:
                    Require(w > 0 && h > 0);
                    Bounds(address, length, s.Length);
                    if (palette is not { } pal) palette = new(address, length, w, h);
                    else
                    {
                        long colors = (long)pal.Width * pal.Height;
                        Require(colors is 16 or 256 && pal.Length == 4 * colors);
                        var strip = new Strip(w, h, colors == 16 ? 4 : 8, address, pal.Address);
                        long bytes = (long)strip.RowBytes * h;
                        Require(length >= bytes && length - bytes < 16);
                        Size(strips.Count + 1L, l.MaxEntryCount);
                        strips.Add(strip);
                        width = Math.Max(w, width);
                        height = checked(height + h);
                        palette = null;
                    }
                    w = h = 0;
                    p += 16;
                    break;
                default:
                    if (!stack.TryPop(out p))
                    {
                        Require(palette == null);
                        return new(width, height, strips);
                    }
                    break;
            }
        }
        Require(palette == null);
        return new(width, height, strips);
    }

    private static byte Alpha(byte value) => (byte)Math.Clamp(value * 2 - 1, 0, 255);
    private static byte Expand5(int value) => (byte)(((value & 31) << 3) | ((value & 31) >> 2));

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var layout = Parse(s, c.Limits);
        byte[] rgba = new byte[Pixels(layout.Width, layout.Height, c.Limits)];
        int y = 0;
        foreach (var part in layout.Strips)
        {
            if (y == layout.Height) break;
            byte[]? palette = part.Bits > 8 ? null : Bytes(s, part.Palette, 4 << part.Bits, c.Limits.MaxMetadataBytes);
            var row = new byte[Size(part.RowBytes, c.Limits.MaxMemoryCacheBytes)];
            for (int line = 0; line < part.Height && y < layout.Height; line++, y++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                s.ReadExactlyAt(part.Data + (long)line * row.Length, row);
                for (int x = 0, d = y * layout.Width * 4; x < Math.Min(part.Width, layout.Width); x++, d += 4)
                {
                    if (palette != null)
                    {
                        int k = part.Bits == 4 ? (row[x / 2] >> (4 * (x & 1))) & 15 : row[x];
                        if (part.Bits == 8) k = (k & ~24) | ((k & 8) << 1) | ((k & 16) >> 1);
                        palette.AsSpan(4 * k, 3).CopyTo(rgba.AsSpan(d));
                        rgba[d + 3] = Alpha(palette[4 * k + 3]);
                    }
                    else if (part.Bits == 16)
                    {
                        int value = U16(row, x * 2);
                        rgba[d] = Expand5(value);
                        rgba[d + 1] = Expand5(value >> 5);
                        rgba[d + 2] = Expand5(value >> 10);
                        rgba[d + 3] = 255;
                    }
                    else
                    {
                        int p = x * (part.Bits / 8);
                        row.AsSpan(p, 3).CopyTo(rgba.AsSpan(d));
                        rgba[d + 3] = part.Bits == 32 ? Alpha(row[p + 3]) : (byte)255;
                    }
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(layout.Width, layout.Height, rgba)]));
    }
}
