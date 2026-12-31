// Format references (MIT): GARbro-Mod ArcFormats/NekoNyan/ArcDAT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class NekoNyanDatArchive()
    : ClassicFormat("archive.nekonyan.dat", "NekoNyan DAT", "NekoNyan", ".dat"), IArchiveFormat
{
    private sealed record Variant(
        string Id,
        int CountStartIndex,
        uint Mult,
        uint Add,
        int ShiftL,
        uint Add2,
        uint Mask,
        int ShiftR,
        int Mod1,
        byte AddConst,
        int Mod2,
        byte FinalXor);

    private static readonly Variant[] Variants =
    [
        new("V10", 4, 0x1CDF, 0xA74C, 17, 0x38, 0xEF, 1, 253, 0x03, 89, 0x99),
        new("V11", 3, 0x131C, 0xA740, 7, 0x9C, 0xCE, 3, 179, 0x03, 89, 0x77),
        new("V12", 4, 0x1CDF, 0xA74C, 17, 0x38, 0xEF, 1, 253, 0x00, 59, 0x99),
        new("V13", 3, 0x1704, 0xA140, 7, 0x155, 0xDC, 2, 235, 0x1F, 87, 0xA5),
    ];

    private static readonly Dictionary<string, string> KnownExeVariants = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Aokana.exe"] = "V10",
        ["AokanaEXTRA1.exe"] = "V10",
        ["Kinkoi.exe"] = "V10",
        ["AokanaEXTRA2.exe"] = "V11",
        ["Clover Days Plus.exe"] = "V12",
        ["KoiChoco.exe"] = "V13",
    };

    private sealed record ParsedEntry(string Path, uint Offset, uint Size, uint Key);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 1040) || l.MaxProbeBytes < 1040)
            return false;
        foreach (var variant in Variants)
        {
            if (TryParse(s, variant, l, CancellationToken.None, probeOnly: true, out _))
                return true;
        }
        return false;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName) && source.Length >= 1040, "Invalid NekoNyan DAT archive.");

            var ordered = await ResolveVariantOrderAsync(context).ConfigureAwait(false);
            bool explicitSelection = Key(context, "nekonyan_version") is not null || Key(context, "nekonyan_game") is not null;

            foreach (var variant in ordered)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!TryParse(source, variant, context.Limits, context.CancellationToken, probeOnly: false, out var parsed))
                    continue;

                var entries = new List<Wave6Batch4Helper.SessionEntry>(parsed.Count);
                foreach (var e in parsed)
                {
                    Variant capVariant = variant;
                    entries.Add(new Wave6Batch4Helper.SessionEntry(e.Path, e.Offset, e.Size, e.Size, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] data = Bytes(source, e.Offset, e.Size, max, ctx.CancellationToken);
                        Decrypt(data, e.Key, capVariant, ctx.CancellationToken);
                        return data;
                    }));
                }
                var metadata = new Dictionary<string, string> { ["variant"] = variant.Id };
                return Result<IArchiveSession>.Ok(
                    new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, metadata: metadata));
            }
            if (explicitSelection)
                throw Protected(false, "nekonyan_version", "nekonyan_game");
            throw new InvalidDataException("Unrecognized NekoNyan DAT structure.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private async ValueTask<List<Variant>> ResolveVariantOrderAsync(OperationContext c)
    {
        string? ver = Key(c, "nekonyan_version");
        string? game = Key(c, "nekonyan_game");
        if (ver is not null || game is not null)
        {
            string token = (ver ?? game)!.Trim();
            string? mappedId = token.ToUpperInvariant() switch
            {
                "V10" or "1.0" or "10" or "AOKANA" or "AOKANAEXTRA1" or "KINKOI" => "V10",
                "V11" or "1.1" or "11" or "AOKANAEXTRA2" => "V11",
                "V12" or "1.2" or "12" or "CLOVER DAYS PLUS" or "CLOVERDAYSPLUS" => "V12",
                "V13" or "1.3" or "13" or "KOICHOCO" => "V13",
                _ => KnownExeVariants.TryGetValue(token, out string? found) ? found : null
            };
            if (mappedId is null)
                throw Protected(false, "nekonyan_version", "nekonyan_game");
            return [Variants.First(v => v.Id == mappedId)];
        }

        var list = new List<Variant>(Variants.Length);
        if (c.CompanionResolver is not null)
        {
            var siblings = await c.CompanionResolver.ListSiblingsAsync(string.Empty, c.CancellationToken)
                .ConfigureAwait(false);
            foreach (string sibling in siblings)
            {
                string fileName = Wave7Batch1Helper.BaseFileName(sibling);
                if (KnownExeVariants.TryGetValue(fileName, out string? id))
                {
                    var matched = Variants.First(v => v.Id == id);
                    if (!list.Contains(matched)) list.Add(matched);
                }
            }
        }
        foreach (var v in Variants)
        {
            if (!list.Contains(v)) list.Add(v);
        }
        return list;
    }

    private static bool TryParse(
        IBinarySource s, Variant variant, ResourceLimits l, CancellationToken ct, bool probeOnly, out List<ParsedEntry> entries)
    {
        entries = [];
        if (s.Length < 1024) return false;
        byte[] pkgInfo = s.ReadBytesAt(0, 1024);

        long count = 0;
        for (int i = variant.CountStartIndex; i < 255; i++)
            count += I32(pkgInfo, i * 4);
        if (count <= 0 || count > l.MaxEntryCount) return false;

        long entryBytes = count * 16L;
        if (entryBytes > l.MaxIndexBytes || 1024L + entryBytes > s.Length) return false;
        if (probeOnly && 1024L + entryBytes > l.MaxProbeBytes) return false;

        uint entryKey = U32(pkgInfo, 53 * 4);
        uint namesKey = U32(pkgInfo, 23 * 4);
        byte[] rawEntries = Bytes(s, 1024, entryBytes, l.MaxIndexBytes, ct);
        Decrypt(rawEntries, entryKey, variant, ct);

        int firstOffset = I32(rawEntries, 12);
        long namesLen = (long)firstOffset - (1024L + entryBytes);
        if (namesLen <= 0 || namesLen > l.MaxIndexBytes || firstOffset > s.Length) return false;
        if (probeOnly && firstOffset > l.MaxProbeBytes) return false;

        byte[] rawNames = Bytes(s, 1024L + entryBytes, namesLen, l.MaxIndexBytes, ct);
        Decrypt(rawNames, namesKey, variant, ct);

        var result = new List<ParsedEntry>((int)count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 16;
            uint size = U32(rawEntries, p);
            uint nameOff = U32(rawEntries, p + 4);
            uint key = U32(rawEntries, p + 8);
            uint offset = U32(rawEntries, p + 12);
            if (nameOff >= rawNames.Length) return false;
            int nul = Array.IndexOf(rawNames, (byte)0, (int)nameOff);
            if (nul <= (int)nameOff) return false;
            string entryName;
            try { entryName = Utf8.GetString(rawNames, (int)nameOff, nul - (int)nameOff).ToLowerInvariant(); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string normalized)) return false;
            if (offset < firstOffset || (long)offset + size > s.Length) return false;
            result.Add(new ParsedEntry(normalized, offset, size, key));
        }
        entries = result;
        return result.Count == count;
    }

    private static void KeyGenerator(Span<byte> table, uint key, Variant v)
    {
        uint k1 = unchecked(key * v.Mult + v.Add);
        uint k2 = unchecked((k1 << v.ShiftL) ^ k1);
        for (int i = 0; i < 256; i++)
        {
            k1 = unchecked(k1 - key + k2);
            k2 = unchecked(k1 + v.Add2);
            k1 = unchecked(k1 * (k2 & v.Mask));
            table[i] = unchecked((byte)k1);
            k1 >>= v.ShiftR;
        }
    }

    private static void Decrypt(Span<byte> data, uint key, Variant v, CancellationToken ct)
    {
        Span<byte> table = stackalloc byte[256];
        KeyGenerator(table, key, v);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte temp = data[i];
            temp ^= table[i % v.Mod1];
            temp = unchecked((byte)(temp + v.AddConst));
            temp = unchecked((byte)(temp + table[i % v.Mod2]));
            temp ^= v.FinalXor;
            data[i] = temp;
        }
    }
}
