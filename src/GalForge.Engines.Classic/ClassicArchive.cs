namespace GalForge.Engines.Classic;

public abstract class ClassicArchive(string id, string display, string family, params string[] extensions)
    : ClassicFormat(id, display, family, extensions), IArchiveFormat
{
    protected sealed record Item(string Path, long Offset, long Size, long? Unpacked = null,
        Func<OperationContext, byte[]>? Decode = null, IReadOnlyDictionary<string,string>? Metadata = null);

    protected abstract IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context);

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid archive signature or index.");
            var items = new List<Item>();
            foreach (var item in Index(virtualName, source, context))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Size(items.Count + 1L, context.Limits.MaxEntryCount);
                Require(!string.IsNullOrWhiteSpace(item.Path) && !item.Path.Any(char.IsControl));
                Bounds(item.Offset, item.Size, source.Length);
                items.Add(item);
            }
            Require(items.Count != 0, "Empty archive.");
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(this, virtualName, source, items)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        { return ValueTask.FromResult(Failure<IArchiveSession>(e, virtualName)); }
    }

    private sealed class Session(ClassicArchive format, string name, IBinarySource source, List<Item> entries) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => name;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new(new(i), item.Path, item.Path.Replace('\\', '/'), item.Size, item.Unpacked ?? item.Size,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess, Metadata: item.Metadata);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                if ((item.Unpacked ?? item.Size) > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                IBinarySource result = item.Decode == null
                    ? source.Slice(item.Offset, item.Size)
                    : new MemoryBinarySource(item.Decode(context));
                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            { return ValueTask.FromResult(Failure<IBinarySource>(e, name)); }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync() : ValueTask.CompletedTask;
    }
}
