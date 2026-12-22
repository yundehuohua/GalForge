namespace GalForge.Engines.Classic;

public sealed class WipImageDecoder() : ClassicImage("image.advhd.wip", "WIP", "AdvHD / WillPlus", ".wip", ".msk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Magic(s, "WIPF"u8) && s.ReadUInt16LE(4) > 0 && s.ReadUInt16LE(6) is 8 or 24;

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var images = Frames(s, c);
        if (s.ReadUInt16LE(6) == 24 && !name.EndsWith(".msk", StringComparison.OrdinalIgnoreCase))
        {
            string sibling = Path.ChangeExtension(Path.GetFileName(name), ".msk");
            bool merged = false;
            if (c.CompanionResolver != null)
            {
                var result = await c.CompanionResolver.TryOpenCompanionAsync(sibling, c).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    using var mask = result.Value;
                    Require(Matches(sibling, mask, c.Limits) && mask.ReadUInt16LE(6) == 8);
                    using var masks = new DecodedImageSet(Frames(mask, c));
                    Require(masks.Images.Count == images.Count);
                    for (int i = 0; i < images.Count; i++)
                    {
                        var a = masks.Images[i];
                        Require(a.Width == images[i].Width && a.Height == images[i].Height);
                        for (int j = 0; j < a.Pixels.Length; j += 4)
                            images[i].Pixels[j + 3] = (byte)((a.Pixels[j] + a.Pixels[j + 1] + a.Pixels[j + 2]) / 3);
                    }
                    merged = true;
                }
            }
            if (!merged) c.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.MissingCompanion,
                $"Missing {sibling}. Using opaque alpha.", name));
        }
        return new(images);
    }

    private static List<DecodedImage> Frames(IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(4), c.Limits.MaxEntryCount), channels = s.ReadUInt16LE(6) / 8;
        long p = 8 + Size(count * 24L, c.Limits.MaxIndexBytes), used = 0;
        var frames = new List<DecodedImage>();
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int header = 8 + i * 24;
            int w = s.ReadInt32LE(header), h = s.ReadInt32LE(header + 4);
            int size = Pixels(w, h, c.Limits, used);
            used += size;
            var palette = channels == 1 ? s.ReadBytesAt(p, 1024) : null;
            if (palette != null) p += 1024;
            var input = Bytes(s, p, s.ReadUInt32LE(header + 20), c.Limits.MaxMemoryCacheBytes);
            p += input.Length;
            int plane = w * h;
            var data = new byte[plane * channels];
            int src = 0, dst = 0;
            var window = new byte[4096];
            while (dst < data.Length)
            {
                int flags = input[src++];
                for (int bit = 1; bit <= 128 && dst < data.Length; bit <<= 1)
                {
                    bool literal = (flags & bit) != 0;
                    int token = literal ? 0 : input[src++] * 256 + input[src++];
                    int address = token >> 4, run = literal ? 1 : 2 + (token & 15);
                    Bounds(dst, run, data.Length);
                    while (run-- > 0)
                    {
                        byte b = literal ? input[src++] : window[address++ & 4095];
                        window[(dst + 1) & 4095] = data[dst++] = b;
                    }
                }
            }
            var pixels = new byte[size];
            for (int j = 0; j < plane; j++)
            {
                if (palette == null)
                {
                    pixels[4 * j] = data[2 * plane + j];
                    pixels[4 * j + 1] = data[plane + j];
                    pixels[4 * j + 2] = data[j];
                }
                else palette.AsSpan(data[j] * 4, 3).CopyTo(pixels.AsSpan(j * 4));
                pixels[j * 4 + 3] = 255;
            }
            frames.Add(new(w, h, pixels) { OffsetX = s.ReadInt32LE(header + 8), OffsetY = s.ReadInt32LE(header + 12) });
        }
        return frames;
    }
}

public sealed class PnaImageDecoder() : ClassicImage("image.advhd.pna", "PNAP", "AdvHD / WillPlus", ".pna")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Magic(s, "PNAP"u8) && s.Length >= 20 && s.ReadUInt32LE(16) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadInt32LE(8), h = s.ReadInt32LE(12);
        Pixels(w, h, c.Limits);
        int count = Size(s.ReadUInt32LE(16), c.Limits.MaxEntryCount);
        long p = 20L + Size(count * 40L, c.Limits.MaxIndexBytes), used = 0;
        var images = new List<DecodedImage>();
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long entry = 20L + i * 40L;
            uint length = s.ReadUInt32LE(entry + 36);
            if (length == 0) continue;
            int width = s.ReadInt32LE(entry + 16), height = s.ReadInt32LE(entry + 20);
            int size = Pixels(width, height, c.Limits, used);
            used += size;
            var pixels = ReadPng(Bytes(s, p, length, c.Limits.MaxMemoryCacheBytes), width, height, size);
            images.Add(new(width, height, pixels)
            {
                Name = $"layer-{i}", CanvasWidth = w, CanvasHeight = h,
                OffsetX = s.ReadInt32LE(entry + 8), OffsetY = s.ReadInt32LE(entry + 12)
            });
            p += length;
        }
        Require(images.Count > 0);
        return ValueTask.FromResult(new DecodedImageSet(images) { CanvasWidth = w, CanvasHeight = h });
    }

    private static byte[] ReadPng(byte[] file, int width, int height, int size)
    {
        Require(file.AsSpan(0, 8).SequenceEqual((ReadOnlySpan<byte>)[137,80,78,71,13,10,26,10]));
        using var packed = new MemoryStream();
        int channels = 0;
        for (int p = 8; ; )
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(p));
            Bounds(p, 12L + n, file.Length);
            Require(n >= 0);
            string tag = Encoding.ASCII.GetString(file, p + 4, 4);
            var block = file.AsSpan(p + 8, n);
            uint crc = uint.MaxValue;
            foreach (byte v in file.AsSpan(p + 4, n + 4))
            {
                crc ^= v;
                for (int t = 0; t < 8; t++) crc = (crc >> 1) ^ (0xedb88320u * (crc & 1));
            }
            Require(~crc == BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(p + n + 8)));
            if (tag == "IHDR")
            {
                Require(p == 8 && n == 13 && BinaryPrimitives.ReadInt32BigEndian(block) == width &&
                    BinaryPrimitives.ReadInt32BigEndian(block[4..]) == height);
                if (block[8] != 8 || block[9] is not (2 or 6) || !block[10..].SequenceEqual("\0\0\0"u8))
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Expected non-interlaced RGB8 or RGBA8 PNG.");
                channels = block[9] == 6 ? 4 : 3;
            }
            else if (tag == "IDAT") packed.Write(block);
            else if (tag == "IEND") { Require(n == 0 && channels > 0); break; }
            p += n + 12;
        }
        int stride = checked(width * channels + 1);
        var rows = Inflate(packed.ToArray(), checked((long)stride * height), Array.MaxLength);
        var pixels = new byte[size];
        for (int y = 0; y < height; y++)
        {
            int start = y * stride;
            for (int j = 1; j < stride; j++)
            {
                int i = start + j;
                int a = j > channels ? rows[i - channels] : 0, b = y > 0 ? rows[i - stride] : 0;
                int d = y > 0 && j > channels ? rows[i - channels - stride] : 0;
                int prediction = rows[start] switch
                {
                    0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, d),
                    _ => throw new InvalidDataException("Unknown PNG scanline filter.")
                };
                rows[i] = (byte)(rows[i] + prediction);
            }
            for (int x = 0; x < width; x++)
            {
                int src = start + 1 + x * channels, dst = 4 * (y * width + x);
                byte alpha = channels == 4 ? rows[src + 3] : (byte)255;
                pixels[dst + 3] = alpha;
                for (int k = 0; k < 3; k++)
                    pixels[dst + k] = alpha == 0 ? (byte)0 : (byte)Math.Min(255, rows[src + k] * 255 / alpha);
            }
        }
        return pixels;
    }

    private static int Paeth(int a, int b, int c)
    {
        int da = Math.Abs(b - c), db = Math.Abs(a - c), dc = Math.Abs(a + b - 2 * c);
        return da <= db && da <= dc ? a : db <= dc ? b : c;
    }
}
