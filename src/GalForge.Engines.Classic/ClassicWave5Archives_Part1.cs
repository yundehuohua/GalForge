// Format references (MIT): GARbro / GARbro-Mod ArcFormats for CRI AFS, AliceSoft ALK/AAR,
// Crowd PCK/PKWV, Circus PCK, RealLive KOE/SEEN, MAGES FARC/GPDA/ARC20, CatSystem2 ZT,
// CMVS CPZ1/CPZ2/CPZ3, KaGuYa LIN2/AF01/UF01, Liar-soft LWG, and Silky's IFLS.
using System.Numerics;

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

// 1. CRIWARE AFS
public sealed class CriAfsArchiveFormat() : ClassicArchive("archive.cri.afs", "CRIWARE AFS", "CRIWARE", ".afs")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "AFS\0"u8) && !Magic(s, "AFS "u8)) return false;
        long count = s.ReadUInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount || 8L + count * 8L > s.Length) return false;
        long off = s.ReadUInt32LE(8), size = s.ReadUInt32LE(12);
        return off >= 8L + count * 8L && off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 8, c.Limits.MaxIndexBytes);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem)) stem = "afs";
        var entries = new (long Offset, long Size)[count];
        for (int i = 0; i < count; i++)
        {
            long off = U32(table, i * 8);
            long size = U32(table, i * 8 + 4);
            Bounds(off, size, s.Length);
            entries[i] = (off, size);
        }

        string[]? names = TryReadNameTable(s, entries[^1].Offset + entries[^1].Size, count, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            var (off, size) = entries[i];
            string entryName;
            if (names is not null)
            {
                entryName = names[i];
            }
            else
            {
                string ext = size >= 2 ? Wave2.DetectExt(Wave5Shared.ReadRawPrefixOrSniff(s, off, size)) : ".bin";
                entryName = $"{stem}#{i:D4}{ext}";
            }
            yield return new(entryName, off, size);
        }
    }

    private static string[]? TryReadNameTable(IBinarySource s, long lastEnd, int count, long maxIndexBytes)
    {
        long aligned = (lastEnd + 0x7FFL) & ~0x7FFL;
        long tableSize = (long)count * 0x30L;
        if (aligned < 0 || tableSize > maxIndexBytes || aligned + tableSize > s.Length) return null;
        byte[] data = Bytes(s, aligned, tableSize, maxIndexBytes);
        var names = new string[count];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string entryName = NameLenient(data.AsSpan(i * 0x30, 0x20));
            if (!Wave5Shared.IsCleanRelativeName(entryName)) return null;
            if (!used.Add(entryName)) entryName = $"{i:D4}_{entryName}";
            names[i] = entryName;
        }
        return names;
    }
}

// 2. AliceSoft ALK0
public sealed class AliceAlkArchiveFormat() : ClassicArchive("archive.alicesoft.alk", "AliceSoft ALK", "AliceSoft", ".alk")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 8 || !Magic(s, "ALK0"u8)) return false;
        long count = s.ReadUInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount && 8L + count * 8L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 8, c.Limits.MaxIndexBytes);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem)) stem = "alk";
        for (int i = 0; i < count; i++)
        {
            long off = U32(table, i * 8);
            long size = U32(table, i * 8 + 4);
            if (size == 0) continue;
            Bounds(off, size, s.Length);
            string ext = Wave2.DetectExt(Wave5Shared.ReadRawPrefixOrSniff(s, off, size));
            yield return new($"{stem}#{i:D4}{ext}", off, size);
        }
    }
}

// 3. AliceSoft AAR
public sealed class AliceAarArchiveFormat() : ClassicArchive("archive.alicesoft.aar", "AliceSoft AAR", "AliceSoft", ".aar", ".red")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 12 || !Magic(s, "AAR\0"u8)) return false;
        long count = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        long pos = 0xC;
        byte[] hdr = new byte[12];
        var nameBuf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 12, s.Length);
            s.ReadExactlyAt(pos, hdr);
            pos += 12;
            long off = U32(hdr, 0);
            long size = U32(hdr, 4);
            nameBuf.Clear();
            while (pos < s.Length)
            {
                byte b = s.ReadUInt8(pos++);
                if (b == 0) break;
                nameBuf.Add(b);
                Require(nameBuf.Count <= 512, "AAR entry name too long.");
            }
            string entryName = NameLenient(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nameBuf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid AAR entry name.");
            Bounds(off, size, s.Length);
            if (size >= 16 && Magic(s, "ZLB\0"u8, off))
            {
                // Read ZLB lengths relative to entry.Offset (not archive header offsets 8/12).
                long unpacked = s.ReadUInt32LE(off + 8);
                long packed = s.ReadUInt32LE(off + 12);
                Bounds(off + 16, packed, off + size);
                long capturedOff = off + 16, capturedPacked = packed, capturedUnpacked = unpacked;
                yield return new(entryName, off, size, capturedUnpacked, ctx =>
                    Inflate(Bytes(s, capturedOff, capturedPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                        capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true));
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// 4. Crowd PCK
public sealed class CrowdPckArchiveFormat() : ClassicArchive("archive.crowd.pck", "Crowd PCK", "Crowd", ".pck")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 20 || l.MaxProbeBytes < 16) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableSize = (long)count * 12;
        if (4 + tableSize >= s.Length || tableSize > l.MaxIndexBytes) return false;
        long firstOff = s.ReadUInt32LE(8), firstSize = s.ReadUInt32LE(12);
        return firstOff >= 4 + tableSize && firstOff + firstSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long tableSize = checked((long)count * 12);
        byte[] table = Bytes(s, 4, tableSize, c.Limits.MaxIndexBytes);
        var entries = new (long Offset, long Size)[count];
        for (int i = 0; i < count; i++)
        {
            long off = U32(table, i * 12 + 4);
            long size = U32(table, i * 12 + 8);
            Require(off >= 4 + tableSize, "Crowd PCK entry overlaps index.");
            Bounds(off, size, s.Length);
            entries[i] = (off, size);
        }

        long namePos = 4 + tableSize;
        var buf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            buf.Clear();
            while (namePos < s.Length && buf.Count < 260)
            {
                byte b = s.ReadUInt8(namePos++);
                if (b == 0) break;
                buf.Add(b);
            }
            Require(buf.Count is > 0 and < 260, "Invalid Crowd PCK entry name.");
            string entryName = Sjis.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Crowd PCK entry name.");
            yield return new(entryName, entries[i].Offset, entries[i].Size);
        }
    }
}

// 5. Crowd PKWV
public sealed class CrowdPkwvArchiveFormat() : ClassicArchive("archive.crowd.pkwv", "Crowd PKWV", "Crowd", ".pck")
{
    private readonly record struct WaveFmt(ushort Tag, ushort Channels, uint Rate, uint AvgBps, ushort Bits, ushort Align);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 0x14 + 0x18 || l.MaxProbeBytes < 8 || !Magic(s, "PKWV"u8)) return false;
        int fmtCount = s.ReadUInt16LE(4);
        int count = s.ReadUInt16LE(6);
        long baseOff = 8L + fmtCount * 0x14L + count * 0x18L;
        return fmtCount > 0 && count > 0 && count <= l.MaxEntryCount && baseOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int fmtCount = s.ReadUInt16LE(4);
        int count = Size(s.ReadUInt16LE(6), c.Limits.MaxEntryCount);
        long fmtsLen = checked((long)fmtCount * 0x14);
        long entsLen = checked((long)count * 0x18);
        long baseOff = 8L + fmtsLen + entsLen;
        byte[] fmtsRaw = Bytes(s, 8, fmtsLen, c.Limits.MaxIndexBytes);
        byte[] entsRaw = Bytes(s, 8 + fmtsLen, entsLen, c.Limits.MaxIndexBytes);
        var formats = new WaveFmt[fmtCount];
        for (int i = 0; i < fmtCount; i++)
        {
            int p = i * 0x14;
            formats[i] = new WaveFmt(
                (ushort)U16(fmtsRaw, p),
                (ushort)U16(fmtsRaw, p + 2),
                U32(fmtsRaw, p + 4),
                U32(fmtsRaw, p + 8),
                (ushort)U16(fmtsRaw, p + 12),
                (ushort)U16(fmtsRaw, p + 14));
        }

        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            int fmtIdx = U16(entsRaw, p);
            Require(fmtIdx < formats.Length, "Invalid PKWV format index.");
            string entryName = Name(entsRaw.AsSpan(p + 2, 10)) + ".wav";
            long size = U32(entsRaw, p + 0x0C);
            long rel = Wave2.I64(entsRaw, p + 0x10);
            Require(rel >= 0, "Invalid PKWV entry offset.");
            long abs = checked(baseOff + rel);
            Bounds(abs, size, s.Length);
            WaveFmt fmt = formats[fmtIdx];
            yield return new(entryName, abs, size, checked(size + 44), ctx =>
            {
                int pcmLen = Size(size, ctx.Limits.MaxMemoryCacheBytes - 44);
                byte[] wav = new byte[44 + pcmLen];
                "RIFF"u8.CopyTo(wav);
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), checked((uint)(36 + pcmLen)));
                "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 16);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), fmt.Tag);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), fmt.Channels);
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24), fmt.Rate);
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28), fmt.AvgBps);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), fmt.Align);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), fmt.Bits);
                "data"u8.CopyTo(wav.AsSpan(36));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), (uint)pcmLen);
                s.ReadExactlyAt(abs, wav.AsSpan(44, pcmLen));
                return wav;
            });
        }
    }
}

// 6. Circus PCK
public sealed class CircusPckArchiveFormat() : ClassicArchive("archive.circus.pck", "Circus PCK", "Circus", ".pck", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 4 + 0x48 || l.MaxProbeBytes < 8) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x48 + 4;
        if (indexSize > s.Length || indexSize > l.MaxIndexBytes) return false;
        long firstOff = s.ReadUInt32LE(4);
        long tableStart = 4L + count * 8L;
        return firstOff >= indexSize && firstOff < s.Length && firstOff == s.ReadUInt32LE(tableStart + 0x38);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long tableStart = 4L + (long)count * 8L;
        byte[] table = Bytes(s, tableStart, (long)count * 0x40, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x40;
            string entryName = NameLenient(table.AsSpan(p, 0x38));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Circus PCK name.");
            long off = U32(table, p + 0x38), size = U32(table, p + 0x3C);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// 7. RealLive KOE
public sealed class RealLiveKoeArchiveFormat() : ClassicArchive("archive.reallive.koe", "RealLive KOE", "RealLive", ".koe")
{
    private static readonly ushort[] SampleTable =
    [
        0x8000, 0x81FF, 0x83F9, 0x85EF, 0x87E1, 0x89CF, 0x8BB9, 0x8D9F,
        0x8F81, 0x915F, 0x9339, 0x950F, 0x96E1, 0x98AF, 0x9A79, 0x9C3F,
        0x9E01, 0x9FBF, 0xA179, 0xA32F, 0xA4E1, 0xA68F, 0xA839, 0xA9DF,
        0xAB81, 0xAD1F, 0xAEB9, 0xB04F, 0xB1E1, 0xB36F, 0xB4F9, 0xB67F,
        0xB801, 0xB97F, 0xBAF9, 0xBC6F, 0xBDE1, 0xBF4F, 0xC0B9, 0xC21F,
        0xC381, 0xC4DF, 0xC639, 0xC78F, 0xC8E1, 0xCA2F, 0xCB79, 0xCCBF,
        0xCE01, 0xCF3F, 0xD079, 0xD1AF, 0xD2E1, 0xD40F, 0xD539, 0xD65F,
        0xD781, 0xD89F, 0xD9B9, 0xDACF, 0xDBE1, 0xDCEF, 0xDDF9, 0xDEFF,
        0xE001, 0xE0FF, 0xE1F9, 0xE2EF, 0xE3E1, 0xE4CF, 0xE5B9, 0xE69F,
        0xE781, 0xE85F, 0xE939, 0xEA0F, 0xEAE1, 0xEBAF, 0xEC79, 0xED3F,
        0xEE01, 0xEEBF, 0xEF79, 0xF02F, 0xF0E1, 0xF18F, 0xF239, 0xF2DF,
        0xF381, 0xF41F, 0xF4B9, 0xF54F, 0xF5E1, 0xF66F, 0xF6F9, 0xF77F,
        0xF801, 0xF87F, 0xF8F9, 0xF96F, 0xF9E1, 0xFA4F, 0xFAB9, 0xFB1F,
        0xFB81, 0xFBDF, 0xFC39, 0xFC8F, 0xFCE1, 0xFD2F, 0xFD79, 0xFDBF,
        0xFE01, 0xFE3F, 0xFE79, 0xFEAF, 0xFEE1, 0xFF0F, 0xFF39, 0xFF5F,
        0xFF81, 0xFF9F, 0xFFB9, 0xFFCF, 0xFFE1, 0xFFEF, 0xFFF9, 0xFFFF,
        0x0000, 0x0001, 0x0007, 0x0011, 0x001F, 0x0031, 0x0047, 0x0061,
        0x007F, 0x00A1, 0x00C7, 0x00F1, 0x011F, 0x0151, 0x0187, 0x01C1,
        0x01FF, 0x0241, 0x0287, 0x02D1, 0x031F, 0x0371, 0x03C7, 0x0421,
        0x047F, 0x04E1, 0x0547, 0x05B1, 0x061F, 0x0691, 0x0707, 0x0781,
        0x07FF, 0x0881, 0x0907, 0x0991, 0x0A1F, 0x0AB1, 0x0B47, 0x0BE1,
        0x0C7F, 0x0D21, 0x0DC7, 0x0E71, 0x0F1F, 0x0FD1, 0x1087, 0x1141,
        0x11FF, 0x12C1, 0x1387, 0x1451, 0x151F, 0x15F1, 0x16C7, 0x17A1,
        0x187F, 0x1961, 0x1A47, 0x1B31, 0x1C1F, 0x1D11, 0x1E07, 0x1F01,
        0x1FFF, 0x2101, 0x2207, 0x2311, 0x241F, 0x2531, 0x2647, 0x2761,
        0x287F, 0x29A1, 0x2AC7, 0x2BF1, 0x2D1F, 0x2E51, 0x2F87, 0x30C1,
        0x31FF, 0x3341, 0x3487, 0x35D1, 0x371F, 0x3871, 0x39C7, 0x3B21,
        0x3C7F, 0x3DE1, 0x3F47, 0x40B1, 0x421F, 0x4391, 0x4507, 0x4681,
        0x47FF, 0x4981, 0x4B07, 0x4C91, 0x4E1F, 0x4FB1, 0x5147, 0x52E1,
        0x547F, 0x5621, 0x57C7, 0x5971, 0x5B1F, 0x5CD1, 0x5E87, 0x6041,
        0x61FF, 0x63C1, 0x6587, 0x6751, 0x691F, 0x6AF1, 0x6CC7, 0x6EA1,
        0x707F, 0x7261, 0x7447, 0x7631, 0x781F, 0x7A11, 0x7C07, 0x7FFF
    ];

    private static readonly byte[] AdjustTable =
    [
        0x00, 0xFF, 0x01, 0xFE, 0x02, 0xFD, 0x03, 0xFC, 0x04, 0xFB, 0x05, 0xFA, 0x06, 0xF9, 0x07, 0xF8,
        0x08, 0xF7, 0x09, 0xF6, 0x0A, 0xF5, 0x0B, 0xF4, 0x0C, 0xF3, 0x0D, 0xF2, 0x0E, 0xF1, 0x0F, 0xF0,
        0x10, 0xEF, 0x11, 0xEE, 0x12, 0xED, 0x13, 0xEC, 0x14, 0xEB, 0x15, 0xEA, 0x16, 0xE9, 0x17, 0xE8,
        0x18, 0xE7, 0x19, 0xE6, 0x1A, 0xE5, 0x1B, 0xE4, 0x1C, 0xE3, 0x1D, 0xE2, 0x1E, 0xE1, 0x1F, 0xE0,
        0x20, 0xDF, 0x21, 0xDE, 0x22, 0xDD, 0x23, 0xDC, 0x24, 0xDB, 0x25, 0xDA, 0x26, 0xD9, 0x27, 0xD8,
        0x28, 0xD7, 0x29, 0xD6, 0x2A, 0xD5, 0x2B, 0xD4, 0x2C, 0xD3, 0x2D, 0xD2, 0x2E, 0xD1, 0x2F, 0xD0,
        0x30, 0xCF, 0x31, 0xCE, 0x32, 0xCD, 0x33, 0xCC, 0x34, 0xCB, 0x35, 0xCA, 0x36, 0xC9, 0x37, 0xC8,
        0x38, 0xC7, 0x39, 0xC6, 0x3A, 0xC5, 0x3B, 0xC4, 0x3C, 0xC3, 0x3D, 0xC2, 0x3E, 0xC1, 0x3F, 0xC0,
        0x40, 0xBF, 0x41, 0xBE, 0x42, 0xBD, 0x43, 0xBC, 0x44, 0xBB, 0x45, 0xBA, 0x46, 0xB9, 0x47, 0xB8,
        0x48, 0xB7, 0x49, 0xB6, 0x4A, 0xB5, 0x4B, 0xB4, 0x4C, 0xB3, 0x4D, 0xB2, 0x4E, 0xB1, 0x4F, 0xB0,
        0x50, 0xAF, 0x51, 0xAE, 0x52, 0xAD, 0x53, 0xAC, 0x54, 0xAB, 0x55, 0xAA, 0x56, 0xA9, 0x57, 0xA8,
        0x58, 0xA7, 0x59, 0xA6, 0x5A, 0xA5, 0x5B, 0xA4, 0x5C, 0xA3, 0x5D, 0xA2, 0x5E, 0xA1, 0x5F, 0xA0,
        0x60, 0x9F, 0x61, 0x9E, 0x62, 0x9D, 0x63, 0x9C, 0x64, 0x9B, 0x65, 0x9A, 0x66, 0x99, 0x67, 0x98,
        0x68, 0x97, 0x69, 0x96, 0x6A, 0x95, 0x6B, 0x94, 0x6C, 0x93, 0x6D, 0x92, 0x6E, 0x91, 0x6F, 0x90,
        0x70, 0x8F, 0x71, 0x8E, 0x72, 0x8D, 0x73, 0x8C, 0x74, 0x8B, 0x75, 0x8A, 0x76, 0x89, 0x77, 0x88,
        0x78, 0x87, 0x79, 0x86, 0x7A, 0x85, 0x7B, 0x84, 0x7C, 0x83, 0x7D, 0x82, 0x7E, 0x81, 0x7F, 0x80
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 0x1C || !Magic(s, "KOEPAC\0"u8)) return false;
        int count = s.ReadInt32LE(0x10);
        return count > 0 && count <= l.MaxEntryCount && 0x20L + (long)count * 8L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        uint sampleRate = s.ReadUInt32LE(0x18);
        if (sampleRate == 0) sampleRate = 22050;
        byte[] table = Bytes(s, 0x20, (long)count * 8, c.Limits.MaxIndexBytes);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem)) stem = "koe";
        for (int i = 0; i < count; i++)
        {
            int p = i * 8;
            int id = U16(table, p);
            int chunks = U16(table, p + 2);
            long off = U32(table, p + 4);
            long tableBytes = checked((long)chunks * 2);
            Bounds(off, tableBytes, s.Length);
            long pcmBytes = checked((long)chunks * 0x1000);
            int capturedChunks = chunks;
            long capturedOff = off;
            yield return new($"{stem}#{id:D4}.wav", off, tableBytes, checked(44 + pcmBytes), ctx =>
                DecodeKoeEntry(s, capturedOff, capturedChunks, sampleRate, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken));
        }
    }

    private static byte[] DecodeKoeEntry(IBinarySource s, long offset, int chunkCount, uint sampleRate, long maxBytes, CancellationToken ct)
    {
        int pcmSize = Size(checked((long)chunkCount * 0x1000), maxBytes - 44);
        byte[] lenBytes = Bytes(s, offset, chunkCount * 2L, maxBytes, ct);
        long packedTotal = 0;
        var chunkLengths = new ushort[chunkCount];
        for (int i = 0; i < chunkCount; i++)
        {
            ushort cl = (ushort)U16(lenBytes, i * 2);
            chunkLengths[i] = cl;
            packedTotal += cl;
        }
        byte[] packed = Bytes(s, offset + chunkCount * 2L, packedTotal, maxBytes - pcmSize, ct);
        byte[] wav = new byte[44 + pcmSize];
        ClassicWavHelper.WritePcm16WavHeader(wav, sampleRate, 2, pcmSize);
        int src = 0, dst = 44;
        foreach (ushort chunkLen in chunkLengths)
        {
            ct.ThrowIfCancellationRequested();
            if (chunkLen == 0)
            {
                dst += 0x1000;
            }
            else if (chunkLen == 0x400)
            {
                Require(src + 0x400 <= packed.Length, "Truncated KOE chunk.");
                for (int i = 0; i < 0x400; i++)
                {
                    ushort sample = SampleTable[packed[src++]];
                    BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(dst, 2), sample);
                    BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(dst + 2, 2), sample);
                    dst += 4;
                }
            }
            else
            {
                byte cur = 0;
                int chunkEnd = src + chunkLen;
                Require(chunkEnd <= packed.Length, "Truncated KOE compressed chunk.");
                for (int i = 0; i < 0x400; i += 2)
                {
                    Require(src < chunkEnd, "Truncated KOE sample stream.");
                    byte bits = packed[src++];
                    if (((bits + 1) & 0xF) != 0)
                    {
                        cur = unchecked((byte)(cur - AdjustTable[bits & 0xF]));
                    }
                    else
                    {
                        Require(src < chunkEnd, "Truncated KOE escape byte.");
                        int idx = bits >> 4;
                        bits = packed[src++];
                        idx |= (bits << 4) & 0xF0;
                        cur = unchecked((byte)(cur - AdjustTable[idx]));
                    }
                    ushort sample = SampleTable[cur];
                    BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(dst, 2), sample);
                    BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(dst + 2, 2), sample);
                    dst += 4;

                    bits >>= 4;
                    if (((bits + 1) & 0xF) != 0)
                        cur = unchecked((byte)(cur - AdjustTable[bits & 0xF]));
                    else
                    {
                        Require(src < chunkEnd, "Truncated KOE escape byte.");
                        cur = unchecked((byte)(cur - AdjustTable[packed[src++]]));
                    }
                    sample = SampleTable[cur];
                    BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(dst, 2), sample);
                    BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(dst + 2, 2), sample);
                    dst += 4;
                }
                src = chunkEnd;
            }
        }
        return wav;
    }
}

// 8. RealLive SEEN (PACL)
public sealed class RealLiveSeenArchiveFormat() : ClassicArchive("archive.reallive.seen", "RealLive SEEN", "RealLive", ".txt")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x14 || !Magic(s, "PACL"u8)) return false;
        int count = s.ReadInt32LE(0x10);
        return count > 0 && count <= l.MaxEntryCount && 0x20L + (long)count * 0x20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x20, (long)count * 0x20, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x20;
            string entryName = NameLenient(table.AsSpan(p, 0x10));
            long off = U32(table, p + 0x10);
            long size = U32(table, p + 0x14);
            long unpacked = U32(table, p + 0x18);
            bool packed = U32(table, p + 0x1C) != 0;
            if (size == 0) continue;
            Bounds(off, size, s.Length);
            if (packed && size >= 16 && Magic(s, "PACK"u8, off))
            {
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, off, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return UnpackSeen(raw, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static byte[] UnpackSeen(byte[] input, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(I32(input, 8), maxBytes);
        byte[] output = new byte[outLen];
        int src = 0x10, dst = 0, bits = 0, mask = 0;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                Require(src < input.Length, "Truncated SEEN stream.");
                bits = input[src++];
                mask = 0x80;
            }
            if ((bits & mask) != 0)
            {
                Require(src < input.Length, "Truncated SEEN literal.");
                output[dst++] = input[src++];
            }
            else
            {
                Require(src + 2 <= input.Length, "Truncated SEEN match.");
                int token = U16(input, src);
                src += 2;
                int count = (token & 0xF) + 2;
                int offset = (token >> 4) + 1;
                Require(offset <= dst, "Invalid SEEN back-reference.");
                for (int k = 0; k < count && dst < outLen; k++)
                {
                    output[dst] = output[dst - offset];
                    dst++;
                }
            }
        }
        return output;
    }
}

// 9. MAGES FARC
public sealed class MagesFarcArchiveFormat() : ClassicArchive("archive.mages.farc", "MAGES FARC", "MAGES / 5pb.", ".dat", ".farc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 56 || l.MaxProbeBytes < 24 || !Magic(s, "FARC"u8)) return false;
        int count = s.ReadInt32LE(20);
        return count > 0 && count <= l.MaxEntryCount && 36L + (long)count * 20L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(20), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 36, (long)count * 20, c.Limits.MaxIndexBytes);
        long namesStart = 36L + (long)count * 20;
        var nameBuf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            int p = i * 20;
            long off = U32(table, p);
            long size = U32(table, p + 4);
            if (size == 0) continue;
            long namePos = checked(namesStart + U32(table, p + 16));
            Bounds(off, size, s.Length);
            nameBuf.Clear();
            while (namePos < s.Length && nameBuf.Count < 512)
            {
                byte b = s.ReadUInt8(namePos++);
                if (b == 0) break;
                nameBuf.Add(b);
            }
            string entryName = NameLenient(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nameBuf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FARC entry name.");
            yield return new(entryName, off, size);
        }
    }
}

// 10. MAGES GPDA
public sealed class MagesGpdaArchiveFormat() : ClassicArchive("archive.mages.gpda", "MAGES GPDA", "MAGES / 5pb.", ".dat", ".gpda")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 36 || l.MaxProbeBytes < 16 || !Magic(s, "GPDA"u8)) return false;
        int count = s.ReadInt32LE(0x0C);
        return count > 0 && count <= l.MaxEntryCount && 16L + (long)count * 16L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x0C), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 16, (long)count * 16, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 16;
            long off = U32(table, p);
            long size = U32(table, p + 8);
            long nameOff = U32(table, p + 12);
            Bounds(off, size, s.Length);
            Bounds(nameOff, 4, s.Length);
            uint nameLen = s.ReadUInt32LE(nameOff);
            Require(nameLen >= 1 && nameLen <= 512, "Invalid GPDA entry name length.");
            byte[] nameBytes = Bytes(s, nameOff + 4, nameLen, 512);
            string entryName = NameLenient(nameBytes);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid GPDA entry name.");
            yield return new(entryName, off, size);
        }
    }
}

// 11. MAGES ARC20
public sealed class MagesArc20ArchiveFormat() : ClassicArchive("archive.mages.arc20", "MAGES ARC20", "MAGES / 5pb.", ".arc", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 32 || l.MaxProbeBytes < 12 || !Magic(s, "ARC "u8)) return false;
        int count = s.ReadInt32LE(4);
        long fnEnd = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && fnEnd > 16L + count * 16L && fnEnd <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long fnEnd = s.ReadUInt32LE(8);
        byte[] table = Bytes(s, 16, (long)count * 16, c.Limits.MaxIndexBytes);
        var nameBuf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            int p = i * 16;
            long nameOff = U32(table, p);
            long off = (long)U32(table, p + 4) * 2048L;
            long size = U32(table, p + 8);
            Require(nameOff >= 16L + (long)count * 16L && nameOff < fnEnd, "Invalid ARC20 name offset.");
            Bounds(off, size, s.Length);
            nameBuf.Clear();
            while (nameOff < fnEnd && nameBuf.Count < 512)
            {
                byte b = s.ReadUInt8(nameOff++);
                if (b == 0) break;
                nameBuf.Add(b);
            }
            string entryName = NameLenient(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(nameBuf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid ARC20 entry name.");
            yield return new(entryName, off, size);
        }
    }
}

// 12. CatSystem2 ZT
public sealed class CatSystemZtArchiveFormat() : ClassicArchive("archive.catsystem2.zt", "CatSystem2 ZT", "CatSystem2", ".zt")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x11C || l.MaxProbeBytes < 0x11C) return false;
        uint entrySize = s.ReadUInt32LE(8);
        uint attr = s.ReadUInt32LE(0xC);
        return entrySize >= 0x110 && attr <= 1 && s.ReadUInt8(0x10) != 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        var queue = new Queue<(string Prefix, long Offset)>();
        var visited = new HashSet<long>();
        long offset = 0;
        string parent = string.Empty;
        Span<byte> hdr = stackalloc byte[0x11C];
        while (true)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(visited.Add(offset), "Cyclic ZT directory structure.");
            Bounds(offset, 0x11C, s.Length);
            s.ReadExactlyAt(offset, hdr);
            uint nextOff = U32(hdr, 0);
            uint childOff = U32(hdr, 4);
            uint entrySize = U32(hdr, 8);
            uint attr = U32(hdr, 0xC);
            Require(attr <= 1, "Invalid ZT node attribute.");
            Require(nextOff == 0 || 0xC + entrySize <= nextOff, "Invalid ZT node stride.");
            string nodeName = NameLenient(hdr.Slice(0x10, 0x104));
            Require(Wave5Shared.IsCleanRelativeName(nodeName), "Invalid ZT node name.");

            if (attr == 0)
            {
                uint packed = U32(hdr, 0x114);
                uint unpacked = U32(hdr, 0x118);
                Require(0x110u + packed == entrySize, "Invalid ZT entry payload size.");
                long dataOff = offset + 0x11C;
                Bounds(dataOff, packed, s.Length);
                string fullPath = string.IsNullOrEmpty(parent) ? nodeName : $"{parent}/{nodeName}";
                if (unpacked == 0)
                {
                    items.Add(new(fullPath, dataOff, packed, 0, _ => []));
                }
                else
                {
                    long capturedOff = dataOff, capturedPacked = packed, capturedUnpacked = unpacked;
                    items.Add(new(fullPath, capturedOff, capturedPacked, capturedUnpacked, ctx =>
                        Inflate(Bytes(s, capturedOff, capturedPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken),
                            capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true)));
                }
                Size(items.Count, c.Limits.MaxEntryCount);
            }
            else if (childOff != 0)
            {
                queue.Enqueue((string.IsNullOrEmpty(parent) ? nodeName : $"{parent}/{nodeName}", offset));
            }

            if (nextOff == 0)
            {
                if (queue.Count == 0) break;
                var (subName, dirOff) = queue.Dequeue();
                parent = subName;
                offset = dirOff;
                nextOff = s.ReadUInt32LE(offset + 4);
                Require(nextOff >= 0xC + s.ReadUInt32LE(offset + 8), "Invalid ZT child offset.");
            }
            offset = checked(offset + nextOff);
        }
        return items;
    }
}

// 13. CMVS CPZ1
public sealed class CmvsCpz1ArchiveFormat() : ClassicArchive("archive.cmvs.cpz1", "CMVS CPZ1", "CMVS / Purple Software", ".cpz")
{
    private static readonly byte[] DefaultKey =
    [
        0x92, 0xCD, 0x97, 0x90, 0x8C, 0xD7, 0x8C, 0xD5, 0x8B, 0x4B, 0x93, 0xFA, 0x9A, 0xD7, 0x8C, 0xBF,
        0x8C, 0xC9, 0x8C, 0xEB, 0x8D, 0x69, 0x8D, 0x8B, 0x8C, 0xD2, 0x8C, 0xD6, 0x8B, 0x6D, 0x8C, 0xE3,
        0x8C, 0xFB, 0x8C, 0xD0, 0x8C, 0xC8, 0x8C, 0xF0, 0x8B, 0xFE, 0x8C, 0xAA, 0x8C, 0xF4, 0x8B, 0x4B,
        0x9C, 0x58, 0x8C, 0xD3, 0x96, 0xC8, 0x8C, 0xCB, 0x8C, 0xCE, 0x8C, 0xF3, 0x8C, 0xD6, 0x8B, 0x52
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 12 || !Magic(s, "CPZ1"u8)) return false;
        int count = s.ReadInt32LE(4);
        long indexSize = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && indexSize >= 0x1C && 0x10L + indexSize <= s.Length;
    }

    private static void Decrypt(byte[] data)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = unchecked((byte)((data[i] ^ DefaultKey[i & 0x3F]) - 0x6C));
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes);
        Decrypt(index);
        long baseOff = 0x10L + indexSize;
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x19 <= index.Length, "Truncated CPZ1 index.");
            int entrySize = I32(index, p);
            Require(entrySize > 0x18 && p + entrySize <= index.Length, "Invalid CPZ1 entry size.");
            long size = U32(index, p + 4);
            long off = checked(baseOff + U32(index, p + 8));
            Bounds(off, size, s.Length);
            string entryName = NameLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid CPZ1 entry name.");
            long capturedOff = off, capturedSize = size;
            yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data);
                return data.Length >= 0x30 && data.AsSpan(0, 4).SequenceEqual("PSS0"u8)
                    ? CmvsCpzArchiveFormat.UnpackPss0Lzss(data, ctx.Limits.MaxMemoryCacheBytes)
                    : data;
            });
            p += entrySize;
        }
    }
}

// 14. CMVS CPZ2
public sealed class CmvsCpz2ArchiveFormat() : ClassicArchive("archive.cmvs.cpz2", "CMVS CPZ2", "CMVS / Purple Software", ".cpz")
{
    private static readonly uint[] EncryptionTable =
    [
        0x3A68CDBFu, 0xD3C3A711u, 0x8414876Eu, 0x657BEFDBu, 0xCDD7C125u, 0x09328580u, 0x288FFEDDu, 0x99EBF13Au,
        0x5A471F95u, 0x1EA3F4F1u, 0xF4FF524Eu, 0xD358E8A9u, 0xC5B71015u, 0xA913046Fu, 0x2D6FD2BDu, 0x68C8BE19u
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x14 || !Magic(s, "CPZ2"u8)) return false;
        int count = (int)(s.ReadUInt32LE(4) ^ 0xE47C59F3u);
        long indexSize = s.ReadUInt32LE(8) ^ 0x3F71DE2Au;
        return count > 0 && count <= l.MaxEntryCount && indexSize >= 0x1C && 0x14L + indexSize <= s.Length;
    }

    private static void Decrypt(byte[] data, uint key)
    {
        int shift = 5;
        uint k = key;
        for (int i = 0; i < 8; i++)
        {
            shift ^= (int)(k & 0xF);
            k >>= 4;
        }
        shift += 8;
        int tp = 0;
        int pos = 0;
        for (int words = data.Length >> 2; words > 0; words--, pos += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            uint t = unchecked((v ^ (EncryptionTable[tp++ & 0xF] + key)) - 0x15C3E7u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), BitOperations.RotateRight(t, shift));
        }
        int byteShift = 0;
        for (int rem = data.Length & 3; rem > 0; rem--, pos++)
        {
            data[pos] = unchecked((byte)((data[pos] ^ ((EncryptionTable[tp++ & 0xF] + key) >> byteShift)) + 0x37));
            byteShift += 4;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size((int)(s.ReadUInt32LE(4) ^ 0xE47C59F3u), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8) ^ 0x3F71DE2Au, c.Limits.MaxIndexBytes);
        uint key = s.ReadUInt32LE(0x10) ^ 0x40DE832Cu;
        byte[] index = Bytes(s, 0x14, indexSize, c.Limits.MaxIndexBytes);
        Decrypt(index, key);
        long baseOff = 0x14L + indexSize;
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x19 <= index.Length, "Truncated CPZ2 index.");
            int entrySize = I32(index, p);
            Require(entrySize > 0x18 && p + entrySize <= index.Length, "Invalid CPZ2 entry size.");
            long size = U32(index, p + 4);
            long off = checked(baseOff + U32(index, p + 8));
            uint entryKey = U32(index, p + 0x14) ^ 0x796C3AFDu;
            Bounds(off, size, s.Length);
            string entryName = NameLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid CPZ2 entry name.");
            long capturedOff = off, capturedSize = size;
            yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, entryKey);
                return data.Length >= 0x30 && data.AsSpan(0, 4).SequenceEqual("PSS0"u8)
                    ? CmvsCpzArchiveFormat.UnpackPss0Lzss(data, ctx.Limits.MaxMemoryCacheBytes)
                    : data;
            });
            p += entrySize;
        }
    }
}

// 15. CMVS CPZ3
public sealed class CmvsCpz3ArchiveFormat() : ClassicArchive("archive.cmvs.cpz3", "CMVS CPZ3", "CMVS / Purple Software", ".cpz")
{
    private static readonly uint[] EncryptionTable =
    [
        0x4D0D4A5Eu, 0xB3ABF3E1u, 0x3C37336Du, 0x86C3F5F3u, 0x7D4F9B89u, 0x58D7DE11u, 0x6367778Du, 0xA5F34629u,
        0x067FA4B5u, 0xED0AE742u, 0xB19450CCu, 0xE7204A5Au, 0xD9AF04F5u, 0x5D3B687Fu, 0xC1C7A6FDu, 0xFC502289u
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x14 || !Magic(s, "CPZ3"u8)) return false;
        int count = (int)(s.ReadUInt32LE(4) ^ 0x5E9C4F37u);
        long indexSize = s.ReadUInt32LE(8) ^ 0xF32AED17u;
        return count > 0 && count <= l.MaxEntryCount && indexSize >= 0x1C && 0x14L + indexSize <= s.Length;
    }

    private static void Decrypt(byte[] data, uint key)
    {
        int shift = 0;
        uint k = key;
        for (int i = 0; i < 8; i++)
        {
            shift ^= (int)(k & 0xF);
            k >>= 4;
        }
        shift ^= 0xD;
        shift += 8;
        int tp = 3;
        int pos = 0;
        for (int words = data.Length >> 2; words > 0; words--, pos += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            uint t = unchecked((v ^ (EncryptionTable[tp++ & 0xF] + key)) + 0x6E58A5C2u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), BitOperations.RotateLeft(t, shift));
        }
        for (int rem = data.Length & 3; rem > 0; rem--, pos++)
            data[pos] = unchecked((byte)((data[pos] ^ ((EncryptionTable[tp++ & 0xF] + key) >> (rem * 4))) + 0x52));
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size((int)(s.ReadUInt32LE(4) ^ 0x5E9C4F37u), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8) ^ 0xF32AED17u, c.Limits.MaxIndexBytes);
        uint key = s.ReadUInt32LE(0x10) ^ 0xA62978E4u;
        byte[] index = Bytes(s, 0x14, indexSize, c.Limits.MaxIndexBytes);
        Decrypt(index, key);
        long baseOff = 0x14L + indexSize;
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x19 <= index.Length, "Truncated CPZ3 index.");
            int entrySize = I32(index, p);
            Require(entrySize > 0x18 && p + entrySize <= index.Length, "Invalid CPZ3 entry size.");
            long size = U32(index, p + 4);
            long off = checked(baseOff + U32(index, p + 8));
            uint entryKey = U32(index, p + 0x14) ^ 0xC7F5DA63u;
            Bounds(off, size, s.Length);
            string entryName = NameLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid CPZ3 entry name.");
            long capturedOff = off, capturedSize = size;
            yield return new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] data = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt(data, entryKey);
                if (data.Length > 0x30 && data.AsSpan(0, 4).SequenceEqual("PS2A"u8))
                    return CmvsCpzArchiveFormat.UnpackPs2(data, ctx.Limits.MaxMemoryCacheBytes);
                if (data.Length > 0x40 && data.AsSpan(0, 4).SequenceEqual("PB3B"u8))
                    CmvsCpzArchiveFormat.DecryptPb3(data);
                return data;
            });
            p += entrySize;
        }
    }
}

// 16. KaGuYa LIN2
public sealed class KaguyaLin2ArchiveFormat() : ClassicArchive("archive.kaguya.lin2", "KaGuYa LIN2", "KaGuYa", ".arc", ".lin2")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 8 || !Magic(s, "LIN2"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long pos = 8;
        byte[] meta = new byte[10];
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 2, s.Length);
            int nameLen = s.ReadUInt16LE(pos);
            Require(nameLen > 0 && nameLen <= 512, "Invalid LIN2 name length.");
            byte[] nameBytes = Bytes(s, pos + 2, nameLen, 512);
            for (int j = 0; j < nameBytes.Length; j++) nameBytes[j] ^= 0xFF;
            string entryName = NameLenient(nameBytes);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid LIN2 entry name.");
            pos += 2 + nameLen;
            Bounds(pos, 10, s.Length);
            s.ReadExactlyAt(pos, meta);
            pos += 10;
            long off = U32(meta, 0);
            long size = U32(meta, 4);
            int type = BinaryPrimitives.ReadInt16LittleEndian(meta.AsSpan(8));
            Bounds(off, size, s.Length);
            if (type == 1 && size >= 4)
            {
                long unpacked = s.ReadUInt32LE(off);
                long capturedOff = off, capturedSize = size;
                yield return new(entryName, capturedOff, capturedSize, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff + 4, capturedSize - 4, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return UnpackLin2Lzss(raw, (int)unpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }

    private static byte[] UnpackLin2Lzss(byte[] input, int unpackedSize, long maxBytes, CancellationToken ct)
    {
        int outLen = Size(unpackedSize, maxBytes);
        byte[] output = new byte[outLen];
        byte[] frame = new byte[0x100];
        int framePos = 0xEF, src = 0, dst = 0, ctl = 0, bit = 0, prevCount = -1;
        while (dst < outLen)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            bit >>= 1;
            if (bit == 0)
            {
                if (src >= input.Length) break;
                ctl = input[src++];
                bit = 0x80;
            }
            if ((ctl & bit) != 0)
            {
                Require(src < input.Length, "Truncated LIN2 literal.");
                byte v = input[src++];
                frame[framePos++ & 0xFF] = v;
                output[dst++] = v;
            }
            else
            {
                Require(src < input.Length, "Truncated LIN2 offset.");
                int off = input[src++];
                int count;
                if (prevCount == -1)
                {
                    Require(src < input.Length, "Truncated LIN2 count.");
                    prevCount = input[src++];
                    count = prevCount & 0xF;
                }
                else
                {
                    count = prevCount >> 4;
                    prevCount = -1;
                }
                count += 2;
                for (int k = 0; k < count && dst < outLen; k++)
                {
                    byte v = frame[off++ & 0xFF];
                    frame[framePos++ & 0xFF] = v;
                    output[dst++] = v;
                }
            }
        }
        return output;
    }
}

// 17. KaGuYa AF01
public sealed class KaguyaAfArchiveFormat() : ClassicArchive("archive.kaguya.af01", "KaGuYa AF01", "KaGuYa", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 12 || !Magic(s, "AF01"u8)) return false;
        long idx = s.ReadUInt32LE(8);
        return idx < s.Length - 8;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = (long)s.ReadUInt32LE(8) + 8;
        long dataOff = 12;
        byte[] meta = new byte[10];
        while (pos < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            int nameLen = s.ReadInt32LE(pos);
            Require(nameLen > 0 && nameLen <= 0x100, "Invalid AF01 name length.");
            byte[] nameBytes = Bytes(s, pos + 4, nameLen, 0x100);
            for (int j = 0; j < nameBytes.Length; j++) nameBytes[j] ^= 0xFF;
            string entryName = NameLenient(nameBytes).TrimStart('\\', '/');
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid AF01 entry name.");
            pos += 4 + nameLen;
            Bounds(pos, 10, s.Length);
            s.ReadExactlyAt(pos, meta);
            pos += 10;
            bool packed = BinaryPrimitives.ReadInt16LittleEndian(meta) == 1;
            long size = U32(meta, 2);
            long unpacked = U32(meta, 6);
            dataOff = checked(dataOff + 4 + nameLen + 6);
            if (packed) dataOff = checked(dataOff + 4);
            else size = unpacked;
            Bounds(dataOff, size, s.Length);
            long capturedOff = dataOff, capturedSize = size, capturedUnpacked = unpacked;
            if (packed)
            {
                yield return new(entryName, capturedOff, capturedSize, capturedUnpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackLzssMsb12_4(raw, (int)capturedUnpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, capturedOff, capturedSize);
            }
            dataOff = checked(dataOff + size);
        }
    }
}

// 18. KaGuYa UF01
public sealed class KaguyaUfArchiveFormat() : ClassicArchive("archive.kaguya.uf01", "KaGuYa UF01", "KaGuYa", ".arc")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 8 || !Magic(s, "UF01"u8)) return false;
        long idx = s.ReadUInt32LE(4);
        return idx < s.Length - 4;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = (long)s.ReadUInt32LE(4) + 4;
        long dataOff = 8;
        byte[] meta = new byte[6];
        while (pos < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, s.Length);
            int nameLen = s.ReadInt32LE(pos);
            Require(nameLen > 0 && nameLen <= 0x100, "Invalid UF01 name length.");
            byte[] nameBytes = Bytes(s, pos + 4, nameLen, 0x100);
            for (int j = 0; j < nameBytes.Length; j++) nameBytes[j] ^= 0xFF;
            string entryName = NameLenient(nameBytes).TrimStart('\\', '/');
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid UF01 entry name.");
            pos += 4 + nameLen;
            Bounds(pos, 6, s.Length);
            s.ReadExactlyAt(pos, meta);
            pos += 6;
            bool packed = BinaryPrimitives.ReadInt16LittleEndian(meta) == 1;
            long size = U32(meta, 2);
            dataOff = checked(dataOff + 4 + nameLen + 6);
            Bounds(dataOff, size, s.Length);
            if (packed)
            {
                long headerOff = dataOff;
                Bounds(headerOff, 4, s.Length);
                long unpacked = s.ReadUInt32LE(headerOff);
                long payloadOff = headerOff + 4;
                Bounds(payloadOff, size, s.Length);
                yield return new(entryName, headerOff, size + 4, unpacked, ctx =>
                {
                    if (unpacked == 0) return [];
                    byte[] raw = Bytes(s, payloadOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackLzssMsb12_4(raw, (int)unpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
                dataOff = checked(dataOff + size + 4);
            }
            else
            {
                yield return new(entryName, dataOff, size);
                dataOff = checked(dataOff + size);
            }
        }
    }
}

// 19. Liar-soft LWG
public sealed class LiarLwgArchiveFormat() : ClassicArchive("archive.liar.lwg", "Liar-soft LWG", "Liar-soft", ".lwg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 28 || l.MaxProbeBytes < 24 || !Magic(s, [0x4C, 0x47, 0x01, 0x00])) return false;
        int count = s.ReadInt32LE(12);
        long dirSize = s.ReadUInt32LE(20);
        return count > 0 && count <= l.MaxEntryCount && 28L + dirSize <= s.Length && dirSize <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int canvasH = checked((int)s.ReadUInt32LE(4));
        int canvasW = checked((int)s.ReadUInt32LE(8));
        int count = Size(s.ReadInt32LE(12), c.Limits.MaxEntryCount);
        int dirSize = Size(s.ReadUInt32LE(20), c.Limits.MaxIndexBytes);
        byte[] dir = Bytes(s, 24, dirSize, c.Limits.MaxIndexBytes);
        long dataLenOff = 24L + dirSize;
        long dataSize = s.ReadUInt32LE(dataLenOff);
        long dataOff = dataLenOff + 4;
        long dataEnd = checked(dataOff + dataSize);
        Require(dataEnd <= s.Length, "LWG data section exceeds archive length.");

        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 18 <= dir.Length, "Truncated LWG directory.");
            int posX = I32(dir, p);
            int posY = I32(dir, p + 4);
            long off = checked(dataOff + U32(dir, p + 9));
            long size = U32(dir, p + 13);
            int nameLen = dir[p + 17];
            Require(p + 18 + nameLen <= dir.Length, "Truncated LWG entry name.");
            string entryName = NameLenient(dir.AsSpan(p + 18, nameLen)) + ".wcg";
            p += 18 + nameLen;
            if (size == 0) continue;
            Bounds(off, size, dataEnd);
            var meta = new Dictionary<string, string>
            {
                ["offsetX"] = posX.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["offsetY"] = posY.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["canvasWidth"] = canvasW.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["canvasHeight"] = canvasH.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            yield return new(entryName, off, size, Metadata: meta);
        }
    }
}

// 20. Silky's IFLS
public sealed class SilkysIflArchiveFormat() : ClassicArchive("archive.silkys.ifl", "Silky's IFLS", "Silky's", ".ifl")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 36 || l.MaxProbeBytes < 12 || !Magic(s, "IFLS"u8)) return false;
        long dataOff = s.ReadUInt32LE(4);
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && dataOff > 12 && dataOff < s.Length && 12L + (long)count * 0x18 <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 12, (long)count * 0x18, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            string entryName = NameLenient(table.AsSpan(p, 0x10));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid IFLS entry name.");
            long off = U32(table, p + 0x10), size = U32(table, p + 0x14);
            Bounds(off, size, s.Length);
            if (!entryName.EndsWith(".grd", StringComparison.OrdinalIgnoreCase) && size > 12 && Magic(s, "CMP_"u8, off))
            {
                long unpacked = s.ReadUInt32LE(off + 4);
                long capturedOff = off + 12, capturedSize = size - 12;
                yield return new(entryName, off, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.UnpackLzss(raw, (int)unpacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken, frameFill: 0x20);
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}
