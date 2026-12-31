// Format references (MIT): GARbro-Mod ArcFormats/WildBug/ArcWBP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class WildBugWbpArchive()
    : ClassicArchive("archive.wildbug.wbp", "WildBug WBP", "WildBug", ".wbp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ARCFORM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x24 || l.MaxProbeBytes < 0x20 || !Magic(s, "ARCFORM"u8) || !Magic(s, " WBUG "u8, 8))
            return false;
        int version = s.ReadUInt8(7) - '0';
        if (version is < 2 or > 4) return false;
        int count = s.ReadInt32LE(0x10);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexOffset = s.ReadUInt32LE(0x14);
        long indexSize = s.ReadUInt32LE(0x18);
        long dataOffset = s.ReadUInt32LE(0x1C);
        return indexSize <= l.MaxIndexBytes &&
               dataOffset >= indexOffset && dataOffset <= s.Length &&
               indexOffset + indexSize <= s.Length &&
               (version != 4 || s.Length >= 0x824);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(7) - '0';
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        long indexOffset = s.ReadUInt32LE(0x14);
        long indexSize = Size(s.ReadUInt32LE(0x18), c.Limits.MaxIndexBytes);
        Bounds(indexOffset, indexSize, s.Length);
        return version == 4
            ? ReadV4(s, count, indexOffset, indexSize, c)
            : ReadV3(s, count, indexOffset, indexOffset + indexSize, c);
    }

    private static List<Item> ReadV3(IBinarySource s, int count, long indexOffset, long indexEnd, OperationContext c)
    {
        var items = new List<Item>(count);
        byte[] nameBuf = new byte[0x100];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(indexOffset, 0x14, indexEnd);
            int nameLen = s.ReadUInt8(indexOffset + 9);
            Require(nameLen > 0, "Empty WildBug WBP entry name length.");
            Bounds(indexOffset + 0x14, nameLen, indexEnd);
            s.ReadExactlyAt(indexOffset + 0x14, nameBuf.AsSpan(0, nameLen));
            string rawName = Sjis.GetString(nameBuf, 0, nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                "Invalid WildBug WBP entry name.");
            long off = s.ReadUInt32LE(indexOffset);
            long size = s.ReadUInt32LE(indexOffset + 4);
            Bounds(off, size, s.Length);
            items.Add(new Item(safeName, off, size, size));
            indexOffset += 0x14L + nameLen;
        }
        return items;
    }

    private static List<Item> ReadV4(IBinarySource s, int count, long indexOffset, long indexSize, OperationContext c)
    {
        Bounds(0x24, 0x800, s.Length);
        byte[] dirPtrBytes = Bytes(s, 0x24, 0x400, 0x400);
        byte[] resPtrBytes = Bytes(s, 0x424, 0x400, 0x400);
        long indexEnd = checked(indexOffset + indexSize);
        byte[] nameBuf = new byte[0x100];

        var dirTable = new Dictionary<int, string>();
        int dirSteps = 0;
        for (int i = 0; i < 0x100; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long dirOff = U32(dirPtrBytes, i * 4);
            if (dirOff == 0) continue;
            while (dirOff + 4 <= indexEnd)
            {
                if (++dirSteps > c.Limits.MaxEntryCount + 256)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "WBP V4 directory chain limit exceeded.");
                byte hash = s.ReadUInt8(dirOff);
                if (hash != i) break;
                int nameLen = s.ReadUInt8(dirOff + 1);
                int dirId = s.ReadUInt16LE(dirOff + 2);
                Bounds(dirOff + 4, nameLen, indexEnd);
                s.ReadExactlyAt(dirOff + 4, nameBuf.AsSpan(0, nameLen));
                byte sum = 0;
                for (int j = 0; j < nameLen; j++) sum = unchecked((byte)(sum + nameBuf[j]));
                Require(hash == sum, "Invalid WildBug WBP V4 directory checksum.");
                dirTable[dirId] = Sjis.GetString(nameBuf, 0, nameLen).TrimStart('\\', '/');
                dirOff += 5L + nameLen;
            }
        }

        var items = new List<Item>(count);
        for (int i = 0; i < 0x100; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long resOff = U32(resPtrBytes, i * 4);
            if (resOff == 0) continue;
            while (resOff + 0x14 <= indexEnd)
            {
                byte hash = s.ReadUInt8(resOff);
                if (hash != i) break;
                int nameLen = s.ReadUInt8(resOff + 1);
                int dirId = s.ReadUInt16LE(resOff + 2);
                Bounds(resOff + 0x14, nameLen, indexEnd);
                s.ReadExactlyAt(resOff + 0x14, nameBuf.AsSpan(0, nameLen));
                byte sum = 0;
                for (int j = 0; j < nameLen; j++) sum = unchecked((byte)(sum + nameBuf[j]));
                Require(hash == sum, "Invalid WildBug WBP V4 resource checksum.");
                Require(dirTable.TryGetValue(dirId, out string? dirName), "Missing WildBug WBP V4 directory ID.");
                string fileName = Sjis.GetString(nameBuf, 0, nameLen);
                string combined = string.IsNullOrEmpty(dirName) ? fileName : $"{dirName}{fileName}";
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(combined, out string safeName),
                    "Invalid WildBug WBP V4 entry path.");
                long off = s.ReadUInt32LE(resOff + 4);
                long size = s.ReadUInt32LE(resOff + 8);
                Bounds(off, size, s.Length);
                items.Add(new Item(safeName, off, size, size));
                Size(items.Count, c.Limits.MaxEntryCount);
                long step = (0x18L + nameLen) & ~3L;
                Require(step > 0, "Invalid WildBug WBP V4 record stride.");
                resOff += step;
            }
        }
        return items;
    }
}
