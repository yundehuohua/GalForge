// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// LunaSoft PAK ("ぱく", magic 82 CF 82 AD, ref ArcFormats/LunaSoft/ArcPAC.cs)
public sealed class LeafPakuArchiveFormat()
    : ClassicArchive("archive.lunasoft.paku", "LunaSoft PAK (ぱく)", "LunaSoft", ".pac")
{
    private static readonly byte[] PakuMagic = [0x82, 0xCF, 0x82, 0xAD];

    // Gracefully probe optional Wave2Schemes.json (PAK/LEAF) without failing when absent.
    private static readonly Lazy<bool> HasOptionalScheme = new(() =>
    {
        using var doc = Wave2.TryLoadEmbeddedJson("GalForge.Wave2Schemes.json");
        return doc is not null && doc.RootElement.TryGetProperty("PAK/LEAF", out _);
    });

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(PakuMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x11C && Magic(s, PakuMagic) &&
        s.ReadUInt32LE(4) is > 0 and var count && count <= limits.MaxEntryCount &&
        s.ReadUInt32LE(8) < s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        _ = HasOptionalScheme.Value;
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        long baseOff = s.ReadUInt32LE(8);
        var items = TryRead(s, count, baseOff, longOffsets: false, c.Limits.MaxIndexBytes)
            ?? TryRead(s, count, baseOff, longOffsets: true, c.Limits.MaxIndexBytes)
            ?? throw new InvalidDataException("Invalid LunaSoft PAK index.");
        return items;
    }

    private static List<Item>? TryRead(IBinarySource s, int count, long baseOff, bool longOffsets, long maxIndex)
    {
        int sizePos = longOffsets ? 0x108 : 0x104;
        int stride = sizePos + 8;
        if (checked(0x10L + (long)count * stride) > s.Length) return null;
        byte[] table = Bytes(s, 0x10, (long)count * stride, maxIndex);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += stride)
        {
            uint nameLen = U32(table, p + sizePos + 4);
            if (nameLen is 0 or > 0x100) return null;
            string entryName = Name(table.AsSpan(p, (int)nameLen));
            if (!Wave2.IsCleanName(entryName)) return null;
            long relOff = longOffsets ? Wave2.I64(table, p + 0x100) : U32(table, p + 0x100);
            long size = U32(table, p + sizePos);
            if (relOff < 0 || relOff > s.Length - baseOff) return null;
            long off = baseOff + relOff;
            if (size < 0 || size > s.Length - off) return null;
            items.Add(new(entryName, off, size));
        }
        return items;
    }
}
