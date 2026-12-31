// Format reference (MIT): GARbro-Mod ArcFormats/Sviu/ArcPKZ.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SviuPkzArchive()
    : ClassicArchive("archive.sviu.pkz", "SVIU PKZ0", "Sviu", ".pkz")
{
    private const string KeyParamName = "pkz_key";
    private const int RecordSize = 0x2C;

    private static readonly Wave6Schemes.SchemeCache<List<byte[]>> KnownKeys = Wave6Schemes.CreateCache(LoadKnownKeys);

    private static List<byte[]> LoadKnownKeys()
    {
        var list = new List<byte[]>();
        foreach (var el in Wave6Schemes.GetObjectValues("PKZ", "KnownSchemes"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: > 0 })
                list.Add(key);
        }
        return list;
    }

    protected override bool HasProtection(string name, IBinarySource source) => true;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PKZ0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 + RecordSize || l.MaxProbeBytes < 8 || !Magic(s, "PKZ0"u8))
            return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long dataOffset = 0x14L + (long)count * RecordSize;
        return dataOffset <= s.Length && dataOffset - 8 <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long dataOffset = 0x14L + checked((long)count * RecordSize);
        long indexLen = Size(dataOffset - 8, c.Limits.MaxIndexBytes);
        Bounds(8, indexLen, s.Length);
        byte[] encIndex = Bytes(s, 8, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);

        string? explicitKey = Key(c, KeyParamName);
        var candidates = new List<byte[]>();
        if (explicitKey is not null)
        {
            if (Wave6Batch4Helper.TryParseHexBytes(explicitKey, out byte[] hex))
                candidates.Add(hex);
            try
            {
                byte[] sjis = Sjis.GetBytes(explicitKey);
                if (sjis.Length > 0)
                {
                    byte[] shifted = new byte[sjis.Length];
                    for (int i = 0; i < sjis.Length; i++) shifted[i] = unchecked((byte)(sjis[i] + 6));
                    candidates.Add(shifted);
                    candidates.Add(sjis);
                }
            }
            catch (EncoderFallbackException)
            {
                byte[] utf8 = Utf8.GetBytes(explicitKey);
                if (utf8.Length > 0) candidates.Add(utf8);
            }
        }
        else
        {
            candidates.AddRange(KnownKeys.Value);
        }

        foreach (byte[] key in candidates)
        {
            if (key.Length == 0) continue;
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] trial = (byte[])encIndex.Clone();
            DecryptInPlace(trial, key);
            if (!TryParseDirectory(trial, count, dataOffset, s.Length, out var records))
                continue;

            byte[] matchedKey = key;
            var items = new List<Item>(records.Count);
            foreach (var (path, offset, size) in records)
            {
                items.Add(new Item(path, offset, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                    DecryptInPlace(data, matchedKey);
                    return SviuCompression.UnpackScriptIfNeeded(data, max, ctx.CancellationToken);
                }, SkipOpenIntegrityCheck: true));
            }
            return items;
        }

        throw Protected(missing: explicitKey is null, KeyParamName);
    }

    private static bool TryParseDirectory(
        byte[] index, int count, long dataOffset, long fileLength, out List<(string Path, long Offset, long Size)> records)
    {
        records = new List<(string, long, long)>(count);
        int pos = 0x0C;
        for (int i = 0; i < count; i++, pos += RecordSize)
        {
            if (pos + RecordSize > index.Length) return false;
            string rawName;
            try { rawName = Name(index.AsSpan(pos, 0x20)); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path))
                return false;
            long size = U32(index, pos + 0x20);
            long offset = dataOffset + U32(index, pos + 0x24);
            if (offset > fileLength - size) return false;
            records.Add((path, offset, size));
        }
        return records.Count > 0;
    }

    internal static void DecryptInPlace(Span<byte> data, ReadOnlySpan<byte> key)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = unchecked((byte)((data[i] ^ key[i % key.Length]) + 0x80));
    }
}
