// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Softpal/ImageBPIC.cs, ImagePIC.cs
namespace GalForge.Engines.Classic;

public sealed class SoftpalBpicImageDecoder() : ClassicImage("image.softpal.bpic", "SoftPal BPIC", "SoftPal", ".bpic")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("BPIC"u8);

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

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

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
