// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// IKS NPSR archive (MAGIC)
public sealed class IksNpsrArchiveFormat()
    : ClassicArchive("archive.iks.npsr", "IKS NPSR", "IKS")
{
    private const byte DefaultKey = 0x66;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NPSR"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x10 || !Magic(s, "NPSR"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > Math.Min(0xFFFFF, l.MaxEntryCount)) return false;
        long indexSize = (long)count * 0x28;
        return indexSize <= l.MaxIndexBytes && 0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte key = Wave6Batch1Helper.TryParseOptionalByte(Key(c, "iks_key"), out byte k) ? k : DefaultKey;
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(checked((long)count * 0x28), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataOffset = 0x10L + indexSize;
        for (int i = 0, p = 0; i < count; i++, p += 0x28)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int nameLen = Math.Min(0x17, (int)index[p]);
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p + 1, nameLen));
            Require(Wave6Batch1Helper.IsCleanName(entryName), "Invalid IKS entry name.");
            long size = U32(index, p + 0x1C);
            long off = U32(index, p + 0x20);
            Require(off >= dataOffset, "IKS entry overlaps index.");
            Bounds(off, size, s.Length);
            long capOff = off, capSize = size;
            yield return new(entryName, capOff, capSize, capSize, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++) data[j] ^= key;
                return data;
            });
        }
    }
}
