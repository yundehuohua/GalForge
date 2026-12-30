// Format references (MIT): GARbro-Mod ArcFormats/Primel/Compression.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class PrimelCompression
{
    internal static byte[] UnpackRange(byte[] input, long maxBytes, CancellationToken ct)
    {
        int pos = 0;
        ushort[] freq = new ushort[256];
        uint[] bases = new uint[256];
        uint[] counts = new uint[256];
        using var output = new MemoryStream();
        long totalOut = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Bounds(pos, 5, input.Length);
            int chunkLen = I32(input, pos);
            byte ctl = input[pos + 4];
            pos += 5;
            Require(chunkLen >= 0 && totalOut + chunkLen <= maxBytes, "Primel range chunk exceeds budget.");
            Array.Clear(freq);

            int mode = ctl & 0x1F;
            if (mode == 1)
            {
                Require(pos < input.Length, "Truncated Primel range table count.");
                int count = input[pos++];
                for (int i = 0; i < count; i++)
                {
                    Bounds(pos, 2, input.Length);
                    byte sym = input[pos++];
                    byte b = input[pos++];
                    if ((b & 0x80) != 0) freq[sym] = (ushort)(b & 0x7F);
                    else
                    {
                        Require(pos < input.Length, "Truncated Primel range freq.");
                        freq[sym] = (ushort)((input[pos++] << 7) | b);
                    }
                }
            }
            else if (mode == 2)
            {
                for (int i = 0; i < 256; i++)
                {
                    Require(pos < input.Length, "Truncated Primel range full freq.");
                    byte b = input[pos++];
                    if ((b & 0x80) != 0) freq[i] = (ushort)(b & 0x7F);
                    else
                    {
                        Require(pos < input.Length, "Truncated Primel range full freq2.");
                        freq[i] = (ushort)((input[pos++] << 7) | b);
                    }
                }
            }

            uint sum = 0;
            for (int i = 0; i < 256; i++)
            {
                bases[i] = sum;
                counts[i] = freq[i];
                sum = checked(sum + freq[i]);
            }
            Require(sum > 0 && sum <= 0x10000, "Invalid Primel range frequency sum.");
            byte[] lookup = new byte[sum];
            uint f = 0;
            for (int i = 0; i < 256; i++)
            {
                for (int j = 0; j < freq[i]; j++)
                    lookup[f++] = (byte)i;
            }

            Bounds(pos, 4, input.Length);
            uint range = 0xC0000000u;
            uint high = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(pos, 4));
            pos += 4;

            for (int i = 0; i < chunkLen; i++)
            {
                if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                uint div = range >> 12;
                Require(div != 0, "Invalid Primel range denominator.");
                uint idx = high / div;
                Require(idx < sum, "Invalid Primel range symbol index.");
                byte c = lookup[idx];
                output.WriteByte(c);
                totalOut++;
                high = unchecked(high - div * bases[c]);
                range = unchecked(div * counts[c]);
                while ((range & 0xFF000000u) == 0)
                {
                    Require(pos < input.Length, "Truncated Primel range bitstream.");
                    high = (high << 8) | input[pos++];
                    range <<= 8;
                }
            }

            if ((ctl & 0x80) == 0) break;
        }
        return output.ToArray();
    }

    internal static byte[] UnpackRle(byte[] input, long maxBytes, CancellationToken ct)
    {
        Bounds(0, 4, input.Length);
        int unpacked = Size(I32(input, 0), maxBytes);
        byte[] output = new byte[unpacked];
        int src = 4, dst = 0;
        int prev = src < input.Length ? input[src++] : -1;
        while (dst + 1 < unpacked && prev != -1)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (src >= input.Length) break;
            int b = input[src++];
            if (b == prev)
            {
                if (src >= input.Length) break;
                int count = input[src++] + 2;
                for (int i = 0; i < count && dst < unpacked; i++)
                    output[dst++] = (byte)b;
                prev = src < input.Length ? input[src++] : -1;
            }
            else
            {
                output[dst++] = (byte)prev;
                prev = b;
            }
        }
        if (dst < unpacked && prev != -1)
            output[dst] = (byte)prev;
        return output;
    }

    internal static byte[] UnpackMtfBwt(byte[] input, int expectedLen, long maxBytes, CancellationToken ct)
    {
        Bounds(0, 4, input.Length);
        int startIndex = I32(input, 0);
        int dataLen = input.Length - 4;
        Require(dataLen > 0 && expectedLen >= 0 && expectedLen <= maxBytes, "Invalid Primel MTF stream.");
        Span<byte> table = stackalloc byte[256];
        for (int i = 0; i < 256; i++) table[i] = (byte)i;

        byte[] data = new byte[dataLen];
        int[] freq = new int[256];
        for (int i = 0; i < dataLen; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte sym = table[input[4 + i]];
            byte prev = table[0];
            if (prev != sym)
            {
                for (int j = 1; j < 256; j++)
                {
                    byte t = table[j];
                    table[j] = prev;
                    prev = t;
                    if (t == sym) break;
                }
                table[0] = sym;
            }
            data[i] = sym;
            freq[sym]++;
        }

        int l = dataLen;
        for (int i = 255; i >= 0; i--)
        {
            l -= freq[i];
            freq[i] = l;
        }
        int[] order = new int[dataLen];
        for (int i = 0; i < dataLen; i++)
            order[freq[data[i]]++] = i;

        Require(startIndex >= 0 && startIndex < dataLen, "Invalid Primel BWT start index.");
        byte[] output = new byte[expectedLen];
        int idx = startIndex;
        for (int i = 0; i < expectedLen; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            idx = order[idx];
            output[i] = data[idx];
        }
        return output;
    }

    internal static byte[] UnpackLzss(byte[] input, long maxBytes, CancellationToken ct)
    {
        Bounds(0, 6, input.Length);
        int unpacked = Size(I32(input, 0), maxBytes);
        int shift = U16(input, 4);
        Require(shift <= 16, "Invalid Primel LZSS frame shift.");
        int frameSize = 2 << shift;
        byte[] frame = new byte[frameSize];
        byte[] output = new byte[unpacked];
        int src = 6, dst = 0, framePos = 0, bits = 2;
        while (dst < unpacked)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            bits >>= 1;
            if (bits == 1)
            {
                Require(src < input.Length, "Truncated Primel LZSS control byte.");
                bits = input[src++] | 0x100;
            }
            Require(src < input.Length, "Truncated Primel LZSS payload.");
            int c = input[src++];
            if ((bits & 1) != 0)
            {
                output[dst++] = (byte)c;
                frame[framePos++ % frameSize] = (byte)c;
            }
            else
            {
                Bounds(src, 2, input.Length);
                int p = c | (input[src++] << 8);
                int count = input[src++] + 4;
                p = framePos - p;
                if (p < 0) p += frameSize;
                Require(p >= 0, "Invalid Primel LZSS back-reference.");
                for (int i = 0; i < count && dst < unpacked; i++)
                {
                    byte b = frame[(p + i) % frameSize];
                    output[dst++] = b;
                    frame[framePos++ % frameSize] = b;
                }
            }
        }
        return output;
    }
}
