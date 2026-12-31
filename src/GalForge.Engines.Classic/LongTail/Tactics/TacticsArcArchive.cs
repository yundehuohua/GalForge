// Format references (MIT): GARbro-Mod ArcFormats/Tactics/ArcTactics.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TacticsArcArchive() : LongTailArchive("Tactics", "ARC", ".arc", ".adf")
{
    private static ReadOnlySpan<byte> Sig => "TACTICS_ARC_FILE"u8;

    internal sealed record TacticsEntry(string Name, long Offset, long Size, long Unpacked, bool Packed);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Sig);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20 || !Magic(s, Sig)) return false;
        return TryReadAny(s, l, default, out _, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadAny(s, c.Limits, c.CancellationToken, out var entries, out byte[]? password),
            "Invalid Tactics ARC index.");
        var capPwd = password;
        var list = new List<Item>(entries.Count);
        foreach (var e in entries)
        {
            var cap = e;
            if (capPwd is null && !cap.Packed)
            {
                list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Unpacked));
            }
            else
            {
                list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, cap.Offset, cap.Size, max, ctx.CancellationToken);
                    if (capPwd is not null && capPwd.Length > 0)
                    {
                        int p = 0;
                        for (int i = 0; i < data.Length; i++)
                        {
                            data[i] ^= capPwd[p++];
                            if (p == capPwd.Length) p = 0;
                        }
                    }
                    if (cap.Packed)
                        data = Wave2.Lzss(data, Size(cap.Unpacked, max), 0, 0xFEE, ctx.CancellationToken);
                    return data;
                }));
            }
        }
        return list;
    }

    internal static bool TryReadAny(
        IBinarySource s, ResourceLimits l, CancellationToken ct,
        out List<TacticsEntry> entries, out byte[]? password)
    {
        entries = [];
        password = null;
        uint packedSize = s.ReadUInt32LE(0x10);
        uint unpackedSize = s.ReadUInt32LE(0x14);
        int count = s.ReadInt32LE(0x18);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (packedSize == 0 || 0x20L + packedSize > s.Length) return false;
        if (unpackedSize == 0 || unpackedSize > l.MaxIndexBytes || packedSize > l.MaxMemoryCacheBytes) return false;

        byte[] packed;
        try { packed = Bytes(s, 0x20, packedSize, l.MaxMemoryCacheBytes, ct); }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure) { return false; }

        if (TryReadV0(s, packed, (int)packedSize, (int)unpackedSize, count, ct, out entries))
            return true;

        byte[] inverted = new byte[packed.Length];
        for (int i = 0; i < packed.Length; i++) inverted[i] = (byte)~packed[i];
        byte[] index;
        try { index = Wave2.Lzss(inverted, (int)unpackedSize, 0, 0xFEE, ct); }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure) { return false; }

        if (TryReadV1(s, index, 0x20L + packedSize, count, 0x18, ct, out entries, out password))
            return true;
        return TryReadV1(s, index, 0x20L + packedSize, count, 0x10, ct, out entries, out password);
    }

    private static bool TryReadV0(
        IBinarySource s, byte[] packed, int packedSize, int unpackedSize, int count, CancellationToken ct,
        out List<TacticsEntry> entries)
    {
        entries = [];
        long tableOff = 0x20L + packedSize;
        if (tableOff + (long)count * 0x10L > s.Length) return false;
        byte[] index;
        try { index = Wave2.Lzss(packed, unpackedSize, 0, 0xFEE, ct); }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure) { return false; }
        for (int i = 0; i < index.Length; i++) index[i] = unchecked((byte)(~index[i] - 5));

        int pos = Array.IndexOf(index, (byte)0);
        if (pos <= 0) return false;
        pos++;
        var list = new List<TacticsEntry>(count);
        for (int i = 0; i < count && pos < index.Length; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int end = Array.IndexOf(index, (byte)0, pos);
            if (end < 0) end = index.Length;
            if (end == pos) return false;
            long off = s.ReadUInt32LE(tableOff);
            long size = s.ReadUInt32LE(tableOff + 4);
            long unpacked = s.ReadUInt32LE(tableOff + 8);
            bool isPacked = unpacked != 0;
            if (!isPacked) unpacked = size;
            if (off < 0 || size < 0 || off + size > s.Length) return false;
            string rawName;
            try { rawName = Sjis.GetString(index, pos, end - pos); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return false;
            list.Add(new TacticsEntry(safeName, off, size, unpacked, isPacked));
            pos = end + 1;
            tableOff += 0x10;
        }
        if (list.Count != count) return false;
        entries = list;
        return true;
    }

    private static bool TryReadV1(
        IBinarySource s, byte[] index, long baseOff, int count, int entrySize, CancellationToken ct,
        out List<TacticsEntry> entries, out byte[]? password)
    {
        entries = [];
        password = null;
        int pwdEnd = Array.IndexOf(index, (byte)0);
        if (pwdEnd <= 0) return false;
        byte[] pwd = index.AsSpan(0, pwdEnd).ToArray();
        int pos = pwdEnd + 1;
        var list = new List<TacticsEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (pos + entrySize > index.Length) return false;
            long off = baseOff + U32(index, pos);
            long size = U32(index, pos + 4);
            long unpacked = U32(index, pos + 8);
            bool isPacked = unpacked != 0;
            if (!isPacked) unpacked = size;
            int nameLen = I32(index, pos + 0x0C);
            if (nameLen <= 0 || nameLen > 0x100 || pos + entrySize + nameLen > index.Length) return false;
            if (off < baseOff || size < 0 || off + size > s.Length) return false;
            string rawName;
            try { rawName = Sjis.GetString(index, pos + entrySize, nameLen); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return false;
            list.Add(new TacticsEntry(safeName, off, size, unpacked, isPacked));
            pos += entrySize + nameLen;
        }
        entries = list;
        password = pwd;
        return true;
    }
}

internal sealed class TacticsArc2Archive() : LongTailArchive("Tactics", "ARC2", ".arc")
{
    private static ReadOnlySpan<byte> Sig => "TACTICS_ARC_FILE"u8;

    private static readonly ushort[] LzRefTable =
    [
        0x0001, 0x0804, 0x1001, 0x2001, 0x0002, 0x0805, 0x1002, 0x2002,
        0x0003, 0x0806, 0x1003, 0x2003, 0x0004, 0x0807, 0x1004, 0x2004,
        0x0005, 0x0808, 0x1005, 0x2005, 0x0006, 0x0809, 0x1006, 0x2006,
        0x0007, 0x080A, 0x1007, 0x2007, 0x0008, 0x080B, 0x1008, 0x2008,
        0x0009, 0x0904, 0x1009, 0x2009, 0x000A, 0x0905, 0x100A, 0x200A,
        0x000B, 0x0906, 0x100B, 0x200B, 0x000C, 0x0907, 0x100C, 0x200C,
        0x000D, 0x0908, 0x100D, 0x200D, 0x000E, 0x0909, 0x100E, 0x200E,
        0x000F, 0x090A, 0x100F, 0x200F, 0x0010, 0x090B, 0x1010, 0x2010,
        0x0011, 0x0A04, 0x1011, 0x2011, 0x0012, 0x0A05, 0x1012, 0x2012,
        0x0013, 0x0A06, 0x1013, 0x2013, 0x0014, 0x0A07, 0x1014, 0x2014,
        0x0015, 0x0A08, 0x1015, 0x2015, 0x0016, 0x0A09, 0x1016, 0x2016,
        0x0017, 0x0A0A, 0x1017, 0x2017, 0x0018, 0x0A0B, 0x1018, 0x2018,
        0x0019, 0x0B04, 0x1019, 0x2019, 0x001A, 0x0B05, 0x101A, 0x201A,
        0x001B, 0x0B06, 0x101B, 0x201B, 0x001C, 0x0B07, 0x101C, 0x201C,
        0x001D, 0x0B08, 0x101D, 0x201D, 0x001E, 0x0B09, 0x101E, 0x201E,
        0x001F, 0x0B0A, 0x101F, 0x201F, 0x0020, 0x0B0B, 0x1020, 0x2020,
        0x0021, 0x0C04, 0x1021, 0x2021, 0x0022, 0x0C05, 0x1022, 0x2022,
        0x0023, 0x0C06, 0x1023, 0x2023, 0x0024, 0x0C07, 0x1024, 0x2024,
        0x0025, 0x0C08, 0x1025, 0x2025, 0x0026, 0x0C09, 0x1026, 0x2026,
        0x0027, 0x0C0A, 0x1027, 0x2027, 0x0028, 0x0C0B, 0x1028, 0x2028,
        0x0029, 0x0D04, 0x1029, 0x2029, 0x002A, 0x0D05, 0x102A, 0x202A,
        0x002B, 0x0D06, 0x102B, 0x202B, 0x002C, 0x0D07, 0x102C, 0x202C,
        0x002D, 0x0D08, 0x102D, 0x202D, 0x002E, 0x0D09, 0x102E, 0x202E,
        0x002F, 0x0D0A, 0x102F, 0x202F, 0x0030, 0x0D0B, 0x1030, 0x2030,
        0x0031, 0x0E04, 0x1031, 0x2031, 0x0032, 0x0E05, 0x1032, 0x2032,
        0x0033, 0x0E06, 0x1033, 0x2033, 0x0034, 0x0E07, 0x1034, 0x2034,
        0x0035, 0x0E08, 0x1035, 0x2035, 0x0036, 0x0E09, 0x1036, 0x2036,
        0x0037, 0x0E0A, 0x1037, 0x2037, 0x0038, 0x0E0B, 0x1038, 0x2038,
        0x0039, 0x0F04, 0x1039, 0x2039, 0x003A, 0x0F05, 0x103A, 0x203A,
        0x003B, 0x0F06, 0x103B, 0x203B, 0x003C, 0x0F07, 0x103C, 0x203C,
        0x0801, 0x0F08, 0x103D, 0x203D, 0x1001, 0x0F09, 0x103E, 0x203E,
        0x1801, 0x0F0A, 0x103F, 0x203F, 0x2001, 0x0F0B, 0x1040, 0x2040,
    ];

    private sealed record Arc2Entry(string Name, long Offset, long Size, long Unpacked, bool Packed);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Sig);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x24 || l.MaxProbeBytes < 0x24 || !Magic(s, Sig)) return false;
        if (TacticsArcArchive.TryReadAny(s, l, default, out _, out _)) return false;
        return TryParseInline(s, l, default, out _);
    }

    protected override bool HasProtection(string name, IBinarySource source) => true;

    private static bool TryParseInline(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Arc2Entry> entries)
    {
        entries = [];
        long offset = 0x10;
        while (offset < s.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (offset + 0x14 > s.Length) return entries.Count > 0;
            uint size = s.ReadUInt32LE(offset);
            uint unpacked = s.ReadUInt32LE(offset + 4);
            uint nameLen = s.ReadUInt32LE(offset + 8);
            if (nameLen == 0) break;
            if (nameLen > 0x100) return false;
            offset += 0x14;
            if (offset + nameLen > s.Length) return false;
            byte[] nameBytes = s.ReadBytesAt(offset, (int)nameLen);
            offset += nameLen;
            string rawName;
            try { rawName = Sjis.GetString(nameBytes); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return false;
            if (offset + size > s.Length) return false;
            bool packed = unpacked != 0;
            entries.Add(new Arc2Entry(safeName, offset, size, packed ? unpacked : size, packed));
            if (entries.Count > l.MaxEntryCount) return false;
            offset += size;
        }
        return entries.Count > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseInline(s, c.Limits, c.CancellationToken, out var entries), "Invalid Tactics ARC2 archive.");
        var (password, customLzss) = ResolveScheme(s, entries, c);
        var list = new List<Item>(entries.Count);
        foreach (var e in entries)
        {
            var cap = e;
            list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Unpacked, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, cap.Offset, cap.Size, max, ctx.CancellationToken);
                XorInPlace(data, password);
                if (!cap.Packed) return data;
                return customLzss
                    ? UnpackCustomLzss(data, Size(cap.Unpacked, max), ctx.CancellationToken)
                    : Wave2.Lzss(data, Size(cap.Unpacked, max), 0, 0xFEE, ctx.CancellationToken);
            }));
        }
        return list;
    }

    private (byte[] Password, bool CustomLzss) ResolveScheme(IBinarySource s, List<Arc2Entry> entries, OperationContext c)
    {
        string? explicitPwd = Key(c, "tactics_password");
        if (explicitPwd is not null)
        {
            if (explicitPwd.Length == 0)
                throw Protected(false, "tactics_password");
            string? lz = Key(c, "tactics_custom_lzss");
            bool custom = string.Equals(lz, "true", StringComparison.OrdinalIgnoreCase) || lz == "1";
            return (Sjis.GetBytes(explicitPwd), custom);
        }

        var probe = entries.FirstOrDefault(e => e.Size > 0);
        if (probe is null)
            throw Protected(true, "tactics_password");

        byte[] sample = Bytes(s, probe.Offset, probe.Size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        foreach (var el in Wave6Schemes.GetObjectValues("ARC/Tactics/2", "KnownSchemes"))
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (!el.TryGetProperty("Password", out var pEl) || pEl.ValueKind != JsonValueKind.String) continue;
            string? pwdStr = pEl.GetString();
            if (string.IsNullOrEmpty(pwdStr)) continue;
            bool custom = el.TryGetProperty("CustomLzss", out var cEl) && cEl.ValueKind == JsonValueKind.True;
            byte[] pwd = Sjis.GetBytes(pwdStr);
            if (TestCandidate(sample, probe, pwd, custom, c))
                return (pwd, custom);
        }
        throw Protected(true, "tactics_password");
    }

    private static bool TestCandidate(byte[] sample, Arc2Entry entry, byte[] pwd, bool customLzss, OperationContext c)
    {
        try
        {
            byte[] buf = (byte[])sample.Clone();
            XorInPlace(buf, pwd);
            byte[] plain;
            if (entry.Packed)
            {
                long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
                int outLen = Size(entry.Unpacked, max);
                plain = customLzss
                    ? UnpackCustomLzss(buf, outLen, c.CancellationToken)
                    : Wave2.Lzss(buf, outLen, 0, 0xFEE, c.CancellationToken);
                if (customLzss && plain.Length == outLen) return true;
            }
            else
            {
                plain = buf;
            }
            if (plain.Length == 0) return false;
            if (Wave2.DetectExt(plain.AsSpan(0, Math.Min(16, plain.Length))) != ".bin") return true;
            int n = Math.Min(plain.Length, 128);
            for (int i = 0; i < n; i++)
            {
                byte b = plain[i];
                if (b == 0 || (b < 0x20 && b is not (0x09 or 0x0A or 0x0D)) || b == 0x7F)
                    return false;
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    private static void XorInPlace(byte[] data, byte[] key)
    {
        int p = 0;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= key[p++];
            if (p == key.Length) p = 0;
        }
    }

    internal static byte[] UnpackCustomLzss(byte[] input, int expectedSize, CancellationToken ct)
    {
        int src = 0, unpacked = 0, shift = 0;
        byte b;
        do
        {
            Require(src < input.Length && shift <= 28, "Truncated Tactics CustomLzss header.");
            b = input[src++];
            unpacked |= (b & 0x7F) << shift;
            shift += 7;
        }
        while (b >= 0x80);
        Require(unpacked == expectedSize && unpacked > 0, "Invalid Tactics CustomLzss unpacked size.");

        byte[] output = new byte[unpacked];
        int dst = 0;
        while (dst < unpacked)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated Tactics CustomLzss stream.");
            b = input[src++];
            if ((b & 3) != 0)
            {
                ushort entry = LzRefTable[b];
                int offsetLen = (entry >> 8) & ~7;
                int offset = 0;
                for (int i = 0; i < offsetLen; i += 8)
                {
                    Require(src < input.Length, "Truncated Tactics CustomLzss offset.");
                    offset |= input[src++] << i;
                }
                offset += entry & 0x700;
                int count = entry & 0xFF;
                Require(offset > 0 && dst - offset >= 0 && dst + count <= unpacked,
                    "Invalid Tactics CustomLzss back-reference.");
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                int count = (b >> 2) + 1;
                if (count >= 0x3D)
                {
                    int countLen = (count - 0x3C) * 8;
                    count = 0;
                    for (int i = 0; i < countLen; i += 8)
                    {
                        Require(src < input.Length, "Truncated Tactics CustomLzss literal length.");
                        count |= input[src++] << i;
                    }
                    count++;
                }
                Require(count > 0 && src + count <= input.Length && dst + count <= unpacked,
                    "Invalid Tactics CustomLzss literal run.");
                Buffer.BlockCopy(input, src, output, dst, count);
                src += count;
                dst += count;
            }
        }
        return output;
    }
}
