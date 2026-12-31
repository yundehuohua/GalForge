// Format references (MIT): GARbro-Mod ArcFormats/Lambda/ArcLAX.cs & HuffmanCompression.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class LambdaLaxArchive()
    : ClassicArchive("archive.lambda.lax", "Lambda LAX", "Lambda", ".lax")
{
    private const int FooterSize = 0x28;
    private const int EntrySize = 0x128;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("$LapH__"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "$LapH__"u8) || !Magic(s, "$LapI__"u8, s.Length - FooterSize)) return false;
        long footerPos = s.Length - FooterSize;
        int count = s.ReadInt32LE(footerPos + 8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexOffset = s.ReadUInt32LE(footerPos + 0x0C);
        long unpackedSize = s.ReadUInt32LE(footerPos + 0x10);
        long packedSize = s.ReadUInt32LE(footerPos + 0x14);
        long minUnpacked = (long)count * EntrySize;
        if (unpackedSize < minUnpacked || unpackedSize > l.MaxIndexBytes) return false;
        return indexOffset >= 8 && packedSize >= 0 && indexOffset + packedSize <= footerPos;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long footerPos = s.Length - FooterSize;
        Require(Magic(s, "$LapI__"u8, footerPos), "Missing LAX index footer.");
        int count = Size(s.ReadInt32LE(footerPos + 8), c.Limits.MaxEntryCount);
        long indexOffset = s.ReadUInt32LE(footerPos + 0x0C);
        int unpackedSize = Size(s.ReadUInt32LE(footerPos + 0x10), c.Limits.MaxIndexBytes);
        int packedSize = Size(s.ReadUInt32LE(footerPos + 0x14), c.Limits.MaxMemoryCacheBytes);
        Require(unpackedSize >= (long)count * EntrySize, "LAX index unpacked size is too small.");
        Bounds(indexOffset, packedSize, footerPos);

        byte[] packedIndex = Bytes(s, indexOffset, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] index = LaxUnpack(packedIndex, unpackedSize, c.Limits.MaxIndexBytes, c.CancellationToken);

        const long dataOffset = 8;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            Require(pos + EntrySize <= index.Length, "Truncated LAX index record.");
            Require(index.AsSpan(pos, 7).SequenceEqual("$LapF__"u8), "Invalid LAX entry signature.");
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 0x24, 0x104));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid LAX entry path.");
            long entryUnpacked = U32(index, pos + 0x10);
            long entryPacked = U32(index, pos + 0x14);
            long entryOffset = checked(U32(index, pos + 0x18) + dataOffset);
            Bounds(entryOffset, entryPacked, footerPos);

            long capOff = entryOffset;
            long capPacked = entryPacked;
            int capUnpacked = Size(entryUnpacked, c.Limits.MaxExtractionBytes);
            items.Add(new Item(safePath, capOff, capPacked, capUnpacked, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] src = Bytes(s, capOff, capPacked, max, ctx.CancellationToken);
                return LaxUnpack(src, capUnpacked, max, ctx.CancellationToken);
            }));
        }
        return items;
    }

    private static byte[] LaxUnpack(byte[] input, int expectedLen, long maxBytes, CancellationToken ct)
    {
        Size(expectedLen, maxBytes);
        byte[] output = new byte[expectedLen];
        int srcPos = 0;
        int dstPos = 0;
        byte[] frame = new byte[0x1000];

        while (dstPos < expectedLen && srcPos < input.Length)
        {
            ct.ThrowIfCancellationRequested();
            Require(srcPos + 10 <= input.Length, "Truncated LAX chunk header.");
            Require(input.AsSpan(srcPos, 3).SequenceEqual("_AF"u8), "Invalid LAX chunk signature.");
            byte method = input[srcPos + 3];
            int chunkSize = U16(input, srcPos + 4);
            int finalSize = U16(input, srcPos + 6);
            int chunkUnpacked = U16(input, srcPos + 8);
            if (finalSize != 0)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Double compression in LAX streams is unsupported.");
            Require(chunkSize >= 10 && srcPos + chunkSize <= input.Length, "Invalid LAX chunk size.");
            Require(chunkUnpacked >= 0 && dstPos + chunkUnpacked <= expectedLen, "LAX chunk exceeds output size.");

            int payloadStart = srcPos + 10;
            int payloadEnd = srcPos + chunkSize;
            switch (method)
            {
                case (byte)'1':
                    UnpackLzss(input, payloadStart, payloadEnd, output, dstPos, chunkUnpacked, frame, ct);
                    break;
                case (byte)'2':
                    UnpackHuffman(input, payloadStart, payloadEnd, output, dstPos, chunkUnpacked, ct);
                    break;
                default:
                    Require(payloadStart + chunkUnpacked <= payloadEnd, "Truncated raw LAX chunk.");
                    Buffer.BlockCopy(input, payloadStart, output, dstPos, chunkUnpacked);
                    break;
            }
            dstPos += chunkUnpacked;
            srcPos = payloadEnd;
        }
        Require(dstPos == expectedLen, "Truncated LAX compressed stream.");
        return output;
    }

    private static void UnpackLzss(
        byte[] input, int srcPos, int srcEnd, byte[] output, int dstStart, int count, byte[] frame, CancellationToken ct)
    {
        Array.Clear(frame, 0, frame.Length);
        int framePos = 0xFEE;
        int bits = 2;
        int dst = dstStart;
        int dstEnd = dstStart + count;
        while (dst < dstEnd)
        {
            if (((dst - dstStart) & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            bits >>= 1;
            if (bits == 1)
            {
                if (srcPos >= srcEnd) break;
                bits = input[srcPos++] | 0x100;
            }
            if (srcPos >= srcEnd) break;
            int lo = input[srcPos++];
            if ((bits & 1) != 0)
            {
                byte b = (byte)lo;
                output[dst++] = frame[framePos++ & 0xFFF] = b;
            }
            else
            {
                if (srcPos >= srcEnd) break;
                int hi = input[srcPos++];
                int offset = ((hi & 0xF0) << 4) | lo;
                int matchLen = Math.Min(3 + (hi & 0x0F), dstEnd - dst);
                for (int i = 0; i < matchLen; i++)
                {
                    byte v = frame[offset++ & 0xFFF];
                    output[dst++] = frame[framePos++ & 0xFFF] = v;
                }
            }
        }
        Require(dst == dstEnd, "Truncated LAX LZSS chunk.");
    }

    private static void UnpackHuffman(
        byte[] input, int srcPos, int srcEnd, byte[] output, int dstStart, int count, CancellationToken ct)
    {
        int bitPos = srcPos;
        int bitBuf = 0;
        int bitCount = 0;

        int ReadBit()
        {
            if (bitCount == 0)
            {
                if (bitPos >= srcEnd) return -1;
                bitBuf = input[bitPos++];
                bitCount = 8;
            }
            return (bitBuf >> --bitCount) & 1;
        }

        int ReadBits(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++)
            {
                int b = ReadBit();
                if (b < 0) return -1;
                v = (v << 1) | b;
            }
            return v;
        }

        ushort[] lhs = new ushort[512];
        ushort[] rhs = new ushort[512];
        ushort token = 256;

        ushort CreateTree(int depth)
        {
            Require(depth <= 256, "LAX Huffman tree depth exceeded.");
            int bit = ReadBit();
            Require(bit >= 0, "Unexpected end of LAX Huffman tree.");
            if (bit != 0)
            {
                Require(token < 512, "Invalid LAX Huffman tree.");
                ushort v = token++;
                lhs[v] = CreateTree(depth + 1);
                rhs[v] = CreateTree(depth + 1);
                return v;
            }
            int sym = ReadBits(8);
            Require(sym >= 0, "Unexpected end of LAX Huffman leaf.");
            return (ushort)sym;
        }

        ushort root = CreateTree(0);
        int dstEnd = dstStart + count;
        for (int dst = dstStart; dst < dstEnd; dst++)
        {
            if (((dst - dstStart) & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            ushort symbol = root;
            while (symbol >= 0x100)
            {
                int bit = ReadBit();
                Require(bit >= 0, "Unexpected end of LAX Huffman stream.");
                symbol = bit != 0 ? rhs[symbol] : lhs[symbol];
            }
            output[dst] = (byte)symbol;
        }
    }
}
