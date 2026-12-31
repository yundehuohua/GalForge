// Format reference (MIT): GARbro-Mod ArcFormats/StudioJikkenshitsu/ArcUMPK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class StudioJikkenshitsuUmpkArchive()
    : ClassicArchive("archive.studiojikkenshitsu.umpk", "StudioJikkenshitsu UMPK", "StudioJikkenshitsu", ".pac", ".umpk")
{
    private static bool TryReadItems(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (s.Length < 0x26 || l.MaxProbeBytes < 0x26 || !Magic(s, "UMPK0001"u8))
            return false;
        long hdrNameLen = s.ReadUInt8(0x18);
        long baseOffset = 0x1AL + hdrNameLen;
        if (baseOffset + 12 > s.Length || s.ReadUInt32LE(baseOffset) != 0)
            return false;
        int count = s.ReadInt32LE(baseOffset + 8);
        if (count <= 0 || count > l.MaxEntryCount) return false;

        long indexStart = baseOffset + 12;
        long pos = indexStart;
        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (pos + 20 > s.Length || pos - indexStart > l.MaxIndexBytes) return false;
            long recLen = s.ReadUInt32LE(pos);
            long size = s.ReadUInt32LE(pos + 4);
            long relOff = s.ReadUInt32LE(pos + 8);
            uint id = s.ReadUInt32LE(pos + 12);
            uint nameLen = s.ReadUInt32LE(pos + 16);
            if (recLen < 16 + nameLen || nameLen == 0 || nameLen > 4096 || pos + 20 + nameLen > s.Length)
                return false;
            string rawName = Name(s.ReadBytesAt(pos + 20, (int)nameLen));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path))
                return false;
            long absOff = 8L + baseOffset + relOff;
            if (absOff > s.Length - size) return false;
            byte key = GetEntryKey(rawName, (uint)size, id);
            list.Add(new Item(path, absOff, size, size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, absOff, size, max, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++)
                {
                    if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[j] ^= key;
                }
                return data;
            }));
            pos += recLen + 4;
            if (pos > s.Length || pos - indexStart > l.MaxIndexBytes) return false;
        }
        items = list;
        return items.Count > 0;
    }

    internal static byte GetEntryKey(string name, uint size, uint id)
    {
        uint nameSum = 0;
        for (int i = 0; i < name.Length; i++)
            nameSum += name[i];
        uint key = unchecked(size + id);
        key = unchecked(key + nameSum + (key >> 8) + (key >> 16) + (key >> 24));
        key &= 0xFF;
        return key == 0 ? (byte)0x37 : (byte)key;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadItems(s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadItems(s, c.Limits, c.CancellationToken, out var items), "Invalid UMPK archive.");
        return items;
    }
}
