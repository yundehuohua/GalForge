using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only archive parser for RPG Maker RGSSAD v1 (XP <c>.rgssad</c> / VX <c>.rgss2a</c>)
/// and RGSSAD v3 (VX Ace <c>.rgss3a</c>) archives with position-independent lazy XOR decryption.
/// </summary>
public sealed class RgssadArchiveFormat : IArchiveFormat, IFormatProbeHints
{
    private const uint V1InitialKey = 0xDEADCAFEu;
    private const int MaxEntryNameBytes = 4096;
    private static ReadOnlySpan<byte> Magic => "RGSSAD\0"u8;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public string FormatId => "archive.rpgmaker.rgssad";
    public string DisplayName => "RPG Maker RGSS";
    public string EngineFamily => "RPG Maker";
    public FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(Magic) with { MinLength = 8 };
    public IReadOnlyList<string> KnownExtensions => [".rgssad", ".rgss2a", ".rgss3a"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 8 || limits.MaxProbeBytes < 8)
            return FormatProbeResult.NoMatch(FormatId);

        Span<byte> header = stackalloc byte[8];
        try
        {
            ReadExactly(source, 0, header);
        }
        catch (EndOfStreamException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }

        if (!header[..7].SequenceEqual(Magic))
            return FormatProbeResult.NoMatch(FormatId);

        byte version = header[7];
        if (version is not (1 or 3))
            return FormatProbeResult.NoMatch(FormatId);

        if (version == 3 && (source.Length < 12 || limits.MaxProbeBytes < 12))
            return FormatProbeResult.NoMatch(FormatId);

        string ext = Path.GetExtension(virtualName);
        bool knownExt = ext.Equals(".rgssad", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".rgss2a", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".rgss3a", StringComparison.OrdinalIgnoreCase);

        double confidence = knownExt ? 0.98 : 0.85;
        string variant = version == 1 ? "v1" : "v3";
        return new FormatProbeResult(FormatId, confidence, [$"RGSSAD {variant} header"], VariantHint: variant);
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 8)
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                    DiagnosticCode.MalformedData, "RGSSAD archive header is truncated.", virtualName));

            Span<byte> header = stackalloc byte[8];
            ReadExactly(source, 0, header);
            if (!header[..7].SequenceEqual(Magic))
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                    DiagnosticCode.MalformedData, "Invalid RGSSAD archive signature.", virtualName));

            byte version = header[7];
            var (entries, error) = version switch
            {
                1 => ParseV1(source, context.Limits, context.CancellationToken),
                3 => ParseV3(source, context.Limits, context.CancellationToken),
                _ => (null, DiagnosticMessage.Error(
                    DiagnosticCode.UnsupportedVariant,
                    $"Unsupported RGSSAD version {version}.",
                    virtualName))
            };

            if (error is not null)
                return ValueTask.FromResult(Result<IArchiveSession>.Fail(error));

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rgssad.version"] = version.ToString(),
                ["entryCount"] = entries!.Count.ToString()
            };
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new RgssadSession(this, virtualName, source, entries, metadata)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EndOfStreamException or InvalidDataException or OverflowException or ArgumentException)
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                DiagnosticCode.MalformedData, $"Invalid RGSSAD archive '{virtualName}': {ex.Message}", virtualName));
        }
    }

    private static (List<RgssEntry>? Entries, DiagnosticMessage? Error) ParseV1(
        IBinarySource source,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var entries = new List<RgssEntry>();
        uint key = V1InitialKey;
        long pos = 8;
        long indexBytes = 0;
        long metadataBytes = 0;
        long metadataBudget = Math.Min(limits.MaxMetadataBytes, limits.MaxMemoryCacheBytes);

        while (pos < source.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (entries.Count >= limits.MaxEntryCount)
                return (null, LimitError($"RGSSAD entry count exceeds limit ({limits.MaxEntryCount})."));

            if (source.Length - pos < 4)
                return (null, MalformedError("Truncated RGSSAD v1 entry name length."));

            uint nameLen = ReadUInt32LEChecked(source, pos) ^ key;
            pos += 4;
            key = NextKey(key);

            if (nameLen == 0 || nameLen > MaxEntryNameBytes)
                return (null, MalformedError($"Invalid RGSSAD v1 entry name length: {nameLen}."));

            if (!TryCharge(ref indexBytes, 8L + nameLen, limits.MaxIndexBytes))
                return (null, LimitError($"RGSSAD index size exceeds limit ({limits.MaxIndexBytes})."));
            if (!TryCharge(ref metadataBytes, nameLen, metadataBudget))
                return (null, LimitError($"RGSSAD metadata size exceeds limit ({metadataBudget})."));

            if (source.Length - pos < nameLen)
                return (null, MalformedError("Truncated RGSSAD v1 entry name."));

            string rawName = ReadAndDecryptV1Name(source, pos, (int)nameLen, ref key);
            pos += nameLen;

            if (!TryNormalizeSafePath(rawName, out string normalizedPath))
                return (null, MalformedError($"Unsafe or invalid RGSSAD entry path '{rawName}'."));

            if (source.Length - pos < 4)
                return (null, MalformedError("Truncated RGSSAD v1 entry size."));

            uint size = ReadUInt32LEChecked(source, pos) ^ key;
            pos += 4;
            key = NextKey(key);

            if (source.Length - pos < size)
                return (null, MalformedError($"RGSSAD v1 entry '{normalizedPath}' exceeds archive bounds."));

            uint entryKey = key;
            entries.Add(new RgssEntry(entries.Count, rawName, normalizedPath, pos, size, entryKey));
            pos += size;
        }

        if (entries.Count == 0)
            return (null, MalformedError("RGSSAD v1 archive contains no entries."));

        return (entries, null);
    }

    private static (List<RgssEntry>? Entries, DiagnosticMessage? Error) ParseV3(
        IBinarySource source,
        ResourceLimits limits,
        CancellationToken ct)
    {
        if (source.Length < 12)
            return (null, MalformedError("Truncated RGSSAD v3 header."));

        uint baseKey = unchecked(ReadUInt32LEChecked(source, 8) * 9u + 3u);
        var entries = new List<RgssEntry>();
        long pos = 12;
        long indexBytes = 0;
        long metadataBytes = 0;
        long metadataBudget = Math.Min(limits.MaxMetadataBytes, limits.MaxMemoryCacheBytes);
        bool terminated = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (source.Length - pos < 4)
                return (null, MalformedError("Truncated RGSSAD v3 directory entry."));

            uint offset = ReadUInt32LEChecked(source, pos) ^ baseKey;
            pos += 4;
            if (offset == 0)
            {
                terminated = true;
                break;
            }

            if (entries.Count >= limits.MaxEntryCount)
                return (null, LimitError($"RGSSAD entry count exceeds limit ({limits.MaxEntryCount})."));

            if (source.Length - pos < 12)
                return (null, MalformedError("Truncated RGSSAD v3 directory fields."));

            uint size = ReadUInt32LEChecked(source, pos) ^ baseKey;
            uint entryKey = ReadUInt32LEChecked(source, pos + 4) ^ baseKey;
            uint nameLen = ReadUInt32LEChecked(source, pos + 8) ^ baseKey;
            pos += 12;

            if (nameLen == 0 || nameLen > MaxEntryNameBytes)
                return (null, MalformedError($"Invalid RGSSAD v3 entry name length: {nameLen}."));

            if (!TryCharge(ref indexBytes, 16L + nameLen, limits.MaxIndexBytes))
                return (null, LimitError($"RGSSAD index size exceeds limit ({limits.MaxIndexBytes})."));
            if (!TryCharge(ref metadataBytes, nameLen, metadataBudget))
                return (null, LimitError($"RGSSAD metadata size exceeds limit ({metadataBudget})."));

            if (source.Length - pos < nameLen)
                return (null, MalformedError("Truncated RGSSAD v3 entry name."));

            string rawName = ReadAndDecryptV3Name(source, pos, (int)nameLen, baseKey);
            pos += nameLen;

            if (!TryNormalizeSafePath(rawName, out string normalizedPath))
                return (null, MalformedError($"Unsafe or invalid RGSSAD entry path '{rawName}'."));

            if (offset > source.Length || size > source.Length - offset)
                return (null, MalformedError($"RGSSAD v3 entry '{normalizedPath}' exceeds archive bounds."));

            entries.Add(new RgssEntry(entries.Count, rawName, normalizedPath, offset, size, entryKey));
        }

        if (!terminated)
            return (null, MalformedError("RGSSAD v3 directory is missing terminator."));

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Size > 0 && entry.Offset < pos)
                return (null, MalformedError($"RGSSAD v3 entry '{entry.NormalizedPath}' overlaps directory table."));
        }

        return (entries, null);
    }

    private static string ReadAndDecryptV1Name(IBinarySource source, long offset, int length, ref uint key)
    {
        byte[]? rented = length > 256 ? new byte[length] : null;
        Span<byte> buf = rented is not null ? rented.AsSpan() : stackalloc byte[length];
        ReadExactly(source, offset, buf);
        for (int i = 0; i < buf.Length; i++)
        {
            buf[i] ^= (byte)(key & 0xFFu);
            key = NextKey(key);
        }
        return StrictUtf8.GetString(buf);
    }

    private static string ReadAndDecryptV3Name(IBinarySource source, long offset, int length, uint baseKey)
    {
        byte[]? rented = length > 256 ? new byte[length] : null;
        Span<byte> buf = rented is not null ? rented.AsSpan() : stackalloc byte[length];
        ReadExactly(source, offset, buf);
        for (int i = 0; i < buf.Length; i++)
        {
            buf[i] ^= (byte)((baseKey >> ((i & 3) * 8)) & 0xFFu);
        }
        return StrictUtf8.GetString(buf);
    }

    private static uint ReadUInt32LEChecked(IBinarySource source, long offset)
    {
        Span<byte> buf = stackalloc byte[4];
        ReadExactly(source, offset, buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    private static void ReadExactly(IBinarySource source, long offset, Span<byte> destination)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = source.ReadAt(offset + read, destination[read..]);
            if (n <= 0) throw new EndOfStreamException("Unexpected end of RGSSAD archive.");
            read += n;
        }
    }

    private static bool TryCharge(ref long total, long delta, long limit)
    {
        if (delta < 0 || total > limit - delta)
            return false;
        total += delta;
        return true;
    }

    private static bool TryNormalizeSafePath(string rawPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Length > MaxEntryNameBytes)
            return false;

        foreach (char ch in rawPath)
        {
            if (char.IsControl(ch) || ch == ':')
                return false;
        }

        string replaced = rawPath.Replace('\\', '/');
        if (replaced.StartsWith('/') || replaced.EndsWith('/') || Path.IsPathRooted(replaced))
            return false;

        string[] segments = replaced.Split('/');
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
                return false;
        }

        normalized = replaced;
        return true;
    }

    private static uint NextKey(uint key) => unchecked(key * 7u + 3u);

    /// <summary>
    /// Computes the rolling key state at word index <paramref name="wordIndex"/> using binary exponentiation
    /// of the affine map <c>k -&gt; 7k + 3 (mod 2^32)</c> in O(log wordIndex) operations.
    /// </summary>
    private static uint KeyAtWord(uint entryKey, ulong wordIndex)
    {
        uint accA = 1u;
        uint accB = 0u;
        uint curA = 7u;
        uint curB = 3u;
        ulong n = wordIndex;

        while (n != 0)
        {
            if ((n & 1UL) != 0)
            {
                accB = unchecked(curA * accB + curB);
                accA = unchecked(curA * accA);
            }
            curB = unchecked(curA * curB + curB);
            curA = unchecked(curA * curA);
            n >>= 1;
        }

        return unchecked(accA * entryKey + accB);
    }

    private static void DecryptInPlace(Span<byte> buffer, long startByteOffset, uint entryKey)
    {
        if (buffer.IsEmpty) return;
        uint key = KeyAtWord(entryKey, (ulong)(startByteOffset >> 2));
        int lane = (int)(startByteOffset & 3);
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] ^= (byte)((key >> (lane * 8)) & 0xFFu);
            if (++lane == 4)
            {
                lane = 0;
                key = NextKey(key);
            }
        }
    }

    private static DiagnosticMessage MalformedError(string message) =>
        DiagnosticMessage.Error(DiagnosticCode.MalformedData, message);

    private static DiagnosticMessage LimitError(string message) =>
        DiagnosticMessage.Error(DiagnosticCode.ResourceLimitExceeded, message);

    private sealed record RgssEntry(
        long Id,
        string OriginalName,
        string NormalizedPath,
        long Offset,
        long Size,
        uint EntryKey);

    private sealed class RgssadSession(
        RgssadArchiveFormat format,
        string sourceName,
        IBinarySource source,
        List<RgssEntry> entries,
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
                    new ArchiveEntryId(item.Id),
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

            if (entryId.Value < 0 || entryId.Value >= entries.Count)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.IoError, $"Entry {entryId} not found.", sourceName));

            var item = entries[(int)entryId.Value];
            if (item.Size > context.Limits.MaxExtractionBytes)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"Entry '{item.NormalizedPath}' exceeds extraction limit ({context.Limits.MaxExtractionBytes}).",
                    item.NormalizedPath));

            var slice = source.Slice(item.Offset, item.Size);
            return ValueTask.FromResult(Result<IBinarySource>.Ok(
                new RgssXorBinarySource(slice, 0, item.EntryKey)));
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync()
            : ValueTask.CompletedTask;
    }

    private sealed class RgssXorBinarySource(IBinarySource inner, long logicalStart, uint entryKey) : IBinarySource
    {
        private int _disposed;

        public long Length => inner.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            if (offset > inner.Length) throw new ArgumentOutOfRangeException(nameof(offset));
            if (destination.IsEmpty || offset == inner.Length) return 0;

            int toRead = (int)Math.Min(destination.Length, inner.Length - offset);
            int read = inner.ReadAt(offset, destination[..toRead]);
            if (read > 0) DecryptInPlace(destination[..read], checked(logicalStart + offset), entryKey);
            return read;
        }

        public async ValueTask<int> ReadAtAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            if (offset > inner.Length) throw new ArgumentOutOfRangeException(nameof(offset));
            if (destination.IsEmpty || offset == inner.Length) return 0;

            int toRead = (int)Math.Min(destination.Length, inner.Length - offset);
            int read = await inner.ReadAtAsync(offset, destination[..toRead], cancellationToken).ConfigureAwait(false);
            if (read > 0) DecryptInPlace(destination.Span[..read], checked(logicalStart + offset), entryKey);
            return read;
        }

        public IBinarySource Slice(long offset, long length)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            if (offset > inner.Length || length > inner.Length - offset)
                throw new ArgumentOutOfRangeException(nameof(length));

            return new RgssXorBinarySource(inner.Slice(offset, length), checked(logicalStart + offset), entryKey);
        }

        public Stream OpenRead()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return new XorReadStream(Slice(0, inner.Length));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                inner.Dispose();
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? inner.DisposeAsync()
            : ValueTask.CompletedTask;
    }

    private sealed class XorReadStream(IBinarySource ownedSource) : Stream
    {
        private long _position;
        private int _disposed;

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => false;
        public override long Length => ownedSource.Length;

        public override long Position
        {
            get => _position;
            set
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                if (value > ownedSource.Length) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            int read = ownedSource.ReadAt(_position, buffer);
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            int read = await ownedSource.ReadAtAsync(_position, buffer, cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(ownedSource.Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = target;
            return target;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                ownedSource.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await ownedSource.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
