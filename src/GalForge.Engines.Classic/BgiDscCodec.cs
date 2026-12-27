namespace GalForge.Engines.Classic;

/// <summary>
/// Decoder for the BGI/Ethornell "DSC FORMAT 1.00" compressed script container.
/// The container XOR-obfuscates a 512-entry canonical Huffman depth table with an
/// LCG key stream and stores the compressed token stream MSB-first after the table.
/// Algorithm cross-checked against GARbro's MIT-licensed DscDecoder and
/// bgi_toolkit's DSC reader; ported here as original C#.
/// </summary>
public static class BgiDscCodec
{
    public const int HeaderSize = 0x20;
    public const int HuffmanTableSize = 512;
    public const int BitStreamOffset = HeaderSize + HuffmanTableSize;
    public const int MaxOutputBytes = 64 * 1024 * 1024;
    private const int MaxHuffmanDepth = 32;

    private static ReadOnlySpan<byte> Magic => "DSC FORMAT 1.00\0"u8;

    public static bool IsDsc(ReadOnlySpan<byte> data) =>
        data.Length >= 16 && data.StartsWith(Magic);

    public static bool TryDecode(ReadOnlySpan<byte> data, long maxOutputBytes, out byte[] output, out string? error)
    {
        try
        {
            output = Decode(data, maxOutputBytes);
            error = null;
            return true;
        }
        catch (Exception ex) when (Binary.BadInput(ex))
        {
            output = [];
            error = ex.Message;
            return false;
        }
    }

    public static byte[] Decode(ReadOnlySpan<byte> data, long maxOutputBytes = MaxOutputBytes)
    {
        if (!IsDsc(data))
            throw new InvalidDataException("Not a BGI DSC FORMAT 1.00 stream.");
        if (data.Length < BitStreamOffset)
            throw new InvalidDataException("Truncated DSC header.");
        if (maxOutputBytes < 1) maxOutputBytes = 1;

        uint magic = (uint)BinaryPrimitives.ReadUInt16LittleEndian(data) << 16;
        uint key = BinaryPrimitives.ReadUInt32LittleEndian(data[0x10..]);
        uint outputSize = BinaryPrimitives.ReadUInt32LittleEndian(data[0x14..]);
        uint tokenCount = BinaryPrimitives.ReadUInt32LittleEndian(data[0x18..]);
        if (outputSize > maxOutputBytes)
            throw new InvalidDataException($"DSC output size {outputSize} exceeds the {maxOutputBytes} byte limit.");
        if (tokenCount > outputSize * 2L + 64)
            throw new InvalidDataException("DSC token count is inconsistent with the declared output size.");

        var leaves = new List<(int Depth, int Symbol)>(HuffmanTableSize);
        for (int symbol = 0; symbol < HuffmanTableSize; symbol++)
        {
            byte depth = (byte)(data[HeaderSize + symbol] - NextKey(ref key, magic));
            if (depth > MaxHuffmanDepth)
                throw new InvalidDataException("Invalid DSC Huffman depth.");
            if (depth != 0) leaves.Add((depth, symbol));
        }
        if (leaves.Count == 0)
            throw new InvalidDataException("Empty DSC Huffman table.");
        leaves.Sort(static (left, right) =>
        {
            int byDepth = left.Depth.CompareTo(right.Depth);
            return byDepth != 0 ? byDepth : left.Symbol.CompareTo(right.Symbol);
        });

        var table = new Dictionary<long, int>(leaves.Count);
        long code = 0;
        int previousDepth = 0;
        foreach (var (depth, symbol) in leaves)
        {
            code <<= depth - previousDepth;
            long entry = ((long)depth << 32) + (code & 0xffffffffL);
            if (!table.TryAdd(entry, symbol))
                throw new InvalidDataException("Ambiguous DSC Huffman table.");
            code++;
            previousDepth = depth;
        }

        var bits = new MsbBitReader(data[BitStreamOffset..]);
        var output = new byte[outputSize];
        int written = 0;
        for (uint token = 0; token < tokenCount; token++)
        {
            int symbol = -1;
            long current = 0;
            for (int depth = 1; depth <= MaxHuffmanDepth; depth++)
            {
                current = (current << 1) + bits.ReadBit();
                if (table.TryGetValue(((long)depth << 32) | current, out symbol))
                    break;
            }
            if (symbol < 0)
                throw new InvalidDataException("Invalid DSC Huffman code.");
            if (symbol < 256)
            {
                if (written >= output.Length)
                    throw new InvalidDataException("DSC output exceeds declared size.");
                output[written++] = (byte)symbol;
            }
            else
            {
                int distance = bits.ReadBits(12) + 2;
                int count = (symbol & 0xff) + 2;
                if (distance > written || written + count > output.Length)
                    throw new InvalidDataException("Invalid DSC back reference.");
                for (int i = 0; i < count; i++)
                {
                    output[written] = output[written - distance];
                    written++;
                }
            }
        }
        if (written != output.Length)
            throw new InvalidDataException($"DSC output length {written} does not match header ({output.Length}).");
        return output;
    }

    private static byte NextKey(ref uint key, uint magic)
    {
        unchecked
        {
            uint low = 20021 * (key & 0xffff);
            uint high = magic | (key >> 16);
            high = high * 20021 + key * 346;
            high = (high + (low >> 16)) & 0xffff;
            key = (high << 16) + (low & 0xffff) + 1;
            return (byte)high;
        }
    }

    private ref struct MsbBitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private long _bitPosition;

        public int ReadBit()
        {
            if (_bitPosition >= (long)_data.Length * 8)
                throw new EndOfStreamException("DSC bit stream ended early.");
            int value = (_data[(int)(_bitPosition >> 3)] >> (7 - (int)(_bitPosition & 7))) & 1;
            _bitPosition++;
            return value;
        }

        public int ReadBits(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++) value = (value << 1) | ReadBit();
            return value;
        }
    }
}
