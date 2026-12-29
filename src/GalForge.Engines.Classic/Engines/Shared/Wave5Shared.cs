// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

internal static class Wave5Shared
{
    internal ref struct MsbBitReader(ReadOnlySpan<byte> data, int offset)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos = offset;
        private int _bits;
        private int _cached;

        public int ReadBits(int count)
        {
            if (count == 0) return 0;
            while (_cached < count)
            {
                if (_pos >= _data.Length) return -1;
                _bits = (_bits << 8) | _data[_pos++];
                _cached += 8;
            }
            _cached -= count;
            return (_bits >> _cached) & ((1 << count) - 1);
        }
    }

    internal static byte[] UnpackHuffman(ReadOnlySpan<byte> src, int offset, int unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        if (outLen == 0) return [];
        Require(offset >= 0 && offset <= src.Length, "Invalid Huffman input offset.");

        var bits = new MsbBitReader(src, offset);
        ushort[] lhs = new ushort[512];
        ushort[] rhs = new ushort[512];
        ushort token = 256;

        ushort BuildNode(ref MsbBitReader reader, ushort[] l, ushort[] r, ref ushort next, int depth)
        {
            Require(depth <= 256, "Huffman tree depth exceeds limit.");
            int bit = reader.ReadBits(1);
            Require(bit >= 0, "Unexpected end of Huffman tree.");
            if (bit != 0)
            {
                ushort node = next++;
                Require(node < 512, "Invalid Huffman tree node count.");
                l[node] = BuildNode(ref reader, l, r, ref next, depth + 1);
                r[node] = BuildNode(ref reader, l, r, ref next, depth + 1);
                return node;
            }
            int leaf = reader.ReadBits(8);
            Require(leaf >= 0, "Unexpected end of Huffman leaf.");
            return (ushort)leaf;
        }

        ushort root = BuildNode(ref bits, lhs, rhs, ref token, 0);
        byte[] output = new byte[outLen];
        for (int dst = 0; dst < outLen; dst++)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            ushort symbol = root;
            while (symbol >= 256)
            {
                int bit = bits.ReadBits(1);
                Require(bit >= 0, "Unexpected end of Huffman stream.");
                symbol = bit != 0 ? rhs[symbol] : lhs[symbol];
            }
            output[dst] = (byte)symbol;
        }
        return output;
    }

    internal static byte[] UnpackShs(ReadOnlySpan<byte> src, int unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        int p = 0, dst = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(p < src.Length, "Truncated SHS stream.");
            int ctl = src[p++];
            if (ctl < 32)
            {
                int count = ctl switch
                {
                    0x1D => p < src.Length ? src[p++] + 0x1E : throw new InvalidDataException("Truncated SHS literal length."),
                    0x1E => p + 2 <= src.Length ? BinaryPrimitives.ReadUInt16BigEndian(src[p..]) + 0x11E : throw new InvalidDataException("Truncated SHS literal length."),
                    0x1F => p + 4 <= src.Length ? BinaryPrimitives.ReadInt32BigEndian(src[p..]) : throw new InvalidDataException("Truncated SHS literal length."),
                    _ => ctl + 1
                };
                if (ctl == 0x1E) p += 2;
                else if (ctl == 0x1F) p += 4;
                Require(count >= 0, "Invalid SHS literal length.");
                count = Math.Min(count, outLen - dst);
                Require(p + count <= src.Length, "Truncated SHS literal payload.");
                src.Slice(p, count).CopyTo(output.AsSpan(dst, count));
                p += count;
                dst += count;
            }
            else
            {
                int offset, count;
                if ((ctl & 0x80) == 0)
                {
                    if ((ctl & 0x60) == 0x20)
                    {
                        offset = (ctl >> 2) & 7;
                        count = ctl & 3;
                    }
                    else
                    {
                        Require(p < src.Length, "Truncated SHS offset.");
                        offset = src[p++];
                        if ((ctl & 0x60) == 0x40)
                        {
                            count = (ctl & 0x1F) + 4;
                        }
                        else
                        {
                            offset |= (ctl & 0x1F) << 8;
                            Require(p < src.Length, "Truncated SHS extended length.");
                            int ext = src[p++];
                            if (ext == 0xFE)
                            {
                                Require(p + 2 <= src.Length, "Truncated SHS 16-bit length.");
                                count = BinaryPrimitives.ReadUInt16BigEndian(src[p..]) + 0x102;
                                p += 2;
                            }
                            else if (ext == 0xFF)
                            {
                                Require(p + 4 <= src.Length, "Truncated SHS 32-bit length.");
                                count = BinaryPrimitives.ReadInt32BigEndian(src[p..]);
                                p += 4;
                            }
                            else
                            {
                                count = ext + 4;
                            }
                        }
                    }
                }
                else
                {
                    Require(p < src.Length, "Truncated SHS long offset.");
                    count = (ctl >> 5) & 3;
                    offset = ((ctl & 0x1F) << 8) | src[p++];
                }
                count = checked(count + 3);
                offset++;
                Require(offset > 0 && offset <= dst, "Invalid SHS back-reference offset.");
                count = Math.Min(count, outLen - dst);
                for (int i = 0; i < count; i++)
                {
                    output[dst] = output[dst - offset];
                    dst++;
                }
            }
        }
        return output;
    }

    internal static byte[] UnpackRiddleCmp(ReadOnlySpan<byte> src, int unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        byte[] shift = new byte[0x800];
        int edi = 0x7EF;
        Array.Fill(shift, (byte)0x20, 0, edi);
        var bits = new MsbBitReader(src, 0);
        int dst = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int bit = bits.ReadBits(1);
            if (bit < 0) break;
            if (bit == 1)
            {
                int val = bits.ReadBits(8);
                if (val < 0) break;
                output[dst++] = shift[edi] = (byte)val;
                edi = (edi + 1) & 0x7FF;
            }
            else
            {
                int offset = bits.ReadBits(11);
                int count = bits.ReadBits(4);
                if (offset < 0 || count < 0) break;
                count += 2;
                for (int i = 0; i < count && dst < outLen; i++)
                {
                    byte b = shift[(offset + i) & 0x7FF];
                    output[dst++] = shift[edi] = b;
                    edi = (edi + 1) & 0x7FF;
                }
            }
        }
        Require(dst == outLen, "Truncated CMP1 stream.");
        return output;
    }

    internal static byte[] UnpackLzssMsb12_4(ReadOnlySpan<byte> src, int unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        byte[] frame = new byte[0x1000];
        int framePos = 1, dst = 0;
        var bits = new MsbBitReader(src, 0);
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int bit = bits.ReadBits(1);
            Require(bit >= 0, "Truncated MSB LZSS stream.");
            if (bit != 0)
            {
                int b = bits.ReadBits(8);
                Require(b >= 0, "Truncated MSB LZSS literal.");
                output[dst++] = frame[framePos] = (byte)b;
                framePos = (framePos + 1) & 0xFFF;
            }
            else
            {
                int offset = bits.ReadBits(12);
                int count = bits.ReadBits(4);
                Require(offset >= 0 && count >= 0, "Truncated MSB LZSS match.");
                count += 2;
                for (int i = 0; i < count && dst < outLen; i++)
                {
                    byte b = frame[(offset + i) & 0xFFF];
                    output[dst++] = frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                }
            }
        }
        return output;
    }

    internal static byte[] ReadRawPrefixOrSniff(IBinarySource s, long offset, long size)
    {
        if (size <= 0) return [];
        int want = (int)Math.Min(16, size);
        return s.ReadBytesAt(offset, want);
    }

    internal static string SafeNameOrFallback(string raw, string fallback)
    {
        string trimmed = raw.Trim().TrimStart('\\', '/');
        if (string.IsNullOrEmpty(trimmed) || trimmed.Any(char.IsControl)) return fallback;
        return trimmed;
    }

    internal static bool IsCleanRelativeName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) &&
        !name.Contains('\0');

    internal static int ReadCStringLength(ReadOnlySpan<byte> data, int offset, int maxLen)
    {
        int end = Math.Min(data.Length, offset + maxLen);
        int rel = data[offset..end].IndexOf((byte)0);
        return rel < 0 ? end - offset : rel;
    }
}
