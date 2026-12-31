// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// NekoPack NEKOPACK/1 (ref ArcFormats/Nekopack/ArcNEKO.cs)
public sealed class NekoPackArchiveFormat()
    : ClassicArchive("archive.nekopack.dat", "NekoPack DAT", "NekoPack", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NEKOPACK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x28 || !Magic(s, "NEKOPACK"u8) || s.ReadUInt32LE(0x0C) != 0) return false;
        long len = s.ReadUInt32LE(0x14);
        if (len < 16 || len > limits.MaxIndexBytes || 0x18 + len > s.Length) return false;
        byte[] first = new byte[Math.Min(16, (int)((len + 7) & ~7))];
        s.ReadExactlyAt(0x18, first);
        Decrypt(s.ReadUInt32LE(0x10), first);
        uint dirCount = U32(first, 4);
        return dirCount > 0 && dirCount <= limits.MaxEntryCount;
    }

    private static ulong PAddW(ulong a, ulong b)
    {
        ulong r = 0;
        for (int shift = 0; shift < 64; shift += 16)
            r |= ((((a >> shift) & 0xFFFF) + ((b >> shift) & 0xFFFF)) & 0xFFFF) << shift;
        return r;
    }

    private static void Decrypt(uint hash, byte[] buf)
    {
        uint v2 = hash ^ (hash + 1566083941u);
        uint v3 = v2 ^ (hash - 899497514u);
        ulong lo = v3 ^ (v2 - 1894007588u);
        ulong key = lo | ((lo ^ (v3 + 1812433253u)) << 32);
        for (int p = 0; p + 8 <= buf.Length; p += 8)
        {
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(p)) ^ key;
            key = PAddW(key, v);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(p), v);
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexHash = s.ReadUInt32LE(0x10);
        int indexLen = Size(s.ReadUInt32LE(0x14), c.Limits.MaxIndexBytes);
        int aligned = checked((indexLen + 7) & ~7);
        var buf = new byte[aligned];
        s.ReadExactlyAt(0x18, buf.AsSpan(0, indexLen));
        Decrypt(indexHash, buf);

        int p = 0;
        long cur = 0x18L + indexLen;
        while (p < indexLen)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(p + 8 <= indexLen);
            uint dirHash = U32(buf, p);
            int fileCount = Size(U32(buf, p + 4), c.Limits.MaxEntryCount);
            p += 8;
            for (int i = 0; i < fileCount; i++)
            {
                Require(p + 8 <= indexLen);
                uint fileHash = U32(buf, p);
                long size = U32(buf, p + 4);
                p += 8;
                Bounds(cur, checked(8 + size), s.Length);
                long blockOff = cur;
                cur = checked(cur + size + 8);
                string ext = ".bin";
                if (size >= 4)
                {
                    uint eh = s.ReadUInt32LE(blockOff);
                    var head = new byte[Math.Min(16, (int)((Math.Min(size, 16) + 7) & ~7))];
                    s.ReadExactlyAt(blockOff + 8, head.AsSpan(0, (int)Math.Min(size, head.Length)));
                    if (eh != 0) Decrypt(eh, head);
                    ext = Wave2.DetectExt(head);
                }
                yield return new($"{dirHash:X8}/{fileHash:X8}{ext}", blockOff, size + 8, size, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + 8), budget);
                    uint eh = s.ReadUInt32LE(blockOff);
                    int elen = Size(s.ReadUInt32LE(blockOff + 4), budget);
                    Require(elen == size);
                    int eAligned = checked((elen + 7) & ~7);
                    var data = new byte[eAligned];
                    s.ReadExactlyAt(blockOff + 8, data.AsSpan(0, elen));
                    if (eh != 0) Decrypt(eh, data);
                    return data.Length == elen ? data : data[..elen];
                });
            }
        }
    }
}

// NekoPack v2 & v3 (safe managed MMX-lane cipher)
public sealed class NekoPackV2V3ArchiveFormat() : ClassicArchive("archive.nekopack.v2", "NekoPack v2/v3", "NekoPack", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NEKOPACK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x24 || l.MaxProbeBytes < 0x1C || !Magic(s, "NEKOPACK"u8)) return false;
        if (s.ReadUInt32LE(0x0C) == 0) return false; // Disjoint from v1
        return TryOpenV2(s, l, out _) || TryOpenV3(s, l, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryOpenV2(s, c.Limits, out var v2)) return v2;
        if (TryOpenV3(s, c.Limits, out var v3)) return v3;
        throw new InvalidDataException("Invalid NekoPack v2/v3 archive.");
    }

    private static bool TryOpenV2(IBinarySource s, ResourceLimits l, out List<Item> items)
    {
        items = [];
        try
        {
            if (s.Length < 0x20) return false;
            uint initKey = s.ReadUInt32LE(0x0C);
            var xcode = new NekoXCode(initKey);
            uint seed = s.ReadUInt32LE(0x10);
            byte[] info = Bytes(s, 0x14, 8, 8);
            xcode.Decrypt(seed, info, 0, 8);
            uint idxSize = U32(info, 0);
            if (idxSize < 0x14 || idxSize != U32(info, 4) || idxSize > l.MaxIndexBytes) return false;
            int aligned = checked((int)((idxSize + 7u) & ~7u));
            if (0x1CL + aligned > s.Length) return false;
            byte[] index = new byte[aligned];
            s.ReadExactlyAt(0x1C, index.AsSpan(0, (int)idxSize));
            xcode.Decrypt(seed, index, 0, aligned);

            var list = new List<Item>();
            long dataPos = 0x1CL + aligned;
            int p = 0;
            while (p + 12 <= idxSize)
            {
                uint dirHash = U32(index, p);
                int count = I32(index, p + 4);
                int countCheck = I32(index, p + 8);
                p += 12;
                if (count < 0 || count != countCheck || count > l.MaxEntryCount) return false;
                for (int i = 0; i < count; i++)
                {
                    if (p + 8 > idxSize) return false;
                    uint fileHash = U32(index, p);
                    long rawSize = U32(index, p + 4);
                    p += 8;
                    if (dataPos + rawSize > s.Length || list.Count >= l.MaxEntryCount) return false;
                    string entryName = $"{dirHash:X8}/{fileHash:X8}";
                    if (rawSize > 12)
                    {
                        uint entryKey = s.ReadUInt32LE(dataPos);
                        byte[] probe = Bytes(s, dataPos + 12, Math.Min(8, (int)(rawSize - 12)), 8);
                        if (probe.Length == 8)
                        {
                            xcode.Decrypt(entryKey, probe, 0, 8);
                            string ext = Wave2.DetectExt(probe);
                            if (!string.IsNullOrEmpty(ext)) entryName += ext;
                        }
                    }
                    long capturedOff = dataPos, capturedSize = rawSize;
                    list.Add(new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
                    {
                        if (capturedSize <= 12) return Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        uint eKey = s.ReadUInt32LE(capturedOff);
                        byte[] hdr = Bytes(s, capturedOff + 4, 8, 8);
                        xcode.Decrypt(eKey, hdr, 0, 8);
                        int unpacked = I32(hdr, 0);
                        Require(unpacked >= 0 && unpacked == I32(hdr, 4), "NekoPack v2 entry decryption failed.");
                        int alignedLen = checked((unpacked + 7) & ~7);
                        Require(alignedLen <= ctx.Limits.MaxMemoryCacheBytes, "NekoPack v2 entry exceeds limit.");
                        byte[] data = new byte[alignedLen];
                        int readLen = Math.Min(unpacked, (int)(capturedSize - 12));
                        s.ReadBytesAt(capturedOff + 12, readLen).CopyTo(data, 0);
                        xcode.Decrypt(eKey, data, 0, alignedLen);
                        return data[..unpacked];
                    }));
                    dataPos += rawSize;
                }
            }
            if (list.Count == 0) return false;
            items = list;
            return true;
        }
        catch { return false; }
    }

    private static bool TryOpenV3(IBinarySource s, ResourceLimits l, out List<Item> items)
    {
        items = [];
        try
        {
            if (s.Length <= 0x41C) return false;
            uint initSeed = s.ReadUInt32LE(0x0C);
            int rounds = (int)(initSeed % 7u) + 3;
            byte[] key = Bytes(s, 0x10, 0x400, 0x400);
            for (int r = 0; r < rounds; r++)
                DecryptV3(key, 0x400, key, unchecked((ushort)initSeed), init: true);

            ushort seed = s.ReadUInt16LE(0x410);
            byte[] idxInfo = Bytes(s, 0x414, 8, 8);
            DecryptV3(idxInfo, 8, key, seed, init: false);
            uint idxSize = U32(idxInfo, 0);
            long dataOff = 0x41CL + idxSize;
            if (idxSize < 8 || idxSize > l.MaxIndexBytes || dataOff >= s.Length) return false;
            byte[] index = Bytes(s, 0x41C, idxSize, l.MaxIndexBytes);
            DecryptV3(index, index.Length, key, seed, init: false);

            var list = new List<Item>();
            int p = 0;
            int dirCount = I32(index, p);
            p += 4;
            if (dirCount <= 0 || dirCount > l.MaxEntryCount) return false;
            for (int d = 0; d < dirCount; d++)
            {
                if (p >= index.Length) return false;
                int dirLen = index[p++];
                if (dirLen <= 0 || p + dirLen + 4 > index.Length) return false;
                string dirName = NameLenient(index.AsSpan(p, dirLen));
                p += dirLen;
                int fileCount = I32(index, p);
                p += 4;
                if (fileCount < 0 || fileCount > l.MaxEntryCount) return false;
                for (int i = 0; i < fileCount; i++)
                {
                    if (p + 2 > index.Length) return false;
                    p++; // flag byte
                    int nameLen = index[p++];
                    if (p + nameLen + 4 > index.Length) return false;
                    string fileName = NameLenient(index.AsSpan(p, nameLen));
                    p += nameLen;
                    long entryOff = dataOff + U32(index, p);
                    p += 4;
                    if (entryOff + 12 > s.Length || list.Count >= l.MaxEntryCount) return false;
                    ushort eSeed = s.ReadUInt16LE(entryOff);
                    byte[] eHdr = Bytes(s, entryOff + 4, 8, 8);
                    DecryptV3(eHdr, 8, key, eSeed, init: false);
                    long eSize = U32(eHdr, 0);
                    long payloadOff = entryOff + 12;
                    if (payloadOff + eSize > s.Length) return false;
                    string full = $"{dirName}/{fileName}";
                    if (!Wave5Shared.IsCleanRelativeName(full)) return false;
                    byte[] capturedKey = key;
                    list.Add(new(full, payloadOff, eSize, eSize, ctx =>
                    {
                        byte[] data = Bytes(s, payloadOff, eSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        DecryptV3(data, data.Length, capturedKey, eSeed, init: false);
                        return data;
                    }));
                }
            }
            if (list.Count == 0) return false;
            items = list;
            return true;
        }
        catch { return false; }
    }

    private static void DecryptV3(byte[] data, int length, byte[] key, ushort seed, bool init)
    {
        int count = Math.Min(length, data.Length) / 4;
        for (int i = 0; i < count; i++)
        {
            int pos = i * 4;
            uint s = U32(data, pos);
            seed = unchecked((ushort)((seed + 0xC3) & 0x1FF));
            uint d = s ^ U32(key, seed);
            seed = unchecked((ushort)(seed + (ushort)(init ? s : d)));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), d);
        }
    }

    private sealed class NekoXCode
    {
        private readonly uint[] _random;
        private readonly int[] _cmd = new int[4];
        private readonly int[] _arg = new int[4];
        private readonly int[] _shuffle = new int[6];

        public NekoXCode(uint initKey)
        {
            _random = InitTable(initKey);
            int t1 = 7 + (int)(initKey >> 28);
            int cmdBase = (int)initKey & 0xFFFF;
            int argBase = (int)(initKey >> 16) & 0xFFF;
            for (int i = 3; i >= 0; i--)
            {
                _cmd[3 - i] = ((cmdBase >> (4 * i)) + t1) % 14;
                _arg[3 - i] = (argBase >> (3 * i)) % 6 + 1;
            }
            for (uint i = 0; i < 6; i++)
                _shuffle[i] = (int)((i + initKey) % 6u);
        }

        public void Decrypt(uint key, byte[] input, int offset, int length)
        {
            Span<ulong> mm = stackalloc ulong[7];
            for (int i = 1; i < 7; i++)
            {
                uint src = key % 0x28u * 2u;
                mm[i] = _random[src] | ((ulong)_random[src + 1] << 32);
                key /= 0x28u;
            }
            int count = Math.Min(length, input.Length - offset) / 8;
            for (int blk = 0; blk < count; blk++)
            {
                int pos = offset + blk * 8;
                mm[0] = BinaryPrimitives.ReadUInt64LittleEndian(input.AsSpan(pos, 8));
                for (int s = 0; s < 4; s++)
                {
                    ulong b = mm[_arg[s]];
                    mm[0] = _cmd[s] switch
                    {
                        0 or 7 => mm[0] ^ b,
                        1 or 11 => PAddB(mm[0], b),
                        2 or 12 => PAddW(mm[0], b),
                        3 or 13 => PAddD(mm[0], b),
                        4 or 8 => PSubB(mm[0], b),
                        5 or 9 => PSubW(mm[0], b),
                        6 or 10 => PSubD(mm[0], b),
                        _ => mm[0]
                    };
                }
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(pos, 8), mm[0]);
                if (blk + 1 < count)
                {
                    for (int s = 0; s < 6; s++)
                    {
                        switch (_shuffle[s])
                        {
                            case 0: mm[1] = unchecked(mm[1] + mm[2]); break;
                            case 1: mm[2] = unchecked(mm[2] + mm[3]); break;
                            case 2: mm[3] = unchecked(mm[3] + mm[4]); break;
                            case 3: mm[4] = unchecked(mm[4] + mm[5]); break;
                            case 4: mm[5] = unchecked(mm[5] + mm[6]); break;
                            case 5: mm[6] = unchecked(mm[6] + mm[1]); break;
                        }
                    }
                }
            }
        }

        private static ulong PAddB(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 8) r |= ((ulong)(byte)((a >> i) + (b >> i))) << i;
            return r;
        }
        private static ulong PSubB(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 8) r |= ((ulong)(byte)((a >> i) - (b >> i))) << i;
            return r;
        }
        private static ulong PAddW(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 16) r |= ((ulong)(ushort)((a >> i) + (b >> i))) << i;
            return r;
        }
        private static ulong PSubW(ulong a, ulong b)
        {
            ulong r = 0;
            for (int i = 0; i < 64; i += 16) r |= ((ulong)(ushort)((a >> i) - (b >> i))) << i;
            return r;
        }
        private static ulong PAddD(ulong a, ulong b) =>
            (uint)a + (uint)b | ((ulong)((uint)(a >> 32) + (uint)(b >> 32)) << 32);
        private static ulong PSubD(ulong a, ulong b) =>
            (uint)a - (uint)b | ((ulong)((uint)(a >> 32) - (uint)(b >> 32)) << 32);

        private static uint[] InitTable(uint key)
        {
            uint a = 0, b = 0;
            do
            {
                a <<= 1;
                b ^= 1;
                a = ((a | b) << (int)(key & 1)) | b;
                key >>= 1;
            }
            while ((a & 0x80000000u) == 0);
            key = a << 1;
            a = unchecked(key + BinaryPrimitives.ReverseEndianness(key));
            byte count = (byte)key;
            do
            {
                b = key ^ a;
                a = (b << 4) ^ (b >> 4) ^ (b << 3) ^ (b >> 3) ^ b;
            }
            while (--count != 0);
            var table = new uint[154];
            for (int i = 0; i < table.Length; i++)
            {
                b = key ^ a;
                a = (b << 4) ^ (b >> 4) ^ (b << 3) ^ (b >> 3) ^ b;
                table[i] = a;
            }
            return table;
        }
    }
}

// NekoPack DAT (ref ArcFormats/Nekopack/ArcDAT.cs — disjoint from v1/v2/v3 NEKOPACK)
public sealed class NekoPackItaArchiveFormat()
    : ClassicArchive("archive.nekopack.ita", "NekoPack DAT (Linear)", "NekoPack", ".dat")
{
    private static void InitTable(uint[] table, uint seed)
    {
        uint key = seed;
        for (int i = 0; i < table.Length; i++)
        {
            key = unchecked(key * 0x10DCDu);
            table[i] = key;
        }
    }

    private static int Decrypt(byte[] data, int pos, int length, uint[] table, int tablePos)
    {
        for (int i = pos; i < pos + length; i++)
        {
            if (tablePos == table.Length)
            {
                InitTable(table, table[^1]);
                tablePos = 0;
            }
            uint key = table[tablePos++];
            key ^= key >> 11;
            key ^= (key << 7) & 0x31518A63u;
            key ^= (key << 15) & 0x17F1CA43u;
            key ^= key >> 18;
            data[i] ^= (byte)key;
        }
        return tablePos;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NEKOPACK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 + 11 || l.MaxProbeBytes < 0x16 || !Magic(s, "NEKOPACK"u8)) return false;
        int count = s.ReadInt32LE(0x10);
        if (count <= 0 || count > l.MaxEntryCount || 0x14L + (long)count * 10L > s.Length) return false;
        int nameLen = s.ReadUInt8(0x15);
        if (nameLen <= 0 || 0x16L + nameLen + 8L > s.Length) return false;
        byte[] nameBuf = Bytes(s, 0x16, nameLen, 255);
        uint[] table = new uint[0x270];
        InitTable(table, 0x9999u);
        Decrypt(nameBuf, 0, nameLen, table, 0);
        if (!Wave6Batch4Helper.IsCleanAsciiOrSjisSegment(nameBuf)) return false;
        long off = s.ReadUInt32LE(0x16 + nameLen);
        long size = s.ReadUInt32LE(0x16 + nameLen + 4);
        return off >= 0x16L + nameLen + 8L && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        uint[] table = new uint[0x270];
        InitTable(table, 0x9999u);
        int tablePos = 0;
        long pos = 0x14;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 2, s.Length);
            byte extra = s.ReadUInt8(pos);
            int nameLen = s.ReadUInt8(pos + 1);
            Require(nameLen > 0, "Empty NekoPack DAT entry name.");
            Size(pos + 2 + nameLen + 8 - 0x14, c.Limits.MaxIndexBytes);
            Bounds(pos + 2, nameLen + 8, s.Length);
            byte[] nameBuf = Bytes(s, pos + 2, nameLen, 255);
            tablePos = Decrypt(nameBuf, 0, nameLen, table, tablePos);
            string entryName = Wave6Batch4Helper.ReadCString(nameBuf, 0, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid NekoPack DAT entry name.");
            pos += 2 + nameLen;
            long off = s.ReadUInt32LE(pos);
            long size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(off, size, s.Length);
            if (extra == 0)
            {
                yield return new(safeName, off, size);
            }
            else
            {
                byte capturedExtra = extra;
                yield return new(safeName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    uint[] entryTable = new uint[0x270];
                    InitTable(entryTable, unchecked(0x9999u + capturedExtra));
                    Decrypt(data, 0, data.Length, entryTable, 0);
                    return data;
                });
            }
        }
    }
}
