namespace GalForge.Engines.Classic;

public sealed class G00ImageDecoder() : ClassicImage("image.g00", "G00", "SiglusEngine", ".g00")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 14 || s.ReadUInt8(0) > 2 || s.ReadUInt16LE(1) == 0 || s.ReadUInt16LE(3) == 0)
            return false;
        long header = s.ReadUInt8(0) == 2 ? 9 + 24L * s.ReadUInt32LE(5) : 5;
        return header + 8 < s.Length && s.ReadUInt32LE(header) == s.Length - header && s.ReadUInt32LE(header + 4) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int type = s.ReadUInt8(0), w = s.ReadUInt16LE(1), h = s.ReadUInt16LE(3);
        int size = Pixels(w, h, c.Limits);
        int regions = type == 2 ? Size(s.ReadUInt32LE(5), c.Limits.MaxEntryCount) : 0;
        long pos = type == 2 ? 9L + Size(regions * 24L, c.Limits.MaxIndexBytes) : 5;
        long length = s.ReadUInt32LE(pos + 4);
        if (type == 0)
        {
            Require(length == w * h * 3 || length == size);
            length = w * h * 3;
        }
        if (type == 1) Require(length >= w * h + 6 && length <= w * h + 1026);
        var packed = Bytes(s, pos + 8, s.Length - pos - 8, c.Limits.MaxMemoryCacheBytes);
        var data = Expand(packed, Size(length, type == 1 ? (long)size + 1026 : c.Limits.MaxDecodedImageBytes), type == 0 ? 3 : 1);
        if (type == 2) return ValueTask.FromResult(Cuts(s, data, regions, w, h, c));
        var pixels = new byte[size];
        int palette = type == 1 ? U16(data, 0) : 0;
        if (type == 1) Require(palette is > 0 and <= 256 && length == 2 + palette * 4 + w * h);
        for (int i = 0; i < w * h; i++)
        {
            if (type == 0) Bgra(data.AsSpan(i * 3), pixels.AsSpan(4 * i), 3);
            else
            {
                int color = data[2 + palette * 4 + i];
                Require(color < palette);
                Bgra(data.AsSpan(2 + color * 4), pixels.AsSpan(4 * i), 4);
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new(w, h, pixels)]));
    }

    private static byte[] Expand(byte[] input, int size, int unit)
    {
        var data = new byte[size];
        int p = 0, q = 0;
        while (q < size)
        {
            int flags = input[p++];
            for (int bit = 1; bit <= 128 && q < size; bit <<= 1)
            {
                if ((flags & bit) != 0)
                {
                    input.AsSpan(p, unit).CopyTo(data.AsSpan(q));
                    q += unit;
                    p += unit;
                    continue;
                }
                int word = U16(input, p);
                p += 2;
                int back = (word >> 4) * unit, run = ((word & 15) + (unit == 3 ? 1 : 2)) * unit;
                Require(back > 0 && back <= q && run <= size - q);
                while (run-- > 0) { data[q] = data[q - back]; q++; }
            }
        }
        return data;
    }

    private static DecodedImageSet Cuts(IBinarySource s, byte[] data, int count, int w, int h, OperationContext c)
    {
        Require(I32(data, 0) == count);
        Bounds(4, 8L * count, data.Length);
        var images = new List<DecodedImage>();
        long used = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = I32(data, 4 + 8 * i), length = I32(data, 8 + 8 * i);
            if (length == 0) continue;
            Require(pos >= 4 + 8L * count);
            var cut = data.AsSpan(pos, length);
            int chips = Size(U16(cut, 2), c.Limits.MaxEntryCount);
            long record = 9L + i * 24L;
            int x = s.ReadInt32LE(record), y = s.ReadInt32LE(record + 4);
            int cw = I32(cut, 28), ch = I32(cut, 32);
            if (cw == 0) cw = checked(s.ReadInt32LE(record + 8) - x + 1);
            if (ch == 0) ch = checked(s.ReadInt32LE(record + 12) - y + 1);
            var pixels = new byte[Pixels(cw, ch, c.Limits, used)];
            used += pixels.Length;
            int p = 116;
            Bounds(0, p, length);
            for (int j = 0; j < chips; j++)
            {
                int dx = U16(cut, p), dy = U16(cut, p + 2);
                int width = U16(cut, p + 6), height = U16(cut, p + 8);
                Require(width > 0 && height > 0 && dx + width <= cw && dy + height <= ch);
                p = checked(p + 92);
                Bounds(p, width * (long)height * 4, length);
                for (int row = 0; row < height; row++)
                for (int col = 0; col < width; col++, p += 4)
                    Bgra(cut[p..], pixels.AsSpan(((dy + row) * cw + dx + col) * 4), 4);
            }
            images.Add(new(cw, ch, pixels)
            {
                OffsetX = x, OffsetY = y, CanvasWidth = w, CanvasHeight = h, Name = $"cut-{i}"
            });
        }
        Require(images.Count > 0);
        return new(images) { CanvasWidth = w, CanvasHeight = h };
    }
}
