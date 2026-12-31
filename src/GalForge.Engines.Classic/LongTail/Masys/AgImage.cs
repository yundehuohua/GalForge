// Format reference (MIT): GARbro-Mod ArcFormats/Masys/ImageAG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MasysAgImage()
    : ClassicImage("image.masys.ag", "Masys AG Image", "Masys", ".ag", ".acg")
{
    private const int HeaderSize = 0x3F;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AGd\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < HeaderSize || l.MaxProbeBytes < HeaderSize || !Magic(s, "AGd\0"u8))
            return false;
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension ||
            (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        for (int i = 0; i < 6; i++)
        {
            long off = s.ReadUInt32LE(0x0C + i * 8);
            int size = s.ReadInt32LE(0x10 + i * 8);
            if (size < 0) return false;
            if (size > 0 && (off < HeaderSize || off > s.Length - size))
                return false;
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, HeaderSize, HeaderSize);
        int width = Size(U32(hdr, 4), c.Limits.MaxImageDimension);
        int height = Size(U32(hdr, 8), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(width, height, c.Limits);

        long maxMem = c.Limits.MaxMemoryCacheBytes;
        long totalStreamBytes = 0;
        var streams = new AgBitStream?[5];
        for (int i = 0; i < 5; i++)
        {
            uint off = U32(hdr, 0x0C + i * 8);
            int size = I32(hdr, 0x10 + i * 8);
            Require(size >= 0, "Negative AG stream size.");
            if (size > 0)
            {
                totalStreamBytes = checked(totalStreamBytes + size);
                Size(totalStreamBytes, maxMem);
                streams[i] = new AgBitStream(Bytes(s, off, size, maxMem, c.CancellationToken));
            }
        }

        uint alphaOff = U32(hdr, 0x34);
        int alphaSize = I32(hdr, 0x38);
        Require(alphaSize >= 0, "Negative AG alpha stream size.");
        byte[]? alpha = null;
        if (alphaSize > 0)
        {
            Size(checked(totalStreamBytes + alphaSize + (long)width * height), maxMem);
            byte[] packedAlpha = Bytes(s, alphaOff, alphaSize, maxMem, c.CancellationToken);
            alpha = DecodeAlphaRle(packedAlpha, checked(width * height), c.CancellationToken);
        }

        byte[] first = [hdr[0x3C], hdr[0x3D], hdr[0x3E]];
        byte[] rgba = new byte[rgbaLen];
        int stride = width * 4;

        byte ReadColor(int channel)
        {
            var s1 = streams[0] ?? throw new InvalidDataException("Missing AG stream 1.");
            if (s1.GetBit() != 0)
            {
                var s5 = streams[4] ?? throw new InvalidDataException("Missing AG stream 5.");
                return s5.GetByte();
            }
            var s3 = streams[2] ?? throw new InvalidDataException("Missing AG stream 3.");
            if (s3.GetBit() != 0)
                return first[channel];
            var s4 = streams[3] ?? throw new InvalidDataException("Missing AG stream 4.");
            var s2 = streams[1] ?? throw new InvalidDataException("Missing AG stream 2.");
            byte delta = (byte)(s4.GetNibble() + 1);
            return s2.GetBit() != 0 ? unchecked((byte)(first[channel] - delta)) : unchecked((byte)(first[channel] + delta));
        }

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int rowDst = y * stride;
            for (int x = 0; x < width; x++)
            {
                byte b = ReadColor(0);
                byte g = ReadColor(1);
                byte r = ReadColor(2);
                int dst = rowDst + x * 4;
                rgba[dst] = r;
                rgba[dst + 1] = g;
                rgba[dst + 2] = b;
                rgba[dst + 3] = alpha is null ? (byte)255 : (byte)Math.Min(alpha[y * width + x] * 0xFF / 0x40, 0xFF);
                first[0] = b;
                first[1] = g;
                first[2] = r;
            }
            first[0] = rgba[rowDst + 2];
            first[1] = rgba[rowDst + 1];
            first[2] = rgba[rowDst];
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static byte[] DecodeAlphaRle(ReadOnlySpan<byte> src, int pixelCount, CancellationToken ct)
    {
        byte[] dstBuf = new byte[pixelCount];
        int s = 0;
        int d = 0;
        while (d < pixelCount)
        {
            if ((d & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(s < src.Length, "Truncated AG alpha RLE stream.");
            byte v = src[s++];
            if ((v & 0x80) != 0)
            {
                v &= 0x7F;
                Require(s + 1 < src.Length, "Truncated AG alpha RLE count.");
                int count = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2));
                s += 2;
                Require(count <= pixelCount - d, "AG alpha RLE overflow.");
                dstBuf.AsSpan(d, count).Fill(v);
                d += count;
            }
            else
            {
                dstBuf[d++] = v;
            }
        }
        return dstBuf;
    }

    private sealed class AgBitStream(byte[] input)
    {
        private int _src;
        private int _bits = 1;

        public int GetBit()
        {
            if (_bits == 1)
            {
                Require(_src < input.Length, "Truncated AG bitstream.");
                _bits = input[_src++] | 0x100;
            }
            int bit = _bits & 1;
            _bits >>= 1;
            return bit;
        }

        public int GetNibble()
        {
            if (_bits == 1)
            {
                Require(_src < input.Length, "Truncated AG bitstream.");
                _bits = input[_src++] | 0x100;
            }
            int bits = _bits & 0x0F;
            _bits >>= 4;
            return bits;
        }

        public byte GetByte()
        {
            Require(_src < input.Length, "Truncated AG byte stream.");
            return input[_src++];
        }
    }
}
