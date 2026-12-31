// Format references (MIT): GARbro-Mod ArcFormats/Guyzware/ArcDat.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class GuyzwareGdpArchive() : LongTailArchive("Guyzware", "GDP", ".dat", ".gdp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 16)) return false;
        return TryParseIndex(s, l, default, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid Guyzware GDP archive.");
        return items;
    }

    private static bool TryParseIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount || count > 0xFFFF) return false;
        if (s.Length < 14) return false;
        long pos = 4;
        byte checkByte = s.ReadUInt8(pos);
        bool variable = checkByte is >= 1 and < 64;
        bool hasNonEmpty = false;
        var parsed = new List<(string Name, long Offset, long Size)>(count);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            string rawName;
            if (variable)
            {
                if (pos + 2 > s.Length) return false;
                pos++; // skip length byte
                int nameLen = 0;
                byte[] buf = new byte[260];
                while (true)
                {
                    if (pos >= s.Length || nameLen >= buf.Length) return false;
                    byte b = s.ReadUInt8(pos++);
                    if (b == 0) break;
                    buf[nameLen++] = b;
                }
                if (nameLen == 0) return false;
                try { rawName = Sjis.GetString(buf, 0, nameLen); }
                catch (DecoderFallbackException) { return false; }
            }
            else
            {
                if (pos + 32 > s.Length) return false;
                byte[] buf = s.ReadBytesAt(pos, 32);
                pos += 32;
                int end = buf.AsSpan().IndexOf((byte)0);
                var slice = end < 0 ? buf.AsSpan() : buf.AsSpan(0, end);
                while (!slice.IsEmpty && slice[^1] == (byte)' ') slice = slice[..^1];
                if (slice.IsEmpty) return false;
                try { rawName = Sjis.GetString(slice); }
                catch (DecoderFallbackException) { return false; }
            }

            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName)) return false;
            if (pos + 8 > s.Length) return false;
            long off = s.ReadUInt32LE(pos);
            long size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            if (pos > l.MaxIndexBytes + 4L) return false;
            if (off < 0 || size < 0 || off + size > s.Length) return false;
            if (size > 0) hasNonEmpty = true;
            parsed.Add((safeName, off, size));
        }

        if (!hasNonEmpty) return false;
        long indexEnd = pos;
        items = new List<Item>(parsed.Count);
        foreach (var e in parsed)
        {
            if (e.Offset < indexEnd) return false;
            items.Add(new Item(e.Name, e.Offset, e.Size));
        }
        return true;
    }
}
