using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only parser for official Ren'Py RPA-2.0 and RPA-3.0 archives.
/// Preserves multi-segment entries and enforces aggregate prefix/extraction budgets.
/// Uses SafePickleReader (non-executing primitive-only VM).
/// </summary>
public sealed class RenPyRpaArchiveFormat : IArchiveFormat, IFormatProbeHints
{
    public string FormatId => "archive.renpy.rpa";
    public string DisplayName => "Ren'Py RPA Archive (v2.0 / v3.0)";
    public string EngineFamily => "Ren'Py";
    public FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("RPA-"u8) with { MinLength = 25 };
    public IReadOnlyList<string> KnownExtensions => [".rpa"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 25) return FormatProbeResult.NoMatch(FormatId);
        int readLen = (int)Math.Min(64, source.Length);
        byte[] head = source.ReadBytesAt(0, readLen);
        string text = Encoding.ASCII.GetString(head);
        if (text.StartsWith("RPA-3.0 ", StringComparison.Ordinal))
            return new FormatProbeResult(FormatId, 0.98, ["RPA-3.0 header"], VariantHint: "3.0");
        if (text.StartsWith("RPA-2.0 ", StringComparison.Ordinal))
            return new FormatProbeResult(FormatId, 0.98, ["RPA-2.0 header"], VariantHint: "2.0");
        return FormatProbeResult.NoMatch(FormatId);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            int readLen = (int)Math.Min(128, source.Length);
            byte[] head = new byte[readLen];
            await source.ReadExactlyAtAsync(0, head, context.CancellationToken).ConfigureAwait(false);
            int nl = Array.IndexOf(head, (byte)'\n');
            if (nl < 0)
            {
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "RPA header line is missing newline.", virtualName);
            }

            string headerLine = Encoding.ASCII.GetString(head, 0, nl).TrimEnd('\r');
            string[] parts = headerLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "RPA header is malformed.", virtualName);
            }

            long indexOffset;
            long key = 0;
            if (parts[0] == "RPA-2.0" && parts.Length >= 2)
            {
                if (!long.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out indexOffset))
                    return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid RPA-2.0 index offset.", virtualName);
            }
            else if (parts[0] == "RPA-3.0" && parts.Length >= 3)
            {
                if (!long.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out indexOffset) ||
                    !long.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out key))
                    return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid RPA-3.0 header fields.", virtualName);
            }
            else
            {
                return Result<IArchiveSession>.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported RPA version '{parts[0]}'.", virtualName);
            }

            if (indexOffset < nl + 1 || indexOffset >= source.Length)
            {
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "RPA index offset is out of range.", virtualName);
            }

            long compressedLen = source.Length - indexOffset;
            if (compressedLen > context.Limits.MaxIndexBytes)
            {
                return Result<IArchiveSession>.Fail(DiagnosticCode.ResourceLimitExceeded, "RPA index exceeds max index byte limit.", virtualName);
            }

            byte[] compressed = new byte[compressedLen];
            await source.ReadExactlyAtAsync(indexOffset, compressed, context.CancellationToken).ConfigureAwait(false);

            byte[] pickleBytes;
            using (var ms = new MemoryStream(compressed, writable: false))
            using (var zlib = new ZLibStream(ms, CompressionMode.Decompress))
            using (var outMs = new MemoryStream())
            {
                await CopyBoundedAsync(zlib, outMs, context.Limits.MaxIndexBytes, context.CancellationToken).ConfigureAwait(false);
                pickleBytes = outMs.ToArray();
            }

            long maxPrefixBudget = Math.Min(context.Limits.MaxIndexBytes, context.Limits.MaxMemoryCacheBytes);
            object? root = SafePickleReader.Load(
                pickleBytes,
                context.Limits.MaxEntryCount,
                maxPrefixBudget,
                context.CancellationToken);

            if (root is not Dictionary<object, object?> dict)
            {
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "RPA index root is not a dictionary.", virtualName);
            }

            long aggregatePrefixBytes = 0;
            long totalSegmentRefs = 0;
            long maxTotalSegmentRefs = checked((long)context.Limits.MaxEntryCount * 4L);
            var validatedSegmentLists = new Dictionary<List<object?>, (RpaSegment[] Segments, long PackedSum, long UnpackedSum)>(ReferenceEqualityComparer.Instance);
            var items = new List<RpaEntry>();
            foreach (var (kObj, vObj) in dict)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (items.Count >= context.Limits.MaxEntryCount)
                {
                    return Result<IArchiveSession>.Fail(DiagnosticCode.ResourceLimitExceeded, "RPA entry count exceeds limit.", virtualName);
                }

                string path = kObj switch
                {
                    string s => s,
                    byte[] b => Encoding.UTF8.GetString(b),
                    _ => kObj.ToString() ?? string.Empty
                };
                if (string.IsNullOrEmpty(path)) continue;

                if (vObj is not List<object?> rawSegments || rawSegments.Count == 0)
                {
                    return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"RPA entry '{path}' has invalid segment list.", virtualName);
                }

                totalSegmentRefs = checked(totalSegmentRefs + rawSegments.Count);
                if (totalSegmentRefs > maxTotalSegmentRefs)
                {
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.ResourceLimitExceeded,
                        $"RPA expanded segment reference count exceeds limit ({maxTotalSegmentRefs}).",
                        virtualName);
                }

                if (!validatedSegmentLists.TryGetValue(rawSegments, out var segInfo))
                {
                    var segments = new List<RpaSegment>(rawSegments.Count);
                    long packedSum = 0;
                    long unpackedSum = 0;

                    foreach (var segObj in rawSegments)
                    {
                        if (segObj is not object?[] seg || seg.Length < 2)
                        {
                            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"RPA entry '{path}' has malformed segment tuple.", virtualName);
                        }

                        long offset = ToInt64(seg[0]) ^ key;
                        long dataLen = ToInt64(seg[1]) ^ key;
                        if (offset < 0 || dataLen < 0 || offset > source.Length || dataLen > source.Length - offset)
                        {
                            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"RPA entry '{path}' segment exceeds archive bounds.", virtualName);
                        }

                        byte[] prefix = seg.Length >= 3 ? ToPrefixBytesBounded(seg[2], ref aggregatePrefixBytes, maxPrefixBudget) : [];
                        packedSum = checked(packedSum + dataLen);
                        unpackedSum = checked(unpackedSum + prefix.Length + dataLen);
                        if (unpackedSum > context.Limits.MaxExtractionBytes)
                        {
                            return Result<IArchiveSession>.Fail(DiagnosticCode.ResourceLimitExceeded, $"RPA entry '{path}' exceeds max extraction limit.", virtualName);
                        }

                        segments.Add(new RpaSegment(offset, dataLen, prefix));
                    }

                    segInfo = (segments.ToArray(), packedSum, unpackedSum);
                    validatedSegmentLists[rawSegments] = segInfo;
                }

                items.Add(new RpaEntry(
                    new ArchiveEntry(
                        new ArchiveEntryId(items.Count + 1),
                        path,
                        path.Replace('\\', '/'),
                        segInfo.PackedSum,
                        segInfo.UnpackedSum,
                        ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess),
                    segInfo.Segments));
            }

            items.Sort(static (a, b) => string.Compare(a.Entry.NormalizedPath, b.Entry.NormalizedPath, StringComparison.OrdinalIgnoreCase));
            for (int i = 0; i < items.Count; i++)
            {
                items[i] = items[i] with { Entry = items[i].Entry with { Id = new ArchiveEntryId(i + 1) } };
            }

            return Result<IArchiveSession>.Ok(new RpaSession(virtualName, parts[0], source, items));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException or FormatException or EndOfStreamException or IOException)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"Malformed RPA archive '{virtualName}': {ex.Message}", virtualName);
        }
    }

    private static long ToInt64(object? value) => value switch
    {
        long l => l,
        BigInteger bi when bi >= long.MinValue && bi <= long.MaxValue => (long)bi,
        _ => throw new InvalidDataException($"Expected 64-bit integer in RPA segment, got {value?.GetType().Name ?? "null"}.")
    };

    private static byte[] ToPrefixBytesBounded(object? value, ref long aggregateBytes, long maxBudget)
    {
        if (value is null) return [];
        byte[] bytes = value switch
        {
            byte[] b => b,
            string s => Encoding.Latin1.GetBytes(s),
            _ => throw new InvalidDataException($"Expected bytes/string prefix in RPA segment, got {value.GetType().Name}.")
        };

        if (bytes.Length > maxBudget - aggregateBytes)
        {
            throw new InvalidDataException("RPA aggregate prefix byte budget exceeded.");
        }

        aggregateBytes += bytes.Length;
        return bytes;
    }

    private static async ValueTask CopyBoundedAsync(Stream input, Stream output, long maxBytes, CancellationToken ct)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int n = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) break;
            if (n > maxBytes - total) throw new InvalidDataException("Decompressed RPA index exceeds limit.");
            total += n;
            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
    }

    private sealed record RpaSegment(long Offset, long DataLength, byte[] Prefix);
    private sealed record RpaEntry(ArchiveEntry Entry, RpaSegment[] Segments);

    private sealed class RpaSession(string sourceName, string version, IBinarySource source, List<RpaEntry> entries) : IArchiveSession
    {
        public string FormatId => "archive.renpy.rpa";
        public string EngineFamily => "Ren'Py";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["rpa.version"] = version,
            ["entryCount"] = entries.Count.ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            foreach (var e in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                yield return e.Entry;
            }
            await Task.CompletedTask;
        }

        public async ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            int idx = (int)entryId.Value - 1;
            if (idx < 0 || idx >= entries.Count)
                return Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found.");

            var item = entries[idx];
            if (item.Segments.Length == 1 && item.Segments[0].Prefix.Length == 0)
            {
                var seg = item.Segments[0];
                return Result<IBinarySource>.Ok(source.Slice(seg.Offset, seg.DataLength));
            }

            long total = item.Entry.UnpackedSize ?? 0;
            if (total > context.Limits.MaxMemoryCacheBytes || total > int.MaxValue)
            {
                return Result<IBinarySource>.Fail(DiagnosticCode.ResourceLimitExceeded, "Multi-segment RPA entry exceeds memory cache limit.");
            }

            byte[] combined = new byte[(int)total];
            int writePos = 0;
            foreach (var seg in item.Segments)
            {
                if (seg.Prefix.Length > 0)
                {
                    Buffer.BlockCopy(seg.Prefix, 0, combined, writePos, seg.Prefix.Length);
                    writePos += seg.Prefix.Length;
                }
                if (seg.DataLength > 0)
                {
                    await source.ReadExactlyAtAsync(seg.Offset, combined.AsMemory(writePos, (int)seg.DataLength), context.CancellationToken)
                        .ConfigureAwait(false);
                    writePos += (int)seg.DataLength;
                }
            }

            return Result<IBinarySource>.Ok(new InMemorySliceSource(combined));
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
