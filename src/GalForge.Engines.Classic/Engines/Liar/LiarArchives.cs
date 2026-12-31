// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

// Liar-soft XFL (ref ArcFormats/Liar/ArcXFL.cs)
public sealed class LiarXflArchiveFormat()
    : ClassicArchive("archive.liar.xfl", "Liar-soft XFL", "Liar-soft", ".xfl")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LB\x01\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 52 || !Magic(s, "LB\x01\0"u8)) return false;
        long dirSize = s.ReadUInt32LE(4), count = s.ReadUInt32LE(8);
        return count > 0 && count <= limits.MaxEntryCount && dirSize >= count * 40 && 12 + dirSize <= s.Length;
    }

    private const int MaxNestingDepth = 8;
    private const int MaxDirectories = 4096;

    private sealed class XflFrame(byte[] table, int count, long dataOff, long maxOff, string dir, int depth)
    {
        public byte[] Table { get; } = table;
        public int Count { get; } = count;
        public long DataOff { get; } = dataOff;
        public long MaxOff { get; } = maxOff;
        public string Dir { get; } = dir;
        public int Depth { get; } = depth;
        public int NextIndex { get; set; }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long used = 0;
        long pathBytes = 0;
        int emitted = 0;
        int visitedDirs = 0;
        var stack = new Stack<XflFrame>();
        stack.Push(LoadDir(s, 0, s.Length, "", 0, c, ref used, ref visitedDirs));
        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (frame.NextIndex >= frame.Count)
            {
                stack.Pop();
                continue;
            }
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = frame.NextIndex++ * 40;
            string rawName = Name(frame.Table.AsSpan(p, 32));
            string full = string.IsNullOrEmpty(frame.Dir) ? rawName : $"{frame.Dir}/{rawName}";
            pathBytes = checked(pathBytes + (long)full.Length * 2L);
            Size(pathBytes, c.Limits.MaxMetadataBytes);
            long off = checked(frame.DataOff + U32(frame.Table, p + 32));
            long size = U32(frame.Table, p + 36);
            Bounds(off, size, frame.MaxOff);
            if (rawName.EndsWith(".xfl", StringComparison.OrdinalIgnoreCase) && size >= 52 && Magic(s, "LB\x01\0"u8, off))
            {
                stack.Push(LoadDir(s, off, off + size, full, frame.Depth + 1, c, ref used, ref visitedDirs));
            }
            else
            {
                Size(emitted + 1L, c.Limits.MaxEntryCount);
                emitted++;
                yield return new(full, off, size);
            }
        }
    }

    private static XflFrame LoadDir(IBinarySource s, long baseOff, long maxOff, string dir, int depth,
        OperationContext c, ref long used, ref int visitedDirs)
    {
        Require(depth <= MaxNestingDepth, "XFL nesting depth exceeded.");
        Require(++visitedDirs <= MaxDirectories, "XFL directory count exceeded.");
        long dirSize = s.ReadUInt32LE(baseOff + 4);
        int count = Size(s.ReadUInt32LE(baseOff + 8), c.Limits.MaxEntryCount);
        long dataOff = checked(baseOff + dirSize + 12);
        Require(dirSize >= count * 40L && dataOff <= maxOff);
        byte[] table = Bytes(s, baseOff + 12, count * 40L, checked(c.Limits.MaxIndexBytes - used));
        used = checked(used + table.Length);
        return new XflFrame(table, count, dataOff, maxOff, dir, depth);
    }
}

// Liar-soft LWG
public sealed class LiarLwgArchiveFormat() : ClassicArchive("archive.liar.lwg", "Liar-soft LWG", "Liar-soft", ".lwg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic([0x4C, 0x47, 0x01, 0x00]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 28 || l.MaxProbeBytes < 24 || !Magic(s, [0x4C, 0x47, 0x01, 0x00])) return false;
        int count = s.ReadInt32LE(12);
        long dirSize = s.ReadUInt32LE(20);
        return count > 0 && count <= l.MaxEntryCount && 28L + dirSize <= s.Length && dirSize <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int canvasH = checked((int)s.ReadUInt32LE(4));
        int canvasW = checked((int)s.ReadUInt32LE(8));
        int count = Size(s.ReadInt32LE(12), c.Limits.MaxEntryCount);
        int dirSize = Size(s.ReadUInt32LE(20), c.Limits.MaxIndexBytes);
        byte[] dir = Bytes(s, 24, dirSize, c.Limits.MaxIndexBytes);
        long dataLenOff = 24L + dirSize;
        long dataSize = s.ReadUInt32LE(dataLenOff);
        long dataOff = dataLenOff + 4;
        long dataEnd = checked(dataOff + dataSize);
        Require(dataEnd <= s.Length, "LWG data section exceeds archive length.");

        int p = 0;
        for (int i = 0; i < count; i++)
        {
            Require(p + 18 <= dir.Length, "Truncated LWG directory.");
            int posX = I32(dir, p);
            int posY = I32(dir, p + 4);
            long off = checked(dataOff + U32(dir, p + 9));
            long size = U32(dir, p + 13);
            int nameLen = dir[p + 17];
            Require(p + 18 + nameLen <= dir.Length, "Truncated LWG entry name.");
            string entryName = NameLenient(dir.AsSpan(p + 18, nameLen)) + ".wcg";
            p += 18 + nameLen;
            if (size == 0) continue;
            Bounds(off, size, dataEnd);
            var meta = new Dictionary<string, string>
            {
                ["offsetX"] = posX.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["offsetY"] = posY.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["canvasWidth"] = canvasW.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["canvasHeight"] = canvasH.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            yield return new(entryName, off, size, Metadata: meta);
        }
    }
}
