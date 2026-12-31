// Format references (MIT): GARbro-Mod ArcFormats/ScrPlayer/ArcPAK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ScrPlayerPakArchive()
    : ClassicArchive("archive.scrplayer.pak", "ScrPlayer PAK", "ScrPlayer", ".pak")
{
    private static readonly uint[] EncryptionKey =
    [
        0x305325A0u, 0x306F308Cu, 0x672C5742u, 0x5C0B5343u,
        0x8457306Eu, 0x72694F5Cu, 0x30423067u, 0x0000308Bu
    ];

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("pack"u8, 0), U32("pac2"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "pack"u8) && !Magic(s, "pac2"u8)) return false;
        uint indexSize = s.ReadUInt32LE(4);
        return indexSize >= 0x10 && indexSize <= l.MaxIndexBytes && 8L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexSize = s.ReadUInt32LE(4);
        int idxLen = Size(indexSize, c.Limits.MaxIndexBytes);
        Bounds(8, idxLen, s.Length);
        bool encrypted = s.ReadUInt8(3) == (byte)'2';

        byte[] index;
        if (encrypted)
        {
            int padded = (idxLen + 3) & ~3;
            index = new byte[padded];
            s.ReadExactlyAt(8, index.AsSpan(0, idxLen));
            int wordCount = padded / 4;
            for (int i = 0; i < wordCount; i++)
            {
                uint w = U32(index, i * 4) ^ EncryptionKey[i & 7];
                BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(i * 4, 4), w);
            }
        }
        else
        {
            index = Bytes(s, 8, idxLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        }

        int align = TestAlign(index, idxLen, 8) ? 8 : 4;
        var items = TryReadEntries(index, idxLen, s.Length, align, c.Limits.MaxEntryCount, c.CancellationToken);
        if (items is null && align == 8)
            items = TryReadEntries(index, idxLen, s.Length, 4, c.Limits.MaxEntryCount, c.CancellationToken);
        Require(items is not null && items.Count > 0, "Invalid ScrPlayer PAK index.");
        return items!;
    }

    private static bool TestAlign(byte[] index, int idxLen, int align)
    {
        if (idxLen < 9) return false;
        int firstOff = I32(index, 0);
        int firstSize = I32(index, 4);
        int secondOff = (firstOff + firstSize + 7) & -8;
        int nameLen = index[8];
        int nextPos = ((align + 1 + nameLen) & -align) + 8;
        return nextPos >= 0 && nextPos + 4 <= idxLen && I32(index, nextPos) == secondOff;
    }

    private static List<Item>? TryReadEntries(
        byte[] index, int idxLen, long maxOffset, int align, int maxEntries, CancellationToken ct)
    {
        var list = new List<Item>();
        int pos = 0;
        while (pos + 9 <= idxLen)
        {
            if ((list.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            uint offset = U32(index, pos);
            if (offset == 0) break;
            uint size = U32(index, pos + 4);
            int nameLen = index[pos + 8];
            if (nameLen == 0 || pos + 9 + nameLen > idxLen) return null;
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 9, nameLen));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath)) return null;
            if ((long)offset + size > maxOffset) return null;

            list.Add(new Item(safePath, offset, size, size));
            if (list.Count > maxEntries) return null;
            int step = ((align + 1 + nameLen) & -align) + 8;
            if (step <= 8) return null;
            pos += step;
        }
        return list;
    }
}
