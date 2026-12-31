// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// DenSDK DAF2 (ref ArcFormats/DenSDK/ArcDAF.cs; also supports 48B MapleColors2 records)
public sealed class CadathDaf2ArchiveFormat()
    : ClassicArchive("archive.densdk.daf2", "DenSDK DAF2", "DenSDK", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DAF2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x34 || !Magic(s, "DAF2"u8)) return false;
        uint key = ReadKey(s);
        long count = s.ReadUInt32LE(8) ^ key;
        long packed = s.ReadUInt32LE(0x10) ^ key;
        long unpacked = s.ReadUInt32LE(0x14) ^ key;
        return count > 0 && count <= limits.MaxEntryCount && unpacked >= count * 0x18L &&
               checked(0x30L + packed) <= s.Length;
    }

    private static uint ReadKey(IBinarySource s) =>
        ((uint)s.ReadUInt8(0x20) << 24) | ((uint)s.ReadUInt8(0x25) << 16) |
        ((uint)s.ReadUInt8(0x2A) << 8) | s.ReadUInt8(0x2F);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint key = ReadKey(s);
        int count = Size(s.ReadUInt32LE(8) ^ key, c.Limits.MaxEntryCount);
        long packedSize = s.ReadUInt32LE(0x10) ^ key;
        int unpackedSize = Size(s.ReadUInt32LE(0x14) ^ key, c.Limits.MaxIndexBytes);
        bool indexPacked = s.ReadUInt32LE(0x18) == 1;
        long headerBase = s.ReadUInt32LE(0x1C) ^ key;
        long baseOffset = headerBase >= 0x30L + (indexPacked ? packedSize : unpackedSize) && headerBase <= s.Length
            ? headerBase : 0x30L + (indexPacked ? packedSize : unpackedSize);
        byte[] index = indexPacked
            ? Inflate(Bytes(s, 0x30, packedSize, c.Limits.MaxIndexBytes), unpackedSize, c.Limits.MaxIndexBytes, true)
            : Bytes(s, 0x30, unpackedSize, c.Limits.MaxIndexBytes);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 0x18 <= index.Length);
            int entrySize = Size(U32(index, p) ^ key, index.Length - p);
            /*
             * Two layouts exist:
             *   compact: 0x14-byte header (packed flag at 0x10), then a variable-length name;
             *   legacy : 0x34-byte header (packed flag at 0x30), then a name.
             * MapleColors2 has compact records longer than 0x34 (e.g. 0x38 for a 0x24-byte
             * name), so record length alone cannot identify the layout. Choose the layout
             * whose packed flag is 0/1 and whose name is non-empty printable text.
             */
            Require(entrySize >= 0x18);
            bool compact = entrySize <= 0x34;
            if (entrySize > 0x34)
            {
                bool compactFlag = (U32(index, p + 0x10) ^ key) <= 1;
                bool legacyFlag = (U32(index, p + 0x30) ^ key) <= 1;
                bool compactName = IsPlausibleEntryName(index.AsSpan(p + 0x14, entrySize - 0x14));
                bool legacyName = IsPlausibleEntryName(index.AsSpan(p + 0x34, entrySize - 0x34));
                if (compactFlag && compactName)
                    compact = true;
                else if (legacyFlag && legacyName)
                    compact = false;
                else if (compactName && !legacyName)
                    compact = true;
                else
                    compact = false;
            }
            else
            {
                Require(IsPlausibleEntryName(index.AsSpan(p + 0x14, entrySize - 0x14)));
            }
            long off = checked(baseOffset + (U32(index, p + 4) ^ key));
            long size = U32(index, p + 8) ^ key;
            long unpacked = U32(index, p + 0xC) ^ key;
            bool isPacked = (compact ? U32(index, p + 0x10) : U32(index, p + 0x30)) != 0;
            int nameOff = compact ? 0x14 : 0x34;
            string entryName = Name(index.AsSpan(p + nameOff, entrySize - nameOff));
            p += entrySize;
            Bounds(off, size, s.Length);
            if (isPacked)
            {
                yield return new(entryName, off, size, unpacked, ctx =>
                {
                    long budget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(size + unpacked), budget);
                    return Inflate(Bytes(s, off, size, budget), unpacked, budget, true);
                });
            }
            else
            {
                long cleanSize = unpacked > 0 && unpacked <= size ? unpacked : size;
                yield return new(entryName, off, cleanSize);
            }
        }
    }

    private static bool IsPlausibleEntryName(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end == 0) return false;
        ReadOnlySpan<byte> name = end < 0 ? bytes : bytes[..end];
        if (name.IsEmpty) return false;
        foreach (byte value in name)
        {
            if (value < 0x20 || value == 0x7F) return false;
        }
        return true;
    }
}
