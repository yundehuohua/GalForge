using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for AliceSoft standard <c>PM</c> PMS images (8-bit indexed PMS8 and 16-bit RGB565 PMS16 with optional 8-bit alpha).
/// Reference: MIT kichikuou/xsystem35-sdl2 and system3-sdl2 specifications.
/// </summary>
public sealed class AlicePmsImageDecoder()
    : ClassicImage("image.alicesoft.pms", "AliceSoft PMS", "AliceSoft", ".pms")
{
    private const int MinHeaderSize = 44;
    private const int MaxHeaderSize = 256;
    private const int PaletteSizeBytes = 768;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        TryProbeHeader(s, 0, s.Length, limits.MaxProbeBytes, limits.MaxImageDimension);

    internal static bool TryProbeHeader(
        IBinarySource source,
        long offset,
        long length,
        long maxProbeBytes,
        int maxImageDimension)
    {
        if (length < MinHeaderSize || maxProbeBytes < MinHeaderSize)
            return false;

        Span<byte> hdr = stackalloc byte[MinHeaderSize];
        source.ReadExactlyAt(offset, hdr);
        if (hdr[0] != (byte)'P' || hdr[1] != (byte)'M')
            return false;

        int version = U16(hdr, 2);
        if (version is not (1 or 2))
            return false;

        int headerSize = U16(hdr, 4);
        if (headerSize < MinHeaderSize || headerSize > MaxHeaderSize || headerSize > length)
            return false;

        byte bpp = hdr[6];
        byte shadowBpp = hdr[7];
        if (bpp is not (8 or 16) || shadowBpp is not (0 or 8))
            return false;

        int width = I32(hdr, 0x18);
        int height = I32(hdr, 0x1C);
        if (width <= 0 || height <= 0 || width > maxImageDimension || height > maxImageDimension)
            return false;

        uint dataOffset = U32(hdr, 0x20);
        if (dataOffset < (uint)headerSize || dataOffset >= length)
            return false;

        uint paletteOrAlphaOffset = U32(hdr, 0x24);
        if (bpp == 8)
        {
            if (paletteOrAlphaOffset < (uint)headerSize || (long)paletteOrAlphaOffset + PaletteSizeBytes > length)
                return false;
        }
        else if (paletteOrAlphaOffset != 0 && (paletteOrAlphaOffset < (uint)headerSize || paletteOrAlphaOffset >= length))
        {
            return false;
        }

        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        CancellationToken ct = c.CancellationToken;
        ct.ThrowIfCancellationRequested();
        Require(s.Length >= MinHeaderSize, "Invalid PMS header length.");

        byte[] header = Bytes(s, 0, MinHeaderSize, c.Limits.MaxMetadataBytes, ct);
        Require(header[0] == (byte)'P' && header[1] == (byte)'M', "Invalid PMS magic.");
        int version = U16(header, 2);
        Require(version is 1 or 2, $"Unsupported PMS version {version}.");
        int headerSize = U16(header, 4);
        Require(headerSize >= MinHeaderSize && headerSize <= MaxHeaderSize && headerSize <= s.Length,
            "Invalid PMS header size.");
        byte bpp = header[6];
        byte shadowBpp = header[7];
        Require(bpp is 8 or 16 && shadowBpp is 0 or 8, "Unsupported PMS bit depth.");

        int bankMask = U16(header, 0x0A);
        int offsetX = I32(header, 0x10);
        int offsetY = I32(header, 0x14);
        int width = Size(I32(header, 0x18), c.Limits.MaxImageDimension);
        int height = Size(I32(header, 0x1C), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(width, height, c.Limits);

        uint dataOffset = U32(header, 0x20);
        uint paletteOrAlphaOffset = U32(header, 0x24);
        Require(dataOffset >= (uint)headerSize && dataOffset < s.Length, "Invalid PMS data offset.");
        if (bpp == 8)
        {
            Require(paletteOrAlphaOffset >= (uint)headerSize && (long)paletteOrAlphaOffset + PaletteSizeBytes <= s.Length,
                "Invalid PMS8 palette offset.");
        }
        else
        {
            Require(paletteOrAlphaOffset == 0 || (paletteOrAlphaOffset >= (uint)headerSize && paletteOrAlphaOffset < s.Length),
                "Invalid PMS16 alpha offset.");
        }

        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, ct);
        byte[] rgba = new byte[rgbaSize];
        var metadata = new Dictionary<string, string>
        {
            ["pms.version"] = version.ToString(CultureInfo.InvariantCulture),
            ["pms.bpp"] = bpp.ToString(CultureInfo.InvariantCulture),
            ["offsetX"] = offsetX.ToString(CultureInfo.InvariantCulture),
            ["offsetY"] = offsetY.ToString(CultureInfo.InvariantCulture),
            ["paletteBankMask"] = bankMask.ToString(CultureInfo.InvariantCulture)
        };

        if (bpp == 8)
        {
            byte[] indices = AliceVspImageDecoder.DecodePms8Stream(data, (int)dataOffset, width, height, ct);
            AliceVspImageDecoder.ExpandIndexedPalette(indices, data.AsSpan((int)paletteOrAlphaOffset, PaletteSizeBytes), rgba, ct);
        }
        else
        {
            ushort[] pixels = DecodePms16Stream(data, (int)dataOffset, width, height, ct);
            byte[]? alpha = paletteOrAlphaOffset != 0
                ? AliceVspImageDecoder.DecodePms8Stream(data, (int)paletteOrAlphaOffset, width, height, ct)
                : null;
            metadata["hasAlpha"] = alpha is not null ? "true" : "false";

            for (int i = 0; i < pixels.Length; i++)
            {
                if ((i & 0xFFFF) == 0 && i > 0)
                    ct.ThrowIfCancellationRequested();
                int px = pixels[i];
                int r5 = (px >> 11) & 0x1F;
                int g6 = (px >> 5) & 0x3F;
                int b5 = px & 0x1F;
                int dst = i * 4;
                rgba[dst] = (byte)((r5 << 3) | (r5 >> 2));
                rgba[dst + 1] = (byte)((g6 << 2) | (g6 >> 4));
                rgba[dst + 2] = (byte)((b5 << 3) | (b5 >> 2));
                rgba[dst + 3] = alpha is not null ? alpha[i] : (byte)255;
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(width, height, rgba, metadata: metadata)
            {
                OffsetX = offsetX,
                OffsetY = offsetY
            }
        ]));
    }

    private static ushort[] DecodePms16Stream(
        ReadOnlySpan<byte> data,
        int startOffset,
        int width,
        int height,
        CancellationToken ct)
    {
        ushort[] pic = new ushort[checked(width * height)];
        int p = startOffset;
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int x = 0;
            int rowBase = y * width;
            while (x < width)
            {
                Require(p < data.Length, "Truncated PMS16 stream.");
                byte c0 = data[p++];
                int loc = rowBase + x;
                if (c0 <= 0xF7)
                {
                    Require(p < data.Length, "Truncated PMS16 literal pixel.");
                    byte c1 = data[p++];
                    pic[loc] = (ushort)(c0 | (c1 << 8));
                    x++;
                }
                else if (c0 == 0xFF)
                {
                    Require(p < data.Length && y >= 1, "Invalid PMS16 previous-line copy.");
                    int n = data[p++] + 2;
                    Require(x + n <= width, "PMS16 previous-line copy exceeds row width.");
                    for (int i = 0; i < n; i++)
                        pic[loc + i] = pic[loc - width + i];
                    x += n;
                }
                else if (c0 == 0xFE)
                {
                    Require(p < data.Length && y >= 2, "Invalid PMS16 two-lines-up copy.");
                    int n = data[p++] + 2;
                    Require(x + n <= width, "PMS16 two-lines-up copy exceeds row width.");
                    for (int i = 0; i < n; i++)
                        pic[loc + i] = pic[loc - width * 2 + i];
                    x += n;
                }
                else if (c0 == 0xFD)
                {
                    Require(p + 2 < data.Length, "Truncated PMS16 RLE fill.");
                    int n = data[p++] + 3;
                    ushort px = (ushort)(data[p] | (data[p + 1] << 8));
                    p += 2;
                    Require(x + n <= width, "PMS16 RLE fill exceeds row width.");
                    pic.AsSpan(loc, n).Fill(px);
                    x += n;
                }
                else if (c0 == 0xFC)
                {
                    Require(p + 4 < data.Length, "Truncated PMS16 pair fill.");
                    int n = data[p++] + 2;
                    ushort px0 = (ushort)(data[p] | (data[p + 1] << 8));
                    ushort px1 = (ushort)(data[p + 2] | (data[p + 3] << 8));
                    p += 4;
                    Require(x + n * 2 <= width, "PMS16 pair fill exceeds row width.");
                    for (int i = 0; i < n; i++)
                    {
                        pic[loc + i * 2] = px0;
                        pic[loc + i * 2 + 1] = px1;
                    }
                    x += n * 2;
                }
                else if (c0 == 0xFB)
                {
                    Require(y >= 1 && x >= 1, "Invalid PMS16 top-left copy.");
                    pic[loc] = pic[loc - width - 1];
                    x++;
                }
                else if (c0 == 0xFA)
                {
                    Require(y >= 1 && x + 1 < width, "Invalid PMS16 top-right copy.");
                    pic[loc] = pic[loc - width + 1];
                    x++;
                }
                else if (c0 == 0xF9)
                {
                    Require(p + 1 < data.Length, "Truncated PMS16 delta run header.");
                    int n = data[p++] + 1;
                    byte pc0 = data[p++];
                    Require(x + n <= width && p + n <= data.Length, "Invalid PMS16 delta run length.");
                    int baseRgb = ((pc0 & 0xE0) << 8) | ((pc0 & 0x18) << 6) | ((pc0 & 0x07) << 2);
                    for (int i = 0; i < n; i++)
                    {
                        byte pc1 = data[p++];
                        pic[loc + i] = (ushort)(baseRgb | ((pc1 & 0xC0) << 5) | ((pc1 & 0x3C) << 3) | (pc1 & 0x03));
                    }
                    x += n;
                }
                else
                {
                    Require(p + 1 < data.Length, "Truncated PMS16 escaped pixel.");
                    pic[loc] = (ushort)(data[p] | (data[p + 1] << 8));
                    p += 2;
                    x++;
                }
            }
        }
        return pic;
    }
}

/// <summary>
/// Clean-room decoder for AliceSoft System 1-3 4-bit planar VSP images and legacy 8-bit PMS/VSP8 images.
/// Reference: MIT kichikuou/xsystem35-sdl2 and system3-sdl2 specifications.
/// </summary>
public sealed class AliceVspImageDecoder()
    : ClassicImage("image.alicesoft.vsp", "AliceSoft VSP", "AliceSoft", ".vsp", ".pms")
{
    private const int Vsp4HeaderSize = 0x3A;
    private const int Vsp4PaletteOffset = 0x0A;
    private const int Vsp4PaletteBytes = 48;
    private const int LegacyPms8HeaderSize = 0x20;
    private const int LegacyPms8PaletteBytes = 768;
    private const int LegacyPms8DataOffset = 0x320;
    private const int MaxLegacyDimension = 4096;

    internal enum VspKind
    {
        None = 0,
        Vsp4 = 1,
        LegacyPms8 = 2
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name))
            return false;
        if (s.Length >= 2 && limits.MaxProbeBytes >= 2 && Magic(s, "PM"u8))
            return false;
        return TryProbeHeader(s, 0, s.Length, limits.MaxProbeBytes, limits.MaxImageDimension, out _);
    }

    internal static string? DetectLegacyCgExtension(IBinarySource source, long offset, long length)
    {
        if (length >= 44 && AlicePmsImageDecoder.TryProbeHeader(source, offset, length, 44, MaxLegacyDimension))
            return ".pms";

        return TryProbeHeader(source, offset, length, Vsp4HeaderSize, MaxLegacyDimension, out VspKind kind)
            ? kind switch
            {
                VspKind.Vsp4 => ".vsp",
                VspKind.LegacyPms8 => ".pms",
                _ => null
            }
            : null;
    }

    internal static bool TryProbeHeader(
        IBinarySource source,
        long offset,
        long length,
        long maxProbeBytes,
        int maxImageDimension,
        out VspKind kind)
    {
        kind = VspKind.None;
        if (length <= LegacyPms8HeaderSize || maxProbeBytes < LegacyPms8HeaderSize)
            return false;

        int probeLen = (int)Math.Min(Vsp4HeaderSize, Math.Min(length, maxProbeBytes));
        Span<byte> hdr = stackalloc byte[Vsp4HeaderSize];
        source.ReadExactlyAt(offset, hdr[..probeLen]);

        int x0 = U16(hdr, 0);
        int y0 = U16(hdr, 2);
        int x1 = U16(hdr, 4);
        int y1 = U16(hdr, 6);
        byte b8 = hdr[8];
        byte b9 = hdr[9];
        int dimLimit = Math.Min(MaxLegacyDimension, maxImageDimension);

        if (b8 == 0)
        {
            if (probeLen < Vsp4HeaderSize || length <= Vsp4HeaderSize || b9 > 15)
                return false;

            int widthCols = x1 - x0;
            int height = y1 - y0;
            if (widthCols < 1 || widthCols > 512 || height < 1 || height > dimLimit || widthCols * 8 > maxImageDimension)
                return false;

            for (int i = Vsp4PaletteOffset; i < Vsp4HeaderSize; i++)
            {
                if (hdr[i] > 15)
                    return false;
            }

            kind = VspKind.Vsp4;
            return true;
        }

        if (b8 == 1 && b9 == 0)
        {
            if (length <= LegacyPms8DataOffset)
                return false;

            int width = x1 - x0 + 1;
            int height = y1 - y0;
            if (width < 1 || width > dimLimit || height < 1 || height > dimLimit)
                return false;

            for (int i = 0x0C; i < LegacyPms8HeaderSize; i++)
            {
                if (hdr[i] != 0)
                    return false;
            }

            kind = VspKind.LegacyPms8;
            return true;
        }

        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        CancellationToken ct = c.CancellationToken;
        ct.ThrowIfCancellationRequested();
        Require(s.Length > LegacyPms8HeaderSize, "Invalid VSP header length.");

        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, ct);
        int x0 = U16(data, 0);
        int y0 = U16(data, 2);
        int x1 = U16(data, 4);
        int y1 = U16(data, 6);
        byte b8 = data[8];
        byte b9 = data[9];

        if (b8 == 0)
        {
            Require(data.Length > Vsp4HeaderSize && b9 <= 15, "Invalid VSP4 header.");
            int widthCols = x1 - x0;
            int height = y1 - y0;
            Require(widthCols is >= 1 and <= 512 && height >= 1, "Invalid VSP4 dimensions.");
            int width = checked(widthCols * 8);
            int rgbaSize = Pixels(width, height, c.Limits);

            // PC-98 VSP stores 4-bit palette entries in (B, R, G) order.
            Span<byte> palR = stackalloc byte[16];
            Span<byte> palG = stackalloc byte[16];
            Span<byte> palB = stackalloc byte[16];
            for (int i = 0; i < 16; i++)
            {
                byte pb = data[Vsp4PaletteOffset + i * 3];
                byte pr = data[Vsp4PaletteOffset + i * 3 + 1];
                byte pg = data[Vsp4PaletteOffset + i * 3 + 2];
                Require(pb <= 15 && pr <= 15 && pg <= 15, "Invalid VSP4 4-bit palette component.");
                palB[i] = (byte)((pb << 4) | pb);
                palR[i] = (byte)((pr << 4) | pr);
                palG[i] = (byte)((pg << 4) | pg);
            }

            byte[] rgba = DecodeVsp4(data, widthCols, width, height, rgbaSize, palR, palG, palB, ct);
            return ValueTask.FromResult(new DecodedImageSet([
                new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string>
                {
                    ["vsp.variant"] = "vsp4",
                    ["offsetX"] = (x0 * 8).ToString(CultureInfo.InvariantCulture),
                    ["offsetY"] = y0.ToString(CultureInfo.InvariantCulture),
                    ["paletteBank"] = b9.ToString(CultureInfo.InvariantCulture)
                })
                {
                    OffsetX = x0 * 8,
                    OffsetY = y0
                }
            ]));
        }

        if (b8 == 1 && b9 == 0)
        {
            Require(data.Length > LegacyPms8DataOffset, "Invalid legacy PMS8 length.");
            for (int i = 0x0C; i < LegacyPms8HeaderSize; i++)
                Require(data[i] == 0, "Invalid legacy PMS8 reserved header bytes.");

            // Legacy System 3 PMS8 uses inclusive x1 and exclusive y1.
            int width = x1 - x0 + 1;
            int height = y1 - y0;
            Require(width >= 1 && height >= 1, "Invalid legacy PMS8 dimensions.");
            int rgbaSize = Pixels(width, height, c.Limits);

            byte[] indices = DecodePms8Stream(data, LegacyPms8DataOffset, width, height, ct);
            byte[] rgba = new byte[rgbaSize];
            ExpandIndexedPalette(indices, data.AsSpan(LegacyPms8HeaderSize, LegacyPms8PaletteBytes), rgba, ct);

            return ValueTask.FromResult(new DecodedImageSet([
                new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string>
                {
                    ["vsp.variant"] = "pms8-legacy",
                    ["offsetX"] = x0.ToString(CultureInfo.InvariantCulture),
                    ["offsetY"] = y0.ToString(CultureInfo.InvariantCulture),
                    ["paletteBank"] = b9.ToString(CultureInfo.InvariantCulture)
                })
                {
                    OffsetX = x0,
                    OffsetY = y0
                }
            ]));
        }

        throw new InvalidDataException($"Unsupported VSP header flags ({b8}, {b9}).");
    }

    private static byte[] DecodeVsp4(
        byte[] data,
        int widthCols,
        int width,
        int height,
        int rgbaSize,
        ReadOnlySpan<byte> palR,
        ReadOnlySpan<byte> palG,
        ReadOnlySpan<byte> palB,
        CancellationToken ct)
    {
        byte[][] bp = [new byte[height], new byte[height], new byte[height], new byte[height]];
        byte[][] bc = [new byte[height], new byte[height], new byte[height], new byte[height]];
        byte[] rgba = new byte[rgbaSize];
        byte mask = 0;
        int p = Vsp4HeaderSize;

        for (int col = 0; col < widthCols; col++)
        {
            ct.ThrowIfCancellationRequested();
            for (int pl = 0; pl < 4; pl++)
            {
                int y = 0;
                byte[] dst = bc[pl];
                while (y < height)
                {
                    Require(p < data.Length, "Truncated VSP4 stream.");
                    byte c0 = data[p++];
                    if (c0 >= 0x08)
                    {
                        dst[y++] = c0;
                    }
                    else if (c0 == 0x00)
                    {
                        Require(p < data.Length, "Truncated VSP4 previous-column copy.");
                        int len = data[p++] + 1;
                        Require(y + len <= height, "VSP4 previous-column copy exceeds column height.");
                        Buffer.BlockCopy(bp[pl], y, dst, y, len);
                        y += len;
                    }
                    else if (c0 == 0x01)
                    {
                        Require(p + 1 < data.Length, "Truncated VSP4 byte fill.");
                        int len = data[p++] + 1;
                        byte value = data[p++];
                        Require(y + len <= height, "VSP4 byte fill exceeds column height.");
                        dst.AsSpan(y, len).Fill(value);
                        y += len;
                    }
                    else if (c0 == 0x02)
                    {
                        Require(p + 2 < data.Length, "Truncated VSP4 pair fill.");
                        int len = data[p++] + 1;
                        byte v0 = data[p++];
                        byte v1 = data[p++];
                        Require(y + len * 2 <= height, "VSP4 pair fill exceeds column height.");
                        for (int i = 0; i < len; i++)
                        {
                            dst[y++] = v0;
                            dst[y++] = v1;
                        }
                    }
                    else if (c0 is 0x03 or 0x04 or 0x05)
                    {
                        Require(p < data.Length, "Truncated VSP4 plane copy.");
                        int len = data[p++] + 1;
                        Require(y + len <= height, "VSP4 plane copy exceeds column height.");
                        byte[] src = bc[c0 - 3];
                        for (int i = 0; i < len; i++)
                        {
                            dst[y] = (byte)(src[y] ^ mask);
                            y++;
                        }
                        mask = 0;
                    }
                    else if (c0 == 0x06)
                    {
                        mask = 0xFF;
                    }
                    else
                    {
                        Require(p < data.Length, "Truncated VSP4 escaped literal.");
                        dst[y++] = data[p++];
                    }
                }
            }

            byte[] p0 = bc[0];
            byte[] p1 = bc[1];
            byte[] p2 = bc[2];
            byte[] p3 = bc[3];
            int colX = col * 8;
            for (int row = 0; row < height; row++)
            {
                byte b0 = p0[row];
                byte b1 = p1[row];
                byte b2 = p2[row];
                byte b3 = p3[row];
                int dstBase = (row * width + colX) * 4;
                for (int bit = 0; bit < 8; bit++)
                {
                    int shift = 7 - bit;
                    int idx = ((b0 >> shift) & 1)
                            | (((b1 >> shift) & 1) << 1)
                            | (((b2 >> shift) & 1) << 2)
                            | (((b3 >> shift) & 1) << 3);
                    int dstOffset = dstBase + bit * 4;
                    rgba[dstOffset] = palR[idx];
                    rgba[dstOffset + 1] = palG[idx];
                    rgba[dstOffset + 2] = palB[idx];
                    rgba[dstOffset + 3] = 255;
                }
            }

            (bp, bc) = (bc, bp);
        }

        return rgba;
    }

    internal static byte[] DecodePms8Stream(
        ReadOnlySpan<byte> data,
        int startOffset,
        int width,
        int height,
        CancellationToken ct)
    {
        byte[] pic = new byte[checked(width * height)];
        int p = startOffset;
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int x = 0;
            int rowBase = y * width;
            while (x < width)
            {
                Require(p < data.Length, "Truncated PMS8 stream.");
                byte c0 = data[p++];
                int loc = rowBase + x;
                if (c0 <= 0xF7)
                {
                    pic[loc] = c0;
                    x++;
                }
                else if (c0 == 0xFF)
                {
                    Require(p < data.Length && y >= 1, "Invalid PMS8 previous-line copy.");
                    int n = data[p++] + 3;
                    Require(x + n <= width, "PMS8 previous-line copy exceeds row width.");
                    for (int i = 0; i < n; i++)
                        pic[loc + i] = pic[loc - width + i];
                    x += n;
                }
                else if (c0 == 0xFE)
                {
                    Require(p < data.Length && y >= 2, "Invalid PMS8 two-lines-up copy.");
                    int n = data[p++] + 3;
                    Require(x + n <= width, "PMS8 two-lines-up copy exceeds row width.");
                    for (int i = 0; i < n; i++)
                        pic[loc + i] = pic[loc - width * 2 + i];
                    x += n;
                }
                else if (c0 == 0xFD)
                {
                    Require(p + 1 < data.Length, "Truncated PMS8 byte fill.");
                    int n = data[p++] + 4;
                    byte value = data[p++];
                    Require(x + n <= width, "PMS8 byte fill exceeds row width.");
                    pic.AsSpan(loc, n).Fill(value);
                    x += n;
                }
                else if (c0 == 0xFC)
                {
                    Require(p + 2 < data.Length, "Truncated PMS8 pair fill.");
                    int n = data[p++] + 3;
                    byte c1 = data[p++];
                    byte c2 = data[p++];
                    Require(x + n * 2 <= width, "PMS8 pair fill exceeds row width.");
                    for (int i = 0; i < n; i++)
                    {
                        pic[loc + i * 2] = c1;
                        pic[loc + i * 2 + 1] = c2;
                    }
                    x += n * 2;
                }
                else
                {
                    Require(p < data.Length, "Truncated PMS8 escaped literal.");
                    pic[loc] = data[p++];
                    x++;
                }
            }
        }
        return pic;
    }

    internal static void ExpandIndexedPalette(
        ReadOnlySpan<byte> indices,
        ReadOnlySpan<byte> paletteRgb,
        Span<byte> rgba,
        CancellationToken ct)
    {
        for (int i = 0; i < indices.Length; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0)
                ct.ThrowIfCancellationRequested();
            int palOffset = indices[i] * 3;
            int dstOffset = i * 4;
            rgba[dstOffset] = paletteRgb[palOffset];
            rgba[dstOffset + 1] = paletteRgb[palOffset + 1];
            rgba[dstOffset + 2] = paletteRgb[palOffset + 2];
            rgba[dstOffset + 3] = 255;
        }
    }
}
