using System.Buffers.Binary;
using System.Text.Json;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only archive parser for Electron / TyranoScript Chromium ASAR archives.
/// Validates required size/offset fields strictly, rejects symbolic links, uses overflow-safe subtraction,
/// and disposes intermediate entry leases on stream creation.
/// </summary>
public sealed class AsarArchiveFormat : IArchiveFormat, IFormatProbeHints
{
    public string FormatId => "archive.asar";
    public string DisplayName => "Electron / TyranoScript ASAR Archive";
    public string EngineFamily => "Electron / TyranoScript";
    public FormatProbeHints ProbeHints => new(MagicDwordsLE: [4], MinLength: 16);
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
            return FormatProbeResult.NoMatch(FormatId);

        if (headerSize < 8 || headerObjectSize < 4) return FormatProbeResult.NoMatch(FormatId);
        long baseOffset = 8L + headerSize;
        if (baseOffset > source.Length || 16L + jsonLength > baseOffset)
            return FormatProbeResult.NoMatch(FormatId);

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
        try
        {
            if (source.Length < 16)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "ASAR archive is truncated.", virtualName);

            uint pickleSize = source.ReadUInt32LE(0);
            uint headerSize = source.ReadUInt32LE(4);
            uint jsonLength = source.ReadUInt32LE(12);
            if (pickleSize != 4 || headerSize < 8 || jsonLength == 0 || jsonLength > context.Limits.MaxIndexBytes)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid ASAR header sizes.", virtualName);

            long baseOffset = 8L + headerSize;
            long jsonEnd = 16L + jsonLength;
            if (jsonEnd > baseOffset || baseOffset > source.Length)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "ASAR header exceeds archive length.", virtualName);

            byte[] jsonBytes = new byte[jsonLength];
            await source.ReadExactlyAtAsync(16, jsonBytes, context.CancellationToken).ConfigureAwait(false);

            var entries = new List<AsarEntry>();
            using (var doc = JsonDocument.Parse(jsonBytes))
            {
                if (!doc.RootElement.TryGetProperty("files", out var filesObj) || filesObj.ValueKind != JsonValueKind.Object)
                    return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "ASAR header missing root 'files' object.", virtualName);

                var walkErr = WalkDirectory(filesObj, "", baseOffset, source.Length, context.Limits.MaxEntryCount, entries);
                if (walkErr is not null)
                    return Result<IArchiveSession>.Fail(walkErr);
            }

            return Result<IArchiveSession>.Ok(new AsarSession(virtualName, source, entries));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or FormatException or EndOfStreamException or InvalidDataException)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"Invalid ASAR archive '{virtualName}': {ex.Message}", virtualName);
        }
    }

    private static DiagnosticMessage? WalkDirectory(
        JsonElement dirFiles,
        string prefix,
        long baseOffset,
        long totalLength,
        int maxEntries,
        List<AsarEntry> output)
    {
        long payloadSpace = totalLength - baseOffset;
        foreach (var prop in dirFiles.EnumerateObject())
        {
            string relPath = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}/{prop.Name}";
            var val = prop.Value;
            if (val.ValueKind != JsonValueKind.Object)
                return DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"ASAR entry '{relPath}' is not an object.", relPath);

            if (val.TryGetProperty("link", out _))
            {
                return DiagnosticMessage.Error(DiagnosticCode.UnsupportedVariant, $"ASAR symbolic link entry '{relPath}' is not supported.", relPath);
            }

            if (val.TryGetProperty("files", out var subFiles) && subFiles.ValueKind == JsonValueKind.Object)
            {
                var err = WalkDirectory(subFiles, relPath, baseOffset, totalLength, maxEntries, output);
                if (err is not null) return err;
                continue;
            }

            if (output.Count >= maxEntries)
            {
                return DiagnosticMessage.Error(DiagnosticCode.ResourceLimitExceeded, $"ASAR entry count exceeds limit ({maxEntries}).", relPath);
            }

            if (!val.TryGetProperty("size", out var sz) || sz.ValueKind != JsonValueKind.Number || !sz.TryGetInt64(out long size) || size < 0)
            {
                return DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"ASAR entry '{relPath}' is missing a valid non-negative 'size'.", relPath);
            }

            bool unpacked = val.TryGetProperty("unpacked", out var up) && up.ValueKind == JsonValueKind.True;
            long offset = 0;

            if (!unpacked)
            {
                if (!val.TryGetProperty("offset", out var offProp))
                {
                    return DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"ASAR entry '{relPath}' is missing required 'offset'.", relPath);
                }

                bool validOffset = offProp.ValueKind switch
                {
                    JsonValueKind.String => long.TryParse(offProp.GetString(), out offset),
                    JsonValueKind.Number => offProp.TryGetInt64(out offset),
                    _ => false
                };

                if (!validOffset || offset < 0)
                {
                    return DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"ASAR entry '{relPath}' has invalid 'offset'.", relPath);
                }

                if (offset > payloadSpace || size > payloadSpace - offset)
                {
                    return DiagnosticMessage.Error(DiagnosticCode.MalformedData, $"ASAR entry '{relPath}' exceeds archive bounds.", relPath);
                }
            }

            long absOffset = unpacked ? 0 : baseOffset + offset;
            var caps = unpacked
                ? ArchiveEntryCapabilities.None
                : ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess;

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
                unpacked));
        }

        return null;
    }

    private sealed record AsarEntry(ArchiveEntry Entry, long AbsoluteOffset, long Size, bool Unpacked);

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
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found."));

            var item = entries[idx];
            if (item.Unpacked)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"ASAR entry '{item.Entry.NormalizedPath}' is stored unpacked in companion .asar.unpacked directory.",
                    item.Entry.NormalizedPath));
            }

            return ValueTask.FromResult(Result<IBinarySource>.Ok(source.Slice(item.AbsoluteOffset, item.Size)));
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
