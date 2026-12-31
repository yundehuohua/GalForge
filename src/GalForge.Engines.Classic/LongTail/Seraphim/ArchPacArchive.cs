// Format reference (MIT): GARbro-Mod ArcFormats/Seraphim/ArcSeraph.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class SeraphimArchPacArchive()
    : ClassicFormat("archive.seraphim.arch", "Seraphim ArchPac", "Seraphim", ".dat"), IArchiveFormat
{
    private const string IndexOffsetKey = "seraph_index_offset";

    private sealed record ArchPacScheme(long IndexOffset, short EventDir, Dictionary<short, short>? EventMap);

    private sealed record ArchEntry(string Path, long Offset, long Size, short DirIndex, short FileIndex);

    private static readonly Wave6Schemes.SchemeCache<List<ArchPacScheme>> KnownSchemes = Wave6Schemes.CreateCache(LoadSchemes);

    private static List<ArchPacScheme> LoadSchemes()
    {
        var list = new List<ArchPacScheme>();
        foreach (var el in Wave6Schemes.GetObjectValues("SERAPH/ARCH", "KnownSchemes"))
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("IndexOffset", out var offEl))
                continue;
            long indexOffset = offEl.GetInt64();
            short eventDir = el.TryGetProperty("EventDir", out var edEl) ? (short)edEl.GetInt32() : (short)0;
            Dictionary<short, short>? map = null;
            if (el.TryGetProperty("EventMap", out var emEl) && emEl.ValueKind == JsonValueKind.Object &&
                emEl.TryGetProperty("$pairs", out var pairs) && pairs.ValueKind == JsonValueKind.Array)
            {
                map = new Dictionary<short, short>();
                foreach (var pair in pairs.EnumerateArray())
                {
                    if (pair.TryGetProperty("k", out var kEl) && pair.TryGetProperty("v", out var vEl))
                        map[(short)kEl.GetInt32()] = (short)vEl.GetInt32();
                }
            }
            list.Add(new ArchPacScheme(indexOffset, eventDir, map));
        }
        list.Sort((a, b) => a.IndexOffset.CompareTo(b.IndexOffset));
        return list;
    }

    internal static bool MatchesKnownScheme(IBinarySource s, ResourceLimits l)
    {
        foreach (var scheme in KnownSchemes.Value)
        {
            if (scheme.IndexOffset < s.Length && TryReadIndex(s, scheme.IndexOffset, s.Length, l, CancellationToken.None, out _))
                return true;
        }
        return false;
    }

    private static bool TryReadIndex(
        IBinarySource indexSource, long indexOffset, long archiveLength, ResourceLimits l, CancellationToken ct, out List<ArchEntry> entries)
    {
        entries = [];
        if (indexOffset < 0 || indexOffset + 8 > indexSource.Length) return false;
        int baseCount = indexSource.ReadInt32LE(indexOffset);
        int fileCount = indexSource.ReadInt32LE(indexOffset + 4);
        if (baseCount <= 0 || baseCount > 0x40 || fileCount <= 0 || fileCount > l.MaxEntryCount)
            return false;
        long pos = indexOffset + 8;
        long baseTableBytes = (long)baseCount * 8L;
        if (baseTableBytes > l.MaxIndexBytes || pos + baseTableBytes > indexSource.Length)
            return false;

        var bases = new (uint Offset, int Count)[baseCount];
        int totalCount = 0;
        for (int i = 0; i < baseCount; i++)
        {
            uint off = indexSource.ReadUInt32LE(pos);
            int count = indexSource.ReadInt32LE(pos + 4);
            if (count <= 0 || count > fileCount || off > archiveLength) return false;
            totalCount += count;
            if (totalCount > fileCount) return false;
            bases[i] = (off, count);
            pos += 8;
        }
        if (totalCount != fileCount) return false;

        long offTableBytes = ((long)fileCount + baseCount) * 4L;
        if (baseTableBytes + offTableBytes > l.MaxIndexBytes || pos + offTableBytes > indexSource.Length)
            return false;

        var dir = new List<ArchEntry>(fileCount);
        for (int j = baseCount - 1; j >= 0; j--)
        {
            ct.ThrowIfCancellationRequested();
            uint nextOff = indexSource.ReadUInt32LE(pos);
            pos += 4;
            for (int i = 0; i < bases[j].Count; i++)
            {
                uint start = nextOff;
                nextOff = indexSource.ReadUInt32LE(pos);
                pos += 4;
                if (nextOff < start) return false;
                long size = nextOff - start;
                long absOff = (long)bases[j].Offset + start;
                if (absOff > archiveLength - size) return false;
                if (size > 0)
                    dir.Add(new ArchEntry($"{j}-{i:D5}.cts", absOff, size, (short)j, (short)i));
            }
        }
        if (dir.Count == 0) return false;
        entries = dir;
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length > uint.MaxValue ||
            !Wave7Batch1Helper.BaseFileName(name).Equals("ArchPac.dat", StringComparison.OrdinalIgnoreCase) ||
            !LongTailProbe.Possible(s, l, 16))
            return false;
        if (MatchesKnownScheme(s, l))
            return true;
        if (SeraphimArchAngelArchive.IsValidArchAngel(s, l))
            return false;
        return s.ReadUInt16LE(0) == 0x9C78 ||
               (s.ReadUInt32LE(0) == 1 && s.ReadUInt8(4) == 0x78) ||
               Magic(s, "CF"u8) || Magic(s, "CT"u8) || Magic(s, "CB"u8) || Magic(s, "CX"u8);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Seraphim ArchPac.dat.");

            List<ArchEntry>? entries = null;
            ArchPacScheme? matchedScheme = null;

            string? offsetText = Key(context, IndexOffsetKey);
            if (offsetText is not null)
            {
                Require(long.TryParse(offsetText.Trim(), out long explicitOffset) && explicitOffset >= 0,
                    "Invalid seraph_index_offset value.");
                Require(TryReadIndex(source, explicitOffset, source.Length, context.Limits, context.CancellationToken, out entries),
                    "ArchPac index at caller-supplied offset is invalid.");
            }
            else
            {
                foreach (var scheme in KnownSchemes.Value)
                {
                    if (scheme.IndexOffset < source.Length &&
                        TryReadIndex(source, scheme.IndexOffset, source.Length, context.Limits, context.CancellationToken, out var schemeEntries))
                    {
                        entries = schemeEntries;
                        matchedScheme = scheme;
                        break;
                    }
                }
            }

            if (entries is null)
            {
                if (context.CompanionResolver is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, "ArchPac.dat requires matching index scheme or companion 'ScnPac.dat'.");
                using var scnpac = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, "ScnPac.dat", context)
                    .ConfigureAwait(false);
                if (scnpac is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, "Missing companion 'ScnPac.dat' for ArchPac.dat.");
                Require(scnpac.Length >= 8, "Companion ScnPac.dat is truncated.");
                uint firstOffset = scnpac.ReadUInt32LE(4);
                Require(firstOffset >= 8 && firstOffset <= scnpac.Length, "Invalid ScnPac.dat index pointer.");
                uint indexOffset = scnpac.ReadUInt32LE(firstOffset - 4);
                Require(TryReadIndex(scnpac, indexOffset, source.Length, context.Limits, context.CancellationToken, out entries),
                    "Companion ScnPac.dat does not contain a valid ArchPac index.");
            }

            var byKey = new Dictionary<(short Dir, short File), ArchEntry>(entries.Count);
            foreach (var e in entries)
                byKey[(e.DirIndex, e.FileIndex)] = e;

            var sessionEntries = new List<Wave6Batch4Helper.SessionEntry>(entries.Count);
            foreach (var e in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                ArchEntry? baseEntry = null;
                if (matchedScheme?.EventMap is { } map && e.DirIndex == matchedScheme.EventDir &&
                    map.TryGetValue(e.FileIndex, out short baseIdx) &&
                    byKey.TryGetValue((matchedScheme.EventDir, baseIdx), out var foundBase))
                {
                    baseEntry = foundBase;
                }

                string entryPath = baseEntry is not null ? Path.ChangeExtension(e.Path, ".png") : e.Path;
                ArchEntry captured = e;
                ArchEntry? capturedBase = baseEntry;
                sessionEntries.Add(new Wave6Batch4Helper.SessionEntry(entryPath, captured.Offset, captured.Size, captured.Size, ctx =>
                {
                    byte[] payload = ReadEntryBytes(source, captured, ctx);
                    if (capturedBase is null) return payload;
                    byte[] basePayload = ReadEntryBytes(source, capturedBase, ctx);
                    if (SeraphimCtImage.TryDecodeCtToRgba(basePayload, ctx.Limits, ctx.CancellationToken,
                            out int bw, out int bh, out _, out _, out byte[] dst) &&
                        SeraphimCtImage.TryDecodeCtToRgba(payload, ctx.Limits, ctx.CancellationToken,
                            out int ow, out int oh, out _, out _, out byte[] src) &&
                        bw == ow && bh == oh)
                    {
                        for (int i = 0; i < src.Length; i += 4)
                        {
                            if (src[i + 3] != 0)
                            {
                                dst[i] = src[i];
                                dst[i + 1] = src[i + 1];
                                dst[i + 2] = src[i + 2];
                                dst[i + 3] = src[i + 3];
                            }
                            else
                            {
                                dst[i + 3] = 0xFF;
                            }
                        }
                        return Wave6Batch4Helper.EncodeRgbaPng(dst, bw, bh, ctx.CancellationToken);
                    }
                    return payload;
                }));
            }

            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, sessionEntries));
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

    private static byte[] ReadEntryBytes(IBinarySource source, ArchEntry entry, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] raw = Bytes(source, entry.Offset, entry.Size, max, ctx.CancellationToken);
        if (raw.Length >= 2 && raw[0] == 0x78 && raw[1] == 0x9C)
            return Wave7Batch4Helper.UnpackZlibBounded(raw, max, ctx.CancellationToken);
        if (raw.Length >= 5 && U32(raw, 0) == 1 && raw[4] == 0x78)
            return Wave7Batch4Helper.UnpackZlibBounded(raw.AsSpan(4), max, ctx.CancellationToken);
        return raw;
    }
}
