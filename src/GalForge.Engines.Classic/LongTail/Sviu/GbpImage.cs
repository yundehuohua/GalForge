// Format reference (MIT): GARbro-Mod ArcFormats/Sviu/ImageGBP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SviuGbpImage()
    : ClassicImage("image.sviu.gbp", "SVIU GBP Image", "Sviu", ".gbp")
{
    private readonly record struct GbpMeta(int HeaderSize, int DataOffset, int Method, int Width, int Height, int Bpp);

    private static bool TryReadMeta(IBinarySource s, ResourceLimits l, out GbpMeta meta)
    {
        meta = default;
        if (s.Length < 0x27 || l.MaxProbeBytes < 0x14 || !Magic(s, "GYBP"u8))
            return false;
        byte[] hdr = s.ReadBytesAt(0, 0x14);
        byte[] key = s.ReadBytesAt(s.Length - 0x13, 0x13);
        for (int i = 4; i < 0x14; i += 2)
        {
            hdr[i] ^= key[0x10];
            hdr[i + 1] ^= key[0x11];
        }
        for (int i = 0; i < 0x10; i++)
            hdr[i + 4] = unchecked((byte)(hdr[i + 4] - key[i]));

        int headerSize = I32(hdr, 4);
        int dataOffset = I32(hdr, 8);
        int method = U16(hdr, 0x0C);
        int w = U16(hdr, 0x0E);
        int h = U16(hdr, 0x10);
        int bpp = U16(hdr, 0x12);
        if (method is not (1 or 2 or 3) || bpp is not (24 or 32)) return false;
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension ||
            (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        int channels = bpp / 8;
        if (headerSize < 0x14 || dataOffset < headerSize) return false;
        if (headerSize + 4L * channels > s.Length || dataOffset + 4L * channels > s.Length)
            return false;
        meta = new GbpMeta(headerSize, dataOffset, method, w, h, bpp);
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadMeta(s, l, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadMeta(s, c.Limits, out var meta), "Invalid GBP header.");
        int rgbaLen = Pixels(meta.Width, meta.Height, c.Limits);
        int channels = meta.Bpp / 8;

        long[] bitsPos = new long[channels + 1];
        long[] dataPos = new long[channels + 1];
        bitsPos[0] = meta.HeaderSize + 4L * channels;
        for (int i = 0; i < channels; i++)
        {
            int len = s.ReadInt32LE(meta.HeaderSize + 4L * i);
            Require(len >= 0 && bitsPos[i] <= s.Length - len, "Invalid GBP bits table.");
            bitsPos[i + 1] = bitsPos[i] + len;
        }
        dataPos[0] = meta.DataOffset + 4L * channels;
        for (int i = 0; i < channels; i++)
        {
            int len = s.ReadInt32LE(meta.DataOffset + 4L * i);
            Require(len >= 0 && dataPos[i] <= s.Length - len, "Invalid GBP data table.");
            dataPos[i + 1] = dataPos[i] + len;
        }

        byte[] rgba = new byte[rgbaLen];
        if (meta.Bpp == 24)
        {
            for (int i = 3; i < rgba.Length; i += 4)
                rgba[i] = 255;
        }

        if (meta.Method == 3)
            UnpackBlocks(s, meta, channels, bitsPos, dataPos, rgba, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        else
            UnpackFlat(s, meta, channels, bitsPos, dataPos, rgba, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(meta.Width, meta.Height, rgba)]));
    }

    // GBP channel indices 0, 1, 2, 3 are B, G, R, A -> RGBA offsets 2, 1, 0, 3.
    private static int RgbaChannelOffset(int gbpChannel) => gbpChannel switch { 0 => 2, 1 => 1, 2 => 0, _ => 3 };

    private static void UnpackFlat(
        IBinarySource s, GbpMeta meta, int channels, long[] bitsPos, long[] dataPos,
        byte[] rgba, long maxMem, CancellationToken ct)
    {
        int pixelCount = checked(meta.Width * meta.Height);
        byte[] channel = new byte[pixelCount];
        byte[] frame = new byte[0x1000];

        for (int ch = 0; ch < 3; ch++)
        {
            ct.ThrowIfCancellationRequested();
            byte[] bits = Bytes(s, bitsPos[ch], bitsPos[ch + 1] - bitsPos[ch], maxMem, ct);
            byte[] data = Bytes(s, dataPos[ch], dataPos[ch + 1] - dataPos[ch], maxMem, ct);
            if (meta.Method == 1)
            {
                int bitSrc = 0, dataSrc = 0, bitMask = 0x80, cdst = 0;
                while (cdst < channel.Length)
                {
                    if ((cdst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                    if (bitMask == 0)
                    {
                        bitSrc++;
                        bitMask = 0x80;
                    }
                    Require(bitSrc < bits.Length, "Truncated GBP method-1 bit flags.");
                    if ((bits[bitSrc] & bitMask) != 0)
                    {
                        Require(dataSrc + 1 < data.Length, "Truncated GBP method-1 match.");
                        int word = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(dataSrc, 2));
                        dataSrc += 2;
                        int count = (word & 0x0F) + 3;
                        int offset = (word >> 4) + 1;
                        Wave7Batch1Helper.CopyOverlapped(channel, cdst - offset, cdst, Math.Min(count, channel.Length - cdst));
                        cdst += count;
                    }
                    else
                    {
                        Require(dataSrc < data.Length, "Truncated GBP method-1 literal.");
                        channel[cdst++] = data[dataSrc++];
                    }
                    bitMask >>= 1;
                }
            }
            else
            {
                LzssUnpack(bits, 0, data, channel, channel.Length, frame, ct);
            }

            int dst = RgbaChannelOffset(ch);
            byte accum = 0;
            for (int i = 0; i < channel.Length; i++)
            {
                accum = unchecked((byte)(accum + channel[i]));
                rgba[dst] = accum;
                dst += 4;
            }
        }

        if (channels == 4)
        {
            byte[] alphaData = Bytes(s, dataPos[3], dataPos[4] - dataPos[3], maxMem, ct);
            int src = 0, dst = 3;
            while (dst < rgba.Length)
            {
                if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                Require(src < alphaData.Length, "Truncated GBP alpha stream.");
                byte a = alphaData[src++];
                int count = 1;
                if (a is 0 or 0xFF)
                {
                    Require(src < alphaData.Length, "Truncated GBP alpha run count.");
                    count += alphaData[src++];
                }
                while (count-- > 0 && dst < rgba.Length)
                {
                    rgba[dst] = a;
                    dst += 4;
                }
            }
        }
    }

    private static void UnpackBlocks(
        IBinarySource s, GbpMeta meta, int channels, long[] bitsPos, long[] dataPos,
        byte[] rgba, long maxMem, CancellationToken ct)
    {
        int w = meta.Width, h = meta.Height;
        int stride = checked(w * 4);
        int blockStride = checked(stride * 8);
        byte[] channel = new byte[checked(w * h)];
        byte[] frame = new byte[0x1000];

        for (int ch = 0; ch < channels; ch++)
        {
            ct.ThrowIfCancellationRequested();
            long bitsTotal = bitsPos[ch + 1] - bitsPos[ch];
            Require(bitsTotal >= 12, "Truncated GBP method-3 block header.");
            byte[] rawBits = Bytes(s, bitsPos[ch], bitsTotal, maxMem, ct);
            int blockBitsLen = I32(rawBits, 0);
            int blockDataLen = I32(rawBits, 4);
            int chunkCount = I32(rawBits, 8);
            Require(blockBitsLen >= 0 && blockDataLen >= 0 && chunkCount >= 0 && chunkCount <= channel.Length,
                "Invalid GBP method-3 block header.");
            ReadOnlySpan<byte> bits = rawBits.AsSpan(12);
            int lzBitsOff = checked(blockBitsLen + blockDataLen);
            Require(lzBitsOff <= bits.Length, "GBP method-3 LZ flags out of range.");

            byte[] data = Bytes(s, dataPos[ch], dataPos[ch + 1] - dataPos[ch], maxMem, ct);
            LzssUnpack(bits, lzBitsOff, data, channel, chunkCount, frame, ct);

            int csrc = 0, bitSrc = 0, blockSrc = blockBitsLen;
            int dstBlock = RgbaChannelOffset(ch);
            int bitMask = 0x80;
            for (int y = 0; y < h; y += 8)
            {
                int blockH = Math.Min(8, h - y);
                int dstBlockX = dstBlock;
                for (int x = 0; x < w; x += 8)
                {
                    int blockW = Math.Min(8, w - x);
                    if (bitMask == 0)
                    {
                        bitMask = 0x80;
                        bitSrc++;
                    }
                    Require(bitSrc < blockBitsLen && bitSrc < bits.Length, "Truncated GBP method-3 block flags.");
                    int dstRow = dstBlockX;
                    if ((bitMask & bits[bitSrc]) != 0)
                    {
                        Require(blockSrc < lzBitsOff && blockSrc < bits.Length, "Truncated GBP method-3 fill byte.");
                        byte b = bits[blockSrc++];
                        for (int by = 0; by < blockH; by++)
                        {
                            int dst = dstRow;
                            for (int bx = 0; bx < blockW; bx++)
                            {
                                rgba[dst] = b;
                                dst += 4;
                            }
                            dstRow += stride;
                        }
                    }
                    else
                    {
                        for (int by = 0; by < blockH; by++)
                        {
                            int dst = dstRow;
                            for (int bx = 0; bx < blockW; bx++)
                            {
                                Require(csrc < chunkCount, "Truncated GBP method-3 block pixels.");
                                rgba[dst] = channel[csrc++];
                                dst += 4;
                            }
                            dstRow += stride;
                        }
                    }
                    dstBlockX += 32;
                    bitMask >>= 1;
                }
                dstBlock += blockStride;
            }
        }
    }

    private static void LzssUnpack(
        ReadOnlySpan<byte> ctlBits, int bitsSrc, ReadOnlySpan<byte> data,
        byte[] output, int outputLen, byte[] frame, CancellationToken ct)
    {
        Array.Clear(frame);
        int dst = 0, dataSrc = 0, bitMask = 0x80, framePos = 0xFEE;
        while (dst < outputLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (bitMask == 0)
            {
                bitMask = 0x80;
                bitsSrc++;
            }
            Require(bitsSrc < ctlBits.Length, "Truncated GBP LZSS control bits.");
            if ((bitMask & ctlBits[bitsSrc]) != 0)
            {
                Require(dataSrc + 1 < data.Length, "Truncated GBP LZSS match.");
                int word = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(dataSrc, 2));
                dataSrc += 2;
                int count = (word & 0x0F) + 3;
                int offset = word >> 4;
                for (int i = 0; i < count && dst < outputLen; i++)
                {
                    byte v = frame[offset++ & 0xFFF];
                    output[dst++] = frame[framePos++ & 0xFFF] = v;
                }
            }
            else
            {
                Require(dataSrc < data.Length, "Truncated GBP LZSS literal.");
                output[dst++] = frame[framePos++ & 0xFFF] = data[dataSrc++];
            }
            bitMask >>= 1;
        }
    }
}
