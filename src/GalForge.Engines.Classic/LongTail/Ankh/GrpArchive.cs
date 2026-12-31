// Format references (MIT): GARbro-Mod ArcFormats/Ankh/ArcGRP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AnkhGrpArchive()
    : ClassicArchive("archive.ankh.grp", "Ankh / Ice Soft GRP", "Ankh", ".grp", ".bin", ".dat", ".vc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 16)) return false;
        return TryReadIndex(name, s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(name, s, c.Limits, c.CancellationToken, out var items), "Invalid Ankh GRP index.");
        return items;
    }

    private static bool TryReadIndex(string arcName, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        uint firstOffset = s.ReadUInt32LE(0);
        if (firstOffset < 8 || firstOffset >= s.Length || (firstOffset & 3) != 0 || firstOffset > l.MaxIndexBytes)
            return false;
        int count = (int)(firstOffset - 4) / 4;
        if (count <= 0 || count > l.MaxEntryCount) return false;

        byte[] table = Bytes(s, 0, firstOffset, l.MaxIndexBytes, ct);
        string stem = Path.GetFileNameWithoutExtension(arcName);
        var raw = new List<(int Index, long Offset, long Size)>(Math.Min(count, 256));
        long nextOffset = firstOffset;
        for (int i = 0; i < count && nextOffset < s.Length; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            long off = nextOffset;
            nextOffset = U32(table, (i + 1) * 4);
            if (nextOffset < off || nextOffset > s.Length) return false;
            long size = nextOffset - off;
            if (size > 0) raw.Add((i, off, size));
        }
        if (raw.Count == 0) return false;

        bool sawSignature = false;
        bool exactEnd = nextOffset == s.Length;
        byte[] hdr = new byte[16];
        var list = new List<Item>(raw.Count);
        foreach (var (idx, off, size) in raw)
        {
            if ((list.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            long itemOff = off;
            long itemSize = size;
            long? unpacked = size;
            string ext = ".bin";
            Func<OperationContext, byte[]>? decode = null;

            if (size > 8)
            {
                int grab = (int)Math.Min(16, size);
                s.ReadExactlyAt(off, hdr.AsSpan(0, grab));
                if (grab >= 4 && hdr.AsSpan(0, 3).SequenceEqual("TPW"u8))
                {
                    sawSignature = true;
                    if (hdr[3] != 0)
                    {
                        uint unp = U32(hdr, 4);
                        unpacked = unp;
                        if (grab >= 13 && hdr.AsSpan(11, 2).SequenceEqual("BM"u8)) ext = ".bmp";
                        long capOff = off, capSize = size;
                        decode = ctx =>
                        {
                            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                            byte[] src = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                            byte[] dst = new byte[Size(unp, max)];
                            UnpackTpw(src, dst, ctx.CancellationToken);
                            return dst;
                        };
                    }
                    else
                    {
                        itemOff = off + 4;
                        itemSize = size - 4;
                        unpacked = itemSize;
                        if (itemSize >= 2 && Magic(s, "BM"u8, itemOff)) ext = ".bmp";
                    }
                }
                else if (grab >= 14 && hdr.AsSpan(4, 4).SequenceEqual("HDJ\0"u8))
                {
                    sawSignature = true;
                    uint unp = U32(hdr, 0);
                    unpacked = unp;
                    if (hdr.AsSpan(12, 2).SequenceEqual("BM"u8)) ext = ".bmp";
                    else if (hdr.AsSpan(12, 4).SequenceEqual("MThd"u8)) ext = ".mid";
                    long capOff = off, capSize = size;
                    decode = ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] src = Bytes(s, capOff + 8, capSize - 8, max, ctx.CancellationToken);
                        byte[] dst = new byte[Size(unp, max)];
                        UnpackHdj(src, dst, ctx.CancellationToken);
                        return dst;
                    };
                }
                else if (grab >= 8 && hdr.AsSpan(0, 4).SequenceEqual("zfd "u8))
                {
                    sawSignature = true;
                    uint unp = U32(hdr, 4);
                    unpacked = unp;
                    ext = ".tga";
                    long capOff = off, capSize = size;
                    decode = ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] src = Bytes(s, capOff + 8, capSize - 8, max, ctx.CancellationToken);
                        return Wave7Batch4Helper.UnpackZlibBounded(src, max, ctx.CancellationToken);
                    };
                }
                else if (grab >= 8 && hdr.AsSpan(4, 4).SequenceEqual("OggS"u8))
                {
                    sawSignature = true;
                    itemOff = off + 4;
                    itemSize = size - 4;
                    unpacked = itemSize;
                    ext = ".ogg";
                }
                else if (size > 12 && grab >= 12 && hdr.AsSpan(8, 4).SequenceEqual("RIFF"u8) && hdr[4] == (byte)'W')
                {
                    sawSignature = true;
                    uint unp = U32(hdr, 0);
                    unpacked = unp;
                    ext = ".wav";
                    byte packType = hdr[5];
                    byte channels = hdr[6];
                    byte headerSize = hdr[7];
                    if (unp > 0 && headerSize <= unp && channels is > 0 and <= 8 && packType is (byte)'A' or (byte)'S')
                    {
                        long capOff = off, capSize = size;
                        decode = ctx =>
                        {
                            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                            byte[] dst = new byte[Size(unp, max)];
                            s.ReadExactlyAt(capOff + 8, dst.AsSpan(0, headerSize));
                            long packedLen = capSize - 8 - headerSize;
                            Require(packedLen >= 0, "Invalid GRP WAV entry.");
                            byte[] packed = Bytes(s, capOff + 8 + headerSize, packedLen, max, ctx.CancellationToken);
                            if (packType == (byte)'A')
                                UnpackAudioA(packed, dst, headerSize, channels, ctx.CancellationToken);
                            else
                                UnpackAudioS(packed, dst, headerSize, channels, ctx.CancellationToken);
                            return dst;
                        };
                    }
                }
                else if (size > 12 && grab >= 9 && (hdr[4] & 0x0F) == 0x0F && hdr.AsSpan(5, 4).SequenceEqual("RIFF"u8))
                {
                    sawSignature = true;
                    uint unp = U32(hdr, 0);
                    unpacked = unp;
                    ext = ".wav";
                    long capOff = off, capSize = size;
                    decode = ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] src = Bytes(s, capOff + 4, capSize - 4, max, ctx.CancellationToken);
                        return Wave2.Lzss(src, Size(unp, max), fill: 0, initPos: 0xFEE, ctx.CancellationToken);
                    };
                }
                else
                {
                    string detected = Wave2.DetectExt(hdr.AsSpan(0, grab));
                    if (detected != ".bin")
                    {
                        ext = detected;
                        sawSignature = true;
                    }
                    else if ((U32(hdr, 0) & 0xFFFF) == 0xFBFF)
                    {
                        ext = ".mp3";
                        sawSignature = true;
                    }
                    else if (size > 0x16 && IsRawAudioEntry(s, off, size))
                    {
                        ext = ".wav";
                        sawSignature = true;
                    }
                }
            }

            list.Add(new Item($"{stem}#{idx:D4}{ext}", itemOff, itemSize, unpacked, decode));
        }

        if (!sawSignature && !(exactEnd && count >= 2))
            return false;

        items = list;
        return true;
    }

    private static bool IsRawAudioEntry(IBinarySource s, long off, long size)
    {
        uint sig = s.ReadUInt32LE(off);
        if (sig is not (0x010001u or 0x020001u)) return false;
        if (s.ReadUInt16LE(off + 0x10) != 0) return false;
        return 0x16L + s.ReadUInt32LE(off + 0x12) == size;
    }

    internal static int UnpackTpw(ReadOnlySpan<byte> input, byte[] output, CancellationToken ct)
    {
        Require(input.Length >= 10, "Truncated TPW header.");
        int baseOff = U16(input, 8);
        Span<int> offsets = [baseOff, baseOff * 2, baseOff * 3, baseOff * 4];
        int src = 10;
        int dst = 0;

        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            byte ctl = input[src++];
            if (ctl == 0) break;
            int remaining = output.Length - dst;
            if (ctl < 0x40)
            {
                int count = Math.Min(ctl, remaining);
                Require(src + count <= input.Length, "Truncated TPW literal run.");
                input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
            else if (ctl <= 0x6F)
            {
                int count;
                if (ctl == 0x6F)
                {
                    Require(src + 2 <= input.Length, "Truncated TPW fill length.");
                    count = U16(input, src);
                    src += 2;
                }
                else count = ctl - 0x3D;
                Require(src < input.Length, "Truncated TPW fill value.");
                byte v = input[src++];
                count = Math.Min(count, remaining);
                output.AsSpan(dst, count).Fill(v);
                dst += count;
            }
            else if (ctl <= 0x9F)
            {
                int count;
                if (ctl == 0x9F)
                {
                    Require(src + 2 <= input.Length, "Truncated TPW pair length.");
                    count = U16(input, src);
                    src += 2;
                }
                else count = ctl - 0x6E;
                int lit = Math.Min(2, remaining);
                Require(src + lit <= input.Length, "Truncated TPW pair bytes.");
                input.Slice(src, lit).CopyTo(output.AsSpan(dst, lit));
                src += lit;
                dst += lit;
                count--;
                if (count > 0 && remaining > 2)
                {
                    int rep = Math.Min(count * 2, remaining - 2);
                    Wave7Batch1Helper.CopyOverlapped(output, dst - 2, dst, rep);
                    dst += rep;
                }
            }
            else if (ctl <= 0xBF)
            {
                int count;
                if (ctl == 0xBF)
                {
                    Require(src + 2 <= input.Length, "Truncated TPW triple length.");
                    count = U16(input, src);
                    src += 2;
                }
                else count = ctl - 0x9E;
                int lit = Math.Min(3, remaining);
                Require(src + lit <= input.Length, "Truncated TPW triple bytes.");
                input.Slice(src, lit).CopyTo(output.AsSpan(dst, lit));
                src += lit;
                dst += lit;
                count--;
                if (count > 0 && remaining > 3)
                {
                    int rep = Math.Min(count * 3, remaining - 3);
                    Wave7Batch1Helper.CopyOverlapped(output, dst - 3, dst, rep);
                    dst += rep;
                }
            }
            else
            {
                int count = Math.Min((ctl & 0x3F) + 3, remaining);
                Require(src < input.Length, "Truncated TPW backref offset.");
                int b = input[src++];
                int delta = (b & 0x3F) - offsets[b >> 6];
                Wave7Batch1Helper.CopyOverlapped(output, dst + delta, dst, count);
                dst += count;
            }
        }
        return dst;
    }

    private static void UnpackHdj(byte[] src, byte[] output, CancellationToken ct)
    {
        if (TryUnpackHdj(src, output, bodVariant: false, ct)) return;
        Array.Clear(output);
        Require(TryUnpackHdj(src, output, bodVariant: true, ct), "Invalid GRP HDJ stream.");
    }

    private static bool TryUnpackHdj(byte[] src, byte[] output, bool bodVariant, CancellationToken ct)
    {
        var bits = new GrpBitReader(src);
        int dst = 0;
        int wordCount = 0;
        int byteCount = 0;
        uint nextByte = 0;
        uint nextWord = 0;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (bits.GetBits(1) != 0)
            {
                int count;
                bool longCount;
                int offset;
                if (bits.GetBits(1) != 0)
                {
                    if (wordCount == 0)
                    {
                        if (!bits.TryReadUInt32(out nextWord)) return false;
                        wordCount = 2;
                    }
                    count = (int)((nextWord >> 13) & 7) + 3;
                    offset = unchecked((int)(nextWord | 0xFFFFE000u));
                    nextWord >>= 16;
                    wordCount--;
                    longCount = count == 10;
                }
                else
                {
                    count = 0;
                    if (!bodVariant) count = bits.GetBits(2);
                    if (byteCount == 0)
                    {
                        if (!bits.TryReadUInt32(out nextByte)) return false;
                        byteCount = 4;
                    }
                    if (bodVariant) count = bits.GetBits(2);
                    count += 2;
                    longCount = count == 5;
                    offset = unchecked((int)(nextByte | 0xFFFFFF00u));
                    nextByte >>= 8;
                    byteCount--;
                }
                if (longCount)
                {
                    int n = 0;
                    while (bits.GetBits(1) != 0)
                    {
                        if (++n > 30) return false;
                    }
                    if (n != 0) count += bits.GetBits(n) + 1;
                }
                int back = dst + offset;
                if (back < 0 || back >= dst || dst + count > output.Length) return false;
                for (int i = 0; i < count; i++)
                    output[dst + i] = output[back + i];
                dst += count;
            }
            else
            {
                if (byteCount == 0)
                {
                    if (!bits.TryReadUInt32(out nextByte)) return false;
                    byteCount = 4;
                }
                output[dst++] = (byte)nextByte;
                nextByte >>= 8;
                byteCount--;
            }
        }
        return true;
    }

    private static void UnpackAudioA(byte[] src, byte[] output, int dstStart, int channels, CancellationToken ct)
    {
        var bits = new GrpBitReader(src);
        if (channels != 1) bits.Skip((channels - 1) * 4);
        int step = channels * 2;
        int dst = dstStart;
        for (int ch = 0; ch < channels; ch++)
        {
            bits.ResetBits();
            int pos = dst;
            while (pos + 1 < output.Length)
            {
                if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                short word = unchecked((short)(bits.GetBits(10) << 6));
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(pos, 2), word);
                pos += step;
            }
            dst += 2;
        }
    }

    private static void UnpackAudioS(byte[] src, byte[] output, int dstStart, int channels, CancellationToken ct)
    {
        if (TryUnpackAudioSv2(src, output, dstStart, channels, ct)) return;
        TryUnpackAudioSv1(src, output, dstStart, ct);
    }

    private static bool TryUnpackAudioSv2(byte[] src, byte[] output, int dstStart, int channels, CancellationToken ct)
    {
        try
        {
            var bits = new GrpBitReader(src);
            if (channels != 1) bits.Skip((channels - 1) * 4);
            int step = channels * 2;
            int dst = dstStart;
            for (int ch = 0; ch < channels; ch++)
            {
                bits.ResetBits();
                int pos = dst;
                short lastWord = 0;
                while (pos + 1 < output.Length)
                {
                    if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                    int word;
                    if (bits.GetBits(1) != 0)
                    {
                        if (bits.GetBits(1) != 0)
                        {
                            word = bits.GetBits(10) << 6;
                        }
                        else
                        {
                            int repeat;
                            if (bits.GetBits(1) != 0)
                            {
                                int bitLen = 0;
                                do
                                {
                                    if (++bitLen > 24) return false;
                                } while (bits.GetBits(1) != 0);
                                repeat = bits.GetBits(bitLen) + 4;
                            }
                            else
                            {
                                repeat = bits.GetBits(2);
                            }
                            word = 0;
                            while (repeat-- > 0 && pos + 1 < output.Length)
                            {
                                output[pos] = 0;
                                output[pos + 1] = 0;
                                pos += step;
                            }
                        }
                    }
                    else
                    {
                        int adjust = (short)(bits.GetBits(5) << 11) >> 5;
                        word = lastWord + adjust;
                    }
                    if (pos + 1 >= output.Length) break;
                    lastWord = unchecked((short)word);
                    BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(pos, 2), lastWord);
                    pos += step;
                }
                dst += 2;
            }
            return bits.AtEnd;
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return false;
        }
    }

    private static void TryUnpackAudioSv1(byte[] src, byte[] output, int dstStart, CancellationToken ct)
    {
        var bits = new GrpBitReader(src);
        int dst = dstStart;
        short lastWord = 0;
        while (dst + 1 < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int word;
            if (bits.GetBits(1) != 0)
            {
                word = bits.GetBits(1) != 0 ? bits.GetBits(10) << 6 : 0;
            }
            else
            {
                int adjust = bits.GetBits(5) << 6;
                if ((adjust & 0x400) != 0) adjust = -(adjust & 0x3FF);
                word = lastWord + adjust;
            }
            lastWord = unchecked((short)word);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), lastWord);
            dst += 2;
        }
    }

    private sealed class GrpBitReader(byte[] data)
    {
        private int _pos;
        private uint _bits;
        private int _cached;

        public bool AtEnd => _pos >= data.Length;
        public void ResetBits() => _cached = 0;
        public void Skip(int bytes) => _pos = Math.Min(data.Length, _pos + bytes);

        public bool TryReadUInt32(out uint value)
        {
            if (_pos + 4 > data.Length) { value = 0; return false; }
            value = U32(data, _pos);
            _pos += 4;
            return true;
        }

        private uint ReadUInt32OrPad()
        {
            if (_pos + 4 <= data.Length)
            {
                uint v = U32(data, _pos);
                _pos += 4;
                return v;
            }
            Require(_pos < data.Length, "Unexpected end of GRP bitstream.");
            uint r = 0;
            int shift = 0;
            while (_pos < data.Length)
            {
                r |= (uint)data[_pos++] << shift;
                shift += 8;
            }
            return r;
        }

        public int GetBits(int count)
        {
            if (_cached == 0)
            {
                _bits = ReadUInt32OrPad();
                _cached = 32;
            }
            uint val;
            if (_cached < count)
            {
                uint next = ReadUInt32OrPad();
                val = (_bits | (next >> _cached)) >> (32 - count);
                _bits = next << (count - _cached);
                _cached = 32 - (count - _cached);
            }
            else
            {
                val = _bits >> (32 - count);
                _bits <<= count;
                _cached -= count;
            }
            return (int)val;
        }
    }
}
