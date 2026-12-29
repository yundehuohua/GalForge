// Format references: GARbro-Mod ArcFormats/Kaguya/ImageAP.cs and ImageAO.cs (MIT, morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for KaGuYa script engine raw bitmap formats:
/// <c>AP-0</c>, <c>AP-2</c>, <c>AP-3</c>, <c>AP</c>, and <c>AO</c>.
/// </summary>
public sealed class KaguyaApImageDecoder()
    : ClassicImage("image.kaguya.ap", "KaGuYa AP", "KaGuYa", ".alp", ".bg_", ".cg_", ".cgw", ".sp_", ".aps", ".prs")
{
    private const int MaxKaguyaDimension = 0x8000;

    private enum ApKind { None, Ap0, Ap2, Ap3, Ap, Ao }

    private readonly record struct ApHeader(
        ApKind Kind,
        int HeaderSize,
        int Width,
        int Height,
        int Bpp,
        int OffsetX,
        int OffsetY);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        TryParseHeader(s, limits, out _);

    private static bool TryParseHeader(IBinarySource s, ResourceLimits limits, out ApHeader header)
    {
        header = default;
        if (limits.MaxProbeBytes < 12 || s.Length < 12)
            return false;

        int maxDim = Math.Min(MaxKaguyaDimension, limits.MaxImageDimension);
        byte b0 = s.ReadUInt8(0);
        byte b1 = s.ReadUInt8(1);
        if (b0 != (byte)'A' || b1 is not ((byte)'P' or (byte)'O'))
            return false;

        if (b1 == (byte)'P' && s.ReadUInt8(2) == (byte)'-')
        {
            byte ver = s.ReadUInt8(3);
            if (ver == (byte)'0')
            {
                int w = s.ReadInt32LE(4);
                int h = s.ReadInt32LE(8);
                if (w <= 0 || h <= 0 || w > maxDim || h > maxDim)
                    return false;
                if (s.Length < 12L + (long)w * h)
                    return false;
                header = new ApHeader(ApKind.Ap0, 12, w, h, 8, 0, 0);
                return true;
            }

            if (ver is (byte)'2' or (byte)'3')
            {
                if (limits.MaxProbeBytes < 24 || s.Length < 24)
                    return false;
                int ox = s.ReadInt32LE(4);
                int oy = s.ReadInt32LE(8);
                int w = s.ReadInt32LE(12);
                int h = s.ReadInt32LE(16);
                int bpp = ver == (byte)'2' ? 32 : s.ReadInt32LE(20);
                if (w <= 0 || h <= 0 || w > maxDim || h > maxDim || bpp is not (8 or 24 or 32))
                    return false;
                if (s.Length < 24L + (long)w * h * (bpp / 8))
                    return false;
                header = new ApHeader(ver == (byte)'2' ? ApKind.Ap2 : ApKind.Ap3, 24, w, h, bpp, ox, oy);
                return true;
            }
        }

        if (b1 == (byte)'P')
        {
            uint w = s.ReadUInt32LE(2);
            uint h = s.ReadUInt32LE(6);
            int bpp = s.ReadUInt16LE(10);
            if (w == 0 || h == 0 || w > (uint)maxDim || h > (uint)maxDim || bpp is not (24 or 32))
                return false;
            if (s.Length != 12L + (long)w * h * 4)
                return false;
            header = new ApHeader(ApKind.Ap, 12, (int)w, (int)h, 32, 0, 0);
            return true;
        }

        if (limits.MaxProbeBytes < 20 || s.Length < 20)
            return false;
        {
            uint w = s.ReadUInt32LE(2);
            uint h = s.ReadUInt32LE(6);
            int bpp = s.ReadUInt16LE(10);
            int ox = s.ReadInt32LE(12);
            int oy = s.ReadInt32LE(16);
            if (w == 0 || h == 0 || w > (uint)maxDim || h > (uint)maxDim || bpp is not (24 or 32))
                return false;
            if (s.Length != 20L + (long)w * h * 4)
                return false;
            header = new ApHeader(ApKind.Ao, 20, (int)w, (int)h, 32, ox, oy);
            return true;
        }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out ApHeader header), "Invalid KaGuYa AP/AO header.");
        int rgbaSize = Pixels(header.Width, header.Height, c.Limits);
        int channels = header.Bpp / 8;
        int srcStride = checked(header.Width * channels);
        int rawBytes = Size(checked((long)srcStride * header.Height), c.Limits.MaxDecodedImageBytes);
        byte[] raw = Bytes(s, header.HeaderSize, rawBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];

        for (int y = 0; y < header.Height; y++)
        {
            if ((y & 63) == 0 && y > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            // All AP/AO variants store scanlines bottom-up.
            int srcRow = (header.Height - 1 - y) * srcStride;
            int dstRow = y * header.Width * 4;
            if (channels == 1)
            {
                for (int x = 0; x < header.Width; x++)
                {
                    byte v = raw[srcRow + x];
                    int d = dstRow + x * 4;
                    rgba[d] = v;
                    rgba[d + 1] = v;
                    rgba[d + 2] = v;
                    rgba[d + 3] = 255;
                }
            }
            else
            {
                for (int x = 0; x < header.Width; x++)
                    Bgra(raw.AsSpan(srcRow + x * channels, channels), rgba.AsSpan(dstRow + x * 4, 4), channels);
            }
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["kaguya.variant"] = header.Kind.ToString(),
            ["kaguya.bpp"] = header.Bpp.ToString(CultureInfo.InvariantCulture)
        };
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(header.Width, header.Height, rgba, metadata: metadata)
            {
                OffsetX = header.OffsetX,
                OffsetY = header.OffsetY
            }
        ]));
    }
}
