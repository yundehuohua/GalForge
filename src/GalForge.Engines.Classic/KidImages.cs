// KID / DigitalWorks layouts based on GARbro-Mod ArcFormats/Kid and DigitalWorks/ImageTM2 (MIT).
namespace GalForge.Engines.Classic;

public sealed class KidPrtImageDecoder() : ClassicImage("image.kid.prt", "KID PRT", "KID", ".prt", ".cps")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PRT\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 20 && s.Length >= 20 && Magic(s, "PRT\0"u8)
        && s.ReadUInt16LE(4) is 101 or 102 && s.ReadUInt16LE(6) is 8 or 24 or 32
        && s.ReadUInt16LE(12) > 0 && s.ReadUInt16LE(14) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(12), h = s.ReadUInt16LE(14), channels = s.ReadUInt16LE(6) / 8;
        int size = Pixels(w, h, c.Limits);
        int stride = (w * channels + 3) & ~3;
        bool extended = s.ReadUInt16LE(4) == 102;
        int pos = s.ReadUInt16LE(10);
        Require(pos >= (extended ? 28 : 20));
        byte[] raw = Bytes(s, pos, (long)stride * h, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = channels switch
        {
            1 => ClassicWave4Helper.Indexed8ToRgba(raw, Bytes(s, s.ReadUInt16LE(8), 1024, c.Limits.MaxMetadataBytes), w, h, stride, true),
            3 => ClassicWave4Helper.Bgr24ToRgba(raw, w, h, stride, true),
            _ => ClassicWave4Helper.BgraToRgba(raw, w, h, stride, true, true)
        };
        if (s.ReadUInt32LE(16) != 0)
        {
            // The separate alpha plane is top-down, unlike the color plane.
            byte[] alpha = Bytes(s, pos + (long)raw.Length, size / 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int i = 0; i < alpha.Length; i++) rgba[4 * i + 3] = alpha[i];
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)
        {
            OffsetX = extended ? s.ReadInt32LE(20) : 0, OffsetY = extended ? s.ReadInt32LE(24) : 0
        }]));
    }
}

public sealed class KidLbgImageDecoder() : ClassicImage("image.kid.lbg", "KID LBG", "KID", ".lbg", ".spc")
{
    private static long Header(IBinarySource s) => Magic(s, "LBG "u8) ? 0 : s.ReadUInt32LE(0);
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 8) return false;
        long p = Header(s);
        return p <= 80 && p + 16 <= s.Length && p + 8 <= l.MaxProbeBytes && Magic(s, "LBG "u8, p)
            && s.ReadUInt16LE(p + 4) > 0 && s.ReadUInt16LE(p + 6) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        long p = Header(s);
        int w = s.ReadUInt16LE(p + 4), h = s.ReadUInt16LE(p + 6);
        int size = Pixels(w, h, c.Limits);
        long declared = p == 0 ? s.Length : s.ReadUInt32LE(4);
        long extra = (declared == 0 ? s.Length - p : declared) - 16 - size;
        int columns = (w + 125) / 126;
        Require(extra >= 0 && extra % (columns * h) == 0);
        int padding = Size(extra / (columns * h), c.Limits.MaxMemoryCacheBytes);
        byte[] data = Bytes(s, p + 16, size + extra, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] pixels = new byte[size];
        int src = 0;
        for (int x = 0; x < w; x += 126)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int len = Math.Min(126, w - x) * 4;
            for (int y = 0; y < h; y++, src += len + padding)
                Buffer.BlockCopy(data, src, pixels, (y * w + x) * 4, len);
        }
        for (int i = 3; i < size; i += 4) pixels[i] = KidTexture.Alpha(pixels[i]);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, pixels)]));
    }
}

public sealed class KidBipImageDecoder() : ClassicImage("image.kid.bip", "KID BIP", "KID", ".bip")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        IsBip(s, s.Length, l);

    internal static bool IsBip(IBinarySource s, long decodedSize, ResourceLimits l)
    {
        if (s.Length < 0xA4 || l.MaxProbeBytes < 0x94) return false;
        int n = s.ReadInt32LE(0), start = s.ReadUInt16LE(16);
        return n is >= 5 and <= 12 && start >= 0x94 && start < decodedSize
            && (s.ReadUInt16LE(4 * n) & 0x3FFF) == start && s.ReadUInt16LE(0x90) == 0
            && s.ReadUInt16LE(0x92) != 0 && s.ReadUInt16LE(0x88) >= 16 && s.ReadUInt16LE(0x8A) >= 16;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0x88), h = s.ReadUInt16LE(0x8A);
        int n = s.ReadInt32LE(0), start = s.ReadUInt16LE(16), pal = s.ReadUInt16LE(12);
        int size = Pixels(w, h, c.Limits), sign = s.ReadUInt16LE(n * 4 + 2);
        bool indexed = start - pal == 1024;
        long length = n > 5 ? s.ReadUInt16LE(0xA2) * 1024L + start + 256 : s.Length;
        bool tiled = indexed || size <= length * 0.87;
        int dy = indexed ? (size / 4 > (s.Length - start) * 0.85 || w == 480 || h == 360 ? 16 : 32)
            : (!tiled || sign is 0x2E or 0x33 || s.ReadUInt8(0x92) * 65536 > length * 1.045 ? 16 : 32);
        int tile = indexed ? 32 : dy, step = tiled ? tile - 2 : tile, line = dy * 32;
        int padded = tiled ? (w + step - 1) / step * tile : w;
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var pixels = new byte[size];
        // Map destination pixels to their strip, omitting duplicated edge texels.
        for (int y = 0; y < h; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int inset = indexed && dy == 16 ? 1 : 0;
            int v = y % step + inset;
            for (int x = 0; x < w; x++)
            {
                int u = y / step * padded + (tiled ? x / step * tile + x % step + inset : x);
                int strip = u / line * (tile / dy) + v / dy;
                int idx = checked((strip * dy + v % dy) * line + u % line);
                int src = indexed ? pal + data[start + idx] * 4 : checked(start + idx * 4);
                int dst = (y * w + x) * 4;
                data.AsSpan(src, 4).CopyTo(pixels.AsSpan(dst));
                if (!indexed || dy != 16) pixels[dst + 3] = KidTexture.Alpha(pixels[dst + 3]);
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, pixels)]));
    }
}

// ImageBIParc.cs and ImageSPC.cs wrap their normal image in a size-prefixed
// Okumura LZSS stream. Check the decoded header before claiming either extension.
public sealed class KidPackedImageDecoder() : ClassicImage("image.kid.packed", "KID SPC / compressed BIP", "KID", ".spc", ".bip")
{
    private static readonly KidLbgImageDecoder Lbg = new();
    private static readonly KidBipImageDecoder Bip = new();

    private static bool IsBipName(string name) => Path.GetExtension(name).Equals(".bip", StringComparison.OrdinalIgnoreCase);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 8 || limits.MaxProbeBytes < 8) return false;
        int size = s.ReadInt32LE(0);
        bool bip = IsBipName(name);
        if (size < (bip ? 0xA4 : 20) || size > limits.MaxMemoryCacheBytes) return false;
        int count = Math.Min(size, bip ? 0xA4 : 96);
        long prefix = Math.Min(4 + count + (count + 7) / 8 + 2, Math.Min(limits.MaxProbeBytes, s.Length));
        byte[] raw = ClassicWave4Helper.UnpackLzss(Bytes(s, 4, prefix - 4, limits.MaxMemoryCacheBytes),
            count, limits.MaxMemoryCacheBytes, CancellationToken.None);
        using var header = new MemoryBinarySource(raw);
        return bip ? KidBipImageDecoder.IsBip(header, size, limits) : Lbg.Probe(name, header, limits).IsMatch;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int size = s.ReadInt32LE(0);
        Size(s.Length - 4 + size, c.Limits.MaxMemoryCacheBytes);
        var packed = Bytes(s, 4, s.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var raw = ClassicWave4Helper.UnpackLzss(packed, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        using var image = new MemoryBinarySource(raw);
        IImageDecoder decoder = IsBipName(name) ? Bip : Lbg;
        var result = await decoder.DecodeAsync(name, image, c).ConfigureAwait(false);
        if (!result.IsSuccess) throw new FormatFailure(result.Error!.Code, result.Error.Message);
        return result.Value;
    }
}

public sealed class KidKlzImageDecoder() : ClassicImage("image.kid.klz", "KID KLZ / TIM2", "KID", ".klz", ".tm2", ".tim2")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 11 || l.MaxProbeBytes < 11) return false;
        if (Magic(s, "TIM2"u8))
        {
            int alignment = s.ReadUInt8(5);
            long first = alignment == 1 ? 128 : alignment == 0 ? 16 : -1;
            return s.Length >= 64 && first >= 0 && s.ReadUInt16LE(6) > 0 && first + 48 <= s.Length;
        }
        var header = s.ReadBytesAt(0, 11);
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        int block = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
        return size >= 64 && size <= l.MaxMemoryCacheBytes &&
            (block > 0x4000 ? header.AsSpan(6).StartsWith("TIM2"u8) :
                block >= 5 && (header[6] & 15) == 0 && header.AsSpan(7).StartsWith("TIM2"u8));
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        if (!data.AsSpan().StartsWith("TIM2"u8)) data = Expand(data, c);
        return ValueTask.FromResult(KidTexture.ReadAll(data, name, c));
    }

    private static byte[] Expand(byte[] input, OperationContext c)
    {
        Require(input.Length >= 6, "KLZ stream header is truncated.");
        byte[] output = new byte[Size(BinaryPrimitives.ReadUInt32BigEndian(input), c.Limits.MaxMemoryCacheBytes - input.Length)];
        int p = 4;
        for (int start = 0; start < output.Length; start += 0x4000)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(p, 2, input.Length);
            int len = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(p));
            p += 2;
            int end = Math.Min(start + 0x4000, output.Length);
            if (len > 0x4000)
            {
                int copy = end - start;
                Bounds(p, copy, input.Length);
                Buffer.BlockCopy(input, p, output, start, copy);
                p += copy;
                continue;
            }
            Bounds(p, len, input.Length);
            int limit = p + len, dst = start;
            while (dst < end)
            {
                Require(p < limit);
                int bits = input[p++];
                for (int mask = 1; mask <= 128 && dst < end; mask <<= 1)
                {
                    Require(p < limit);
                    if ((bits & mask) == 0) output[dst++] = input[p++];
                    else
                    {
                        Require(p + 2 <= limit);
                        int pair = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(p));
                        p += 2;
                        int count = (pair & 31) + 2, distance = (pair >> 5) + 1;
                        Require(count <= end - dst);
                        while (count-- > 0)
                        {
                            output[dst] = output[Math.Max(start, dst - distance)];
                            dst++;
                        }
                    }
                }
            }
            p = limit;
        }
        return output;
    }
}

internal static class KidTexture
{
    private const int FileHeaderSize = 16;
    private const int AlignedHeaderSize = 128;
    private const int PictureHeaderSize = 48;

    private sealed record Frame(int Width, int Height, byte[] Rgba);

    private sealed class DecodeBudget
    {
        public long PixelBytes { get; private set; }
        public int Frames { get; private set; }

        public void ReserveFrames(int count, ResourceLimits limits) =>
            Size(checked((long)Frames + count), limits.MaxEntryCount);

        public int AddFrame(int width, int height, ResourceLimits limits)
        {
            Frames++;
            int bytes = Pixels(width, height, limits, PixelBytes);
            PixelBytes = checked(PixelBytes + bytes);
            return bytes;
        }
    }

    internal static byte Alpha(byte value) => value >= 127 ? (byte)255 : (byte)(value * 2);

    internal static DecodedImageSet ReadAll(byte[] data, string name, OperationContext c)
    {
        List<Frame> frames = ReadFrames(data, c);
        bool single = frames.Count == 1;
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "image";
        var images = new List<DecodedImage>(frames.Count);
        try
        {
            for (int index = 0; index < frames.Count; index++)
            {
                Frame frame = frames[index];
                images.Add(new DecodedImage(frame.Width, frame.Height, frame.Rgba)
                {
                    Name = single ? null : $"{stem}#{index:D4}"
                });
            }
        }
        catch
        {
            foreach (DecodedImage image in images) image.Dispose();
            throw;
        }
        return new DecodedImageSet(images);
    }

    private static List<Frame> ReadFrames(byte[] data, OperationContext c)
    {
        var frames = new List<Frame>();
        var budget = new DecodeBudget();
        long cursor = 0;
        while (cursor < data.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int remaining = data.Length - checked((int)cursor);
            // Concatenated streams may have zero padding, but never scan past
            // unrelated bytes in an attempt to recover a later magic string.
            int index = data.AsSpan(checked((int)cursor), remaining).IndexOfAnyExcept((byte)0);
            if (index < 0) break;
            cursor = ReadTim2(data, checked((int)cursor + index), c, budget, frames);
        }
        Require(frames.Count > 0, "TIM2 image stream contains no pictures.");
        return frames;
    }

    private static long ReadTim2(byte[] data, int offset, OperationContext c, DecodeBudget budget, List<Frame> frames)
    {
        c.CancellationToken.ThrowIfCancellationRequested();
        Require(offset >= 0 && offset + FileHeaderSize <= data.Length
            && data.AsSpan(offset, 4).SequenceEqual("TIM2"u8), "Invalid TIM2 header.");
        int alignment = data[offset + 5];
        Require(alignment is 0 or 1, "Unsupported TIM2 alignment format.");
        int count = U16(data.AsSpan(offset), 6);
        Require(count > 0, "TIM2 picture count must be positive.");
        budget.ReserveFrames(count, c.Limits);
        long p = offset + (alignment == 1 ? AlignedHeaderSize : FileHeaderSize);
        Require(p <= data.Length, "TIM2 picture table is truncated.");

        for (int picture = 0; picture < count; picture++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(p + PictureHeaderSize <= data.Length, "TIM2 picture header is truncated.");
            int h = checked((int)p);
            long total = U32(data, h);
            long paletteSize = U32(data, h + 4);
            long imageSize = U32(data, h + 8);
            int headerSize = U16(data, h + 12);
            int colors = U16(data, h + 14);
            int type = data[h + 19];
            int width = U16(data, h + 20);
            int height = U16(data, h + 22);
            Require(headerSize >= PictureHeaderSize && type is >= 1 and <= 5, "Invalid TIM2 picture header.");
            long requiredTotal = checked((long)headerSize + imageSize + paletteSize);
            Require(total >= requiredTotal, "TIM2 picture total size is smaller than its header and payload.");
            Require(p + total <= data.Length, "TIM2 picture exceeds container bounds.");
            long imagePos = p + headerSize;
            long palettePos = checked(imagePos + imageSize);
            Require(palettePos <= p + total, "TIM2 image data exceeds picture bounds.");

            int size = budget.AddFrame(width, height, c.Limits);
            int channels = type <= 3 ? type + 1 : 1;
            long requiredImage = type == 4 ? ((long)size / 4 + 1) / 2 : (long)size / 4 * channels;
            Require(imageSize >= requiredImage, "TIM2 image data is truncated.");
            if (type >= 4)
            {
                Require(colors is 16 or 256 && paletteSize >= (long)colors * 4, "Invalid TIM2 palette header.");
                Require(checked(palettePos + (long)colors * 4) <= p + total, "TIM2 palette exceeds picture bounds.");
            }

            byte[] rgba = new byte[size];
            int imageStart = checked((int)imagePos);
            int paletteStart = checked((int)palettePos);
            int pixels = size / 4;
            for (int i = 0; i < pixels; i++)
            {
                if ((i & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int src = imageStart + i * channels, dst = i * 4;
                if (type >= 4)
                {
                    int index = type == 4 ? (data[imageStart + i / 2] >> ((i & 1) * 4)) & 15 : data[src];
                    Require(index < colors);
                    if (colors == 256 && (data[h + 18] & 128) == 0)
                        index = (index & ~24) | ((index & 8) << 1) | ((index & 16) >> 1);
                    src = paletteStart + index * 4;
                }
                if (type == 1)
                {
                    int value = U16(data, src);
                    for (int channel = 0; channel < 3; channel++)
                        rgba[dst + channel] = (byte)(((value >> (5 * channel)) & 31) * 255 / 31);
                }
                else data.AsSpan(src, 3).CopyTo(rgba.AsSpan(dst));
                rgba[dst + 3] = type <= 2 ? (byte)255 : (byte)Math.Min(255, data[src + 3] * 2);
            }
            frames.Add(new Frame(width, height, rgba));
            p += total;
        }
        return p;
    }
}
