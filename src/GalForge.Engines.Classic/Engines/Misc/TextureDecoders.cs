// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

public sealed class QoiImageDecoder() : ClassicImage("image.qoi", "Quite OK Image", "QOI", ".qoi")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("qoif"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 23 && limits.MaxProbeBytes >= 14 && Magic(s, "qoif"u8)
        && s.ReadUInt32BE(4) > 0 && s.ReadUInt32BE(8) > 0 && s.ReadUInt8(12) is 3 or 4 && s.ReadUInt8(13) <= 1;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var bytes = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (w, h, rgba) = ClassicWave4Helper.DecodeQoi(bytes, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// Khronos KTX1 texture (MAGIC, supports BC1/BC2/BC3 + uncompressed 8-bit formats)
public sealed class KtxImageDecoder()
    : ClassicImage("image.khronos.ktx", "Khronos KTX1 Texture", "Khronos", ".ktx")
{
    private static ReadOnlySpan<byte> Ktx1Magic =>
        [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x31, 0x31, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Ktx1Magic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 68 || l.MaxProbeBytes < 64 || !Magic(s, Ktx1Magic)) return false;
        if (!TryParseHeader(s, l, out var h)) return false;
        return IsSupportedFormat(h.GlType, h.GlFormat, h.GlInternalFormat, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 68 && Magic(s, Ktx1Magic), "Invalid KTX1 signature.");
        Require(TryParseHeader(s, c.Limits, out var h), "Invalid KTX1 header.");
        if (!IsSupportedFormat(h.GlType, h.GlFormat, h.GlInternalFormat, out uint dxtFourCc, out int bpp))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                $"Unsupported KTX1 format (glType=0x{h.GlType:X}, glInternal=0x{h.GlInternalFormat:X}).");

        long mipOffset = checked(64L + h.BytesOfKeyValueData);
        Bounds(mipOffset, 4, s.Length);
        uint imageSize = ReadU32(s, mipOffset, h.BigEndian);
        long dataOffset = mipOffset + 4;
        Bounds(dataOffset, imageSize, s.Length);
        int width = (int)h.Width, height = (int)h.Height;
        int rgbaLen = Pixels(width, height, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        byte[] tex = Bytes(s, dataOffset, imageSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        if (dxtFourCc != 0)
        {
            DdsImageDecoder.DecodeDxtBlocksInternal(tex, 0, width, height, dxtFourCc, rgba, c.CancellationToken);
        }
        else
        {
            int stride = (checked(width * bpp) + 3) & ~3;
            Require((long)stride * height <= tex.Length, "KTX1 pixel data is truncated.");
            bool swapRb = h.GlFormat is 0x80E0 or 0x80E1;
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                int srcRow = y * stride;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int sp = srcRow + x * bpp;
                    int dp = dstRow + x * 4;
                    switch (bpp)
                    {
                        case 1:
                            rgba[dp] = rgba[dp + 1] = rgba[dp + 2] = tex[sp];
                            rgba[dp + 3] = 255;
                            break;
                        case 2:
                            if (h.GlFormat == 0x190A)
                            {
                                rgba[dp] = rgba[dp + 1] = rgba[dp + 2] = tex[sp];
                                rgba[dp + 3] = tex[sp + 1];
                            }
                            else
                            {
                                rgba[dp] = tex[sp];
                                rgba[dp + 1] = tex[sp + 1];
                                rgba[dp + 2] = 0;
                                rgba[dp + 3] = 255;
                            }
                            break;
                        case 3:
                            rgba[dp] = swapRb ? tex[sp + 2] : tex[sp];
                            rgba[dp + 1] = tex[sp + 1];
                            rgba[dp + 2] = swapRb ? tex[sp] : tex[sp + 2];
                            rgba[dp + 3] = 255;
                            break;
                        case 4:
                            rgba[dp] = swapRb ? tex[sp + 2] : tex[sp];
                            rgba[dp + 1] = tex[sp + 1];
                            rgba[dp + 2] = swapRb ? tex[sp] : tex[sp + 2];
                            rgba[dp + 3] = tex[sp + 3];
                            break;
                    }
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private readonly record struct KtxHeader(bool BigEndian, uint GlType, uint GlFormat, uint GlInternalFormat,
        uint Width, uint Height, uint BytesOfKeyValueData);

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out KtxHeader h)
    {
        h = default;
        byte[] hdr = s.ReadBytesAt(0, 64);
        uint endian = U32(hdr, 12);
        bool be;
        if (endian == 0x04030201u) be = false;
        else if (endian == 0x01020304u) be = true;
        else return false;
        uint ReadField(int off) => be
            ? BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(off, 4))
            : U32(hdr, off);
        uint glType = ReadField(16);
        uint glFormat = ReadField(24);
        uint glInternal = ReadField(28);
        uint width = ReadField(36);
        uint height = ReadField(40);
        uint kvBytes = ReadField(60);
        if (width == 0 || height == 0 || width > l.MaxImageDimension || height > l.MaxImageDimension) return false;
        if ((ulong)width * height * 4UL > (ulong)l.MaxDecodedImageBytes) return false;
        if (64L + kvBytes + 4L > s.Length) return false;
        h = new(be, glType, glFormat, glInternal, width, height, kvBytes);
        return true;
    }

    private static uint ReadU32(IBinarySource s, long offset, bool bigEndian)
    {
        byte[] buf = s.ReadBytesAt(offset, 4);
        return bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(buf) : U32(buf, 0);
    }

    private static bool IsSupportedFormat(uint glType, uint glFormat, uint glInternal, out uint dxtFourCc, out int bpp)
    {
        dxtFourCc = 0;
        bpp = 0;
        if (glType == 0)
        {
            dxtFourCc = glInternal switch
            {
                0x83F0 or 0x83F1 or 0x8C4C or 0x8C4D => 0x31545844u, // DXT1 / BC1
                0x83F2 or 0x8C4E => 0x33545844u,                     // DXT3 / BC2
                0x83F3 or 0x8C4F => 0x35545844u,                     // DXT5 / BC3
                _ => 0u
            };
            return dxtFourCc != 0;
        }
        if (glType != 0x1401) return false; // GL_UNSIGNED_BYTE
        bpp = glFormat switch
        {
            0x1903 or 0x1909 => 1,
            0x8227 or 0x190A => 2,
            0x1907 or 0x80E0 => 3,
            0x1908 or 0x80E1 => 4,
            _ => 0
        };
        return bpp > 0;
    }
}
