// Format references: GARbro-Mod ArcFormats/CatSystem/ImageHG2.cs and ImageHG3.cs (MIT, morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for CatSystem2 <c>HG-2</c> images (versions 0x10, 0x20, and 0x25).
/// </summary>
public sealed class Hg2ImageDecoder() : ClassicImage("image.catsystem2.hg2", "HG-2", "CatSystem2", ".hg2")
{
    private static ReadOnlySpan<byte> Hg2Magic => "HG-2"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Hg2Magic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x30 || s.Length < 0x30 || !Magic(s, Hg2Magic))
            return false;
        int version = s.ReadInt32LE(8);
        int headerSize = HeaderSizeForVersion(version);
        if (headerSize == 0 || s.Length < headerSize)
            return false;
        uint w = s.ReadUInt32LE(0x0C);
        uint h = s.ReadUInt32LE(0x10);
        int bpp = s.ReadInt16LE(0x14);
        return w > 0 && h > 0 && w <= limits.MaxImageDimension && h <= limits.MaxImageDimension && bpp is 24 or 32;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 0x30 && Magic(s, Hg2Magic), "Invalid HG-2 signature.");
        int version = s.ReadInt32LE(8);
        int headerSize = HeaderSizeForVersion(version);
        Require(headerSize != 0 && s.Length >= headerSize, $"Unsupported HG-2 version 0x{version:X}.");

        int width = Size(s.ReadUInt32LE(0x0C), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(0x10), c.Limits.MaxImageDimension);
        int bpp = s.ReadInt16LE(0x14);
        int depth = s.ReadInt16LE(0x16);
        Require(bpp is 24 or 32, $"Unsupported HG-2 bit depth {bpp}.");

        long dataPacked = s.ReadUInt32LE(0x20);
        long dataUnpacked = s.ReadUInt32LE(0x24);
        long ctlPacked = s.ReadUInt32LE(0x28);
        long ctlUnpacked = s.ReadUInt32LE(0x2C);

        int canvasW = width, canvasH = height, offsetX = 0, offsetY = 0;
        if (headerSize > 0x30)
        {
            canvasW = Size(s.ReadUInt32LE(0x38), c.Limits.MaxImageDimension);
            canvasH = Size(s.ReadUInt32LE(0x3C), c.Limits.MaxImageDimension);
            offsetX = s.ReadInt32LE(0x40);
            offsetY = s.ReadInt32LE(0x44);
        }

        int channels = bpp / 8;
        int stride = checked(width * channels);
        int rawSize = Size(checked((long)stride * height), c.Limits.MaxDecodedImageBytes);
        int rgbaSize = Pixels(width, height, c.Limits);

        long maxPlanes = Math.Max((long)rawSize, 1024L);
        Size(Math.Max(dataPacked + dataUnpacked, dataUnpacked + ctlPacked + ctlUnpacked), c.Limits.MaxMemoryCacheBytes);
        byte[] literals = Inflate(Bytes(s, headerSize, dataPacked, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
            dataUnpacked, maxPlanes, allowTrailingPadding: true);
        byte[] control = Inflate(Bytes(s, checked(headerSize + dataPacked), ctlPacked, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
            ctlUnpacked, Math.Min(c.Limits.MaxMemoryCacheBytes, maxPlanes + 16L), allowTrailingPadding: true);

        var bits = new BitInput(control, control.Length * 8L);
        bool copy = bits.Take(1) != 0;
        int planeBytes = bits.Gamma(true);
        Require(planeBytes >= rawSize && planeBytes <= maxPlanes && (planeBytes & 3) == 0,
            "Invalid HG-2 plane byte count.");
        Size(dataUnpacked + ctlUnpacked + planeBytes + rawSize, c.Limits.MaxMemoryCacheBytes);

        byte[] planes = new byte[planeBytes];
        int p = 0, q = 0, runs = 0;
        while (q < planeBytes)
        {
            if ((runs++ & 0xFFF) == 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            int run = bits.Gamma(true);
            Bounds(q, run, planeBytes);
            if (copy)
            {
                Bounds(p, run, literals.Length);
                literals.AsSpan(p, run).CopyTo(planes.AsSpan(q));
                p += run;
            }
            q += run;
            copy = !copy;
        }
        Require(p == literals.Length, "HG-2 literal stream length mismatch.");

        int planeSize = planeBytes / 4;
        byte[] raw = new byte[rawSize];
        for (int i = 0; i < rawSize; i++)
        {
            if ((i & 0xFFF) == 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            int v = 0;
            for (int k = 0; k < 4; k++)
                v = (v << 2) | ((planes[k * planeSize + (i >> 2)] >> (2 * (i & 3))) & 3);
            raw[i] = unchecked((byte)((v >> 1) ^ -(v & 1)));
        }

        for (int x = channels; x < stride; x++)
            raw[x] = unchecked((byte)(raw[x] + raw[x - channels]));
        for (int i = stride; i < rawSize; i++)
        {
            if ((i & 0xFFFF) == 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            raw[i] = unchecked((byte)(raw[i] + raw[i - stride]));
        }

        bool flip = version > 0x10;
        bool scaleDepth = !flip && depth > 0 && depth < 8;
        int maxVal = scaleDepth ? (1 << depth) - 1 : 255;
        bool invertAlpha = !flip && bpp == 32;

        byte[] rgba = new byte[rgbaSize];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0 && y > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = (flip ? height - 1 - y : y) * stride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int srcPx = srcRow + x * channels;
                int dstPx = dstRow + x * 4;
                byte b = raw[srcPx];
                byte g = raw[srcPx + 1];
                byte r = raw[srcPx + 2];
                if (scaleDepth)
                {
                    b = (byte)(b * 255 / maxVal);
                    g = (byte)(g * 255 / maxVal);
                    r = (byte)(r * 255 / maxVal);
                }
                byte a = channels == 4 ? (invertAlpha ? (byte)(raw[srcPx + 3] ^ 0xFF) : raw[srcPx + 3]) : (byte)255;
                rgba[dstPx] = r;
                rgba[dstPx + 1] = g;
                rgba[dstPx + 2] = b;
                rgba[dstPx + 3] = a;
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["hg2.version"] = $"0x{version:X}",
                ["hg2.bpp"] = bpp.ToString(CultureInfo.InvariantCulture)
            })
            {
                OffsetX = offsetX,
                OffsetY = offsetY,
                CanvasWidth = canvasW,
                CanvasHeight = canvasH
            }
        ])
        {
            CanvasWidth = canvasW,
            CanvasHeight = canvasH
        });
    }

    private static int HeaderSizeForVersion(int version) => version switch
    {
        0x10 => 0x30,
        0x20 => 0x50,
        0x25 => 0x58,
        _ => 0
    };
}
