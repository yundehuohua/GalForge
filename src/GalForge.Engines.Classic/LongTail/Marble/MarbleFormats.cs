// Format references (MIT): GARbro-Mod ArcFormats/Marble/ArcDNS.cs, ArcMBL.cs & VideoANIM.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MarbleDnsArchive()
    : LongTailArchive("Marble", "DNS", ".dns")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Wave7Batch1Helper.BaseFileName(name).EndsWith("data.dns", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!LongTailProbe.Possible(s, l, 16) || s.Length < 0x8000) return false;
        if (s.ReadUInt32LE(8) != 0x8000u) return false;
        string first = NameLenient(s.ReadBytesAt(0, 8));
        uint size = s.ReadUInt32LE(12);
        return !string.IsNullOrWhiteSpace(first) && !first.Any(char.IsControl) && 0x8000L + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        for (long pos = 0; pos < 0x8000; pos += 0x10)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] rec = s.ReadBytesAt(pos, 0x10);
            string rawName = Name(rec.AsSpan(0, 8));
            if (rawName.Length == 0) break;
            Require(!string.IsNullOrWhiteSpace(rawName) && !rawName.Any(char.IsControl), "Invalid Marble DNS entry name.");
            string entryName = Path.ChangeExtension(rawName, ".S");
            uint offset = U32(rec, 8);
            uint size = U32(rec, 12);
            Require(offset >= 0x8000u, "Marble DNS entry overlaps index.");
            Bounds(offset, size, s.Length);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);

            items.Add(new Item(entryName, offset, size, size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                for (int i = 0; i < data.Length; i++)
                {
                    if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[i] = unchecked((byte)-data[i]);
                }
                return data;
            }));
        }
        Require(items.Count > 0, "Empty Marble DNS archive.");
        return items;
    }
}

internal sealed class MarbleGraMblArchive()
    : LongTailArchive("Marble", "MBLGRA", ".mbl")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        if (!stem.Equals("mg_gra", StringComparison.OrdinalIgnoreCase)) return false;
        if (!LongTailProbe.Possible(s, l, 24)) return false;
        uint fnLen = s.ReadUInt32LE(0);
        int count = s.ReadInt32LE(4);
        if (fnLen is < 8 or > 0x40 || count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (8L + fnLen) * count;
        if (indexBytes > l.MaxIndexBytes || 8L + indexBytes > s.Length) return false;
        if (l.MaxProbeBytes < 8 + fnLen + 8) return true;

        byte[] first = s.ReadBytesAt(8, (int)fnLen + 8);
        string firstName = NameLenient(first.AsSpan(0, (int)fnLen));
        uint off = U32(first, (int)fnLen);
        uint sz = U32(first, (int)fnLen + 4);
        return !string.IsNullOrWhiteSpace(firstName) && !firstName.Any(char.IsControl) &&
               off >= 8L + indexBytes && (long)off + sz <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int fnLen = (int)s.ReadUInt32LE(0);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        Require(fnLen is >= 8 and <= 0x40, "Invalid Marble MBL/GRA header.");
        int stride = fnLen + 8;
        long dataFloor = Table(s, c.Limits, 8, count, stride);
        byte[] index = Bytes(s, 8, (long)count * stride, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * stride;
            string rawName = Name(index.AsSpan(p, fnLen));
            if (rawName.Length == 0) break;
            Require(!string.IsNullOrWhiteSpace(rawName) && !rawName.Any(char.IsControl), "Invalid Marble MBL/GRA entry name.");
            string entryName = Path.ChangeExtension(rawName.ToLowerInvariant(), ".bmp");
            uint offset = U32(index, p + fnLen);
            uint size = U32(index, p + fnLen + 4);
            Require(offset >= dataFloor, "Marble MBL/GRA entry overlaps index.");
            Bounds(offset, size, s.Length);

            if (size > 0 && s.ReadUInt8(offset) == 0x78)
            {
                items.Add(new Item(entryName, offset, size, Decode: ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, offset, size, max, ctx.CancellationToken);
                    return Wave7Batch4Helper.UnpackZlibBounded(packed, max, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(entryName, offset, size));
            }
        }
        Require(items.Count > 0 && !(items.Count == 1 && count > 1), "Invalid Marble MBL/GRA directory.");
        return items;
    }
}

internal sealed class MarbleMblArchive()
    : LongTailArchive("Marble", "MBL", ".mbl", ".dns")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 24)) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint fnLen = s.ReadUInt32LE(4);
        if (fnLen is > 0 and <= 0xFF && TryValidateLayout(s, l, count, (int)fnLen, 8)) return true;
        if (TryValidateLayout(s, l, count, 0x10, 4)) return true;
        return TryValidateLayout(s, l, count, 0x38, 4);
    }

    private static bool TryValidateLayout(IBinarySource s, ResourceLimits l, int count, int fnLen, long indexStart)
    {
        int stride = fnLen + 8;
        long indexBytes = (long)count * stride;
        if (indexBytes > l.MaxIndexBytes || indexStart + indexBytes > s.Length) return false;
        if (indexStart + stride > l.MaxProbeBytes) return false;

        int parsed = 0;
        long pos = indexStart;
        long floor = indexStart + indexBytes;
        int checkCount = Math.Min(count, 4);
        for (int i = 0; i < checkCount; i++, pos += stride)
        {
            if (pos + stride > l.MaxProbeBytes) break;
            byte[] rec = s.ReadBytesAt(pos, stride);
            string? entryName = ParseEntryName(rec.AsSpan(0, fnLen));
            if (entryName is null) break;
            uint off = U32(rec, fnLen);
            uint sz = U32(rec, fnLen + 4);
            if (off < floor || (long)off + sz > s.Length) return false;
            parsed++;
        }
        return parsed > 0 && !(parsed == 1 && count > 1 && checkCount > 1 && pos + stride <= l.MaxProbeBytes);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        uint fnLen = s.ReadUInt32LE(4);
        List<Item>? items = null;
        if (fnLen is > 0 and <= 0xFF)
            items = TryReadIndex(name, s, count, (int)fnLen, 8, c);
        items ??= TryReadIndex(name, s, count, 0x10, 4, c);
        items ??= TryReadIndex(name, s, count, 0x38, 4, c);
        Require(items is { Count: > 0 }, "Invalid Marble MBL index.");
        return items!;
    }

    private List<Item>? TryReadIndex(string archiveName, IBinarySource s, int count, int fnLen, long indexStart, OperationContext c)
    {
        int stride = fnLen + 8;
        long indexBytes = (long)count * stride;
        if (indexBytes > c.Limits.MaxIndexBytes || indexStart + indexBytes > s.Length) return null;

        byte[] index = Bytes(s, indexStart, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        long floor = indexStart + indexBytes;
        bool stemIsData = Path.GetFileNameWithoutExtension(archiveName).EndsWith("_data", StringComparison.OrdinalIgnoreCase);

        var parsed = new List<(string Name, uint Offset, uint Size)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * stride;
            string? entryName = ParseEntryName(index.AsSpan(p, fnLen));
            if (entryName is null) break;
            uint offset = U32(index, p + fnLen);
            uint size = U32(index, p + fnLen + 4);
            if (offset < floor || (long)offset + size > s.Length) return null;
            parsed.Add((entryName, offset, size));
        }
        if (parsed.Count == 0 || (parsed.Count == 1 && count > 1)) return null;

        bool archiveHasScripts = stemIsData || parsed.Any(e => e.Name.EndsWith(".s", StringComparison.OrdinalIgnoreCase));
        byte[]? scriptKey = archiveHasScripts ? ResolveScriptKey(c) : null;

        var items = new List<Item>(parsed.Count);
        Span<byte> head = stackalloc byte[2];
        foreach (var (rawName, offset, size) in parsed)
        {
            string entryName = rawName;
            bool isScript = stemIsData || entryName.EndsWith(".s", StringComparison.OrdinalIgnoreCase);
            if (!isScript && string.IsNullOrEmpty(Path.GetExtension(entryName)) && size >= 2)
            {
                s.ReadExactlyAt(offset, head);
                if (head.SequenceEqual("YB"u8)) entryName += ".prs";
                else if (head.SequenceEqual("YP"u8)) entryName += ".yp";
            }

            if (isScript)
            {
                byte[]? capKey = scriptKey;
                items.Add(new Item(entryName, offset, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                    if (capKey is null)
                    {
                        for (int j = 0; j < data.Length; j++)
                        {
                            if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                            data[j] = unchecked((byte)-data[j]);
                        }
                    }
                    else if (capKey.Length > 0)
                    {
                        for (int j = 0; j < data.Length; j++)
                        {
                            if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                            data[j] ^= capKey[j % capKey.Length];
                        }
                    }
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(entryName, offset, size));
            }
        }
        return items;
    }

    private byte[]? ResolveScriptKey(OperationContext c)
    {
        string? explicitKey = Key(c, "mbl_password") ?? Key(c, "mbl_key");
        if (explicitKey is not null)
            return Sjis.GetBytes(explicitKey);

        string? title = Key(c, "mbl_title");
        if (!string.IsNullOrEmpty(title))
        {
            var map = Wave6Schemes.GetStringMap("MBL", "KnownKeys");
            if (map.TryGetValue(title, out string? pass))
                return Sjis.GetBytes(pass);
            throw Protected(false, "mbl_password", "mbl_title");
        }
        return null;
    }

    private static string? ParseEntryName(ReadOnlySpan<byte> raw)
    {
        int nul = raw.IndexOf((byte)0);
        ReadOnlySpan<byte> baseBytes = nul < 0 ? raw : raw[..nul];
        if (baseBytes.IsEmpty) return null;
        string name;
        try { name = Sjis.GetString(baseBytes); }
        catch (DecoderFallbackException) { return null; }
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) return null;

        if (nul >= 0 && raw.Length - nul > 1)
        {
            ReadOnlySpan<byte> extRest = raw[(nul + 1)..];
            int extNul = extRest.IndexOf((byte)0);
            if (extNul >= 0) extRest = extRest[..extNul];
            if (!extRest.IsEmpty)
            {
                try
                {
                    string ext = Sjis.GetString(extRest);
                    if (!string.IsNullOrWhiteSpace(ext) && !ext.Any(char.IsControl))
                        name = Path.ChangeExtension(name, ext);
                }
                catch (DecoderFallbackException)
                {
                    // Keep base name if trailing padding is non-SJIS.
                }
            }
        }
        return name.ToLowerInvariant();
    }
}

internal sealed class MarbleAnimArchive()
    : LongTailArchive("Marble", "ANIM", ".anim", ".ani")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!LongTailProbe.Possible(s, l, 0x18)) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if (s.ReadInt32LE(4) != 0x21) return false;
        int width = s.ReadInt32LE(8);
        int height = s.ReadInt32LE(12);
        if (width is <= 0 or > 0x1000 || height is <= 0 or > 0x1000) return false;
        uint audioSize = s.ReadUInt32LE(0x10);
        uint audioOff = s.ReadUInt32LE(0x14);
        if (audioSize > 0 && (audioOff >= s.Length || audioSize > s.Length - audioOff)) return false;

        long tableEnd = 0x18L + (long)count * 14L;
        if (tableEnd > s.Length || (long)count * 14L > l.MaxIndexBytes) return false;
        if (tableEnd > l.MaxProbeBytes) return false;

        long offPos = 0x18L + (long)count * 6L;
        long sizePos = offPos + (long)count * 4L;
        for (int i = 0; i < count; i++)
        {
            uint off = s.ReadUInt32LE(offPos + i * 4L);
            uint sz = s.ReadUInt32LE(sizePos + i * 4L);
            if (off < tableEnd || sz == 0 || (long)off + sz > s.Length) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        uint audioSize = s.ReadUInt32LE(0x10);
        uint audioOff = s.ReadUInt32LE(0x14);
        long offPos = checked(0x18L + (long)count * 6L);
        long sizePos = checked(offPos + (long)count * 4L);
        long tableEnd = checked(sizePos + (long)count * 4L);
        Size((long)count * 14L, c.Limits.MaxIndexBytes);
        Bounds(0, tableEnd, s.Length);

        byte[] table = Bytes(s, offPos, (long)count * 8L, c.Limits.MaxIndexBytes, c.CancellationToken);
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var items = new List<Item>(count + (audioSize > 0 ? 1 : 0));
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            uint off = U32(table, i * 4);
            uint sz = U32(table, (count + i) * 4);
            Require(off >= tableEnd && sz > 0, "Invalid Marble ANIM frame placement.");
            Bounds(off, sz, s.Length);
            items.Add(new Item($"{stem}#{i:D5}.jpg", off, sz));
        }
        if (audioSize > 0)
        {
            Bounds(audioOff, audioSize, s.Length);
            items.Add(new Item($"{stem}#audio.way", audioOff, audioSize));
        }
        return items;
    }
}
