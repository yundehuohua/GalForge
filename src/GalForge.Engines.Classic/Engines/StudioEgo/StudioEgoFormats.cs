// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// StudioEgo/ArcEGO.cs::DatOpener (DAT/EGO/1, STRUCTURAL)
public sealed class StudioEgoDatArchiveFormat()
    : ClassicArchive("archive.ego.dat1", "Studio e.go! DAT Archive v1", "StudioEgo", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x18 || l.MaxProbeBytes < 0x18) return false;
        long dataOffset = 4L + s.ReadUInt32LE(0);
        if (dataOffset <= 0x14 || dataOffset >= s.Length || dataOffset - 4 > l.MaxIndexBytes) return false;
        long pos = 4;
        int count = 0;
        while (pos < dataOffset)
        {
            if (pos + 0x10 > dataOffset) return false;
            uint entryLen = s.ReadUInt32LE(pos);
            if (entryLen <= 0x10 || entryLen > 0x100 || pos + entryLen > dataOffset) return false;
            // Reserved field at +4 is 0 in DAT/EGO/1 (distinguishes from DAT/EGO/0 where +4 is offset >= dataOffset).
            if (s.ReadUInt32LE(pos + 4) != 0) return false;
            long off = s.ReadUInt32LE(pos + 8);
            long size = s.ReadUInt32LE(pos + 12);
            if (off < dataOffset || off + size > s.Length) return false;
            byte[] nameBytes = Bytes(s, pos + 0x10, entryLen - 0x10, 0x100);
            if (nameBytes[^1] != 0 || !Wave7Batch4Helper.IsCleanName(Wave7Batch4Helper.ReadCString(nameBytes)))
                return false;
            pos += entryLen;
            if (++count > l.MaxEntryCount) return false;
        }
        return pos == dataOffset && count > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOffset = 4L + s.ReadUInt32LE(0);
        Require(dataOffset > 0x14 && dataOffset < s.Length, "Invalid Studio e.go! DAT v1 header.");
        byte[] index = Bytes(s, 4, dataOffset - 4, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>();
        int pos = 0;
        while (pos < index.Length)
        {
            Require(pos + 0x10 <= index.Length, "Truncated DAT v1 index.");
            uint entryLen = U32(index, pos);
            Require(entryLen > 0x10 && entryLen <= 0x100 && pos + entryLen <= index.Length, "Invalid DAT v1 entry length.");
            long off = U32(index, pos + 8);
            uint size = U32(index, pos + 12);
            string entryName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 0x10, (int)entryLen - 0x10));
            Require(Wave7Batch4Helper.IsCleanName(entryName) && off >= dataOffset, "Invalid DAT v1 entry.");
            Bounds(off, size, s.Length);
            items.Add(new Item(entryName, off, size));
            Size(items.Count, c.Limits.MaxEntryCount);
            pos += (int)entryLen;
        }
        return items;
    }
}

// StudioEgo/ArcEGO.cs::OldDatOpener (DAT/EGO/0, STRUCTURAL)
public sealed class StudioEgoOldDatArchiveFormat()
    : ClassicArchive("archive.ego.dat0", "Studio e.go! DAT Archive v0", "StudioEgo", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x18 || l.MaxProbeBytes < 0x18) return false;
        long dataOffset = 4L + s.ReadUInt32LE(0);
        if (dataOffset <= 0x14 || dataOffset >= s.Length || dataOffset - 4 > l.MaxIndexBytes) return false;
        long pos = 4;
        int count = 0;
        while (pos < dataOffset)
        {
            if (pos + 0xC > dataOffset) return false;
            uint entryLen = s.ReadUInt32LE(pos);
            if (entryLen <= 0xC || entryLen > 0x100 || pos + entryLen > dataOffset) return false;
            long off = s.ReadUInt32LE(pos + 4);
            long size = s.ReadUInt32LE(pos + 8);
            if (off < dataOffset || off + size > s.Length) return false;
            byte[] nameBytes = Bytes(s, pos + 0xC, entryLen - 0xC, 0x100);
            if (nameBytes[^1] != 0 || !Wave7Batch4Helper.IsCleanName(Wave7Batch4Helper.ReadCString(nameBytes)))
                return false;
            pos += entryLen;
            if (++count > l.MaxEntryCount) return false;
        }
        return pos == dataOffset && count > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long dataOffset = 4L + s.ReadUInt32LE(0);
        Require(dataOffset > 0x14 && dataOffset < s.Length, "Invalid Studio e.go! DAT v0 header.");
        byte[] index = Bytes(s, 4, dataOffset - 4, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>();
        int pos = 0;
        while (pos < index.Length)
        {
            Require(pos + 0xC <= index.Length, "Truncated DAT v0 index.");
            uint entryLen = U32(index, pos);
            Require(entryLen > 0xC && entryLen <= 0x100 && pos + entryLen <= index.Length, "Invalid DAT v0 entry length.");
            long off = U32(index, pos + 4);
            uint size = U32(index, pos + 8);
            string entryName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos + 0xC, (int)entryLen - 0xC));
            Require(Wave7Batch4Helper.IsCleanName(entryName) && off >= dataOffset, "Invalid DAT v0 entry.");
            Bounds(off, size, s.Length);
            items.Add(new Item(entryName, off, size));
            Size(items.Count, c.Limits.MaxEntryCount);
            pos += (int)entryLen;
        }
        return items;
    }
}

// StudioEgo/ArcPAK0.cs::Pak0Opener (PAK0/EGO, MAGIC)
public sealed class StudioEgoPak0ArchiveFormat()
    : ClassicArchive("archive.ego.pak0", "Studio e.go! PAK0 Archive", "StudioEgo", ".dat", ".pak")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x304B4150u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10) return false;
        if (s.ReadUInt32LE(0) != 0x304B4150u) return false; // "PAK0"
        uint dataOff = s.ReadUInt32LE(4);
        int dirCount = s.ReadInt32LE(8);
        int fileCount = s.ReadInt32LE(0xC);
        if (dataOff <= 0x14 || dataOff >= s.Length || dataOff > l.MaxIndexBytes) return false;
        if (dirCount <= 0 || dirCount > l.MaxEntryCount || fileCount <= 0 || fileCount > l.MaxEntryCount) return false;
        return 0x10L + (long)dirCount * 8L + (long)fileCount * 0x10L <= dataOff;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint dataOff = s.ReadUInt32LE(4);
        int dirCount = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        int fileCount = Size(s.ReadInt32LE(0xC), c.Limits.MaxEntryCount);
        byte[] index = Bytes(s, 0, Size(dataOff, c.Limits.MaxIndexBytes), c.Limits.MaxIndexBytes, c.CancellationToken);

        int tablePos = 0x10;
        int namePos = checked(tablePos + dirCount * 8 + fileCount * 0x10);
        Require(namePos <= index.Length, "Truncated PAK0 index.");

        string ReadNextName()
        {
            Require(namePos < index.Length, "Truncated PAK0 name table.");
            int len = index[namePos++];
            Require(namePos + len <= index.Length, "Truncated PAK0 entry name.");
            string n = Wave7Batch4Helper.ReadCString(index.AsSpan(namePos, len));
            namePos += len;
            return n;
        }

        var parents = new int[dirCount];
        var lastIdx = new int[dirCount];
        var dirNames = new string[dirCount];
        for (int i = 0; i < dirCount; i++)
        {
            parents[i] = I32(index, tablePos);
            lastIdx[i] = I32(index, tablePos + 4);
            Require(parents[i] >= -1 && parents[i] < dirCount && parents[i] != i, "Invalid PAK0 directory parent.");
            dirNames[i] = parents[i] != -1 ? ReadNextName() : string.Empty;
            tablePos += 8;
        }

        string GetDirPath(int idx)
        {
            var parts = new List<string>(2);
            var seen = new HashSet<int>();
            for (int cur = idx; parents[cur] != -1; cur = parents[cur])
            {
                Require(seen.Add(cur), "Cyclic PAK0 directory tree.");
                parts.Add(dirNames[cur]);
            }
            parts.Reverse();
            return string.Join('/', parts);
        }

        var items = new List<Item>(fileCount);
        int current = 0;
        for (int i = 0; i < dirCount; i++)
        {
            string parentDir = GetDirPath(i);
            while (current < lastIdx[i])
            {
                Require(current < fileCount && tablePos + 0x10 <= index.Length, "Invalid PAK0 file entry count.");
                string fileName = ReadNextName();
                string entryPath = string.IsNullOrEmpty(parentDir) ? fileName : $"{parentDir}/{fileName}";
                Require(Wave7Batch4Helper.IsCleanName(entryPath), "Invalid PAK0 entry name.");
                long off = U32(index, tablePos);
                uint size = U32(index, tablePos + 4);
                tablePos += 0x10;
                current++;
                Bounds(off, size, s.Length);
                bool maybeScript = size > 0x1C && Magic(s, "SCR "u8, off);
                Func<OperationContext, byte[]>? decode = maybeScript
                    ? ctx =>
                    {
                        byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        DecryptScript(data);
                        return data;
                    }
                    : null;
                items.Add(new Item(entryPath, off, size, size, decode));
            }
        }
        return items;
    }

    private static void DecryptScript(byte[] script)
    {
        if (script.Length <= 0x1C || !script.AsSpan(0, 4).SequenceEqual("SCR "u8)) return;
        uint version = U32(script, 4);
        uint method = U32(script, 8);
        if (version == 0 || method is not (1 or 2)) return;
        int length = I32(script, 0x10);
        if (length < 4 || 0x14L + length > script.Length) return;
        uint key = U32(script, 0xC);
        int count = length / 4;
        int pos = 0x14;
        for (int i = 0; i < count; i++, pos += 4)
        {
            if ((i & 0xFF) == 0)
                key = method == 1 ? (key == 0 ? 1u : 0u) : ~key;
            key += 0x7654321u;
            BinaryPrimitives.WriteUInt32LittleEndian(script.AsSpan(pos, 4), U32(script, pos) ^ key);
        }
    }
}

// StudioEgo/ImageANT.cs::AntFormat (ANT, IMAGE)
public sealed class StudioEgoAntImageDecoder()
    : ClassicImage("image.ego.ant", "Studio e.go! ANT Bitmap", "StudioEgo", ".ant")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x49544E41u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x18) return false;
        if (s.ReadUInt32LE(0) != 0x49544E41u) return false; // "ANTI"
        uint w = s.ReadUInt32LE(0xC);
        uint h = s.ReadUInt32LE(0x10);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        return (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(0xC), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x10), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] data = Bytes(s, 0x18, s.Length - 0x18, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaLen];
        int src = 0, dst = 0;
        for (int y = 0; y < h; y++)
        {
            while (dst < rgbaLen)
            {
                Require(src < data.Length, "Truncated ANT row.");
                byte a = data[src++];
                if (a == 0)
                {
                    Require(src < data.Length, "Truncated ANT RLE stream.");
                    byte count = data[src++];
                    if (count == 0) break;
                    Require(dst + count * 4 <= rgbaLen);
                    dst += count * 4;
                }
                else
                {
                    Require(src + 3 <= data.Length && dst + 4 <= rgbaLen, "Truncated ANT pixel data.");
                    rgba[dst] = data[src + 2];
                    rgba[dst + 1] = data[src + 1];
                    rgba[dst + 2] = data[src];
                    rgba[dst + 3] = a;
                    src += 3;
                    dst += 4;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
