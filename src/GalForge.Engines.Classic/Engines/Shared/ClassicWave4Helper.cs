// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal static class ClassicWave4Helper
{
    internal static byte[] ReadZlibBounded(byte[] src, int offset, int length, int expected, long maxBytes, CancellationToken ct)
    {
        if (offset < 0 || length < 0 || (long)offset + length > src.Length)
            throw new FormatFailure(DiagnosticCode.MalformedData, "Truncated zlib payload.");
        int cap = Size(expected, maxBytes);
        byte[] output = new byte[cap];
        using var z = new ZLibStream(new MemoryStream(src, offset, length, false), CompressionMode.Decompress);
        int total = 0;
        while (total < cap)
        {
            if ((total & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int n = z.Read(output, total, cap - total);
            if (n <= 0) break;
            total += n;
        }
        Require(total == cap && z.ReadByte() == -1, "Invalid zlib output length.");
        return output;
    }

    internal static byte[] UnpackLzss(
        ReadOnlySpan<byte> src,
        int expectedLength,
        long maxBytes,
        CancellationToken ct,
        byte frameFill = 0,
        int initPos = 0xFEE)
    {
        int outLen = Size(expectedLength, maxBytes);
        byte[] output = new byte[outLen];
        byte[] frame = new byte[0x1000];
        if (frameFill != 0) Array.Fill(frame, frameFill);
        int srcPos = 0;
        int dstPos = 0;
        int framePos = initPos & 0xFFF;
        int flags = 0;

        while (dstPos < outLen)
        {
            if ((dstPos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            flags >>= 1;
            if ((flags & 0x100) == 0)
            {
                if (srcPos >= src.Length) break;
                flags = src[srcPos++] | 0xFF00;
            }
            if ((flags & 1) != 0)
            {
                if (srcPos >= src.Length) break;
                byte b = src[srcPos++];
                output[dstPos++] = b;
                frame[framePos] = b;
                framePos = (framePos + 1) & 0xFFF;
            }
            else
            {
                if (srcPos + 1 >= src.Length) break;
                int lo = src[srcPos++];
                int hi = src[srcPos++];
                int offset = lo | ((hi & 0xF0) << 4);
                int count = (hi & 0x0F) + 3;
                for (int i = 0; i < count && dstPos < outLen; i++)
                {
                    byte b = frame[(offset + i) & 0xFFF];
                    output[dstPos++] = b;
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                }
            }
        }
        Require(dstPos == outLen, "Truncated LZSS stream.");
        return output;
    }

    internal static void BgraToRgbaInPlace(byte[] buf)
    {
        for (int i = 0; i + 3 < buf.Length; i += 4)
            (buf[i], buf[i + 2]) = (buf[i + 2], buf[i]);
    }

    internal static byte[] Bgr24ToRgba(ReadOnlySpan<byte> bgr, int width, int height, int stride, bool flipVertical = false)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int sy = flipVertical ? height - 1 - y : y;
            int src = sy * stride;
            int dst = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                rgba[dst] = bgr[src + 2];
                rgba[dst + 1] = bgr[src + 1];
                rgba[dst + 2] = bgr[src];
                rgba[dst + 3] = 255;
                src += 3;
                dst += 4;
            }
        }
        return rgba;
    }

    internal static byte[] Gray8ToRgba(ReadOnlySpan<byte> gray, int width, int height, int stride, bool flipVertical = false)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int sy = flipVertical ? height - 1 - y : y;
            int src = sy * stride;
            int dst = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                byte v = gray[src++];
                rgba[dst] = v; rgba[dst + 1] = v; rgba[dst + 2] = v; rgba[dst + 3] = 255;
                dst += 4;
            }
        }
        return rgba;
    }

    internal static byte[] Indexed8ToRgba(ReadOnlySpan<byte> indices, ReadOnlySpan<byte> paletteBgrx, int width, int height, int stride, bool flipVertical = false, bool useAlpha = false)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int sy = flipVertical ? height - 1 - y : y;
            int src = sy * stride;
            int dst = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int p = indices[src++] * 4;
                rgba[dst] = paletteBgrx[p + 2];
                rgba[dst + 1] = paletteBgrx[p + 1];
                rgba[dst + 2] = paletteBgrx[p];
                rgba[dst + 3] = useAlpha ? paletteBgrx[p + 3] : (byte)255;
                dst += 4;
            }
        }
        return rgba;
    }

    internal static byte[] BgraToRgba(ReadOnlySpan<byte> bgra, int width, int height, int stride, bool flipVertical = false, bool opaque = false)
    {
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int sy = flipVertical ? height - 1 - y : y;
            int src = sy * stride;
            int dst = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                rgba[dst] = bgra[src + 2];
                rgba[dst + 1] = bgra[src + 1];
                rgba[dst + 2] = bgra[src];
                rgba[dst + 3] = opaque ? (byte)255 : bgra[src + 3];
                src += 4;
                dst += 4;
            }
        }
        return rgba;
    }

    internal static (int Width, int Height, byte[] Rgba) DecodeQoi(ReadOnlySpan<byte> data, ResourceLimits limits, CancellationToken ct)
    {
        if (data.Length < 22 || !data[..4].SequenceEqual("qoif"u8))
            throw new FormatFailure(DiagnosticCode.MalformedData, "Invalid QOI header.");
        int w = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        int h = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        int channels = data[12];
        if (channels is not (3 or 4))
            throw new FormatFailure(DiagnosticCode.MalformedData, "Invalid QOI channel count.");
        int totalBytes = Pixels(w, h, limits);
        byte[] rgba = new byte[totalBytes];
        Require(BinaryPrimitives.ReadUInt64BigEndian(data[^8..]) == 1, "Invalid QOI end marker.");
        Span<uint> index = stackalloc uint[64];
        index.Clear();
        byte r = 0, g = 0, b = 0, a = 255;
        int src = 14;
        int end = data.Length - 8;
        int dst = 0;
        int run = 0;

        while (dst < totalBytes)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (run > 0)
            {
                run--;
            }
            else
            {
                Require(src < end, "Truncated QOI stream.");
                int b1 = data[src++];
                if (b1 == 0xFE) Bounds(src, 3, end);
                if (b1 == 0xFF) Bounds(src, 4, end);
                if ((b1 & 0xC0) == 0x80) Bounds(src, 1, end);
                if (b1 == 0xFE && src + 3 <= end)
                {
                    r = data[src++]; g = data[src++]; b = data[src++];
                }
                else if (b1 == 0xFF && src + 4 <= end)
                {
                    r = data[src++]; g = data[src++]; b = data[src++]; a = data[src++];
                }
                else if ((b1 & 0xC0) == 0x00)
                {
                    uint p = index[b1 & 0x3F];
                    r = (byte)p; g = (byte)(p >> 8); b = (byte)(p >> 16); a = (byte)(p >> 24);
                }
                else if ((b1 & 0xC0) == 0x40)
                {
                    r += (byte)(((b1 >> 4) & 3) - 2);
                    g += (byte)(((b1 >> 2) & 3) - 2);
                    b += (byte)((b1 & 3) - 2);
                }
                else if ((b1 & 0xC0) == 0x80 && src < end)
                {
                    int b2 = data[src++];
                    int vg = (b1 & 0x3F) - 32;
                    r += (byte)(vg - 8 + ((b2 >> 4) & 0x0F));
                    g += (byte)vg;
                    b += (byte)(vg - 8 + (b2 & 0x0F));
                }
                else if ((b1 & 0xC0) == 0xC0)
                {
                    run = b1 & 0x3F;
                    Require(run < (totalBytes - dst) / 4);
                }
                index[(r * 3 + g * 5 + b * 7 + a * 11) & 63] = (uint)(r | (g << 8) | (b << 16) | (a << 24));
            }
            rgba[dst++] = r;
            rgba[dst++] = g;
            rgba[dst++] = b;
            rgba[dst++] = a;
        }
        return (w, h, rgba);
    }
}
