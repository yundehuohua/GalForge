// Format references (MIT): GARbro-Mod ArcFormats/Otemoto/ImageMAG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class OtemotoMagImage()
    : ClassicImage("image.otemoto.mag", "Otemoto MAKI02 MAG", "Otemoto", ".mag")
{
    private static readonly sbyte[] XOffs = [0, 2, 4, 8, 0, 2, 0, 2, 4, 0, 2, 4, 0, 2, 4, 0];
    private static readonly sbyte[] YOffs = [0, 0, 0, 0, -1, -1, -2, -2, -2, -4, -4, -4, -8, -8, -8, -16];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MAKI02 "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x10 || !Magic(s, "MAKI02  "u8)) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
    }

    private static bool TryParseHeader(
        IBinarySource s,
        ResourceLimits l,
        out int width,
        out int height,
        out int offsetX,
        out int offsetY,
        out int bpp,
        out int palOff,
        out int bitsOff,
        out int data1Off,
        out int data1Len,
        out int data2Off,
        out int data2Len)
    {
        width = height = offsetX = offsetY = bpp = palOff = bitsOff = data1Off = data1Len = data2Off = data2Len = 0;
        int probeLen = (int)Math.Min(0x40, Math.Min(s.Length, l.MaxProbeBytes));
        byte[] prefix = s.ReadBytesAt(0, probeLen);
        if (!prefix.AsSpan(0, 8).SequenceEqual("MAKI02  "u8)) return false;
        int headerPos = 8;
        for (; headerPos < prefix.Length; headerPos++)
        {
            if (prefix[headerPos] == 0x1A) break;
        }
        if (headerPos >= prefix.Length) return false;
        headerPos++;
        if (headerPos + 0x20 > s.Length) return false;

        byte[] hdr = s.ReadBytesAt(headerPos, 0x20);
        offsetX = U16(hdr, 4);
        offsetY = U16(hdr, 6);
        width = U16(hdr, 8) - offsetX + 1;
        height = U16(hdr, 10) - offsetY + 1;
        bpp = (hdr[3] & 0x80) != 0 ? 8 : 4;
        if (width <= 0 || height <= 0 || width > l.MaxImageDimension || height > l.MaxImageDimension)
            return false;
        if ((long)width * height * 4 > l.MaxDecodedImageBytes) return false;
        if (width < 32 / bpp) return false;

        palOff = headerPos + 0x20;
        int palEnd = palOff + (1 << bpp) * 3;
        long bitsOffL = (long)headerPos + I32(hdr, 0x0C);
        long data1OffL = (long)headerPos + I32(hdr, 0x10);
        long data1LenL = I32(hdr, 0x14);
        long data2OffL = (long)headerPos + I32(hdr, 0x18);
        long data2LenL = I32(hdr, 0x1C);
        if (bitsOffL < palEnd || data1OffL < bitsOffL || data1LenL < 0 ||
            data1OffL + data1LenL > s.Length || data2OffL < data1OffL || data2OffL >= s.Length || data2LenL < 0)
            return false;

        bitsOff = (int)bitsOffL;
        data1Off = (int)data1OffL;
        data1Len = (int)data1LenL;
        data2Off = (int)data2OffL;
        data2Len = (int)Math.Min(data2LenL, s.Length - data2OffL);
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out int w, out int h, out int ox, out int oy, out int bpp,
            out int palOff, out int bitsOff, out int data1Off, out int data1Len, out int data2Off, out _),
            "Invalid MAKI02 MAG header.");
        Pixels(w, h, c.Limits);

        int colors = 1 << bpp;
        byte[] palRaw = Bytes(s, palOff, colors * 3, 1024);
        byte[] ctlBits = Bytes(s, bitsOff, data1Off - bitsOff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] data1 = Bytes(s, data1Off, data1Len, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] data2 = Bytes(s, data2Off, s.Length - data2Off, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        int stride = checked((((w * bpp) + 31) >> 5) << 2);
        int outWordsLen = Size(checked((long)h * stride / 2), c.Limits.MaxMemoryCacheBytes / 2);
        ushort[] words = new ushort[outWordsLen];
        int[] offsets = new int[16];
        for (int i = 0; i < 16; i++)
            offsets[i] = (stride * YOffs[i] - XOffs[i]) >> 1;

        int wBlocks = w / (32 / bpp);
        byte[] cbuf = new byte[wBlocks];
        int bitsSrc = 0, src1 = 0, src2 = 0;
        byte bitMask = 0, bits = 0;

        ushort ReadNextWord(int dst, int code)
        {
            if (code != 0)
            {
                int refIdx = dst + offsets[code];
                Require(refIdx >= 0 && refIdx < words.Length, "Invalid MAG back-reference offset.");
                return words[refIdx];
            }
            Bounds(src2, 2, data2.Length);
            ushort val = (ushort)U16(data2, src2);
            src2 += 2;
            return val;
        }

        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int dst = stride * y / 2;
            for (int x = 0; x < wBlocks; x++)
            {
                bitMask >>= 1;
                if (bitMask == 0)
                {
                    Require(bitsSrc < ctlBits.Length, "Truncated MAG control bitstream.");
                    bits = ctlBits[bitsSrc++];
                    bitMask = 0x80;
                }
                if ((bitMask & bits) != 0)
                {
                    Require(src1 < data1.Length, "Truncated MAG flag stream.");
                    cbuf[x] ^= data1[src1++];
                }
                Require(dst + 1 < words.Length, "MAG output overflow.");
                words[dst] = ReadNextWord(dst, cbuf[x] >> 4);
                dst++;
                words[dst] = ReadNextWord(dst, cbuf[x] & 0x0F);
                dst++;
            }
        }

        byte[] rawBytes = new byte[checked(words.Length * 2)];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(rawBytes.AsSpan(i * 2, 2), words[i]);

        byte[] rgba;
        if (bpp == 4)
        {
            // MAG palette order is G, R, B.
            byte[] palRgb = new byte[16 * 3];
            for (int i = 0; i < 16; i++)
            {
                palRgb[i * 3] = palRaw[i * 3 + 1];
                palRgb[i * 3 + 1] = palRaw[i * 3];
                palRgb[i * 3 + 2] = palRaw[i * 3 + 2];
            }
            rgba = Wave7Batch1Helper.Indexed4ToRgba(rawBytes, palRgb, w, h, stride);
        }
        else
        {
            byte[] palBgrx = new byte[256 * 4];
            for (int i = 0; i < 256; i++)
            {
                palBgrx[i * 4] = palRaw[i * 3 + 2];
                palBgrx[i * 4 + 1] = palRaw[i * 3 + 1];
                palBgrx[i * 4 + 2] = palRaw[i * 3];
                palBgrx[i * 4 + 3] = 255;
            }
            rgba = ClassicWave4Helper.Indexed8ToRgba(rawBytes, palBgrx, w, h, stride);
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }
}
