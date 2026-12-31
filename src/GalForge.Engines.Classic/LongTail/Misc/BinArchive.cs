// Format reference (MIT): GARbro-Mod ArcFormats/Misc/ArcBIN.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MiscBinArchive()
    : ClassicArchive("archive.misc.bin", "Misc BIN", "Misc", ".bin")
{
    private readonly record struct MiscRecord(string Path, long Offset, long Size, long UnpackedSize, bool IsPacked);

    private static bool TryReadRecords(string name, IBinarySource s, ResourceLimits l, CancellationToken ct, out List<MiscRecord> records)
    {
        records = [];
        if (!LongTailProbe.Possible(s, l, 12)) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 8L;
        if (indexBytes > l.MaxIndexBytes) return false;
        long firstOffset = s.ReadUInt32LE(4);
        if (firstOffset != 4L + indexBytes || firstOffset >= s.Length) return false;

        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        bool isMsg = stem.Equals("msg", StringComparison.OrdinalIgnoreCase);
        var list = new List<MiscRecord>(count);
        long prevEnd = firstOffset;

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long rawOff = s.ReadUInt32LE(4L + i * 8L);
            long rawSize = s.ReadUInt32LE(8L + i * 8L);
            if (rawOff < prevEnd || rawOff >= s.Length) return false;

            string entryName = $"{stem}#{i:D5}";
            if (isMsg)
            {
                if (rawSize == 0 || rawOff + 4 > s.Length) return false;
                long packedSize = s.ReadUInt32LE(rawOff);
                long dataOff = rawOff + 4;
                if (packedSize == 0 || dataOff > s.Length - packedSize) return false;
                prevEnd = dataOff + packedSize;
                list.Add(new MiscRecord(entryName, dataOff, packedSize, rawSize, IsPacked: true));
            }
            else
            {
                if (rawSize < 12 || rawOff > s.Length - rawSize) return false;
                long pos = s.ReadUInt32LE(rawOff + 4);
                uint rawLen = s.ReadUInt32LE(rawOff + 8);
                uint flags = rawLen >> 30;
                long unpackedSize = rawLen & 0x3FFFFFFFu;
                if (pos < 12 || pos > rawSize || unpackedSize == 0) return false;

                bool isPacked = flags == 0;
                long dataOff;
                long dataSize;
                if (isPacked)
                {
                    if (pos + 4 > rawSize) return false;
                    dataSize = s.ReadUInt32LE(rawOff + pos);
                    dataOff = rawOff + pos + 4;
                    if (dataSize == 0 || pos + 4 + dataSize > rawSize) return false;
                }
                else
                {
                    dataSize = unpackedSize;
                    dataOff = rawOff + pos;
                    if (pos + dataSize > rawSize) return false;
                }
                if (dataOff > s.Length - dataSize) return false;
                if (!isPacked && dataSize >= 4)
                {
                    string ext = Wave2.DetectExt(s.ReadBytesAt(dataOff, (int)Math.Min(12, dataSize)));
                    if (ext != ".bin") entryName += ext;
                }
                prevEnd = rawOff + rawSize;
                list.Add(new MiscRecord(entryName, dataOff, dataSize, unpackedSize, isPacked));
            }
        }

        records = list;
        return records.Count > 0;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && TryReadRecords(name, s, l, CancellationToken.None, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadRecords(name, s, c.Limits, c.CancellationToken, out var records), "Invalid Misc BIN archive.");
        foreach (var rec in records)
        {
            if (!rec.IsPacked)
            {
                yield return new Item(rec.Path, rec.Offset, rec.Size, rec.Size);
            }
            else
            {
                yield return new Item(rec.Path, rec.Offset, rec.Size, rec.UnpackedSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(rec.UnpackedSize, max);
                    byte[] packed = Bytes(s, rec.Offset, rec.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave2.Lzss(packed, outLen, 0, 0xFEE, ctx.CancellationToken);
                });
            }
        }
    }
}
