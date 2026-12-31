// Format references (MIT): GARbro-Mod ArcFormats/Eternity/ImageSGF.cs (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

internal sealed class EternitySgfImage()
    : ClassicImage("image.eternity.sgf", "Eternity SGF Image", "Eternity", ".sgf")
{
    private static bool TryReadHeader(
        IBinarySource s, ResourceLimits l, out int w, out int h, out bool hasAlpha,
        out int blockSize, out long dataOff, out long alphaOff)
    {
        w = h = blockSize = 0;
        hasAlpha = false;
        dataOff = alphaOff = 0;
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20) return false;
        if (!Magic(s, "SG"u8) || s.ReadUInt16LE(2) != 100) return false;
        w = s.ReadUInt16LE(4);
        h = s.ReadUInt16LE(6);
        hasAlpha = s.ReadInt32LE(8) != 0;
        blockSize = s.ReadUInt16LE(0x0C);
        dataOff = s.ReadUInt32LE(0x14);
        alphaOff = s.ReadUInt32LE(0x1C);
        if (w <= 0 || h <= 0 || blockSize <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension)
            return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        return dataOff >= 0x20 && dataOff + 8 <= s.Length;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadHeader(s, l, out _, out _, out _, out _, out _, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, c.Limits, out int width, out int height, out bool hasAlpha,
            out int blockSize, out long dataOff, out long alphaOff), "Invalid SGF header.");
        int rgbaLen = Pixels(width, height, c.Limits);

        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgr = new byte[checked(width * height * 3)];
        var decoder = new BitStreamDecoder(data);
        long nextPos = dataOff;
        int dst = 0;
        byte b = 0, g = 0, r = 0;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int rowStart = dst;
            if ((y % blockSize) == 0)
            {
                decoder.Position = (int)nextPos;
                nextPos += decoder.ReadUInt32();
                b = decoder.ReadUInt8();
                g = decoder.ReadUInt8();
                r = decoder.ReadUInt8();
                decoder.ReadUInt8();
                decoder.ResetMasks();
            }
            for (int x = 0; x < width; x++)
            {
                b = decoder.NextByte(b);
                g = decoder.NextByte(g);
                r = decoder.NextByte(r);
                bgr[dst++] = b;
                bgr[dst++] = g;
                bgr[dst++] = r;
            }
            b = bgr[rowStart];
            g = bgr[rowStart + 1];
            r = bgr[rowStart + 2];
        }

        byte[] rgba = new byte[rgbaLen];
        int count = width * height;
        for (int i = 0; i < count; i++)
        {
            int sp = i * 3;
            int dp = i * 4;
            rgba[dp] = bgr[sp + 2];
            rgba[dp + 1] = bgr[sp + 1];
            rgba[dp + 2] = bgr[sp];
            rgba[dp + 3] = 255;
        }

        if (hasAlpha && alphaOff >= 0x20 && alphaOff + 2 <= data.Length)
        {
            ushort sig = (ushort)U16(data, (int)alphaOff);
            if (sig == 0x2041) // "A "
            {
                byte[] alpha = ReadAlphaSection(data, (int)alphaOff, width, height, c.CancellationToken);
                for (int i = 0; i < count; i++)
                    rgba[i * 4 + 3] = alpha[i];
            }
            else if (sig == 0x4D42) // "BM"
            {
                try
                {
                    byte[] bmpSlice = data.AsSpan((int)alphaOff).ToArray();
                    var (aw, ah, aRgba) = SkiaImageRgba.Decode(bmpSlice, c.Limits, c.CancellationToken);
                    if (aw == width && ah == height)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int p = i * 4;
                            rgba[p + 3] = (byte)((aRgba[p] * 77 + aRgba[p + 1] * 150 + aRgba[p + 2] * 29) >> 8);
                        }
                    }
                }
                catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
                {
                }
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }

    private static byte[] ReadAlphaSection(byte[] data, int alphaOff, int width, int height, CancellationToken ct)
    {
        Require(alphaOff + 0x14 <= data.Length, "Truncated SGF alpha header.");
        int blockSize = U16(data, alphaOff + 8);
        Require(blockSize > 0, "Invalid SGF alpha block size.");
        long nextPos = alphaOff + U32(data, alphaOff + 0x10);
        byte[] alpha = new byte[checked(width * height)];
        var decoder = new BitStreamDecoder(data);
        int dst = alpha.Length - width;
        byte a = 0;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int rowStart = dst;
            if ((y % blockSize) == 0)
            {
                decoder.Position = (int)nextPos;
                nextPos += decoder.ReadUInt32();
                a = (byte)decoder.ReadUInt32();
                decoder.ResetMasks();
            }
            for (int x = 0; x < width; x++)
            {
                a = decoder.NextByte(a);
                alpha[dst++] = a;
            }
            a = alpha[rowStart];
            dst = rowStart - width;
        }
        return alpha;
    }

    private sealed class BitStreamDecoder(byte[] data)
    {
        public int Position;
        private uint _m1 = 1, _m2 = 1, _m3 = 1, _m4 = 1, _m5 = 1;
        private uint _in1, _in2, _in3, _in4, _in5;

        public void ResetMasks() => _m1 = _m2 = _m3 = _m4 = _m5 = 1;

        public byte ReadUInt8()
        {
            Require(Position >= 0 && Position < data.Length, "Unexpected end of SGF stream.");
            return data[Position++];
        }

        public uint ReadUInt32()
        {
            Require(Position >= 0 && Position + 4 <= data.Length, "Unexpected end of SGF stream.");
            uint v = U32(data, Position);
            Position += 4;
            return v;
        }

        public byte NextByte(byte prev)
        {
            if (_m1 == 1) _in1 = ReadUInt32();
            if ((_m1 & _in1) == 0)
            {
                if (_m2 == 1) _in2 = ReadUInt32();
                if ((_m2 & _in2) != 0)
                {
                    if (_m3 == 1) _in3 = ReadUInt32();
                    if (_m4 == 1) _in4 = ReadUInt32();
                    uint diff = (_in4 & 0x0F) + 1;
                    prev = (_m3 & _in3) != 0 ? unchecked((byte)(prev - diff)) : unchecked((byte)(prev + diff));
                    _in4 >>= 4;
                    _m3 = BitOperations.RotateLeft(_m3, 1);
                    _m4 = BitOperations.RotateLeft(_m4, 4);
                }
                else
                {
                    if (_m5 == 1) _in5 = ReadUInt32();
                    prev = (byte)_in5;
                    _in5 >>= 8;
                    _m5 = BitOperations.RotateLeft(_m5, 8);
                }
                _m2 = BitOperations.RotateLeft(_m2, 1);
            }
            _m1 = BitOperations.RotateLeft(_m1, 1);
            return prev;
        }
    }
}
