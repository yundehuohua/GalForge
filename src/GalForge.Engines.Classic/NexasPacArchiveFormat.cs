// Format references: GARbro-Mod ArcFormats/Nexas/ArcPAC.cs and HuffmanCompression.cs (MIT, morkt).
using ZstdSharp;

namespace GalForge.Engines.Classic;

public sealed class NexasPacArchiveFormat() : ClassicArchive(
    "archive.nexas.pac", "NeXAS PAC", "NeXAS", ".pac")
{
    // The fourth byte isn't a version. In the oldest layout it belongs to the directory length.
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 16 || s.Length < 17) return false;
        Span<byte> header = stackalloc byte[12];
        s.ReadExactlyAt(0, header);
        if (!header.StartsWith("PAC"u8) || header.StartsWith("PAC \0\0\0\0"u8)) return false;
        if (U32(header, 8) > 7)
        {
            uint end = U32(header, 3);
            return end >= 17 && end <= s.Length && header[7] != 0;
        }
        long count = U32(header, 4);
        if (count == 0) return false;
        long packed = s.ReadUInt32LE(s.Length - 4);
        return (packed >= 2 && packed <= 152 * count && packed <= s.Length - 16)
            || 12 + 44 * count <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint method = s.ReadUInt32LE(8);
        if (method > 7) return Legacy(s, c);
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        long budget = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxIndexBytes);

        // Validate the first record before reading a whole candidate table from a possibly large payload.
        foreach (int stride in new[] { 44, 76 })
        {
            long length = count * (long)stride;
            if (length > s.Length - 12) continue;
            long first = s.ReadUInt32LE(stride);
            if (first < 12 + length || first > s.Length || s.ReadUInt32LE(stride + 8) > s.Length - first)
                continue;
            try
            {
                return Records(s, c, Bytes(s, 12, length, budget), stride, 12 + length, s.Length, method);
            }
            catch (Exception ex) when (BadInput(ex)) { }
        }

        int outputSize = Size(count * 76L, budget);
        long packed = s.ReadUInt32LE(s.Length - 4);
        Require(packed >= 2 && packed <= 2L * outputSize && packed <= s.Length - 16, "Invalid PAC directory.");
        long start = s.Length - 4 - packed;
        byte[] encoded = Bytes(s, start, packed, budget - outputSize);
        byte[] table = Huffman(encoded, outputSize, true, c.CancellationToken);
        return Records(s, c, table, 76, 12, start, method);
    }

    private static List<Item> Records(IBinarySource s, OperationContext c, byte[] table, int stride,
        long start, long end, uint method)
    {
        var items = new List<Item>(table.Length / stride);
        for (int i = 0; i < table.Length; i += stride)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string path = NameLenient(table.AsSpan(i, stride - 12));
            Require(!string.IsNullOrWhiteSpace(path) && !path.Any(char.IsControl));
            int p = i + stride - 12;
            long offset = U32(table, p), unpacked = U32(table, p + 4), packed = U32(table, p + 8);
            if (i + stride >= table.Length && (packed == 0 || offset + packed > end))
            {
                // Some packers truncate the trailing zero bits of the Huffman index, leaving the
                // final record's encoded length incomplete. Entries are stored contiguously, so
                // recover the last entry's stored size from the data region boundary.
                packed = end - offset;
            }
            Require(offset >= start);
            Bounds(offset, packed, end);
            bool compressed = method is 1 or 2 or 3 or 6 || ((method is 4 or 7) && packed != unpacked);
            if (!compressed)
            {
                items.Add(new(path, offset, packed));
                continue;
            }
            Require(packed != 0 || unpacked == 0);
            items.Add(new(path, offset, packed, unpacked,
                ctx => Decode(s, offset, packed, unpacked, method, ctx)));
        }
        return items;
    }

    private static IEnumerable<Item> Legacy(IBinarySource s, OperationContext c)
    {
        long start = s.ReadUInt32LE(3);
        byte[] table = Bytes(s, 7, start - 7, Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxIndexBytes));
        int p = 0;
        while (p < table.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int end = Array.IndexOf(table, (byte)0, p);
            Require(end > p && end <= table.Length - 9);
            for (int i = p; i < end; i++) table[i] ^= 0xff;
            string path = NameLenient(table.AsSpan(p, end - p));
            long offset = start + U32(table, end + 1), size = U32(table, end + 5);
            p = end + 9;
            yield return new(path, offset, size, size, ctx =>
            {
                byte[] data = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes);
                for (int i = 0; i < Math.Min(3, data.Length); i++) data[i] ^= 0xff;
                return data;
            });
        }
    }

    private static byte[] Decode(IBinarySource s, long offset, long packed, long unpacked,
        uint method, OperationContext c)
    {
        long budget = c.Limits.MaxMemoryCacheBytes;
        int length = Size(unpacked, budget);
        if (packed == 0) return [];
        if (method is 6 or 7)
        {
            try
            {
                using var slice = s.Slice(offset, packed);
                using var input = slice.OpenRead();
                using var zstd = new DecompressionStream(input);
                int log = Math.Clamp(System.Numerics.BitOperations.Log2((ulong)budget), 10, 30);
                zstd.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, log);
                byte[] output = new byte[length];
                for (int p = 0; p < length;)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    int n = zstd.Read(output, p, Math.Min(65536, length - p));
                    if (n == 0) throw new EndOfStreamException();
                    p += n;
                }
                Require(zstd.ReadByte() == -1, "Excess PAC Zstd output.");
                return output;
            }
            catch (ZstdException ex) { throw new InvalidDataException("Invalid PAC Zstd data.", ex); }
        }
        byte[] inputBytes = Bytes(s, offset, packed, budget - length);
        return method switch
        {
            1 => Lzss(inputBytes, length, c.CancellationToken),
            2 => Huffman(inputBytes, length, false, c.CancellationToken),
            3 or 4 => Inflate(inputBytes, length, budget),
            _ => throw new InvalidDataException("Unknown PAC compression.")
        };
    }

    private static byte[] Lzss(byte[] input, int length, CancellationToken token)
    {
        Span<byte> window = stackalloc byte[4096];
        window.Clear();
        byte[] output = new byte[length];
        int src = 0, dst = 0, cursor = 0xfee;
        while (dst < length)
        {
            token.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated PAC LZSS control byte.");
            int flags = input[src++];
            for (int mask = 1; mask <= 128 && dst < length; mask <<= 1)
            {
                if ((flags & mask) != 0)
                {
                    Require(src < input.Length, "Truncated PAC LZSS literal.");
                    window[cursor++ & 4095] = output[dst++] = input[src++];
                    continue;
                }
                Require(src + 2 <= input.Length, "Truncated PAC LZSS back-reference.");
                int pos = input[src++], hi = input[src++];
                pos |= (hi & 0xf0) << 4;
                int count = (hi & 15) + 3;
                count = Math.Min(count, length - dst);
                while (count-- > 0)
                    window[cursor++ & 4095] = output[dst++] = window[pos++ & 4095];
            }
        }
        // Packed streams can carry up to 15 bytes of alignment/trailing padding; the reference
        // NeXAS LzssStream also stops once the declared unpacked length has been produced.
        return output;
    }

    private static byte[] Huffman(byte[] input, int length, bool inverted, CancellationToken token)
    {
        int src = 0, bits = 0, remaining = 0;
        bool padZeros = false;
        int NextBit()
        {
            if (remaining == 0)
            {
                if (src >= input.Length)
                {
                    if (padZeros) return 0;
                    throw new EndOfStreamException();
                }
                bits = input[src++] ^ (inverted ? 255 : 0);
                remaining = 8;
            }
            return (bits >> --remaining) & 1;
        }

        // Prefix tree in preorder. Leaf symbols occupy 0..255, branches start at 256.
        int[] children = new int[510];
        int branches = 0;
        int ReadNode()
        {
            if (NextBit() == 0)
            {
                int symbol = 0;
                for (int i = 0; i < 8; i++) symbol = (symbol << 1) | NextBit();
                return symbol;
            }
            Require(branches < 255, "Oversized PAC Huffman tree.");
            int node = branches++;
            children[2 * node] = ReadNode();
            children[2 * node + 1] = ReadNode();
            return 256 + node;
        }

        int root = ReadNode();
        padZeros = true;
        byte[] output = new byte[length];
        for (int i = 0; i < length; i++)
        {
            if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
            int node = root;
            while (node >= 256) node = children[(node - 256) * 2 + NextBit()];
            output[i] = (byte)node;
        }
        return output;
    }
}
