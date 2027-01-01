using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Digests;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes Kirikiri TJS/ns0 and PackinOne TJS/4s0 value streams. The value
/// encoding is intentionally not interpreted here; decrypting and inflating
/// the stream is enough to recover embedded storage references.
/// </summary>
internal static class PbdDecoder
{
    private const int HeaderSize = 16;
    private const int Lz4DictionarySize = 64 * 1024;
    private const int MaxDecodedBytes = 32 * 1024 * 1024;
    private const int MaxIvBytes = 64 * 1024;

    private static readonly byte[] Ns0Magic = "TJS/ns0\0"u8.ToArray();
    private static readonly byte[] FourS0Magic = "TJS/4s0\0"u8.ToArray();

    public static bool IsPbd(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(Ns0Magic) || bytes.StartsWith(FourS0Magic);

    public static bool TryDecode(ReadOnlySpan<byte> bytes, out byte[] plain)
    {
        plain = [];
        try
        {
            if (bytes.Length < HeaderSize) return false;
            bool isFourS0 = bytes.StartsWith(FourS0Magic);
            if (!isFourS0 && !bytes.StartsWith(Ns0Magic)) return false;

            uint seed = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..12]);
            ushort crypt = BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..14]);
            int ivLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[14..16]);
            if (ivLength > MaxIvBytes || HeaderSize + ivLength > bytes.Length) return false;

            ReadOnlySpan<byte> iv = bytes.Slice(HeaderSize, ivLength);
            ReadOnlySpan<byte> payload = bytes[(HeaderSize + ivLength)..];
            if (!isFourS0)
            {
                if (crypt != 0 || ivLength != 0) return false;
                plain = payload.ToArray();
                return true;
            }

            if (crypt > 6) return false;
            byte[] framed = payload.ToArray();
            if (crypt != 0)
            {
                if (!TryDecrypt(framed, seed, crypt, iv)) return false;
            }
            return TryDecompressFrames(framed, out plain);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException
                                       or OverflowException or IndexOutOfRangeException)
        {
            plain = [];
            return false;
        }
    }

    public static bool TryReadLayerIds(
        ReadOnlySpan<byte> plain,
        out IReadOnlyList<int> layerIds)
    {
        layerIds = [];
        try
        {
            var reader = new ValueReader(plain);
            var ids = new List<int>();
            reader.ReadValue(ids, depth: 0);
            layerIds = ids.Distinct().Order().ToArray();
            return ids.Count > 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException
                                       or OverflowException or IndexOutOfRangeException)
        {
            layerIds = [];
            return false;
        }
    }

    public static bool TryReadJson(
        ReadOnlySpan<byte> plain,
        int maxNodes,
        out JsonNode? root)
    {
        root = null;
        try
        {
            var reader = new ValueReader(plain, Math.Clamp(maxNodes, 64, 1_000_000));
            root = reader.ReadNode(depth: 0);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException
                                       or OverflowException or IndexOutOfRangeException)
        {
            root = null;
            return false;
        }
    }

    private static bool TryDecrypt(byte[] data, uint seed, ushort crypt, ReadOnlySpan<byte> iv)
    {
        (int rounds, int expandedBlocks) = crypt switch
        {
            1 => (8, 0x10),
            2 => (12, 8),
            3 => (20, 4),
            4 => (8, 1),
            5 => (12, 1),
            6 => (20, 1),
            _ => (0, 0),
        };
        if (rounds == 0) return false;

        byte[] seedBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(seedBytes, seed);
        var digest = new Blake2sDigest(seedBytes, 32, null, null);
        byte[] ivBytes = iv.ToArray();
        digest.BlockUpdate(ivBytes, 0, ivBytes.Length);
        byte[] key = new byte[32];
        digest.DoFinal(key, 0);

        uint nonceLow = Xxh32(ivBytes, seed);
        uint nonceHigh = seed;
        uint fallback = nonceHigh ^ nonceLow;
        if (fallback == 0) fallback = seed;
        if (fallback == 0) fallback = uint.MaxValue;

        long offset = 0;
        ulong counter = 0;
        while (offset < data.Length)
        {
            byte[] baseBlock = ChaChaBlock(key, counter++, nonceLow, nonceHigh, rounds);
            byte[] stream = ExpandBlock(baseBlock, expandedBlocks, fallback);
            int take = (int)Math.Min(stream.Length, data.Length - offset);
            for (int index = 0; index < take; index++)
                data[offset + index] ^= stream[index];
            offset += take;
        }
        return true;
    }

    private static byte[] ChaChaBlock(
        ReadOnlySpan<byte> key,
        ulong counter,
        uint nonceLow,
        uint nonceHigh,
        int rounds)
    {
        Span<uint> state = stackalloc uint[16];
        state[0] = 0x61707865;
        state[1] = 0x3320646E;
        state[2] = 0x79622D32;
        state[3] = 0x6B206574;
        for (int index = 0; index < 8; index++)
            state[4 + index] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(index * 4, 4));
        state[12] = (uint)counter;
        state[13] = (uint)(counter >> 32);
        state[14] = nonceLow;
        state[15] = nonceHigh;

        Span<uint> original = stackalloc uint[16];
        state.CopyTo(original);
        for (int round = 0; round < rounds / 2; round++)
        {
            QuarterRound(state, 0, 4, 8, 12);
            QuarterRound(state, 1, 5, 9, 13);
            QuarterRound(state, 2, 6, 10, 14);
            QuarterRound(state, 3, 7, 11, 15);
            QuarterRound(state, 0, 5, 10, 15);
            QuarterRound(state, 1, 6, 11, 12);
            QuarterRound(state, 2, 7, 8, 13);
            QuarterRound(state, 3, 4, 9, 14);
        }
        byte[] output = new byte[64];
        for (int index = 0; index < 16; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                output.AsSpan(index * 4, 4),
                unchecked(state[index] + original[index]));
        }
        return output;
    }

    private static void QuarterRound(Span<uint> state, int a, int b, int c, int d)
    {
        state[a] = unchecked(state[a] + state[b]);
        state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 16);
        state[c] = unchecked(state[c] + state[d]);
        state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 12);
        state[a] = unchecked(state[a] + state[b]);
        state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 8);
        state[c] = unchecked(state[c] + state[d]);
        state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 7);
    }

    private static byte[] ExpandBlock(byte[] baseBlock, int blocks, uint fallback)
    {
        if (blocks <= 1) return baseBlock;
        uint[] words = new uint[blocks * 16];
        for (int index = 0; index < 16; index++)
            words[index] = BinaryPrimitives.ReadUInt32LittleEndian(baseBlock.AsSpan(index * 4, 4));
        int source = 0;
        for (int group = 0; group < blocks * 4 - 4; group++)
        {
            for (int lane = 0; lane < 4; lane++)
            {
                uint value = words[source++];
                value ^= value << 13;
                value ^= value >> 17;
                value ^= value << 5;
                if (value == 0) value = fallback;
                words[16 + group * 4 + lane] = value;
            }
        }
        byte[] output = new byte[words.Length * 4];
        for (int index = 0; index < words.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(index * 4, 4), words[index]);
        return output;
    }

    private static uint Xxh32(ReadOnlySpan<byte> data, uint seed)
    {
        const uint prime1 = 0x9E3779B1u;
        const uint prime2 = 0x85EBCA77u;
        const uint prime3 = 0xC2B2AE3Du;
        const uint prime4 = 0x27D4EB2Fu;
        const uint prime5 = 0x165667B1u;

        int offset = 0;
        uint hash;
        if (data.Length >= 16)
        {
            uint v1 = unchecked(seed + prime1 + prime2);
            uint v2 = unchecked(seed + prime2);
            uint v3 = seed;
            uint v4 = unchecked(seed - prime1);
            int limit = data.Length - 16;
            while (offset <= limit)
            {
                v1 = XxhRound(v1, BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]));
                offset += 4;
                v2 = XxhRound(v2, BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]));
                offset += 4;
                v3 = XxhRound(v3, BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]));
                offset += 4;
                v4 = XxhRound(v4, BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]));
                offset += 4;
            }
            hash = unchecked(
                BitOperations.RotateLeft(v1, 1) +
                BitOperations.RotateLeft(v2, 7) +
                BitOperations.RotateLeft(v3, 12) +
                BitOperations.RotateLeft(v4, 18));
        }
        else
        {
            hash = unchecked(seed + prime5);
        }

        hash = unchecked(hash + (uint)data.Length);
        while (offset + 4 <= data.Length)
        {
            hash = unchecked(hash + BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) * prime3);
            hash = unchecked(BitOperations.RotateLeft(hash, 17) * prime4);
            offset += 4;
        }
        while (offset < data.Length)
        {
            hash = unchecked(hash + data[offset++] * prime5);
            hash = unchecked(BitOperations.RotateLeft(hash, 11) * prime1);
        }
        hash ^= hash >> 15;
        hash = unchecked(hash * prime2);
        hash ^= hash >> 13;
        hash = unchecked(hash * prime3);
        hash ^= hash >> 16;
        return hash;
    }

    private static uint XxhRound(uint accumulator, uint input) =>
        unchecked(BitOperations.RotateLeft(accumulator + input * 0x85EBCA77u, 13) * 0x9E3779B1u);

    private static bool TryDecompressFrames(byte[] framed, out byte[] plain)
    {
        plain = [];
        var output = new List<byte>(Math.Min(framed.Length * 2, MaxDecodedBytes));
        int position = 0;
        while (position < framed.Length)
        {
            if (framed.Length - position < 2) return false;
            int size = BinaryPrimitives.ReadUInt16LittleEndian(framed.AsSpan(position, 2));
            position += 2;
            if (size == 0)
            {
                for (int index = position; index < framed.Length; index++)
                {
                    if (framed[index] != 0) return false;
                }
                plain = output.ToArray();
                return true;
            }
            if (position + size > framed.Length) return false;
            if (!TryDecompressBlock(framed, position, size, output)) return false;
            position += size;
        }
        plain = output.ToArray();
        return true;
    }

    private static bool TryDecompressBlock(
        byte[] input,
        int offset,
        int length,
        List<byte> output)
    {
        int position = offset;
        int end = offset + length;
        int blockStart = output.Count;
        while (position < end)
        {
            int token = input[position++];
            int literals = token >> 4;
            if (literals == 15)
            {
                while (true)
                {
                    if (position >= end) return false;
                    int extension = input[position++];
                    literals += extension;
                    if (literals > MaxDecodedBytes) return false;
                    if (extension != 255) break;
                }
            }
            if (position + literals > end || output.Count + literals > MaxDecodedBytes) return false;
            for (int index = 0; index < literals; index++) output.Add(input[position++]);
            if (position >= end) break;
            if (position + 2 > end) return false;
            int matchOffset = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(position, 2));
            position += 2;
            if (matchOffset == 0 || matchOffset > output.Count) return false;
            int matchLength = token & 0x0F;
            if (matchLength == 15)
            {
                while (true)
                {
                    if (position >= end) return false;
                    int extension = input[position++];
                    matchLength += extension;
                    if (matchLength > MaxDecodedBytes) return false;
                    if (extension != 255) break;
                }
            }
            matchLength += 4;
            if (output.Count + matchLength > MaxDecodedBytes) return false;
            for (int index = 0; index < matchLength; index++)
                output.Add(output[output.Count - matchOffset]);
            if (output.Count - blockStart > Lz4DictionarySize) return false;
        }
        return output.Count - blockStart <= Lz4DictionarySize;
    }

    private ref struct ValueReader
    {
        private const int MaxDepth = 64;
        private const int MaxNodes = 1_000_000;
        private const int MaxStringUnits = 65_536;
        private const int MaxContainerItems = 1_000_000;

        private readonly ReadOnlySpan<byte> _data;
        private readonly int _maxNodes;
        private int _position;
        private int _nodes;

        public ValueReader(ReadOnlySpan<byte> data, int maxNodes = MaxNodes)
        {
            _data = data;
            _maxNodes = maxNodes;
        }

        public void ReadValue(List<int> layerIds, int depth)
        {
            if (depth > MaxDepth || ++_nodes > _maxNodes)
                throw new InvalidDataException("PBD value tree exceeds safety limits.");
            byte type = ReadByte();
            Skip(1);
            switch (type)
            {
                case 0:
                case 1:
                    return;
                case 2:
                    ReadString();
                    return;
                case 3:
                {
                    int length = ReadCount();
                    Skip(length);
                    return;
                }
                case 4:
                    ReadInt64();
                    return;
                case 5:
                    Skip(8);
                    return;
                case 0x81:
                {
                    int count = ReadCount();
                    for (int index = 0; index < count; index++) ReadValue(layerIds, depth + 1);
                    return;
                }
                case 0xC1:
                {
                    int count = ReadCount();
                    for (int index = 0; index < count; index++)
                    {
                        string key = ReadString();
                        if (string.Equals(key, "layer_id", StringComparison.Ordinal) &&
                            PeekType() == 4)
                        {
                            byte valueType = ReadByte();
                            Skip(1);
                            long value = ReadInt64();
                            if (value is > 0 and <= int.MaxValue) layerIds.Add((int)value);
                        }
                        else
                        {
                            ReadValue(layerIds, depth + 1);
                        }
                    }
                    return;
                }
                default:
                    throw new InvalidDataException($"Unsupported PBD value type 0x{type:X2}.");
            }
        }

        public JsonNode? ReadNode(int depth)
        {
            if (depth > MaxDepth || ++_nodes > _maxNodes)
                throw new InvalidDataException("PBD value tree exceeds safety limits.");
            byte type = ReadByte();
            Skip(1);
            switch (type)
            {
                case 0:
                case 1:
                    return null;
                case 2:
                    return JsonValue.Create(ReadString());
                case 3:
                {
                    int length = ReadCount();
                    Skip(length);
                    return null;
                }
                case 4:
                    return JsonValue.Create(ReadInt64());
                case 5:
                {
                    double value = ReadDouble();
                    return double.IsFinite(value) ? JsonValue.Create(value) : null;
                }
                case 0x81:
                {
                    int count = ReadCount();
                    var array = new JsonArray();
                    for (int index = 0; index < count; index++)
                        array.Add(ReadNode(depth + 1));
                    return array;
                }
                case 0xC1:
                {
                    int count = ReadCount();
                    var obj = new JsonObject();
                    for (int index = 0; index < count; index++)
                    {
                        string key = ReadString();
                        obj[key] = ReadNode(depth + 1);
                    }
                    return obj;
                }
                default:
                    throw new InvalidDataException($"Unsupported PBD value type 0x{type:X2}.");
            }
        }

        private byte PeekType() => _position < _data.Length
            ? _data[_position]
            : throw new InvalidDataException("PBD value stream is truncated.");

        private int ReadCount()
        {
            uint value = ReadUInt32();
            if (value > MaxContainerItems)
                throw new InvalidDataException("PBD container count exceeds safety limits.");
            return (int)value;
        }

        private string ReadString()
        {
            uint units = ReadUInt32();
            if (units > MaxStringUnits) throw new InvalidDataException("PBD string is too long.");
            int bytes = checked((int)units * 2);
            if (_position + bytes > _data.Length)
                throw new InvalidDataException("PBD string is truncated.");
            string value = Encoding.Unicode.GetString(_data.Slice(_position, bytes));
            _position += bytes;
            return value;
        }

        private byte ReadByte()
        {
            if (_position >= _data.Length) throw new InvalidDataException("PBD value stream is truncated.");
            return _data[_position++];
        }

        private uint ReadUInt32()
        {
            if (_position + 4 > _data.Length) throw new InvalidDataException("PBD value stream is truncated.");
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_position, 4));
            _position += 4;
            return value;
        }

        private long ReadInt64()
        {
            if (_position + 8 > _data.Length) throw new InvalidDataException("PBD value stream is truncated.");
            long value = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(_position, 8));
            _position += 8;
            return value;
        }

        private double ReadDouble()
        {
            if (_position + 8 > _data.Length) throw new InvalidDataException("PBD value stream is truncated.");
            double value = BinaryPrimitives.ReadDoubleLittleEndian(_data.Slice(_position, 8));
            _position += 8;
            return value;
        }

        private void Skip(int count)
        {
            if (count < 0 || _position + count > _data.Length)
                throw new InvalidDataException("PBD value stream is truncated.");
            _position += count;
        }
    }
}
