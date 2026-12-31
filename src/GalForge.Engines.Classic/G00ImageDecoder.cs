namespace GalForge.Engines.Classic;

public sealed class G00ImageDecoder() : ClassicImage("image.g00", "G00", "SiglusEngine", ".g00", ".g01", ".chg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < 14 || s.Length < 14)
            return false;
        int type = s.ReadUInt8(0);
        if (type > 2 || s.ReadUInt16LE(1) == 0 || s.ReadUInt16LE(3) == 0)
            return false;
        long header = type == 2 ? 9L + 24L * s.ReadUInt32LE(5) : 5L;
        if (header + 8 >= s.Length || header + 8 > limits.MaxProbeBytes)
            return false;
        return s.ReadUInt32LE(header) == s.Length - header && s.ReadUInt32LE(header + 4) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int type = s.ReadUInt8(0), w = s.ReadUInt16LE(1), h = s.ReadUInt16LE(3);
        int size = Pixels(w, h, c.Limits);
        int regions = type == 2 ? Size(s.ReadUInt32LE(5), c.Limits.MaxEntryCount) : 0;
        long pos = type == 2 ? 9L + Size(regions * 24L, c.Limits.MaxIndexBytes) : 5L;
        Bounds(pos, 8, s.Length);
        Require(s.ReadUInt32LE(pos) == s.Length - pos, "Invalid G00 chunk size.");
        long length = s.ReadUInt32LE(pos + 4);
        long pixelCount = (long)w * h;
        if (type == 0)
        {
            Require(length == pixelCount * 3 || length == size, "Invalid G00 type-0 unpacked length.");
            length = pixelCount * 3;
        }
        else if (type == 1)
        {
            Require(length >= pixelCount + 6 && length <= pixelCount + 1026, "Invalid G00 type-1 unpacked length.");
        }

        long packedLength = s.Length - pos - 8;
        int packedSize = Size(packedLength, c.Limits.MaxMemoryCacheBytes);
        long maxUnpacked = type == 1 ? (long)size + 1026 : c.Limits.MaxDecodedImageBytes;
        int unpackedSize = Size(length, maxUnpacked);
        Size(checked((long)packedSize + unpackedSize), c.Limits.MaxMemoryCacheBytes);

        var packed = Bytes(s, pos + 8, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var data = Expand(packed, unpackedSize, type == 0 ? 3 : 1, c.CancellationToken);
        if (type == 2) return ValueTask.FromResult(Cuts(s, data, regions, w, h, c));
        var pixels = new byte[size];
        int palette = type == 1 ? U16(data, 0) : 0;
        if (type == 1) Require(palette is > 0 and <= 256 && unpackedSize == 2 + palette * 4 + (int)pixelCount);
        for (int i = 0; i < (int)pixelCount; i++)
        {
            if ((i & 0x3FFF) == 0 && i > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            if (type == 0) Bgra(data.AsSpan(i * 3, 3), pixels.AsSpan(4 * i, 4), 3);
            else
            {
                int color = data[2 + palette * 4 + i];
                Require(color < palette, "G00 palette index out of range.");
                Bgra(data.AsSpan(2 + color * 4, 4), pixels.AsSpan(4 * i, 4), 4);
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new(w, h, pixels)]));
    }

    private static byte[] Expand(byte[] input, int size, int unit, CancellationToken ct)
    {
        Require(size >= 0 && unit is 1 or 3);
        var data = new byte[size];
        int p = 0, q = 0, iter = 0;
        while (q < size)
        {
            if ((++iter & 0x3FF) == 0)
                ct.ThrowIfCancellationRequested();
            Require(p < input.Length, "Truncated G00 control stream.");
            int flags = input[p++];
            for (int bit = 1; bit <= 128 && q < size; bit <<= 1)
            {
                if ((flags & bit) != 0)
                {
                    Bounds(p, unit, input.Length);
                    Require(unit <= size - q, "G00 literal overflows output buffer.");
                    input.AsSpan(p, unit).CopyTo(data.AsSpan(q, unit));
                    q += unit;
                    p += unit;
                    continue;
                }
                Bounds(p, 2, input.Length);
                int word = U16(input, p);
                p += 2;
                int back = (word >> 4) * unit, run = ((word & 15) + (unit == 3 ? 1 : 2)) * unit;
                Require(back > 0 && back <= q && run <= size - q, "Invalid G00 back-reference.");
                while (run-- > 0) { data[q] = data[q - back]; q++; }
            }
        }
        Require(q == size, "Truncated G00 output stream.");
        return data;
    }

    private static DecodedImageSet Cuts(IBinarySource s, byte[] data, int count, int w, int h, OperationContext c)
    {
        Bounds(0, 4, data.Length);
        Require(I32(data, 0) == count, "G00 cut count mismatch.");
        Bounds(4, 8L * count, data.Length);
        var images = new List<DecodedImage>();
        long used = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = I32(data, 4 + 8 * i), length = I32(data, 8 + 8 * i);
            if (length == 0) continue;
            Require(pos >= 4 + 8L * count && length >= 116, "Invalid G00 cut entry.");
            Bounds(pos, length, data.Length);
            var cut = data.AsSpan(pos, length);
            int chips = Size(U16(cut, 2), c.Limits.MaxEntryCount);
            long record = 9L + i * 24L;
            Bounds(record, 16, s.Length);
            int x = s.ReadInt32LE(record), y = s.ReadInt32LE(record + 4);
            int cw = I32(cut, 28), ch = I32(cut, 32);
            if (cw == 0) cw = checked(s.ReadInt32LE(record + 8) - x + 1);
            if (ch == 0) ch = checked(s.ReadInt32LE(record + 12) - y + 1);
            var pixels = new byte[Pixels(cw, ch, c.Limits, used)];
            used += pixels.Length;
            int p = 116;
            for (int j = 0; j < chips; j++)
            {
                if ((j & 0x3F) == 0 && j > 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                Bounds(p, 92, length);
                int dx = U16(cut, p), dy = U16(cut, p + 2);
                int width = U16(cut, p + 6), height = U16(cut, p + 8);
                Require(width > 0 && height > 0 && (long)dx + width <= cw && (long)dy + height <= ch, "G00 chip out of bounds.");
                p = checked(p + 92);
                long chipBytes = checked((long)width * height * 4);
                Bounds(p, chipBytes, length);
                for (int row = 0; row < height; row++)
                {
                    if ((row & 0x3F) == 0 && row > 0)
                        c.CancellationToken.ThrowIfCancellationRequested();
                    for (int col = 0; col < width; col++, p += 4)
                        Bgra(cut.Slice(p, 4), pixels.AsSpan(((dy + row) * cw + dx + col) * 4, 4), 4);
                }
            }
            images.Add(new(cw, ch, pixels)
            {
                OffsetX = x, OffsetY = y, CanvasWidth = w, CanvasHeight = h, Name = $"cut-{i}"
            });
        }
        Require(images.Count > 0, "G00 cut table contained no images.");
        return new(images) { CanvasWidth = w, CanvasHeight = h };
    }
}
