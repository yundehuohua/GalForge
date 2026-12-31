// Format references (MIT): GARbro-Mod ArcFormats/Slg/ImageALB.cs, ImageTIG.cs & ImageTIM.cs (morkt).
namespace GalForge.Engines.Classic;

internal struct SlgLcg(uint seed)
{
    public uint Seed { get; private set; } = seed;

    public byte NextByte()
    {
        Seed = unchecked(Seed * 0x343FDu + 0x269EC3u);
        return (byte)(Seed >> 16);
    }
}

internal sealed class SlgAlbImage()
    : ClassicImage("image.slg.alb", "SLG ALB1 Image", "Slg", ".alb")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ALB1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x18 || !Magic(s, "ALB1"u8)) return false;
        int unpackedSize = s.ReadInt32LE(8);
        if (unpackedSize < 16 || unpackedSize > l.MaxMemoryCacheBytes) return false;
        try
        {
            byte[] head = UnpackAlb(s, Math.Min(unpackedSize, 32), l, CancellationToken.None, stopEarly: true);
            if (head.Length < 4) return false;
            return head.AsSpan(0, 4).SequenceEqual([(byte)0x89, (byte)'P', (byte)'N', (byte)'G']) ||
                   head.AsSpan(0, 4).SequenceEqual("DDS "u8) ||
                   (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpackedSize = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
        byte[] payload = UnpackAlb(s, unpackedSize, c.Limits, c.CancellationToken, stopEarly: false);
        if (payload.Length >= 4 && payload.AsSpan(0, 4).SequenceEqual("DDS "u8))
        {
            using var ddsSrc = new MemoryBinarySource(payload);
            var ddsResult = await new DdsImageDecoder().DecodeAsync(name, ddsSrc, c).ConfigureAwait(false);
            if (!ddsResult.IsSuccess)
                throw new InvalidDataException(ddsResult.Error?.Message ?? "Invalid embedded DDS in ALB1.");
            return ddsResult.Value;
        }
        var (w, h, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
        return new DecodedImageSet([new DecodedImage(w, h, rgba)]);
    }

    private static byte[] UnpackAlb(
        IBinarySource s, int targetSize, ResourceLimits limits, CancellationToken ct, bool stopEarly)
    {
        int maxBytes = Size(targetSize, limits.MaxMemoryCacheBytes);
        byte[] output = new byte[maxBytes];
        byte[] d0 = new byte[256];
        byte[] d1 = new byte[256];
        byte[] stack = new byte[256];
        long pos = 0x10;
        long len = s.Length;
        int outPos = 0;

        byte ReadU8()
        {
            Require(pos < len, "Truncated ALB1 stream.");
            return s.ReadUInt8(pos++);
        }

        while (pos < len && outPos < maxBytes)
        {
            ct.ThrowIfCancellationRequested();
            Require(pos + 8 <= len, "Truncated ALB1 chunk header.");
            Require(s.ReadUInt16LE(pos) == 0x4850, "Invalid ALB1 chunk signature."); // "PH"
            int packedSize = s.ReadUInt16LE(pos + 4);
            bool isPacked = s.ReadUInt8(pos + 6) != 0;
            byte marker = s.ReadUInt8(pos + 7);
            pos += 8;

            if (isPacked)
            {
                for (int i = 0; i < 256;)
                {
                    byte b = ReadU8();
                    if (b == marker)
                    {
                        int count = ReadU8();
                        Require(i + count <= 256, "ALB1 dictionary overflow.");
                        for (int j = 0; j < count; j++)
                        {
                            d0[i] = (byte)i;
                            d1[i] = 0;
                            i++;
                        }
                    }
                    else
                    {
                        d0[i] = b;
                        d1[i] = ReadU8();
                        i++;
                    }
                }
            }
            else
            {
                for (int i = 0; i < 256; i++)
                {
                    d0[i] = ReadU8();
                    d1[i] = ReadU8();
                }
            }

            int srcConsumed = 0;
            int stackPos = 0;
            while (outPos < maxBytes)
            {
                if ((outPos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                byte sym;
                if (stackPos > 0)
                {
                    sym = stack[--stackPos];
                }
                else if (srcConsumed < packedSize)
                {
                    sym = ReadU8();
                    srcConsumed++;
                }
                else
                {
                    break;
                }

                if (d0[sym] == sym)
                {
                    output[outPos++] = sym;
                }
                else
                {
                    Require(stackPos <= 254, "ALB1 dictionary recursion overflow.");
                    stack[stackPos++] = d1[sym];
                    stack[stackPos++] = d0[sym];
                }
            }
            if (stopEarly && outPos >= maxBytes) break;
        }
        if (!stopEarly)
            Require(outPos > 0, "Empty ALB1 output.");
        return outPos == output.Length ? output : output.AsSpan(0, outPos).ToArray();
    }
}

internal sealed class SlgTigImage()
    : ClassicImage("image.slg.tig", "SLG TIG Encrypted PNG", "Slg", ".tig")
{
    private const uint TigSignature = 0x7CF3C28Bu;

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [TigSignature]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 32 || l.MaxProbeBytes < 24 || s.ReadUInt32LE(0) != TigSignature) return false;
        byte[] head = s.ReadBytesAt(0, 24);
        var rng = new SlgLcg(0x7F7F7F7Fu);
        for (int i = 0; i < head.Length; i++)
            head[i] = unchecked((byte)(head[i] - rng.NextByte()));
        return Wave7Batch1Helper.IsValidPngHeader(head, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var rng = new SlgLcg(0x7F7F7F7Fu);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            data[i] = unchecked((byte)(data[i] - rng.NextByte()));
        }
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class SlgTicImage()
    : ClassicImage("image.slg.tic", "SLG TIC Encrypted JPEG", "Slg", ".tic")
{
    private const uint TicSignature = 0x15A44A01u;

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [TicSignature]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 8 || s.ReadUInt32LE(0) != TicSignature) return false;
        byte[] head = s.ReadBytesAt(0, 4);
        var rng = new SlgLcg(0x7F7F7F7Fu);
        for (int i = 0; i < 4; i++)
            head[i] = unchecked((byte)(head[i] - rng.NextByte()));
        return head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF && head[3] >= 0xE0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var rng = new SlgLcg(0x7F7F7F7Fu);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            data[i] = unchecked((byte)(data[i] - rng.NextByte()));
        }
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class SlgTimImage()
    : ClassicImage("image.slg.tim", "SLG TIM Encrypted Image", "Slg", ".tim")
{
    private static bool TryReadHeader(
        IBinarySource s, ResourceLimits l, out int width, out int height, out int stride, out uint nextSeed)
    {
        width = height = stride = 0;
        nextSeed = 0;
        if (s.Length < 1024 || l.MaxProbeBytes < 1024) return false;
        if (s.ReadUInt32LE(0) == 0x00000010u) return false; // Exclude PS1 TIM.

        byte[] header = s.ReadBytesAt(0, 1024);
        uint seed = (uint)(header[18] | (header[42] << 8) | (header[98] << 16) | (header[118] << 24));
        var rng = new SlgLcg(seed);
        for (int i = 512; i < 1024; i++)
            header[i] = unchecked((byte)(header[i] - rng.NextByte()));
        if (!header.AsSpan(0x2DE, 18).SequenceEqual("TIM Data Ver 1.00\0"u8)) return false;

        uint w = U32(header, 0x248);
        uint h = U32(header, 0x29C);
        int st = I32(header, 0x2BA);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (st < (long)w * 3 || 1024L + (long)st * h > s.Length) return false;

        width = (int)w;
        height = (int)h;
        stride = st;
        nextSeed = rng.Seed;
        return true;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && TryReadHeader(s, l, out _, out _, out _, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, c.Limits, out int width, out int height, out int stride, out uint seed),
            "Invalid SLG TIM header.");
        Pixels(width, height, c.Limits);
        long pixelBytes = checked((long)stride * height);
        byte[] pixels = Bytes(s, 1024, pixelBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var rng = new SlgLcg(seed);
        byte[] table = new byte[0x1000];
        for (int i = 0; i < table.Length; i++)
            table[i] = rng.NextByte();
        for (int i = 0; i < pixels.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            pixels[i] = unchecked((byte)(pixels[i] - table[i & 0xFFF]));
        }
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(pixels, width, height, 24, stride, hasAlpha: false, flipped: true);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}
