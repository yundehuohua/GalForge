// Format references (MIT): GARbro-Mod ArcFormats/elf/ImageGPH.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ElfGphImage()
    : ClassicImage("image.elf.gph", "elf GPH", "elf", ".gph")
{
    private const uint GphMagic = 0x1D485047u; // "GPH\x1D"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [GphMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 10 || s.ReadUInt32LE(0) != GphMagic) return false;
        return TryReadHeader(s, l, out _, out _, out _, out _, out _, out _, out _);
    }

    private static bool TryReadHeader(
        IBinarySource s,
        ResourceLimits l,
        out int width,
        out int height,
        out int offsetX,
        out int offsetY,
        out int dataOffset,
        out int flags,
        out int dataSize)
    {
        width = height = offsetX = offsetY = dataOffset = flags = dataSize = 0;
        int frameCount = s.ReadUInt16LE(4);
        int frameOffset = s.ReadInt32LE(6);
        if (frameCount == 0 || frameOffset < 10 || frameOffset + 14L > s.Length)
            return false;

        dataSize = s.ReadInt32LE(frameOffset);
        flags = s.ReadUInt16LE(frameOffset + 4);
        long pos = frameOffset + 6L + ((flags & 4) == 0 ? 0x20L : 0L);
        if (pos + 8 > s.Length) return false;

        int left = s.ReadInt16LE(pos);
        int top = s.ReadInt16LE(pos + 2);
        int right = s.ReadInt16LE(pos + 4) + 1;
        int bottom = s.ReadInt16LE(pos + 6) + 1;
        left *= 2;
        right *= 2;
        width = right - left;
        height = bottom - top;
        offsetX = left;
        offsetY = top;
        dataOffset = frameOffset + 4;
        if (width <= 0 || height <= 0 || (width & 1) != 0) return false;
        if (width > l.MaxImageDimension || height > l.MaxImageDimension) return false;
        return (long)width * height * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadHeader(s, c.Limits, out int w, out int h, out int ox, out int oy,
            out int dataOff, out int flags, out _), "Invalid GPH header.");
        Pixels(w, h, c.Limits);
        var reader = new GphReader(s, w, h, dataOff, flags, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = reader.Unpack();
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }

    private sealed class GphReader(
        IBinarySource source,
        int width,
        int height,
        int dataOffset,
        int flags,
        long maxBytes,
        CancellationToken ct)
    {
        private readonly ushort[] _offsetTable = new ushort[0x100];
        private readonly byte[] _ring = new byte[0x1400];
        private readonly byte[] _lengthTable = new byte[0x200];
        private readonly short[] _tokenTable = new short[0x200];
        private readonly short[] _nodeTable = new short[0x600];
        private readonly int _stride = width / 2;
        private byte[] _input = [];
        private int _pos;
        private int _bits;
        private int _bitCount;
        private int _nextToken;
        private int _outPos;
        private byte[] _indexed = [];

        public byte[] Unpack()
        {
            long start = dataOffset + 2L;
            Bounds(start, 8, source.Length);
            _input = Bytes(source, start, source.Length - start, maxBytes, ct);
            _pos = 0;

            byte[] palette = (flags & 4) == 0 ? ReadPalette() : CreateDefaultPalette();
            Bounds(_pos, 8, _input.Length);
            _pos += 8;

            _indexed = new byte[checked(_stride * height)];
            BuildOffsetTable();

            Bounds(_pos, 2, _input.Length);
            _bits = (_input[_pos] | (_input[_pos + 1] << 8));
            _pos += 2;
            _bits = ((_bits >> 8) | (_bits << 8)) & 0xFFFF;
            _bitCount = 9;

            CreateHuffmanTrees();

            int dst = 0;
            _outPos = 0;
            int remaining = checked(_stride * height);
            while (remaining > 0)
            {
                if ((remaining & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                int token = GetToken();
                if (token < 0x100)
                {
                    _ring[dst++] = (byte)token;
                    if (dst >= _ring.Length)
                    {
                        CopyPixels(_ring.Length);
                        dst = 0;
                    }
                    remaining--;
                }
                else
                {
                    int count = (token & 0xFF) + 3;
                    int offIdx = GetOffset();
                    int src = dst - _offsetTable[offIdx];
                    if (src < 0) src += _ring.Length;
                    Require(src >= 0 && src < _ring.Length, "Invalid GPH ring offset.");
                    for (int i = 0; i < count; i++)
                    {
                        _ring[dst++] = _ring[src++];
                        if (src >= _ring.Length) src = 0;
                        if (dst >= _ring.Length)
                        {
                            CopyPixels(_ring.Length);
                            dst = 0;
                        }
                    }
                    remaining -= count;
                }
            }
            if (dst != 0) CopyPixels(dst);

            return Wave7Batch1Helper.Indexed4ToRgba(_indexed, palette, width, height, _stride);
        }

        private void BuildOffsetTable()
        {
            if (_stride <= 0x10)
            {
                for (int i = 0; i < 0x100; i++)
                    _offsetTable[i] = (ushort)(i + 1);
                return;
            }
            for (int i = 0; i < 0x100; i++)
            {
                int x = i >> 4;
                if ((i & 8) != 0)
                {
                    x = (x + 1) * _stride + (i & 0xF) - 0xF;
                }
                else
                {
                    x = x * _stride + (i & 0xF) + 1;
                }
                _offsetTable[i] = (ushort)x;
            }
        }

        private void CreateHuffmanTrees()
        {
            _nextToken = 0;
            int tokenRoot = CreateTokenNode(0);
            for (int i = 0; i < 0x100; i++)
                ProcessTokenNode(i, tokenRoot);

            _nextToken = 0;
            int offsetRoot = CreateOffsetNode(0);
            for (int i = 0; i < 0x100; i++)
                ProcessOffsetNode(i, offsetRoot);
        }

        private int CreateTokenNode(int depth)
        {
            Require(depth <= 64, "GPH token Huffman depth exceeded.");
            _bitCount--;
            if (_bitCount == 0)
            {
                _bitCount = 8;
                ReadNext();
            }
            int node;
            _bits <<= 1;
            if ((_bits & 0x10000) != 0)
            {
                node = _nextToken++;
                Require(node < 0x200, "GPH token Huffman table overflow.");
                int idx = node << 1;
                _nodeTable[idx] = (short)CreateTokenNode(depth + 1);
                _nodeTable[idx + 1] = (short)CreateTokenNode(depth + 1);
                return node + 0x200;
            }
            _bitCount--;
            if (_bitCount == 0)
            {
                _bitCount = 8;
                ReadNext();
            }
            node = (_bits >> 7) & 0x1FF;
            _bits <<= _bitCount;
            ReadNext();
            _bits <<= 9 - _bitCount;
            return node;
        }

        private void ProcessTokenNode(int idx, int b)
        {
            int x = idx;
            byte i = 0;
            do
            {
                i++;
                b = (b << 1) | ((x >> 7) & 1);
                b = _nodeTable[b & 0x3FF];
                if (b < 0x200) break;
                x <<= 1;
            }
            while (i < 8);
            _lengthTable[idx] = i;
            _tokenTable[idx] = (short)b;
        }

        private int CreateOffsetNode(int depth)
        {
            Require(depth <= 64, "GPH offset Huffman depth exceeded.");
            _bitCount--;
            if (_bitCount == 0)
            {
                _bitCount = 8;
                ReadNext();
            }
            int node;
            _bits <<= 1;
            if ((_bits & 0x10000) != 0)
            {
                node = _nextToken++;
                Require(node < 0x100, "GPH offset Huffman table overflow.");
                int idx = (node << 1) + 0x400;
                _nodeTable[idx] = (short)CreateOffsetNode(depth + 1);
                _nodeTable[idx + 1] = (short)CreateOffsetNode(depth + 1);
                return node + 0x100;
            }
            node = (_bits >> 8) & 0xFF;
            _bits <<= _bitCount - 1;
            ReadNext();
            _bits <<= 9 - _bitCount;
            return node;
        }

        private void ProcessOffsetNode(int idx, int b)
        {
            int x = idx;
            byte i = 0;
            do
            {
                i++;
                b = ((b << 1) | ((x >> 7) & 1)) & 0x1FF;
                b = _nodeTable[b + 0x400];
                if (b < 0x100) break;
                x <<= 1;
            }
            while (i < 8);
            _lengthTable[idx + 0x100] = i;
            _tokenTable[idx + 0x100] = (short)b;
        }

        private int GetToken()
        {
            int token = (_bits >> 8) & 0xFF;
            int length = _lengthTable[token];
            token = _tokenTable[token];
            if (length >= _bitCount)
            {
                _bitCount--;
                _bits <<= _bitCount;
                length -= _bitCount;
                _bitCount = 9;
                ReadNext();
            }
            _bits <<= length;
            _bitCount -= length;
            while (token >= 0x200)
            {
                _bitCount--;
                if (_bitCount == 0)
                {
                    _bitCount = 8;
                    ReadNext();
                }
                token = ((token << 1) | ((_bits >> 15) & 1)) & 0x3FF;
                _bits <<= 1;
                token = _nodeTable[token];
            }
            return token;
        }

        private int GetOffset()
        {
            int token = (_bits >> 8) & 0xFF;
            int length = _lengthTable[token + 0x100];
            token = _tokenTable[token + 0x100];
            if (length >= _bitCount)
            {
                _bitCount--;
                _bits <<= _bitCount;
                length -= _bitCount;
                _bitCount = 9;
                ReadNext();
            }
            _bits <<= length;
            _bitCount -= length;
            while (token >= 0x100)
            {
                _bitCount--;
                if (_bitCount == 0)
                {
                    _bitCount = 8;
                    ReadNext();
                }
                token = ((token << 1) | ((_bits >> 15) & 1)) & 0x1FF;
                _bits <<= 1;
                token = _nodeTable[token + 0x400];
            }
            return token;
        }

        private void ReadNext()
        {
            _bits &= 0xFF00;
            if (_pos < _input.Length)
                _bits |= _input[_pos++];
        }

        private void CopyPixels(int count)
        {
            int toCopy = Math.Min(count, _indexed.Length - _outPos);
            for (int src = 0; src < toCopy; src++)
            {
                byte b = _ring[src];
                int p = (b & 0x80) | ((b & 0x20) << 1) | ((b & 0x08) << 2) | ((b & 0x02) << 3);
                p |= (b & 0x01) | ((b & 0x04) >> 1) | ((b & 0x10) >> 2) | ((b & 0x40) >> 3);
                _indexed[_outPos++] = (byte)p;
            }
        }

        private byte[] ReadPalette()
        {
            Bounds(_pos, 0x20, _input.Length);
            byte[] palette = new byte[16 * 3];
            for (int i = 0; i < 16; i++)
            {
                int b0 = _input[_pos++];
                int b1 = _input[_pos++];
                int r = (b0 >> 2) & 0x3C;
                int b = (b0 << 2) & 0x3C;
                int g = (b1 << 2) & 0x3C;
                palette[i * 3] = (byte)(r * 0xFF / 0x3C);
                palette[i * 3 + 1] = (byte)(g * 0xFF / 0x3C);
                palette[i * 3 + 2] = (byte)(b * 0xFF / 0x3C);
            }
            return palette;
        }

        private static byte[] CreateDefaultPalette() =>
        [
            0x00, 0x00, 0x00, 0x00, 0x00, 0xAA, 0x00, 0xAA, 0x00, 0x00, 0xAA, 0xAA,
            0xAA, 0x00, 0x00, 0xAA, 0x00, 0xAA, 0xAA, 0xAA, 0x00, 0xAA, 0xAA, 0xAA,
            0x88, 0x88, 0x88, 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00, 0xFF, 0xFF,
            0xFF, 0x00, 0x00, 0xFF, 0x00, 0xFF, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0xFF,
        ];
    }
}
