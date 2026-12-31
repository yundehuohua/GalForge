// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// BlackRainbow/ImageBMD.cs, ImageBMZ.cs
namespace GalForge.Engines.Classic;

// BlackRainbow / Melty tail-indexed UTF-16LE PAK (LOVE VAMPIRE FLOWERS, ref ArcFormats/BlackRainbow/ArcPAK.cs)
public sealed class BlackRainbowPakArchiveFormat()
    : ClassicArchive("archive.blackrainbow.pak", "BlackRainbow PAK", "BlackRainbow", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length <= 24) return false;
        long count = s.ReadUInt32LE(s.Length - 8);
        long indexSize = s.ReadUInt32LE(s.Length - 4);
        if (count <= 0 || count > limits.MaxEntryCount || indexSize < 18 || indexSize >= s.Length - 8)
            return false;
        long indexOff = s.Length - 8 - indexSize;
        byte[] head = s.ReadBytesAt(indexOff, 16);
        long off = U32(head, 0), packed = U32(head, 4);
        int nameChars = I32(head, 12);
        if (nameChars is <= 0 or > 0x100 || 16L + nameChars * 2L > indexSize || checked(off + packed) > indexOff)
            return false;
        string first = Wide.GetString(s.ReadBytesAt(indexOff + 16, nameChars * 2));
        return Wave2.IsCleanName(first) && (first.Contains('/') || first.Contains('\\') || first.Contains('.'));
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(s.Length - 8), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(s.Length - 4), c.Limits.MaxIndexBytes);
        long indexOff = s.Length - 8 - indexSize;
        byte[] index = Bytes(s, indexOff, indexSize, c.Limits.MaxIndexBytes);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 16 <= index.Length);
            long off = U32(index, p), packed = U32(index, p + 4);
            uint unpackedRaw = U32(index, p + 8);
            int nameChars = I32(index, p + 12);
            p += 16;
            Require(nameChars is > 0 and <= 0x100 && p + nameChars * 2 <= index.Length);
            string entryName = Wide.GetString(index, p, nameChars * 2);
            p += nameChars * 2;
            Bounds(off, packed, indexOff);
            yield return unpackedRaw == uint.MaxValue
                ? new(entryName, off, packed)
                : new(entryName, off, packed, unpackedRaw, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(packed + unpackedRaw), budget);
                    return Inflate(Bytes(s, off, packed, budget), unpackedRaw, budget, true);
                });
        }
        Require(p == index.Length, "Trailing bytes in BlackRainbow PAK index.");
    }
}

// BlackRainbow / ADVDX ADS (structural, encrypted with NScripter-style block RC4+HMAC)
public sealed class BlackRainbowAdsArchiveFormat()
    : ClassicFormat("archive.blackrainbow.ads", "ADVDX ADS", "BlackRainbow", ".ads"), IArchiveFormat
{
    private static readonly Wave6Schemes.SchemeCache<byte[][]> KnownKeys = Wave6Schemes.CreateCache(LoadKnownKeys);

    private static byte[][] LoadKnownKeys()
    {
        var list = new List<byte[]>();
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("ADS", "KnownKeys"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: > 0 }) list.Add(key);
        }
        return [.. list];
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 0x10 + 4 + 0x24 || limits.MaxProbeBytes < 0x10)
            return false;
        if (Wave6Batch2.IsAllZeroOrStandardMagic(s, limits)) return false;
        foreach (byte[] key in KnownKeys.Value)
        {
            if (TryValidateKey(s, key, limits)) return true;
        }
        return false;
    }

    private static bool TryValidateKey(IBinarySource s, byte[] key, ResourceLimits limits)
    {
        byte[] hdr = Wave6Batch2.ReadAdsRange(s, key, 0, 0x10, CancellationToken.None);
        uint sig = U32(hdr, 0);
        if (sig is not (2u or 4u or 5u)) return false;
        int count = I32(hdr, 8);
        uint baseOffset = U32(hdr, 12);
        long indexSize = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexSize > limits.MaxIndexBytes)
            return false;
        if (baseOffset >= s.Length || baseOffset < 0x10L + indexSize)
            return false;
        int sampleCount = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 0x10) / 4)));
        byte[] sample = Wave6Batch2.ReadAdsRange(s, key, 0x10, sampleCount * 4, CancellationToken.None);
        long firstValid = -1;
        for (int i = 0; i < sampleCount; i++)
        {
            uint rel = U32(sample, i * 4);
            if (rel == uint.MaxValue) continue;
            long full = checked(baseOffset + rel);
            if (full + 0x24 > s.Length) return false;
            if (firstValid < 0) firstValid = full;
        }
        if (firstValid < 0) return false;
        byte[] entryHdr = Wave6Batch2.ReadAdsRange(s, key, firstValid, 0x24, CancellationToken.None);
        uint size = U32(entryHdr, 0x20);
        if (checked(firstValid + 0x24 + size) > s.Length) return false;
        int nul = entryHdr.AsSpan(0, 0x20).IndexOf((byte)0);
        if (nul > 0 && !Wave6Batch2.IsCleanCString(entryHdr.AsSpan(0, 0x20), false, out _))
            return false;
        return true;
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName) && source.Length >= 0x10 + 4 + 0x24, "Invalid ADS archive.");
            byte[]? callerKey = Wave6Batch2.ParseKeyBytes(Key(context, "ads_key"));
            byte[]? matchedKey = null;
            if (callerKey is { Length: > 0 })
            {
                if (!TryValidateKey(source, callerKey, context.Limits))
                    throw Protected(false, "ads_key");
                matchedKey = callerKey;
            }
            else
            {
                foreach (byte[] key in KnownKeys.Value)
                {
                    if (TryValidateKey(source, key, context.Limits))
                    {
                        matchedKey = key;
                        break;
                    }
                }
            }
            if (matchedKey is null) throw Protected(true, "ads_key");

            byte[] hdr = Wave6Batch2.ReadAdsRange(source, matchedKey, 0, 0x10, context.CancellationToken);
            int count = Size(I32(hdr, 8), context.Limits.MaxEntryCount);
            uint baseOffset = U32(hdr, 12);
            int indexBytes = Size(count * 4L, context.Limits.MaxIndexBytes);
            Require(baseOffset < source.Length && baseOffset >= 0x10L + indexBytes, "Invalid ADS index bounds.");
            byte[] table = Wave6Batch2.ReadAdsRange(source, matchedKey, 0x10, indexBytes, context.CancellationToken);
            string baseName = Path.GetFileNameWithoutExtension(virtualName);
            var entries = new List<Wave6Batch2.SimpleEntry>();
            for (int i = 0; i < count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint rel = U32(table, i * 4);
                if (rel == uint.MaxValue) continue;
                long offset = checked(baseOffset + rel);
                Bounds(offset, 0x24, source.Length);
                byte[] entryHdr = Wave6Batch2.ReadAdsRange(source, matchedKey, offset, 0x24, context.CancellationToken);
                long entryOff = checked(offset + 0x24);
                long entrySize = U32(entryHdr, 0x20);
                Bounds(entryOff, entrySize, source.Length);
                string entryName = NameLenient(entryHdr.AsSpan(0, 0x20));
                if (entryName.Length == 0) entryName = $"{baseName}#{entries.Count:D5}";
                byte[] keyCopy = matchedKey;
                entries.Add(new Wave6Batch2.SimpleEntry(entryName, entryOff, entrySize, entrySize,
                    ctx => Wave6Batch2.ReadAdsRange(source, keyCopy, entryOff, Size(entrySize, ctx.Limits.MaxExtractionBytes), ctx.CancellationToken)));
            }
            Require(entries.Count > 0, "Empty ADS archive.");
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries)));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }
}

// BlackRainbow CCF audio archive ('CCf"')
public sealed class BlackRainbowCcfArchiveFormat()
    : ClassicArchive("archive.blackrainbow.ccf", "BlackRainbow CCF", "BlackRainbow", ".pak", ".ccf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CCf\""u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 12 || limits.MaxProbeBytes < 12 || !Magic(s, "CCf\""u8)) return false;
        int count = s.ReadInt32LE(4);
        long indexBytes = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        long baseOff = 8L + indexBytes;
        if (baseOff >= s.Length) return false;
        long firstOff = checked(baseOff + s.ReadUInt32LE(8));
        if (firstOff >= s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 8) / 4)));
        long prev = baseOff;
        for (int i = 0; i < samples; i++)
        {
            long off = checked(baseOff + s.ReadUInt32LE(8 + i * 4L));
            if (off < prev || off > s.Length) return false;
            prev = off;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 4L, c.Limits.MaxIndexBytes);
        long baseOff = 8L + indexBytes;
        Bounds(8, indexBytes, s.Length);
        byte[] index = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        var offsets = new long[count];
        long prev = baseOff;
        for (int i = 0; i < count; i++)
        {
            long off = checked(baseOff + U32(index, i * 4));
            Require(off >= prev && off <= s.Length, "Invalid CCF offset table.");
            offsets[i] = off;
            prev = off;
        }
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = offsets[i];
            long next = i + 1 < count ? offsets[i + 1] : s.Length;
            long size = next - off;
            Bounds(off, size, s.Length);
            string ext = Wave6Batch2.DetectExtBounded(s, off, size);
            items.Add(new Item($"{baseName}#{i:D4}{ext}", off, size));
        }
        return items;
    }
}

// BlackRainbow DAT (structural, signature 2/4/5/6)
public sealed class BlackRainbowDatArchiveFormat()
    : ClassicArchive("archive.blackrainbow.dat", "BlackRainbow DAT", "BlackRainbow", ".dat", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 0x10 + 4 + 0x24 || limits.MaxProbeBytes < 0x10 + 4) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (2u or 4u or 5u or 6u)) return false;
        int count = s.ReadInt32LE(8);
        uint baseOff = s.ReadUInt32LE(0x0C);
        long indexBytes = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        if (baseOff >= s.Length || baseOff < 0x10L + indexBytes) return false;
        int sampleCount = (int)Math.Min(count, Math.Max(1, Math.Min(32, (limits.MaxProbeBytes - 0x10) / 4)));
        long firstValid = -1;
        for (int i = 0; i < sampleCount; i++)
        {
            uint rel = s.ReadUInt32LE(0x10 + i * 4L);
            if (rel == uint.MaxValue) continue;
            long full = checked(baseOff + rel);
            if (full + 0x24 > s.Length) return false;
            if (firstValid < 0) firstValid = full;
        }
        if (firstValid < 0) return false;
        byte[] nameBytes = s.ReadBytesAt(firstValid, 0x24);
        int nul = nameBytes.AsSpan().IndexOf((byte)0);
        if (nul != 0 && !Wave6Batch2.IsCleanCString(nameBytes, true, out _)) return false;
        if (nul == 0)
        {
            for (int i = 0; i < nameBytes.Length; i++)
                if (nameBytes[i] != 0) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        uint baseOff = s.ReadUInt32LE(0x0C);
        int indexBytes = Size(count * 4L, c.Limits.MaxIndexBytes);
        Require(baseOff < s.Length && baseOff >= 0x10L + indexBytes, "Invalid BlackRainbow DAT header.");
        byte[] table = Bytes(s, 0x10, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var offsets = new List<long>(count);
        for (int i = 0; i < count; i++)
        {
            uint rel = U32(table, i * 4);
            if (rel == uint.MaxValue) continue;
            long full = checked(baseOff + rel);
            Bounds(full, 0x24, s.Length);
            offsets.Add(full);
        }
        Require(offsets.Count > 0, "Empty BlackRainbow DAT archive.");
        offsets.Sort();
        string baseName = Path.GetFileNameWithoutExtension(name);
        var items = new List<Item>(offsets.Count);
        for (int i = 0; i < offsets.Count; i++)
        {
            long off = offsets[i];
            long next = i + 1 < offsets.Count ? offsets[i + 1] : s.Length;
            long dataOff = checked(off + 0x24);
            Require(next >= dataOff, "Overlapping BlackRainbow DAT entries.");
            byte[] nameBytes = Bytes(s, off, 0x24, 0x24, c.CancellationToken);
            string entryName = NameLenient(nameBytes);
            if (entryName.Length == 0)
            {
                entryName = $"{i:D2}_{baseName}#{i:D2}";
                if (Magic(s, "_BMD"u8, dataOff)) entryName += ".bmd";
            }
            items.Add(new Item(entryName, dataOff, next - dataOff));
        }
        return items;
    }
}

// BlackRainbow DX PACK ('PACK', hierarchical)
public sealed class BlackRainbowDxPackArchiveFormat()
    : ClassicArchive("archive.blackrainbow.dxpack", "BlackRainbow DX PACK", "BlackRainbow", ".pak")
{
    private const int MaxTreeDepth = 64;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PACK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 16 || limits.MaxProbeBytes < 16 || !Magic(s, "PACK"u8)) return false;
        long indexLen = s.ReadUInt32LE(4);
        if (indexLen < 12 || indexLen >= s.Length || indexLen > limits.MaxIndexBytes) return false;
        int dirCount = s.ReadInt32LE(8);
        if (dirCount < 0 || dirCount > limits.MaxEntryCount) return false;
        if (dirCount == 0)
        {
            if (indexLen < 16) return false;
            int fileCount = s.ReadInt32LE(12);
            if (fileCount <= 0 || fileCount > limits.MaxEntryCount || 16L + fileCount * 0x28L > indexLen)
                return false;
            if (limits.MaxProbeBytes < 0x38) return false;
            byte[] first = s.ReadBytesAt(16, 0x28);
            if (!Wave6Batch2.IsCleanCString(first.AsSpan(0, 0x20), false, out _)) return false;
            long off = checked(indexLen + U32(first, 0x20));
            long size = U32(first, 0x24);
            return checked(off + size) <= s.Length;
        }
        if (12L + dirCount * 0x28L > indexLen) return false;
        if (limits.MaxProbeBytes < 0x34) return false;
        byte[] firstDir = s.ReadBytesAt(12, 0x28);
        if (!Wave6Batch2.IsCleanCString(firstDir.AsSpan(0, 0x20), false, out _)) return false;
        uint subOff = U32(firstDir, 0x20);
        uint dataOff = U32(firstDir, 0x24);
        return subOff > 12 && subOff + 4 <= indexLen && dataOff <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexLen = Size(s.ReadUInt32LE(4), Math.Min(s.Length - 1, c.Limits.MaxIndexBytes));
        byte[] index = Bytes(s, 0, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>();
        var visited = new HashSet<int>();
        ReadDir(s, index, "", 8, (uint)indexLen, 0, visited, items, c);
        Require(items.Count > 0, "Empty DX PACK archive.");
        return items;
    }

    private static void ReadDir(
        IBinarySource s,
        byte[] index,
        string root,
        int dirOffset,
        uint baseOffset,
        int depth,
        HashSet<int> visited,
        List<Item> items,
        OperationContext c)
    {
        Require(depth <= MaxTreeDepth, "DX PACK directory nesting exceeded.");
        Require(visited.Add(dirOffset), "Cyclic DX PACK directory reference.");
        Require(dirOffset >= 8 && dirOffset + 4 <= index.Length, "Invalid DX PACK directory offset.");
        int dirCount = I32(index, dirOffset);
        Require(dirCount >= 0 && dirCount <= c.Limits.MaxEntryCount, "Invalid DX PACK directory count.");
        int cur = checked(dirOffset + 4);
        for (int i = 0; i < dirCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(cur + 0x28 <= index.Length, "Truncated DX PACK directory entry.");
            string dirName = NameLenient(index.AsSpan(cur, 0x20));
            uint subOff = U32(index, cur + 0x20);
            uint dataOff = U32(index, cur + 0x24);
            Require(subOff > (uint)cur && subOff < (uint)index.Length && dataOff <= s.Length, "Invalid DX PACK subdirectory offset.");
            string childRoot = root.Length == 0 ? dirName : $"{root}/{dirName}";
            ReadDir(s, index, childRoot, (int)subOff, dataOff, depth + 1, visited, items, c);
            cur += 0x28;
        }
        Require(cur + 4 <= index.Length, "Truncated DX PACK file count.");
        int fileCount = I32(index, cur);
        cur += 4;
        if (fileCount == 0) return;
        Require(fileCount > 0 && fileCount <= c.Limits.MaxEntryCount, "Invalid DX PACK file count.");
        for (int i = 0; i < fileCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            Require(cur + 0x28 <= index.Length, "Truncated DX PACK file entry.");
            string fileName = NameLenient(index.AsSpan(cur, 0x20));
            string fullName = root.Length == 0 ? fileName : $"{root}/{fileName}";
            long off = checked((long)baseOffset + U32(index, cur + 0x20));
            long size = U32(index, cur + 0x24);
            Bounds(off, size, s.Length);
            bool isHse = Path.GetExtension(fullName).Equals(".hse", StringComparison.OrdinalIgnoreCase);
            items.Add(isHse
                ? new Item(fullName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++) data[j] = unchecked((byte)-data[j]);
                    return data;
                })
                : new Item(fullName, off, size));
            cur += 0x28;
        }
    }
}

// BlackRainbow GSP (structural)
public sealed class BlackRainbowGspArchiveFormat()
    : ClassicArchive("archive.blackrainbow.gsp", "BlackRainbow GSP", "BlackRainbow", ".gsp", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + 0x40 || limits.MaxProbeBytes < 4 + 0x40) return false;
        int count = s.ReadInt32LE(0);
        long indexSize = count * 0x40L;
        if (count <= 0 || count > limits.MaxEntryCount || indexSize > limits.MaxIndexBytes) return false;
        long dataOff = 4L + indexSize;
        if (dataOff > s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 4) / 0x40)));
        byte[] buf = s.ReadBytesAt(4, samples * 0x40);
        for (int i = 0; i < samples; i++)
        {
            int p = i * 0x40;
            long off = U32(buf, p);
            long size = U32(buf, p + 4);
            if (off < dataOff || checked(off + size) > s.Length) return false;
            if (!Wave6Batch2.IsCleanCString(buf.AsSpan(p + 8, 0x38), true, out string entryName) ||
                string.IsNullOrWhiteSpace(entryName))
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        int indexSize = Size(count * 0x40L, c.Limits.MaxIndexBytes);
        long dataOff = 4L + indexSize;
        byte[] index = Bytes(s, 4, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x40)
        {
            long off = U32(index, p);
            long size = U32(index, p + 4);
            Require(off >= dataOff, "GSP entry overlaps index.");
            Bounds(off, size, s.Length);
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p + 8, 0x38), false, out string entryName) &&
                    !string.IsNullOrWhiteSpace(entryName), "Invalid GSP entry name.");
            items.Add(new Item(entryName, off, size));
        }
        return items;
    }
}

// BlackRainbow IMP image archive (structural uint32 keys, XOR+LZSS -> 32-bit BMP)
public sealed class BlackRainbowImpArchiveFormat()
    : ClassicArchive("archive.blackrainbow.imp", "BlackRainbow IMP", "BlackRainbow", ".imp", ".pak")
{
    private static bool TryGetKey(uint sig, out uint key)
    {
        switch (sig)
        {
            case 0x3D66u: key = 0xCE032ADBu; return true;
            case 0x59E8u: key = 0xD36050ECu; return true;
            default: key = 0; return false;
        }
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x404 + 0x10 || limits.MaxProbeBytes < 0x404) return false;
        if (!TryGetKey(s.ReadUInt32LE(0), out _)) return false;
        byte[] table = s.ReadBytesAt(4, 0x400);
        uint prev = U32(table, 0);
        bool found = false;
        if (0x404L + prev > s.Length) return false;
        for (int i = 1; i < 0x100; i++)
        {
            uint next = U32(table, i * 4);
            if (next < prev || 0x404L + next > s.Length) return false;
            if (next - prev > 0x10) found = true;
            prev = next;
        }
        return found;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryGetKey(s.ReadUInt32LE(0), out uint key), "Unsupported IMP signature.");
        byte[] keyBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, key);
        byte[] table = Bytes(s, 4, 0x400, 0x400, c.CancellationToken);
        string baseName = Path.GetFileNameWithoutExtension(name);
        uint offset = U32(table, 0);
        var items = new List<Item>();
        for (int i = 0; i < 0xFF; i++)
        {
            uint next = U32(table, (i + 1) * 4);
            Require(next >= offset, "Invalid IMP offset order.");
            uint size = next - offset;
            if (size > 0x10)
            {
                long entryOff = checked(0x404L + offset);
                Bounds(entryOff, size, s.Length);
                byte[] hdr = Bytes(s, entryOff, 0x10, 0x10, c.CancellationToken);
                int w = Size(U32(hdr, 0), c.Limits.MaxImageDimension);
                int h = Size(U32(hdr, 4), c.Limits.MaxImageDimension);
                uint packedSize = U32(hdr, 8);
                bool hasAlpha = U32(hdr, 12) != 0;
                Bounds(entryOff + 0x10, packedSize, s.Length);
                long unpackedPixels = checked((long)w * h * 4);
                long outBmpSize = checked(54L + unpackedPixels);
                items.Add(new Item($"{baseName}#{i:D3}.bmp", entryOff, checked(0x10L + packedSize), outBmpSize, ctx =>
                {
                    int pixelBytes = Pixels(w, h, ctx.Limits);
                    byte[] packed = Bytes(s, entryOff + 0x10, packedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    for (int j = 0; j < packed.Length; j++)
                        packed[j] ^= keyBytes[j & 3];
                    byte[] bgra = Wave2.Lzss(packed, pixelBytes, cancellationToken: ctx.CancellationToken);
                    return Wave6Batch2.EncodeBgraBmp(w, h, bgra, hasAlpha);
                }));
            }
            offset = next;
        }
        Require(items.Count > 0, "Empty IMP archive.");
        return items;
    }
}

// BlackRainbow SP script archive (magic uint32 -> XOR + RotR8(2))
public sealed class BlackRainbowSpPakArchiveFormat()
    : ClassicArchive("archive.blackrainbow.sppak", "BlackRainbow SP PAK", "BlackRainbow", ".pak")
{
    private static bool TryGetKey(uint sig, out byte key)
    {
        switch (sig)
        {
            case 0x69695669u: key = 0x07; return true;
            case 0x8492E36Fu: key = 0x9C; return true;
            default: key = 0; return false;
        }
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 12 || limits.MaxProbeBytes < 12) return false;
        if (!TryGetKey(s.ReadUInt32LE(0), out _)) return false;
        int count = s.ReadInt32LE(4);
        long indexBytes = count * 4L;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        long baseOff = 8L + indexBytes;
        if (baseOff > s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 8) / 4)));
        long prev = baseOff;
        for (int i = 0; i < samples; i++)
        {
            long off = checked(baseOff + s.ReadUInt32LE(8 + i * 4L));
            if (off < prev || off > s.Length) return false;
            prev = off;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryGetKey(s.ReadUInt32LE(0), out byte key), "Unsupported SP PAK signature.");
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 4L, c.Limits.MaxIndexBytes);
        long baseOff = 8L + indexBytes;
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var offsets = new long[count];
        long prev = baseOff;
        for (int i = 0; i < count; i++)
        {
            long off = checked(baseOff + U32(table, i * 4));
            Require(off >= prev && off <= s.Length, "Invalid SP PAK offset table.");
            offsets[i] = off;
            prev = off;
        }
        string baseName = Path.GetFileNameWithoutExtension(name);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = offsets[i];
            long next = i + 1 < count ? offsets[i + 1] : s.Length;
            long size = next - off;
            Bounds(off, size, s.Length);
            items.Add(new Item($"{baseName}#{i:D4}", off, size, size, ctx =>
            {
                byte[] data = Bytes(s, off, size, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++)
                    data[j] = Wave2.RotR8((byte)(data[j] ^ key), 2);
                return data;
            }));
        }
        return items;
    }
}

public sealed class BlackRainbowBmdImageDecoder() : ClassicImage("image.blackrainbow.bmd", "BlackRainbow BMD", "BlackRainbow", ".bmd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("_BMD"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x14 && s.Length >= 0x14 && Magic(s, "_BMD"u8)
        && s.ReadUInt32LE(8) > 0 && s.ReadUInt32LE(12) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] h = Bytes(s, 0, 0x14, c.Limits.MaxMetadataBytes, c.CancellationToken);
        int packedLen = Size(U32(h, 4), c.Limits.MaxMemoryCacheBytes);
        int w = (int)U32(h, 8), ht = (int)U32(h, 12);
        bool hasAlpha = I32(h, 0x10) != 0;
        int outLen = Pixels(w, ht, c.Limits);
        byte[] packed = Bytes(s, 0x14, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgra = ClassicWave4Helper.UnpackLzss(packed, outLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(w, ht, ClassicWave4Helper.BgraToRgba(bgra, w, ht, w * 4, opaque: !hasAlpha))
        ]));
    }
}

public sealed class BlackRainbowBmzImageDecoder() : ClassicImage("image.blackrainbow.bmz", "BlackRainbow BMZ", "BlackRainbow", ".bmz")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ZLC3"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 12 && s.Length >= 12 && Magic(s, "ZLC3"u8) && s.ReadUInt32LE(4) >= 14;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int expected = Size(s.ReadUInt32LE(4), c.Limits.MaxDecodedImageBytes);
        byte[] packed = Bytes(s, 8, Size(s.Length - 8, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = ClassicWave4Helper.ReadZlibBounded(packed, 0, packed.Length, expected, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        var (w, ht, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}
