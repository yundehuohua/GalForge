// Format references (MIT): GARbro-Mod ArcFormats/Dac/ImageDGC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class DacDgcImage()
    : ClassicImage("image.dac.dgc", "DAC DGC Image", "DAC", ".dgc")
{
    private const uint DgcMagic = 0x00434744u; // "DGC\0"
    private const uint FlagAlphaChannel = 0x04000000u;
    private const uint FlagUseDictionary = 0x02000000u;

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [DgcMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 14 || l.MaxProbeBytes < 12 || s.ReadUInt32LE(0) != DgcMagic) return false;
        int w = s.ReadUInt16LE(8);
        int h = s.ReadUInt16LE(10);
        return w is > 0 and <= 0x7FFF && h is > 0 and <= 0x7FFF &&
               w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] input = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(input.Length >= 12 && U32(input, 0) == DgcMagic, "Invalid DGC header.");
        uint flags = U32(input, 4);
        int w = U16(input, 8);
        int h = U16(input, 10);
        Pixels(w, h, c.Limits);

        var reader = new DgcReader(input, 12, flags, w, h, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = reader.Unpack();
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private sealed class DgcReader(
        byte[] input, int startPos, uint flags, int width, int height, long maxBytes, CancellationToken ct)
    {
        private readonly bool _useDict = (flags & FlagUseDictionary) != 0;
        private readonly bool _hasAlpha = (flags & FlagAlphaChannel) != 0;
        private readonly int _maxDictSize = (int)(flags & 0x00FFFFFFu);
        private int _pos = startPos;
        private int _pixelSize;
        private int _stride;
        private byte[] _output = [];

        private byte ReadU8()
        {
            Require(_pos < input.Length, "Truncated DGC stream.");
            return input[_pos++];
        }

        private ushort ReadU16()
        {
            Bounds(_pos, 2, input.Length);
            ushort v = (ushort)U16(input, _pos);
            _pos += 2;
            return v;
        }

        private short ReadI16() => unchecked((short)ReadU16());

        private void ReadInto(byte[] dst, int offset, int count)
        {
            Bounds(_pos, count, input.Length);
            Bounds(offset, count, dst.Length);
            Buffer.BlockCopy(input, _pos, dst, offset, count);
            _pos += count;
        }

        public byte[] Unpack()
        {
            _pixelSize = _hasAlpha ? 4 : 3;
            _stride = checked(width * _pixelSize);
            int total = Size(checked((long)_stride * height), maxBytes);
            _output = new byte[total];

            if (!_useDict) UnpackLz();
            else if (_maxDictSize > 0x100) UnpackWithDictLarge();
            else UnpackWithDictSmall();

            if (_hasAlpha) UnpackAlpha();

            return _hasAlpha
                ? ClassicWave4Helper.BgraToRgba(_output, width, height, _stride)
                : ClassicWave4Helper.Bgr24ToRgba(_output, width, height, _stride);
        }

        private void UnpackWithDictLarge()
        {
            Require(_maxDictSize > 0 && _maxDictSize <= 0x10000, "Invalid DGC dictionary size.");
            byte[] dict = new byte[Size(checked((long)_maxDictSize * 3), maxBytes)];
            for (int y = 0; y < height;)
            {
                ct.ThrowIfCancellationRequested();
                int dictLen = ReadU16() + 1;
                Require(dictLen <= _maxDictSize, "DGC dictionary length exceeds header limit.");
                ReadInto(dict, 0, dictLen * 3);
                int yEnd = ReadU16();
                Require(yEnd > y && yEnd <= height, "Invalid DGC band end row.");
                for (; y < yEnd; y++)
                {
                    int dst = y * _stride;
                    short lineSize = ReadI16();
                    if (lineSize > 0)
                    {
                        if (dictLen > 256) UnpackLine16(dst, lineSize, dict, dictLen);
                        else UnpackLine8(dst, lineSize, dict, dictLen);
                    }
                    else if (lineSize < 0)
                    {
                        int srcRow = y + lineSize;
                        Require(srcRow >= 0, "Invalid DGC row back-reference.");
                        Buffer.BlockCopy(_output, srcRow * _stride, _output, dst, _stride);
                    }
                    else
                    {
                        for (int x = 0; x < width; x++)
                        {
                            int idx = dictLen > 256 ? ReadU16() : ReadU8();
                            Require(idx < dictLen, "Invalid DGC dictionary index.");
                            int dp = idx * 3;
                            _output[dst] = dict[dp];
                            _output[dst + 1] = dict[dp + 1];
                            _output[dst + 2] = dict[dp + 2];
                            dst += _pixelSize;
                        }
                    }
                }
            }
        }

        private void UnpackWithDictSmall()
        {
            Require(_maxDictSize > 0, "Invalid DGC small dictionary size.");
            byte[] dict = new byte[Size(checked((long)_maxDictSize * 3), maxBytes)];
            int dictLen = ReadU8() + 1;
            Require(dictLen <= _maxDictSize, "DGC small dictionary overflow.");
            ReadInto(dict, 0, dictLen * 3);
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                int dst = y * _stride;
                short lineSize = ReadI16();
                if (lineSize > 0) UnpackLine8(dst, lineSize, dict, dictLen);
                else if (lineSize < 0)
                {
                    int srcRow = y + lineSize;
                    Require(srcRow >= 0, "Invalid DGC row back-reference.");
                    Buffer.BlockCopy(_output, srcRow * _stride, _output, dst, _stride);
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        int idx = ReadU8();
                        Require(idx < dictLen, "Invalid DGC dictionary index.");
                        int dp = idx * 3;
                        _output[dst] = dict[dp];
                        _output[dst + 1] = dict[dp + 1];
                        _output[dst + 2] = dict[dp + 2];
                        dst += _pixelSize;
                    }
                }
            }
        }

        private void UnpackLz()
        {
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                int dst = y * _stride;
                short lineSize = ReadI16();
                if (lineSize > 0) UnpackLineLz(dst, lineSize);
                else if (lineSize < 0)
                {
                    int srcRow = y + lineSize;
                    Require(srcRow >= 0, "Invalid DGC LZ row back-reference.");
                    Buffer.BlockCopy(_output, srcRow * _stride, _output, dst, _stride);
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        ReadInto(_output, dst, 3);
                        dst += _pixelSize;
                    }
                }
            }
        }

        private void UnpackAlpha()
        {
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
                int dst = 3 + y * _stride;
                short lineSize = ReadI16();
                if (lineSize > 0) UnpackLineAlpha(dst, lineSize);
                else if (lineSize < 0)
                {
                    int srcRow = y + lineSize;
                    Require(srcRow >= 0, "Invalid DGC alpha row back-reference.");
                    int src = 3 + srcRow * _stride;
                    for (int x = 0; x < width; x++)
                    {
                        _output[dst] = _output[src];
                        dst += _pixelSize;
                        src += _pixelSize;
                    }
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        _output[dst] = ReadU8();
                        dst += _pixelSize;
                    }
                }
            }
        }

        private void UnpackLine16(int dst, int length, byte[] dict, int dictLen)
        {
            while (length > 0)
            {
                short ctl = ReadI16();
                length -= 2;
                if ((ctl & 0x8000) != 0)
                {
                    int count = ((ctl & 0x3F) + 2) * _pixelSize;
                    int offset = (ctl >> 6) * _pixelSize;
                    Wave7Batch1Helper.CopyOverlapped(_output, dst + offset, dst, count);
                    dst += count;
                }
                else
                {
                    int count = ctl & 0x1FFF;
                    if ((ctl & 0x4000) != 0)
                    {
                        int idx = (ctl & 0x2000) != 0 ? ReadU8() : ReadU16();
                        length -= (ctl & 0x2000) != 0 ? 1 : 2;
                        Require(idx < dictLen, "Invalid DGC line16 index.");
                        int dp = idx * 3;
                        while (count-- > 0)
                        {
                            Bounds(dst, 3, _output.Length);
                            _output[dst] = dict[dp];
                            _output[dst + 1] = dict[dp + 1];
                            _output[dst + 2] = dict[dp + 2];
                            dst += _pixelSize;
                        }
                    }
                    else
                    {
                        while (count-- > 0)
                        {
                            int idx = (ctl & 0x2000) != 0 ? ReadU8() : ReadU16();
                            length -= (ctl & 0x2000) != 0 ? 1 : 2;
                            Require(idx < dictLen, "Invalid DGC line16 index.");
                            int dp = idx * 3;
                            Bounds(dst, 3, _output.Length);
                            _output[dst] = dict[dp];
                            _output[dst + 1] = dict[dp + 1];
                            _output[dst + 2] = dict[dp + 2];
                            dst += _pixelSize;
                        }
                    }
                }
            }
        }

        private void UnpackLine8(int dst, int length, byte[] dict, int dictLen)
        {
            while (length > 0)
            {
                byte ctl = ReadU8();
                length--;
                if (ctl != 0)
                {
                    int idx = ReadU8();
                    length--;
                    Require(idx < dictLen, "Invalid DGC line8 index.");
                    int dp = idx * 3;
                    for (int i = 0; i < ctl; i++)
                    {
                        Bounds(dst, 3, _output.Length);
                        _output[dst] = dict[dp];
                        _output[dst + 1] = dict[dp + 1];
                        _output[dst + 2] = dict[dp + 2];
                        dst += _pixelSize;
                    }
                }
                else
                {
                    ctl = ReadU8();
                    length--;
                    if ((ctl & 0x80) == 0)
                    {
                        int count = ctl + 2;
                        for (int i = 0; i < count; i++)
                        {
                            int idx = ReadU8();
                            length--;
                            Require(idx < dictLen, "Invalid DGC line8 literal index.");
                            int dp = idx * 3;
                            Bounds(dst, 3, _output.Length);
                            _output[dst] = dict[dp];
                            _output[dst + 1] = dict[dp + 1];
                            _output[dst + 2] = dict[dp + 2];
                            dst += _pixelSize;
                        }
                    }
                    else
                    {
                        int raw = (short)((ctl << 8) | ReadU8());
                        length--;
                        int count = ((raw & 0x3F) + 4) * _pixelSize;
                        int offset = (raw >> 6) * _pixelSize;
                        Wave7Batch1Helper.CopyOverlapped(_output, dst + offset, dst, count);
                        dst += count;
                    }
                }
            }
        }

        private void UnpackLineAlpha(int dst, int length)
        {
            while (length > 0)
            {
                byte ctl = ReadU8();
                length--;
                if (ctl != 0)
                {
                    byte alpha = ReadU8();
                    length--;
                    for (int i = 0; i < ctl; i++)
                    {
                        Require(dst >= 0 && dst < _output.Length, "DGC alpha overflow.");
                        _output[dst] = alpha;
                        dst += _pixelSize;
                    }
                }
                else
                {
                    ctl = ReadU8();
                    length--;
                    if ((ctl & 0x80) == 0)
                    {
                        int count = ctl + 2;
                        length -= count;
                        for (int i = 0; i < count; i++)
                        {
                            Require(dst >= 0 && dst < _output.Length, "DGC alpha literal overflow.");
                            _output[dst] = ReadU8();
                            dst += _pixelSize;
                        }
                    }
                    else
                    {
                        int raw = (short)((ctl << 8) | ReadU8());
                        length--;
                        int count = (raw & 0x3F) + 4;
                        int offset = (raw >> 6) * _pixelSize;
                        for (int i = 0; i < count; i++)
                        {
                            int src = dst + offset;
                            Require(src >= 0 && src < _output.Length && dst >= 0 && dst < _output.Length,
                                "Invalid DGC alpha back-reference.");
                            _output[dst] = _output[src];
                            dst += _pixelSize;
                        }
                    }
                }
            }
        }

        private void UnpackLineLz(int dst, int length)
        {
            while (length > 0)
            {
                short ctl = ReadI16();
                length -= 2;
                if ((ctl & 0x8000) != 0)
                {
                    int count = (ctl & 0x3F) + 1;
                    int offset = (ctl >> 6) * _pixelSize;
                    for (int i = 0; i < count; i++)
                    {
                        int src = dst + offset;
                        Require(src >= 0 && src + 3 <= _output.Length && dst >= 0 && dst + 3 <= _output.Length,
                            "Invalid DGC LZ match.");
                        _output[dst] = _output[src];
                        _output[dst + 1] = _output[src + 1];
                        _output[dst + 2] = _output[src + 2];
                        dst += _pixelSize;
                    }
                }
                else
                {
                    int count = ctl & 0x1FFF;
                    if ((ctl & 0x4000) != 0)
                    {
                        ReadInto(_output, dst, 3);
                        length -= 3;
                        dst += _pixelSize;
                        if (--count > 0)
                        {
                            int runBytes = count * _pixelSize;
                            Wave7Batch1Helper.CopyOverlapped(_output, dst - _pixelSize, dst, runBytes);
                            dst += runBytes;
                        }
                    }
                    else
                    {
                        while (count-- > 0)
                        {
                            ReadInto(_output, dst, 3);
                            length -= 3;
                            dst += _pixelSize;
                        }
                    }
                }
            }
        }
    }
}
