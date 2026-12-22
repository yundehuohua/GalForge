using System.Buffers.Binary;
using System.Text.Json;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only archive parser for Electron / TyranoScript Chromium ASAR archives.
/// Uses lazy IBinarySource slices for zero-copy entry access.
/// </summary>
public sealed class AsarArchiveFormat : IArchiveFormat
{
    public string FormatId => "archive.asar";
    public string DisplayName => "Electron / TyranoScript ASAR Archive";
    public string EngineFamily => "Electron / TyranoScript";
    public IReadOnlyList<string> KnownExtensions => [".asar"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 16) return FormatProbeResult.NoMatch(FormatId);

        Span<byte> hdr = stackalloc byte[16];
        if (source.ReadAt(0, hdr) < 16) return FormatProbeResult.NoMatch(FormatId);

        uint picklePayloadSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
        uint headerObjectSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        uint jsonLength = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);

        if (picklePayloadSize != 4 || jsonLength == 0 || jsonLength > limits.MaxIndexBytes)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }

        if (headerSize < 8 || headerObjectSize < 4) return FormatProbeResult.NoMatch(FormatId);
        long baseOffset = checked(8L + headerSize);
        if (baseOffset > source.Length || checked(16L + jsonLength) > baseOffset)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }

        byte first = source.ReadUInt8(16);
        if (first != (byte)'{') return FormatProbeResult.NoMatch(FormatId);

        double conf = virtualName.EndsWith(".asar", StringComparison.OrdinalIgnoreCase) ? 0.96 : 0.80;
        return new FormatProbeResult(FormatId, conf, [$"ASAR pickle header (jsonLen={jsonLength}, base={baseOffset})"]);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (source.Length < 16)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "ASAR archive is truncated.", virtualName);
        }

        uint pickleSize = source.ReadUInt32LE(0);
        uint headerSize = source.ReadUInt32LE(4);
        uint jsonLength = source.ReadUInt32LE(12);
        if (pickleSize != 4 || jsonLength == 0 || jsonLength > context.Limits.MaxIndexBytes)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid ASAR header sizes.", virtualName);
        }

        long baseOffset;
        long jsonEnd;
        try
        {
            baseOffset = checked(8L + headerSize);
            jsonEnd = checked(16L + jsonLength);
        }
        catch (OverflowException)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "ASAR header offset overflow.", virtualName);
        }

        if (jsonEnd > baseOffset || baseOffset > source.Length)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "ASAR header exceeds archive length.", virtualName);
        }

        byte[] jsonBytes = new byte[jsonLength];
        await source.ReadExactlyAtAsync(16, jsonBytes, context.CancellationToken).ConfigureAwait(false);

        var entries = new List<AsarEntry>();
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            if (!doc.RootElement.TryGetProperty("files", out var filesObj) || filesObj.ValueKind != JsonValueKind.Object)
            {
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "ASAR header missing root 'files' object.", virtualName);
            }

            WalkDirectory(filesObj, "", baseOffset, source.Length, context.Limits.MaxEntryCount, entries);
        }
        catch (JsonException ex)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"Invalid ASAR JSON index: {ex.Message}", virtualName);
        }
        catch (InvalidOperationException ex)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.ResourceLimitExceeded, ex.Message, virtualName);
        }

        return Result<IArchiveSession>.Ok(new AsarSession(virtualName, source, entries));
    }

    private static void WalkDirectory(
        JsonElement dirFiles,
        string prefix,
        long baseOffset,
        long totalLength,
        int maxEntries,
        List<AsarEntry> output)
    {
        foreach (var prop in dirFiles.EnumerateObject())
        {
            string relPath = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}/{prop.Name}";
            var val = prop.Value;
            if (val.ValueKind != JsonValueKind.Object) continue;

            if (val.TryGetProperty("files", out var subFiles) && subFiles.ValueKind == JsonValueKind.Object)
            {
                WalkDirectory(subFiles, relPath, baseOffset, totalLength, maxEntries, output);
                continue;
            }

            if (output.Count >= maxEntries)
            {
                throw new InvalidOperationException($"ASAR entry count exceeds limit ({maxEntries}).");
            }

            bool unpacked = val.TryGetProperty("unpacked", out var up) && up.ValueKind == JsonValueKind.True;
            long size = val.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var sVal) ? sVal : 0;
            long offset = 0;

            if (!unpacked && val.TryGetProperty("offset", out var offProp))
            {
                if (offProp.ValueKind == JsonValueKind.String && long.TryParse(offProp.GetString(), out long parsed))
                {
                    offset = parsed;
                }
                else if (offProp.ValueKind == JsonValueKind.Number && offProp.TryGetInt64(out long num))
                {
                    offset = num;
                }
            }

            long absOffset = checked(baseOffset + offset);
            bool validRange = !unpacked && offset >= 0 && size >= 0 && absOffset <= totalLength && checked(absOffset + size) <= totalLength;

            var caps = unpacked
                ? ArchiveEntryCapabilities.None
                : validRange
                    ? ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess
                    : ArchiveEntryCapabilities.None;

            var meta = unpacked
                ? new Dictionary<string, string> { ["asar.unpacked"] = "true" }
                : new Dictionary<string, string>();

            output.Add(new AsarEntry(
                new ArchiveEntry(
                    new ArchiveEntryId(output.Count + 1),
                    relPath,
                    relPath,
                    size,
                    size,
                    caps,
                    Metadata: meta),
                absOffset,
                size,
                unpacked,
                validRange));
        }
    }

    private sealed record AsarEntry(ArchiveEntry Entry, long AbsoluteOffset, long Size, bool Unpacked, bool ValidRange);

    private sealed class AsarSession(string sourceName, IBinarySource source, List<AsarEntry> entries) : IArchiveSession
    {
        public string FormatId => "archive.asar";
        public string EngineFamily => "Electron / TyranoScript";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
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

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            int idx = (int)entryId.Value - 1;
            if (idx < 0 || idx >= entries.Count)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found."));
            }

            var item = entries[idx];
            if (item.Unpacked)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"ASAR entry '{item.Entry.NormalizedPath}' is stored unpacked in companion .asar.unpacked directory.",
                    item.Entry.NormalizedPath));
            }

            if (!item.ValidRange)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.MalformedData,
                    $"ASAR entry '{item.Entry.NormalizedPath}' has out-of-bounds offset/size.",
                    item.Entry.NormalizedPath));
            }

            return ValueTask.FromResult(Result<IBinarySource>.Ok(source.Slice(item.AbsoluteOffset, item.Size)));
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            return res.IsSuccess
                ? Result<Stream>.Ok(res.Value.OpenRead())
                : res.MapFailure<Stream>();
        }

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
