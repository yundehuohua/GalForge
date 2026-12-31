// Format references (MIT): GARbro-Mod ArcFormats/Artdink/ArcDAT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ArtdinkDatArchive()
    : ClassicArchive("archive.artdink.dat", "Artdink PIDX DAT", "Artdink", ".dat")
{
    private const int MaxTableCount = 0x40000;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PIDX"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 0x28 || !Magic(s, "PIDX"u8)) return false;
        uint table2Count = s.ReadUInt32LE(0x10);
        uint table3Size = s.ReadUInt32LE(0x1C);
        if ((table2Count == 0 && table3Size == 0) || table2Count >= MaxTableCount) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid Artdink PIDX DAT.");
        return items;
    }

    private sealed record Table2Record(
        string Name, bool IsDir, uint ChildCount, uint ChildStart, long DataOffset, uint Unpacked, uint Packed);

    private static bool TryReadIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        uint table2Count = s.ReadUInt32LE(0x10);
        uint rootCount = s.ReadUInt32LE(0x14);
        uint table3Size = s.ReadUInt32LE(0x1C);
        if ((table2Count == 0 && table3Size == 0) || table2Count >= MaxTableCount) return false;

        var list = new List<Item>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (table2Count > 0)
        {
            if (!ReadTable2(s, l, table2Count, rootCount, list, names, ct))
                return false;
        }
        if (table3Size > 0)
        {
            ReadTable3(s, l, table3Size, list, names, ct);
        }
        if (list.Count == 0) return false;
        items = list;
        return true;
    }

    private static bool ReadTable2(
        IBinarySource s, ResourceLimits l, uint count, uint rootCount, List<Item> dir, HashSet<string> names, CancellationToken ct)
    {
        if (count > l.MaxEntryCount) return false;
        long tableOff = s.ReadUInt32LE(0x0C);
        long stringPool = s.ReadUInt32LE(0x20);
        long tableBytes = (long)count * 24L;
        if (tableBytes > l.MaxIndexBytes || tableOff + tableBytes > s.Length) return false;

        byte[] buf = Bytes(s, tableOff, tableBytes, l.MaxIndexBytes, ct);
        var records = new Table2Record[count];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 24;
            bool isDir = U32(buf, p) == 1;
            string name = ReadPoolString(s, stringPool + U32(buf, p + 4));
            if (isDir)
                records[i] = new Table2Record(name, true, U32(buf, p + 8), U32(buf, p + 0x0C), 0, 0, 0);
            else
                records[i] = new Table2Record(name, false, 0, 0, U32(buf, p + 0x0C), U32(buf, p + 0x10), U32(buf, p + 0x14));
        }

        var paths = new Dictionary<int, string>();
        var visited = new HashSet<int>();
        var stack = new Stack<(int Index, string Parent)>();
        int roots = (int)Math.Min(rootCount == 0 ? 1u : rootCount, count);
        for (int i = roots - 1; i >= 0; i--)
            stack.Push((i, string.Empty));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (idx, parent) = stack.Pop();
            if (idx < 0 || idx >= records.Length || !visited.Add(idx)) continue;
            var rec = records[idx];
            string path = parent.Length > 0 && rec.Name.Length > 0 ? $"{parent}/{rec.Name}" :
                          parent.Length > 0 ? parent : rec.Name;
            paths[idx] = path;
            if (!rec.IsDir) continue;
            long childEnd = Math.Min((long)rec.ChildStart + rec.ChildCount, records.Length);
            for (long cIdx = childEnd - 1; cIdx >= rec.ChildStart; cIdx--)
            {
                if (cIdx >= 0 && cIdx < records.Length)
                    stack.Push(((int)cIdx, path));
            }
        }

        foreach (var (idx, path) in paths)
        {
            var rec = records[idx];
            if (!rec.IsDir)
                AddFile(s, l, dir, names, path, rec.DataOffset, rec.Packed, rec.Unpacked);
        }
        for (int i = 0; i < records.Length; i++)
        {
            if (visited.Contains(i) || records[i].IsDir) continue;
            AddFile(s, l, dir, names, records[i].Name, records[i].DataOffset, records[i].Packed, records[i].Unpacked);
        }
        return true;
    }

    private static void ReadTable3(
        IBinarySource s, ResourceLimits l, uint tableSize, List<Item> dir, HashSet<string> names, CancellationToken ct)
    {
        long tableOff = s.ReadUInt32LE(0x18);
        if (tableOff + 4 > s.Length || tableOff + tableSize > s.Length) return;
        uint count = s.ReadUInt32LE(tableOff);
        if (count >= MaxTableCount || tableOff + 4L + (long)count * 4L > s.Length) return;

        for (uint i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            long ptr = tableOff + s.ReadUInt32LE(tableOff + 4 + i * 4L);
            if (ptr + 12 > s.Length) continue;
            long fstsOff = s.ReadUInt32LE(ptr + 8);
            if (fstsOff + 16 > s.Length || !Magic(s, "FSTS"u8, fstsOff)) continue;
            uint entCount = s.ReadUInt32LE(fstsOff + 4);
            uint entOff = s.ReadUInt32LE(fstsOff + 8);
            uint poolOff = s.ReadUInt32LE(fstsOff + 12);
            long entStart = fstsOff + entOff;
            if (entCount >= MaxTableCount || entStart + (long)entCount * 16L > s.Length) continue;

            for (uint j = 0; j < entCount; j++)
            {
                if ((j & 255) == 0) ct.ThrowIfCancellationRequested();
                if (dir.Count >= l.MaxEntryCount) return;
                long ep = entStart + j * 16L;
                string rawName = ReadPoolString(s, fstsOff + poolOff + s.ReadUInt32LE(ep));
                long dataOff = fstsOff + s.ReadUInt32LE(ep + 4);
                uint unpacked = s.ReadUInt32LE(ep + 8);
                uint packed = s.ReadUInt32LE(ep + 12);
                AddFile(s, l, dir, names, rawName, dataOff, packed, unpacked);
            }
        }
    }

    private static void AddFile(
        IBinarySource s, ResourceLimits l, List<Item> dir, HashSet<string> names,
        string rawPath, long offset, uint packed, uint unpacked)
    {
        if (dir.Count >= l.MaxEntryCount) return;
        if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawPath, out string safePath)) return;
        long physicalSize = packed > 0 ? packed : unpacked;
        if (offset < 0 || physicalSize < 0 || offset + physicalSize > s.Length) return;
        if (!names.Add(safePath)) return;

        long capOff = offset;
        long capSize = physicalSize;
        long capUnpacked = unpacked > 0 ? unpacked : physicalSize;
        dir.Add(new Item(safePath, capOff, capSize, capUnpacked, ctx =>
        {
            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
            byte[] data = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
            if (TryDecompressArz(data, max, ctx.CancellationToken, out byte[] output))
                return output;
            return data;
        }));
    }

    private static string ReadPoolString(IBinarySource s, long offset)
    {
        if (offset < 0 || offset >= s.Length) return string.Empty;
        int len = (int)Math.Min(0x400, s.Length - offset);
        byte[] buf = s.ReadBytesAt(offset, len);
        return Wave7Batch4Helper.ReadCString(buf);
    }

    private static bool TryDecompressArz(byte[] data, long maxBytes, CancellationToken ct, out byte[] output)
    {
        output = [];
        if (data.Length < 8) return false;
        bool hasPrefix = data.AsSpan(0, 3).SequenceEqual("ARZ"u8) || data.AsSpan(0, 3).SequenceEqual(" 3;"u8);
        if (!hasPrefix) return false;
        int mode = data[3] switch
        {
            (byte)'0' => 0,
            (byte)'1' => 1,
            _ => -1
        };
        if (mode < 0) return false;
        uint unpackedSize = U32(data, 4);
        if (unpackedSize == 0) return false;
        int outLen = Size(unpackedSize, maxBytes);

        int payloadLen = data.Length - 8;
        byte[] payload = new byte[payloadLen];
        for (int i = 0; i < payloadLen; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            payload[i] = (byte)(data[i + 8] ^ 0x72);
        }

        if (mode == 0)
        {
            int copy = Math.Min(payloadLen, outLen);
            output = new byte[copy];
            Buffer.BlockCopy(payload, 0, output, 0, copy);
            return true;
        }
        output = new byte[outLen];
        Wave7Batch4Helper.UnpackLzssInto(payload, output, ct);
        return true;
    }
}
