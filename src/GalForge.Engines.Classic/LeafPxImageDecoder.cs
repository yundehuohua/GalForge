// Leaf PX block layouts: GARbro-Mod ArcFormats/Leaf/ImagePX.cs (MIT).
namespace GalForge.Engines.Classic;

public sealed class LeafPxImageDecoder() : ClassicImage("image.leaf.px", "Leaf PX", "Leaf", ".px")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 32 || l.MaxProbeBytes < 32) return false;
        int type = s.ReadUInt16LE(16), bits = s.ReadUInt16LE(18);
        if (type == 0x90)
            return s.Length > 64 && l.MaxProbeBytes >= 52 && Magic(s, "Leaf"u8, 20)
                && s.ReadUInt16LE(48) == 10 && s.ReadUInt16LE(50) is 8 or 32
                && s.ReadInt32LE(4) > 0 && s.ReadInt32LE(32) > 0 && s.ReadInt32LE(36) > 0;
        if (!Extension(name) || s.ReadInt32LE(0) <= 0) return false;
        if (type == 12)
            return bits == 32 && s.ReadInt32LE(4) > 0 && s.ReadUInt16LE(20) > 0 && s.ReadUInt16LE(22) > 0
                && s.ReadUInt16LE(28) > 0 && s.ReadUInt16LE(30) > 0;
        return s.ReadInt32LE(20) > 0 && s.ReadInt32LE(24) > 0
            && (type is 0x40 or 0x44 || (type is 1 or 4 or 7 && bits is 8 or 32));
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int type = U16(data, 16);
        int w = type == 12 ? U16(data, 20) : I32(data, type == 0x90 ? 32 : 20);
        int h = type == 12 ? U16(data, 22) : I32(data, type == 0x90 ? 36 : 24);
        int size = Pixels(w, h, c.Limits);
        int count = type is 1 or 4 or 7 ? 1 : Size(I32(data, type == 0x90 ? 4 : 0), c.Limits.MaxEntryCount);
        int frames = type is 12 or 0x90 ? count : 1;
        Size((long)size * frames, c.Limits.MaxDecodedImageBytes);
        if (type == 0x90)
        {
            int length = U16(data, 50) == 8 ? size / 4 : size;
            Bounds(32, (long)count * (length + 32), data.Length);
        }
        else if (type is 0x40 or 0x44)
            Bounds(32, (long)count * 4, data.Length);
        var images = new List<DecodedImage>();
        for (int frame = 0; frame < frames; frame++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] pixels;
            if (type == 0x90)
            {
                int length = U16(data, 50) == 8 ? size / 4 : size;
                int start = checked(64 + frame * (length + 32));
                Bounds(start, length, data.Length);
                var raw = data.AsSpan(start, length);
                pixels = length == size ? ClassicWave4Helper.BgraToRgba(raw, w, h, w * 4)
                    : ClassicWave4Helper.Gray8ToRgba(raw, w, h, w);
            }
            else
            {
                pixels = new byte[size];
                if (type == 12) Tiles(data, pixels, w, h, count, frame, c);
                else
                {
                    int palette = -1, colors = 0;
                    int start = checked(32 + count * 4);
                    long work = 0;
                    for (int i = 0; i < count; i++)
                    {
                        c.CancellationToken.ThrowIfCancellationRequested();
                        int pos;
                        if (type is 0x40 or 0x44)
                        {
                            int offset = I32(data, 32 + i * 4);
                            Require(offset >= 0, "Negative PX block offset.");
                            pos = checked(start + offset);
                        }
                        else pos = 0;
                        Bounds(pos, 32, data.Length);
                        if (U16(data, pos + 16) == 0)
                        {
                            int paletteColors = I32(data, pos);
                            Require(paletteColors is > 0 and <= 256, "Invalid PX palette size.");
                            colors = paletteColors;
                            palette = pos + 32;
                            Bounds(palette, colors * 4, data.Length);
                        }
                        else Block(data, pos, pixels, w, h, palette, colors, ref work, c);
                    }
                }
            }
            images.Add(new(w, h, pixels) { OffsetX = type == 7 ? I32(data, 8) : 0, OffsetY = type == 7 ? I32(data, 12) : 0 });
        }
        return ValueTask.FromResult(new DecodedImageSet(images));
    }

    private static void Tiles(byte[] data, byte[] pixels, int w, int h, int frames, int frame, OperationContext c)
    {
        int side = I32(data, 4), cols = U16(data, 28), rows = U16(data, 30);
        Require(side is > 0 and <= 253 && cols > 0 && rows > 0);
        int total = Size((long)cols * rows * frames * 2, c.Limits.MaxIndexBytes);
        Bounds(32, total, data.Length);
        int stride = 2 + (side + 2) * (side + 2) * 4;
        for (int i = 0; i < cols * rows; i++)
        {
            if ((i & 4095) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int id = U16(data, 32 + 2 * (frame * cols * rows + i));
            if (id == 0) continue;
            long block = 32L + total + (long)(id - 1) * stride;
            Bounds(block, 2, data.Length);
            int p = (int)block;
            int bw = data[p] - 2, bh = data[p + 1] - 2;
            int x = i % cols * side, y = i / cols * side;
            Require(bw >= 0 && bw <= side && bh >= 0 && bh <= side && x + bw <= w && y + bh <= h);
            if (bh > 0) Bounds(p + 2, (long)(bh - 1) * (bw + 2) * 4 + bw * 4, data.Length);
            for (int line = 0; line < bh; line++)
                Buffer.BlockCopy(data, p + 2 + line * (bw + 2) * 4, pixels, ((y + line) * w + x) * 4, bw * 4);
        }
        ClassicWave4Helper.BgraToRgbaInPlace(pixels);
    }

    private static void Block(byte[] data, int p, byte[] pixels, int w, int h,
        int palette, int colors, ref long work, OperationContext c)
    {
        int bw = I32(data, p), bh = I32(data, p + 4), ox = I32(data, p + 8), oy = I32(data, p + 12);
        int type = U16(data, p + 16), bits = U16(data, p + 18);
        int src = p + 32;
        Require(bw > 0 && bh > 0);
        int length = Pixels(bw, bh, c.Limits);
        work += length;
        Require(work <= c.Limits.MaxDecodedImageBytes * 4);
        void Color(int x, int y, int color, int alpha = -1)
        {
            if ((uint)x >= w || (uint)y >= h) return;
            int d = (y * w + x) * 4;
            int a = data[color + 3];
            if (alpha < 0 && bits == 48 && a == 0)
            {
                pixels.AsSpan(d, 4).Clear();
                return;
            }
            Bgra(data.AsSpan(color), pixels.AsSpan(d), 4);
            pixels[d + 3] = alpha >= 0 ? (byte)alpha : a == 0 ? (byte)255
                : (byte)((a << 1 | data[color + 2] >> 7) - 1);
        }
        if (type is 1 or 7)
        {
            Require(bits is 8 or 32);
            int pixelsCount = length / 4;
            if (type == 7)
            {
                palette = src;
                Bounds(palette, 1024L + pixelsCount, data.Length);
                src += 1024;
            }
            else Bounds(src, (long)pixelsCount * (bits == 32 ? 4 : 1), data.Length);
            for (int i = 0; i < pixelsCount; i++)
            {
                if ((i & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int x = i % bw, y = i / bw;
                if (type == 7) Color(x, y, palette + data[src++] * 4);
                else if (bits == 32) { Color(x, y, src); src += 4; }
                else
                {
                    byte value = data[src++];
                    if (x >= w || y >= h) continue;
                    int dst = (y * w + x) * 4;
                    pixels[dst] = pixels[dst + 1] = pixels[dst + 2] = value;
                    pixels[dst + 3] = 255;
                }
            }
            return;
        }
        Require(type == 4 && bw <= 1024 && bh <= 1024);
        if (bits == 8)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                "Leaf PX sparse block type 4 bits 8 is unsupported: its payload layout is not documented or implemented.");
        if (bits is not (9 or 32 or 48))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported sparse PX block depth.");
        int cursor = 0;
        bool alpha = true;
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(src, 4, data.Length);
            int code = I32(data, src);
            src += 4;
            if (code == -1) break;
            int run;
            if (bits == 9)
            {
                Require(code >= 0, "Invalid PX sparse command.");
                if ((code & 0x180000) != 0) alpha = !alpha;
                cursor = checked(cursor + (code & 511) * 1024 + (code >> 21));
                run = (code >> 9) & 1023;
                Bounds(cursor, run, 1024L * bh);
                Bounds(src, checked(run * (alpha ? 2 : 1)), data.Length);
                if (run > 0) Require(palette >= 0 && colors > 0, "PX sparse palette block has no preceding palette.");
            }
            else
            {
                if ((uint)code > 0xFFFFFF) continue;
                cursor = checked(cursor + code / 4);
                Bounds(src, 8, data.Length);
                run = I32(data, src + 4);
                src += 8;
                Require(run >= 0, "Negative PX sparse run length.");
                Bounds(cursor, run, 1024L * bh);
                Bounds(src, (long)run * (bits / 8), data.Length);
            }
            for (int j = 0; j < run; j++, cursor++)
            {
                int x = checked(ox + cursor % 1024), y = checked(oy + cursor / 1024);
                if (bits == 9)
                {
                    int a = alpha ? (byte)(data[src++] * 2 - 1) : 255;
                    int idx = data[src++];
                    Require(palette >= 0 && idx < colors);
                    if (cursor % 1024 < bw) Color(x, y, palette + idx * 4, a);
                }
                else
                {
                    if (cursor % 1024 < bw) Color(x, y, src);
                    src += bits / 8;
                }
            }
        }
    }
}
