// Format reference (MIT): GARbro-Mod ArcFormats/Masys/ArcMGD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MasysMgdArchive()
    : ClassicArchive("archive.masys.mgd", "Masys MGD", "Masys", ".mgd")
{
    internal static ReadOnlySpan<byte> NameKey => "Powerd by Masys"u8;

    internal static void DecryptName(Span<byte> buffer)
    {
        ReadOnlySpan<byte> key = NameKey;
        for (int i = 0; i < buffer.Length; i++)
            buffer[i] ^= key[i % key.Length];
    }

    private static bool TryReadEntries(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (s.Length < 0x2C || l.MaxProbeBytes < 0x24 || !Magic(s, "MGD"u8) || Magic(s, "MGD "u8))
            return false;
        int count = s.ReadInt16LE(0x20);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int flag = s.ReadUInt16LE(3);

        var parsed = new List<(string Path, long Offset, long Size)>(count);
        long pos = 0x22;
        byte[] nameBuf = new byte[64];
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (pos + 2 > s.Length || pos - 0x22 > l.MaxIndexBytes) return false;
            int nameSize = s.ReadUInt8(pos + 1);
            if (nameSize == 0 || pos + 2 + nameSize + 8 > s.Length) return false;
            if (nameSize > nameBuf.Length) nameBuf = new byte[nameSize];
            s.ReadExactlyAt(pos + 2, nameBuf.AsSpan(0, nameSize));
            if (flag == 100) DecryptName(nameBuf.AsSpan(0, nameSize));
            string rawName;
            try { rawName = Sjis.GetString(nameBuf.AsSpan(0, nameSize)); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string cleanName))
                return false;
            pos += 2 + nameSize;
            long size = s.ReadUInt32LE(pos);
            long offset = s.ReadUInt32LE(pos + 4);
            pos += 8;
            if (pos - 0x22 > l.MaxIndexBytes || offset > s.Length - size)
                return false;
            parsed.Add((cleanName, offset, size));
        }

        items = new List<Item>(count);
        foreach (var (path, offset, size) in parsed)
        {
            if (offset < pos) return false;
            items.Add(new Item(path, offset, size, size));
        }
        return items.Count > 0;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadEntries(s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadEntries(s, c.Limits, c.CancellationToken, out var items), "Invalid MGD index.");
        return items;
    }
}
