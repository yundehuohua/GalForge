// Format references (MIT): GARbro-Mod ArcFormats/Fog/ArcDAT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class FogDatArchive()
    : ClassicFormat("archive.fog.dat", "FOG DAT", "Fog", ".dat"), IArchiveFormat
{
    private sealed record FogEntry(string Path, string PartFile, long Offset, long Size);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name)) return false;
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        if (stem.Length <= 4 || !stem.EndsWith("File", StringComparison.OrdinalIgnoreCase))
            return false;
        string baseStem = stem[..^4];
        return TryParseIndex(s, baseStem, l, CancellationToken.None, out _);
    }

    private static bool TryParseIndex(
        IBinarySource indexSource, string baseStem, ResourceLimits l, CancellationToken ct, out List<FogEntry> entries)
    {
        entries = [];
        if (indexSource.Length < 20 || indexSource.Length > l.MaxIndexBytes) return false;
        byte[] raw = Bytes(indexSource, 0, indexSource.Length, l.MaxIndexBytes, ct);
        for (int i = 0; i < raw.Length; i++) raw[i] = (byte)~raw[i];

        if (TryParseLayout(raw, baseStem, multipart: true, l, ct, out entries)) return true;
        return TryParseLayout(raw, baseStem, multipart: false, l, ct, out entries);
    }

    private static bool TryParseLayout(
        byte[] index, string baseStem, bool multipart, ResourceLimits l, CancellationToken ct, out List<FogEntry> entries)
    {
        entries = [];
        int pos = 0;
        int tailSize = multipart ? 20 : 16;
        var list = new List<FogEntry>();
        while (pos < index.Length)
        {
            if ((list.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            if (pos + 4 > index.Length) return false;
            uint nameLen = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos, 4));
            pos += 4;
            if (nameLen == 0 || nameLen > 512 || pos + nameLen + tailSize > index.Length)
                return false;
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos, (int)nameLen));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath))
                return false;
            pos += (int)nameLen;

            string partFile;
            if (multipart)
            {
                uint part = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos, 4));
                if (part > 999) return false;
                partFile = $"{baseStem}_{part:D2}.dat";
                pos += 4;
            }
            else
            {
                partFile = $"{baseStem}.dat";
            }
            pos += 4; // unk
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos, 4));
            pos += 8; // offset + unk
            uint size = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(pos, 4));
            pos += 4;

            list.Add(new FogEntry(safePath, partFile, offset, size));
            if (list.Count > l.MaxEntryCount) return false;
        }
        if (list.Count == 0 || pos != index.Length) return false;
        entries = list;
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        var openedParts = new Dictionary<string, IBinarySource>(StringComparer.OrdinalIgnoreCase);
        IBinarySource? indexCompanion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "FOG archive requires companion *File.dat / *.dat files.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string stem = Path.GetFileNameWithoutExtension(baseName);
            bool openedIndex = stem.Length > 4 && stem.EndsWith("File", StringComparison.OrdinalIgnoreCase);
            string baseStem;
            IBinarySource indexSrc;

            if (openedIndex)
            {
                baseStem = stem[..^4];
                indexSrc = source;
            }
            else
            {
                int underscore = stem.IndexOf('_');
                baseStem = underscore > 0 ? stem[..underscore] : stem;
                string indexName = $"{baseStem}File.dat";
                indexCompanion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, indexName, context)
                    .ConfigureAwait(false);
                if (indexCompanion is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion index '{indexName}'.");
                indexSrc = indexCompanion;
                openedParts[baseName] = source;
            }

            Require(TryParseIndex(indexSrc, baseStem, context.Limits, context.CancellationToken, out var entries),
                "Invalid FOG index.");

            foreach (var ent in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!openedParts.TryGetValue(ent.PartFile, out IBinarySource? partSrc))
                {
                    partSrc = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, ent.PartFile, context)
                        .ConfigureAwait(false);
                    if (partSrc is null)
                        throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing FOG data file '{ent.PartFile}'.");
                    openedParts[ent.PartFile] = partSrc;
                }
                Bounds(ent.Offset, ent.Size, partSrc.Length);
            }

            var session = new FogSession(this, virtualName, source, indexCompanion, openedParts, entries);
            indexCompanion = null;
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            await DisposeAllAsync(source, indexCompanion, openedParts).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            await DisposeAllAsync(source, indexCompanion, openedParts).ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static async ValueTask DisposeAllAsync(
        IBinarySource source, IBinarySource? indexCompanion, Dictionary<string, IBinarySource> parts)
    {
        if (indexCompanion is not null && !ReferenceEquals(indexCompanion, source))
            await indexCompanion.DisposeAsync().ConfigureAwait(false);
        foreach (var src in parts.Values)
            if (!ReferenceEquals(src, source))
                await src.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class FogSession(
        ClassicFormat format,
        string sourceName,
        IBinarySource source,
        IBinarySource? indexCompanion,
        Dictionary<string, IBinarySource> parts,
        List<FogEntry> entries) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var e = entries[i];
                yield return new ArchiveEntry(new ArchiveEntryId(i), e.Path, e.Path, e.Size, e.Size,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, "Invalid entry ID.");
                var e = entries[(int)entryId.Value];
                long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
                byte[] data = Bytes(parts[e.PartFile], e.Offset, e.Size, max, context.CancellationToken);
                for (int i = 0; i < data.Length; i++)
                {
                    if ((i & 0xFFFF) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                    data[i] ^= 0xFF;
                }
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var r = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!r.IsSuccess) return r.MapFailure<Stream>();
            using var src = r.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(src));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await DisposeAllAsync(source, indexCompanion, parts).ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }
}
