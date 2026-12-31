// Format references: GARbro-Mod ArcFormats/ShiinaRio/ImageCHD, ImageMI4 and Liar/ImageLIM (MIT).
namespace GalForge.Engines.Classic;

public sealed class ShiinaRioChdImageDecoder() : ClassicImage("image.shiinario.chd", "Forest CHD", "ShiinaRio", ".chd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CHD\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 12 && s.Length >= 16 && Magic(s, "CHD\0"u8)
        && s.ReadInt32LE(4) is > 0 and <= 0xFFFFF && s.ReadInt32LE(4) <= l.MaxEntryCount
        && 12L + 4L * s.ReadInt32LE(4) < s.Length;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int count = I32(data, 4);
        var images = new List<DecodedImage>();
        long used = 0;
        for (int i = 0; i < count; i++)
        {
            int p = I32(data, 12 + i * 4);
            if (p == 0) continue;
            Require(p >= 12 + count * 4);
            Bounds(p, 16, data.Length);
            int w = I32(data, p), h = I32(data, p + 4);
            byte[] rgba = new byte[Pixels(w, h, c.Limits, used)];
            used += rgba.Length;
            Bounds(p + 16, h * 4L, data.Length);
            for (int y = 0; y < h; y++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int src = I32(data, p + 16 + y * 4);
                int Run(int marker)
                {
                    int n = data[src++];
                    if (n != marker) return n;
                    src += 2;
                    return U16(data, src - 2);
                }
                int dst = y * w * 4;
                for (int x = 0; x < w;)
                {
                    int skip = Run(255);
                    Require(skip <= w - x);
                    x += skip;
                    if (x == w) break;
                    int n = Run(0);
                    Require(n > 0 && n <= w - x);
                    for (int k = 0; k < n; k++)
                    {
                        int d = dst + (x++ * 4);
                        rgba[d] = rgba[d + 1] = rgba[d + 2] = (byte)(data[src++] + 0x57);
                    }
                }
                for (int d = dst + 3; d < dst + w * 4; d += 4) rgba[d] = 255;
            }
            images.Add(new(w, h, rgba) { OffsetX = I32(data, p + 8), OffsetY = I32(data, p + 12) });
        }
        Require(images.Count > 0);
        return ValueTask.FromResult(new DecodedImageSet(images));
    }
}

public sealed class ShiinaRioMi4ImageDecoder() : ClassicImage("image.shiinario.mi4", "ShiinaRio MAI4", "ShiinaRio", ".mi4")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MAI4"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 16 && s.Length > 16 && Magic(s, "MAI4"u8) && s.ReadInt32LE(8) > 0 && s.ReadInt32LE(12) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadInt32LE(8), h = s.ReadInt32LE(12);
        byte[] rgba = new byte[Pixels(w, h, c.Limits)];
        byte[] packed = Bytes(s, 16, s.Length - 16, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        try { Expand(packed, rgba, w, true, c.CancellationToken); }
        catch (InvalidDataException) { Expand(packed, rgba, w, false, c.CancellationToken); }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void Expand(byte[] data, byte[] pixels, int width, bool v2, CancellationToken ct)
    {
        // Little-endian control words are consumed MSB first. Literal triples
        // share the input cursor, so the next word is fetched at the boundary.
        int pos = 0, left = 0, b = 0, g = 0, r = 0;
        uint word = 0;
        void Refill()
        {
            left = Math.Min(4, data.Length - pos) * 8;
            for (int i = 0; i < left; i += 8) word = (word >> 8) | ((uint)data[pos++] << 24);
        }
        int Read(int n)
        {
            int v = 0;
            while (n-- > 0)
            {
                Require(left > 0, "Truncated MI4 control stream.");
                v = (v << 1) | (int)(word >> 31);
                word <<= 1;
                if (--left == 0) Refill();
            }
            return v;
        }
        Refill();
        for (int d = 0; d < pixels.Length; d += 4)
        {
            if ((d & 65535) == 0) ct.ThrowIfCancellationRequested();
            void Above(int dx)
            {
                int src = d - (width - dx) * 4;
                Require(src >= 0 && src < d);
                r = pixels[src]; g = pixels[src + 1]; b = pixels[src + 2];
            }
            if (Read(1) == 0)
            {
                int n = 1;
                while (n < 5 && Read(1) == 0) n++;
                if (n == 1)
                {
                    Bounds(pos, 3, data.Length);
                    b = data[pos++]; g = data[pos++]; r = data[pos++];
                }
                else
                {
                    int first = Read(n), mid = (1 << (n - 1)) - 1;
                    bool special = first == (1 << n) - 1;
                    if (special && n == 2) Above(0);
                    else if (special && !v2 && n is 3 or 4) Above(n == 3 ? 1 : -1);
                    else
                    {
                        if (special && v2 && n == 3) { Above(0); first = Read(n); }
                        int second = Read(n);
                        if (v2 && n == 2 && second == 3) Above(Read(1) == 1 ? -1 : 1);
                        else { b += first - mid; g += second - mid; r += Read(n) - mid; }
                    }
                }
            }
            pixels[d] = (byte)r; pixels[d + 1] = (byte)g; pixels[d + 2] = (byte)b; pixels[d + 3] = 255;
        }
    }
}

public sealed class LiarLimImageDecoder() : ClassicImage("image.liar.lim", "Liar-soft LIM", "Liar-soft", ".lim")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 16 && s.Length > 16 && Magic(s, "LM"u8) && (s.ReadUInt16LE(2) & 15) is 2 or 3
        && s.ReadInt32LE(8) > 0 && s.ReadInt32LE(12) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadInt32LE(8), h = s.ReadInt32LE(12), flags = s.ReadUInt16LE(2);
        int count = Pixels(w, h, c.Limits) / 4;
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[count * 4];
        int pos = 16;
        if (U16(data, 4) == 16)
        {
            byte[] rgb;
            if ((flags & 16) == 0) rgb = new byte[count * 2];
            else if ((flags & 0xE0) != 0) rgb = Plane(data, ref pos, count, 2, c.CancellationToken);
            else { rgb = data.AsSpan(pos, count * 2).ToArray(); pos += count * 2; }
            byte[]? alpha = (flags & 0x100) == 0 ? null : (flags & 0xE00) != 0
                ? Plane(data, ref pos, count, 1, c.CancellationToken) : data.AsSpan(pos, count).ToArray();
            for (int i = 0; i < count; i++)
            {
                int v = U16(rgb, i * 2);
                rgba[i * 4] = (byte)((v >> 11) * 255 / 31);
                rgba[i * 4 + 1] = (byte)(((v >> 5) & 63) * 255 / 63);
                rgba[i * 4 + 2] = (byte)((v & 31) * 255 / 31);
                rgba[i * 4 + 3] = alpha is null ? (byte)255 : (byte)~alpha[i];
            }
        }
        else
        {
            foreach (int channel in new[] { 3, 0, 1, 2 })
            {
                byte[] plane = Plane(data, ref pos, count, 1, c.CancellationToken);
                for (int i = 0; i < count; i++) rgba[4 * i + channel] = channel == 3 ? (byte)~plane[i] : plane[i];
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] Plane(byte[] data, ref int pos, int count, int unit, CancellationToken ct)
    {
        Bounds(pos, 12, data.Length);
        int packed = I32(data, pos + 4), colors = U16(data, pos + 8);
        Require(colors > 0 && I32(data, pos) == count * unit);
        int table = pos + 12, start = checked(table + colors * unit);
        Bounds(start, packed, data.Length);
        pos = start + packed;
        long bit = 0;
        int Read(int n)
        {
            Require(bit + n <= packed * 8L);
            int value = 0;
            while (n-- > 0)
            {
                value = (value << 1) | ((data[start + (int)(bit >> 3)] >> (7 - (int)(bit & 7))) & 1);
                bit++;
            }
            return value;
        }
        int card = unit == 2 && colors > 4096 ? 4 : 3;
        byte[] output = new byte[count * unit];
        for (int i = 0; i < count;)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            int n = Read(card), run = 1;
            if (n == 0) { run = Read(4) + 2; n = Read(card); }
            Require(n != 0 && run <= count - i);
            int bits = n - 1;
            if (n == (1 << card) - 1)
                while (Read(1) != 0) Require(++bits < (card == 3 ? 12 : 16));
            int idx = bits == 0 ? Read(1) : (1 << bits) | Read(bits);
            Require(idx < colors);
            for (int j = 0; j < run; j++, i++)
            {
                output[i * unit] = data[table + idx * unit];
                if (unit == 2) output[i * unit + 1] = data[table + idx * unit + 1];
            }
        }
        return output;
    }
}
