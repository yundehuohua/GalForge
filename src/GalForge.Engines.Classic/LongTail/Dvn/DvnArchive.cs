// Format references (MIT): GARbro-Mod ArcFormats/Dvn/ArcDVN.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class DvnArchive()
    : ClassicFormat("archive.dvn.dvn", "Project DVN Archive", "Dvn", ".dvn"), IArchiveFormat
{
    private static readonly string[] ResourceLists =
    [
        "resources/main.json",
        "game/backgrounds.json",
        "game/characters.json",
        "game/animations.json",
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("DVNB"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "DVNB"u8)) return false;
        if (s.ReadUInt32LE(4) != 1) return false;
        uint nameLen = s.ReadUInt32LE(8);
        if (nameLen == 0 || nameLen > 4096 || 12L + nameLen + 4L > s.Length) return false;
        int probeName = (int)Math.Min(nameLen, Math.Max(0, l.MaxProbeBytes - 12));
        if (probeName == nameLen)
        {
            string first = NameLenient(s.ReadBytesAt(12, probeName));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(first, out _)) return false;
            long sizeOff = 12L + nameLen;
            uint size = s.ReadUInt32LE(sizeOff);
            if (sizeOff + 4L + size > s.Length) return false;
        }
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Project DVN archive.");
            var resMap = await LoadResourceMapAsync(context).ConfigureAwait(false);

            var entries = new List<Wave6Batch4Helper.SessionEntry>();
            long offset = 8;
            while (offset < source.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Bounds(offset, 4, source.Length);
                uint nameLen = source.ReadUInt32LE(offset);
                Require(nameLen is > 0 and <= 4096, "Invalid DVN entry name length.");
                Bounds(offset + 4, nameLen + 4L, source.Length);
                string rawName = NameLenient(Bytes(source, offset + 4, nameLen, 4096, context.CancellationToken));
                if (resMap.TryGetValue(rawName, out string? mapped) && !string.IsNullOrWhiteSpace(mapped))
                    rawName = mapped;
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName), "Invalid DVN entry path.");
                offset += 4L + nameLen;
                uint size = source.ReadUInt32LE(offset);
                long dataOff = offset + 4;
                Bounds(dataOff, size, source.Length);
                Size(entries.Count + 1L, context.Limits.MaxEntryCount);
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, dataOff, size, size));
                offset = dataOff + size;
            }
            Require(entries.Count > 0, "Empty DVN archive.");
            return Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static async ValueTask<Dictionary<string, string>> LoadResourceMapAsync(OperationContext context)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.CompanionResolver is null) return map;

        foreach (string listPath in ResourceLists)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var opened = await context.CompanionResolver.TryOpenCompanionAsync(listPath, context).ConfigureAwait(false);
            if (!opened.IsSuccess) continue;
            try
            {
                using var src = opened.Value;
                if (src.Length <= 0 || src.Length > context.Limits.MaxMetadataBytes) continue;
                byte[] json = Bytes(src, 0, src.Length, context.Limits.MaxMetadataBytes, context.CancellationToken);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object &&
                        prop.Value.TryGetProperty("path", out var pathEl) &&
                        pathEl.ValueKind == JsonValueKind.String &&
                        pathEl.GetString() is { Length: > 0 } p)
                    {
                        map[prop.Name] = p;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                // Optional metadata map.
            }
        }
        return map;
    }
}
