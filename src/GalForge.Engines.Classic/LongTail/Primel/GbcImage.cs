// Format references (MIT): GARbro-Mod ArcFormats/Primel/ImageGBC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class PrimelGbcImage()
    : ClassicImage("image.primel.gbc", "Primel GBC Image", "Primel", ".gbc")
{
    private const uint GbcMagic = 0x46434247u; // "GBCF"

    private static readonly byte[] ZigzagOrder =
    [
        0x00, 0x01, 0x08, 0x10, 0x09, 0x02, 0x03, 0x0A,
        0x11, 0x18, 0x20, 0x19, 0x12, 0x0B, 0x04, 0x05,
        0x0C, 0x13, 0x1A, 0x21, 0x28, 0x30, 0x29, 0x22,
        0x1B, 0x14, 0x0D, 0x06, 0x07, 0x0E, 0x15, 0x1C,
        0x23, 0x2A, 0x31, 0x38, 0x39, 0x32, 0x2B, 0x24,
        0x1D, 0x16, 0x0F, 0x17, 0x1E, 0x25, 0x2C, 0x33,
        0x3A, 0x3B, 0x34, 0x2D, 0x26, 0x1F, 0x27, 0x2E,
        0x35, 0x3C, 0x3D, 0x36, 0x2F, 0x37, 0x3E, 0x3F,
    ];

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [GbcMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 0x30 || l.MaxProbeBytes < 0x14 || s.ReadUInt32LE(0) != GbcMagic) return false;
        uint w = s.ReadUInt32LE(8);
        uint h = s.ReadUInt32LE(0x0C);
        int bpp = s.ReadUInt16LE(0x10);
        return w > 0 && h > 0 && bpp is 8 or 24 or 32 &&
               w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x14, 0x14);
        int w = Size(U32(hdr, 8), c.Limits.MaxImageDimension);
        int h = Size(U32(hdr, 0x0C), c.Limits.MaxImageDimension);
        int bpp = U16(hdr, 0x10);
        int flags = U16(hdr, 0x12);
        Pixels(w, h, c.Limits);
        Require(bpp is 8 or 24 or 32, $"Unsupported GBC depth {bpp}.");
        byte[] payload = Bytes(s, 0x30, s.Length - 0x30, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        var reader = new GbcReader(payload, w, h, bpp, (flags & 0xFF00) == 0x800, c.CancellationToken);
        byte[] rgba = reader.Unpack();
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private sealed class GbcReader(byte[] input, int width, int height, int bpp, bool isV2, CancellationToken ct)
    {
        private int _pos;
        private int _bits;
        private int _bitCount;

        private int GetBits(int count)
        {
            while (_bitCount < count)
            {
                if (_pos >= input.Length) return -1;
                _bits = (_bits << 8) | input[_pos++];
                _bitCount += 8;
            }
            _bitCount -= count;
            return (_bits >> _bitCount) & ((1 << count) - 1);
        }

        private int GetInt()
        {
            int count = GetBits(4);
            Require(count >= 0, "Truncated GBC bitstream.");
            return count switch
            {
                0 => 0,
                1 => 1,
                >= 2 and <= 7 => RequireBits(count - 1) + (1 << (count - 1)),
                8 => -1,
                9 => -2,
                _ => RequireBits(count - 9) - (2 << (count - 9))
            };
        }

        private int GetIntV2(out int repeat)
        {
            int count = GetBits(4);
            Require(count >= 0, "Truncated GBC v2 bitstream.");
            repeat = 0;
            if (count == 0)
            {
                repeat = 1;
                while (repeat < 16 && GetBits(1) == 1)
                    repeat++;
                if (repeat == 16) repeat = 0;
                return 0;
            }
            return count switch
            {
                1 => 1,
                >= 2 and <= 7 => RequireBits(count - 1) + (1 << (count - 1)),
                8 => -1,
                9 => -2,
                _ => RequireBits(count - 9) - (2 << (count - 9))
            };
        }

        private int RequireBits(int count)
        {
            if (count == 0) return 0;
            int v = GetBits(count);
            Require(v >= 0, "Truncated GBC coefficient.");
            return v;
        }

        public byte[] Unpack()
        {
            int pixelSize = bpp / 8;
            int stride = checked(width * pixelSize);
            byte[] raw = new byte[checked(stride * height)];
            int blocksW = (width + 7) / 8;
            int blocksH = (height + 7) / 8;
            short[,] block = new short[pixelSize, 64];

            for (int by = 0; by < blocksH; by++)
            {
                ct.ThrowIfCancellationRequested();
                int dstLine = by * 8 * stride;
                for (int bx = 0; bx < blocksW; bx++)
                {
                    int dstBlock = dstLine + bx * 8 * pixelSize;
                    if (isV2)
                    {
                        for (int ch = 0; ch < pixelSize; ch++)
                        {
                            for (int j = 0; j < 64; j++) block[ch, j] = 0;
                            RestoreBlockV2(block, ch);
                        }
                        for (int y = 0; y < 8 && by * 8 + y < height; y++)
                        {
                            int src = y * 8;
                            int dst = dstBlock + y * stride;
                            for (int x = 0; x < 8 && bx * 8 + x < width; x++)
                            {
                                if (pixelSize == 4)
                                {
                                    raw[dst + x * 4 + 2] = (byte)block[0, src + x];
                                    raw[dst + x * 4 + 1] = (byte)block[1, src + x];
                                    raw[dst + x * 4] = (byte)block[2, src + x];
                                    raw[dst + x * 4 + 3] = (byte)block[3, src + x];
                                }
                                else if (pixelSize == 3)
                                {
                                    raw[dst + x * 3 + 2] = (byte)block[0, src + x];
                                    raw[dst + x * 3 + 1] = (byte)block[1, src + x];
                                    raw[dst + x * 3] = (byte)block[2, src + x];
                                }
                                else
                                {
                                    raw[dst + x] = (byte)block[0, src + x];
                                }
                            }
                        }
                    }
                    else
                    {
                        short last = 0;
                        for (int i = 0; i < 64; i++)
                        {
                            last = unchecked((short)(last + GetInt()));
                            block[0, ZigzagOrder[i]] = last;
                        }
                        for (int ch = 1; ch < pixelSize; ch++)
                        {
                            for (int i = 0; i < 64; i++)
                                block[ch, ZigzagOrder[i]] = (short)GetInt();
                            RestoreBlockV1(block, ch);
                        }
                        for (int y = 0; y < 8 && by * 8 + y < height; y++)
                        {
                            int src = y * 8;
                            int dst = dstBlock + y * stride;
                            for (int x = 0; x < 8 && bx * 8 + x < width; x++)
                            {
                                int p = dst + (x + 1) * pixelSize - 1;
                                for (int ch = 0; ch < pixelSize; ch++)
                                    raw[p--] = unchecked((byte)(block[ch, src] - 128));
                                src++;
                            }
                        }
                    }
                }
            }

            return bpp switch
            {
                8 => ClassicWave4Helper.Gray8ToRgba(raw, width, height, stride),
                24 => ClassicWave4Helper.Bgr24ToRgba(raw, width, height, stride),
                _ => ClassicWave4Helper.BgraToRgba(raw, width, height, stride)
            };
        }

        private static void RestoreBlockV1(short[,] block, int n)
        {
            int row = 8;
            for (int col = 1; col < 8; col++)
            {
                block[n, col] = unchecked((short)(block[n, col] + block[n, col - 1]));
                block[n, row] = unchecked((short)(block[n, row] + block[n, row - 8]));
                row += 8;
            }
            row = 8;
            for (int y = 1; y < 8; y++)
            {
                for (int x = 1; x < 8; x++)
                    block[n, row + x] = unchecked((short)(block[n, row + x] + block[n, row + x - 9]));
                row += 8;
            }
        }

        private void RestoreBlockV2(short[,] block, int plane)
        {
            for (int i = 0; i < 64; i++)
            {
                int n = GetIntV2(out int skip);
                if (n != 0) block[plane, ZigzagOrder[i]] = (short)n;
                else if (skip == 0) break;
                else i += skip - 1;
            }
            for (int row = 0; row < 64; row += 8)
                for (int x = 1; x < 8; x++)
                    block[plane, row + x] = unchecked((short)(block[plane, row + x] + block[plane, row + x - 1]));
            for (int row = 8; row < 64; row += 8)
                for (int x = 0; x < 8; x++)
                    block[plane, row + x] = unchecked((short)(block[plane, row + x] + block[plane, row - 8 + x]));
        }
    }
}
