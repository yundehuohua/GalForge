namespace GalForge.Engines.Classic;

public sealed class Hg3ImageDecoder() : ClassicImage("image.catsystem2.hg3", "HG-3", "CatSystem2", ".hg3")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Magic(s, "HG-3"u8) && s.ReadUInt32LE(4) == 12;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var images = new List<DecodedImage>();
        long used = 0;
        int tags = 0;
        for (long frame = 12; ; )
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(images.Count + 1L, c.Limits.MaxEntryCount);
            uint next = s.ReadUInt32LE(frame), id = s.ReadUInt32LE(frame + 4);
            long end = next == 0 ? s.Length : checked(frame + next);
            Bounds(frame, 8, end);
            Require(end <= s.Length);
            long tag = frame + 8, info = tag + 16;
            Require(Magic(s, "stdinfo\0"u8, tag) && s.ReadUInt32LE(tag + 12) >= 28);
            int w = s.ReadInt32LE(info), h = s.ReadInt32LE(info + 4), depth = s.ReadInt32LE(info + 8);
            int cw = s.ReadInt32LE(info + 20), ch = s.ReadInt32LE(info + 24);
            Require(depth is 24 or 32);
            Pixels(cw, ch, c.Limits);
            var pixels = new byte[Pixels(w, h, c.Limits, used)];
            used += pixels.Length;
            int lines = 0;
            while (true)
            {
                Size(++tags, c.Limits.MaxEntryCount);
                uint step = s.ReadUInt32LE(tag + 8), size = s.ReadUInt32LE(tag + 12);
                Bounds(tag, 16L + size, end);
                if (Magic(s, "img"u8, tag) && s.ReadUInt8(tag + 3) is >= 48 and <= 57)
                {
                    using var payload = s.Slice(tag + 16, size);
                    int start = payload.ReadInt32LE(0), count = payload.ReadInt32LE(4);
                    Require(start == lines && count > 0 && count <= h - lines);
                    Slice(payload, pixels, w, h, depth / 8, lines, count, c.Limits);
                    lines += count;
                }
                if (step == 0) break;
                Require(step >= 16L + size);
                tag = checked(tag + step);
            }
            if (lines == 0) throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "HG-3 frame has no standard image slices.");
            Require(lines == h);
            images.Add(new(w, h, pixels)
            {
                Name = id.ToString(), OffsetX = s.ReadInt32LE(info + 12), OffsetY = s.ReadInt32LE(info + 16),
                CanvasWidth = cw, CanvasHeight = ch
            });
            if (next == 0) break;
            frame = end;
        }
        return ValueTask.FromResult(new DecodedImageSet(images)
        {
            CanvasWidth = images.Max(i => i.CanvasWidth), CanvasHeight = images.Max(i => i.CanvasHeight)
        });
    }

    private static void Slice(IBinarySource s, byte[] pixels, int w, int h, int channels, int start, int rows, ResourceLimits limits)
    {
        int stride = checked((w * channels + 3) & ~3), size = checked(stride * rows);
        long packed = s.ReadUInt32LE(8), commands = s.ReadUInt32LE(16);
        var literals = Inflate(Bytes(s, 24, packed, limits.MaxMemoryCacheBytes), s.ReadUInt32LE(12), size);
        var control = Inflate(Bytes(s, 24 + packed, commands, limits.MaxMemoryCacheBytes), s.ReadUInt32LE(20),
            Math.Min(limits.MaxMemoryCacheBytes, size + 16L));
        var bits = new BitInput(control, control.Length * 8L);
        bool copy = bits.Take(1) != 0;
        Require(bits.Gamma(true) == size);
        var planes = new byte[size];
        int p = 0, q = 0;
        while (q < size)
        {
            int run = bits.Gamma(true);
            Bounds(q, run, size);
            if (copy)
            {
                literals.AsSpan(p, run).CopyTo(planes.AsSpan(q));
                p += run;
            }
            q += run;
            copy = !copy;
        }
        Require(p == literals.Length);
        var raw = new byte[size];
        for (int i = 0; i < size; i++)
        {
            int v = 0;
            for (int k = 0; k < 4; k++)
                v = (v << 2) | ((planes[k * (size / 4) + i / 4] >> (2 * (i % 4))) & 3);
            int delta = (v >> 1) ^ -(v & 1);
            int previous = i >= stride ? raw[i - stride] : i >= channels ? raw[i - channels] : 0;
            raw[i] = (byte)(delta + previous);
        }
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < w; x++)
            Bgra(raw.AsSpan(y * stride + x * channels), pixels.AsSpan(((h - start - y - 1) * w + x) * 4), channels);
    }
}
