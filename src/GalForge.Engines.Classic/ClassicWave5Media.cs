// Format references (MIT): GARbro / GARbro-Mod ArcFormats for Pajamas EPA, NSystem MGD,
// FrontWing FWGI/FWEI, Key CZ0-CZ4 & OGGPAK, Bishop BSG, Riddle Soft GCP, and GPK2 GFB.
namespace GalForge.Engines.Classic;

// 1. Pajamas Adventure System EPA
public sealed class PajamasEpaImageDecoder() : ClassicImage("image.pajamas.epa", "Pajamas EPA", "Pajamas", ".epa")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x01015045u or 0x02015045u)) return false;
        byte colorType = s.ReadUInt8(4);
        if (colorType > 4) return false;
        uint w = s.ReadUInt32LE(8), h = s.ReadUInt32LE(12);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte mode = s.ReadUInt8(3);
        byte colorType = s.ReadUInt8(4);
        int w = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int offX = 0, offY = 0;
        long pos = mode == 2 ? 0x18 : 0x10;
        if (mode == 2)
        {
            Bounds(0x10, 8, s.Length);
            offX = s.ReadInt32LE(0x10);
            offY = s.ReadInt32LE(0x14);
        }

        int pixelSize = colorType switch
        {
            0 or 4 => 1,
            1 => 3,
            2 => 4,
            3 => 2,
            _ => throw new NotSupportedException($"Unsupported EPA color type {colorType}.")
        };
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] raw = Bytes(s, pos, s.Length - pos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        byte[]? palette = null;
        if (pixelSize == 1)
        {
            Require(raw.Length >= 0x300, "Truncated EPA palette.");
            palette = raw[..0x300];
            src = 0x300;
        }

        int[] offsets = BuildOffsets(w);
        int planeLen = checked(w * h * pixelSize);
        Require(planeLen <= c.Limits.MaxDecodedImageBytes, "EPA image exceeds decoded budget.");
        byte[] unpacked = new byte[planeLen];
        UnpackChannel(raw, ref src, unpacked, offsets, c.CancellationToken);

        byte[] rgba = new byte[rgbaLen];
        if (colorType == 0)
        {
            for (int i = 0; i < w * h; i++)
            {
                int pi = unpacked[i] * 3, di = i * 4;
                rgba[di] = palette![pi + 2];
                rgba[di + 1] = palette[pi + 1];
                rgba[di + 2] = palette[pi];
                rgba[di + 3] = 255;
            }
        }
        else if (colorType == 4)
        {
            byte[] alpha = new byte[planeLen];
            UnpackChannel(raw, ref src, alpha, offsets, c.CancellationToken);
            for (int i = 0; i < w * h; i++)
            {
                int pi = unpacked[i] * 3, di = i * 4;
                rgba[di] = palette![pi + 2];
                rgba[di + 1] = palette[pi + 1];
                rgba[di + 2] = palette[pi];
                rgba[di + 3] = alpha[i];
            }
        }
        else if (colorType == 3)
        {
            int channelSize = w * h;
            for (int i = 0; i < channelSize; i++)
            {
                byte c1 = unpacked[i];
                byte c2 = unpacked[i + channelSize];
                byte lo = unchecked((byte)((c2 & 3) | ((c1 & 7) | ((c2 & 0xFC) << 1)) << 2));
                byte hi = unchecked((byte)((c1 & 0xC0) | (((c2 & 0xE3) | ((c1 >> 1) & 0x1C)) >> 2)));
                ushort val = (ushort)(lo | (hi << 8));
                int r = (val >> 11) & 0x1F;
                int g = (val >> 5) & 0x3F;
                int b = val & 0x1F;
                int di = i * 4;
                rgba[di] = (byte)((r << 3) | (r >> 2));
                rgba[di + 1] = (byte)((g << 2) | (g >> 4));
                rgba[di + 2] = (byte)((b << 3) | (b >> 2));
                rgba[di + 3] = 255;
            }
        }
        else
        {
            int plane = w * h;
            for (int i = 0; i < plane; i++)
            {
                int di = i * 4;
                rgba[di] = unpacked[plane * 2 + i];
                rgba[di + 1] = unpacked[plane + i];
                rgba[di + 2] = unpacked[i];
                rgba[di + 3] = pixelSize == 4 ? unpacked[plane * 3 + i] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static int[] BuildOffsets(int w) =>
    [
        0, 1, w, w + 1, 2, w - 1, w * 2, 3,
        (w + 1) * 2, w + 2, w * 2 + 1, w * 2 - 1,
        (w - 1) * 2, w - 2, w * 3, 4
    ];

    private static void UnpackChannel(byte[] input, ref int src, byte[] output, int[] offsets, CancellationToken ct)
    {
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated EPA stream.");
            int flag = input[src++];
            if ((flag & 0xF0) == 0)
            {
                int count = Math.Min(flag, output.Length - dst);
                Require(src + count <= input.Length, "Truncated EPA literal run.");
                input.AsSpan(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
            else
            {
                int count;
                if ((flag & 8) != 0)
                {
                    Require(src < input.Length, "Truncated EPA match length.");
                    count = input[src++] + ((flag & 7) << 8);
                }
                else
                {
                    count = flag & 7;
                }
                int back = offsets[flag >> 4];
                Require(back > 0 && back <= dst, "Invalid EPA back-reference offset.");
                count = Math.Min(count, output.Length - dst);
                for (int i = 0; i < count; i++)
                {
                    output[dst] = output[dst - back];
                    dst++;
                }
            }
        }
    }
}

// 2. NSystem MGD
public sealed class NSystemMgdImageDecoder() : ClassicImage("image.nsystem.mgd", "NSystem MGD", "NSystem", ".mgd")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x1C || !Magic(s, "MGD "u8)) return false;
        int w = s.ReadUInt16LE(0xC), h = s.ReadUInt16LE(0xE);
        int mode = s.ReadInt32LE(0x18);
        return mode is >= 0 and <= 2 && w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int headerSize = s.ReadUInt16LE(4);
        int w = Size(s.ReadUInt16LE(0xC), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt16LE(0xE), c.Limits.MaxImageDimension);
        int unpackedSize = Size(s.ReadInt32LE(0x10), c.Limits.MaxDecodedImageBytes);
        int mode = s.ReadInt32LE(0x18);
        Bounds(headerSize, 4, s.Length);
        int dataSize = Size(s.ReadInt32LE(headerSize), c.Limits.MaxMemoryCacheBytes);
        long dataOff = headerSize + 4L;
        Bounds(dataOff, dataSize, s.Length);
        byte[] payload = Bytes(s, dataOff, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        if (mode == 2)
        {
            var (pw, ph, pRgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(pw, ph, pRgba)]));
        }

        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] bgra;
        bool hasAlpha = false;
        if (mode == 0)
        {
            Require(payload.Length >= rgbaLen, "Truncated MGD raw pixel data.");
            bgra = payload;
            for (int i = 3; i < rgbaLen; i += 4)
            {
                if (bgra[i] != 0) { hasAlpha = true; break; }
            }
        }
        else
        {
            Require(unpackedSize >= rgbaLen, "MGD unpacked size smaller than image.");
            bgra = new byte[unpackedSize];
            int p = 0;
            Require(p + 4 <= payload.Length, "Truncated MGD alpha size.");
            int alphaLen = I32(payload, p);
            p += 4;
            hasAlpha = UnpackAlpha(payload, ref p, alphaLen, bgra, c.CancellationToken);
            Require(p + 4 <= payload.Length, "Truncated MGD color size.");
            int rgbLen = I32(payload, p);
            p += 4;
            UnpackColor(payload, ref p, rgbLen, bgra, c.CancellationToken);
        }

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < rgbaLen; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = hasAlpha ? bgra[i + 3] : (byte)255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static bool UnpackAlpha(byte[] input, ref int p, int len, byte[] output, CancellationToken ct)
    {
        bool hasAlpha = false;
        int end = checked(p + len);
        Require(end <= input.Length, "Truncated MGD alpha stream.");
        int dst = 3;
        while (p < end)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(p + 2 <= end, "Truncated MGD alpha count.");
            short count = BinaryPrimitives.ReadInt16LittleEndian(input.AsSpan(p, 2));
            p += 2;
            if (count < 0)
            {
                int run = (count & 0x7FFF) + 1;
                Require(p < end, "Truncated MGD alpha RLE value.");
                byte a = input[p++];
                hasAlpha |= a != 0;
                for (int i = 0; i < run; i++)
                {
                    Require(dst < output.Length, "MGD alpha output overflow.");
                    output[dst] = a;
                    dst += 4;
                }
            }
            else
            {
                Require(p + count <= end, "Truncated MGD alpha literal.");
                for (int i = 0; i < count; i++)
                {
                    byte a = input[p++];
                    hasAlpha |= a != 0;
                    Require(dst < output.Length, "MGD alpha output overflow.");
                    output[dst] = a;
                    dst += 4;
                }
            }
        }
        return hasAlpha;
    }

    private static void UnpackColor(byte[] input, ref int p, int len, byte[] output, CancellationToken ct)
    {
        int end = checked(p + len);
        Require(end <= input.Length, "Truncated MGD color stream.");
        int dst = 0;
        while (p < end)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[p++];
            int count = ctl & 0x3F;
            switch (ctl & 0xC0)
            {
                case 0x80:
                    Require(dst >= 4, "Invalid MGD delta reference at start.");
                    int b = output[dst - 4], g = output[dst - 3], r = output[dst - 2];
                    for (int i = 0; i < count; i++)
                    {
                        Require(p + 2 <= end && dst + 2 < output.Length, "Truncated MGD delta pixel.");
                        ushort delta = (ushort)U16(input, p);
                        p += 2;
                        if ((delta & 0x8000) != 0)
                        {
                            r += (delta >> 10) & 0x1F;
                            g += (delta >> 5) & 0x1F;
                            b += delta & 0x1F;
                        }
                        else
                        {
                            r += (delta & 0x4000) != 0 ? -((delta >> 10) & 0xF) : ((delta >> 10) & 0xF);
                            g += (delta & 0x0200) != 0 ? -((delta >> 5) & 0xF) : ((delta >> 5) & 0xF);
                            b += (delta & 0x0010) != 0 ? -(delta & 0xF) : (delta & 0xF);
                        }
                        output[dst] = (byte)b;
                        output[dst + 1] = (byte)g;
                        output[dst + 2] = (byte)r;
                        dst += 4;
                    }
                    break;
                case 0x40:
                    Require(p + 3 <= end && dst + 2 < output.Length, "Truncated MGD RLE pixel.");
                    byte rb = input[p++], rg = input[p++], rr = input[p++];
                    for (int i = 0; i <= count; i++)
                    {
                        Require(dst + 2 < output.Length, "MGD RLE output overflow.");
                        output[dst] = rb;
                        output[dst + 1] = rg;
                        output[dst + 2] = rr;
                        dst += 4;
                    }
                    break;
                case 0:
                    for (int i = 0; i < count; i++)
                    {
                        Require(p + 3 <= end && dst + 2 < output.Length, "Truncated MGD literal pixel.");
                        output[dst] = input[p++];
                        output[dst + 1] = input[p++];
                        output[dst + 2] = input[p++];
                        dst += 4;
                    }
                    break;
                default:
                    throw new InvalidDataException($"Invalid MGD control byte 0x{ctl:X2}.");
            }
        }
    }
}

// 3. FrontWing FWGI / FWEI (+ companion .fge)
public sealed class FrontWingFwgiImageDecoder() : ClassicImage("image.frontwing.fwgi", "FrontWing FWGI", "FrontWing", ".fg", ".fwgi", ".fwei")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 8) return false;
        if (s.Length >= 0x1B0 && Magic(s, "FWGI"u8) && s.ReadInt32LE(4) == 1) return true;
        return s.Length >= 16 && Magic(s, "FWEI"u8);
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] fwgi;
        if (Magic(s, "FWEI"u8))
        {
            Require(c.CompanionResolver is not null, "FWEI image requires companion .fge metadata.");
            string fgeName = Path.ChangeExtension(name, ".fge").Replace('\\', '/');
            var opened = await c.CompanionResolver!.TryOpenCompanionAsync(fgeName, c).ConfigureAwait(false);
            Require(opened.IsSuccess, $"Required companion file '{Path.GetFileName(fgeName)}' not found.");
            await using var fgeSrc = opened.Value;
            Require(fgeSrc.Length == 0x818, "Invalid FrontWing .fge metadata size.");
            byte[] fge = Bytes(fgeSrc, 0, 0x818, 0x818);
            int chunk1Size = I32(fge, 0);
            int chunk2Off = I32(fge, 0x404);
            int chunk2Size = I32(fge, 0x408);
            bool compressed = I32(fge, 0x810) != 0;
            Require(chunk1Size >= 0 && chunk2Off >= chunk1Size && chunk2Size >= 0 &&
                    4 + chunk1Size <= fge.Length && 0x40C + chunk2Size <= fge.Length,
                "Invalid FrontWing .fge chunk bounds.");
            int midLen = chunk2Off - chunk1Size;
            Bounds(5, midLen, s.Length);
            long tailOff = 5L + midLen;
            long tailLen = s.Length - tailOff;
            byte[] combined = new byte[checked((int)(chunk2Off + chunk2Size + tailLen))];
            fge.AsSpan(4, chunk1Size).CopyTo(combined);
            Bytes(s, 5, midLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken).CopyTo(combined.AsSpan(chunk1Size));
            fge.AsSpan(0x40C, chunk2Size).CopyTo(combined.AsSpan(chunk2Off));
            Bytes(s, tailOff, tailLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
                .CopyTo(combined.AsSpan(chunk2Off + chunk2Size));
            fwgi = compressed
                ? InflateUnbounded(combined, c.Limits.MaxDecodedImageBytes, c.CancellationToken)
                : combined;
        }
        else
        {
            fwgi = Bytes(s, 0, s.Length, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        Require(fwgi.Length >= 0x1B0 && fwgi.AsSpan(0, 4).SequenceEqual("FWGI"u8) && I32(fwgi, 4) == 1,
            "Invalid FWGI header.");
        int offX = I32(fwgi, 0x0C);
        int offY = I32(fwgi, 0x10);
        long dataOff = U32(fwgi, 0x128) + 4L;
        long dataLen = U32(fwgi, 0x12C);
        Bounds(dataOff, dataLen, fwgi.Length);
        byte[] bmp = fwgi.AsSpan((int)dataOff, (int)dataLen).ToArray();
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = offX, OffsetY = offY }]);
    }

    private static byte[] InflateUnbounded(byte[] packed, long maxBytes, CancellationToken ct)
    {
        using var input = new MemoryStream(packed, false);
        using var zlib = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Min((int)maxBytes, Math.Max(4096, packed.Length * 2)));
        byte[] buf = new byte[16384];
        int read;
        while ((read = zlib.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            Require(output.Length + read <= maxBytes, "Decompressed FWEI payload exceeds limit.");
            output.Write(buf, 0, read);
        }
        return output.ToArray();
    }
}

// 4. Key CZ (CZ0..CZ4)
public sealed class KeyCzImageDecoder() : ClassicImage("image.key.cz", "Key CZ", "Key", ".cz", ".cz0", ".cz1", ".cz2", ".cz3", ".cz4")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0x10) return false;
        byte[] h = Bytes(s, 0, 0x10, 0x10);
        if (h[0] != 'C' || h[1] != 'Z' || h[2] is < (byte)'0' or > (byte)'4') return false;
        uint headerLen = U32(h, 4);
        int w = U16(h, 8), hgt = U16(h, 10), bpp = U16(h, 12);
        return headerLen >= 0x10 && headerLen <= s.Length && bpp is 8 or 32 &&
               w > 0 && hgt > 0 && w <= l.MaxImageDimension && hgt <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x10, 0x10);
        int version = hdr[2] - '0';
        long headerLen = U32(hdr, 4);
        int w = Size(U16(hdr, 8), c.Limits.MaxImageDimension);
        int h = Size(U16(hdr, 10), c.Limits.MaxImageDimension);
        int bpp = U16(hdr, 12);
        int offX = 0, offY = 0;
        if (headerLen > 0x18 && s.Length >= 0x14)
        {
            offX = s.ReadInt16LE(0x10);
            offY = s.ReadInt16LE(0x12);
        }

        int rgbaLen = Pixels(w, h, c.Limits);
        long pos = headerLen;
        byte[]? palette = null;
        if (bpp == 8)
        {
            Bounds(pos, 0x400, s.Length);
            palette = Bytes(s, pos, 0x400, 0x400);
            pos += 0x400;
        }

        int outLen = checked(w * h * bpp / 8);
        byte[] raw = version == 0
            ? Bytes(s, pos, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken)
            : UnpackCz1(s, pos, outLen, c);

        if (version == 2)
        {
            Require((raw.Length & 3) == 0 && (w * bpp / 8) % 4 == 0, "CZ2 row width must be 4-byte aligned.");
            int stride = w * bpp / 8 / 4;
            int third = (h + 2) / 3;
            uint[] px = new uint[raw.Length / 4];
            Buffer.BlockCopy(raw, 0, px, 0, raw.Length);
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = stride * y;
                for (int x = 0; x < stride; x++) px[dst + x] = unchecked(px[dst + x] + px[dst + x - stride]);
            }
            Buffer.BlockCopy(px, 0, raw, 0, raw.Length);
        }
        else if (version == 3)
        {
            int stride = w * bpp / 8;
            int third = (h + 2) / 3;
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = y * stride;
                for (int x = 0; x < stride; x++) raw[dst + x] = unchecked((byte)(raw[dst + x] + raw[dst + x - stride]));
            }
        }
        else if (version == 4)
        {
            Require(bpp == 32, "CZ4 requires 32bpp.");
            int third = (h + 2) / 3;
            int rgbStride = w * 3;
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = y * rgbStride;
                for (int x = 0; x < rgbStride; x++) raw[dst + x] = unchecked((byte)(raw[dst + x] + raw[dst + x - rgbStride]));
            }
            int pixelCount = w * h;
            int alphaStart = pixelCount * 3;
            for (int y = 0; y < h; y++)
            {
                if (y % third == 0) continue;
                int dst = alphaStart + y * w;
                for (int x = 0; x < w; x++) raw[dst + x] = unchecked((byte)(raw[dst + x] + raw[dst + x - w]));
            }
            byte[] rgba4 = new byte[rgbaLen];
            for (int i = 0; i < pixelCount; i++)
            {
                int pr = i * 3, pd = i * 4;
                rgba4[pd] = raw[pr];
                rgba4[pd + 1] = raw[pr + 1];
                rgba4[pd + 2] = raw[pr + 2];
                rgba4[pd + 3] = raw[alphaStart + i];
            }
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba4) { OffsetX = offX, OffsetY = offY }]));
        }

        byte[] rgba;
        if (bpp == 8)
        {
            rgba = new byte[rgbaLen];
            for (int i = 0; i < w * h; i++)
            {
                int pi = raw[i] * 4, di = i * 4;
                rgba[di] = palette![pi];
                rgba[di + 1] = palette[pi + 1];
                rgba[di + 2] = palette[pi + 2];
                rgba[di + 3] = palette[pi + 3];
            }
        }
        else
        {
            rgba = raw; // CZ0..3 32bpp is already RGBA byte order
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static byte[] UnpackCz1(IBinarySource s, long pos, int outLen, OperationContext c)
    {
        Bounds(pos, 4, s.Length);
        int partCount = Size(s.ReadInt32LE(pos), c.Limits.MaxEntryCount);
        pos += 4;
        int[] partSizes = new int[partCount];
        long total = 0;
        for (int i = 0; i < partCount; i++)
        {
            Bounds(pos, 8, s.Length);
            int partSize = checked(s.ReadInt32LE(pos) * 2);
            Require(partSize >= 0, "Invalid CZ part size.");
            partSizes[i] = partSize;
            total = checked(total + partSize);
            pos += 8;
        }
        Bounds(pos, total, s.Length);
        byte[] output = new byte[outLen];
        var cache = new Dictionary<int, (int Start, int Length)>();
        int dst = 0;
        for (int i = 0; i < partCount; i++)
        {
            cache.Clear();
            byte[] part = Bytes(s, pos, partSizes[i], c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            pos += partSizes[i];
            for (int j = 0; j + 1 < part.Length; j += 2)
            {
                if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                if (part[j + 1] == 0)
                {
                    Require(dst < output.Length, "CZ output overflow.");
                    output[dst++] = part[j];
                }
                else
                {
                    dst += CopyRange(part, GetOffset(part, j), output, dst, cache, 0);
                }
            }
        }
        return output;
    }

    private static int GetOffset(byte[] input, int src) => ((input[src] | (input[src + 1] << 8)) - 0x101) * 2;

    private static int CopyRange(byte[] input, int src, byte[] output, int dst, Dictionary<int, (int Start, int Length)> cache, int depth)
    {
        Require(depth <= 1024, "CZ dictionary recursion depth exceeded.");
        if (cache.TryGetValue(src, out var range))
        {
            Require(range.Start >= 0 && dst + range.Length <= output.Length, "CZ cached copy out of bounds.");
            for (int i = 0; i < range.Length; i++) output[dst + i] = output[range.Start + i];
            return range.Length;
        }
        Require(src >= 0 && src + 3 < input.Length, "Invalid CZ dictionary offset.");
        int start = dst;
        if (input[src + 1] == 0)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = input[src];
        }
        else if (GetOffset(input, src) == src)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = 0;
        }
        else
        {
            dst += CopyRange(input, GetOffset(input, src), output, dst, cache, depth + 1);
        }

        if (input[src + 3] == 0)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = input[src + 2];
        }
        else if (GetOffset(input, src + 2) == src)
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = output[start];
        }
        else
        {
            Require(dst < output.Length, "CZ output overflow.");
            output[dst++] = CopyOne(input, GetOffset(input, src + 2), depth + 1);
        }

        cache[src] = (start, dst - start);
        return dst - start;
    }

    private static byte CopyOne(byte[] input, int src, int depth)
    {
        Require(depth <= 1024, "CZ dictionary recursion depth exceeded.");
        Require(src >= 0 && src + 1 < input.Length, "Invalid CZ dictionary offset.");
        if (input[src + 1] == 0) return input[src];
        int next = GetOffset(input, src);
        return next == src ? (byte)0 : CopyOne(input, next, depth + 1);
    }
}

// 5. Bishop BSG
public sealed class BishopBsgImageDecoder() : ClassicImage("image.bishop.bsg", "Bishop BSG", "Bishop", ".bsg", ".bsc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40) return false;
        byte[] h = Bytes(s, 0, Math.Min(0x60, s.Length), 0x60);
        int baseOff = h.Length >= 0x60 && h.AsSpan(0, 16).SequenceEqual("BSS-Composition\0"u8) ? 0x20 : 0;
        if (baseOff + 0x40 > h.Length || !h.AsSpan(baseOff, 13).SequenceEqual("BSS-Graphics\0"u8)) return false;
        byte type = h[baseOff + 0x30];
        byte comp = h[baseOff + 0x31];
        int w = U16(h, baseOff + 0x16), hgt = U16(h, baseOff + 0x18);
        return type <= 2 && comp <= 2 && w > 0 && hgt > 0 && w <= l.MaxImageDimension && hgt <= l.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, Math.Min(0x60, s.Length), 0x60);
        int baseOff = h.Length >= 0x60 && h.AsSpan(0, 16).SequenceEqual("BSS-Composition\0"u8) ? 0x20 : 0;
        int unpackedSize = Size(I32(h, baseOff + 0x12), c.Limits.MaxDecodedImageBytes);
        int w = Size(U16(h, baseOff + 0x16), c.Limits.MaxImageDimension);
        int hgt = Size(U16(h, baseOff + 0x18), c.Limits.MaxImageDimension);
        int offX = BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(baseOff + 0x20, 2));
        int offY = BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(baseOff + 0x22, 2));
        int colorMode = h[baseOff + 0x30];
        int compMode = h[baseOff + 0x31];
        long dataOff = baseOff + I32(h, baseOff + 0x32);
        int dataSize = Size(I32(h, baseOff + 0x36), c.Limits.MaxMemoryCacheBytes);
        int palRel = I32(h, baseOff + 0x3A);
        Bounds(dataOff, dataSize, s.Length);

        byte[]? palette = null;
        if (colorMode == 2 && palRel != 0)
        {
            long palOff = baseOff + palRel;
            Bounds(palOff, 0x400, s.Length);
            palette = Bytes(s, palOff, 0x400, 0x400);
        }

        byte[] packed = Bytes(s, dataOff, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] raw = new byte[unpackedSize];
        int p = 0;
        if (compMode == 0)
        {
            if (colorMode == 1)
            {
                int dst = 0;
                for (int i = 0; i < dataSize / 3 && dst + 2 < raw.Length; i++)
                {
                    raw[dst] = packed[p++];
                    raw[dst + 1] = packed[p++];
                    raw[dst + 2] = packed[p++];
                    dst += 4;
                }
            }
            else
            {
                packed.AsSpan(0, Math.Min(packed.Length, raw.Length)).CopyTo(raw);
            }
        }
        else if (colorMode == 0)
        {
            for (int ch = 0; ch < 4; ch++) UnpackPlane(packed, ref p, raw, ch, 4, compMode == 1);
        }
        else if (colorMode == 1)
        {
            for (int ch = 0; ch < 3; ch++) UnpackPlane(packed, ref p, raw, ch, 4, compMode == 1);
        }
        else
        {
            UnpackPlane(packed, ref p, raw, 0, 1, compMode == 1);
        }

        int rgbaLen = Pixels(w, hgt, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        int srcStride = colorMode == 2 ? w : w * 4;
        Require(raw.Length >= checked(hgt * srcStride), "BSG unpacked buffer smaller than image dimensions.");
        for (int y = 0; y < hgt; y++)
        {
            int sy = (hgt - 1 - y) * srcStride;
            int dy = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int di = dy + x * 4;
                if (colorMode == 2)
                {
                    byte idx = raw[sy + x];
                    if (palette is not null)
                    {
                        rgba[di] = palette[idx * 4 + 2];
                        rgba[di + 1] = palette[idx * 4 + 1];
                        rgba[di + 2] = palette[idx * 4];
                    }
                    else
                    {
                        rgba[di] = rgba[di + 1] = rgba[di + 2] = idx;
                    }
                    rgba[di + 3] = 255;
                }
                else
                {
                    int si = sy + x * 4;
                    rgba[di] = raw[si + 2];
                    rgba[di + 1] = raw[si + 1];
                    rgba[di + 2] = raw[si];
                    rgba[di + 3] = colorMode == 0 ? raw[si + 3] : (byte)255;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, hgt, rgba) { OffsetX = offX, OffsetY = offY }]));
    }

    private static void UnpackPlane(byte[] input, ref int p, byte[] output, int plane, int pixelSize, bool rle)
    {
        if (rle)
        {
            Require(p + 4 <= input.Length, "Truncated BSG RLE length.");
            int remaining = I32(input, p);
            p += 4;
            int dst = plane;
            while (remaining > 0)
            {
                Require(p < input.Length, "Truncated BSG RLE control.");
                sbyte count = unchecked((sbyte)input[p++]);
                remaining--;
                if (count >= 0)
                {
                    for (int i = 0; i <= count; i++)
                    {
                        Require(p < input.Length && dst < output.Length, "BSG RLE literal out of bounds.");
                        output[dst] = input[p++];
                        remaining--;
                        dst += pixelSize;
                    }
                }
                else
                {
                    int run = 1 - count;
                    Require(p < input.Length, "Truncated BSG RLE repeat byte.");
                    byte v = input[p++];
                    remaining--;
                    for (int i = 0; i < run; i++)
                    {
                        Require(dst < output.Length, "BSG RLE repeat out of bounds.");
                        output[dst] = v;
                        dst += pixelSize;
                    }
                }
            }
            return;
        }

        Require(p + 5 <= input.Length, "Truncated BSG LZ header.");
        byte control = input[p++];
        int lzRemain = I32(input, p) - 5;
        p += 4;
        int lzDst = plane;
        while (lzRemain > 0)
        {
            Require(p < input.Length, "Truncated BSG LZ stream.");
            byte val = input[p++];
            lzRemain--;
            if (val == control)
            {
                Require(p < input.Length, "Truncated BSG LZ offset.");
                int offset = input[p++];
                lzRemain--;
                if (offset != control)
                {
                    Require(p < input.Length, "Truncated BSG LZ count.");
                    int count = input[p++];
                    lzRemain--;
                    if (offset > control) offset--;
                    offset *= pixelSize;
                    Require(offset > 0 && lzDst - offset >= 0, "Invalid BSG LZ back-reference.");
                    while (count-- > 0)
                    {
                        Require(lzDst < output.Length, "BSG LZ output overflow.");
                        output[lzDst] = output[lzDst - offset];
                        lzDst += pixelSize;
                    }
                    continue;
                }
            }
            Require(lzDst < output.Length, "BSG LZ output overflow.");
            output[lzDst] = val;
            lzDst += pixelSize;
        }
        for (int i = plane + pixelSize; i < output.Length; i += pixelSize)
            output[i] = unchecked((byte)(output[i] + output[i - pixelSize]));
    }
}

// 6. Riddle Soft GCP (CMP1-compressed BMP)
public sealed class RiddleSoftGcpImageDecoder() : ClassicImage("image.riddlesoft.gcp", "Riddle Soft GCP", "RiddleSoft", ".gcp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 12 || !Magic(s, "CMP1"u8)) return false;
        int dataSize = s.ReadInt32LE(4);
        int packSize = s.ReadInt32LE(8);
        if (dataSize < 54 || packSize <= 0 || 12L + packSize > s.Length) return false;
        try
        {
            byte[] sample = Bytes(s, 12, Math.Min(packSize, 128), 128);
            byte[] head = Wave5Shared.UnpackRiddleCmp(sample, 0x22, 0x22, CancellationToken.None);
            return head[0] == 'B' && head[1] == 'M';
        }
        catch { return false; }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int dataSize = Size(s.ReadInt32LE(4), c.Limits.MaxDecodedImageBytes);
        int packSize = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
        Bounds(12, packSize, s.Length);
        byte[] packed = Bytes(s, 12, packSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = Wave5Shared.UnpackRiddleCmp(packed, dataSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        Require(bmp.Length >= 54 && bmp[0] == 'B' && bmp[1] == 'M', "Decoded GCP payload is not a BMP.");
        int bw = I32(bmp, 0x12), bh = I32(bmp, 0x16), bpp = U16(bmp, 0x1C);
        if (bpp == 24 && (bw & 3) != 0 && bh > 0 && bw > 0 && 54L + (long)bw * bh * 3 == bmp.Length)
        {
            int w = Size(bw, c.Limits.MaxImageDimension);
            int h = Size(bh, c.Limits.MaxImageDimension);
            int rgbaLen = Pixels(w, h, c.Limits);
            byte[] rgba = new byte[rgbaLen];
            int stride = w * 3;
            for (int y = 0; y < h; y++)
            {
                int sy = 54 + (h - 1 - y) * stride;
                int dy = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    rgba[dy + x * 4] = bmp[sy + x * 3 + 2];
                    rgba[dy + x * 4 + 1] = bmp[sy + x * 3 + 1];
                    rgba[dy + x * 4 + 2] = bmp[sy + x * 3];
                    rgba[dy + x * 4 + 3] = 255;
                }
            }
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }
        var (w2, h2, rgba2) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w2, h2, rgba2)]));
    }
}

// 7. GPK2 GFB
public sealed class Gpk2GfbImageDecoder() : ClassicImage("image.gpk2.gfb", "GPK2 GFB", "GPK2", ".gfb")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40 || !Magic(s, "GFB "u8)) return false;
        int w = s.ReadInt32LE(0x1C), h = s.ReadInt32LE(0x20);
        int bpp = s.ReadUInt16LE(0x26);
        int dataOff = s.ReadInt32LE(0x14);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               bpp is 8 or 16 or 24 or 32 && dataOff >= 0x40 && dataOff < s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int packedSize = s.ReadInt32LE(0x0C);
        int unpackedSize = Size(s.ReadInt32LE(0x10), c.Limits.MaxDecodedImageBytes);
        int dataOff = s.ReadInt32LE(0x14);
        int w = Size(s.ReadUInt32LE(0x1C), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x20), c.Limits.MaxImageDimension);
        int bpp = s.ReadUInt16LE(0x26);

        byte[]? palette = null;
        int palColorSize = 4;
        if (bpp == 8 && dataOff > 0x40)
        {
            int palLen = Math.Min(0x400, dataOff - 0x40);
            Bounds(0x40, palLen, s.Length);
            palette = Bytes(s, 0x40, palLen, 0x400);
            palColorSize = Math.Max(3, palLen / 256);
        }

        byte[] raw;
        if (packedSize != 0)
        {
            Bounds(dataOff, packedSize, s.Length);
            byte[] packed = Bytes(s, dataOff, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = ClassicWave4Helper.UnpackLzss(packed, unpackedSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }
        else
        {
            Bounds(dataOff, unpackedSize, s.Length);
            raw = Bytes(s, dataOff, unpackedSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        int stride = raw.Length / h;
        Require(stride >= checked(w * (bpp / 8)), "GFB unpacked stride smaller than image width.");
        bool hasAlpha = false;
        if (bpp == 32)
        {
            for (int p = 3; p < raw.Length; p += 4)
                if (raw[p] > 0) { hasAlpha = true; break; }
        }

        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < h; y++)
        {
            int sy = (h - 1 - y) * stride;
            int dy = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int di = dy + x * 4;
                switch (bpp)
                {
                    case 32:
                        rgba[di] = raw[sy + x * 4 + 2];
                        rgba[di + 1] = raw[sy + x * 4 + 1];
                        rgba[di + 2] = raw[sy + x * 4];
                        rgba[di + 3] = hasAlpha ? raw[sy + x * 4 + 3] : (byte)255;
                        break;
                    case 24:
                        rgba[di] = raw[sy + x * 3 + 2];
                        rgba[di + 1] = raw[sy + x * 3 + 1];
                        rgba[di + 2] = raw[sy + x * 3];
                        rgba[di + 3] = 255;
                        break;
                    case 16:
                        ushort v = (ushort)U16(raw, sy + x * 2);
                        int r = (v >> 11) & 0x1F;
                        int g = (v >> 5) & 0x3F;
                        int b = v & 0x1F;
                        rgba[di] = (byte)((r << 3) | (r >> 2));
                        rgba[di + 1] = (byte)((g << 2) | (g >> 4));
                        rgba[di + 2] = (byte)((b << 3) | (b >> 2));
                        rgba[di + 3] = 255;
                        break;
                    case 8:
                        byte idx = raw[sy + x];
                        if (palette is not null && idx * palColorSize + 2 < palette.Length)
                        {
                            int pi = idx * palColorSize;
                            rgba[di] = palette[pi + 2];
                            rgba[di + 1] = palette[pi + 1];
                            rgba[di + 2] = palette[pi];
                        }
                        else
                        {
                            rgba[di] = rgba[di + 1] = rgba[di + 2] = idx;
                        }
                        rgba[di + 3] = 255;
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported GFB color depth {bpp}.");
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// 8. Key OGGPAK Audio
public sealed class KeyOggPakAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.key.oggpak";
    public string DisplayName => "Key OGGPAK";
    public string EngineFamily => "Key";
    public IReadOnlyList<string> KnownExtensions => [".oggpak"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x13 || source.Length < 0x13)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            byte[] header = Bytes(source, 0, 0x13, 0x13);
            if (!header.AsSpan(0, 6).SequenceEqual("OGGPAK"u8))
                return FormatProbeResult.NoMatch(FormatId);
            long len = U32(header, 0xB);
            if (len < 4 || 0xFL + len > source.Length || !header.AsSpan(0xF, 4).SequenceEqual("OggS"u8))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.98, ["OGGPAK"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            Bounds(0, 0xF, source.Length);
            byte[] header = Bytes(source, 0, 0xF, 0xF);
            if (!header.AsSpan(0, 6).SequenceEqual("OGGPAK"u8))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid OGGPAK header.", virtualName);
            int len = Size(U32(header, 0xB), context.Limits.MaxMemoryCacheBytes);
            Bounds(0xF, len, source.Length);
            byte[] data = new byte[len];
            await source.ReadExactlyAtAsync(0xF, data, context.CancellationToken).ConfigureAwait(false);
            if (data.Length < 4 || !data.AsSpan(0, 4).SequenceEqual("OggS"u8))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "OGGPAK payload is not valid Ogg.", virtualName);
            return Result<DecodedAudio>.Ok(new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }
}
