// Format references (MIT): GARbro-Mod ArcFormats/Abogado/ImageKG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AbogadoKgImage()
    : ClassicImage("image.abogado.kg", "AbogadoPowers KG Image", "Abogado", ".kg")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x0202474Bu, 0x0102474Bu, 0x0200474Bu, 0x0100474Bu]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x30) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x0202474Bu or 0x0102474Bu or 0x0200474Bu or 0x0100474Bu)) return false;
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int bpp = s.ReadUInt8(3) == 2 ? 24 : 8;
        int palOff = s.ReadInt32LE(0x0C);
        int dataOff = s.ReadInt32LE(0x10);
        int alphaOff = s.ReadUInt8(2) == 2 ? s.ReadInt32LE(0x2C) : 0;
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (bpp == 8 && (palOff < 0x30 || palOff + 1024L > s.Length)) return false;
        if (dataOff < 0x30 || dataOff >= s.Length) return false;
        return alphaOff == 0 || (alphaOff >= 0x30 && alphaOff < s.Length);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] input = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int w = U16(input, 4);
        int h = U16(input, 6);
        int bpp = input[3] == 2 ? 24 : 8;
        int palOff = I32(input, 0x0C);
        int dataOff = I32(input, 0x10);
        int alphaOff = input[2] == 2 ? I32(input, 0x2C) : 0;
        int rgbaLen = Pixels(w, h, c.Limits);

        var reader = new KgReader(input, w, h, bpp, palOff, dataOff, alphaOff, rgbaLen, c.CancellationToken);
        byte[] rgba = reader.Unpack();
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private sealed class KgReader(
        byte[] input,
        int width,
        int height,
        int bpp,
        int paletteOffset,
        int dataOffset,
        int alphaOffset,
        int rgbaLen,
        CancellationToken ct)
    {
        private readonly byte[] _dict = new byte[0x800];
        private byte[] _output = [];
        private int _pixelSize;
        private int _stride;
        private int _pos;
        private int _bits;
        private int _bitCount;

        public byte[] Unpack()
        {
            _pixelSize = bpp / 8;
            _stride = checked(width * _pixelSize);
            _output = new byte[checked(_stride * height)];

            byte[] palette = [];
            if (bpp == 8)
            {
                Bounds(paletteOffset, 1024, input.Length);
                palette = input.AsSpan(paletteOffset, 1024).ToArray();
            }

            ResetBits(dataOffset);
            ResetDict();
            UnpackChannel(0);
            if (_pixelSize > 1)
            {
                UnpackChannel(1);
                UnpackChannel(2);
            }

            bool hasAlpha = false;
            if (alphaOffset != 0)
            {
                ConvertToBgr32(palette);
                try
                {
                    ResetBits(alphaOffset);
                    ResetDict();
                    UnpackChannel(3);
                    hasAlpha = true;
                }
                catch (Exception ex) when (BadInput(ex))
                {
                    hasAlpha = false;
                }
            }

            if (_pixelSize == 4)
                return ClassicWave4Helper.BgraToRgba(_output, width, height, _stride, flipVertical: true, opaque: !hasAlpha);
            if (_pixelSize == 3)
                return ClassicWave4Helper.Bgr24ToRgba(_output, width, height, _stride, flipVertical: true);
            return ClassicWave4Helper.Indexed8ToRgba(_output, palette, width, height, _stride, flipVertical: true);
        }

        private void ResetBits(int offset)
        {
            Require(offset >= 0 && offset <= input.Length, "Invalid KG bitstream offset.");
            _pos = offset;
            _bits = 0;
            _bitCount = 0;
        }

        private int GetBits(int count)
        {
            while (_bitCount < count)
            {
                if (_pos >= input.Length) return -1;
                _bits = (_bits << 8) | input[_pos++];
                _bitCount += 8;
            }
            _bitCount -= count;
            int value = (_bits >> _bitCount) & ((1 << count) - 1);
            return value;
        }

        private void ResetDict()
        {
            for (int i = 0; i < 0x800; i++)
                _dict[i] = (byte)(i & 7);
        }

        private void ConvertToBgr32(byte[] palette)
        {
            int oldPixelSize = _pixelSize;
            byte[] oldOut = _output;
            _stride = checked(width * 4);
            _output = new byte[rgbaLen];
            _pixelSize = 4;
            int dst = 0;
            if (oldPixelSize == 1)
            {
                for (int src = 0; src < oldOut.Length; src++)
                {
                    int p = oldOut[src] * 4;
                    _output[dst] = palette[p];
                    _output[dst + 1] = palette[p + 1];
                    _output[dst + 2] = palette[p + 2];
                    _output[dst + 3] = 255;
                    dst += 4;
                }
            }
            else
            {
                for (int src = 0; src < oldOut.Length; src += oldPixelSize)
                {
                    _output[dst] = oldOut[src];
                    _output[dst + 1] = oldOut[src + 1];
                    _output[dst + 2] = oldOut[src + 2];
                    _output[dst + 3] = 255;
                    dst += 4;
                }
            }
        }

        private void UnpackChannel(int dst)
        {
            Require(dst + _pixelSize < _output.Length, "KG buffer too small.");
            int b0 = GetBits(8);
            int b1 = GetBits(8);
            Require(b0 >= 0 && b1 >= 0, "Truncated KG channel header.");
            _output[dst] = (byte)b0;
            dst += _pixelSize;
            _output[dst] = (byte)b1;
            dst += _pixelSize;

            int step = 0;
            while (dst < _output.Length)
            {
                if ((step++ & 0x7FFF) == 0) ct.ThrowIfCancellationRequested();
                int ctl = GetBits(1);
                Require(ctl >= 0, "Truncated KG bitstream.");
                if (ctl == 0)
                {
                    byte b = GetPixel(dst);
                    _output[dst] = b;
                    UpdateDict(b, _output[dst - _pixelSize]);
                    dst += _pixelSize;
                    continue;
                }
                int modeBit = GetBits(1);
                Require(modeBit >= 0, "Truncated KG mode bit.");
                ctl = modeBit != 0 ? GetBits(2) : 4;
                Require(ctl >= 0, "Truncated KG offset selector.");
                int offset = ctl switch
                {
                    0 => _stride,
                    1 => _stride - _pixelSize,
                    2 => _stride + _pixelSize,
                    3 => 2 * _pixelSize,
                    _ => _pixelSize
                };
                int count = GetCount();
                Require(count > 0, "Invalid KG match count.");
                int src = dst - offset;
                Require(src >= 0 && (long)dst + (long)(count - 1) * _pixelSize < _output.Length,
                    "Invalid KG match range.");
                for (int i = 0; i < count; i++)
                {
                    _output[dst] = _output[src];
                    dst += _pixelSize;
                    src += _pixelSize;
                }
            }
        }

        private byte GetPixel(int dst)
        {
            int flag = GetBits(1);
            Require(flag >= 0, "Truncated KG literal flag.");
            if (flag == 1)
            {
                int lit = GetBits(8);
                Require(lit >= 0, "Truncated KG literal byte.");
                return (byte)lit;
            }
            int idx = GetBits(3);
            Require(idx >= 0, "Truncated KG dict index.");
            return _dict[8 * _output[dst - _pixelSize] + idx];
        }

        private void UpdateDict(byte b, byte prev)
        {
            int s = 8 * prev;
            int i = 0;
            for (; i < 8; i++)
                if (_dict[s + i] == b) break;
            if (i != 0)
            {
                if (i == 8) i = 7;
                Buffer.BlockCopy(_dict, s, _dict, s + 1, i);
                _dict[s] = b;
            }
        }

        private int GetCount()
        {
            int count = GetBits(2);
            Require(count >= 0, "Truncated KG count.");
            if (count != 0) return count;
            count = GetBits(4);
            Require(count >= 0, "Truncated KG count4.");
            if (count != 0) return count + 3;
            count = GetBits(8);
            Require(count >= 0, "Truncated KG count8.");
            if (count != 0) return count;
            count = GetBits(16);
            Require(count >= 0, "Truncated KG count16.");
            if (count != 0) return count;
            int hi = GetBits(16);
            int lo = GetBits(16);
            Require(hi >= 0 && lo >= 0, "Truncated KG count32.");
            return checked((hi << 16) | lo);
        }
    }
}
