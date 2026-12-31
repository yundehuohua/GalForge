// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// SH System HXP (Him4/SHS6/Him5/SHS7)
public sealed class SHSystemHxpArchiveFormat() : ClassicArchive("archive.shsystem.hxp", "SH System HXP", "SHSystem", ".hxp")
{
    public override FormatProbeHints ProbeHints =>
        new(MagicDwordsLE: [U32("Him4"u8, 0), U32("SHS6"u8, 0), U32("Him5"u8, 0), U32("SHS7"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 8) return false;
        if (!Magic(s, "Him4"u8) && !Magic(s, "SHS6"u8) && !Magic(s, "Him5"u8) && !Magic(s, "SHS7"u8)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        bool isV5 = Magic(s, "Him5"u8) || Magic(s, "SHS7"u8);
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        var rawEntries = new List<(string Name, long Offset)>(count);
        if (!isV5)
        {
            byte[] offsets = Bytes(s, 8, (long)count * 4L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                long off = U32(offsets, i * 4);
                Require(off + 8 <= s.Length, "Invalid HXP entry offset.");
                rawEntries.Add(($"{i:D5}", off));
            }
        }
        else
        {
            byte[] sections = Bytes(s, 8, (long)count * 8L, c.Limits.MaxIndexBytes);
            for (int i = 0; i < count; i++)
            {
                int secSize = I32(sections, i * 8);
                long secOff = U32(sections, i * 8 + 4);
                if (secSize <= 0) continue;
                Bounds(secOff, secSize, s.Length);
                byte[] sec = Bytes(s, secOff, secSize, c.Limits.MaxIndexBytes);
                int p = 0;
                while (p < sec.Length)
                {
                    int recSize = sec[p];
                    if (recSize < 5 || p + recSize > sec.Length) break;
                    long off = BinaryPrimitives.ReadUInt32BigEndian(sec.AsSpan(p + 1, 4));
                    Require(off + 8 <= s.Length, "Invalid HXP5 entry offset.");
                    string entryName = NameLenient(sec.AsSpan(p + 5, recSize - 5));
                    rawEntries.Add((Wave5Shared.SafeNameOrFallback(entryName, $"{rawEntries.Count:D5}"), off));
                    p += recSize;
                }
            }
        }

        foreach (var (rawName, off) in rawEntries)
        {
            long packed = s.ReadUInt32LE(off);
            long unpacked = s.ReadUInt32LE(off + 4);
            bool isPacked = packed != 0;
            long size = isPacked ? packed : unpacked;
            long dataOff = off + 8;
            Bounds(dataOff, size, s.Length);
            string entryName = rawName;
            if (string.IsNullOrEmpty(Path.GetExtension(entryName)))
            {
                try
                {
                    byte[] sig = isPacked
                        ? Wave5Shared.UnpackShs(Bytes(s, dataOff, Math.Min(size, 0x20), 0x20), 4, 4, CancellationToken.None)
                        : Wave5Shared.ReadRawPrefixOrSniff(s, dataOff, size);
                    if (sig.Length >= 4) entryName += Wave2.DetectExt(sig);
                }
                catch { }
            }
            if (!isPacked)
                yield return new(entryName, dataOff, size);
            else
                yield return new(entryName, dataOff, size, unpacked, ctx =>
                {
                    byte[] raw = Bytes(s, dataOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave5Shared.UnpackShs(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
        }
    }
}
