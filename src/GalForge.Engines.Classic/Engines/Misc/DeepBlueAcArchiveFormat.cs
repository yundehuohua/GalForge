// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// DEEP BLUE AC (3LDK, ref ArcFormats/DeepBlue/ArcAC.cs)
public sealed class DeepBlueAcArchiveFormat()
    : ClassicArchive("archive.deepblue.ac", "DEEP BLUE AC", "DEEP BLUE", ".ac1", ".ac2", ".ac3", ".ac4", ".ac5")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 12 + 0x64) return false;
        long count = s.ReadUInt32LE(0), indexOff = s.ReadUInt32LE(4), dataOff = s.ReadUInt32LE(8);
        if (count <= 0 || count > limits.MaxEntryCount || indexOff < 12 ||
            checked(indexOff + count * 0x64L) != dataOff || dataOff > s.Length)
            return false;
        byte[] first = s.ReadBytesAt(indexOff, 0x64);
        for (int i = 0; i < first.Length; i++) first[i] = Wave2.RotL8((byte)(first[i] ^ 0xFF), 4);
        int end = first.AsSpan(0, 0x40).IndexOf((byte)0);
        if (end <= 0) return false;
        string entryName = Sjis.GetString(first, 0, end);
        long size = U32(first, 0x40), off = checked(dataOff + U32(first, 0x44));
        return Wave2.IsCleanName(entryName) && checked(off + size) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(0), c.Limits.MaxEntryCount);
        long indexOff = s.ReadUInt32LE(4), dataOff = s.ReadUInt32LE(8);
        byte[] index = Bytes(s, indexOff, count * 0x64L, c.Limits.MaxIndexBytes);
        for (int i = 0; i < index.Length; i++) index[i] = Wave2.RotL8((byte)(index[i] ^ 0xFF), 4);
        for (int i = 0, p = 0; i < count; i++, p += 0x64)
        {
            string entryName = Name(index.AsSpan(p, 0x40));
            long size = U32(index, p + 0x40), off = checked(dataOff + U32(index, p + 0x44));
            bool packed = U32(index, p + 0x48) == 1;
            long unpacked = U32(index, p + 0x4C);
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
