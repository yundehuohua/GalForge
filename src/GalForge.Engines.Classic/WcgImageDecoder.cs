namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Liar-soft WCG images (32bpp BGRA split into two 16-bit channel streams,
/// each stored as palette-indexed MSB-first bitstreams). Outputs straight-alpha RGBA8888.
/// </summary>
public sealed class WcgImageDecoder()
    : ClassicImage("image.liar.wcg", "Liar-soft WCG Image", "Liar-soft", ".wcg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WG"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 30 || !Magic(s, "WG"u8) || limits.MaxProbeBytes < 30) return false;
        ushort flags = s.ReadUInt16LE(2);
        if ((flags & 0x0f) != 1 || s.ReadUInt8(4) != 0x20 || s.ReadUInt8(5) != 0) return false;
        uint width = s.ReadUInt32LE(8), height = s.ReadUInt32LE(12);
        if (width == 0 || height == 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            return false;
        if (checked((ulong)width * height * 4) > (ulong)limits.MaxDecodedImageBytes) return false;
        if (s.ReadUInt32LE(16) != width * height * 2) return false;
        long dataSize = s.ReadUInt32LE(20);
        int indexCount = s.ReadUInt16LE(24);
        long dataPos = 28L + indexCount * 2L;
        return indexCount > 0 && dataPos + dataSize <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        uint width = s.ReadUInt32LE(8), height = s.ReadUInt32LE(12);
        int rgbaSize = Pixels((int)width, (int)height, c.Limits);
        byte[] src = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);

        byte[] bgra = new byte[rgbaSize];
        long pos = 16;
        pos = UnpackStream(src, pos, bgra, channelOffset: 2, (int)(width * height), c);
        UnpackStream(src, pos, bgra, channelOffset: 0, (int)(width * height), c);

        for (int i = 3; i < bgra.Length; i += 4) bgra[i] = (byte)~bgra[i];
        for (int i = 0; i < bgra.Length; i += 4) (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage((int)width, (int)height, bgra)]));
    }

    private static long UnpackStream(byte[] src, long pos, byte[] output, int channelOffset, int pixelCount,
        OperationContext c)
    {
        Require(pos + 12 <= src.Length, "WCG stream header out of range.");
        uint unpackedSize = U32(src, (int)pos);
        uint dataSize = U32(src, (int)(pos + 4));
        int indexCount = U16(src, (int)(pos + 8));
        Require(unpackedSize == (uint)pixelCount * 2, "Invalid WCG stream unpacked size.");
        Require(indexCount > 0, "Invalid WCG palette size.");
        long palettePos = pos + 12;
        long dataPos = palettePos + indexCount * 2L;
        long endPos = dataPos + dataSize;
        Require(dataPos <= src.Length && endPos <= src.Length, "WCG stream data out of range.");

        var palette = new ushort[indexCount];
        for (int i = 0; i < indexCount; i++) palette[i] = (ushort)U16(src, (int)(palettePos + i * 2L));

        var bits = new MsbBitReader(src, dataPos, (int)dataSize);
        bool smallIndex = indexCount < 0x1002;
        int indexBitLength = smallIndex ? 3 : 4;
        int indexLengthLimit = smallIndex ? 6 : 14;

        int remaining = pixelCount;
        int edi = channelOffset;
        int iterations = 0;
        while (remaining > 0)
        {
            if ((++iterations & 0xFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int count = 1;
            int indexLength = bits.GetBits(indexBitLength);
            if (indexLength == 0)
            {
                count = bits.GetBits(4) + 2;
                indexLength = bits.GetBits(indexBitLength);
            }
            Require(indexLength != 0, "Invalid WCG palette index length.");

            int index = GetIndex(ref bits, indexLength, indexLengthLimit);
            Require(index < indexCount, "WCG palette index out of range.");
            Require(count <= remaining, "WCG run exceeds pixel count.");
            remaining -= count;

            ushort word = palette[index];
            byte hi = (byte)(word >> 8), lo = (byte)word;
            for (int i = 0; i < count; i++)
            {
                output[edi] = lo;
                output[edi + 1] = hi;
                edi += 4;
            }
        }
        return endPos;
    }

    private static int GetIndex(ref MsbBitReader bits, int length, int limit)
    {
        if (--length == 0) return bits.GetNextBit();
        if (length < limit) return (1 << length) | bits.GetBits(length);
        while (bits.GetNextBit() != 0)
        {
            Require(length < 0x10, "Invalid WCG index count.");
            length++;
        }
        return (1 << length) | bits.GetBits(length);
    }

    private ref struct MsbBitReader(byte[] data, long start, int length)
    {
        private readonly byte[] _data = data;
        private readonly int _end = (int)(start + length);
        private int _bytePos = (int)start;
        private int _bitPos = 8;

        public int GetNextBit() => GetBits(1);

        public int GetBits(int count)
        {
            if (count == 0) return 0;
            Require(count is > 0 and <= 24, "Invalid WCG bit count.");
            int value = 0;
            for (int i = 0; i < count; i++)
            {
                if (_bitPos == 8)
                {
                    Require(_bytePos < _end, "Unexpected end of WCG bitstream.");
                    _bytePos++;
                    _bitPos = 0;
                }
                byte b = _data[_bytePos - 1];
                value = (value << 1) | ((b >> (7 - _bitPos)) & 1);
                _bitPos++;
            }
            return value;
        }
    }
}
