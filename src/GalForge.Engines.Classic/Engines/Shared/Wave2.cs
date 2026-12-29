// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

internal static class Wave2
{
    internal static long I64(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadInt64LittleEndian(b[p..]);
    internal static long I64At(IBinarySource s, long p) => BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(p, 8));
    internal static byte RotL8(byte v, int n) => (byte)((v << n) | (v >> (8 - n)));
    internal static byte RotR8(byte v, int n) => (byte)((v >> n) | (v << (8 - n)));

    internal static uint[] MakeCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static readonly uint[] CrcTable = MakeCrc32Table();

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    internal static bool IsCleanName(string s) => s.Length > 0 && !s.Any(char.IsControl);

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47];
    private static readonly byte[] MngMagic = [0x8A, 0x4D, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal static string DetectExt(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[..8].SequenceEqual(MngMagic)) return ".mng";
        if (head.Length >= 4)
        {
            if (head[..4].SequenceEqual("OggS"u8)) return ".ogg";
            if (head[..4].SequenceEqual(PngMagic)) return ".png";
            if (head[..4].SequenceEqual("RIFF"u8))
                return head.Length >= 12 && head[8..12].SequenceEqual("WEBP"u8) ? ".webp" : ".wav";
            if (head[..4].SequenceEqual("GIF8"u8)) return ".gif";
            if (head[..4].SequenceEqual("DDS "u8)) return ".dds";
        }
        if (head.Length >= 2 && head[0] == 'B' && head[1] == 'M') return ".bmp";
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return ".jpg";
        return ".bin";
    }

    // Standard Okumura LZSS (4096-byte ring, init pos 0xFEE, LSB-first control flags).
    internal static byte[] Lzss(byte[] input, int unpacked, byte fill = 0, int initPos = 0xFEE,
        CancellationToken cancellationToken = default)
    {
        Require(unpacked >= 0);
        var frame = new byte[4096];
        if (fill != 0) Array.Fill(frame, fill);
        var output = new byte[unpacked];
        int src = 0, dst = 0, framePos = initPos;
        while (src < input.Length && dst < output.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    Require(input.Length - src >= 2, "Truncated LZSS stream.");
                    int lo = input[src++], hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0xF) + 3;
                    for (int k = 0; k < count && dst < output.Length; k++)
                    {
                        byte v = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        Require(dst == output.Length, "Truncated LZSS stream.");
        return output;
    }

    // KaGuYa WFL1 / LINK MSB-first LZSS (4096-byte ring, init pos 1, zero offset terminates).
    internal static byte[] KaguyaLz(byte[] input, int unpacked, CancellationToken ct)
    {
        Require(unpacked >= 0);
        var frame = new byte[4096];
        var output = new byte[unpacked];
        long bit = 0, total = input.LongLength * 8;
        int ReadBits(int n)
        {
            if (bit + n > total) return -1;
            int value = 0;
            for (int i = 0; i < n; i++, bit++)
                value = (value << 1) | ((input[bit >> 3] >> (7 - (int)(bit & 7))) & 1);
            return value;
        }
        int dst = 0, framePos = 1;
        while (dst < output.Length)
        {
            ct.ThrowIfCancellationRequested();
            int flag = ReadBits(1);
            if (flag < 0) break;
            if (flag != 0)
            {
                int b = ReadBits(8);
                if (b < 0) break;
                output[dst++] = (byte)b;
                frame[framePos] = (byte)b;
                framePos = (framePos + 1) & 0xFFF;
            }
            else
            {
                int off = ReadBits(12);
                if (off <= 0) break;
                int count = ReadBits(4);
                if (count < 0) break;
                count += 2;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte b = frame[(off + i) & 0xFFF];
                    output[dst++] = b;
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                }
            }
        }
        Require(dst == output.Length, "Truncated KaGuYa LZ stream.");
        return output;
    }

    internal static byte[] UnpackBmr(byte[] input, long maxOutputBytes, CancellationToken ct)
    {
        Require(input.Length >= 0x14 && input[0] == (byte)'B' && input[1] == (byte)'M' && input[2] == (byte)'R',
            "Invalid BMR header.");
        int step = input[3];
        int finalSize = Size(I32(input, 4), maxOutputBytes);
        int bwtKey = I32(input, 8);
        int unpackedSize = Size(I32(input, 12), maxOutputBytes);
        Require(unpackedSize > 0 && bwtKey >= 0 && bwtKey < unpackedSize && (step == 0 || finalSize > 0),
            "Invalid BMR dimensions.");

        Require(step != 0 || finalSize == unpackedSize, "Inconsistent BMR output size.");
        // Account for source, Huffman/MTF bytes, 32-bit BWT permutation and both output buffers.
        Size(input.LongLength + 6L * unpackedSize + (step == 0 ? 0 : finalSize), maxOutputBytes);
        int posByte = 0x14, bitBuf = 0, bitCount = 0;
        int ReadBit()
        {
            if (bitCount == 0)
            {
                Require(posByte < input.Length, "Truncated BMR bitstream.");
                bitBuf = input[posByte++];
                bitCount = 8;
            }
            bitCount--;
            return (bitBuf >> bitCount) & 1;
        }

        int ReadByteBits()
        {
            int v = 0;
            for (int i = 0; i < 8; i++)
                v = (v << 1) | ReadBit();
            return v;
        }

        ushort[] tree0 = new ushort[256];
        ushort[] tree1 = new ushort[256];
        int token = 256;
        ushort CreateNode(int depth)
        {
            Require(depth <= 256, "BMR Huffman tree depth exceeded.");
            if (ReadBit() != 0)
            {
                int v = token++;
                Require(v < 512, "BMR Huffman tree overflow.");
                tree0[v - 256] = CreateNode(depth + 1);
                tree1[v - 256] = CreateNode(depth + 1);
                return (ushort)v;
            }
            return (ushort)ReadByteBits();
        }

        ushort root = CreateNode(0);
        byte[] data = new byte[unpackedSize];
        for (int i = 0; i < unpackedSize; i++)
        {
            if ((i & 0x3FFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            ushort sym = root;
            while (sym >= 256)
            {
                int idx = sym - 256;
                sym = ReadBit() == 0 ? tree0[idx] : tree1[idx];
            }
            data[i] = (byte)sym;
        }

        // Inverse Move-To-Front.
        Span<byte> dict = stackalloc byte[256];
        for (int i = 0; i < 256; i++) dict[i] = (byte)i;
        for (int i = 0; i < unpackedSize; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            byte v = data[i];
            byte sym = dict[v];
            data[i] = sym;
            for (int j = v; j > 0; j--) dict[j] = dict[j - 1];
            dict[0] = sym;
        }

        // Inverse Burrows-Wheeler Transform.
        int[] freq = new int[256];
        for (int i = 0; i < unpackedSize; i++) freq[data[i]]++;
        for (int i = 1; i < 256; i++) freq[i] += freq[i - 1];
        int[] distrib = new int[unpackedSize];
        for (int i = unpackedSize - 1; i >= 0; i--)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            distrib[--freq[data[i]]] = i;
        }
        byte[] bwt = new byte[unpackedSize];
        int p = bwtKey;
        for (int i = 0; i < unpackedSize; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0) ct.ThrowIfCancellationRequested();
            p = distrib[p];
            bwt[i] = data[p];
        }

        if (step == 0) return bwt;

        return ExpandKaguyaRuns(bwt, finalSize, step, ct);
    }

    // BMR and AN21 use the same interleaved run-length encoding.
    internal static byte[] ExpandKaguyaRuns(ReadOnlySpan<byte> input, int finalSize, int step, CancellationToken ct)
    {
        Require(step > 0 && step <= finalSize, "Invalid KaGuYa run stride.");
        byte[] result = new byte[finalSize];
        int src = 0;
        for (int i = 0; i < step; i++)
        {
            ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated KaGuYa RLE stream.");
            byte v1 = input[src++];
            result[i] = v1;
            int dst = i + step;
            while (dst < result.Length)
            {
                if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                Require(src < input.Length, "Truncated KaGuYa RLE stream.");
                byte v2 = input[src++];
                result[dst] = v2;
                dst += step;
                if (v2 == v1)
                {
                    Require(src < input.Length, "Truncated KaGuYa RLE count.");
                    int count = input[src++];
                    if ((count & 0x80) != 0)
                    {
                        Require(src < input.Length, "Truncated KaGuYa RLE long count.");
                        count = input[src++] + ((count & 0x7F) << 8) + 128;
                    }
                    while (count-- > 0 && dst < result.Length)
                    {
                        result[dst] = v2;
                        dst += step;
                    }
                    if (dst < result.Length)
                    {
                        Require(src < input.Length, "Truncated KaGuYa RLE tail literal.");
                        v2 = input[src++];
                        result[dst] = v2;
                        dst += step;
                    }
                }
                v1 = v2;
            }
        }
        return result;
    }

    internal static JsonDocument? TryLoadEmbeddedJson(string logicalName)
    {
        using var stream = typeof(Wave2).Assembly.GetManifestResourceStream(logicalName);
        if (stream is null) return null;
        try { return JsonDocument.Parse(stream); }
        catch (JsonException) { return null; }
    }

    internal static byte[] BuildWav(byte[] raw)
    {
        Require(raw.Length >= 8, "Truncated SAS5 WAV record.");
        uint fmtSize = U32(raw, 0), dataSize = U32(raw, 4);
        Require(fmtSize <= raw.Length - 8 && dataSize <= raw.Length - 8 - fmtSize, "Invalid SAS5 WAV sizes.");
        int headerSize = checked(28 + (int)fmtSize);
        var wav = new byte[checked(headerSize + (int)dataSize)];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), checked((uint)(wav.Length - 8)));
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), fmtSize);
        raw.AsSpan(8, (int)fmtSize).CopyTo(wav.AsSpan(20));
        "data"u8.CopyTo(wav.AsSpan(20 + (int)fmtSize));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24 + (int)fmtSize), dataSize);
        raw.AsSpan(8 + (int)fmtSize, (int)dataSize).CopyTo(wav.AsSpan(headerSize));
        return wav;
    }
}
