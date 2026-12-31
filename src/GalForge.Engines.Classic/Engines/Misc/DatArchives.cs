// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Numerics;

namespace GalForge.Engines.Classic;

// YOX ADV+++ (ref ArcFormats/Yox/ArcYOX.cs)
public sealed class YoxArchiveFormat()
    : ClassicArchive("archive.yox.dat", "YOX ADV+++", "YOX", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("YOX\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x18 || !Magic(s, "YOX\0"u8)) return false;
        long indexOff = s.ReadUInt32LE(8), count = s.ReadUInt32LE(0xC);
        return count > 0 && count <= limits.MaxEntryCount && indexOff >= 0x10 &&
               checked(indexOff + count * 8L) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = s.ReadUInt32LE(8);
        int count = Size(s.ReadUInt32LE(0xC), c.Limits.MaxEntryCount);
        int stride = TryTable(s, indexOff, count, 8, c.Limits.MaxIndexBytes, out byte[] table) ? 8
            : TryTable(s, indexOff, count, 16, c.Limits.MaxIndexBytes, out table) ? 16
            : throw new InvalidDataException("Invalid YOX entry table.");
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            long off = U32(table, p), size = U32(table, p + 4);
            bool packed = size >= 0x16 && Magic(s, "YOX\0"u8, off) && (s.ReadUInt32LE(off + 4) & 2) != 0;
            if (packed)
            {
                long unpacked = s.ReadUInt32LE(off + 8);
                long payOff = off + 0x10, payLen = size - 0x10;
                yield return new($"{i:D5}.bin", payOff, payLen, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(payLen + unpacked), budget);
                    return Inflate(Bytes(s, payOff, payLen, budget), unpacked, budget, true);
                });
            }
            else
            {
                string ext = size >= 2 ? Wave2.DetectExt(s.ReadBytesAt(off, (int)Math.Min(12, size))) : ".bin";
                yield return new($"{i:D5}{ext}", off, size);
            }
        }
    }

    private static bool TryTable(IBinarySource s, long indexOff, int count, int stride, long maxIndex, out byte[] table)
    {
        table = [];
        if (checked(indexOff + (long)count * stride) > s.Length) return false;
        byte[] buf = Bytes(s, indexOff, (long)count * stride, maxIndex);
        for (int p = 0; p < buf.Length; p += stride)
        {
            long off = U32(buf, p), size = U32(buf, p + 4);
            if (size == 0 || off < 0x10 || checked(off + size) > s.Length) return false;
        }
        table = buf;
        return true;
    }
}

// AVC engine DAT (STRUCTURAL, scheme tag "AVC")
public sealed class AvcDatArchiveFormat()
    : ClassicArchive("archive.avc.dat", "AVC Engine DAT", "AVC", ".dat")
{
    private readonly record struct Scheme(int KeyOffset, int HeaderOffset);

    private static readonly Wave6Schemes.SchemeCache<Scheme[]> Schemes = Wave6Schemes.CreateCache(LoadSchemes);

    private static Scheme[] LoadSchemes()
    {
        if (!Wave6Schemes.TryGetScheme("AVC", out var el) ||
            !el.TryGetProperty("KnownSchemes", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<Scheme>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("KeyOffset", out var ko) &&
                item.TryGetProperty("HeaderOffset", out var ho) &&
                ko.TryGetInt32(out int keyOffset) &&
                ho.TryGetInt32(out int headerOffset))
            {
                list.Add(new(keyOffset, headerOffset));
            }
        }
        return [.. list];
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x80 || l.MaxProbeBytes < 0x80) return false;
        byte[] head = s.ReadBytesAt(0, 0x80);
        return TryMatchScheme(head, s, l, out _, out _, out _, out _);
    }

    private static bool TryMatchScheme(byte[] head, IBinarySource s, ResourceLimits l,
        out Scheme matched, out byte[] key, out int indexOffset, out int count)
    {
        ReadOnlySpan<byte> archiveTag = "ARCHIVE\0"u8;
        byte[] hdr = new byte[0x24];
        byte[] trialKey = new byte[8];
        foreach (var scheme in Schemes.Value)
        {
            if (scheme.KeyOffset < 0 || scheme.HeaderOffset < 0 ||
                scheme.KeyOffset + 8 > head.Length || scheme.HeaderOffset + 0x24 > head.Length)
                continue;
            bool ok = true;
            for (int i = 0; i < 8; i++)
            {
                byte k = (byte)(head[scheme.HeaderOffset + i] ^ archiveTag[i]);
                byte chk = (byte)(head[scheme.KeyOffset + i] ^ k);
                if (chk is < 0x21 or > 0x7E) { ok = false; break; }
                trialKey[i] = k;
            }
            if (!ok) continue;
            for (int i = 0x10; i < 0x24; i++)
                hdr[i] = (byte)(head[scheme.HeaderOffset + i] ^ trialKey[i & 7]);
            int entrySize = I32(hdr, 0x14);
            if (entrySize != 0x114) continue;
            int idxOff = I32(hdr, 0x10);
            int cnt = I32(hdr, 0x20);
            if (idxOff < 0x24 || cnt <= 0 || cnt > Math.Min(0xFFFF, l.MaxEntryCount)) continue;
            long idxSize = (long)entrySize * cnt;
            long absIdx = (long)scheme.HeaderOffset + idxOff;
            if (idxSize > l.MaxIndexBytes || absIdx + idxSize > s.Length) continue;
            // Verify first entry marker byte is 0 after decryption.
            if ((s.ReadUInt8(absIdx) ^ trialKey[idxOff & 7]) != 0) continue;
            matched = scheme;
            key = (byte[])trialKey.Clone();
            indexOffset = idxOff;
            count = cnt;
            return true;
        }
        matched = default;
        key = [];
        indexOffset = 0;
        count = 0;
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] head = Bytes(s, 0, 0x80, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Require(TryMatchScheme(head, s, c.Limits, out var scheme, out var key, out int indexOffset, out int count),
            "No matching AVC scheme.");
        int indexSize = Size(checked((long)count * 0x114), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, (long)scheme.HeaderOffset + indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++)
            index[i] ^= key[(indexOffset + i) & 7];

        int p = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(index[p++] == 0, "Invalid AVC index entry marker.");
            int nameLen = 0;
            while (nameLen < 0x100 && index[p + nameLen] != 0)
                nameLen++;
            if (nameLen == 0)
            {
                p += 0x113;
                continue;
            }
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, nameLen));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid AVC entry name.");
            p += 0x107;
            long off = checked((long)scheme.HeaderOffset + U32(index, p));
            long size = U32(index, p + 4);
            p += 0x0C;
            Bounds(off, size, s.Length);
            long capOff = off, capSize = size;
            int headerOff = scheme.HeaderOffset;
            yield return new(entryName, capOff, capSize, capSize, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                long baseOff = capOff - headerOff;
                for (int j = 0; j < data.Length; j++)
                    data[j] ^= key[(baseOff + j) & 7];
                return data;
            });
        }
    }
}

// SYSTEM-epsilon PACKDAT (MAGIC)
public sealed class SystemEpsilonPackDatArchiveFormat()
    : ClassicArchive("archive.systemepsilon.packdat", "SYSTEM-epsilon PACKDAT", "SystemEpsilon", ".pak", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PACKDAT."u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x10 || !Magic(s, "PACKDAT."u8)) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 0x30;
        return indexSize <= l.MaxIndexBytes && 0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x30), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x30)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x20));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid PACKDAT entry name.");
            long off = U32(index, p + 0x20);
            uint flags = U32(index, p + 0x24);
            long size = U32(index, p + 0x28);
            long unpacked = U32(index, p + 0x2C);
            Bounds(off, size, s.Length);
            bool isScript = entryName.EndsWith(".s", StringComparison.OrdinalIgnoreCase);
            bool encrypted = (flags & 0x10000u) != 0;
            if (size >= 4 && (encrypted || isScript))
            {
                long capOff = off, capSize = size;
                yield return new(entryName, capOff, capSize, unpacked, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    if (encrypted)
                    {
                        uint key = (uint)capSize >> 2;
                        key ^= key << (((int)key & 7) + 8);
                        for (int j = 0; j + 4 <= data.Length; j += 4)
                        {
                            uint val = U32(data, j) ^ key;
                            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(j, 4), val);
                            key = BitOperations.RotateLeft(key, (int)(val % 24));
                        }
                    }
                    if (isScript)
                    {
                        for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                    }
                    return data;
                });
            }
            else
            {
                yield return new(entryName, off, size, unpacked);
            }
        }
    }
}

// SPack DAT (MAGIC)
public sealed class SPackArchiveFormat()
    : ClassicArchive("archive.spack.dat", "SPack DAT", "SPack", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SPack\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x50 || l.MaxProbeBytes < 0x18 || !Magic(s, "SPack\0"u8)) return false;
        if (s.ReadUInt16LE(6) != 1) return false;
        long dataSize = s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(0x10);
        if (count <= 0 || count > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        long indexOffset = 0x18L + dataSize;
        long indexSize = (long)count * 0x38;
        return indexSize <= l.MaxIndexBytes && indexOffset + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOffset = 0x18;
        long indexOffset = baseOffset + s.ReadUInt32LE(8);
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x38), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0, p = 0; i < count; i++, p += 0x38)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p, 0x20));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid SPack entry name.");
            long off = checked(baseOffset + U32(index, p + 0x20));
            long unpacked = U32(index, p + 0x24);
            long size = U32(index, p + 0x28);
            byte method = index[p + 0x2C];
            Bounds(off, size, s.Length);
            if (method == 0)
            {
                yield return new(entryName, off, size, unpacked);
            }
            else if (method == 1)
            {
                long capOff = off, capSize = size;
                yield return new(entryName, capOff, capSize, unpacked, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++) data[j] = (byte)~data[j];
                    return data;
                });
            }
            else if (method == 2)
            {
                long capOff = off, capSize = size, capUnpacked = unpacked;
                yield return new(entryName, capOff, capSize, capUnpacked, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    int outLen = Size(capUnpacked, ctx.Limits.MaxMemoryCacheBytes);
                    return UnpackMethod2(data, outLen, ctx.CancellationToken);
                });
            }
            else
            {
                yield return new(entryName, off, size, unpacked);
            }
        }
    }

    private static byte[] UnpackMethod2(byte[] input, int outLen, CancellationToken ct)
    {
        byte[] output = new byte[outLen];
        int src = 0, dst = 0;
        uint ctl = 0, mask = 0;
        while (dst < outLen && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (mask == 0)
            {
                Require(src + 4 <= input.Length, "Truncated SPack control word.");
                ctl = U32(input, src);
                src += 4;
                mask = 0x80000000u;
            }
            if ((ctl & mask) != 0)
            {
                Require(src < input.Length, "Truncated SPack back-reference.");
                int code = input[src++];
                int copyCount = code >> 4;
                int offset = code & 0x0F;
                if (copyCount == 15)
                {
                    Require(src + 2 <= input.Length, "Truncated SPack length.");
                    copyCount = U16(input, src);
                    src += 2;
                }
                else if (copyCount == 14)
                {
                    Require(src < input.Length, "Truncated SPack length.");
                    copyCount = input[src++];
                }
                else
                {
                    copyCount++;
                }

                if (offset < 10)
                    offset++;
                else
                {
                    Require(src < input.Length, "Truncated SPack offset.");
                    offset = ((offset - 10) << 8) | input[src++];
                }
                Require(offset > 0 && dst >= offset, "Invalid SPack offset.");
                if (dst + copyCount > outLen) copyCount = outLen - dst;
                Wave6Batch1Helper.CopyOverlapped(output, dst - offset, dst, copyCount);
                dst += copyCount;
            }
            else
            {
                output[dst++] = input[src++];
            }
            mask >>= 1;
        }
        return output;
    }
}

// Adobe AIR DAT (STRUCTURAL)
public sealed class AdobeAirArchiveFormat()
    : ClassicArchive("archive.adobe.air", "Adobe AIR Archive", "Adobe", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length is < 10 or > 0x40000000 || l.MaxProbeBytes < 4) return false;
        byte[] head = s.ReadBytesAt(0, 4);
        uint indexPos = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (indexPos < 4 || indexPos >= s.Length) return false;
        long indexSize = s.Length - indexPos;
        if (indexSize is < 2 or > 0x100000 || indexSize > l.MaxIndexBytes) return false;
        byte[] packed = s.ReadBytesAt(indexPos, (int)indexSize);
        byte[] raw;
        try { raw = Wave6Batch1Helper.ReadDeflateBounded(packed, 0, packed.Length, l.MaxIndexBytes, default); }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure) { return false; }
        return TryParseAmf3Index(raw, indexPos, s.Length, l.MaxEntryCount, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexPos = BinaryPrimitives.ReadUInt32BigEndian(Bytes(s, 0, 4, 4, c.CancellationToken));
        Require(indexPos >= 4 && indexPos < s.Length, "Invalid Adobe AIR index offset.");
        int indexSize = Size(s.Length - indexPos, Math.Min(0x100000L, c.Limits.MaxIndexBytes));
        byte[] packed = Bytes(s, indexPos, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] raw = Wave6Batch1Helper.ReadDeflateBounded(packed, 0, packed.Length, c.Limits.MaxIndexBytes, c.CancellationToken);
        Require(TryParseAmf3Index(raw, indexPos, s.Length, c.Limits.MaxEntryCount, out var entries),
            "Invalid Adobe AIR AMF3 index.");
        foreach (var e in entries)
        {
            long capOff = e.Offset, capSize = e.Size;
            if (capSize == 0)
            {
                yield return new(e.Name, capOff, 0, 0, _ => []);
            }
            else
            {
                yield return new(e.Name, capOff, capSize, null, ctx =>
                {
                    byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave6Batch1Helper.ReadDeflateBounded(data, 0, data.Length,
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
        }
    }

    private static bool TryParseAmf3Index(byte[] raw, long indexPos, long fileLength, int maxCount,
        out List<(string Name, long Offset, long Size)> entries)
    {
        entries = [];
        if (raw.Length < 4 || raw[0] != 0x0A || raw[1] != 0x0B || raw[2] != 0x01) return false;
        int pos = 3;
        while (pos < raw.Length)
        {
            int encodedLen = raw[pos++];
            if ((encodedLen & 1) == 0) return false;
            int len = encodedLen >> 1;
            if (len == 0) break;
            if (len > 127 || pos + len + 5 > raw.Length) return false;
            string entryName;
            try { entryName = Utf8.GetString(raw, pos, len); }
            catch (DecoderFallbackException) { return false; }
            pos += len;
            if (!Wave6Batch1Helper.IsCleanName(entryName)) return false;
            if (raw[pos] != 0x09 || raw[pos + 1] != 0x05 || raw[pos + 2] != 0x01 || raw[pos + 3] != 0x04)
                return false;
            pos += 4;
            if (!TryReadAmf3Int(raw, ref pos, out uint offset)) return false;
            if (pos >= raw.Length || raw[pos++] != 0x04) return false;
            if (!TryReadAmf3Int(raw, ref pos, out uint size)) return false;
            if ((long)offset + size > fileLength || (long)offset + size > indexPos && size > 0) return false;
            entries.Add((entryName, offset, size));
            if (entries.Count > maxCount) return false;
        }
        return entries.Count > 0;
    }

    private static bool TryReadAmf3Int(byte[] raw, ref int pos, out uint value)
    {
        value = 0;
        if (pos >= raw.Length) return false;
        uint u = raw[pos++];
        if (u < 0x80) { value = u; return true; }
        if (pos >= raw.Length) return false;
        u = (u & 0x7F) << 7;
        uint b = raw[pos++];
        if (b < 0x80) { value = u | b; return true; }
        if (pos >= raw.Length) return false;
        u = (u | (b & 0x7F)) << 7;
        b = raw[pos++];
        if (b < 0x80) { value = u | b; return true; }
        if (pos >= raw.Length) return false;
        u = (u | (b & 0x7F)) << 8;
        value = u | raw[pos++];
        return true;
    }
}
