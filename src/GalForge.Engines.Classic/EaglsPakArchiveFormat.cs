using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT GARbro-Mod compatible reader for EAGLS <c>.idx</c> / <c>.pak</c> archive pairs.
/// Supports plaintext and key-table-encrypted fixed-size index tables (28/36/40-byte records;
/// 280000/360000/400000 bytes, or +4 trailing seed byte variants), resolving the sibling file
/// through <see cref="ICompanionResolver"/>.
/// </summary>
public sealed class EaglsPakArchiveFormat()
    : ClassicFormat("archive.eagls.pak", "EAGLS PAK", "EAGLS", ".pak", ".idx"), IArchiveFormat
{
    private const int MaxEntryPathChars = 256;
    private static ReadOnlySpan<byte> DefaultKeyTable => "1qaz2wsx3edc4rfv5tgb6yhn7ujm8ik,9ol.0p;/-@:^[]"u8;

    private sealed record IndexSpec(long TableSize, int RecordSize, int NameSize, int OffsetPos, int SizePos);

    private static readonly IndexSpec[] Specs =
    [
        new(400_000, 40, 32, 32, 36),
        new(400_000, 40, 24, 24, 28),
        new(360_000, 36, 28, 28, 32),
        new(360_000, 36, 24, 24, 28),
        new(280_000, 28, 20, 20, 24)
    ];

    private static readonly long[] KnownTableSizes = [400_000, 360_000, 280_000];

    private sealed record EaglsEntry(string OriginalName, string NormalizedPath, long Offset, long Size);

    public new FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length <= 0 || limits.MaxProbeBytes < 40)
                return FormatProbeResult.NoMatch(FormatId);

            if (!string.Equals(Path.GetExtension(virtualName), ".idx", StringComparison.OrdinalIgnoreCase))
                return FormatProbeResult.NoMatch(FormatId);

            long len = source.Length;
            bool plainSize = KnownTableSizes.Contains(len);
            bool seededSize = KnownTableSizes.Contains(len - 4);
            if (!plainSize && !seededSize)
                return FormatProbeResult.NoMatch(FormatId);

            int probeBytes = (int)Math.Min(40, Math.Min(len, limits.MaxProbeBytes));
            Span<byte> head = stackalloc byte[probeBytes];
            source.ReadExactlyAt(0, head);

            if (plainSize && MatchesPlainFirstRecord(head, len))
                return new FormatProbeResult(FormatId, 0.90, [$"EAGLS plain index ({len} bytes)"]);

            if (seededSize && !IsUniformBytes(head))
                return new FormatProbeResult(FormatId, 0.45, [$"EAGLS seeded index candidate ({len} bytes)"], IsProtected: false);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
        }

        return FormatProbeResult.NoMatch(FormatId);
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        => Probe(virtualName, source, limits);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
        => Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string ext = Path.GetExtension(virtualName);
        bool openedIdx = ext.Equals(".idx", StringComparison.OrdinalIgnoreCase);
        bool openedPak = ext.Equals(".pak", StringComparison.OrdinalIgnoreCase);

        if (!openedIdx && !openedPak)
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Expected an EAGLS .idx or .pak file.", virtualName);

        if (context.CompanionResolver is null)
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.MissingCompanion,
                openedIdx
                    ? "打开 EAGLS .idx 索引需要同目录配对的 .pak 封包，但当前未提供 CompanionResolver。"
                    : "打开 EAGLS .pak 封包需要同目录配对的 .idx 索引，但当前未提供 CompanionResolver。",
                virtualName);

        string stem = Path.GetFileNameWithoutExtension(virtualName);
        if (string.IsNullOrWhiteSpace(stem))
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid EAGLS archive file name.", virtualName);

        string companionName = stem + (openedIdx ? ".pak" : ".idx");
        var companionRes = await context.CompanionResolver.TryOpenCompanionAsync(companionName, context).ConfigureAwait(false);
        if (!companionRes.IsSuccess)
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.MissingCompanion,
                $"未能找到 EAGLS 配对文件 '{companionName}'。",
                virtualName);

        IBinarySource companion = companionRes.Value;
        bool transferredOwnership = false;
        try
        {
            IBinarySource idxSource = openedIdx ? source : companion;
            IBinarySource pakSource = openedIdx ? companion : source;

            long idxBudget = Math.Min(context.Limits.MaxIndexBytes, context.Limits.MaxMemoryCacheBytes);
            if (!IsKnownIndexSize(idxSource.Length))
                throw new InvalidDataException($"Unsupported EAGLS index size {idxSource.Length}.");

            byte[] idxBytes = Bytes(idxSource, 0, idxSource.Length, idxBudget, context.CancellationToken);
            byte[] keyTable = ResolveKeyTable(context);
            uint? explicitSeed = ResolveExplicitSeed(context);

            var (entries, spec, encrypted) = ParseIndex(idxBytes, pakSource.Length, keyTable, explicitSeed, context);

            if (openedIdx)
                await source.DisposeAsync().ConfigureAwait(false);
            else
                await companion.DisposeAsync().ConfigureAwait(false);

            transferredOwnership = true;
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["eagls.recordSize"] = spec.RecordSize.ToString(CultureInfo.InvariantCulture),
                ["eagls.encryptedIndex"] = encrypted ? "true" : "false",
                ["entryCount"] = entries.Count.ToString(CultureInfo.InvariantCulture)
            };
            return Result<IArchiveSession>.Ok(new EaglsSession(this, virtualName, pakSource, entries, metadata));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
        finally
        {
            if (!transferredOwnership)
                await companion.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsKnownIndexSize(long length) =>
        KnownTableSizes.Contains(length) || KnownTableSizes.Contains(length - 4);

    private static bool IsUniformBytes(ReadOnlySpan<byte> bytes)
    {
        byte first = bytes[0];
        for (int i = 1; i < bytes.Length; i++)
        {
            if (bytes[i] != first) return false;
        }
        return true;
    }

    private static bool MatchesPlainFirstRecord(ReadOnlySpan<byte> head, long tableSize)
    {
        foreach (var spec in Specs)
        {
            if (spec.TableSize != tableSize || head.Length < spec.RecordSize)
                continue;

            if (!TryDecodeEntryName(head[..spec.NameSize], out _))
                continue;

            uint offset = U32(head, spec.OffsetPos);
            uint size = U32(head, spec.SizePos);
            if (size > 0 && offset <= uint.MaxValue - size)
                return true;
        }
        return false;
    }

    private byte[] ResolveKeyTable(OperationContext context)
    {
        string? custom = Key(context, "eagls_key");
        if (string.IsNullOrEmpty(custom))
            return DefaultKeyTable.ToArray();

        byte[] encoded = Encoding.ASCII.GetBytes(custom);
        Require(encoded.Length > 0, "EAGLS key table cannot be empty.");
        return encoded;
    }

    private uint? ResolveExplicitSeed(OperationContext context)
    {
        string? raw = Key(context, "eagls_seed");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hexSeed))
            return hexSeed;
        if (uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint decSeed))
            return decSeed;
        throw new InvalidDataException($"Invalid eagls_seed value '{raw}'.");
    }

    private static (List<EaglsEntry> Entries, IndexSpec Spec, bool Encrypted) ParseIndex(
        byte[] rawIndex,
        long pakLength,
        ReadOnlySpan<byte> keyTable,
        uint? explicitSeed,
        OperationContext context)
    {
        bool hasTrailingSeed = KnownTableSizes.Contains(rawIndex.LongLength - 4);
        long tableSize = hasTrailingSeed ? rawIndex.LongLength - 4 : rawIndex.LongLength;

        if (!hasTrailingSeed)
        {
            if (TryParseTable(rawIndex, tableSize, pakLength, context, out var plainEntries, out var plainSpec))
                return (plainEntries, plainSpec, false);

            if (explicitSeed.HasValue)
            {
                byte[] decrypted = DecryptTable(rawIndex.AsSpan(0, (int)tableSize), explicitSeed.Value, keyTable, context);
                if (TryParseTable(decrypted, tableSize, pakLength, context, out var encEntries, out var encSpec))
                    return (encEntries, encSpec, true);
            }
        }
        else
        {
            uint seed = explicitSeed ?? BinaryPrimitives.ReadUInt32LittleEndian(rawIndex.AsSpan((int)tableSize, 4));
            byte[] decrypted = DecryptTable(rawIndex.AsSpan(0, (int)tableSize), seed, keyTable, context);
            if (TryParseTable(decrypted, tableSize, pakLength, context, out var encEntries, out var encSpec))
                return (encEntries, encSpec, true);
        }

        throw new InvalidDataException("Index does not match a valid EAGLS layout or decryption key/seed.");
    }

    private static byte[] DecryptTable(
        ReadOnlySpan<byte> encrypted,
        uint seed,
        ReadOnlySpan<byte> keyTable,
        OperationContext context)
    {
        long budget = Math.Min(context.Limits.MaxIndexBytes, context.Limits.MaxMemoryCacheBytes);
        Size(checked(encrypted.Length * 2L), budget);
        byte[] output = new byte[encrypted.Length];
        uint state = seed;
        int keyLen = keyTable.Length;
        for (int i = 0; i < encrypted.Length; i++)
        {
            if ((i & 4095) == 0) context.CancellationToken.ThrowIfCancellationRequested();
            state = unchecked(state * 214013u + 2531011u);
            int rnd = (int)((state >> 16) & 0x7FFFu);
            output[i] = (byte)(encrypted[i] ^ keyTable[rnd % keyLen]);
        }
        return output;
    }

    private static bool TryParseTable(
        byte[] table,
        long tableSize,
        long pakLength,
        OperationContext context,
        out List<EaglsEntry> entries,
        out IndexSpec matchedSpec)
    {
        foreach (var spec in Specs)
        {
            if (spec.TableSize != tableSize) continue;
            if (TryParseWithSpec(table, spec, pakLength, context, out entries))
            {
                matchedSpec = spec;
                return true;
            }
        }

        entries = [];
        matchedSpec = Specs[0];
        return false;
    }

    private static bool TryParseWithSpec(
        byte[] table,
        IndexSpec spec,
        long pakLength,
        OperationContext context,
        out List<EaglsEntry> entries)
    {
        entries = new List<EaglsEntry>();
        int recordCount = table.Length / spec.RecordSize;
        long metadataUsed = 0;
        bool terminated = false;

        for (int i = 0; i < recordCount; i++)
        {
            if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
            int basePos = i * spec.RecordSize;
            var nameSlice = table.AsSpan(basePos, spec.NameSize);
            if (nameSlice[0] == 0)
            {
                terminated = true;
                continue;
            }

            if (terminated)
                return false;

            if (!TryDecodeEntryName(nameSlice, out string rawName))
                return false;

            if (!TryNormalizeSafePath(rawName, out string normalized))
                return false;

            for (int b = spec.SizePos + 4; b < spec.RecordSize; b++)
            {
                if (table[basePos + b] != 0)
                    return false;
            }

            long offset = U32(table, basePos + spec.OffsetPos);
            long size = U32(table, basePos + spec.SizePos);
            if (offset < 0 || size < 0 || offset > pakLength || size > pakLength - offset)
                return false;

            if (entries.Count >= context.Limits.MaxEntryCount)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "EAGLS entry count exceeds configured limit.");

            metadataUsed = checked(metadataUsed + normalized.Length * 2L);
            if (metadataUsed > context.Limits.MaxMetadataBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "EAGLS metadata exceeds configured limit.");

            entries.Add(new EaglsEntry(rawName, normalized, offset, size));
        }

        return entries.Count > 0;
    }

    private static bool TryDecodeEntryName(ReadOnlySpan<byte> field, out string decoded)
    {
        decoded = string.Empty;
        int nul = field.IndexOf((byte)0);
        if (nul == 0) return false;
        var span = nul < 0 ? field : field[..nul];
        if (span.Length == 0 || span.Length > MaxEntryPathChars) return false;

        // Require strictly zero padding after the first NUL terminator to avoid false positives.
        if (nul >= 0)
        {
            for (int i = nul + 1; i < field.Length; i++)
            {
                if (field[i] != 0) return false;
            }
        }

        try
        {
            string s = Sjis.GetString(span);
            if (string.IsNullOrWhiteSpace(s) || s.Any(c => char.IsControl(c) || c == ':'))
                return false;
            decoded = s;
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryNormalizeSafePath(string rawPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Length > MaxEntryPathChars)
            return false;

        string replaced = rawPath.Replace('\\', '/');
        if (replaced.StartsWith('/') || replaced.EndsWith('/') || Path.IsPathRooted(replaced))
            return false;

        foreach (string part in replaced.Split('/'))
        {
            if (part.Length == 0 || part is "." or "..")
                return false;
        }

        normalized = replaced;
        return true;
    }

    private sealed class EaglsSession(
        EaglsPakArchiveFormat format,
        string sourceName,
        IBinarySource pakSource,
        List<EaglsEntry> entries,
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
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.OriginalName,
                    item.NormalizedPath,
                    item.Size,
                    item.Size,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                if (item.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                return ValueTask.FromResult(Result<IBinarySource>.Ok(pakSource.Slice(item.Offset, item.Size)));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? pakSource.DisposeAsync()
            : ValueTask.CompletedTask;
    }
}
