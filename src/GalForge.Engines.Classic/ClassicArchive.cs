using System.Buffers;
using System.Globalization;

namespace GalForge.Engines.Classic;

public abstract class ClassicArchive(string id, string display, string family, params string[] extensions)
    : ClassicFormat(id, display, family, extensions), IArchiveFormat
{
    protected internal sealed record Item(string Path, long Offset, long Size, long? Unpacked = null,
        Func<OperationContext, byte[]>? Decode = null, IReadOnlyDictionary<string,string>? Metadata = null,
        string? UnavailableReason = null, Func<OperationContext, IBinarySource>? OpenSource = null,
        bool SkipOpenIntegrityCheck = false, Func<OperationContext, IBinarySource>? OpenProbeSource = null);

    protected virtual bool AllowEmptyArchive => false;

    protected abstract IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context);

    public virtual ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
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
                if ((item.Decode is not null || item.OpenSource is not null) &&
                    !item.SkipOpenIntegrityCheck &&
                    item.Metadata?.TryGetValue("xp3.integrityHash", out var integrityHash) == true &&
                    string.Equals(integrityHash, "adlr", StringComparison.OrdinalIgnoreCase) &&
                    item.Metadata.TryGetValue("adlr", out var adlrText) == true &&
                    uint.TryParse(adlrText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expectedHash))
                {
                    uint actualHash;
                    if (item.OpenSource is not null)
                    {
                        try
                        {
                            using IBinarySource entrySource = item.OpenSource(context);
                            actualHash = ComputeAdler32(entrySource, context.CancellationToken);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                        {
                            throw CreateXp3KeyMismatchFailure();
                        }
                    }
                    else
                    {
                        actualHash = Adler(item.Decode!(context));
                    }
                    if (actualHash != expectedHash)
                    {
                        throw CreateXp3KeyMismatchFailure();
                    }
                }
                items.Add(item);
            }
            Require(AllowEmptyArchive || items.Count != 0, "Empty archive.");
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(new Session(this, virtualName, source, items)));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        { return ValueTask.FromResult(Failure<IArchiveSession>(e, virtualName)); }
    }

    private FormatFailure CreateXp3KeyMismatchFailure() =>
        new(
            DiagnosticCode.ProtectedResource,
            "XP3 密钥不正确：受保护条目的 Adler 校验失败。",
            new ProtectionRequirement(
                FormatId,
                DisplayName,
                "XP3 密钥不正确：受保护条目的 Adler 校验失败。",
                [
                    new ProtectionParameterSpec("xp3_xor_key", "XP3 XOR key", "请重新填写正确的 xp3_xor_key 或 Cxdec Scheme JSON。"),
                    new ProtectionParameterSpec("xp3_cxdec_scheme", "Cxdec Scheme JSON", "可使用公开方案参数或重新启动游戏提取。")
                ]));

    private static uint ComputeAdler32(IBinarySource source, CancellationToken cancellationToken)
    {
        const int bufferSize = 1024 * 1024;
        long length = source.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(bufferSize, Math.Max(1L, length)));
        try
        {
            uint a = 1, b = 0;
            long position = 0;
            while (position < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, length - position);
                int read = source.ReadAt(position, buffer.AsSpan(0, count));
                if (read <= 0)
                    throw new InvalidDataException("Unexpected end of stream while verifying Adler-32.");
                for (int i = 0; i < read; i++)
                {
                    a += buffer[i];
                    if (a >= 65521) a -= 65521;
                    b += a;
                    if (b >= 65521) b -= 65521;
                }
                position += read;
            }
            return (b << 16) | a;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class Session(ClassicArchive format, string name, IBinarySource source, List<Item> entries) : IArchiveSession, IArchiveEntryProbeSession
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
                    item.UnavailableReason is null ? ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess
                        : ArchiveEntryCapabilities.None,
                    Metadata: item.UnavailableReason is null ? item.Metadata :
                        new Dictionary<string, string> { ["unavailableReason"] = item.UnavailableReason });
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
                if (item.UnavailableReason is not null)
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, item.UnavailableReason);
                if ((item.Unpacked ?? item.Size) > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                IBinarySource result = item.OpenSource?.Invoke(context) ?? (item.Decode == null
                    ? source.Slice(item.Offset, item.Size)
                    : new MemoryBinarySource(item.Decode(context)));
                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
            }
            catch (UnauthorizedAccessException e)
            { return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, e.Message, name)); }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            { return ValueTask.FromResult(Failure<IBinarySource>(e, name)); }
        }

        public ValueTask<Result<IBinarySource>> OpenEntryProbeSourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                if (item.UnavailableReason is not null)
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, item.UnavailableReason);
                if (item.OpenProbeSource is null)
                    return OpenEntrySourceAsync(entryId, context);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(item.OpenProbeSource(context)));
            }
            catch (UnauthorizedAccessException e)
            { return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, e.Message, name)); }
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
