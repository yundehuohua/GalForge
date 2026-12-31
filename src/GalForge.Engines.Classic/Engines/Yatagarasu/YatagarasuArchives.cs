// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

// Yatagarasu PKG
public sealed class YatagarasuPkgArchiveFormat() : ClassicArchive("archive.yatagarasu.pkg", "Yatagarasu PKG", "Yatagarasu", ".pkg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x110 || l.MaxProbeBytes < 0x110) return false;
        uint key = s.ReadUInt32LE(0x84);
        if (key != s.ReadUInt32LE(0x10C)) return false;
        uint count = s.ReadUInt32LE(4) ^ key;
        if (count == 0 || count > (uint)l.MaxEntryCount) return false;
        long idxEnd = 8L + (long)count * 0x88L;
        if (idxEnd > s.Length || idxEnd > l.MaxIndexBytes) return false;
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        byte[] first = Bytes(s, 8, 0x88, 0x88);
        XorRepeating(first, keyBytes);
        int nul = Wave5Shared.ReadCStringLength(first, 0, 0x80);
        if (nul <= 0) return false;
        long size = U32(first, 0x80);
        long off = U32(first, 0x84);
        return off >= idxEnd && off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint key = s.ReadUInt32LE(0x84);
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        int count = Size(s.ReadUInt32LE(4) ^ key, c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 8, (long)count * 0x88L, c.Limits.MaxIndexBytes);
        XorRepeating(table, keyBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x88;
            string entryName = NameLenient(table.AsSpan(p, 0x80));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Yatagarasu PKG entry name.");
            long size = U32(table, p + 0x80);
            long off = U32(table, p + 0x84);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size, size, ctx =>
            {
                byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                XorRepeating(data, keyBytes);
                return data;
            });
        }
    }

    private static void XorRepeating(byte[] data, byte[] key)
    {
        for (int i = 0; i < data.Length; i++) data[i] ^= key[i & 3];
    }
}

// Yatagarasu PKG v2 archive (ref ArcFormats/Yatagarasu/ArcPKG2.cs, Wave6Schemes "PKG/2")
public sealed class YatagarasuPkg2ArchiveFormat()
    : ClassicArchive("archive.yatagarasu.pkg2", "Yatagarasu PKG v2", "Yatagarasu", ".pkg")
{
    private static readonly Wave6Schemes.SchemeCache<List<uint[]>> SchemeKeys = Wave6Schemes.CreateCache(LoadSchemeKeys);

    private static List<uint[]> LoadSchemeKeys()
    {
        var keys = new List<uint[]>();
        foreach (var el in Wave6Schemes.GetObjectValues("PKG/2", "KnownKeys"))
        {
            uint[] arr = Wave6Schemes.GetUInt32Array(el);
            if (arr.Length >= 8) keys.Add(arr);
        }
        return keys;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x88 || l.MaxProbeBytes < 8) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        uint firstKey = s.ReadUInt32LE(0) ^ (uint)s.Length;
        foreach (var key in SchemeKeys.Value)
        {
            if (key[0] != firstKey) continue;
            uint count = s.ReadUInt32LE(4) ^ key[0];
            if (count == 0 || count > (uint)l.MaxEntryCount) continue;
            long idxEnd = 8L + (long)count * 0x80L;
            if (idxEnd > s.Length || idxEnd > l.MaxIndexBytes) continue;
            if (l.MaxProbeBytes >= 0x88)
            {
                byte[] first = new byte[0x80];
                s.ReadExactlyAt(8, first);
                XorWithKey(first, key);
                int nul = first.AsSpan(0, 0x74).IndexOf((byte)0);
                if (nul == 0) continue;
                uint sz = U32(first, 0x74), off = U32(first, 0x78);
                if (off < idxEnd || (long)off + sz > s.Length) continue;
            }
            return true;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint firstKey = s.ReadUInt32LE(0) ^ (uint)s.Length;
        var candidates = new List<uint[]>();
        string? custom = Key(c, "pkg2_key");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            uint[] parsed = custom.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(tok => tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? uint.Parse(tok[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : uint.Parse(tok, CultureInfo.InvariantCulture))
                .ToArray();
            if (parsed.Length >= 8) candidates.Add(parsed);
        }
        foreach (var key in SchemeKeys.Value)
        {
            if (key[0] == firstKey) candidates.Add(key);
        }

        foreach (var key in candidates)
        {
            if (key[0] != firstKey) continue;
            uint rawCount = s.ReadUInt32LE(4) ^ key[0];
            if (rawCount == 0 || rawCount > (uint)c.Limits.MaxEntryCount) continue;
            int count = (int)rawCount;
            long indexLen = checked((long)count * 0x80L);
            long idxEnd = checked(8L + indexLen);
            if (idxEnd > s.Length || indexLen > c.Limits.MaxIndexBytes) continue;

            byte[] table = Bytes(s, 8, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
            XorWithKey(table, key);
            var items = new List<Item>(count);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool ok = true;
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int p = i * 0x80;
                int nul = table.AsSpan(p, 0x74).IndexOf((byte)0);
                int nameLen = nul < 0 ? 0x74 : nul;
                if (nameLen == 0) { ok = false; break; }
                string rawName = NameLenient(table.AsSpan(p, nameLen));
                if (!Wave5Shared.IsCleanRelativeName(rawName)) { ok = false; break; }
                long sz = U32(table, p + 0x74);
                long off = U32(table, p + 0x78);
                uint encSz = U32(table, p + 0x7C);
                if (off < idxEnd || off + sz > s.Length) { ok = false; break; }
                string entryName = Wave6Batch5Helper.Deduplicate(
                    Wave6Batch5Helper.SanitizeName(rawName, $"entry_{i}"), used, nextSuffix);
                uint[] capturedKey = key;
                long capturedOff = off, capturedSz = sz;
                uint capturedEncSz = encSz;
                items.Add(new(entryName, capturedOff, capturedSz, capturedSz, ctx =>
                {
                    byte[] data = Bytes(s, capturedOff, capturedSz, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    uint limit = capturedEncSz == 0 || capturedEncSz > capturedSz ? (uint)capturedSz : capturedEncSz;
                    uint paddedLimit = (uint)Math.Min(data.Length, (int)((limit + 3u) & ~3u));
                    uint mask = ((uint)capturedSz / 4u) & 7u;
                    for (uint b = 0; b < paddedLimit; b++)
                    {
                        uint word = capturedKey[(b >> 2) & mask];
                        data[b] ^= (byte)(word >> (int)((b & 3u) * 8u));
                    }
                    return data;
                }));
            }
            if (ok) return items;
        }
        throw Protected(false, "pkg2_key");
    }

    private static void XorWithKey(byte[] buffer, uint[] key)
    {
        int keyByteLen = key.Length * 4;
        for (int i = 0; i < buffer.Length; i++)
        {
            int ki = i % keyByteLen;
            buffer[i] ^= (byte)(key[ki >> 2] >> ((ki & 3) * 8));
        }
    }
}
