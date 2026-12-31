// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// KaGuYa WFL1 (ref ArcFormats/Kaguya/ArcKaguya.cs)
public sealed class KaguyaWflArchiveFormat()
    : ClassicArchive("archive.kaguya.wfl1", "KaGuYa WFL1", "KaGuYa", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WFL1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 15 || !Magic(s, "WFL1"u8)) return false;
        long nameLen = s.ReadUInt32LE(4);
        if (nameLen is <= 0 or > 0x100 || 14 + nameLen > s.Length) return false;
        int mode = s.ReadUInt16LE(8 + nameLen);
        long size = s.ReadUInt32LE(10 + nameLen);
        long start = 14 + nameLen + (mode == 1 ? 4 : 0);
        return mode <= 2 && start + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long pos = 4;
        while (pos + 4 < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int nameLen = Size(s.ReadUInt32LE(pos), 0x100);
            Require(nameLen > 0 && pos + 4 + nameLen + 6 <= s.Length);
            byte[] nb = s.ReadBytesAt(pos + 4, nameLen);
            for (int i = 0; i < nb.Length; i++) nb[i] ^= 0xFF;
            string entryName = Sjis.GetString(nb).TrimStart('\\');
            pos += 4 + nameLen;
            int mode = s.ReadUInt16LE(pos);
            long size = s.ReadUInt32LE(pos + 2);
            pos += 6;
            if (mode == 1)
            {
                Require(pos + 4 <= s.Length);
                long unpacked = s.ReadUInt32LE(pos);
                pos += 4;
                long dataPos = pos;
                Bounds(dataPos, size, s.Length);
                yield return new(entryName, dataPos, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpacked), budget);
                    return Wave2.KaguyaLz(Bytes(s, dataPos, size, budget), (int)unpacked, ctx.CancellationToken);
                });
            }
            else
            {
                Bounds(pos, size, s.Length);
                yield return new(entryName, pos, size);
            }
            pos = checked(pos + size);
        }
    }
}

// KaGuYa LINK3/4/5 (ref ArcFormats/Kaguya/ArcLINK.cs)
public sealed class KaguyaLinkArchiveFormat()
    : ClassicArchive("archive.kaguya.link", "KaGuYa LINK", "KaGuYa", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LINK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 26 || !Magic(s, "LINK"u8)) return false;
        int ver = s.ReadUInt8(4) - '0';
        if (ver is < 3 or > 5) return false;
        long start = ver < 4 ? 8 : 10;
        if (start + 16 > s.Length) return false;
        long size = s.ReadUInt32LE(start);
        int nameLen = s.ReadUInt8(start + 13);
        return size >= 16 && nameLen > 0 && 16 + nameLen <= size && start + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int ver = s.ReadUInt8(4) - '0';
        long pos = ver < 4 ? 8 : 10;
        while (pos + 4 < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long size = s.ReadUInt32LE(pos);
            if (size == 0) yield break;
            Require(size >= 16 && pos + size <= s.Length);
            int flags = s.ReadUInt16LE(pos + 4);
            int nameLen = s.ReadUInt8(pos + 13);
            Require(nameLen > 0 && 16 + nameLen <= size);
            string entryName = Name(s.ReadBytesAt(pos + 16, nameLen));
            long dataOff = pos + 16 + nameLen;
            long dataLen = size - (dataOff - pos);
            int packType = flags & 3;
            if (packType == 1)
            {
                Require(dataLen >= 4);
                long unpacked = s.ReadUInt32LE(dataOff);
                long payOff = dataOff + 4, payLen = dataLen - 4;
                yield return new(entryName, payOff, payLen, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(payLen + unpacked), budget);
                    return Wave2.KaguyaLz(Bytes(s, payOff, payLen, budget), (int)unpacked, ctx.CancellationToken);
                });
            }
            else if (packType == 2 && dataLen >= 0x14 && Magic(s, "BMR"u8, dataOff))
            {
                long unpackedBmr = s.ReadUInt32LE(dataOff + 4);
                yield return new(entryName, dataOff, dataLen, unpackedBmr, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(dataLen + unpackedBmr), budget);
                    return Wave2.UnpackBmr(Bytes(s, dataOff, dataLen, budget, ctx.CancellationToken), budget, ctx.CancellationToken);
                });
            }
            else if (packType == 2 && dataLen >= 8 && Magic(s, "BMR"u8, dataOff))
            {
                yield return new(entryName, dataOff, dataLen, s.ReadUInt32LE(dataOff + 4),
                    UnavailableReason: "Truncated LINK BMR header.");
            }
            else
            {
                yield return new(entryName, dataOff, dataLen);
            }
            pos = checked(pos + size);
        }
    }
}

// KaGuYa LIN2
public sealed class KaguyaLin2ArchiveFormat() : ClassicArchive("archive.kaguya.lin2", "KaGuYa LIN2", "KaGuYa", ".arc", ".lin2")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LIN2"u8);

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

// KaGuYa AF01
public sealed class KaguyaAfArchiveFormat() : ClassicArchive("archive.kaguya.af01", "KaGuYa AF01", "KaGuYa", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AF01"u8);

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

// KaGuYa UF01
public sealed class KaguyaUfArchiveFormat() : ClassicArchive("archive.kaguya.uf01", "KaGuYa UF01", "KaGuYa", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("UF01"u8);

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
