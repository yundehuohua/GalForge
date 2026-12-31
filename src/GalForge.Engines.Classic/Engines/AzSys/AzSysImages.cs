// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// AZSys/ImageCPB.cs, ImageTYP1.cs
using System.Globalization;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

/// <summary>AZ System <c>CPB\x1a</c> 4-plane zlib / custom-LZ image decoder.</summary>
public sealed class AzSysCpbImageDecoder() : ClassicImage("image.azsys.cpb", "AZ System CPB", "AZ System", ".cpb")
{
    private static ReadOnlySpan<byte> CpbMagic => "CPB\x1A"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(CpbMagic);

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

public sealed class AzSysTyp1ImageDecoder() : ClassicImage("image.azsys.typ1", "AZ System TYP1", "AZ System", ".cpb", ".typ1")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TYP1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x0E || s.Length < 0x0E || !Magic(s, "TYP1"u8)) return false;
        int bpp = s.ReadUInt8(4);
        int w = s.ReadUInt16LE(6), h = s.ReadUInt16LE(8);
        return bpp is 8 or 24 or 32 && w > 0 && h > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] raw = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int bpp = raw[4];
        bool hasPalFlag = raw[5] != 0;
        int w = U16(raw, 6), h = U16(raw, 8);
        int outBytes = Pixels(w, h, c.Limits);
        uint packedSize = U32(raw, 0x0A);
        uint palSize = bpp == 8 ? 0x400u : 0u;
        bool singleStream = (long)packedSize + palSize + 0x0E == raw.Length;
        bool hasPal = singleStream ? palSize > 0 : hasPalFlag && bpp == 8;

        byte[]? pal = null;
        if (hasPal)
        {
            int pOff = singleStream ? 0x0E : 0x1E;
            Bounds(pOff, 0x400, raw.Length);
            pal = raw.AsSpan(pOff, 0x400).ToArray();
        }

        if (singleStream)
        {
            int dataOff = hasPal ? 0x40E : 0x0E;
            int pxSize = bpp == 8 ? 1 : 4;
            byte[] dec = ClassicWave4Helper.ReadZlibBounded(raw, dataOff, raw.Length - dataOff, checked(w * h * pxSize), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            byte[] rgba = bpp == 8
                ? ClassicWave4Helper.Indexed8ToRgba(dec, pal!, w, h, w)
                : ClassicWave4Helper.BgraToRgba(dec, w, h, w * 4, opaque: bpp == 24);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }

        Bounds(0, 0x1E, raw.Length);
        uint[] chSizes = [U32(raw, 0x0E), U32(raw, 0x12), U32(raw, 0x16), U32(raw, 0x1A)];
        if (bpp == 8)
        {
            int dataOff = hasPal ? 0x422 : 0x22;
            byte[] dec = ClassicWave4Helper.ReadZlibBounded(raw, dataOff, raw.Length - dataOff, checked(w * h), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            byte[] rgba = hasPal
                ? ClassicWave4Helper.Indexed8ToRgba(dec, pal!, w, h, w)
                : ClassicWave4Helper.Gray8ToRgba(dec, w, h, w);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }

        byte[] bgra = new byte[outBytes];
        ReadOnlySpan<int> streamMap = [3, 2, 1, 0];
        ReadOnlySpan<int> chanMap = [3, 0, 1, 2];
        int pos = 0x1E;
        for (int i = 0; i < 4; i++)
        {
            uint len = chSizes[streamMap[i]];
            if (len == 0) continue;
            Require(len >= 4);
            Bounds(pos, len, raw.Length);
            byte[] ch = ClassicWave4Helper.ReadZlibBounded(raw, pos + 4, (int)(len - 4), checked(w * h), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            int dst = chanMap[i];
            for (int j = 0; j < ch.Length && dst < bgra.Length; j++, dst += 4)
                bgra[dst] = ch[j];
            pos += (int)len;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, ClassicWave4Helper.BgraToRgba(bgra, w, h, w * 4, opaque: bpp == 24))]));
    }
}
