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
/// Uses SafePickleReader (non-executing primitive-only VM) instead of Python pickle deserialization.
/// </summary>
public sealed class RenPyRpaArchiveFormat : IArchiveFormat
{
    public string FormatId => "archive.renpy.rpa";
    public string DisplayName => "Ren'Py RPA Archive (v2.0 / v3.0)";
    public string EngineFamily => "Ren'Py";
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
        try
        {
            using var ms = new MemoryStream(compressed, writable: false);
            using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            await CopyBoundedAsync(zlib, outMs, context.Limits.MaxIndexBytes, context.CancellationToken).ConfigureAwait(false);
            pickleBytes = outMs.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"Failed to decompress RPA index: {ex.Message}", virtualName);
        }

        object? root;
        try
        {
            root = SafePickleReader.Load(pickleBytes, context.Limits.MaxEntryCount);
        }
        catch (InvalidDataException ex)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"Rejected unsafe or malformed RPA pickle index: {ex.Message}", virtualName);
        }

        if (root is not Dictionary<object, object?> dict)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "RPA index root is not a dictionary.", virtualName);
        }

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

            if (vObj is not List<object?> segments || segments.Count == 0 || segments[0] is not object?[] seg || seg.Length < 2)
            {
                continue;
            }

            long rawOff = ToInt64(seg[0]);
            long rawLen = ToInt64(seg[1]);
            byte[] prefix = seg.Length >= 3 ? ToBytes(seg[2]) : Array.Empty<byte>();

            long offset = rawOff ^ key;
            long dataLen = rawLen ^ key;
            if (offset < 0 || dataLen < 0 || checked(offset + dataLen) > source.Length)
            {
                continue;
            }

            long totalSize = checked(prefix.Length + dataLen);
            items.Add(new RpaEntry(
                new ArchiveEntry(
                    new ArchiveEntryId(items.Count + 1),
                    path,
                    path.Replace('\\', '/'),
                    dataLen,
                    totalSize,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess),
                offset,
                dataLen,
                prefix));
        }

        items.Sort(static (a, b) => string.Compare(a.Entry.NormalizedPath, b.Entry.NormalizedPath, StringComparison.OrdinalIgnoreCase));
        for (int i = 0; i < items.Count; i++)
        {
            items[i] = items[i] with { Entry = items[i].Entry with { Id = new ArchiveEntryId(i + 1) } };
        }

        return Result<IArchiveSession>.Ok(new RpaSession(virtualName, parts[0], source, items));
    }

    private static long ToInt64(object? value) => value switch
    {
        long l => l,
        BigInteger bi => (long)bi,
        _ => throw new InvalidDataException($"Expected integer in RPA segment, got {value?.GetType().Name ?? "null"}.")
    };

    private static byte[] ToBytes(object? value) => value switch
    {
        byte[] b => b,
        string s => Encoding.Latin1.GetBytes(s),
        _ => Array.Empty<byte>()
    };

    private static async ValueTask CopyBoundedAsync(Stream input, Stream output, long maxBytes, CancellationToken ct)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int n = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) break;
            total = checked(total + n);
            if (total > maxBytes) throw new InvalidDataException("Decompressed RPA index exceeds limit.");
            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
    }

    private sealed record RpaEntry(ArchiveEntry Entry, long Offset, long DataLength, byte[] Prefix);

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
            if (item.Prefix.Length == 0)
            {
                return Result<IBinarySource>.Ok(source.Slice(item.Offset, item.DataLength));
            }

            if (item.Entry.UnpackedSize > context.Limits.MaxDecodedImageBytes)
            {
                return Result<IBinarySource>.Fail(DiagnosticCode.ResourceLimitExceeded, "Prefixed RPA entry exceeds memory limit.");
            }

            byte[] combined = new byte[item.Prefix.Length + item.DataLength];
            Buffer.BlockCopy(item.Prefix, 0, combined, 0, item.Prefix.Length);
            await source.ReadExactlyAtAsync(item.Offset, combined.AsMemory(item.Prefix.Length), context.CancellationToken)
                .ConfigureAwait(false);
            return Result<IBinarySource>.Ok(new InMemorySliceSource(combined));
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
