// Format references: GARbro-Mod (MIT, morkt) ArcFormats/AliceSoft/ImageDCF.cs, Artemis/ImageNekoPNG.cs,
// YuRis/ImageYDG.cs, Circus/ImageCRXD.cs, Malie/ImageDZI.cs, MnoViolet/ImageDIF.cs,
// Qlie/ImageARGB.cs, RealLive/ImageG00Jpeg.cs, AZSys/ImageTYP1.cs, Cmvs/ImagePSB.cs.
using System.IO.Compression;
using System.Numerics;
using System.Text;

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

public sealed class QoiImageDecoder() : ClassicImage("image.qoi", "Quite OK Image", "QOI", ".qoi")
{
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

public sealed class AliceDcfImageDecoder() : ClassicImage("image.alice.dcf", "AliceSoft DCF", "AliceSoft", ".dcf", ".pcf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x1C || s.Length < 0x1C) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x20666364u or 0x20666370u)) return false; // "dcf " / "pcf "
        if (s.ReadInt32LE(8) != 1) return false;
        uint w = s.ReadUInt32LE(0x0C), h = s.ReadUInt32LE(0x10);
        int nameLen = s.ReadInt32LE(0x18);
        return w > 0 && h > 0 && nameLen > 0 && 0x1CL + nameLen <= s.Length;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        return await ReadDcf(name, s, c, 0).ConfigureAwait(false);
    }

    private async ValueTask<DecodedImageSet> ReadDcf(string name, IBinarySource s, OperationContext c, int depth)
    {
        Require(depth < 8, "DCF companion chain is too deep.");
        byte[] header = Bytes(s, 0, 0x1C, c.Limits.MaxMetadataBytes, c.CancellationToken);
        bool isPcf = U32(header, 0) == 0x20666370u;
        long nextPos = 8L + U32(header, 4);
        int width = (int)U32(header, 0x0C);
        int height = (int)U32(header, 0x10);
        int nameLen = I32(header, 0x18);
        Require(nameLen > 0 && 0x1CL + nameLen <= s.Length, "Invalid DCF base name length.");
        byte[] nameBits = Bytes(s, 0x1C, nameLen, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int shift = (nameLen % 7) + 1;
        for (int i = 0; i < nameBits.Length; i++)
            nameBits[i] = (byte)(((nameBits[i] << shift) | (nameBits[i] >> (8 - shift))) & 0xFF);
        Pixels(width, height, c.Limits);
        Require(nextPos >= 0x1CL + nameLen);
        string baseName = Sjis.GetString(nameBits).TrimEnd('\0');

        byte[]? mask = null;
        int ptX = 0, ptY = 0;
        long qntPos = -1;
        for (int guard = 0; guard < 1024; guard++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(nextPos, 8, s.Length);
            uint id = s.ReadUInt32LE(nextPos);
            uint chunkLen = s.ReadUInt32LE(nextPos + 4);
            long payload = nextPos + 8;
            Bounds(payload, chunkLen, s.Length);
            nextPos = checked(payload + chunkLen);
            if (id == 0x6C646664u) // "dfdl"
            {
                if (chunkLen >= 4)
                {
                    int unpacked = s.ReadInt32LE(payload);
                    if (unpacked > 0 && chunkLen > 4)
                    {
                        byte[] comp = Bytes(s, payload + 4, (int)(chunkLen - 4), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                        mask = ClassicWave4Helper.ReadZlibBounded(comp, 0, comp.Length, unpacked, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                    }
                }
            }
            else if (id == 0x6C647470u && chunkLen >= 8) // "ptdl"
            {
                ptX = s.ReadInt32LE(payload);
                ptY = s.ReadInt32LE(payload + 4);
            }
            else if (id is 0x64676364u or 0x64676370u) // "dcgd" / "pcgd"
            {
                qntPos = payload;
                break;
            }
        }
        Require(qntPos >= 0 && qntPos + 4 <= s.Length, "DCF image payload missing.");
        Require(Magic(s, "QNT\0"u8, qntPos), "DCF embedded image is not QNT.");

        using var qntSrc = s.Slice(qntPos, nextPos - qntPos);
        var qntDec = new AliceQntImageDecoder();
        var overlayRes = await qntDec.DecodeAsync(Path.ChangeExtension(name, ".qnt"), qntSrc, c).ConfigureAwait(false);
        if (!overlayRes.IsSuccess)
            throw new FormatFailure(overlayRes.Error!.Code, overlayRes.Error.Message);
        using var overlaySet = overlayRes.Value;
        var overlay = overlaySet.Images[0];

        // Try loading companion base image when available; fall back to standalone embedded QNT overlay.
        DecodedImage? baseImg = null;
        if (c.CompanionResolver is not null && (mask is not null || isPcf) && !string.IsNullOrEmpty(baseName))
        {
            foreach (string ext in (string[])[".qnt", ".pcf"])
            {
                string cand = Path.ChangeExtension(baseName, ext);
                if (cand.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                var baseRes = await c.CompanionResolver.TryOpenCompanionAsync(cand, c).ConfigureAwait(false);
                if (!baseRes.IsSuccess) continue;
                using var bSrc = baseRes.Value;
                var bDec = ext == ".qnt" ? (IImageDecoder)qntDec : this;
                if (!bDec.Probe(cand, bSrc, c.Limits).IsMatch) continue;
                var decoded = bDec == this
                    ? Result<DecodedImageSet>.Ok(await ReadDcf(cand, bSrc, c, depth + 1).ConfigureAwait(false))
                    : await bDec.DecodeAsync(cand, bSrc, c).ConfigureAwait(false);
                if (decoded.IsSuccess && decoded.Value.Images[0].Width == width && decoded.Value.Images[0].Height == height)
                {
                    baseImg = decoded.Value.Images[0];
                    break;
                }
                if (decoded.IsSuccess) decoded.Value.Dispose();
            }
        }

        if (isPcf)
        {
            int canvasBytes = Pixels(width, height, c.Limits);
            byte[] canvas = baseImg is not null ? (byte[])baseImg.Pixels.Clone() : new byte[canvasBytes];
            baseImg?.Dispose();
            int ovW = Math.Min(overlay.Width, width - ptX);
            int ovH = Math.Min(overlay.Height, height - ptY);
            for (int y = Math.Max(0, -ptY); y < ovH; y++)
            for (int x = Math.Max(0, -ptX); x < ovW; x++)
            {
                int src = (y * overlay.Width + x) * 4;
                int dst = ((y + ptY) * width + (x + ptX)) * 4;
                byte sa = overlay.Pixels[src + 3];
                if (sa == 0) continue;
                if (sa == 255 || canvas[dst + 3] == 0)
                {
                    Buffer.BlockCopy(overlay.Pixels, src, canvas, dst, 4);
                }
                else
                {
                    int background = canvas[dst + 3] * (255 - sa);
                    int alpha = sa * 255 + background;
                    for (int channel = 0; channel < 3; channel++)
                        canvas[dst + channel] = (byte)((overlay.Pixels[src + channel] * sa * 255
                            + canvas[dst + channel] * background + alpha / 2) / alpha);
                    canvas[dst + 3] = (byte)((alpha + 127) / 255);
                }
            }
            return new([new DecodedImage(width, height, canvas)]);
        }

        byte[] result = (byte[])overlay.Pixels.Clone();
        if (baseImg is not null && mask is not null && overlay.Width == width && overlay.Height == height)
        {
            int bxCount = width / 16, byCount = height / 16;
            int maskPos = 4;
            for (int by = 0; by < byCount; by++)
            for (int bx = 0; bx < bxCount; bx++)
            {
                if (maskPos >= mask.Length) break;
                if (mask[maskPos++] == 0) continue;
                for (int iy = 0; iy < 16; iy++)
                {
                    int off = ((by * 16 + iy) * width + bx * 16) * 4;
                    Buffer.BlockCopy(baseImg.Pixels, off, result, off, 16 * 4);
                }
            }
        }
        baseImg?.Dispose();
        return new([new DecodedImage(overlay.Width, overlay.Height, result)]);
    }
}

public sealed class ArtemisNekoPngImageDecoder() : ClassicImage("image.artemis.nekopng", "Artemis NekoPNG", "Artemis", ".png")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x60 || s.Length <= 0x60 || s.ReadUInt32LE(0) != 0x40)
            return false;
        Span<byte> hdr = stackalloc byte[0x40];
        s.ReadExactlyAt(0, hdr);
        int firstOff = 0;
        for (int i = 0; i < 8; i++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(i * 4, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(32 + i * 4, 4));
            if (off < 0x40 || len < 32 || (long)off + len > s.Length) return false;
            if (i == 0) firstOff = off;
        }
        if (firstOff + 16 > limits.MaxProbeBytes) return false;
        Span<byte> first = stackalloc byte[16];
        s.ReadExactlyAt(firstOff, first);
        for (int j = 0; j < 16; j++) first[j] -= (byte)(0x77 * j);
        return first[..4].SequenceEqual("RIFF"u8) && first.Slice(8, 4).SequenceEqual("WEBP"u8);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x40, c.Limits.MaxMetadataBytes, c.CancellationToken);
        var slices = new (int W, int H, byte[] Rgba)[8];
        int totalW = 0, totalH = 0;
        for (int i = 0; i < 8; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int off = I32(hdr, i * 4);
            int len = I32(hdr, 32 + i * 4);
            Require(off >= 0x40 && len >= 32);
            byte[] webp = Bytes(s, off, len, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int j = 0; j < 16; j++) webp[j] -= (byte)(0x77 * j);
            var dec = SkiaImageRgba.Decode(webp, c.Limits, c.CancellationToken);
            slices[i] = dec;
            totalW = Math.Max(totalW, dec.Width);
            totalH = checked(totalH + dec.Height);
            Pixels(totalW, totalH, c.Limits);
        }
        byte[] canvas = new byte[Pixels(totalW, totalH, c.Limits)];
        int yPos = 0;
        foreach (var (sw, sh, rgba) in slices)
        {
            int copyRow = Math.Min(sw, totalW) * 4;
            for (int y = 0; y < sh; y++)
                Buffer.BlockCopy(rgba, y * sw * 4, canvas, (yPos + y) * totalW * 4, copyRow);
            yPos += sh;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(totalW, totalH, canvas)]));
    }
}

public sealed class YuRisYdgImageDecoder() : ClassicImage("image.yuris.ydg", "YU-RIS YDG", "YU-RIS", ".ydg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x30 && s.Length >= 0x30 && Magic(s, "YDG\0YU-RIS"u8)
        && s.ReadUInt16LE(0x20) > 0 && s.ReadUInt16LE(0x22) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = Bytes(s, 0, 0x30, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int width = U16(header, 0x20), height = U16(header, 0x22);
        int headerLen = I32(header, 0x10);
        byte[] canvas = new byte[Pixels(width, height, c.Limits)];

        Bounds(headerLen, 4, s.Length);
        int count = Size(s.ReadInt32LE(headerLen), c.Limits.MaxEntryCount);
        Require(count > 0, "YDG has no slices.");
        long tablePos = headerLen + 4L;
        Bounds(tablePos, checked((long)count * 16), s.Length);
        byte[] table = Bytes(s, tablePos, count * 16, c.Limits.MaxIndexBytes, c.CancellationToken);

        int y = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int off = i * 16;
            uint sliceOff = U32(table, off);
            uint sliceSize = U32(table, off + 4);
            int sx = U16(table, off + 8);
            int sh = U16(table, off + 10);
            Require(sx < width && sh > 0 && y < height);
            byte[] sliceData = Bytes(s, sliceOff, Size(sliceSize, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            var (sw, decH, pixels) = sliceData.Length >= 12 && sliceData.AsSpan(0, 4).SequenceEqual("RIFF"u8) && sliceData.AsSpan(8, 4).SequenceEqual("WEBP"u8)
                ? SkiaImageRgba.Decode(sliceData, c.Limits, c.CancellationToken)
                : ClassicWave4Helper.DecodeQoi(sliceData, c.Limits, c.CancellationToken);

            int copyW = Math.Min(sw, width - sx);
            int copyH = Math.Min(Math.Min(decH, sh), height - y);
            if (copyW > 0 && copyH > 0)
            {
                for (int r = 0; r < copyH; r++)
                    Buffer.BlockCopy(pixels, r * sw * 4, canvas, ((y + r) * width + sx) * 4, copyW * 4);
            }
            y += sh;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, canvas)]));
    }
}

public sealed class MalieDziImageDecoder() : ClassicImage("image.malie.dzi", "Malie DZI", "Malie", ".dzi")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 10 || s.Length < 10) return false;
        int take = (int)Math.Min(s.Length, Math.Min(limits.MaxProbeBytes, 64));
        byte[] head = new byte[take];
        s.ReadExactlyAt(0, head);
        if (!head.AsSpan(0, 4).SequenceEqual("DZI\r"u8) && !head.AsSpan(0, 4).SequenceEqual("DZI\n"u8))
            return false;
        string text = Encoding.ASCII.GetString(head);
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        return lines.Length >= 2 && TryParsePair(lines[1], out int w, out int h) && w > 0 && h > 0;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] raw = Bytes(s, 0, Size(s.Length, c.Limits.MaxMetadataBytes), c.Limits.MaxMetadataBytes, c.CancellationToken);
        string[] lines = Encoding.UTF8.GetString(raw).Replace("\r\n", "\n").Split('\n');
        Require(lines.Length >= 4 && lines[0].Trim() == "DZI", "Invalid DZI header.");
        Require(TryParsePair(lines[1], out int width, out int height) && width > 0 && height > 0, "Invalid DZI dimensions.");
        Require(int.TryParse(lines[2].Trim(), out int groupCount) && groupCount > 0, "Invalid DZI group count.");
        Size(groupCount, c.Limits.MaxEntryCount);
        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, "DZI descriptor requires companion tile images in 'tex/'.");

        int cursor = 3;
        long used = 0, tiles = 0;
        List<DecodedImage> groups = [];
        try
        {
            for (int group = 0; group < groupCount; group++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Require(cursor < lines.Length, "Missing DZI group.");
                Require(TryParsePair(lines[cursor++], out int blockW, out int blockH) && blockW > 0 && blockH > 0,
                    "Invalid DZI block dimensions.");
                Require(blockH <= lines.Length - cursor, "Truncated DZI tile grid.");
                tiles += (long)blockW * blockH;
                Size(tiles, c.Limits.MaxEntryCount);
                // Only the primary group has an explicit canvas. Cap auxiliary
                // groups at their own grid extent, preserving transparent cells.
                int w = group == 0 ? width : (int)Math.Min(width, 256L * blockW);
                int h = group == 0 ? height : (int)Math.Min(height, 256L * blockH);
                int length = Pixels(w, h, c.Limits, used);
                used += length;
                var canvas = new byte[length];
                await DrawGroup(lines, cursor, blockW, blockH, w, h, canvas, c).ConfigureAwait(false);
                groups.Add(new(w, h, canvas) { Name = groupCount == 1 ? null : $"group_{group:D3}" });
                cursor += blockH;
            }
            return new(groups);
        }
        catch
        {
            foreach (var group in groups) group.Dispose();
            throw;
        }
    }

    private static async ValueTask DrawGroup(string[] lines, int start, int blockW, int blockH,
        int width, int height, byte[] canvas, OperationContext c)
    {
        bool foundTile = false;
        for (int j = 0; j < blockH; j++)
        {
            string[] cols = lines[start + j].TrimEnd().Split(',');
            Require(cols.Length <= blockW || (cols.Length == blockW + 1L && cols[^1].Length == 0));
            for (int i = 0; i < Math.Min(cols.Length, blockW); i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                string tileName = cols[i].Trim();
                if (tileName.Length == 0) continue;
                Require(tileName.IndexOfAny(['/', '\\', ':', '\0']) < 0 && tileName is not ("." or ".."), "Invalid DZI tile name.");
                IBinarySource? tileSrc = null;
                string tileExt = "";
                foreach (string ext in (string[])[".png", ".mgf", ".bmp", ".jpg", ".webp", ".tga"])
                {
                    var r = await c.CompanionResolver!.TryOpenCompanionAsync($"tex/{tileName}{ext}", c).ConfigureAwait(false);
                    if (r.IsSuccess) { tileSrc = r.Value; tileExt = ext; break; }
                }
                if (tileSrc is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing DZI tile 'tex/{tileName}'.");
                using (tileSrc)
                {
                    using var tile = await ReadTile(tileName + tileExt, tileSrc, c).ConfigureAwait(false);
                    var image = tile.Images[0];
                    int tw = image.Width, th = image.Height;
                    var rgba = image.Pixels;
                    int tx = i * 256, ty = j * 256;
                    int cw = Math.Min(tw, width - tx);
                    int ch = Math.Min(th, height - ty);
                    if (cw <= 0 || ch <= 0) continue;
                    for (int y = 0; y < ch; y++)
                        Buffer.BlockCopy(rgba, y * tw * 4, canvas, ((ty + y) * width + tx) * 4, cw * 4);
                    foundTile = true;
                }
            }
        }
        Require(foundTile, "DZI group produced no pixels.");
    }

    private static async ValueTask<DecodedImageSet> ReadTile(string name, IBinarySource src, OperationContext c)
    {
        IImageDecoder? decoder = Path.GetExtension(name) switch
        {
            ".mgf" => new MgfImageDecoder(),
            ".tga" => new TgaImageDecoder(),
            _ => null
        };
        if (decoder is not null)
        {
            var tile = await decoder.DecodeAsync(name, src, c).ConfigureAwait(false);
            if (!tile.IsSuccess) throw new FormatFailure(tile.Error!.Code, tile.Error.Message);
            return tile.Value;
        }
        var bytes = Bytes(src, 0, src.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(bytes, c.Limits, c.CancellationToken);
        return new([new DecodedImage(w, h, rgba)]);
    }

    private static bool TryParsePair(string line, out int a, out int b)
    {
        a = 0; b = 0;
        string[] parts = line.Trim().Split(',');
        return parts.Length >= 2 && int.TryParse(parts[0], out a) && int.TryParse(parts[1], out b);
    }
}

public sealed class MnoVioletDifImageDecoder() : ClassicImage("image.mnoviolet.dif", "M no Violet DIF", "M no Violet", ".dif")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x7C || s.Length < 0x7C || !Magic(s, "dif\0"u8)) return false;
        Span<byte> h = stackalloc byte[0x7C];
        s.ReadExactlyAt(0, h);
        if (h[4] == 0) return false;
        int pIdx = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x68, 4));
        int idxSize = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x6C, 4));
        int pDiff = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x70, 4));
        int diffCount = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(0x78, 4));
        return pIdx > 0 && idxSize > 0 && pDiff > 0 && diffCount > 0 && 0x7CL + pIdx + pDiff <= s.Length;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x7C, c.Limits.MaxMetadataBytes, c.CancellationToken);
        string baseName = Name(h.AsSpan(4, 100));
        Require(baseName.Length > 0, "DIF missing base image name.");
        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"M no Violet DIF requires companion base image '{baseName}'.");

        IBinarySource? baseSrc = null;
        string foundName = baseName;
        foreach (string ext in (string[])["", ".gra", ".bmp", ".png", ".jpg"])
        {
            string cand = baseName + ext;
            var r = await c.CompanionResolver.TryOpenCompanionAsync(cand, c).ConfigureAwait(false);
            if (r.IsSuccess) { baseSrc = r.Value; foundName = cand; break; }
        }
        if (baseSrc is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Base image '{baseName}' not found for DIF.");

        int w, ht;
        byte[] baseRgba;
        using (baseSrc)
        {
            var gra = new MnoVioletGraImageDecoder();
            if (gra.Probe(foundName, baseSrc, c.Limits).IsMatch)
            {
                var r = await gra.DecodeAsync(foundName, baseSrc, c).ConfigureAwait(false);
                if (!r.IsSuccess) throw new FormatFailure(r.Error!.Code, r.Error.Message);
                using var imgSet = r.Value;
                w = imgSet.Images[0].Width; ht = imgSet.Images[0].Height;
                baseRgba = (byte[])imgSet.Images[0].Pixels.Clone();
            }
            else
            {
                byte[] raw = Bytes(baseSrc, 0, Size(baseSrc.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                (w, ht, baseRgba) = SkiaImageRgba.Decode(raw, c.Limits, c.CancellationToken);
            }
        }

        int srcStride = w * 3;
        int dstStride = (srcStride + 3) & ~3;
        byte[] bgr = new byte[Size((long)dstStride * ht, c.Limits.MaxDecodedImageBytes)];
        for (int y = 0; y < ht; y++)
        {
            int dstRow = (ht - 1 - y) * dstStride;
            int srcRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                bgr[dstRow + x * 3] = baseRgba[srcRow + x * 4 + 2];
                bgr[dstRow + x * 3 + 1] = baseRgba[srcRow + x * 4 + 1];
                bgr[dstRow + x * 3 + 2] = baseRgba[srcRow + x * 4];
            }
        }

        int packedIdx = I32(h, 0x68), idxSize = I32(h, 0x6C);
        int packedDiff = I32(h, 0x70), diffSize = I32(h, 0x74), diffCount = I32(h, 0x78);
        byte[] idxRaw = Bytes(s, 0x7C, Size(packedIdx, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] index = ClassicWave4Helper.UnpackLzss(idxRaw, idxSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] diffRaw = Bytes(s, 0x7CL + packedIdx, Size(packedDiff, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] diffData = ClassicWave4Helper.UnpackLzss(diffRaw, diffSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);

        int dSrc = 0;
        for (int i = 0; i < diffCount; i++)
        {
            Require(i * 8 + 8 <= index.Length, "DIF index truncated.");
            int off = I32(index, i * 8);
            int sz = I32(index, i * 8 + 4);
            Bounds(off, sz, bgr.Length);
            Bounds(dSrc, sz, diffData.Length);
            Buffer.BlockCopy(diffData, dSrc, bgr, off, sz);
            dSrc += sz;
        }
        return new([new DecodedImage(w, ht, ClassicWave4Helper.Bgr24ToRgba(bgr, w, ht, dstStride, flipVertical: true))]);
    }
}

public sealed class QlieArgbImageDecoder() : ClassicImage("image.qlie.argb", "QLIE ARGB", "QLIE", ".argb")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x19 || s.Length < 0x19 || !Magic(s, "ARGBSaveData1\0"u8)) return false;
        if (s.ReadUInt8(0x10) != 3) return false;
        uint imgLen = s.ReadUInt32LE(0x11), maskLen = s.ReadUInt32LE(0x15);
        return imgLen > 0 && maskLen > 0 && 0x19L + imgLen + maskLen <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x19, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int imgLen = Size(U32(h, 0x11), c.Limits.MaxMemoryCacheBytes);
        int maskLen = Size(U32(h, 0x15), c.Limits.MaxMemoryCacheBytes);
        byte[] jpeg = Bytes(s, 0x19, imgLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] png = Bytes(s, 0x19L + imgLen, maskLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var (w, ht, rgba) = SkiaImageRgba.Decode(jpeg, c.Limits, c.CancellationToken);
        var (mw, mh, mask) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        Require(w == mw && ht == mh, "ARGB bitmap and mask dimensions mismatch.");
        byte[] outPx = rgba;
        for (int i = 0; i < w * ht; i++)
            outPx[i * 4 + 3] = mask[i * 4];
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, outPx)]));
    }
}

public sealed class RealLiveG00JpegImageDecoder() : ClassicImage("image.reallive.g00jpeg", "RealLive G00 JPEG", "RealLive", ".g00")
{
    private static readonly byte[] DefaultKey =
    [
        0x45, 0x0C, 0x85, 0xC0, 0x75, 0x14, 0xE5, 0x5D, 0x8B, 0x55, 0xEC, 0xC0, 0x5B, 0x8B, 0xC3, 0x8B,
        0x81, 0xFF, 0x00, 0x00, 0x04, 0x00, 0x85, 0xFF, 0x6A, 0x00, 0x76, 0xB0, 0x43, 0x00, 0x76, 0x49,
        0x00, 0x8B, 0x7D, 0xE8, 0x8B, 0x75, 0xA1, 0xE0, 0x0C, 0x85, 0xC0, 0xC0, 0x75, 0x78, 0x30, 0x44,
        0x00, 0x85, 0xFF, 0x76, 0x37, 0x81, 0x1D, 0xD0, 0xFF, 0x00, 0x00, 0x75, 0x44, 0x8B, 0xB0, 0x43,
        0x45, 0xF8, 0x8D, 0x55, 0xFC, 0x52, 0x00, 0x76, 0x68, 0x00, 0x00, 0x04, 0x00, 0x6A, 0x43, 0x8B,
        0xB1, 0x43, 0x00, 0x6A, 0x05, 0xFF, 0x50, 0xFF, 0xD3, 0xA1, 0xE0, 0x04, 0x00, 0x56, 0x15, 0x2C,
        0x44, 0x00, 0x85, 0xC0, 0x74, 0x09, 0xC3, 0xA1, 0x5F, 0x5E, 0x33, 0x8B, 0xE5, 0x5D, 0xE0, 0x30,
        0x04, 0x00, 0x81, 0xC6, 0x00, 0x00, 0x81, 0xEF, 0x04, 0x00, 0x85, 0x30, 0x44, 0x00, 0x00, 0x00,
        0x5D, 0xC3, 0x8B, 0x55, 0xF8, 0x8D, 0x5E, 0x5B, 0x4D, 0xFC, 0x51, 0xC4, 0x04, 0x5F, 0x8B, 0xE5,
        0x43, 0x00, 0xEB, 0xD8, 0x8B, 0x45, 0xFF, 0x15, 0xE8, 0x83, 0xC0, 0x57, 0x56, 0x52, 0x2C, 0xB1,
        0x01, 0x00, 0x8B, 0x7D, 0xE8, 0x89, 0x00, 0xE8, 0x45, 0xF4, 0x8B, 0x20, 0x50, 0x6A, 0x47, 0x28,
        0x00, 0x50, 0x53, 0xFF, 0x15, 0x34, 0xE4, 0x6A, 0xB1, 0x43, 0x00, 0x0C, 0x8B, 0x45, 0x00, 0x6A,
        0x8B, 0x4D, 0xEC, 0x89, 0x08, 0x8A, 0x85, 0xC0, 0x45, 0xF0, 0x84, 0x8B, 0x45, 0x10, 0x74, 0x05,
        0xF5, 0x28, 0x01, 0x00, 0x83, 0xC4, 0x52, 0x6A, 0x08, 0x89, 0x45, 0x83, 0xC2, 0x20, 0x00, 0xE8,
        0xE8, 0xF4, 0xFB, 0xFF, 0xFF, 0x8B, 0x8B, 0x5D, 0x45, 0x0C, 0x83, 0xC0, 0x74, 0xC5, 0xF8, 0x53,
        0xC4, 0x08, 0x85, 0xC0, 0x75, 0x56, 0x30, 0x44, 0x8B, 0x1D, 0xD0, 0xF0, 0xA1, 0xE0, 0x00, 0x83,
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 9 || s.Length < 9 || s.ReadUInt8(0) != 3) return false;
        int w = s.ReadUInt16LE(1), h = s.ReadUInt16LE(3);
        if (w is 0 or > 0x8000 || h is 0 or > 0x8000) return false;
        byte b0 = (byte)(s.ReadUInt8(5) ^ DefaultKey[0]);
        byte b1 = (byte)(s.ReadUInt8(6) ^ DefaultKey[1]);
        byte b2 = (byte)(s.ReadUInt8(7) ^ DefaultKey[2]);
        return b0 == 0xFF && b1 == 0xD8 && b2 == 0xFF;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] jpeg = Bytes(s, 5, Size(s.Length - 5, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        for (int i = 0; i < jpeg.Length; i++) jpeg[i] ^= DefaultKey[i & 0xFF];
        var (w, h, rgba) = SkiaImageRgba.Decode(jpeg, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class AzSysTyp1ImageDecoder() : ClassicImage("image.azsys.typ1", "AZ System TYP1", "AZ System", ".cpb", ".typ1")
{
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

public sealed class CmvsPsbImageDecoder() : ClassicImage("image.cmvs.psb", "CMVS PSB", "CMVS", ".psb")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x14 && s.Length >= 0x27 && Magic(s, "PSBP"u8);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] input = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(input.Length >= 0x27, "PSBP file too short.");
        byte[] hdr = input.AsSpan(0, 0x14).ToArray();
        int tailOff = input.Length - 0x13;
        for (int i = 4; i < 0x14; i++)
        {
            hdr[i] ^= input[tailOff + 0x10 + (i & 1)];
            hdr[i] -= input[tailOff + (i - 4)];
        }
        int tableOff = I32(hdr, 4);
        int dataOff = I32(hdr, 8);
        int method = U16(hdr, 0x0C);
        int w = U16(hdr, 0x0E), h = U16(hdr, 0x10), bpp = U16(hdr, 0x12);
        Require(bpp is 24 or 32, $"Invalid PSBP bit depth {bpp}.");
        int chCount = bpp / 8;
        int outPixels = Pixels(w, h, c.Limits);
        byte[] output = new byte[checked(w * h * chCount)];

        if (method == 2)
        {
            int planeSize = checked(w * h);
            Bounds(tableOff, chCount * 4, input.Length);
            int[] bitTbl = new int[chCount];
            int off = tableOff + chCount * 4;
            for (int i = 0; i < chCount; i++) { bitTbl[i] = off; off += I32(input, tableOff + i * 4); }
            int dHdr = off;
            Bounds(dHdr, chCount * 4, input.Length);
            int[] dataTbl = new int[chCount];
            off = dHdr + chCount * 4;
            for (int i = 0; i < chCount; i++) { dataTbl[i] = off; off += I32(input, dHdr + i * 4); }

            for (int ch = 0; ch < chCount; ch++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                byte[] plane = UnpackPsbLzss(input, bitTbl[ch], dataTbl[ch], planeSize);
                byte px = 0;
                int dst = ch;
                for (int i = 0; i < planeSize; i++, dst += chCount) { px += plane[i]; output[dst] = px; }
            }
        }
        else if (method == 3)
        {
            int stride = w * chCount;
            int xb = (w + 7) >> 3, yb = (h + 7) >> 3;
            Bounds(tableOff, chCount * 4, input.Length);
            int[] bitTbl = new int[chCount];
            int off = tableOff + chCount * 4;
            for (int i = 0; i < chCount; i++) { bitTbl[i] = off; off += I32(input, tableOff + i * 4); }
            Bounds(dataOff, chCount * 4, input.Length);
            int[] dataTbl = new int[chCount];
            off = dataOff + chCount * 4;
            for (int i = 0; i < chCount; i++) { dataTbl[i] = off; off += I32(input, dataOff + i * 4); }

            for (int ch = 0; ch < chCount; ch++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int src = bitTbl[ch];
                Bounds(src, 12, input.Length);
                int bitLen = I32(input, src);
                Require(bitLen >= (xb * yb + 7) / 8 && I32(input, src + 4) >= 0);
                int lzssBitSrc = checked(src + 12 + bitLen + I32(input, src + 4));
                int planeSize = Size(I32(input, src + 8), w * h);
                byte[] plane = UnpackPsbLzss(input, lzssBitSrc, dataTbl[ch], planeSize);

                int pSrc = 0, flagSrc = src + 12, fillSrc = flagSrc + bitLen, mask = 0x80;
                int dstRow = ch;
                for (int y = 0; y < yb; y++)
                {
                    int bh = Math.Min(8, h - y * 8);
                    int dst = dstRow;
                    for (int x = 0; x < xb; x++)
                    {
                        int bw = Math.Min(8, w - x * 8);
                        if (mask == 0) { flagSrc++; mask = 0x80; }
                        Bounds(flagSrc, 1, input.Length);
                        if ((mask & input[flagSrc]) != 0)
                        {
                            Bounds(fillSrc, 1, input.Length);
                            byte fill = input[fillSrc++];
                            for (int j = 0; j < bh; j++)
                            for (int i = 0; i < bw; i++)
                                output[dst + j * stride + i * chCount] = fill;
                        }
                        else
                        {
                            for (int j = 0; j < bh; j++)
                            for (int i = 0; i < bw; i++)
                                output[dst + j * stride + i * chCount] = plane[pSrc++];
                        }
                        mask >>= 1;
                        dst += 8 * chCount;
                    }
                    dstRow += 8 * stride;
                }
            }
        }
        else
        {
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"PSBP image method {method} is not supported.");
        }

        byte[] rgba = chCount == 4
            ? ClassicWave4Helper.BgraToRgba(output, w, h, w * 4)
            : ClassicWave4Helper.Bgr24ToRgba(output, w, h, w * 3);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte[] UnpackPsbLzss(byte[] input, int bitSrc, int dataSrc, int outputSize)
    {
        byte[] output = new byte[outputSize];
        byte[] frame = new byte[0x1000];
        int dst = 0, mask = 0x80, fPos = 0xFEE;
        while (dst < outputSize)
        {
            if (mask == 0) { mask = 0x80; bitSrc++; }
            Bounds(bitSrc, 1, input.Length);
            if ((mask & input[bitSrc]) != 0)
            {
                Bounds(dataSrc, 2, input.Length);
                int v = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(dataSrc, 2));
                dataSrc += 2;
                int count = (v & 0x0F) + 3;
                int offset = v >> 4;
                for (int i = 0; i < count && dst < outputSize; i++)
                {
                    byte b = frame[(offset + i) & 0xFFF];
                    output[dst++] = b;
                    frame[fPos] = b;
                    fPos = (fPos + 1) & 0xFFF;
                }
            }
            else
            {
                Bounds(dataSrc, 1, input.Length);
                byte b = input[dataSrc++];
                output[dst++] = b;
                frame[fPos] = b;
                fPos = (fPos + 1) & 0xFFF;
            }
            mask >>= 1;
        }
        return output;
    }
}
