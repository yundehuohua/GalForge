using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT GARbro-Mod implementation of Eushully AGE System archives (<c>S3*</c>, <c>S4*</c>, <c>S5*</c>).
/// Supports opening index files (<c>SYS4INI.BIN</c>, <c>SYS5INI.BIN</c>, <c>APPEND*.AAI</c>) directly as well as
/// opening <c>DATA*.ALF</c> / <c>APPEND*.ALF</c> by locating their companion index via <see cref="ICompanionResolver"/>.
/// Index payloads use standard Okumura LZSS (fill 0x00, init pos 0xFEE); archive entry payloads are stored raw.
/// </summary>
public sealed partial class EushullyAlfArchiveFormat()
    : ClassicFormat("archive.eushully.alf", "Eushully ALF", "Eushully", ".alf", ".aai", ".bin"), IArchiveFormat
{
    private sealed record AgeIndexSpec(byte[] Signature, int Offset, bool IsUnicode, bool IsLzss, string Tag);

    private static readonly AgeIndexSpec[] IndexSpecs =
    [
        new("S3IN"u8.ToArray(), 0x12C, false, false, "S3IN"),
        new("S3IC"u8.ToArray(), 0x134, false, true,  "S3IC"),
        new("S3AC"u8.ToArray(), 0x114, false, true,  "S3AC"),
        new("S4IC"u8.ToArray(), 0x134, false, true,  "S4IC"),
        new("S4AC"u8.ToArray(), 0x114, false, true,  "S4AC"),
        new(Wide.GetBytes("S5IC"), 0x224, true, true, "S5IC"),
        new(Wide.GetBytes("S5AC"), 0x21C, true, true, "S5AC")
    ];

    private sealed record AlfEntryRecord(string ArchiveName, string OriginalName, string Path, long Offset, long Size);

    [GeneratedRegex(@"^(APPEND(?:\d+)?)(?:_\d+)?\.ALF$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppendAlfRegex();

    public new FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length <= 0 || limits.MaxProbeBytes <= 0)
                return FormatProbeResult.NoMatch(FormatId);

            if (TryMatchIndexSpec(source, limits, out var spec))
                return new FormatProbeResult(FormatId, 0.96, [$"Eushully {spec.Tag} index"], IsProtected: false);

            if (IsAlfExtension(virtualName) && IsHeaderlessAlfCandidate(source, limits))
                return new FormatProbeResult(FormatId, 0.55, ["Eushully .alf companion archive"], IsProtected: false);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
        }

        return FormatProbeResult.NoMatch(FormatId);
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        => Probe(virtualName, source, limits);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (TryMatchIndexSpec(source, limits, out _))
            return true;
        return IsAlfExtension(name) && IsHeaderlessAlfCandidate(source, limits);
    }

    private static bool IsHeaderlessAlfCandidate(IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 16 || limits.MaxProbeBytes < 16)
            return false;
        Span<byte> head = stackalloc byte[16];
        source.ReadExactlyAt(0, head);
        byte first = head[0];
        for (int i = 1; i < head.Length; i++)
        {
            if (head[i] != first)
                return true;
        }
        return false;
    }

    private static bool IsAlfExtension(string name)
        => string.Equals(Path.GetExtension(name), ".alf", StringComparison.OrdinalIgnoreCase);

    private static bool IsAsciiDigitsAndSpace(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 4
           && bytes[0] is >= (byte)'0' and <= (byte)'9'
           && bytes[1] is >= (byte)'0' and <= (byte)'9'
           && bytes[2] is >= (byte)'0' and <= (byte)'9'
           && bytes[3] == (byte)' ';

    private static bool IsUtf16DigitsAndSpace(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 8
           && bytes[1] == 0 && bytes[0] is >= (byte)'0' and <= (byte)'9'
           && bytes[3] == 0 && bytes[2] is >= (byte)'0' and <= (byte)'9'
           && bytes[5] == 0 && bytes[4] is >= (byte)'0' and <= (byte)'9'
           && bytes[7] == 0 && bytes[6] == (byte)' ';

    private static bool TryMatchIndexSpec(IBinarySource source, ResourceLimits limits, out AgeIndexSpec matched)
    {
        matched = IndexSpecs[0];
        if (limits.MaxProbeBytes < 8 || source.Length < 8)
            return false;

        int probeLen = (int)Math.Min(16, Math.Min(source.Length, limits.MaxProbeBytes));
        Span<byte> head = stackalloc byte[probeLen];
        source.ReadExactlyAt(0, head);

        foreach (var spec in IndexSpecs)
        {
            int sigLen = spec.Signature.Length;
            int versionLen = spec.IsUnicode ? 8 : 4;
            int minHeader = spec.Offset + (spec.IsLzss ? 4 : 8);
            if (probeLen < sigLen + versionLen || source.Length < minHeader || limits.MaxProbeBytes < minHeader)
                continue;
            if (!head[..sigLen].SequenceEqual(spec.Signature))
                continue;

            bool versionOk = spec.IsUnicode
                ? IsUtf16DigitsAndSpace(head.Slice(sigLen, 8))
                : IsAsciiDigitsAndSpace(head.Slice(sigLen, 4));
            if (!versionOk)
                continue;

            if (spec.IsLzss)
            {
                uint compLen = source.ReadUInt32LE(spec.Offset);
                if (compLen == 0 || compLen > limits.MaxIndexBytes || spec.Offset + 4L + compLen > source.Length)
                    continue;
            }
            else
            {
                int arcCount = source.ReadInt32LE(spec.Offset);
                if (arcCount <= 0 || arcCount > limits.MaxEntryCount)
                    continue;
            }

            matched = spec;
            return true;
        }

        return false;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (TryMatchIndexSpec(source, context.Limits, out var spec))
            {
                var table = ParseIndexSource(source, spec, context.Limits, context.CancellationToken);
                var entries = new List<AlfEntryRecord>();
                foreach (var list in table.Values)
                    entries.AddRange(list);
                Require(entries.Count > 0, "Eushully index contains no extractable entries.");

                var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["eushully.indexType"] = spec.Tag,
                    ["eushully.archiveCount"] = table.Count.ToString()
                };
                return Result<IArchiveSession>.Ok(
                    new AlfIndexSession(this, virtualName, source, context.CompanionResolver, entries, metadata));
            }

            if (IsAlfExtension(virtualName))
            {
                if (context.CompanionResolver is null)
                    throw new FormatFailure(DiagnosticCode.IoError,
                        "打开 Eushully .ALF 封包需要同目录索引文件（SYS4INI.BIN / SYS5INI.BIN / APPEND*.AAI），但当前未提供 CompanionResolver。");

                string fileName = Path.GetFileName(virtualName);
                foreach (string candidate in GetCompanionIndexNames(fileName))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var opened = await context.CompanionResolver.TryOpenCompanionAsync(candidate, context).ConfigureAwait(false);
                    if (!opened.IsSuccess)
                        continue;

                    await using var iniSource = opened.Value;
                    if (!TryMatchIndexSpec(iniSource, context.Limits, out var iniSpec))
                        continue;

                    var table = ParseIndexSource(iniSource, iniSpec, context.Limits, context.CancellationToken);
                    if (!table.TryGetValue(fileName, out var arcEntries) || arcEntries.Count == 0)
                        continue;

                    foreach (var item in arcEntries)
                        Bounds(item.Offset, item.Size, source.Length);

                    var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["eushully.indexSource"] = candidate,
                        ["eushully.indexType"] = iniSpec.Tag
                    };
                    return Result<IArchiveSession>.Ok(
                        new AlfDirectSession(this, virtualName, source, arcEntries, metadata));
                }

                throw new FormatFailure(DiagnosticCode.MalformedData,
                    $"未能在同目录找到匹配 {fileName} 的 Eushully 索引文件（SYS4INI.BIN / SYS5INI.BIN / APPEND*.AAI）。");
            }

            throw new InvalidDataException("Invalid Eushully ALF or index signature.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static IEnumerable<string> GetCompanionIndexNames(string alfFileName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> raw =
        [
            "SYS5INI.BIN",
            "SYS4INI.BIN",
            "SYS3INI.BIN",
            Path.ChangeExtension(GetAaiBaseName(alfFileName), ".AAI")
        ];

        foreach (string candidate in raw)
        {
            if (seen.Add(candidate))
                yield return candidate;
        }
    }

    private static string GetAaiBaseName(string alfFileName)
    {
        var match = AppendAlfRegex().Match(alfFileName);
        return match.Success ? match.Groups[1].Value : alfFileName;
    }

    private static Dictionary<string, List<AlfEntryRecord>> ParseIndexSource(
        IBinarySource source,
        AgeIndexSpec spec,
        ResourceLimits limits,
        CancellationToken ct)
    {
        long indexBudget = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);
        byte[] indexData;
        if (spec.IsLzss)
        {
            Bounds(spec.Offset, 4L, source.Length);
            uint compLen = source.ReadUInt32LE(spec.Offset);
            int packedSize = Size(compLen, indexBudget);
            Bounds(spec.Offset + 4L, packedSize, source.Length);
            byte[] packed = Bytes(source, spec.Offset + 4L, packedSize, indexBudget, ct);
            indexData = DecompressLzssBounded(packed, limits, ct);
        }
        else
        {
            long remaining = source.Length - spec.Offset;
            indexData = Bytes(source, spec.Offset, remaining, indexBudget, ct);
        }

        int pos = 0;
        Require(indexData.Length - pos >= 4, "Truncated Eushully index.");
        int arcCount = I32(indexData, pos);
        pos += 4;
        Require(arcCount > 0, "Invalid Eushully archive count.");
        Size(arcCount, limits.MaxEntryCount);

        int arcNameBytes = spec.IsUnicode ? 0x200 : 0x100;
        int fileNameBytes = spec.IsUnicode ? 0x80 : 0x40;

        var arcNames = new string[arcCount];
        var table = new Dictionary<string, List<AlfEntryRecord>>(arcCount, StringComparer.OrdinalIgnoreCase);
        long metadataBytes = 0;

        for (int i = 0; i < arcCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            Bounds(pos, arcNameBytes, indexData.Length);
            string arcName = ReadFixedCString(indexData.AsSpan(pos, arcNameBytes), spec.IsUnicode);
            pos += arcNameBytes;
            string safeArcName = NormalizeSegmentOrPath(arcName);
            Require(!table.ContainsKey(safeArcName), $"Duplicate archive name in Eushully index: {safeArcName}");
            arcNames[i] = safeArcName;
            table[safeArcName] = [];
            ChargeMetadata(ref metadataBytes, safeArcName.Length, limits.MaxMetadataBytes);
        }

        Require(indexData.Length - pos >= 4, "Truncated Eushully file table count.");
        int fileCount = I32(indexData, pos);
        pos += 4;
        Require(fileCount >= 0, "Negative Eushully file count.");
        Size(fileCount, limits.MaxEntryCount);

        long totalEntries = 0;
        for (int i = 0; i < fileCount; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            Bounds(pos, fileNameBytes + 16, indexData.Length);
            string fileName = ReadFixedCString(indexData.AsSpan(pos, fileNameBytes), spec.IsUnicode);
            pos += fileNameBytes;
            int arcId = I32(indexData, pos);
            int _fileNum = I32(indexData, pos + 4);
            uint offset = U32(indexData, pos + 8);
            uint size = U32(indexData, pos + 12);
            pos += 16;

            Require(arcId >= 0 && arcId < arcCount, "Eushully entry references out-of-range archive ID.");
            if (fileName == "@")
                continue;

            string safeFile = NormalizeSegmentOrPath(fileName);
            string arcName = arcNames[arcId];
            string fullPath = $"{arcName}/{safeFile}";
            totalEntries = checked(totalEntries + 1);
            Size(totalEntries, limits.MaxEntryCount);
            ChargeMetadata(ref metadataBytes, fullPath.Length, limits.MaxMetadataBytes);

            table[arcName].Add(new AlfEntryRecord(arcName, safeFile, fullPath, offset, size));
        }

        // SYS4INI.BIN legitimately stores extra engine configuration bytes after the file table.
        return table;
    }

    /// <summary>
    /// Standard Okumura LZSS (4096-byte ring filled with 0x00, init pos 0xFEE, LSB-first flags).
    /// Enforces MaxIndexBytes and combined packed + 2 * unpacked (slab + final contiguous output) &lt;= MaxMemoryCacheBytes.
    /// </summary>
    internal static byte[] DecompressLzssBounded(byte[] packed, ResourceLimits limits, CancellationToken ct)
    {
        Size(packed.Length, limits.MaxMemoryCacheBytes);
        long maxOutput = Math.Min(limits.MaxIndexBytes, Math.Max(0L, (limits.MaxMemoryCacheBytes - packed.LongLength) / 2L));

        byte[] ring = new byte[4096];
        int ringPos = 0xFEE;
        var chunks = new List<byte[]>();
        byte[] currentChunk = [];
        int chunkPos = 0;
        long totalOut = 0;
        int src = 0;

        void WriteByteBounded(byte b)
        {
            if (totalOut + 1 > maxOutput)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Decompressed Eushully LZSS index exceeds memory/index limit.");
            if (chunkPos == currentChunk.Length)
            {
                long remaining = maxOutput - totalOut;
                int nextChunkSize = (int)Math.Min(4096L, remaining);
                currentChunk = new byte[nextChunkSize];
                chunks.Add(currentChunk);
                chunkPos = 0;
            }
            currentChunk[chunkPos++] = b;
            totalOut++;
        }

        while (src < packed.Length)
        {
            ct.ThrowIfCancellationRequested();
            int flags = packed[src++];
            for (int bit = 1; bit != 0x100 && src < packed.Length; bit <<= 1)
            {
                if ((flags & bit) != 0)
                {
                    byte b = packed[src++];
                    WriteByteBounded(b);
                    ring[ringPos] = b;
                    ringPos = (ringPos + 1) & 0xFFF;
                }
                else
                {
                    Require(packed.Length - src >= 2, "Truncated Eushully LZSS backreference.");
                    int lo = packed[src++];
                    int hi = packed[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0x0F) + 3;
                    if (totalOut + count > maxOutput)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Decompressed Eushully LZSS index exceeds memory/index limit.");
                    for (int k = 0; k < count; k++)
                    {
                        byte b = ring[off];
                        off = (off + 1) & 0xFFF;
                        WriteByteBounded(b);
                        ring[ringPos] = b;
                        ringPos = (ringPos + 1) & 0xFFF;
                    }
                }
            }
        }

        byte[] result = new byte[Size(totalOut, maxOutput)];
        long writeOff = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            byte[] chunk = chunks[i];
            int copyLen = (int)Math.Min(chunk.Length, totalOut - writeOff);
            chunk.AsSpan(0, copyLen).CopyTo(result.AsSpan((int)writeOff, copyLen));
            writeOff += copyLen;
            chunks[i] = [];
        }
        return result;
    }

    private static string ReadFixedCString(ReadOnlySpan<byte> bytes, bool isUnicode)
    {
        if (isUnicode)
        {
            int end = bytes.Length;
            for (int i = 0; i + 1 < bytes.Length; i += 2)
            {
                if (bytes[i] == 0 && bytes[i + 1] == 0)
                {
                    end = i;
                    break;
                }
            }
            return Wide.GetString(bytes[..end]);
        }
        else
        {
            int end = bytes.IndexOf((byte)0);
            return Sjis.GetString(end < 0 ? bytes : bytes[..end]);
        }
    }

    private static string NormalizeSegmentOrPath(string raw)
    {
        Require(!string.IsNullOrWhiteSpace(raw), "Eushully path is empty.");
        foreach (char ch in raw)
            Require(!char.IsControl(ch) && ch != ':', "Eushully path contains invalid characters.");

        string normalized = raw.Replace('\\', '/');
        Require(!normalized.StartsWith('/') && !Path.IsPathRooted(normalized), "Eushully path must be relative.");
        string[] parts = normalized.Split('/');
        foreach (string part in parts)
            Require(part.Length > 0 && part != "." && part != "..", "Eushully path contains invalid segment.");
        return string.Join('/', parts);
    }

    private static void ChargeMetadata(ref long used, long chars, long limit)
    {
        long next = checked(used + checked(chars * 2L));
        if (next > limit)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Metadata size {next} exceeds limit {limit}.");
        used = next;
    }

    private sealed class AlfDirectSession(
        EushullyAlfArchiveFormat format,
        string sourceName,
        IBinarySource source,
        List<AlfEntryRecord> entries,
        IReadOnlyDictionary<string, string> metadata) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata => metadata;

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var e = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    e.OriginalName,
                    e.OriginalName,
                    e.Size,
                    e.Size,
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
                if (e.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds MaxExtractionBytes.");
                Bounds(e.Offset, e.Size, source.Length);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(source.Slice(e.Offset, e.Size)));
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync()
            => Interlocked.Exchange(ref _disposed, 1) == 0 ? source.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class AlfIndexSession(
        EushullyAlfArchiveFormat format,
        string sourceName,
        IBinarySource indexSource,
        ICompanionResolver? defaultResolver,
        List<AlfEntryRecord> entries,
        IReadOnlyDictionary<string, string> metadata) : IArchiveSession
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<string, IBinarySource> _companions = new(StringComparer.OrdinalIgnoreCase);
        private int _disposed;

        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata => metadata;

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var e = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    e.Path,
                    e.Path,
                    e.Size,
                    e.Size,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public async ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, "Invalid entry ID.");
                var e = entries[(int)entryId.Value];
                if (e.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds MaxExtractionBytes.");

                var resolver = context.CompanionResolver ?? defaultResolver;
                if (resolver is null)
                    return Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"读取条目需要同目录封包 {e.ArchiveName}。", sourceName);

                IBinarySource arc;
                await _gate.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                    if (!_companions.TryGetValue(e.ArchiveName, out arc!))
                    {
                        var opened = await resolver.TryOpenCompanionAsync(e.ArchiveName, context).ConfigureAwait(false);
                        if (!opened.IsSuccess)
                            return opened.MapFailure<IBinarySource>();
                        arc = opened.Value;
                        _companions[e.ArchiveName] = arc;
                    }
                }
                finally
                {
                    _gate.Release();
                }

                Bounds(e.Offset, e.Size, arc.Length);
                return Result<IBinarySource>.Ok(arc.Slice(e.Offset, e.Size));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return Failure<IBinarySource>(ex, sourceName);
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var src in _companions.Values)
                    await src.DisposeAsync().ConfigureAwait(false);
                _companions.Clear();
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
            }

            await indexSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}
