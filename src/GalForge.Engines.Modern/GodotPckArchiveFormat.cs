using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only archive parser for standard Godot PCK containers (format v1, v2, and v3).
/// Encrypted directory/entry flags are explicitly surfaced as ProtectedResource.
/// </summary>
public sealed class GodotPckArchiveFormat : IArchiveFormat
{
    private const uint GdpcMagic = 0x43504447; // "GDPC"
    private const uint PackDirEncryptedFlag = 1u << 0;
    private const uint PackRelFileBaseFlag = 1u << 1;
    private const uint FileEncryptedFlag = 1u << 0;

    public string FormatId => "archive.godot.pck";
    public string DisplayName => "Godot PCK Archive (v1 / v2 / v3)";
    public string EngineFamily => "Godot";
    public IReadOnlyList<string> KnownExtensions => [".pck"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 84) return FormatProbeResult.NoMatch(FormatId);
        uint magic = source.ReadUInt32LE(0);
        if (magic != GdpcMagic) return FormatProbeResult.NoMatch(FormatId);

        uint formatVer = source.ReadUInt32LE(4);
        if (formatVer is < 1 or > 3)
            return new FormatProbeResult(FormatId, 0.55, [$"GDPC magic with unsupported version {formatVer}"], VariantHint: $"v{formatVer}");

        bool encrypted = false;
        if (formatVer >= 2)
        {
            uint flags = source.ReadUInt32LE(20);
            encrypted = (flags & PackDirEncryptedFlag) != 0;
        }

        return new FormatProbeResult(FormatId, 0.99, [$"Godot GDPC format v{formatVer}"], IsProtected: encrypted, VariantHint: $"v{formatVer}");
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (source.Length < 84)
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Godot PCK header is truncated.", virtualName));
        }

        uint magic = source.ReadUInt32LE(0);
        if (magic != GdpcMagic)
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid Godot PCK magic.", virtualName));
        }

        uint formatVer = source.ReadUInt32LE(4);
        uint major = source.ReadUInt32LE(8);
        uint minor = source.ReadUInt32LE(12);
        uint patch = source.ReadUInt32LE(16);

        long cursor = 20;
        uint flags = 0;
        ulong fileBaseOffset = 0;
        long dirOffset;

        if (formatVer == 1)
        {
            cursor += 16 * 4; // reserved
            dirOffset = cursor;
        }
        else if (formatVer == 2)
        {
            flags = source.ReadUInt32LE(cursor);
            cursor += 4;
            fileBaseOffset = source.ReadUInt64LE(cursor);
            cursor += 8;
            cursor += 16 * 4; // reserved
            dirOffset = cursor;
        }
        else if (formatVer == 3)
        {
            flags = source.ReadUInt32LE(cursor);
            cursor += 4;
            fileBaseOffset = source.ReadUInt64LE(cursor);
            cursor += 8;
            dirOffset = (long)source.ReadUInt64LE(cursor);
            cursor += 8;
        }
        else
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Unsupported Godot PCK format version {formatVer}.",
                virtualName));
        }

        if ((flags & PackDirEncryptedFlag) != 0)
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                DiagnosticCode.ProtectedResource,
                "Godot PCK directory is encrypted.",
                virtualName));
        }

        if (dirOffset < 0 || dirOffset + 4 > source.Length)
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Godot PCK directory offset is out of range.", virtualName));
        }

        uint fileCount = source.ReadUInt32LE(dirOffset);
        if (fileCount > context.Limits.MaxEntryCount)
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.ResourceLimitExceeded, $"Godot PCK entry count {fileCount} exceeds limit.", virtualName));
        }

        long pos = dirOffset + 4;
        var entries = new List<PckEntry>((int)Math.Min(fileCount, 4096));
        for (uint i = 0; i < fileCount; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (pos + 4 > source.Length)
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Truncated Godot PCK directory entry.", virtualName));

            uint pathLen = source.ReadUInt32LE(pos);
            pos += 4;
            if (pathLen == 0 || pathLen > 4096 || pos + pathLen + 32 > source.Length)
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid Godot PCK path length.", virtualName));

            byte[] pathBytes = source.ReadBytesAt(pos, (int)pathLen);
            pos += pathLen;
            string path = Encoding.UTF8.GetString(pathBytes).TrimEnd('\0');
            if (path.StartsWith("res://", StringComparison.OrdinalIgnoreCase)) path = path[6..];

            ulong rawOff = source.ReadUInt64LE(pos);
            pos += 8;
            ulong size = source.ReadUInt64LE(pos);
            pos += 8;
            pos += 16; // MD5

            uint entryFlags = 0;
            if (formatVer >= 2)
            {
                if (pos + 4 > source.Length)
                    return ValueTask.FromResult(Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Truncated Godot PCK entry flags.", virtualName));
                entryFlags = source.ReadUInt32LE(pos);
                pos += 4;
            }

            ulong absOff = formatVer >= 2 && (flags & PackRelFileBaseFlag) != 0
                ? checked(fileBaseOffset + rawOff)
                : rawOff;

            bool encryptedEntry = (entryFlags & FileEncryptedFlag) != 0;
            bool inBounds = absOff <= (ulong)source.Length && size <= (ulong)source.Length - absOff;
            var caps = encryptedEntry
                ? ArchiveEntryCapabilities.Protected
                : inBounds
                    ? ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess
                    : ArchiveEntryCapabilities.None;

            entries.Add(new PckEntry(
                new ArchiveEntry(
                    new ArchiveEntryId(i + 1),
                    path,
                    path.Replace('\\', '/'),
                    (long)size,
                    (long)size,
                    caps),
                (long)absOff,
                (long)size,
                encryptedEntry,
                inBounds));
        }

        var meta = new Dictionary<string, string>
        {
            ["godot.formatVersion"] = formatVer.ToString(),
            ["godot.engineVersion"] = $"{major}.{minor}.{patch}",
            ["entryCount"] = entries.Count.ToString()
        };
        return ValueTask.FromResult(Result<IArchiveSession>.Ok(new PckSession(virtualName, source, entries, meta)));
    }

    private sealed record PckEntry(ArchiveEntry Entry, long Offset, long Size, bool Encrypted, bool InBounds);

    private sealed class PckSession(
        string sourceName,
        IBinarySource source,
        List<PckEntry> entries,
        IReadOnlyDictionary<string, string> metadata) : IArchiveSession
    {
        public string FormatId => "archive.godot.pck";
        public string EngineFamily => "Godot";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata => metadata;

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
            if (item.Encrypted)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.ProtectedResource, $"Godot PCK entry '{item.Entry.NormalizedPath}' is encrypted."));
            if (!item.InBounds)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MalformedData, $"Godot PCK entry '{item.Entry.NormalizedPath}' exceeds archive bounds."));

            return ValueTask.FromResult(Result<IBinarySource>.Ok(source.Slice(item.Offset, item.Size)));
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
