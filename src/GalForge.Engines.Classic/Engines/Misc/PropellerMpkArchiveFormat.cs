// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Propeller MPK (tail XOR table, ref ArcFormats/Propeller/ArcMPK.cs; distinct from MAGES MPK)
public sealed class PropellerMpkArchiveFormat()
    : ClassicArchive("archive.propeller.mpk", "Propeller MPK", "Propeller", ".mpk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 48 || Magic(s, "MPK\0\0\0\x02\0"u8)) return false;
        long indexOff = s.ReadUInt32LE(0), count = s.ReadUInt32LE(4);
        if (indexOff < 8 || count <= 0 || count > limits.MaxEntryCount) return false;
        if (checked(indexOff + count * 40L) > s.Length) return false;
        byte[] first = s.ReadBytesAt(indexOff, 40);
        byte key = first[0x1F];
        for (int i = 0; i < first.Length; i++) first[i] ^= key;
        int start = first[0] == '\\' ? 1 : 0;
        int end = first.AsSpan(start, 0x20 - start).IndexOf((byte)0);
        if (end <= 0) return false;
        string entryName = Sjis.GetString(first, start, end);
        long off = U32(first, 0x20), size = U32(first, 0x24);
        return Wave2.IsCleanName(entryName) && off >= 8 && checked(off + size) <= indexOff;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = s.ReadUInt32LE(0);
        int count = Size(s.ReadUInt32LE(4), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, indexOff, count * 40L, c.Limits.MaxIndexBytes);
        byte key = table[0x1F];
        for (int i = 0; i < table.Length; i++) table[i] ^= key;
        for (int i = 0, p = 0; i < count; i++, p += 40)
        {
            int start = table[p] == '\\' ? 1 : 0;
            string entryName = Name(table.AsSpan(p + start, 0x20 - start));
            long off = U32(table, p + 0x20), size = U32(table, p + 0x24);
            Require(off >= 8);
            Bounds(off, size, s.Length);
            bool xorMsc = entryName.EndsWith(".msc", StringComparison.OrdinalIgnoreCase) && size > 0 && s.ReadUInt8(off) == 0x88;
            yield return xorMsc
                ? new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    for (int j = 0; j < data.Length; j++) data[j] ^= 0x88;
                    return data;
                })
                : new(entryName, off, size);
        }
    }
}
