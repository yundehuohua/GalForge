// Format references: GARbro-Mod (MIT, morkt) ArcFormats/FC01/ImageTIL.cs, ImageWM2.cs, ImageWMK.cs,
// G2/ImageBGRA.cs, GsPack/ImageGS.cs, HuneX/ImageCBG.cs, HuneX/Decoder.cs,
// Crowd/ImageCRZ.cs, ImageCWL.cs, ImageCWP.cs, ImageGAX.cs, ImageZBM.cs,
// Cyberworks/ImageTB1.cs, Softpal/ImageBPIC.cs, Softpal/ImagePIC.cs, Xuse/ImageP.cs.
using System.Text;

namespace GalForge.Engines.Classic;

public sealed class Fc01TilImageDecoder() : ClassicImage("image.fc01.til", "FC01 TIL", "F&C", ".til")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14 || !Magic(s, "TIL0"u8)) return false;
        int w = s.ReadInt32LE(4), h = s.ReadInt32LE(8), tw = s.ReadInt32LE(0x0C), th = s.ReadInt32LE(0x10);
        return w > 0 && h > 0 && tw > 0 && th > 0 && w >= tw && h >= th;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int w = I32(h, 4), ht = I32(h, 8), tw = I32(h, 0x0C), th = I32(h, 0x10);
        Require(tw > 0 && th > 0 && w % tw == 0 && ht % th == 0);
        int stride = w * 4;
        byte[] bgra = new byte[Pixels(w, ht, c.Limits)];
        int cols = w / tw, rows = ht / th;
        long pos = 0x14;
        for (int ty = 0; ty < rows; ty++)
        for (int tx = 0; tx < cols; tx++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            for (int y = 0; y < th; y++)
            {
                Bounds(pos, 8, s.Length);
                uint lineLen = s.ReadUInt32LE(pos);
                int hasData = s.ReadInt32LE(pos + 4);
                Require(lineLen >= 8);
                Bounds(pos, lineLen, s.Length);
                if (hasData != 0)
                {
                    Bounds(pos + 8, 8, s.Length);
                    int offPx = checked(s.ReadInt32LE(pos + 8) * 4);
                    int lenPx = checked(s.ReadInt32LE(pos + 12) * 4);
                    Bounds(offPx, lenPx, tw * 4);
                    Require(16L + lenPx <= lineLen);
                    int dst = (ty * th + y) * stride + tx * tw * 4 + offPx;
                    Bounds(dst, lenPx, bgra.Length);
                    byte[] seg = Bytes(s, pos + 16, lenPx, bgra.Length, c.CancellationToken);
                    Buffer.BlockCopy(seg, 0, bgra, dst, lenPx);
                }
                pos = checked(pos + lineLen);
            }
        }
        ClassicWave4Helper.BgraToRgbaInPlace(bgra);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, bgra)]));
    }
}

public sealed class Fc01Wm2ImageDecoder() : ClassicImage("image.fc01.wm2", "FC01 WM2", "F&C", ".wm2")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 12 || s.Length < 12 || s.ReadUInt32LE(0) != 0x302E32) return false;
        uint w = s.ReadUInt32LE(4), h = s.ReadUInt32LE(8);
        return w is > 0 and <= 0x8000 && h is > 0 and <= 0x8000 && 12L + h * 16L <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = (int)s.ReadUInt32LE(4), h = (int)s.ReadUInt32LE(8);
        Pixels(w, h, c.Limits);
        byte[] gray = new byte[checked(w * h)];
        byte[] table = Bytes(s, 12, checked(h * 16), c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataPos = 12L + h * 16L;
        for (int y = 0; y < h; y++)
        {
            if (I32(table, y * 16) == 0) continue;
            int xOff = I32(table, y * 16 + 4);
            int len = I32(table, y * 16 + 8);
            int relPos = I32(table, y * 16 + 12);
            Require(relPos >= 0);
            Bounds(xOff, len, w);
            byte[] seg = Bytes(s, dataPos + relPos, len, gray.Length, c.CancellationToken);
            Buffer.BlockCopy(seg, 0, gray, y * w + xOff, len);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, ClassicWave4Helper.Gray8ToRgba(gray, w, h, w))]));
    }
}

public sealed class Fc01WmkImageDecoder() : ClassicImage("image.fc01.wmk", "FC01 WMK", "F&C", ".wmk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < 8 || s.Length < 0x11) return false;
        uint w = s.ReadUInt32LE(0), h = s.ReadUInt32LE(4);
        return w > 0 && h > 0 && (long)w * h + 0x10 == s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = (int)s.ReadUInt32LE(0), h = (int)s.ReadUInt32LE(4);
        Pixels(w, h, c.Limits);
        byte[] gray = Bytes(s, 8, checked(w * h), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, ClassicWave4Helper.Gray8ToRgba(gray, w, h, w))]));
    }
}

public sealed class G2BgraImageDecoder() : ClassicImage("image.g2.bgra", "G2 BGRA", "G2", ".bgra", ".argb", ".arg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x10 && s.Length >= 0x10 && Magic(s, "BGRA"u8)
        && s.ReadUInt32LE(4) == 0x08080808u && s.ReadUInt32LE(8) > 0 && s.ReadUInt32LE(12) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = (int)s.ReadUInt32LE(8), h = (int)s.ReadUInt32LE(12);
        byte[] bgra = Bytes(s, 0x10, Pixels(w, h, c.Limits), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        ClassicWave4Helper.BgraToRgbaInPlace(bgra);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, bgra)]));
    }
}

public sealed class GsPackImageDecoder() : ClassicImage("image.gspack.gs", "GsPack Image", "GsWin", ".gsp", ".pic", ".gs")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x20 || s.Length < 0x28) return false;
        if (s.ReadUInt32LE(0) == 0x00040000u)
        {
            uint packed = s.ReadUInt32LE(4), hdr = s.ReadUInt32LE(12);
            int w = (int)s.ReadUInt32LE(20), h = (int)s.ReadUInt32LE(24), bpp = s.ReadInt32LE(28);
            return hdr >= 0x20 && hdr < s.Length && (long)packed + hdr <= s.Length && w > 0 && h > 0 && bpp is 8 or 16 or 24 or 32;
        }
        // GsWin 2.0 headerless format: require matching extension.
        if (!Extension(name)) return false;
        uint p = s.ReadUInt32LE(0), gw = s.ReadUInt32LE(0x10), gh = s.ReadUInt32LE(0x14);
        int gbpp = s.ReadInt32LE(0x18);
        if (gw is 0 or > 0x4000 || gh is 0 or > 0x4000 || gbpp is not (8 or 24 or 32)) return false;
        long rawLen = (long)gw * gh * (gbpp / 8) + (gbpp == 8 ? 0x400 : 0);
        long rem = s.Length - 0x28;
        return p == 0 ? rem == rawLen : p <= rem;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        if (s.ReadUInt32LE(0) == 0x00040000u)
        {
            uint packedLen = s.ReadUInt32LE(4), hdrSize = s.ReadUInt32LE(12);
            int w = (int)s.ReadUInt32LE(20), h = (int)s.ReadUInt32LE(24), bpp = s.ReadInt32LE(28);
            int extra = hdrSize >= 0x2C ? s.ReadInt32LE(32) : 0;
            int ox = hdrSize >= 0x2C ? s.ReadInt32LE(36) : 0;
            int oy = hdrSize >= 0x2C ? s.ReadInt32LE(40) : 0;
            Pixels(w, h, c.Limits);
            int expected = checked(w * h * ((bpp + 7) / 8) + (bpp == 8 ? 0x400 : 0));
            byte[] packed = Bytes(s, hdrSize, Size(packedLen, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            byte[] raw = ClassicWave4Helper.UnpackLzss(packed, expected, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
            byte[] rgba = DecodeRaw(raw, w, h, bpp, bpp == 32 && extra != 0);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
        }

        uint p = s.ReadUInt32LE(0);
        int gw = (int)s.ReadUInt32LE(0x10), gh = (int)s.ReadUInt32LE(0x14), gbpp = s.ReadInt32LE(0x18);
        Pixels(gw, gh, c.Limits);
        int gExp = checked(gw * gh * (gbpp / 8) + (gbpp == 8 ? 0x400 : 0));
        byte[] gRaw = p == 0
            ? Bytes(s, 0x28, gExp, c.Limits.MaxDecodedImageBytes, c.CancellationToken)
            : ClassicWave4Helper.UnpackLzss(Bytes(s, 0x28, Size(p, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken), gExp, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(gw, gh, DecodeRaw(gRaw, gw, gh, gbpp, checkAlpha: true))]));
    }

    private static byte[] DecodeRaw(byte[] raw, int w, int h, int bpp, bool checkAlpha)
    {
        if (bpp == 8)
            return ClassicWave4Helper.Indexed8ToRgba(raw.AsSpan(0x400), raw.AsSpan(0, 0x400), w, h, w);
        if (bpp == 16)
        {
            byte[] rgba = new byte[checked(w * h * 4)];
            for (int i = 0; i < w * h; i++)
            {
                ushort v = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i * 2, 2));
                rgba[i * 4] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                rgba[i * 4 + 1] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                rgba[i * 4 + 2] = (byte)((v & 0x1F) * 255 / 31);
                rgba[i * 4 + 3] = 255;
            }
            return rgba;
        }
        if (bpp == 24)
            return ClassicWave4Helper.Bgr24ToRgba(raw, w, h, w * 3);
        bool hasAlpha = false;
        if (checkAlpha)
            for (int i = 3; i < raw.Length; i += 4) if (raw[i] != 0) { hasAlpha = true; break; }
        return ClassicWave4Helper.BgraToRgba(raw, w, h, w * 4, opaque: !hasAlpha);
    }
}

public sealed class HuneXCbgImageDecoder() : ClassicImage("image.hunex.cbg", "HuneX CBG", "HuneX", ".cbg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x30 && s.Length >= 0x30 && Magic(s, "CompressedBG_MT\0"u8)
        && s.ReadUInt32LE(0x10) > 0 && s.ReadUInt32LE(0x14) > 0 && s.ReadUInt32LE(0x18) > 0
        && s.ReadInt32LE(0x1C) is 8 or 24 or 32;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int w = (int)U32(data, 0x10), ht = (int)U32(data, 0x14), stripeH = (int)U32(data, 0x18), bpp = I32(data, 0x1C);
        Pixels(w, ht, c.Limits);
        int pxSize = bpp / 8;
        int stride = w * pxSize;
        Require(stripeH > 0);
        int count = checked((ht + stripeH - 1) / stripeH);
        Bounds(0x30, checked((long)count * 4), data.Length);
        byte[] output = new byte[checked(stride * ht)];

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = checked((int)U32(data, 0x30 + i * 4));
            Bounds(pos, 4, data.Length);
            int sh = Math.Min(stripeH, ht - stripeH * i);
            int packedLen = Size(U32(data, pos), c.Limits.MaxMemoryCacheBytes);
            Require(packedLen > 0 && packedLen <= (long)stride * sh * 3 + 8);
            pos += 4;
            int[] weights = new int[256];
            for (int k = 0; k < 256; k++)
            {
                int val = 0, shift = 0;
                while (true)
                {
                    Bounds(pos, 1, data.Length);
                    byte b = data[pos++];
                    val |= (b & 0x7F) << shift;
                    shift += 7;
                    if ((b & 0x80) == 0 || shift >= 35) break;
                }
                Require(val >= 0);
                weights[k] = val;
            }
            byte[] packed = DecodeHuffman(weights, data, pos, packedLen);
            byte[] stripe = new byte[checked(stride * sh)];
            UnpackZeros(packed, stripe);
            for (int y = 0; y < sh; y++)
            for (int x = 0; x < w; x++)
            for (int p = 0; p < pxSize; p++)
            {
                int idx = y * stride + x * pxSize + p;
                int avg = 0;
                if (x > 0) avg += stripe[idx - pxSize];
                if (y > 0) avg += stripe[idx - stride];
                if (x > 0 && y > 0) avg /= 2;
                stripe[idx] += (byte)avg;
            }
            Buffer.BlockCopy(stripe, 0, output, i * stripeH * stride, stripe.Length);
        }
        byte[] rgba = pxSize switch
        {
            4 => ClassicWave4Helper.BgraToRgba(output, w, ht, stride),
            3 => ClassicWave4Helper.Bgr24ToRgba(output, w, ht, stride),
            _ => ClassicWave4Helper.Gray8ToRgba(output, w, ht, stride),
        };
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }

    private static byte[] DecodeHuffman(int[] weights, byte[] data, int pos, int outLen)
    {
        int[] w = new int[512];
        int[] c0 = new int[512];
        int[] c1 = new int[512];
        bool[] used = new bool[512];
        Array.Fill(c0, -1); Array.Fill(c1, -1);
        long totalWeight = 0;
        for (int i = 0; i < 256; i++) { w[i] = weights[i]; totalWeight += weights[i]; }
        Require(totalWeight is > 0 and <= int.MaxValue);
        int root = 255;
        for (int i = 256; i < 511 && totalWeight > 0; i++)
        {
            int m0 = -1, m1 = -1;
            for (int j = 0; j < i; j++)
            {
                if (w[j] == 0 || used[j]) continue;
                if (m0 < 0 || w[j] < w[m0]) { m1 = m0; m0 = j; }
                else if (m1 < 0 || w[j] < w[m1]) m1 = j;
            }
            if (m0 < 0) break;
            c0[i] = m0; used[m0] = true; w[i] = w[m0];
            if (m1 >= 0) { c1[i] = m1; used[m1] = true; w[i] += w[m1]; }
            root = i;
            if (w[i] >= totalWeight) break;
        }
        byte[] output = new byte[outLen];
        int bitBuf = 0, bitCnt = 0;
        for (int d = 0; d < outLen; d++)
        {
            int node = root;
            while (c0[node] >= 0 || c1[node] >= 0)
            {
                if (bitCnt == 0)
                {
                    Require(pos < data.Length, "Truncated CBG bitstream.");
                    bitBuf = data[pos++];
                    bitCnt = 8;
                }
                int bit = bitBuf & 1; bitBuf >>= 1; bitCnt--;
                node = bit > 0 ? c1[node] : c0[node];
                Require(node >= 0, "Invalid CBG Huffman code.");
            }
            output[d] = (byte)node;
        }
        return output;
    }

    private static void UnpackZeros(byte[] src, byte[] dst)
    {
        int si = 0, di = 0, zeroFlag = 0;
        while (di < dst.Length && si < src.Length)
        {
            int count = 0, shift = 0;
            while (si < src.Length)
            {
                byte b = src[si++];
                count |= (b & 0x7F) << shift;
                shift += 7;
                if ((b & 0x80) == 0 || shift >= 35) break;
            }
            Bounds(di, count, dst.Length);
            if (zeroFlag == 0)
            {
                Bounds(si, count, src.Length);
                Buffer.BlockCopy(src, si, dst, di, count);
                si += count;
            }
            zeroFlag ^= 1;
            di += count;
        }
        Require(di == dst.Length, "Truncated CBG stripe.");
    }
}

internal static class Bgr555Helper
{
    internal static byte[] Decode(ReadOnlySpan<byte> src, int w, int h, int stride)
    {
        byte[] rgba = new byte[checked(w * h * 4)];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(y * stride + x * 2, 2));
            int d = (y * w + x) * 4;
            rgba[d] = (byte)(((v >> 10) & 0x1F) * 255 / 31);
            rgba[d + 1] = (byte)(((v >> 5) & 0x1F) * 255 / 31);
            rgba[d + 2] = (byte)((v & 0x1F) * 255 / 31);
            rgba[d + 3] = 255;
        }
        return rgba;
    }
}

public sealed class CrowdCwlImageDecoder() : ClassicImage("image.crowd.cwl", "Crowd CWL", "Crowd", ".cwl")
{
    private static ReadOnlySpan<byte> CwdMagic => "cwd format  - version 1.00 -"u8;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14 || !Magic(s, "SZDD"u8)) return false;
        int take = (int)Math.Min(s.Length - 0x0E, Math.Min(limits.MaxProbeBytes - 0x0E, 100));
        byte[] comp = new byte[take];
        s.ReadExactlyAt(0x0E, comp);
        byte[] head = ClassicWave4Helper.UnpackLzss(comp, 0x38, 128, CancellationToken.None, frameFill: 0x20, initPos: 0xFF0);
        return head.Length >= 0x38 && head.AsSpan(0, CwdMagic.Length).SequenceEqual(CwdMagic);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpLen = Size(s.ReadUInt32LE(10), c.Limits.MaxDecodedImageBytes);
        byte[] comp = Bytes(s, 0x0E, Size(s.Length - 0x0E, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] cwd = ClassicWave4Helper.UnpackLzss(comp, unpLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20, initPos: 0xFF0);
        Require(cwd.Length >= 0x38 && cwd.AsSpan(0, CwdMagic.Length).SequenceEqual(CwdMagic), "Invalid CWL/CWD header.");
        uint key = cwd[0x34] + 0x259Au;
        int w = checked((int)(U32(cwd, 0x2C) + key));
        int h = checked((int)(U32(cwd, 0x30) + key));
        Pixels(w, h, c.Limits);
        Bounds(0x38, checked(w * h * 2), cwd.Length);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, Bgr555Helper.Decode(cwd.AsSpan(0x38), w, h, w * 2))]));
    }
}

public sealed class CrowdZbmImageDecoder() : ClassicImage("image.crowd.zbm", "Crowd ZBM", "Crowd", ".zbm")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14 || !Magic(s, "SZDD"u8)) return false;
        int take = (int)Math.Min(s.Length - 0x0E, Math.Min(limits.MaxProbeBytes - 0x0E, 100));
        byte[] comp = new byte[take];
        s.ReadExactlyAt(0x0E, comp);
        byte[] head = ClassicWave4Helper.UnpackLzss(comp, 54, 128, CancellationToken.None, frameFill: 0x20, initPos: 0xFF0);
        return head.Length >= 54 && (byte)(head[0] ^ 0xFF) == (byte)'B' && (byte)(head[1] ^ 0xFF) == (byte)'M';
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpLen = Size(s.ReadUInt32LE(10), c.Limits.MaxDecodedImageBytes);
        byte[] comp = Bytes(s, 0x0E, Size(s.Length - 0x0E, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = ClassicWave4Helper.UnpackLzss(comp, unpLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20, initPos: 0xFF0);
        int xorLen = Math.Min(100, bmp.Length);
        for (int i = 0; i < xorLen; i++) bmp[i] ^= 0xFF;
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class CrowdCrzImageDecoder() : ClassicImage("image.crowd.crz", "Crowd CRZ", "Crowd", ".crz")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Extension(name) && limits.MaxProbeBytes >= 0x14 && s.Length >= 0x14 && Magic(s, "SZDD"u8);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        string? rawKey = null;
        c.Keys?.TryGetValue("crowd", "crz_key", out rawKey);
        if (string.IsNullOrWhiteSpace(rawKey))
            throw new FormatFailure(DiagnosticCode.KeyRequired, "Crowd CRZ image requires 'crz_key' key material.");
        byte[] key = ParseKey(rawKey);
        int unpLen = Size(s.ReadUInt32LE(10), c.Limits.MaxDecodedImageBytes);
        byte[] comp = Bytes(s, 0x0E, Size(s.Length - 0x0E, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] data = ClassicWave4Helper.UnpackLzss(comp, unpLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20, initPos: 0xFF0);
        int idEnd = Array.IndexOf(data, (byte)0);
        Require(idEnd > 0 && idEnd + 1 + 0x10 + 0x24 <= data.Length, "Invalid CRZ header.");
        int seedPos = idEnd + 1;
        int hdrPos = seedPos + 0x10;
        for (int i = 0; i < 0x24; i++)
            data[hdrPos + i] ^= (byte)(key[i % key.Length] ^ data[seedPos + (i & 0xF)]);
        int w = (int)U32(data, hdrPos + 4);
        int h = (int)U32(data, hdrPos + 0x10);
        int dataOff = I32(data, hdrPos + 0x18) + 0x34 + seedPos;
        Pixels(w, h, c.Limits);
        Bounds(dataOff, checked(w * h * 2), data.Length);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, Bgr555Helper.Decode(data.AsSpan(dataOff), w, h, w * 2))]));
    }

    private static byte[] ParseKey(string raw)
    {
        string hex = raw.Replace(" ", "").Replace("-", "");
        if (hex.Length == 0x48 && hex.All(Uri.IsHexDigit))
            return Convert.FromHexString(hex);
        byte[] key = new byte[0x24];
        for (int i = 0; i < key.Length; i++) key[i] = (byte)(i * i);
        int k = 0;
        foreach (char ch in raw)
        {
            int t = ch;
            switch (t & 7)
            {
                case 0: key[k] = (byte)~t; break;
                case 1: key[k] <<= 1; break;
                case 2: key[k] *= key[k]; break;
                case 3: key[k] = (byte)~(key[k] << 1); break;
                case 4: key[k] = (byte)((key[k] + 0x32) << 1); break;
                case 5: { int n = ~key[k]; key[k] = (byte)n; k += n & 3; break; }
                case 6: { int n = key[k] >> 1; key[k] = (byte)n; k -= n & 3; break; }
                case 7: { int n = key[k] << 1; key[k] = (byte)n; k += n & 7; break; }
            }
            k = (k + 1) % key.Length;
            if (k < 0) k += key.Length;
        }
        return key;
    }
}

public sealed class CrowdCwpImageDecoder() : ClassicImage("image.crowd.cwp", "Crowd CWP", "Crowd", ".cwp", ".amp")
{
    private static readonly byte[] PngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x11 || s.Length < 0x19) return false;
        if (!Magic(s, "CWDP"u8) && !Magic(s, "AMNP"u8)) return false;
        uint w = s.ReadUInt32BE(4), h = s.ReadUInt32BE(8);
        int bit = s.ReadUInt8(0xC), ct = s.ReadUInt8(0xD);
        return w > 0 && h > 0 && bit is 1 or 2 or 4 or 8 or 16 && ct is 0 or 2 or 3 or 4 or 6;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 4, 0x15, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte[] body = Bytes(s, 0x19, Size(s.Length - 0x19, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] footer = [0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
        byte[] png = new byte[0x29 + body.Length + footer.Length];
        PngSig.CopyTo(png.AsSpan(0, 8));
        png[0x0B] = 0x0D;
        "IHDR"u8.CopyTo(png.AsSpan(0x0C, 4));
        Buffer.BlockCopy(hdr, 0, png, 0x10, 0x15);
        "IDAT"u8.CopyTo(png.AsSpan(0x25, 4));
        Buffer.BlockCopy(body, 0, png, 0x29, body.Length);
        Buffer.BlockCopy(footer, 0, png, 0x29 + body.Length, footer.Length);
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        ClassicWave4Helper.BgraToRgbaInPlace(rgba);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class CrowdGaxImageDecoder() : ClassicImage("image.crowd.gax", "Crowd GAX", "Crowd", ".gax")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x1C || s.Length < 0x1C || s.ReadUInt32LE(0) != 0x01000000u) return false;
        Span<byte> buf = stackalloc byte[0x18];
        s.ReadExactlyAt(4, buf);
        byte[] key = buf[..0x10].ToArray();
        byte[] first = buf.Slice(0x10, 8).ToArray();
        DecryptGax(first, key);
        return first[0] == 0x89 && first.AsSpan(1).SequenceEqual("PNG\r\n\x1A\n"u8);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] key = Bytes(s, 4, 0x10, 16, c.CancellationToken);
        byte[] png = Bytes(s, 0x14, Size(s.Length - 0x14, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        DecryptGax(png, key);
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void DecryptGax(byte[] data, byte[] key)
    {
        int i = 0;
        while (i < data.Length)
        {
            int k;
            for (k = 0; k < 16 && i < data.Length; k++, i++)
                data[i] ^= key[k];
            if (k < 16) break;
            byte m = data[i - 2];
            switch (m & 7)
            {
                case 0:
                    key[0] += m; key[3] += (byte)(m + 2);
                    key[4] = (byte)(key[2] + m + 11); key[8] = (byte)(key[6] + 7); break;
                case 1:
                    key[2] = (byte)(key[9] + key[10]); key[6] = (byte)(key[7] + key[15]);
                    key[8] += key[1]; key[15] = (byte)(key[3] + key[5]); break;
                case 2:
                    key[1] += key[2]; key[5] += key[6]; key[7] += key[8]; key[10] += key[11]; break;
                case 3:
                    key[9] = (byte)(key[1] + key[2]); key[11] = (byte)(key[5] + key[6]);
                    key[12] = (byte)(key[7] + key[8]); key[13] = (byte)(key[10] + key[11]); break;
                case 4:
                    key[0] = (byte)(key[1] + 0x6F); key[3] = (byte)(key[4] + 0x47);
                    key[4] = (byte)(key[5] + 0x11); key[14] = (byte)(key[15] + 0x40); break;
                case 5:
                    key[2] += key[10]; key[4] = (byte)(key[5] + key[12]);
                    key[6] = (byte)(key[8] + key[14]); key[8] = (byte)(key[0] + key[11]); break;
                case 6:
                    key[9] = (byte)(key[1] + key[11]); key[11] = (byte)(key[3] + key[13]);
                    key[13] = (byte)(key[5] + key[15]); key[15] = (byte)(key[7] + key[9]); goto case 7;
                case 7:
                    key[1] = (byte)(key[5] + key[9]); key[2] = (byte)(key[6] + key[10]);
                    key[3] = (byte)(key[7] + key[11]); key[4] = (byte)(key[8] + key[12]); break;
            }
        }
    }
}

public sealed class CyberworksTb1ImageDecoder() : ClassicImage("image.cyberworks.tb1", "Cyberworks TB1", "Cyberworks", ".tb1")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x14 && s.Length >= 0x18 && Magic(s, "LEAF64K"u8)
        && s.ReadUInt16LE(0x10) == 24 && s.ReadUInt16LE(0x0C) > 0 && s.ReadUInt16LE(0x0E) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0x0C), h = s.ReadUInt16LE(0x0E);
        Pixels(w, h, c.Limits);
        int stride = checked(w * 3);
        byte[] outBuf = LeafLzs.Read(s, 0x18, checked(stride * h), c);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, ClassicWave4Helper.Bgr24ToRgba(outBuf, w, h, stride, flipVertical: true))]));
    }
}

public sealed class SoftpalBpicImageDecoder() : ClassicImage("image.softpal.bpic", "SoftPal BPIC", "SoftPal", ".bpic")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x10 || s.Length < 0x10 || !Magic(s, "BPIC"u8)) return false;
        uint w = s.ReadUInt32LE(4), h = s.ReadUInt32LE(8);
        int ps = s.ReadInt32LE(12);
        return w > 0 && h > 0 && ps is 1 or 3 or 4 && 0x10L + (long)w * h * ps <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = (int)s.ReadUInt32LE(4), h = (int)s.ReadUInt32LE(8), ps = s.ReadInt32LE(12);
        Pixels(w, h, c.Limits);
        byte[] raw = Bytes(s, 0x10, checked(w * h * ps), c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        byte[] rgba = new byte[checked(w * h * 4)];
        if (ps == 1)
            rgba = ClassicWave4Helper.Gray8ToRgba(raw, w, h, w);
        else
        {
            for (int i = 0; i < w * h; i++)
            {
                rgba[i * 4] = raw[i * ps];
                rgba[i * 4 + 1] = raw[i * ps + 1];
                rgba[i * 4 + 2] = raw[i * ps + 2];
                rgba[i * 4 + 3] = ps == 4 ? raw[i * ps + 3] : (byte)255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class SoftpalPicImageDecoder() : ClassicImage("image.softpal.pic", "SoftPal PIC", "SoftPal", ".pic")
{
    private static readonly byte[] V2 = InitVals(2);
    private static readonly byte[] V4 = InitVals(8);
    private static readonly byte[] V6 = InitVals(32);
    private static readonly byte[] ChOrder = [3, 0, 1, 2];

    private static byte[] InitVals(int len)
    {
        byte[] v = new byte[len * 2];
        for (int i = 0; i < len; i++) { v[i] = (byte)i; v[v.Length - 1 - i] = (byte)(-1 - i); }
        return v;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < 8 || s.Length < 9) return false;
        int bpp = s.ReadInt16LE(0), w = s.ReadUInt16LE(2), h = s.ReadUInt16LE(4);
        int bw = s.ReadUInt8(6), bh = s.ReadUInt8(7);
        return bpp is 1 or 3 or 4 && w > 0 && h > 0 && bw > 0 && bh > 0 && bw * 8 >= w && bh * 8 >= h && 8L + bw * bh <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] raw = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int pxSize = U16(raw, 0), w = U16(raw, 2), h = U16(raw, 4), bw = raw[6], bh = raw[7];
        Pixels(w, h, c.Limits);
        int srcStride = checked(bw * 8 * pxSize);
        int pos = 8;
        Bounds(pos, bw * bh, raw.Length);
        byte[] ctl = raw.AsSpan(pos, bw * bh).ToArray(); pos += bw * bh;
        byte[] output = new byte[Size((long)srcStride * bh * 8, c.Limits.MaxDecodedImageBytes)];
        byte[] block = new byte[64];

        void ReadAndRecon(int mode, byte seed)
        {
            Require(mode is >= 0 and <= 3);
            int dst = 0;
            if (mode == 0)
            {
                Bounds(pos, 16, raw.Length);
                for (int i = 0; i < 16; i++)
                {
                    int b = raw[pos++];
                    block[dst++] = V2[b >> 6]; block[dst++] = V2[(b >> 4) & 3];
                    block[dst++] = V2[(b >> 2) & 3]; block[dst++] = V2[b & 3];
                }
            }
            else if (mode == 1)
            {
                Bounds(pos, 32, raw.Length);
                for (int i = 0; i < 32; i++)
                {
                    int b = raw[pos++];
                    block[dst++] = V4[b >> 4]; block[dst++] = V4[b & 0xF];
                }
            }
            else if (mode == 2)
            {
                Bounds(pos, 48, raw.Length);
                for (int i = 0; i < 16; i++)
                {
                    int b1 = raw[pos++], b2 = raw[pos++], b3 = raw[pos++];
                    int b4 = (b3 >> 6) | ((b2 >> 4) & 0xC) | ((b1 >> 2) & 0x30);
                    block[dst++] = V6[b1 & 0x3F]; block[dst++] = V6[b2 & 0x3F];
                    block[dst++] = V6[b3 & 0x3F]; block[dst++] = V6[b4];
                }
            }
            else if (mode == 3)
            {
                Bounds(pos, 64, raw.Length);
                Buffer.BlockCopy(raw, pos, block, 0, 64); pos += 64;
            }
            Reconstruct8x8(block, seed);
        }

        for (int y = 0; y < bh; y++)
        for (int x = 0; x < bw; x++)
        {
            byte cc = ctl[x + bw * (bh - y - 1)];
            if (pxSize == 1)
            {
                if (cc == 0x80) Array.Clear(block);
                else if (cc == 0x81) Array.Fill(block, (byte)0xFF);
                else { Bounds(pos, 1, raw.Length); ReadAndRecon(cc, raw[pos++]); }
                int d0 = 8 * (x + 8 * y * bw);
                for (int i = 0; i < 8; i++) Buffer.BlockCopy(block, i * 8, output, d0 + i * srcStride, 8);
            }
            else if (pxSize == 3 && cc == 0x80)
            {
                int d0 = 24 * (x + 8 * y * bw);
                for (int i = 0; i < 8; i++) Array.Clear(output, d0 + i * srcStride, 24);
            }
            else
            {
                Bounds(pos, pxSize, raw.Length);
                Span<byte> seed = raw.AsSpan(pos, pxSize); pos += pxSize;
                for (int ch = 0; ch < pxSize; ch++)
                {
                    ReadAndRecon(cc & 3, seed[ch]);
                    int dstCh = pxSize == 4 ? ChOrder[ch] : ch;
                    int d0 = 8 * pxSize * (x + 8 * y * bw) + dstCh;
                    for (int r = 0; r < 8; r++)
                    for (int k = 0; k < 8; k++)
                        output[d0 + r * srcStride + k * pxSize] = block[r * 8 + k];
                    cc >>= 2;
                }
            }
        }

        int dstStride = w * pxSize;
        byte[] flipped = new byte[checked(dstStride * h)];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(output, output.Length - srcStride * (y + 1), flipped, y * dstStride, dstStride);

        byte[] rgba = pxSize switch
        {
            4 => ClassicWave4Helper.BgraToRgba(flipped, w, h, dstStride),
            3 => ClassicWave4Helper.Bgr24ToRgba(flipped, w, h, dstStride),
            _ => ClassicWave4Helper.Gray8ToRgba(flipped, w, h, dstStride),
        };
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void Reconstruct8x8(byte[] b, byte p)
    {
        int v32 = p + b[27]; b[27] = (byte)v32; b[26] += (byte)v32; b[25] += b[26]; b[24] += b[25];
        int v34 = v32 + b[18]; b[19] += (byte)v32; b[18] = (byte)v34; b[17] += (byte)v34; b[16] += b[17];
        int v36 = v34 + b[9]; b[11] += b[19]; b[10] += (byte)v34; b[9] = (byte)v36; b[8] += (byte)v36;
        b[3] += b[11]; b[2] += b[10]; b[1] += (byte)v36; b[0] += (byte)v36;
        int v39 = p + b[28]; b[28] = (byte)v39; b[29] += (byte)v39; b[30] += b[29]; b[31] += b[30];
        int v41 = v39 + b[21]; b[20] += (byte)v39; b[21] = (byte)v41; b[22] += (byte)v41; b[23] += b[22];
        int v43 = v41 + b[14]; b[12] += b[20]; b[13] += (byte)v41; b[14] = (byte)v43; b[15] += (byte)v43;
        b[4] += b[12]; b[5] += b[13]; b[6] += (byte)v43; b[7] += (byte)v43;
        int v46 = p + b[35]; b[35] = (byte)v46; b[34] += (byte)v46; b[33] += b[34]; b[32] += b[33];
        int v48 = v46 + b[42]; b[43] += (byte)v46; b[42] = (byte)v48; b[41] += (byte)v48; b[40] += b[41];
        int v50 = v48 + b[49]; b[51] += b[43]; b[50] += (byte)v48; b[49] = (byte)v50; b[48] += (byte)v50;
        b[59] += b[51]; b[58] += b[50]; b[57] += (byte)v50; b[56] += (byte)v50;
        int v53 = p + b[36]; b[36] = (byte)v53; b[37] += (byte)v53; b[38] += b[37]; b[39] += b[38];
        int v56 = v53 + b[45]; b[44] += (byte)v53; b[45] = (byte)v56; b[46] += (byte)v56; b[47] += b[46];
        int v58 = v56 + b[54]; b[52] += b[44]; b[53] += (byte)v56; b[54] = (byte)v58; b[55] += (byte)v58;
        b[60] += b[52]; b[61] += b[53]; b[62] += (byte)v58; b[63] += (byte)v58;
    }
}

public sealed class XuseP4agImageDecoder() : ClassicImage("image.xuse.p4ag", "Xuse P4AG", "Xuse", ".p")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 6 && s.Length >= 6 && Magic(s, "NG\r\n\x1A\n"u8);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] rest = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] png = new byte[rest.Length + 2];
        png[0] = 0x89; png[1] = 0x50;
        Buffer.BlockCopy(rest, 0, png, 2, rest.Length);
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
