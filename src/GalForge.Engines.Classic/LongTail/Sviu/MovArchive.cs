// Format reference (MIT): GARbro-Mod ArcFormats/Sviu/VideoMOV.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SviuMovArchive()
    : ClassicArchive("archive.sviu.mov", "SVIU MOV1 Video", "Sviu", ".mov", ".jmv")
{
    private const int HeaderSize = 0x30;
    private const int RecordSize = 0x18;

    private static bool TryReadItems(string name, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (s.Length < HeaderSize + RecordSize || l.MaxProbeBytes < HeaderSize || !Magic(s, "MOV1"u8))
            return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount - 1) return false;
        long totalRecords = count + 1L;
        long indexBytes = totalRecords * RecordSize;
        if (indexBytes > l.MaxIndexBytes || HeaderSize + indexBytes > s.Length)
            return false;
        long dataOffset = s.ReadUInt32LE(0x2C);

        string baseName = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var list = new List<Item>(count + 1);
        long pos = HeaderSize;
        for (int i = 0; i < count; i++, pos += RecordSize)
        {
            ct.ThrowIfCancellationRequested();
            long size = s.ReadUInt32LE(pos + 4);
            long offset = dataOffset + s.ReadUInt32LE(pos + 0x10);
            if (offset > s.Length - size) return false;
            list.Add(new Item($"{baseName}#{i:D5}", offset, size, size));
        }

        long audioSize = s.ReadUInt32LE(pos + 4);
        long audioOff = dataOffset + s.ReadUInt32LE(pos + 0x10);
        if (audioOff > s.Length - audioSize) return false;
        list.Add(new Item($"{baseName}#audio", audioOff, audioSize, audioSize));

        items = list;
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryReadItems(name, s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadItems(name, s, c.Limits, c.CancellationToken, out var items), "Invalid MOV1 container.");
        return items;
    }
}
