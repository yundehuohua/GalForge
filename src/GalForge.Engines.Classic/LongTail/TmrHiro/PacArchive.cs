// Format reference (MIT): GARbro-Mod ArcFormats/Tmr-Hiro/ArcPAC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TmrHiroPacArchive()
    : ClassicArchive("archive.tmrhiro.pac", "Tmr-Hiro PAC", "TmrHiro", ".pac")
{
    private static bool TryReadItems(string name, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        if (!LongTailProbe.Possible(s, l, 15)) return false;
        int count = s.ReadInt16LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int nameLen = s.ReadUInt8(2);
        if (nameLen == 0) return false;
        long dataOffset = s.ReadUInt32LE(3);
        if (dataOffset >= s.Length || dataOffset > l.MaxIndexBytes) return false;

        long v1Size = 7L + (nameLen + 8L) * count;
        long v2Size = v1Size + 4L * count;
        int version = dataOffset == v1Size ? 1 : dataOffset == v2Size ? 2 : 0;
        if (version == 0) return false;

        string arcStem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        bool isGrdArc = arcStem.Contains("grd", StringComparison.OrdinalIgnoreCase);
        bool isSrpArc = arcStem.Equals("srp", StringComparison.OrdinalIgnoreCase);

        var list = new List<Item>(count);
        long pos = 7;
        byte[] nameBuf = new byte[nameLen];
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            s.ReadExactlyAt(pos, nameBuf);
            pos += nameLen;
            string rawName;
            try { rawName = Name(nameBuf); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string entryName))
                return false;

            long relOff, size;
            if (version == 1)
            {
                relOff = s.ReadUInt32LE(pos);
                size = s.ReadUInt32LE(pos + 4);
                pos += 8;
            }
            else
            {
                relOff = s.ReadInt64LE(pos);
                size = s.ReadUInt32LE(pos + 8);
                pos += 12;
                if (relOff < 0) return false;
            }
            long absOff = dataOffset + relOff;
            if (absOff < dataOffset || absOff > s.Length - size) return false;

            bool isSrp = false;
            if (size >= 4)
            {
                uint sig = s.ReadUInt32LE(absOff);
                if (sig == 0x5367674Fu)
                {
                    entryName = Path.ChangeExtension(entryName, ".ogg");
                }
                else if (isGrdArc && (sig & 0xFF) is 1 or 2)
                {
                    entryName = Path.ChangeExtension(entryName, ".grd");
                }
                else if (s.ReadUInt32LE(absOff + size - 4) == 0x030010u)
                {
                    isSrp = true;
                    if (isSrpArc) entryName = Path.ChangeExtension(entryName, ".srp");
                }
            }

            if (isSrp)
            {
                list.Add(new Item(entryName, absOff, size, size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, absOff, size, max, ctx.CancellationToken);
                    if (data.Length < 4) return data;
                    int recordCount = I32(data, 0);
                    if (recordCount <= 0) return data;
                    byte[] copy = (byte[])data.Clone();
                    int p = 4;
                    for (int r = 0; r < recordCount && p + 6 <= copy.Length; r++)
                    {
                        if ((r & 0xFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        int chunkSize = U16(copy, p) - 4;
                        p += 6;
                        if (chunkSize < 0 || p + chunkSize > copy.Length)
                            return data;
                        for (int j = 0; j < chunkSize; j++, p++)
                            copy[p] = Wave2.RotR8(copy[p], 4);
                    }
                    return copy;
                }));
            }
            else
            {
                list.Add(new Item(entryName, absOff, size, size));
            }
        }
        items = list;
        return items.Count > 0;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && TryReadItems(name, s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadItems(name, s, c.Limits, c.CancellationToken, out var items), "Invalid Tmr-Hiro PAC archive.");
        return items;
    }
}
