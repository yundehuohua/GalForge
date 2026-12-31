// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Terios ARCX (ref ArcFormats/ArcARCX.cs)
public sealed class TeriosArcxArchiveFormat()
    : ClassicArchive("archive.terios.arcx", "Terios ARCX", "Terios / ARCX", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARCX"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x90 && Magic(s, "ARCX"u8) &&
        s.ReadUInt32LE(4) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(0x10L + count * 128L) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x10, count * 128L, c.Limits.MaxIndexBytes);
        for (int i = 0, p = 0; i < count; i++, p += 128)
        {
            string entryName = Name(table.AsSpan(p, 100));
            long off = U32(table, p + 100), size = U32(table, p + 104), unpacked = U32(table, p + 108);
            bool packed = table[p + 119] != 0;
            Bounds(off, size, s.Length);
            yield return packed
                ? new(entryName, off, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpacked), budget);
                    return Wave2.Lzss(Bytes(s, off, size, budget), (int)unpacked);
                })
                : new(entryName, off, size);
        }
    }
}

// Entis / Terios PAC (structural .pac, fixed 0x40000 data base)
public sealed class EntisTeriosPacArchiveFormat()
    : ClassicArchive("archive.entis.teriospac", "Terios PAC", "Entis / Terios", ".pac")
{
    private const long DataBase = 0x40000;
    private const int MaxEntries = 0x2000;
    private static readonly Lazy<byte[]> DefaultPassword = new(() =>
        Sjis.GetBytes("パブロ・ディエゴ・ホセ・フランチスコ・ド・ポール・ジャン・ネボムチェーノ・クリスバン・ クリスピアノ・ド・ラ・ンチシュ・トリニダット・ルイス・イ・ピカソのシプリアーノ･サンティシマ･トリニダードは三位一体の事だったりする"));

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < DataBase || limits.MaxProbeBytes < 0x20) return false;
        byte[] buf = s.ReadBytesAt(0, 0x20);
        if (buf[0] == 0x20) return false;
        int nameLen = FindSpaceNameEnd(buf.AsSpan(0, 0x18));
        if (nameLen <= 0) return false;
        long off = checked(DataBase + U32(buf, 0x18));
        long size = U32(buf, 0x1C);
        return checked(off + size) <= s.Length;
    }

    private static int FindSpaceNameEnd(ReadOnlySpan<byte> nameBytes)
    {
        for (int i = 0; i < nameBytes.Length; i++)
        {
            if (nameBytes[i] < 0x20) return -1;
            if (nameBytes[i] == 0x20) return i;
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long indexOff = 0;
        while (indexOff + 0x20 <= s.Length && indexOff < DataBase && items.Count < MaxEntries)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] buf = Bytes(s, indexOff, 0x20, 0x20, c.CancellationToken);
            if (buf[0] == 0x20) break;
            int nameLen = FindSpaceNameEnd(buf.AsSpan(0, 0x18));
            Require(nameLen > 0, "Invalid Terios PAC entry name.");
            string entryName = Sjis.GetString(buf, 0, nameLen);
            long off = checked(DataBase + U32(buf, 0x18));
            long size = U32(buf, 0x1C);
            Bounds(off, size, s.Length);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            if (size > 0 && s.ReadUInt8(off) == 0)
            {
                items.Add(new Item(entryName, off, size, size - 1, ctx =>
                {
                    byte[] data = Bytes(s, off + 1, size - 1, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                    byte[] pw = DefaultPassword.Value;
                    int k = 0;
                    for (int j = 0; j < data.Length; j++)
                    {
                        data[j] ^= (byte)~pw[k++];
                        if (k >= pw.Length) k = 0;
                    }
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(entryName, off, size));
            }
            indexOff += 0x20;
        }
        Require(items.Count > 0 && items.Count < MaxEntries, "Invalid or empty Terios PAC archive.");
        return items;
    }
}
