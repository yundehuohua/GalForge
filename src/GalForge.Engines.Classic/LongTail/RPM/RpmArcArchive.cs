// Format references (MIT): GARbro-Mod ArcFormats/RPM/ArcARC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class RpmArcArchive() : LongTailArchive("RPM", "ARC", ".arc")
{
    private const int MinEntryLength = 0x1C;
    private static readonly int[] PossibleNameSizes = [0x20, 0x18, 0x10];

    private sealed record RpmScheme(string Keyword, int NameLength, int IndexOffset);
    private sealed record RpmEntry(string Name, long Offset, long Size, long Unpacked, bool Packed);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 4 + MinEntryLength)) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount || 4L + (long)count * MinEntryLength >= s.Length)
            return false;

        if (TryFindScheme(name, s, count, l, default, out _, out _, out _))
            return true;
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(0);
        Require(count > 0 && count <= c.Limits.MaxEntryCount, "Invalid RPM ARC count.");
        if (!TryResolveWithExplicit(name, s, count, c, out var entries))
            throw Protected(true, "rpm_keyword", "rpm_name_length", "rpm_index_offset");

        var list = new List<Item>(entries.Count);
        foreach (var e in entries)
        {
            var cap = e;
            if (cap.Size == 0)
            {
                list.Add(new Item(cap.Name, cap.Offset, 0, 0, _ => []));
            }
            else if (!cap.Packed)
            {
                list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Unpacked));
            }
            else
            {
                list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, cap.Offset, cap.Size, max, ctx.CancellationToken);
                    return Wave2.Lzss(packed, Size(cap.Unpacked, max), 0, 0xFEE, ctx.CancellationToken);
                }));
            }
        }
        return list;
    }

    private bool TryResolveWithExplicit(string name, IBinarySource s, int count, OperationContext c, out List<RpmEntry> entries)
    {
        entries = [];
        string? explicitKeyword = Key(c, "rpm_keyword");
        if (explicitKeyword is not null)
        {
            if (explicitKeyword.Length == 0)
                throw Protected(false, "rpm_keyword", "rpm_name_length", "rpm_index_offset");
            int[] nameSizes = Key(c, "rpm_name_length") is { } ns && int.TryParse(ns, out int pns) && pns is > 0 and <= 0x100
                ? [pns]
                : PossibleNameSizes;
            int[] idxOffsets = Key(c, "rpm_index_offset") is { } io && int.TryParse(io, out int pio) && pio is 4 or 8
                ? [pio]
                : [8, 4];
            foreach (int off in idxOffsets)
            {
                bool compressed = off == 4 || s.ReadUInt32LE(4) != 0;
                if (off == 8 && s.ReadUInt32LE(4) > 1) continue;
                foreach (int nl in nameSizes)
                {
                    if (TryReadIndex(s, count, new RpmScheme(explicitKeyword, nl, off), compressed, c.Limits, c.CancellationToken, out entries))
                        return true;
                }
            }
            throw Protected(false, "rpm_keyword", "rpm_name_length", "rpm_index_offset");
        }
        return TryFindScheme(name, s, count, c.Limits, c.CancellationToken, out _, out _, out entries);
    }

    private static bool TryFindScheme(
        string name, IBinarySource s, int count, ResourceLimits l, CancellationToken ct,
        out RpmScheme matched, out bool isCompressed, out List<RpmEntry> entries)
    {
        matched = null!;
        isCompressed = true;
        entries = [];

        if (GuessScheme(s, count, 4, out var guessed) &&
            TryReadIndex(s, count, guessed, true, l, ct, out entries))
        {
            matched = guessed;
            isCompressed = true;
            return true;
        }

        uint compFlag = s.Length >= 8 ? s.ReadUInt32LE(4) : 2;
        if (compFlag <= 1 && GuessScheme(s, count, 8, out guessed) &&
            TryReadIndex(s, count, guessed, compFlag != 0, l, ct, out entries))
        {
            matched = guessed;
            isCompressed = compFlag != 0;
            return true;
        }

        string baseName = Wave7Batch1Helper.BaseFileName(name);
        if (baseName.Equals("instdata.arc", StringComparison.OrdinalIgnoreCase))
        {
            foreach (int nl in PossibleNameSizes)
            {
                foreach (int off in new[] { 8, 4 })
                {
                    bool comp = off == 4 || compFlag != 0;
                    if (off == 8 && compFlag > 1) continue;
                    var inst = new RpmScheme("inst", nl, off);
                    if (TryReadIndex(s, count, inst, comp, l, ct, out entries))
                    {
                        matched = inst;
                        isCompressed = comp;
                        return true;
                    }
                }
            }
        }

        foreach (var el in Wave6Schemes.GetObjectValues("ARC/RPM", "KnownSchemes"))
        {
            ct.ThrowIfCancellationRequested();
            if (!el.TryGetProperty("Keyword", out var kEl) || kEl.ValueKind != JsonValueKind.String) continue;
            string? kw = kEl.GetString();
            if (string.IsNullOrEmpty(kw)) continue;
            int nl = el.TryGetProperty("NameLength", out var nlEl) ? nlEl.GetInt32() : 32;
            int off = el.TryGetProperty("IndexOffset", out var ioEl) ? ioEl.GetInt32() : 8;
            if (nl is <= 0 or > 0x100 || off is not (4 or 8)) continue;
            bool comp = off == 4 || compFlag != 0;
            if (off == 8 && compFlag > 1) continue;
            var cand = new RpmScheme(kw, nl, off);
            if (TryReadIndex(s, count, cand, comp, l, ct, out entries))
            {
                matched = cand;
                isCompressed = comp;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadIndex(
        IBinarySource s, int count, RpmScheme scheme, bool isCompressed,
        ResourceLimits l, CancellationToken ct, out List<RpmEntry> entries)
    {
        entries = [];
        int stride = scheme.NameLength + 12;
        long indexSize = (long)count * stride;
        if (indexSize <= 0 || indexSize > l.MaxIndexBytes || scheme.IndexOffset + indexSize > s.Length)
            return false;

        byte[] index = s.ReadBytesAt(scheme.IndexOffset, (int)indexSize);
        string kw = scheme.Keyword;
        for (int i = 0; i < index.Length; i++)
            index[i] = unchecked((byte)(index[i] + (byte)kw[i % kw.Length]));

        long dataOff = scheme.IndexOffset + indexSize;
        if (U32(index, scheme.NameLength + 8) != dataOff)
            return false;

        var list = new List<RpmEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * stride;
            string rawName = NameLenient(index.AsSpan(p, scheme.NameLength));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;
            p += scheme.NameLength;
            long unpacked = U32(index, p);
            long size = U32(index, p + 4);
            long off = U32(index, p + 8);
            if (size != 0 && (off < dataOff || off + size > s.Length))
                return false;
            list.Add(new RpmEntry(safeName, off, size, unpacked, isCompressed));
        }
        entries = list;
        return true;
    }

    private static bool GuessScheme(IBinarySource s, int count, int indexOffset, out RpmScheme scheme)
    {
        scheme = null!;
        int need = PossibleNameSizes[0] + 12;
        if (indexOffset + need > s.Length) return false;
        byte[] first = s.ReadBytesAt(indexOffset, need);
        Span<byte> keyBits = stackalloc byte[4];
        Span<byte> actualOff = stackalloc byte[4];

        foreach (int nameLen in PossibleNameSizes)
        {
            long firstOff = indexOffset + (long)count * (nameLen + 12);
            if (firstOff >= s.Length || firstOff > uint.MaxValue) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(actualOff, (uint)firstOff);
            for (int i = 0; i < 4; i++)
                keyBits[i] = unchecked((byte)(first[nameLen + 8 + i] - actualOff[i]));

            int firstMatch = ReverseFind(first, nameLen - 4, keyBits);
            if (firstMatch < 4) continue;
            int secondMatch = ReverseFind(first, firstMatch - 4, keyBits);
            if (secondMatch <= 0) continue;
            int keyLen = firstMatch - secondMatch;
            if (keyLen <= 0 || keyLen > 64) continue;
            byte[] key = new byte[keyLen];
            bool ok = true;
            for (int i = 0; i < keyLen; i++)
            {
                byte sym = unchecked((byte)-first[secondMatch + i]);
                if (sym is < 0x21 or > 0x7E) { ok = false; break; }
                key[(secondMatch + i) % keyLen] = sym;
            }
            if (ok)
            {
                scheme = new RpmScheme(Encoding.ASCII.GetString(key), nameLen, indexOffset);
                return true;
            }
        }
        return false;
    }

    private static int ReverseFind(byte[] array, int pos, ReadOnlySpan<byte> pattern)
    {
        int end = pattern.Length - 1;
        int patPos = end;
        for (int i = pos + patPos; i >= 0; i--)
        {
            if (i >= array.Length) continue;
            if (array[i] == pattern[patPos])
            {
                if (patPos == 0) return i;
                patPos--;
            }
            else if (patPos != end)
            {
                i += end - patPos;
                patPos = end;
            }
        }
        return -1;
    }
}
