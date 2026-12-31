// Format reference (MIT): GARbro-Mod ArcFormats/Seraphim/ImageSeraph.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class SeraphImageCodec
{
    internal static bool MatchesRgbVariant(IBinarySource s, ResourceLimits l, ReadOnlySpan<byte> sig, bool hasAlpha)
    {
        if (s.Length < 0x11 || l.MaxProbeBytes < 0x11 || !Magic(s, sig)) return false;
        int w = s.ReadUInt16LE(8);
        int h = s.ReadUInt16LE(10);
        int packedSize = s.ReadInt32LE(12);
        if (w <= 0 || h <= 0 || packedSize <= 0) return false;
        if (w > l.MaxImageDimension || h > l.MaxImageDimension || (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        if (hasAlpha)
        {
            if (0x10L + packedSize + 4 >= s.Length) return false;
        }
        else if (packedSize > s.Length - 0x10)
        {
            return false;
        }
        return (s.ReadUInt8(0x10) & 0xF0) != 0xF0;
    }

    internal static void UnpackRgb(
        ReadOnlySpan<byte> src, byte[] output, int width, int height, int pixelSize, CancellationToken ct)
    {
        int stride = checked(width * pixelSize);
        int pos = 0;
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (pos >= src.Length) break;
            int ctl = src[pos++];
            Require((ctl & 0xF0) != 0xF0, "Invalid Seraphim RGB control code.");
            int count;
            if ((ctl & 0x80) == 0)
            {
                if ((ctl & 0x40) != 0)
                {
                    count = (ctl & 0x3F) + 2;
                    Require(pos < src.Length && dst + count <= output.Length, "Invalid Seraphim RGB fill run.");
                    output.AsSpan(dst, count).Fill(src[pos++]);
                }
                else
                {
                    count = (ctl & 0x3F) + 1;
                    int copy = Math.Min(count, Math.Min(src.Length - pos, output.Length - dst));
                    src.Slice(pos, copy).CopyTo(output.AsSpan(dst, copy));
                    pos += copy;
                    if (copy < count) break;
                }
            }
            else if ((ctl & 0x40) == 0)
            {
                Require(pos < src.Length, "Truncated Seraphim RGB op count.");
                count = src[pos++] | ((ctl & 0x0F) << 8);
                switch ((ctl >> 4) & 3)
                {
                    case 0:
                        count += 2;
                        Require(pos < src.Length && dst + count <= output.Length, "Invalid Seraphim RGB long fill.");
                        output.AsSpan(dst, count).Fill(src[pos++]);
                        break;
                    case 1:
                        count++;
                        Wave7Batch1Helper.CopyOverlapped(output, dst - stride, dst, count);
                        break;
                    case 2:
                        count++;
                        Wave7Batch1Helper.CopyOverlapped(output, dst - 2 * stride, dst, count);
                        break;
                    case 3:
                        count++;
                        Wave7Batch1Helper.CopyOverlapped(output, dst - 4 * stride, dst, count);
                        break;
                }
            }
            else if ((ctl & 0x30) == 0)
            {
                Require(pos < src.Length, "Truncated Seraphim RGB repeat count.");
                count = src[pos++] + ((ctl & 7) << 8) + 1;
                int x = (ctl & 8) != 0 ? pixelSize * 2 : pixelSize;
                int total = checked((count + 1) * x);
                Require(pos + x <= src.Length && dst + total <= output.Length, "Invalid Seraphim RGB pattern repeat.");
                src.Slice(pos, x).CopyTo(output.AsSpan(dst, x));
                pos += x;
                Wave7Batch1Helper.CopyOverlapped(output, dst, dst + x, count * x);
                count = total;
            }
            else if ((ctl & 0x20) == 0)
            {
                Require(pos + 1 < src.Length, "Truncated Seraphim RGB pixel copy.");
                int offset = src[pos++] + ((ctl & 0x0F) << 8) + 1;
                count = src[pos++] + 1;
                int copySrc = dst - pixelSize * offset;
                count = Math.Min(count * pixelSize, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, copySrc, dst, count);
            }
            else
            {
                Require(pos + 1 < src.Length, "Truncated Seraphim RGB byte copy.");
                int offset = src[pos++] + ((ctl & 0x0F) << 8) + 1;
                count = src[pos++] + 1;
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
            }
            Require(count > 0, "Zero-length Seraphim RGB opcode.");
            dst += count;
        }
    }

    internal static byte[] UnpackBytes(ReadOnlySpan<byte> src, int width, int height, CancellationToken ct)
    {
        int total = checked(width * height);
        byte[] output = new byte[checked(total + width)];
        int pos = 0;
        int dst = 0;
        while (dst < total)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (pos >= src.Length) break;
            int next = src[pos++];
            Require((next & 0xF0) != 0xF0, "Invalid Seraphim byte control code.");
            int count;
            if ((next & 0x80) == 0)
            {
                if ((next & 0x40) != 0)
                {
                    count = (next & 0x3F) + 2;
                    Require(pos < src.Length && dst + count <= output.Length, "Invalid Seraphim byte fill run.");
                    output.AsSpan(dst, count).Fill(src[pos++]);
                }
                else
                {
                    count = (next & 0x3F) + 1;
                    int copy = Math.Min(count, Math.Min(src.Length - pos, output.Length - dst));
                    src.Slice(pos, copy).CopyTo(output.AsSpan(dst, copy));
                    pos += copy;
                    if (copy < count) break;
                }
            }
            else if ((next & 0x40) == 0)
            {
                Require(pos < src.Length, "Truncated Seraphim byte op count.");
                count = src[pos++] | ((next & 0x0F) << 8);
                switch ((next >> 4) & 3)
                {
                    case 0:
                        count += 2;
                        Require(pos < src.Length && dst + count <= output.Length, "Invalid Seraphim byte long fill.");
                        output.AsSpan(dst, count).Fill(src[pos++]);
                        break;
                    case 1:
                        count++;
                        Wave7Batch1Helper.CopyOverlapped(output, dst - width, dst, count);
                        break;
                    case 2:
                        count++;
                        Wave7Batch1Helper.CopyOverlapped(output, dst - 2 * width, dst, count);
                        break;
                    case 3:
                        count++;
                        Wave7Batch1Helper.CopyOverlapped(output, dst - 4 * width, dst, count);
                        break;
                }
            }
            else if ((next & 0x20) == 0)
            {
                Require(pos < src.Length, "Truncated Seraphim byte repeat count.");
                count = src[pos++] + ((next & 7) << 8) + 1;
                int x = ((next >> 3) & 3) switch { 0 => 2, 1 => 4, 2 => 8, _ => 16 };
                int totalRun = checked((count + 1) * x);
                Require(pos + x <= src.Length && dst + totalRun <= output.Length, "Invalid Seraphim byte pattern repeat.");
                src.Slice(pos, x).CopyTo(output.AsSpan(dst, x));
                pos += x;
                Wave7Batch1Helper.CopyOverlapped(output, dst, dst + x, count * x);
                count = totalRun;
            }
            else
            {
                Require(pos + 1 < src.Length, "Truncated Seraphim byte copy.");
                int offset = src[pos++] | ((next & 0x0F) << 8);
                count = src[pos++] + 1;
                Wave7Batch1Helper.CopyOverlapped(output, dst - 1 - offset, dst, count);
            }
            dst += count;
        }
        return output;
    }

    internal static DecodedImageSet DecodeBgrFlipped(
        IBinarySource s, OperationContext c, int pixelSize)
    {
        byte[] hdr = Bytes(s, 0, 0x10, 0x10);
        int ox = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(4, 2));
        int oy = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(6, 2));
        int w = U16(hdr, 8);
        int h = U16(hdr, 10);
        int packedSize = I32(hdr, 12);
        int rgbaLen = Pixels(w, h, c.Limits);
        Require(packedSize > 0 && packedSize <= s.Length - 0x10, "Invalid Seraphim packed size.");
        byte[] packed = Bytes(s, 0x10, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int stride = checked(w * pixelSize);
        byte[] raw = new byte[checked(stride * h)];
        UnpackRgb(packed, raw, w, h, pixelSize, c.CancellationToken);

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = (h - 1 - y) * stride;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int sp = srcRow + x * pixelSize;
                int dp = dstRow + x * 4;
                rgba[dp] = raw[sp + 2];
                rgba[dp + 1] = raw[sp + 1];
                rgba[dp + 2] = raw[sp];
                rgba[dp + 3] = pixelSize == 4 ? raw[sp + 3] : (byte)255;
            }
        }
        return new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]);
    }
}

internal sealed class SeraphimCfImage()
    : ClassicImage("image.seraphim.cf", "Seraphim CF Image", "Seraphim", ".cts")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        SeraphImageCodec.MatchesRgbVariant(s, l, "CF"u8, hasAlpha: false);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c) =>
        ValueTask.FromResult(SeraphImageCodec.DecodeBgrFlipped(s, c, pixelSize: 3));
}

internal sealed class SeraphimCtImage()
    : ClassicImage("image.seraphim.ct", "Seraphim CT Image", "Seraphim", ".cts")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        SeraphImageCodec.MatchesRgbVariant(s, l, "CT"u8, hasAlpha: true);

    internal static bool TryDecodeCtToRgba(
        ReadOnlySpan<byte> data, ResourceLimits limits, CancellationToken ct,
        out int width, out int height, out int ox, out int oy, out byte[] rgba)
    {
        width = height = ox = oy = 0;
        rgba = [];
        if (data.Length < 0x15 || data[0] != (byte)'C' || data[1] != (byte)'T')
            return false;
        ox = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(4, 2));
        oy = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(6, 2));
        width = U16(data, 8);
        height = U16(data, 10);
        int packedSize = I32(data, 12);
        if (width <= 0 || height <= 0 || packedSize <= 0 || 0x10L + packedSize + 4 >= data.Length)
            return false;
        int rgbaLen = Pixels(width, height, limits);
        int stride = checked(width * 3);
        byte[] rgb = new byte[checked(stride * height)];
        SeraphImageCodec.UnpackRgb(data.Slice(0x10, packedSize), rgb, width, height, 3, ct);
        int alphaPos = 0x10 + packedSize + 4;
        byte[] alpha = SeraphImageCodec.UnpackBytes(data[alphaPos..], width, height, ct);
        rgba = new byte[rgbaLen];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int srcY = height - 1 - y;
            int rgbRow = srcY * stride;
            int aRow = srcY * width;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int sp = rgbRow + x * 3;
                int dp = dstRow + x * 4;
                rgba[dp] = rgb[sp + 2];
                rgba[dp + 1] = rgb[sp + 1];
                rgba[dp + 2] = rgb[sp];
                int v = Math.Min(alpha[aRow + x] * 0xFF / 0x64, 0xFF);
                rgba[dp + 3] = (byte)~v;
            }
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] all = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(TryDecodeCtToRgba(all, c.Limits, c.CancellationToken, out int w, out int h, out int ox, out int oy, out byte[] rgba),
            "Invalid Seraphim CT image.");
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }
}

internal sealed class SeraphimCbImage()
    : ClassicImage("image.seraphim.cb", "Seraphim CB Image", "Seraphim", ".cb", ".clb")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CB"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x11 || l.MaxProbeBytes < 0x11 || !Magic(s, "CB"u8))
            return false;
        int colors = s.ReadUInt16LE(2);
        int w = s.ReadInt16LE(8);
        int h = s.ReadInt16LE(10);
        int packedSize = s.ReadInt32LE(12);
        if (w <= 0 || h <= 0 || colors > 0x100 || packedSize <= 0) return false;
        if (w > l.MaxImageDimension || h > l.MaxImageDimension || (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        long dataOff = 0x10L + colors * 3L;
        if (dataOff >= s.Length) return false;
        return l.MaxProbeBytes <= dataOff || (s.ReadUInt8(dataOff) & 0xF0) != 0xF0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x10, 0x10);
        int colors = U16(hdr, 2);
        int ox = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(4, 2));
        int oy = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(6, 2));
        int w = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(8, 2));
        int h = BinaryPrimitives.ReadInt16LittleEndian(hdr.AsSpan(10, 2));
        Require(w > 0 && h > 0 && colors <= 0x100, "Invalid Seraphim CB dimensions or palette size.");
        int rgbaLen = Pixels(w, h, c.Limits);
        long palBytes = colors * 3L;
        Bounds(0x10, palBytes, s.Length);
        byte[] palette = palBytes > 0 ? Bytes(s, 0x10, palBytes, palBytes) : [];
        long dataOff = 0x10L + palBytes;
        byte[] packed = Bytes(s, dataOff, s.Length - dataOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] indexed = SeraphImageCodec.UnpackBytes(packed, w, h, c.CancellationToken);

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = (h - 1 - y) * w;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int idx = indexed[srcRow + x];
                int dp = dstRow + x * 4;
                if (idx < colors)
                {
                    int p = idx * 3;
                    rgba[dp] = palette[p];
                    rgba[dp + 1] = palette[p + 1];
                    rgba[dp + 2] = palette[p + 2];
                }
                rgba[dp + 3] = 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }
}

internal sealed class SeraphimCxImage()
    : ClassicImage("image.seraphim.cx", "Seraphim CX Image", "Seraphim", ".cts")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        SeraphImageCodec.MatchesRgbVariant(s, l, "CX"u8, hasAlpha: false);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c) =>
        ValueTask.FromResult(SeraphImageCodec.DecodeBgrFlipped(s, c, pixelSize: 4));
}
