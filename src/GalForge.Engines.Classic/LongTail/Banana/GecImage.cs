// Format references (MIT): GARbro-Mod ArcFormats/Banana/ImageGEC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BananaGecImage()
    : ClassicImage("image.banana.gec", "Yellow Pig / BANANA GEC", "Banana", ".gec")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length <= 0x11 || l.MaxProbeBytes < 0x11) return false;
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        byte[] hdr = s.ReadBytesAt(0, (int)Math.Min(0x1D, Math.Min(s.Length, l.MaxProbeBytes)));
        byte type = hdr[0];
        if (type is not (0 or 1)) return false;
        if (type == 1 && (s.Length <= 0x1D || hdr.Length < 0x1D)) return false;
        int ox = (short)U16(hdr, 1);
        int oy = (short)U16(hdr, 3);
        int w = U16(hdr, 5);
        int h = U16(hdr, 7);
        int alphaOff = I32(hdr, 9);
        int dataOff = I32(hdr, 0x0D);
        if (ox < 0 || oy < 0 || w <= 0 || h <= 0) return false;
        if (w > l.MaxImageDimension || h > l.MaxImageDimension || (long)w * h * 4 > l.MaxDecodedImageBytes)
            return false;
        int bitsBase = type == 0 ? 0x11 : 0x1D;
        if (dataOff < 0 || (long)bitsBase + dataOff >= s.Length) return false;
        if (type == 1)
        {
            if (alphaOff <= 0 || (long)bitsBase + alphaOff >= s.Length) return false;
            int alphaW = U16(hdr, 0x15);
            int alphaH = U16(hdr, 0x17);
            if (alphaW <= 0 || alphaH <= 0 || ox + w > alphaW || oy + h > alphaH) return false;
            if (alphaW > l.MaxImageDimension || alphaH > l.MaxImageDimension) return false;
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] input = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte type = input[0];
        Require(type is 0 or 1 && input.Length > (type == 0 ? 0x11 : 0x1D), "Invalid GEC header.");
        int ox = (short)U16(input, 1);
        int oy = (short)U16(input, 3);
        int w = U16(input, 5);
        int h = U16(input, 7);
        int alphaOff = I32(input, 9);
        int dataOff = I32(input, 0x0D);
        int rgbaLen = Pixels(w, h, c.Limits);

        var reader = new GecReader(input, type, ox, oy, w, h, alphaOff, dataOff, rgbaLen, c.Limits, c.CancellationToken);
        byte[] rgba = reader.Unpack();
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }

    private sealed class GecReader(
        byte[] input,
        byte type,
        int offsetX,
        int offsetY,
        int width,
        int height,
        int alphaOffset,
        int dataOffset,
        int rgbaLen,
        ResourceLimits limits,
        CancellationToken ct)
    {
        private readonly byte[] _mtf = new byte[0x100];
        private readonly ushort[] _t1 = new ushort[0x100];
        private readonly ushort[] _t2 = new ushort[0x100];
        private readonly ushort[] _t3 = new ushort[0x10002];
        private byte[] _bgr = [];
        private int _bits;
        private int _bitsSrc;
        private int _bitsCount;
        private int _dst;

        public byte[] Unpack()
        {
            if (type == 0)
            {
                UnpackPixels(0x11);
                return ClassicWave4Helper.Bgr24ToRgba(_bgr, width, height, checked(width * 3), flipVertical: true);
            }

            UnpackPixels(0x1D);
            int bitsPos = checked(0x1D + alphaOffset);
            int alphaW = U16(input, 0x15);
            int alphaH = U16(input, 0x17);
            Pixels(alphaW, alphaH, limits);
            Require(offsetX >= 0 && offsetY >= 0 && offsetX + width <= alphaW && offsetY + height <= alphaH,
                "GEC alpha bounds invalid.");
            int alphaDataPos = checked(bitsPos + I32(input, 0x19));
            byte[] alpha = UnpackAlpha(bitsPos, alphaDataPos, alphaW, alphaH);

            byte[] rgba = new byte[rgbaLen];
            int alphaY = alphaH - height - offsetY;
            int dst = 0;
            for (int y = height - 1; y >= 0; y--)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                int sRgb = y * width * 3;
                int sAlpha = (alphaY + y) * alphaW + offsetX;
                for (int x = 0; x < width; x++)
                {
                    rgba[dst++] = _bgr[sRgb + 2];
                    rgba[dst++] = _bgr[sRgb + 1];
                    rgba[dst++] = _bgr[sRgb];
                    rgba[dst++] = alpha[sAlpha + x];
                    sRgb += 3;
                }
            }
            return rgba;
        }

        private void UnpackPixels(int bitsStart)
        {
            _bitsSrc = bitsStart;
            _bitsCount = 0;
            int total = Size(checked((long)width * height * 3), limits.MaxMemoryCacheBytes);
            _bgr = new byte[total];
            int src = checked(bitsStart + dataOffset);
            Require(src >= 0 && src <= input.Length, "Invalid GEC pixel data offset.");
            for (int i = 0; i < 0x100; i++) _mtf[i] = (byte)i;
            byte[] frame1 = new byte[0x10002];
            byte[] frame2 = new byte[0x10002];
            _dst = 0;
            while (_dst < _bgr.Length)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(_bgr.Length - _dst, 0xFFFF);
                if (GetNextBit() != 0)
                {
                    ReadFrame(frame1, count + 2);
                    UnpackFrame1(frame1, frame2, count + 2);
                    UnpackFrame2(frame2, 2, count, (ushort)U16(frame2, 0));
                }
                else
                {
                    src = UnpackRle(src, count);
                }
            }
        }

        private byte[] UnpackAlpha(int bitsStart, int dataSrc, int alphaW, int alphaH)
        {
            _bitsSrc = bitsStart;
            _bitsCount = 0;
            int total = Size(checked((long)alphaW * alphaH), limits.MaxMemoryCacheBytes);
            byte[] alpha = new byte[total];
            Require(dataSrc >= 0 && dataSrc <= input.Length, "Invalid GEC alpha data offset.");
            int dst = 0;
            while (dst < total)
            {
                if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                if (GetNextBit() != 0)
                {
                    int count = GetInt();
                    Require(dataSrc < input.Length && count > 0 && count <= total - dst, "Invalid GEC alpha run.");
                    byte v = input[dataSrc++];
                    alpha.AsSpan(dst, count).Fill(v);
                    dst += count;
                }
                else
                {
                    Require(dataSrc < input.Length, "Truncated GEC alpha literal.");
                    alpha[dst++] = input[dataSrc++];
                }
            }
            return alpha;
        }

        private void ReadFrame(byte[] frame, int count)
        {
            int j = 0;
            while (j < count)
            {
                if ((j & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                if (GetNextBit() != 0)
                {
                    frame[j++] = (byte)GetInt();
                }
                else
                {
                    int n = GetInt();
                    Require(n > 0 && n <= count - j, "Invalid GEC frame zero run.");
                    frame.AsSpan(j, n).Clear();
                    j += n;
                }
            }
        }

        private void UnpackFrame1(byte[] frame, byte[] dst, int count)
        {
            byte prev = 1;
            for (int n = 0; n < count; n++)
            {
                byte v8 = frame[n];
                byte v9 = _mtf[v8];
                if (v8 == 1)
                {
                    if (prev != 0)
                    {
                        _mtf[1] = _mtf[0];
                        _mtf[0] = v9;
                    }
                }
                else if (v8 > 1)
                {
                    Buffer.BlockCopy(_mtf, 1, _mtf, 2, v8 - 1);
                    _mtf[1] = v9;
                }
                dst[n] = v9;
                prev = v8;
            }
        }

        private void UnpackFrame2(byte[] frame, int src, int count, ushort first)
        {
            Array.Clear(_t1);
            for (int i = 0; i < count; i++) _t1[frame[src + i]]++;
            ushort v = 0;
            for (int i = 0; i < 0x100; i++)
            {
                _t2[i] = v;
                v += _t1[i];
                _t1[i] = 0;
            }
            for (int i = 0; i < count; i++)
            {
                int d = frame[src + i];
                _t3[_t2[d] + _t1[d]++] = (ushort)i;
            }
            Require(first < count, "Invalid GEC BWT seed index.");
            ushort next = _t3[first];
            Require(_dst + count <= _bgr.Length, "GEC output overflow.");
            for (int i = 0; i < count; i++)
            {
                _bgr[_dst++] = frame[src + next];
                next = _t3[next];
            }
        }

        private int UnpackRle(int src, int count)
        {
            while (count > 0)
            {
                if (GetNextBit() == 0)
                {
                    Bounds(src, 3, input.Length);
                    Require(_dst + 3 <= _bgr.Length, "GEC RLE output overflow.");
                    _bgr[_dst++] = input[src++];
                    _bgr[_dst++] = input[src++];
                    _bgr[_dst++] = input[src++];
                    count -= 3;
                }
                else
                {
                    int n = checked(GetInt() * 3);
                    Bounds(src, 3, input.Length);
                    Require(n >= 3 && n <= count && _dst + n <= _bgr.Length, "Invalid GEC RLE run.");
                    _bgr[_dst] = input[src++];
                    _bgr[_dst + 1] = input[src++];
                    _bgr[_dst + 2] = input[src++];
                    if (n > 3)
                        Wave7Batch1Helper.CopyOverlapped(_bgr, _dst, _dst + 3, n - 3);
                    _dst += n;
                    count -= n;
                }
            }
            return src;
        }

        private int GetInt()
        {
            int count = 0;
            while (GetNextBit() == 0)
            {
                count++;
                Require(count < 30, "Invalid GEC gamma length.");
            }
            int v = 1;
            for (int i = 0; i < count; i++)
                v = (v << 1) | GetNextBit();
            return v;
        }

        private int GetNextBit()
        {
            if (_bitsCount-- <= 0)
            {
                Bounds(_bitsSrc, 4, input.Length);
                _bits = I32(input, _bitsSrc);
                _bitsSrc += 4;
                _bitsCount = 31;
            }
            else
            {
                _bits >>= 1;
            }
            return _bits & 1;
        }
    }
}
