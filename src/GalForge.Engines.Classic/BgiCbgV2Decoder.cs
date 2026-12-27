using System.Buffers.Binary;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for BGI/Ethornell CompressedBG version 2 (8x8 DCT).
/// Returns packed BGR/BGRA/gray bytes so the caller can use the same channel
/// conversion path as uncompressed and version 1 BGI images.
/// </summary>
internal static class BgiCbgV2Decoder
{
    private const int HeaderSize = 0x30;
    private const int MinEncryptedLength = 0x80;

    private static readonly byte[] FillOrder =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];

    private static readonly float[] DctScale =
    [
        1.00000000f, 1.38703990f, 1.30656302f, 1.17587554f, 1.00000000f, 0.78569496f, 0.54119611f, 0.27589938f,
        1.38703990f, 1.92387950f, 1.81225491f, 1.63098633f, 1.38703990f, 1.08979023f, 0.75066054f, 0.38268343f,
        1.30656302f, 1.81225491f, 1.70710683f, 1.53635550f, 1.30656302f, 1.02655995f, 0.70710677f, 0.36047992f,
        1.17587554f, 1.63098633f, 1.53635550f, 1.38268340f, 1.17587554f, 0.92387950f, 0.63637930f, 0.32442334f,
        1.00000000f, 1.38703990f, 1.30656302f, 1.17587554f, 1.00000000f, 0.78569496f, 0.54119611f, 0.27589938f,
        0.78569496f, 1.08979023f, 1.02655995f, 0.92387950f, 0.78569496f, 0.61731654f, 0.42521504f, 0.21677275f,
        0.54119611f, 0.75066054f, 0.70710677f, 0.63637930f, 0.54119611f, 0.42521504f, 0.29289323f, 0.14931567f,
        0.27589938f, 0.38268343f, 0.36047992f, 0.32442334f, 0.27589938f, 0.21677275f, 0.14931567f, 0.07612047f
    ];

    public static byte[] Decode(IBinarySource source, OperationContext context, int width, int height, int channels)
    {
        if (channels is not (1 or 3 or 4)) throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported CompressedBG v2 pixel depth.");

        uint initialState = source.ReadUInt32LE(36);
        int encryptedLength = (int)Math.Min(source.ReadUInt32LE(40), int.MaxValue);
        if (encryptedLength < MinEncryptedLength || HeaderSize + (long)encryptedLength > source.Length)
            throw new InvalidDataException("CompressedBG v2 encrypted header is truncated.");

        byte[] encrypted = Bytes(source, HeaderSize, encryptedLength, context.Limits.MaxMemoryCacheBytes);
        uint state = initialState;
        byte sum = 0;
        byte xor = 0;
        for (int i = 0; i < encrypted.Length; i++)
        {
            uint product = state * 0x015a4e35u;
            state = product + 1;
            encrypted[i] -= (byte)(product >> 16);
            sum += encrypted[i];
            xor ^= encrypted[i];
        }
        if (sum != source.ReadUInt8(44) || xor != source.ReadUInt8(45))
            throw new InvalidDataException("CompressedBG v2 header failed checksum validation.");

        int paddedWidth = (width + 7) & ~7;
        int paddedHeight = (height + 7) & ~7;
        long paddedBytes = checked((long)paddedWidth * paddedHeight * 4);
        long paddingAllowance = checked((long)(paddedWidth + paddedHeight) * 32);
        if (paddedBytes > context.Limits.MaxMemoryCacheBytes ||
            paddedBytes > context.Limits.MaxDecodedImageBytes + paddingAllowance)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "CompressedBG v2 padded image exceeds memory limit.");
        if (paddedBytes > int.MaxValue) throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "CompressedBG v2 image is too large.");

        long streamStartLong = HeaderSize + (long)encryptedLength;
        int streamStart = (int)streamStartLong;
        int cursor = streamStart;
        var tree1 = HuffmanTree.Read(source, ref cursor, 0x10, context, bigEndianBits: true);
        var tree2 = HuffmanTree.Read(source, ref cursor, 0xB0, context, bigEndianBits: true);

        int yBlocks = paddedHeight / 8;
        // The optional entry after the row-block offsets points at the alpha plane
        // and is present only for 32-bit BGRA images.
        int offsetCount = yBlocks + (channels == 4 ? 1 : 0);
        long offsetsBytes = checked((long)offsetCount * 4);
        if (cursor + offsetsBytes > source.Length)
            throw new InvalidDataException("CompressedBG v2 block offset table is truncated.");

        int offsetsBase = cursor;
        int dataStart = checked(cursor + (int)offsetsBytes);
        int relativeBase = dataStart - streamStart;
        var offsets = new int[offsetCount];
        for (int i = 0; i < offsetCount; i++)
        {
            int rawOffset = source.ReadInt32LE(offsetsBase + (long)i * 4);
            long relative = (long)rawOffset - relativeBase;
            if (relative is < int.MinValue or > int.MaxValue)
                throw new InvalidDataException("CompressedBG v2 block offset is out of range.");
            offsets[i] = (int)relative;
        }

        byte[] input = Bytes(source, dataStart, source.Length - dataStart, context.Limits.MaxMemoryCacheBytes);
        byte[] packedOutput = new byte[(int)paddedBytes];
        int padSkip = ((paddedWidth >> 3) + 7) >> 3;
        bool hasAlpha = false;

        for (int rowBlock = 0; rowBlock < yBlocks; rowBlock++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int blockOffset = checked(offsets[rowBlock] + padSkip);
            int nextOffset = rowBlock + 1 == yBlocks ? input.Length : offsets[rowBlock + 1];
            if (blockOffset < 0 || nextOffset < blockOffset || nextOffset > input.Length)
                throw new InvalidDataException("CompressedBG v2 row block range is invalid.");

            UnpackBlock(
                input,
                blockOffset,
                nextOffset - blockOffset,
                rowBlock * paddedWidth * 32,
                paddedWidth,
                channels,
                packedOutput,
                tree1,
                tree2,
                encrypted);
        }

        if (channels == 4)
        {
            hasAlpha = TryUnpackAlpha(input, offsets[yBlocks], paddedWidth, packedOutput);
        }

        byte[] raw = new byte[checked(width * height * channels)];
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int row = y * paddedWidth * 4;
            for (int x = 0; x < width; x++)
            {
                int p = row + x * 4;
                if (channels == 1)
                {
                    raw[dst++] = packedOutput[p];
                }
                else
                {
                    raw[dst++] = packedOutput[p];
                    raw[dst++] = packedOutput[p + 1];
                    raw[dst++] = packedOutput[p + 2];
                    if (channels == 4) raw[dst++] = hasAlpha ? packedOutput[p + 3] : (byte)255;
                }
            }
        }
        return raw;
    }

    private static void UnpackBlock(
        byte[] input,
        int offset,
        int length,
        int destinationRowOffset,
        int paddedWidth,
        int channels,
        byte[] output,
        HuffmanTree tree1,
        HuffmanTree tree2,
        byte[] dctScales)
    {
        int end = checked(offset + length);
        int cursor = offset;
        int blockSize = ReadInteger(input, ref cursor, end);
        if (blockSize <= 0) throw new InvalidDataException("CompressedBG v2 block has no coefficients.");

        int blockCount = paddedWidth / 8;
        int expectedCoefficients = checked(blockCount * (channels == 1 ? 1 : 3) * 64);
        if (blockSize < expectedCoefficients ||
            blockSize > expectedCoefficients + 4096 ||
            blockSize > 64 * 1024 * 1024)
            throw new InvalidDataException("CompressedBG v2 block coefficient count does not match dimensions.");

        var coefficients = new short[blockSize];
        var bits = new MsbBitReader(input, cursor, end);
        int accumulator = 0;
        for (int i = 0; i < blockSize && bits.Position < end; i += 64)
        {
            int count = tree1.Decode(bits);
            if (count != 0)
            {
                int value = bits.GetBits(count);
                if (value < 0) throw new EndOfStreamException("CompressedBG v2 DC bitstream is truncated.");
                if ((value >> (count - 1)) == 0)
                    value = ((-1 << count) | value) + 1;
                accumulator += value;
            }
            coefficients[i] = (short)accumulator;
        }

        int remainingBits = bits.CachedBits & 7;
        if (remainingBits != 0 && bits.GetBits(remainingBits) < 0)
            throw new EndOfStreamException("CompressedBG v2 alignment bits are truncated.");

        for (int i = 0; i < blockSize && bits.Position < end; i += 64)
        {
            int index = 1;
            while (index < 64 && bits.Position < end)
            {
                int code = tree2.Decode(bits);
                if (code == 0) break;
                if (code == 0x0F)
                {
                    index += 0x10;
                    continue;
                }

                index += code & 0x0F;
                if (index >= FillOrder.Length) break;
                code >>= 4;
                int value = bits.GetBits(code);
                if (value < 0) throw new EndOfStreamException("CompressedBG v2 AC bitstream is truncated.");
                if (code != 0 && (value >> (code - 1)) == 0)
                    value = ((-1 << code) | value) + 1;
                coefficients[i + FillOrder[index]] = (short)value;
                index++;
            }
        }

        if (channels == 1)
            DecodeGrayscale(coefficients, destinationRowOffset, paddedWidth, output, dctScales);
        else
            DecodeColor(coefficients, destinationRowOffset, paddedWidth, output, dctScales);
    }

    private static void DecodeColor(
        short[] coefficients,
        int rowOffset,
        int paddedWidth,
        byte[] output,
        byte[] dctScales)
    {
        int blockCount = paddedWidth / 8;
        int channelStride = blockCount * 64;
        var luma = new short[64];
        var blue = new short[64];
        var red = new short[64];
        int destination = rowOffset;

        for (int block = 0; block < blockCount; block++)
        {
            DecodeDct(coefficients, block * 64, luma, dctScales, chroma: false);
            DecodeDct(coefficients, channelStride + block * 64, blue, dctScales, chroma: true);
            DecodeDct(coefficients, channelStride * 2 + block * 64, red, dctScales, chroma: true);

            for (int j = 0; j < 64; j++)
            {
                float y = luma[j];
                float cb = blue[j];
                float cr = red[j];
                float b = y + 1.772f * cb - 226.316f;
                float g = y - 0.34414f * cb - 0.71414f * cr + 135.95984f;
                float r = y + 1.402f * cr - 178.956f;
                int p = destination + (j >> 3) * paddedWidth * 4 + (j & 7) * 4;
                output[p] = ToByte(b);
                output[p + 1] = ToByte(g);
                output[p + 2] = ToByte(r);
            }
            destination += 32;
        }
    }

    private static void DecodeGrayscale(
        short[] coefficients,
        int rowOffset,
        int paddedWidth,
        byte[] output,
        byte[] dctScales)
    {
        int blockCount = paddedWidth / 8;
        var gray = new short[64];
        int destination = rowOffset;
        for (int block = 0; block < blockCount; block++)
        {
            DecodeDct(coefficients, block * 64, gray, dctScales, chroma: false);
            for (int j = 0; j < 64; j++)
            {
                int p = destination + (j >> 3) * paddedWidth * 4 + (j & 7) * 4;
                byte value = (byte)Math.Clamp((int)gray[j], 0, 255);
                output[p] = value;
                output[p + 1] = value;
                output[p + 2] = value;
            }
            destination += 32;
        }
    }

    private static void DecodeDct(
        short[] coefficients,
        int source,
        short[] destination,
        byte[] dctData,
        bool chroma)
    {
        int scaleBase = chroma ? 64 : 0;
        Span<float> temp = stackalloc float[64];
        for (int column = 0; column < 8; column++)
        {
            float c0 = coefficients[source + column] * DctScale[column] * dctData[scaleBase + column];
            if (coefficients[source + 8 + column] == 0 &&
                coefficients[source + 16 + column] == 0 &&
                coefficients[source + 24 + column] == 0 &&
                coefficients[source + 32 + column] == 0 &&
                coefficients[source + 40 + column] == 0 &&
                coefficients[source + 48 + column] == 0 &&
                coefficients[source + 56 + column] == 0)
            {
                for (int row = 0; row < 8; row++) temp[row * 8 + column] = c0;
                continue;
            }

            float c1 = coefficients[source + 8 + column] * DctScale[8 + column] * dctData[scaleBase + 8 + column];
            float c2 = coefficients[source + 16 + column] * DctScale[16 + column] * dctData[scaleBase + 16 + column];
            float c3 = coefficients[source + 24 + column] * DctScale[24 + column] * dctData[scaleBase + 24 + column];
            float c4 = coefficients[source + 32 + column] * DctScale[32 + column] * dctData[scaleBase + 32 + column];
            float c5 = coefficients[source + 40 + column] * DctScale[40 + column] * dctData[scaleBase + 40 + column];
            float c6 = coefficients[source + 48 + column] * DctScale[48 + column] * dctData[scaleBase + 48 + column];
            float c7 = coefficients[source + 56 + column] * DctScale[56 + column] * dctData[scaleBase + 56 + column];

            float e0 = c0 + c4;
            float e1 = c0 - c4;
            float e2 = c2 + c6;
            float e3 = (c2 - c6) * 1.414213562f - e2;
            float t0 = e0 + e2;
            float t6 = e0 - e2;
            float t2 = e1 + e3;
            float t4 = e1 - e3;

            float o0 = c1 + c7;
            float o1 = c1 - c7;
            float o2 = c5 + c3;
            float o3 = c5 - c3;
            float p0 = o0 + o2;
            float p1 = (o0 - o2) * 1.414213562f;
            float p2 = (o3 + o1) * 1.847759065f;
            float p3 = 1.082392200f * o1 - p2;
            float p4 = -2.613125930f * o3 + p2;
            float q0 = p4 - p0;
            float q1 = p1 - q0;
            float q2 = p3 + q1;

            temp[column] = t0 + p0;
            temp[8 + column] = t2 + q0;
            temp[16 + column] = t4 + q1;
            temp[24 + column] = t6 - q2;
            temp[32 + column] = t6 + q2;
            temp[40 + column] = t4 - q1;
            temp[48 + column] = t2 - q0;
            temp[56 + column] = t0 - p0;
        }

        for (int row = 0; row < 8; row++)
        {
            int r = row * 8;
            float c0 = temp[r];
            float c1 = temp[r + 1];
            float c2 = temp[r + 2];
            float c3 = temp[r + 3];
            float c4 = temp[r + 4];
            float c5 = temp[r + 5];
            float c6 = temp[r + 6];
            float c7 = temp[r + 7];

            float e0 = c0 + c4;
            float e1 = c0 - c4;
            float e2 = c2 + c6;
            float e3 = (c2 - c6) * 1.414213562f - e2;
            float t0 = e0 + e2;
            float t6 = e0 - e2;
            float t2 = e1 + e3;
            float t4 = e1 - e3;

            float o0 = c1 + c7;
            float o1 = c1 - c7;
            float o2 = c5 + c3;
            float o3 = c5 - c3;
            float p0 = o0 + o2;
            float p1 = (o0 - o2) * 1.414213562f;
            float p2 = (o3 + o1) * 1.847759065f;
            float p3 = 1.082392200f * o1 - p2;
            float p4 = -2.613125930f * o3 + p2;
            float q0 = p4 - p0;
            float q1 = p1 - q0;
            float q2 = p3 + q1;

            destination[r] = ToLevel(t0 + p0);
            destination[r + 1] = ToLevel(t2 + q0);
            destination[r + 2] = ToLevel(t4 + q1);
            destination[r + 3] = ToLevel(t6 - q2);
            destination[r + 4] = ToLevel(t6 + q2);
            destination[r + 5] = ToLevel(t4 - q1);
            destination[r + 6] = ToLevel(t2 - q0);
            destination[r + 7] = ToLevel(t0 - p0);
        }
    }

    private static bool TryUnpackAlpha(byte[] input, int offset, int paddedWidth, byte[] output)
    {
        if (offset < 0 || offset + 4 > input.Length) return false;
        if (BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(offset, 4)) != 1) return false;

        int cursor = offset + 4;
        int destination = 3;
        int control = 2;
        while (destination < output.Length)
        {
            control >>= 1;
            if (control == 1)
            {
                if (cursor >= input.Length) return false;
                control = input[cursor++] | 0x100;
            }

            if ((control & 1) != 0)
            {
                if (cursor + 2 > input.Length) return false;
                int value = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(cursor, 2));
                cursor += 2;
                int dx = value & 0x3F;
                if (dx > 0x1F) dx |= -0x40;
                int dy = (value >> 6) & 7;
                if (dy != 0) dy |= -8;
                int count = ((value >> 9) & 0x7F) + 3;
                long sourcePixel = (long)destination + ((long)dx + (long)dy * paddedWidth) * 4;
                long endPixel = (long)destination + (long)count * 4;
                if (sourcePixel < 0 || sourcePixel >= destination || endPixel > output.Length) return false;
                for (int i = 0; i < count; i++)
                {
                    output[destination] = output[(int)sourcePixel];
                    sourcePixel += 4;
                    destination += 4;
                }
            }
            else
            {
                if (cursor >= input.Length) return false;
                output[destination] = input[cursor++];
                destination += 4;
            }
        }
        return true;
    }

    private static short ToLevel(float value)
    {
        int level = 0x80 + (((int)value) >> 3);
        if (level <= 0) return 0;
        if (level <= 0xFF) return (short)level;
        if (level < 0x180) return 0xFF;
        return 0;
    }

    private static byte ToByte(float value) => value >= 255f ? (byte)255 : value <= 0f ? (byte)0 : (byte)value;

    private static int ReadInteger(byte[] data, ref int cursor, int end)
    {
        int value = 0;
        int shift = 0;
        while (shift <= 28)
        {
            if (cursor >= end) return -1;
            int b = data[cursor++];
            value |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
            shift += 7;
        }
        return -1;
    }

    private static byte[] Bytes(IBinarySource source, long offset, long count, long max)
    {
        if (count < 0 || count > max || count > int.MaxValue)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "CompressedBG v2 section exceeds memory limit.");
        return source.ReadBytesAt(offset, (int)count, (int)Math.Min(max, int.MaxValue));
    }

    private sealed class MsbBitReader(byte[] data, int start, int end)
    {
        private uint _bits;
        private int _cached;
        public int Position { get; private set; } = start;
        public int CachedBits => _cached;

        public int GetBits(int count)
        {
            if (count < 0 || count > 24) throw new InvalidDataException("Invalid CompressedBG v2 bit count.");
            while (_cached < count)
            {
                if (Position >= end) return -1;
                _bits = (_bits << 8) | data[Position++];
                _cached += 8;
            }
            if (count == 0) return 0;
            _cached -= count;
            return (int)((_bits >> _cached) & ((1u << count) - 1));
        }
    }

    private sealed class HuffmanTree
    {
        private readonly int[] _left;
        private readonly int[] _right;
        private readonly int _root;

        private HuffmanTree(int[] left, int[] right, int root)
        {
            _left = left;
            _right = right;
            _root = root;
        }

        public static HuffmanTree Read(
            IBinarySource source,
            ref int cursor,
            int leafCount,
            OperationContext context,
            bool bigEndianBits)
        {
            _ = bigEndianBits;
            var weights = new uint[leafCount];
            long total = 0;
            for (int i = 0; i < leafCount; i++)
            {
                long value = ReadVariable(source, ref cursor, context);
                if (value < 0 || value > uint.MaxValue)
                    throw new InvalidDataException("CompressedBG v2 Huffman weight is invalid.");
                weights[i] = (uint)value;
                total += value;
            }
            if (total == 0 || total > uint.MaxValue)
                throw new InvalidDataException("CompressedBG v2 Huffman table is empty.");

            int capacity = leafCount * 2;
            var nodeWeights = new uint[capacity];
            var left = new int[capacity];
            var right = new int[capacity];
            var valid = new bool[capacity];
            for (int i = 0; i < leafCount; i++)
            {
                nodeWeights[i] = weights[i];
                left[i] = right[i] = -1;
                valid[i] = weights[i] != 0;
            }

            int count = leafCount;
            while (true)
            {
                int first = -1;
                int second = -1;
                uint combined = 0;
                for (int slot = 0; slot < 2; slot++)
                {
                    int selected = -1;
                    uint minimum = uint.MaxValue;
                    int n = 0;
                    for (; n < count; n++)
                    {
                        if (valid[n])
                        {
                            minimum = nodeWeights[n];
                            selected = n++;
                            break;
                        }
                    }
                    n = Math.Max(n, slot + 1);
                    for (; n < count; n++)
                    {
                        if (valid[n] && nodeWeights[n] < minimum)
                        {
                            minimum = nodeWeights[n];
                            selected = n;
                        }
                    }
                    if (selected < 0) continue;
                    valid[selected] = false;
                    combined += nodeWeights[selected];
                    if (slot == 0) first = selected;
                    else second = selected;
                }

                if (count >= capacity) throw new InvalidDataException("CompressedBG v2 Huffman tree overflows.");
                nodeWeights[count] = combined;
                left[count] = first;
                right[count] = second;
                valid[count] = true;
                int root = count++;
                if (combined >= total)
                    return new HuffmanTree(left, right, root);
            }
        }

        public int Decode(MsbBitReader bits)
        {
            int node = _root;
            while (_left[node] >= 0)
            {
                int bit = bits.GetBits(1);
                if (bit < 0) throw new EndOfStreamException("CompressedBG v2 Huffman bitstream is truncated.");
                node = bit == 0 ? _left[node] : _right[node];
                if (node < 0) throw new InvalidDataException("CompressedBG v2 Huffman code is invalid.");
            }
            return node;
        }

        private static long ReadVariable(IBinarySource source, ref int cursor, OperationContext context)
        {
            long value = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (cursor >= source.Length) throw new InvalidDataException("CompressedBG v2 weight table is truncated.");
                int b = source.ReadUInt8(cursor++);
                value |= (long)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
            }
            return -1;
        }
    }
}
