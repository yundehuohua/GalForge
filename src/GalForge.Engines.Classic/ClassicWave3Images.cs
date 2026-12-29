// Format references: GARbro-Mod (MIT, morkt) ArcFormats/YuRis/ImageYCG.cs, Nexas/ImageGRP.cs,
// Palette/ImagePGA.cs, CaramelBox/ImageFCB.cs, AZSys/ImageCPB.cs, Cmvs/ImageMSK.cs,
// Cmvs/ImagePB2.cs, RealLive/ImagePDT.cs, Leaf/ImageLFG.cs, Qlie/ImageABMP.cs, Artemis/ImageIPG.cs.
using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>YU-RIS <c>YCG\0</c> 32-bit split-zlib RGBA image decoder.</summary>
public sealed class YuRisYcgImageDecoder() : ClassicImage("image.yuris.ycg", "YU-RIS YCG", "YU-RIS", ".ycg")
{
    private static ReadOnlySpan<byte> YcgMagic => "YCG\0"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x38
        && s.Length >= 0x38
        && Magic(s, YcgMagic)
        && s.ReadUInt32LE(4) > 0
        && s.ReadUInt32LE(8) > 0
        && s.ReadUInt32LE(4) <= (uint)limits.MaxImageDimension
        && s.ReadUInt32LE(8) <= (uint)limits.MaxImageDimension
        && s.ReadInt32LE(12) == 32
        && s.ReadInt32LE(16) is 1 or 2;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x38 && Magic(s, YcgMagic), "Invalid YCG header.");
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt32LE(12);
        int method = s.ReadInt32LE(16);
        Require(bpp == 32, $"Unsupported YCG bit depth {bpp}.");
        if (method == 2)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "YCG YSSnp compression is not supported.");
        Require(method == 1, $"Unsupported YCG compression method {method}.");

        long unpacked1 = s.ReadUInt32LE(0x20);
        long packed1 = s.ReadUInt32LE(0x24);
        long unpacked2 = s.ReadUInt32LE(0x30);
        long packed2 = s.ReadUInt32LE(0x34);
        int rgbaSize = Pixels(w, h, c.Limits);
        Require(checked(unpacked1 + unpacked2) == rgbaSize, "YCG unpacked halves do not match image size.");
        Size(checked(packed1 + packed2 + rgbaSize), c.Limits.MaxMemoryCacheBytes);

        byte[] part1 = Inflate(Bytes(s, 0x38, packed1, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
            unpacked1, rgbaSize, allowTrailingPadding: true);
        byte[] part2 = Inflate(Bytes(s, checked(0x38L + packed1), packed2, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
            unpacked2, rgbaSize, allowTrailingPadding: true);

        byte[] rgba = new byte[rgbaSize];
        part1.AsSpan().CopyTo(rgba.AsSpan(0, part1.Length));
        part2.AsSpan().CopyTo(rgba.AsSpan(part1.Length, part2.Length));
        for (int i = 0; i < rgbaSize; i += 4)
        {
            if ((i & 0xFFFF) == 0 && i > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

/// <summary>NeXAS <c>GR1</c>/<c>GR2</c>/<c>GR3</c> image decoder (8/16/24/32 bpp).</summary>
public sealed class NexasGrpImageDecoder() : ClassicImage("image.nexas.grp", "NeXAS GRP", "NeXAS", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x0D || s.Length < 0x0D)
            return false;
        byte b0 = s.ReadUInt8(0), b1 = s.ReadUInt8(1), b2 = s.ReadUInt8(2);
        if (b0 != (byte)'G' || b1 != (byte)'R' || b2 is < (byte)'1' or > (byte)'3')
            return false;
        int version = b2 - '0';
        if (version > 1 && (limits.MaxProbeBytes < 0x11 || s.Length < 0x11))
            return false;
        int bpp = s.ReadUInt16LE(3);
        uint w = s.ReadUInt32LE(5);
        uint h = s.ReadUInt32LE(9);
        return bpp is 8 or 16 or 24 or 32
               && w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x0D && s.ReadUInt8(0) == (byte)'G' && s.ReadUInt8(1) == (byte)'R', "Invalid GRP header.");
        int version = s.ReadUInt8(2) - '0';
        Require(version is >= 1 and <= 3, $"Unsupported GRP version {version}.");
        int bpp = s.ReadUInt16LE(3);
        Require(bpp is 8 or 16 or 24 or 32, $"Unsupported GRP bit depth {bpp}.");
        int w = Size(s.ReadUInt32LE(5), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(9), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(w, h, c.Limits);

        int pixelBytes = Size(checked((long)w * h * (bpp / 8)), c.Limits.MaxDecodedImageBytes);
        int expectedUnpacked = checked(pixelBytes + (bpp == 8 ? 0x300 : 0));
        int unpackedSize = version > 1
            ? Size(s.ReadUInt32LE(0x0D), c.Limits.MaxMemoryCacheBytes)
            : expectedUnpacked;
        Require(unpackedSize >= expectedUnpacked, "GRP unpacked buffer smaller than image dimensions.");

        byte[] raw;
        if (version == 1)
        {
            raw = Bytes(s, 0x0D, unpackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        else
        {
            Bounds(0x11, 4, s.Length);
            long ctlBits = s.ReadUInt32LE(0x11);
            int ctlLen = Size((ctlBits + 7) / 8, c.Limits.MaxMemoryCacheBytes);
            long dataStart = checked(0x15L + ctlLen + 4);
            Require(dataStart <= s.Length, "Truncated GRP LZSS header.");
            byte[] ctl = Bytes(s, 0x15, ctlLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] srcData = Bytes(s, dataStart, s.Length - dataStart, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = new byte[unpackedSize];
            int countBits = version > 2 ? 3 : 5;
            int countMask = (1 << countBits) - 1;
            int src = 0, dst = 0, ctlIdx = 0, mask = 1, iter = 0;

            while (dst < raw.Length)
            {
                if ((++iter & 0x3FFF) == 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                if (ctlIdx >= ctl.Length)
                    break;
                bool isMatch = (ctl[ctlIdx] & mask) != 0;
                mask <<= 1;
                if (mask == 0x100)
                {
                    mask = 1;
                    ctlIdx++;
                }

                if (!isMatch)
                {
                    Require(src < srcData.Length, "Truncated GRP literal stream.");
                    raw[dst++] = srcData[src++];
                }
                else
                {
                    Bounds(src, 2, srcData.Length);
                    int code = U16(srcData, src);
                    src += 2;
                    int count = (code & countMask) + 1;
                    int dist = (code >> countBits) + 1;
                    Require(dist > 0 && dist <= dst && count <= raw.Length - dst, "Invalid GRP LZSS back-reference.");
                    for (int k = 0; k < count; k++, dst++)
                        raw[dst] = raw[dst - dist];
                }
            }
            Require(dst == raw.Length, "Truncated GRP LZSS output.");
        }

        byte[] rgba = new byte[rgbaSize];
        int pixels = checked(w * h);
        switch (bpp)
        {
            case 8:
                {
                    int palBase = raw.Length - 0x300;
                    for (int i = 0; i < pixels; i++)
                    {
                        if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                        int cIdx = palBase + raw[i] * 3;
                        int dp = i * 4;
                        rgba[dp] = raw[cIdx];
                        rgba[dp + 1] = raw[cIdx + 1];
                        rgba[dp + 2] = raw[cIdx + 2];
                        rgba[dp + 3] = 255;
                    }
                    break;
                }
            case 16:
                {
                    bool is565 = version == 2;
                    for (int i = 0; i < pixels; i++)
                    {
                        if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                        int v = U16(raw, i * 2);
                        int dp = i * 4;
                        int b = (v & 0x1F) * 255 / 31;
                        int g = is565 ? ((v >> 5) & 0x3F) * 255 / 63 : ((v >> 5) & 0x1F) * 255 / 31;
                        int r = is565 ? ((v >> 11) & 0x1F) * 255 / 31 : ((v >> 10) & 0x1F) * 255 / 31;
                        rgba[dp] = (byte)r;
                        rgba[dp + 1] = (byte)g;
                        rgba[dp + 2] = (byte)b;
                        rgba[dp + 3] = 255;
                    }
                    break;
                }
            case 24:
                for (int i = 0; i < pixels; i++)
                {
                    if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                    Bgra(raw.AsSpan(i * 3, 3), rgba.AsSpan(i * 4, 4), 3);
                }
                break;
            case 32:
                for (int i = 0; i < pixels; i++)
                {
                    if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
                    Bgra(raw.AsSpan(i * 4, 4), rgba.AsSpan(i * 4, 4), 3);
                }
                break;
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grp.version"] = $"GR{version}",
                ["grp.bpp"] = bpp.ToString(CultureInfo.InvariantCulture)
            })
        ]));
    }
}

/// <summary>Palette <c>PGAP</c> obfuscated PNG image decoder.</summary>
public sealed class PalettePgaImageDecoder() : ClassicImage("image.palette.pga", "Palette PGA", "Palette", ".pga")
{
    private static ReadOnlySpan<byte> PgaMagic => "PGAP"u8;
    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> HeaderKey => "PGAECODE"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 11 || s.Length < 24 || !Magic(s, PgaMagic))
            return false;
        Span<byte> tag = stackalloc byte[4];
        s.ReadExactlyAt(7, tag);
        return (tag[0] ^ HeaderKey[4]) == (byte)'I'
               && (tag[1] ^ HeaderKey[5]) == (byte)'H'
               && (tag[2] ^ HeaderKey[6]) == (byte)'D'
               && (tag[3] ^ HeaderKey[7]) == (byte)'R';
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 24 && Magic(s, PgaMagic), "Invalid PGA header.");
        int bodyLen = Size(checked(s.Length - 3), c.Limits.MaxMemoryCacheBytes - 8);
        byte[] png = new byte[checked(8 + bodyLen)];
        PngMagic.CopyTo(png);
        byte[] body = Bytes(s, 3, bodyLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        body.CopyTo(png.AsSpan(8));
        for (int i = 0; i < HeaderKey.Length; i++)
            png[8 + i] ^= HeaderKey[i];
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

/// <summary>Caramel BOX <c>fcb1</c> delta-coded 32-bit image decoder (tZ and zlib methods).</summary>
public sealed class CaramelBoxFcbImageDecoder()
    : ClassicImage("image.caramelbox.fcb", "Caramel BOX FCB", "Caramel BOX", ".fcb")
{
    private static ReadOnlySpan<byte> FcbMagic => "fcb1"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x10
        && s.Length >= 0x16
        && Magic(s, FcbMagic)
        && s.ReadUInt32LE(4) > 0
        && s.ReadUInt32LE(8) > 0
        && s.ReadUInt32LE(4) <= (uint)limits.MaxImageDimension
        && s.ReadUInt32LE(8) <= (uint)limits.MaxImageDimension
        && s.ReadInt32LE(12) is 0 or 1;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x16 && Magic(s, FcbMagic), "Invalid FCB header.");
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int method = s.ReadInt32LE(12);
        int rgbaSize = Pixels(w, h, c.Limits);

        byte[] input;
        if (method == 0)
        {
            byte[] packed = Bytes(s, 0x10, s.Length - 0x10, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            input = CaramelBoxArc4ArchiveFormat.UnpackTz(packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        else if (method == 1)
        {
            Bounds(0x14, 8, s.Length);
            long unpackedSize = s.ReadUInt32BE(0x14);
            byte[] packed = Bytes(s, 0x1C, s.Length - 0x1C, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            input = Inflate(packed, unpackedSize, c.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true);
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported FCB method {method}.");
        }

        byte[] rgba = new byte[rgbaSize];
        byte refB = 0x80, refG = 0x80, refR = 0x80, refA = 0xFF;
        int src = 0, dst = 0;

        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0 && y > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            byte pb = refB, pg = refG, pr = refR, pa = refA;
            for (int x = 0; x < w; x++)
            {
                Require(src < input.Length, "Truncated FCB pixel stream.");
                int v = input[src++];
                int d0, d1, d2, d3;
                if ((v & 0x80) != 0)
                {
                    if ((v & 0x40) != 0)
                    {
                        if ((v & 0x20) != 0)
                        {
                            if ((v & 0x10) != 0)
                            {
                                if ((v & 0x08) != 0)
                                {
                                    if (v == 0xFE)
                                    {
                                        Bounds(src, 3, input.Length);
                                        d0 = input[src++] - 128;
                                        d1 = input[src++] - 128;
                                        d2 = input[src++] - 128;
                                        d3 = 0;
                                    }
                                    else
                                    {
                                        Bounds(src, 4, input.Length);
                                        d0 = input[src++] - 128;
                                        d1 = input[src++] - 128;
                                        d2 = input[src++] - 128;
                                        d3 = input[src++] - 128;
                                    }
                                }
                                else
                                {
                                    Bounds(src, 3, input.Length);
                                    v = (v << 8) | input[src++];
                                    v = (v << 8) | input[src++];
                                    v = (v << 8) | input[src++];
                                    d0 = ((v >> 20) & 0x7F) - 64;
                                    d1 = ((v >> 14) & 0x3F) - 32;
                                    d2 = ((v >> 8) & 0x3F) - 32;
                                    d3 = (v & 0xFF) - 128;
                                }
                            }
                            else
                            {
                                Bounds(src, 2, input.Length);
                                v = (v << 8) | input[src++];
                                v = (v << 8) | input[src++];
                                d0 = ((v >> 14) & 0x3F) - 32;
                                d1 = ((v >> 10) & 0x0F) - 8;
                                d2 = ((v >> 6) & 0x0F) - 8;
                                d3 = (v & 0x3F) - 32;
                            }
                        }
                        else
                        {
                            Bounds(src, 2, input.Length);
                            v = (v << 8) | input[src++];
                            v = (v << 8) | input[src++];
                            d0 = ((v >> 13) & 0xFF) - 128;
                            d1 = ((v >> 7) & 0x3F) - 32;
                            d2 = (v & 0x7F) - 64;
                            d3 = 0;
                        }
                    }
                    else
                    {
                        Require(src < input.Length, "Truncated FCB delta stream.");
                        v = (v << 8) | input[src++];
                        d0 = ((v >> 8) & 0x3F) - 32;
                        d1 = ((v >> 4) & 0x0F) - 8;
                        d2 = (v & 0x0F) - 8;
                        d3 = 0;
                    }
                }
                else
                {
                    d0 = ((v >> 4) & 7) - 4;
                    d1 = ((v >> 2) & 3) - 2;
                    d2 = (v & 3) - 2;
                    d3 = 0;
                }

                pb = unchecked((byte)(pb + d0 + d1));
                pg = unchecked((byte)(pg + d0));
                pr = unchecked((byte)(pr + d0 + d2));
                pa = unchecked((byte)(pa + d3));

                rgba[dst++] = pr;
                rgba[dst++] = pg;
                rgba[dst++] = pb;
                rgba[dst++] = pa;

                if (x == 0)
                {
                    refB = pb;
                    refG = pg;
                    refR = pr;
                    refA = pa;
                }
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

/// <summary>AZ System <c>CPB\x1a</c> 4-plane zlib / custom-LZ image decoder.</summary>
public sealed class AzSysCpbImageDecoder() : ClassicImage("image.azsys.cpb", "AZ System CPB", "AZ System", ".cpb")
{
    private static ReadOnlySpan<byte> CpbMagic => "CPB\x1A"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x20 || s.Length < 0x20 || !Magic(s, CpbMagic))
            return false;
        int bpp = s.ReadUInt8(5);
        int version = s.ReadInt16LE(6);
        if (bpp is not (24 or 32) || version is not (0 or 1))
            return false;
        int w = version == 1 ? s.ReadUInt16LE(0x0C) : s.ReadUInt16LE(0x08);
        int h = version == 1 ? s.ReadUInt16LE(0x0E) : s.ReadUInt16LE(0x0A);
        return w > 0 && h > 0 && w <= limits.MaxImageDimension && h <= limits.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x20 && Magic(s, CpbMagic), "Invalid CPB header.");
        int type = s.ReadUInt8(4);
        int bpp = s.ReadUInt8(5);
        int version = s.ReadInt16LE(6);
        Require(bpp is 24 or 32 && version is 0 or 1, "Unsupported CPB version or bit depth.");

        int w = version == 1 ? s.ReadUInt16LE(0x0C) : s.ReadUInt16LE(0x08);
        int h = version == 1 ? s.ReadUInt16LE(0x0E) : s.ReadUInt16LE(0x0A);
        int rgbaSize = Pixels(w, h, c.Limits);
        int planeLen = checked(w * h);

        ReadOnlySpan<uint> chSizes =
        [
            s.ReadUInt32LE(0x10),
            s.ReadUInt32LE(0x14),
            s.ReadUInt32LE(0x18),
            s.ReadUInt32LE(0x1C)
        ];

        // Map GARbro BGRA destinations to straight-alpha RGBA indices (B->2, G->1, R->0, A->3).
        ReadOnlySpan<int> streamMap = version == 1 ? [0, 3, 1, 2] : [0, 1, 2, 3];
        ReadOnlySpan<int> rgbaDest = version == 1 ? [3, 2, 1, 0] : [0, 1, 2, 3];

        byte[] rgba = new byte[rgbaSize];
        if (bpp == 24)
        {
            for (int i = 3; i < rgba.Length; i += 4)
                rgba[i] = 255;
        }

        long pos = 0x20;
        bool useV3Lz = version == 0 && type == 3;
        byte[] channel = new byte[planeLen];

        for (int i = 0; i < 4; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint packedLen = chSizes[streamMap[i]];
            if (packedLen == 0)
                continue;

            int decodedLen;
            if (useV3Lz)
            {
                byte[] packed = Bytes(s, pos, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                decodedLen = DecompressPlaneV3(packed, channel, c.CancellationToken);
            }
            else
            {
                Require(packedLen > 4, "Truncated CPB zlib plane.");
                byte[] packed = Bytes(s, checked(pos + 4), packedLen - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                using var z = new System.IO.Compression.ZLibStream(
                    new MemoryStream(packed, false), System.IO.Compression.CompressionMode.Decompress);
                decodedLen = 0;
                while (decodedLen < channel.Length)
                {
                    int read = z.Read(channel, decodedLen, channel.Length - decodedLen);
                    if (read == 0) break;
                    decodedLen += read;
                }
            }

            int dstOffset = rgbaDest[i];
            for (int j = 0; j < decodedLen; j++)
            {
                rgba[dstOffset] = channel[j];
                dstOffset += 4;
            }
            pos = checked(pos + packedLen);
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["cpb.version"] = version.ToString(CultureInfo.InvariantCulture),
                ["cpb.type"] = type.ToString(CultureInfo.InvariantCulture)
            })
        ]));
    }

    private static int DecompressPlaneV3(byte[] input, byte[] output, CancellationToken ct)
    {
        Bounds(0, 0x14, input.Length);
        int src1 = 0x14;
        int src2 = checked(src1 + I32(input, 4));
        int src3 = checked(src2 + I32(input, 8));
        int remaining = I32(input, 0x10);
        Require(src1 >= 0 && src2 >= src1 && src3 >= src2 && src3 <= input.Length, "Invalid CPB v3 plane offsets.");
        Require(remaining >= 0 && remaining <= output.Length, "CPB v3 plane length exceeds image bounds.");

        int dst = 0, mask = 0x80, iter = 0;
        while (remaining > 0)
        {
            if ((++iter & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();
            Require(src1 < input.Length, "Truncated CPB v3 flag stream.");
            int count;
            if ((mask & input[src1]) != 0)
            {
                Bounds(src2, 2, input.Length);
                int code = U16(input, src2);
                src2 += 2;
                count = (code >> 13) + 3;
                int dist = (code & 0x1FFF) + 1;
                Require(dist <= dst && count <= remaining, "Invalid CPB v3 back-reference.");
                for (int k = 0; k < count; k++)
                    output[dst + k] = output[dst + k - dist];
            }
            else
            {
                Require(src3 < input.Length, "Truncated CPB v3 literal stream.");
                count = input[src3++] + 1;
                Bounds(src3, count, input.Length);
                Require(count <= remaining, "CPB v3 literal run overflows plane.");
                input.AsSpan(src3, count).CopyTo(output.AsSpan(dst, count));
                src3 += count;
            }
            dst += count;
            remaining -= count;
            mask >>= 1;
            if (mask == 0)
            {
                src1++;
                mask = 0x80;
            }
        }
        return dst;
    }
}

/// <summary>CMVS <c>MSK0</c> 8-bit grayscale mask image decoder.</summary>
public sealed class CmvsMsk0ImageDecoder() : ClassicImage("image.cmvs.msk0", "CMVS MSK0", "CMVS", ".msk")
{
    private static ReadOnlySpan<byte> MskMagic => "MSK0"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x10 || s.Length < 0x10 || !Magic(s, MskMagic))
            return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(12);
        return w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension
               && s.Length >= 0x10L + (long)w * h;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x10 && Magic(s, MskMagic), "Invalid MSK0 header.");
        int w = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(w, h, c.Limits);
        byte[] gray = Bytes(s, 0x10, checked((long)w * h), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < gray.Length; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) c.CancellationToken.ThrowIfCancellationRequested();
            byte v = gray[i];
            int dp = i * 4;
            rgba[dp] = v;
            rgba[dp + 1] = v;
            rgba[dp + 2] = v;
            rgba[dp + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

/// <summary>CMVS / Purple Software <c>PB2A</c> image decoder (types 1, 2, 3, 4, and 6).</summary>
public sealed class CmvsPb2ImageDecoder() : ClassicImage("image.cmvs.pb2", "CMVS PB2A", "Purple Software", ".pb2")
{
    private const int HeaderSize = 0x20;
    private const int TailKeySize = 27;
    private static ReadOnlySpan<byte> Pb2Magic => "PB2A"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 8 && s.Length >= HeaderSize + TailKeySize && Magic(s, Pb2Magic);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= HeaderSize + TailKeySize && Magic(s, Pb2Magic), "Invalid PB2A header.");
        byte[] input = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        int keyBase = input.Length - TailKeySize;
        byte k24 = input[keyBase + 24];
        byte k25 = input[keyBase + 25];
        for (int i = 8; i < HeaderSize; i += 2)
        {
            input[i] = unchecked((byte)((input[i] ^ k24) - input[keyBase + i - 8]));
            input[i + 1] = unchecked((byte)((input[i + 1] ^ k25) - input[keyBase + i - 7]));
        }

        int type = U16(input, 0x10);
        int width = Size(U16(input, 0x12), c.Limits.MaxImageDimension);
        int height = Size(U16(input, 0x14), c.Limits.MaxImageDimension);
        int bpp = U16(input, 0x16);
        int offset1 = I32(input, 0x18);
        int offset2 = I32(input, 0x1C);
        Require(width > 0 && height > 0, "Invalid PB2A dimensions.");
        int rgbaSize = Pixels(width, height, c.Limits);

        if (type is 5 or 7 || type is < 1 or > 6)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"PB2A v{type} images are not supported.");

        bool hasAlpha = bpp == 32 || type is 4 or 6;
        int pixelSize = hasAlpha ? 4 : bpp / 8;
        Require(pixelSize is 3 or 4, $"Unsupported PB2A bit depth {bpp}.");
        int stride = checked(width * pixelSize);

        byte[] bgra = type switch
        {
            1 => UnpackV1(input, width, height, pixelSize, stride, offset1, offset2, c.CancellationToken),
            2 => UnpackV2(input, width, height, pixelSize, stride, offset1, offset2, c.Limits, c.CancellationToken),
            3 or 4 => PurplePb3ImageDecoder.UnpackJbpAt(
                input, HeaderSize, offset1, width, height, type == 4 ? 32 : bpp, rgbaSize, c.Limits, c.CancellationToken),
            6 => UnpackV6(input, width, height, c.CancellationToken),
            _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"PB2A v{type} images are not supported.")
        };

        int outChannels = type is 3 or 4 or 6 ? 4 : pixelSize;
        bool writeAlpha = hasAlpha;
        byte[] rgba = new byte[rgbaSize];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0 && y > 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = y * width * outChannels;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
                Bgra(bgra.AsSpan(srcRow + x * outChannels, outChannels), rgba.AsSpan(dstRow + x * 4, 4), writeAlpha ? 4 : 3);
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["pb2.type"] = type.ToString(CultureInfo.InvariantCulture),
                ["pb2.bpp"] = bpp.ToString(CultureInfo.InvariantCulture)
            })
        ]));
    }

    private static byte[] UnpackV1(
        byte[] input, int width, int height, int pixelSize, int stride, int offset1, int offset2, CancellationToken ct)
    {
        int total = checked(stride * height);
        byte[] blocks = new byte[total];
        byte[] frame = new byte[0x800];
        PurplePb3ImageDecoder.LzssUnpackInternal(input, offset1, offset2, blocks, total, frame, ct);

        byte[] output = new byte[total];
        int wBlocks = (width + 7) / 8;
        int hBlocks = (height + 7) / 8;
        int src = 0;
        for (int ch = 0; ch < pixelSize; ch++)
        {
            ct.ThrowIfCancellationRequested();
            int dst = ch;
            for (int by = 0; by < hBlocks; by++)
            {
                int bh = Math.Min(8, height - by * 8);
                int dstRow = dst;
                for (int bx = 0; bx < wBlocks; bx++)
                {
                    int bw = Math.Min(8, width - bx * 8);
                    int dstPx = dstRow;
                    for (int i = 0; i < bh; i++)
                    {
                        for (int j = 0; j < bw; j++)
                            output[dstPx + j * pixelSize] = blocks[src++];
                        dstPx += stride;
                    }
                    dstRow += 8 * pixelSize;
                }
                dst += stride * 8;
            }
        }
        return output;
    }

    private static byte[] UnpackV2(
        byte[] input, int width, int height, int pixelSize, int stride, int offset1, int offset2,
        ResourceLimits limits, CancellationToken ct)
    {
        // A two-byte LZSS match yields at most 34 bytes, so no valid stream expands further.
        const long maxExpansion = 17;
        byte[] output = new byte[checked(stride * height)];
        byte[] frame = new byte[0x800];
        byte[]? blockData = null;
        int wBlocks = (width + 7) / 8;
        int hBlocks = (height + 7) / 8;
        int ctlOffset = checked(offset1 + pixelSize * 4);
        int dataOffset = checked(offset2 + pixelSize * 4);

        for (int ch = 0; ch < pixelSize; ch++)
        {
            ct.ThrowIfCancellationRequested();
            Bounds(ctlOffset, 12, input.Length);
            int flagLen = I32(input, ctlOffset);
            int solidLen = I32(input, ctlOffset + 4);
            int unpackedSize = I32(input, ctlOffset + 8);
            Require(flagLen >= 0 && solidLen >= 0 && unpackedSize >= 0, "Invalid PB2A v2 channel lengths.");
            if (unpackedSize > 0)
            {
                Bounds(dataOffset, 1, input.Length);
                Require(unpackedSize <= (input.Length - dataOffset) * maxExpansion, "PB2A v2 block size exceeds its data.");
                Size(unpackedSize, limits.MaxMemoryCacheBytes);
            }

            int bitSrc = checked(ctlOffset + flagLen + solidLen + 12);
            if (blockData is null || blockData.Length < unpackedSize)
                blockData = new byte[unpackedSize];
            if (unpackedSize > 0)
                PurplePb3ImageDecoder.LzssUnpackInternal(input, bitSrc, dataOffset, blockData, unpackedSize, frame, ct);

            int flagPos = checked(ctlOffset + 12);
            int solidPos = checked(flagPos + flagLen);
            int blockSrc = 0;
            byte bitMask = 0x80;
            int dstBlock = ch;
            for (int by = 0; by < hBlocks; by++)
            {
                int bh = Math.Min(8, height - by * 8);
                int dstRow = dstBlock;
                for (int bx = 0; bx < wBlocks; bx++)
                {
                    int bw = Math.Min(8, width - bx * 8);
                    if (bitMask == 0)
                    {
                        flagPos++;
                        bitMask = 0x80;
                    }
                    Require(flagPos < input.Length, "Truncated PB2A v2 block flags.");
                    int dstPx = dstRow;
                    if ((bitMask & input[flagPos]) != 0)
                    {
                        Require(solidPos < input.Length, "Truncated PB2A v2 solid fill byte.");
                        byte b = input[solidPos++];
                        for (int i = 0; i < bh; i++)
                        {
                            for (int j = 0; j < bw; j++)
                                output[dstPx + j * pixelSize] = b;
                            dstPx += stride;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < bh; i++)
                        {
                            for (int j = 0; j < bw; j++)
                            {
                                Require(blockSrc < unpackedSize, "PB2A v2 block data exhausted.");
                                output[dstPx + j * pixelSize] = blockData[blockSrc++];
                            }
                            dstPx += stride;
                        }
                    }
                    dstRow += 8 * pixelSize;
                    bitMask >>= 1;
                }
                dstBlock += stride * 8;
            }

            Bounds(offset1 + ch * 4, 4, input.Length);
            Bounds(offset2 + ch * 4, 4, input.Length);
            ctlOffset = checked(ctlOffset + I32(input, offset1 + ch * 4));
            dataOffset = checked(dataOffset + I32(input, offset2 + ch * 4));
        }

        return output;
    }

    private static byte[] UnpackV6(byte[] input, int width, int height, CancellationToken ct)
    {
        int planeLen = checked(width * height);
        int nul = Array.IndexOf<byte>(input, 0, 0x24);
        Require(nul >= 0x24, "Invalid PB2A v6 header terminator.");
        int src = (nul + 4) & ~3;
        Bounds(src, 0x20, input.Length);

        byte[][] channels = new byte[4][];
        byte[] frame = new byte[0x800];
        for (int i = 0; i < 4; i++)
        {
            ct.ThrowIfCancellationRequested();
            channels[i] = new byte[planeLen];
            int bitSrc = checked(src + 0x20 + I32(input, src + i * 8));
            int dataSrc = checked(src + 0x20 + I32(input, src + i * 8 + 4));
            PurplePb3ImageDecoder.LzssUnpackInternal(input, bitSrc, dataSrc, channels[i], planeLen, frame, ct);
        }

        byte[] output = new byte[checked(planeLen * 4)];
        for (int i = 0; i < planeLen; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            byte a = channels[3][i];
            byte r = (byte)(channels[2][i] ^ a);
            byte g = (byte)(channels[1][i] ^ r);
            byte b = (byte)(channels[0][i] ^ g);
            int dp = i * 4;
            output[dp] = b;
            output[dp + 1] = g;
            output[dp + 2] = r;
            output[dp + 3] = a;
        }
        return output;
    }
}

/// <summary>RealLive / AVG32 <c>PDT10</c> and <c>PDT11</c> LZSS image decoder.</summary>
public sealed class RealLivePdtImageDecoder() : ClassicImage("image.reallive.pdt", "RealLive PDT", "RealLive", ".pdt")
{
    private static ReadOnlySpan<byte> PdtMagic => "PDT1"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x20 || s.Length < 0x20 || !Magic(s, PdtMagic))
            return false;
        byte ver = s.ReadUInt8(4);
        uint w = s.ReadUInt32LE(0x0C);
        uint h = s.ReadUInt32LE(0x10);
        return ver is (byte)'0' or (byte)'1'
               && w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x20 && Magic(s, PdtMagic), "Invalid PDT1 header.");
        int version = s.ReadUInt8(4) - '0';
        Require(version is 0 or 1, $"Unsupported PDT1 version {version}.");
        int w = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x10), c.Limits.MaxImageDimension);
        uint alphaOff = s.ReadUInt32LE(0x1C);
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);

        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];

        if (version == 0)
        {
            byte[] bgrx = new byte[rgbaSize];
            int src = 0x20, dst = 0, bits = 0, mask = 0, iter = 0;
            while (dst < bgrx.Length)
            {
                if ((++iter & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                mask >>= 1;
                if (mask == 0)
                {
                    Require(src < data.Length, "Truncated PDT10 flag stream.");
                    bits = data[src++];
                    mask = 0x80;
                }
                if ((bits & mask) != 0)
                {
                    Bounds(src, 3, data.Length);
                    bgrx[dst] = data[src++];
                    bgrx[dst + 1] = data[src++];
                    bgrx[dst + 2] = data[src++];
                    dst += 4;
                }
                else
                {
                    Bounds(src, 2, data.Length);
                    int code = U16(data, src);
                    src += 2;
                    int count = (1 + (code & 0xF)) * 4;
                    int dist = (1 + (code >> 4)) * 4;
                    Require(dist <= dst && count <= bgrx.Length - dst, "Invalid PDT10 LZ match.");
                    for (int k = 0; k < count; k++, dst++)
                        bgrx[dst] = bgrx[dst - dist];
                }
            }

            byte[]? alpha = alphaOff != 0 ? UnpackAlpha8(data, (int)alphaOff, pixelCount, c.CancellationToken) : null;
            for (int i = 0; i < pixelCount; i++)
            {
                int p = i * 4;
                rgba[p] = bgrx[p + 2];
                rgba[p + 1] = bgrx[p + 1];
                rgba[p + 2] = bgrx[p];
                rgba[p + 3] = alpha is not null ? alpha[i] : (byte)255;
            }
        }
        else
        {
            Bounds(0x20, 0x440, data.Length);
            Span<int> offsets = stackalloc int[16];
            for (int i = 0; i < 16; i++)
                offsets[i] = I32(data, 0x420 + i * 4);

            byte[] indices = new byte[pixelCount];
            int src = 0x460, dst = 0, bits = 0, mask = 0, iter = 0;
            while (dst < indices.Length)
            {
                if ((++iter & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                mask >>= 1;
                if (mask == 0)
                {
                    Require(src < data.Length, "Truncated PDT11 flag stream.");
                    bits = data[src++];
                    mask = 0x80;
                }
                if ((bits & mask) != 0)
                {
                    Require(src < data.Length, "Truncated PDT11 literal stream.");
                    indices[dst++] = data[src++];
                }
                else
                {
                    Require(src < data.Length, "Truncated PDT11 match byte.");
                    int code = data[src++];
                    int count = Math.Min(2 + (code >> 4), indices.Length - dst);
                    int dist = offsets[code & 0xF];
                    Require(dist > 0, "Invalid PDT11 match distance.");
                    if (dst < dist)
                    {
                        int gap = Math.Min(dist - dst, count);
                        dst += gap;
                        count -= gap;
                    }
                    for (int k = 0; k < count; k++, dst++)
                        indices[dst] = indices[dst - dist];
                }
            }

            byte[]? alpha = alphaOff != 0 ? UnpackAlpha8(data, (int)alphaOff, pixelCount, c.CancellationToken) : null;
            for (int i = 0; i < pixelCount; i++)
            {
                int cp = 0x20 + indices[i] * 4;
                int dp = i * 4;
                rgba[dp] = data[cp + 2];
                rgba[dp + 1] = data[cp + 1];
                rgba[dp + 2] = data[cp];
                rgba[dp + 3] = alpha is not null ? alpha[i] : (byte)255;
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["pdt.version"] = $"PDT1{version}"
            })
        ]));
    }

    private static byte[] UnpackAlpha8(byte[] data, int src, int pixelCount, CancellationToken ct)
    {
        Require(src >= 0 && src <= data.Length, "Invalid PDT alpha offset.");
        byte[] output = new byte[pixelCount];
        int dst = 0, bits = 0, mask = 0, iter = 0;
        while (dst < pixelCount)
        {
            if ((++iter & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                Require(src < data.Length, "Truncated PDT alpha flag stream.");
                bits = data[src++];
                mask = 0x80;
            }
            if ((bits & mask) != 0)
            {
                Require(src < data.Length, "Truncated PDT alpha literal.");
                output[dst++] = data[src++];
            }
            else
            {
                Bounds(src, 2, data.Length);
                int count = 2 + data[src++];
                int dist = 1 + data[src++];
                Require(dist <= dst && count <= pixelCount - dst, "Invalid PDT alpha LZ match.");
                for (int k = 0; k < count; k++, dst++)
                    output[dst] = output[dst - dist];
            }
        }
        return output;
    }
}

/// <summary>Leaf <c>LEAFCODE</c> 16-color LZSS image decoder.</summary>
public sealed class LeafLfgImageDecoder() : ClassicImage("image.leaf.lfg", "Leaf LFG", "Leaf", ".lfg")
{
    private static ReadOnlySpan<byte> LfgMagic => "LEAFCODE"u8;

    private static ReadOnlySpan<byte> ColorMap =>
    [
        0x00, 0x01, 0x10, 0x11, 0x02, 0x03, 0x12, 0x13, 0x20, 0x21, 0x30, 0x31, 0x22, 0x23, 0x32, 0x33,
        0x04, 0x05, 0x14, 0x15, 0x06, 0x07, 0x16, 0x17, 0x24, 0x25, 0x34, 0x35, 0x26, 0x27, 0x36, 0x37,
        0x40, 0x41, 0x50, 0x51, 0x42, 0x43, 0x52, 0x53, 0x60, 0x61, 0x70, 0x71, 0x62, 0x63, 0x72, 0x73,
        0x44, 0x45, 0x54, 0x55, 0x46, 0x47, 0x56, 0x57, 0x64, 0x65, 0x74, 0x75, 0x66, 0x67, 0x76, 0x77,
        0x08, 0x09, 0x18, 0x19, 0x0A, 0x0B, 0x1A, 0x1B, 0x28, 0x29, 0x38, 0x39, 0x2A, 0x2B, 0x3A, 0x3B,
        0x0C, 0x0D, 0x1C, 0x1D, 0x0E, 0x0F, 0x1E, 0x1F, 0x2C, 0x2D, 0x3C, 0x3D, 0x2E, 0x2F, 0x3E, 0x3F,
        0x48, 0x49, 0x58, 0x59, 0x4A, 0x4B, 0x5A, 0x5B, 0x68, 0x69, 0x78, 0x79, 0x6A, 0x6B, 0x7A, 0x7B,
        0x4C, 0x4D, 0x5C, 0x5D, 0x4E, 0x4F, 0x5E, 0x5F, 0x6C, 0x6D, 0x7C, 0x7D, 0x6E, 0x6F, 0x7E, 0x7F,
        0x80, 0x81, 0x90, 0x91, 0x82, 0x83, 0x92, 0x93, 0xA0, 0xA1, 0xB0, 0xB1, 0xA2, 0xA3, 0xB2, 0xB3,
        0x84, 0x85, 0x94, 0x95, 0x86, 0x87, 0x96, 0x97, 0xA4, 0xA5, 0xB4, 0xB5, 0xA6, 0xA7, 0xB6, 0xB7,
        0xC0, 0xC1, 0xD0, 0xD1, 0xC2, 0xC3, 0xD2, 0xD3, 0xE0, 0xE1, 0xF0, 0xF1, 0xE2, 0xE3, 0xF2, 0xF3,
        0xC4, 0xC5, 0xD4, 0xD5, 0xC6, 0xC7, 0xD6, 0xD7, 0xE4, 0xE5, 0xF4, 0xF5, 0xE6, 0xE7, 0xF6, 0xF7,
        0x88, 0x89, 0x98, 0x99, 0x8A, 0x8B, 0x9A, 0x9B, 0xA8, 0xA9, 0xB8, 0xB9, 0xAA, 0xAB, 0xBA, 0xBB,
        0x8C, 0x8D, 0x9C, 0x9D, 0x8E, 0x8F, 0x9E, 0x9F, 0xAC, 0xAD, 0xBC, 0xBD, 0xAE, 0xAF, 0xBE, 0xBF,
        0xC8, 0xC9, 0xD8, 0xD9, 0xCA, 0xCB, 0xDA, 0xDB, 0xE8, 0xE9, 0xF8, 0xF9, 0xEA, 0xEB, 0xFA, 0xFB,
        0xCC, 0xCD, 0xDC, 0xDD, 0xCE, 0xCF, 0xDE, 0xDF, 0xEC, 0xED, 0xFC, 0xFD, 0xEE, 0xEF, 0xFE, 0xFF
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x30 || s.Length < 0x30 || !Magic(s, LfgMagic))
            return false;
        int x1 = s.ReadInt16LE(0x20), y1 = s.ReadInt16LE(0x22);
        int x2 = s.ReadInt16LE(0x24), y2 = s.ReadInt16LE(0x26);
        int imgSize = s.ReadInt32LE(0x2C);
        return x2 >= x1 && y2 >= y1 && imgSize > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x30 && Magic(s, LfgMagic), "Invalid LFG header.");
        byte[] header = Bytes(s, 0, 0x30, 0x30, c.CancellationToken);
        int x1 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x20));
        int y1 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x22));
        int x2 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x24));
        int y2 = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(0x26));
        Require(x2 >= x1 && y2 >= y1, "Invalid LFG bounds.");

        int w = Size(checked((long)(x2 - x1 + 1) * 8), c.Limits.MaxImageDimension);
        int h = Size(checked((long)(y2 - y1 + 1)), c.Limits.MaxImageDimension);
        byte mode = header[0x28];
        byte keyColor = header[0x29];
        int length = Size(I32(header, 0x2C), c.Limits.MaxDecodedImageBytes);
        int rgbaSize = Pixels(w, h, c.Limits);
        int stride = w / 2;
        int packed4Len = checked(stride * h);
        Require(length <= packed4Len, "LFG image length exceeds dimensions.");

        Span<byte> pal = stackalloc byte[16 * 4];
        Span<byte> colorData = stackalloc byte[0x30];
        for (int i = 0; i < 0x18; i++)
        {
            byte b = header[8 + i];
            colorData[i * 2] = (byte)((b >> 4) * 0x11);
            colorData[i * 2 + 1] = (byte)((b & 0x0F) * 0x11);
        }
        for (int i = 0; i < 16; i++)
        {
            pal[i * 4] = colorData[i * 3];
            pal[i * 4 + 1] = colorData[i * 3 + 1];
            pal[i * 4 + 2] = colorData[i * 3 + 2];
            pal[i * 4 + 3] = i == keyColor ? (byte)0 : (byte)255;
        }

        byte[] input = Bytes(s, 0x30, s.Length - 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] packed4 = new byte[packed4Len];
        byte[] frame = new byte[0x1000];
        int framePos = 0xFEE, dst = 0, x = 0, y = 0, produced = 0, src = 0, ctl = 0, mask = 0, iter = 0;

        void Advance()
        {
            if (mode == 1)
            {
                dst++;
                if (++x >= stride)
                {
                    x = 0;
                    dst = ++y * stride;
                }
            }
            else
            {
                dst += stride;
                if (++y >= h)
                {
                    y = 0;
                    dst = ++x;
                }
            }
        }

        while (produced < length)
        {
            if ((++iter & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                Require(src < input.Length, "Truncated LFG control byte.");
                ctl = input[src++];
                mask = 0x80;
            }
            if ((ctl & mask) != 0)
            {
                Require(src < input.Length, "Truncated LFG literal byte.");
                byte color = ColorMap[input[src++]];
                frame[framePos++ & 0xFFF] = color;
                packed4[dst] = color;
                Advance();
                produced++;
            }
            else
            {
                Bounds(src, 2, input.Length);
                int code = U16(input, src);
                src += 2;
                int count = (code & 0xF) + 3;
                int off = code >> 4;
                while (count-- > 0 && produced < length)
                {
                    byte color = frame[off++ & 0xFFF];
                    frame[framePos++ & 0xFFF] = color;
                    packed4[dst] = color;
                    Advance();
                    produced++;
                }
            }
        }

        byte[] rgba = new byte[rgbaSize];
        for (int row = 0; row < h; row++)
        {
            if ((row & 63) == 0 && row > 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = row * stride;
            int dstRow = row * w * 4;
            for (int col = 0; col < stride; col++)
            {
                byte b = packed4[srcRow + col];
                int hi = (b >> 4) * 4;
                int lo = (b & 0x0F) * 4;
                int dp = dstRow + col * 8;
                pal.Slice(hi, 4).CopyTo(rgba.AsSpan(dp, 4));
                pal.Slice(lo, 4).CopyTo(rgba.AsSpan(dp + 4, 4));
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, h, rgba) { OffsetX = x1, OffsetY = y1 }
        ]));
    }
}

/// <summary>QLIE <c>ABMP6\0</c> wrapper image decoder (embedded PNG/JPEG/BMP).</summary>
public sealed class QlieAbmpImageDecoder() : ClassicImage("image.qlie.abmp", "QLIE ABMP6", "QLIE", ".b")
{
    private static ReadOnlySpan<byte> AbmpMagic => "ABMP6\0"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x10 || s.Length < 0x18 || !Magic(s, AbmpMagic))
            return false;
        long dataOff = s.ReadUInt32LE(0x0C) + 0x10L;
        if (dataOff + 8 > s.Length || dataOff + 8 > limits.MaxProbeBytes)
            return false;
        Span<byte> sig = stackalloc byte[4];
        s.ReadExactlyAt(dataOff + 4, sig);
        return (sig[0] == 0x89 && sig[1] == 0x50 && sig[2] == 0x4E && sig[3] == 0x47)
               || (sig[0] == 0xFF && sig[1] == 0xD8 && sig[2] == 0xFF)
               || (sig[0] == (byte)'B' && sig[1] == (byte)'M');
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x18 && Magic(s, AbmpMagic), "Invalid ABMP6 header.");
        long dataOff = checked(s.ReadUInt32LE(0x0C) + 0x10L);
        Bounds(dataOff, 8, s.Length);
        uint dataSize = s.ReadUInt32LE(dataOff);
        long imgStart = dataOff + 4;
        Span<byte> sig = stackalloc byte[2];
        s.ReadExactlyAt(imgStart, sig);
        if (sig[0] == (byte)'B' && sig[1] == (byte)'M')
        {
            Bounds(imgStart, 6, s.Length);
            dataSize = s.ReadUInt32LE(imgStart + 2);
        }
        byte[] payload = Bytes(s, imgStart, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

/// <summary>Artemis / SALA ONE <c>IPG0</c> raw RGBA8888 image decoder.</summary>
public sealed class ArtemisIpgImageDecoder() : ClassicImage("image.artemis.ipg", "Artemis IPG0", "Artemis", ".ipg")
{
    private static ReadOnlySpan<byte> IpgMagic => "IPG0"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 12 || s.Length < 12 || !Magic(s, IpgMagic))
            return false;
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        return w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension
               && s.Length >= 12L + (long)w * h * 4;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 12 && Magic(s, IpgMagic), "Invalid IPG0 header.");
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(w, h, c.Limits);
        byte[] rgba = Bytes(s, 12, rgbaSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
