using System.Buffers;

namespace GalForge.Engines.Classic;

/// <summary>
/// GLib2 G2 archive (e.g., RUNE's Purely *.g2 and nested *.stx).
/// The header, double-encrypted directory, and per-entry chunk ciphers are
/// keyless and implemented in <see cref="Glib2G2Crypto"/>.
/// </summary>
public sealed class Glib2G2ArchiveFormat()
    : ClassicArchive("archive.glib2.g2", "GLib2 G2", "GLib2", ".g2", ".stx")
{
    private const int HeaderSize = 0x5C;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < HeaderSize || source.Length < HeaderSize)
            return false;
        byte[] encrypted = source.ReadBytesAt(0, HeaderSize);
        byte[]? header = DecryptHeader(encrypted);
        if (header is null) return false;
        long indexOffset = U32(header, 0x54);
        long indexSize = U32(header, 0x58);
        return indexOffset >= HeaderSize &&
            indexSize >= 0x10 &&
            indexSize <= limits.MaxIndexBytes &&
            indexOffset <= source.Length - indexSize;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        byte[] header = DecryptHeader(Bytes(source, 0, HeaderSize, HeaderSize))
            ?? throw new InvalidDataException("Invalid GLib2 G2 header.");
        long indexOffset = U32(header, 0x54);
        long indexSize = U32(header, 0x58);
        Require(indexOffset >= HeaderSize &&
            indexSize >= 0x10 &&
            indexSize <= context.Limits.MaxIndexBytes &&
            indexOffset <= source.Length - indexSize, "Invalid GLib2 G2 header offsets.");

        byte[] index = Bytes(source, indexOffset, indexSize, context.Limits.MaxIndexBytes);
        byte[] scratch = new byte[index.Length];
        uint[] indexKeys =
        [
            U32(header, 0x44),
            U32(header, 0x34),
            U32(header, 0x24),
            U32(header, 0x14)
        ];
        foreach (uint key in indexKeys)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Glib2G2PermutationScheme scheme = Glib2G2Crypto.Create(key)
                ?? throw new FormatFailure(
                    DiagnosticCode.UnsupportedVariant,
                    "GLib2 G2 directory uses an unsupported cipher key.");
            scheme.Decrypt(index, scratch);
            (index, scratch) = (scratch, index);
        }

        Require(index.Length >= 0x10 && index.AsSpan(0, 4).SequenceEqual("CDBD"u8),
            "Invalid GLib2 G2 directory signature.");
        int count = Size(I32(index, 4), context.Limits.MaxEntryCount);
        Require(count > 0, "Empty GLib2 G2 directory.");
        long namesBase = 0x10L + count * 0x18L;
        long infoBase = 0x10L + I32(index, 8);
        Require(namesBase <= index.Length && infoBase >= namesBase && infoBase <= index.Length,
            "Invalid GLib2 G2 directory offsets.");

        var directoryNames = new string[count];
        long metadataBytes = 0;
        for (int itemIndex = 0; itemIndex < count; itemIndex++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int record = 0x10 + itemIndex * 0x18;
            Require(record + 0x18 <= index.Length);
            int nameDelta = I32(index, record);
            int parent = I32(index, record + 8);
            int attributes = I32(index, record + 0xC);
            long nameOffset = namesBase + nameDelta;
            Require(nameOffset >= namesBase && nameOffset < infoBase,
                "Invalid GLib2 G2 directory name offset.");
            string segment = ReadName(index, nameOffset, infoBase);
            metadataBytes = checked(metadataBytes + segment.Length * 2L);
            Size(metadataBytes, context.Limits.MaxMetadataBytes);
            Require(parent >= -1 && parent < itemIndex, "Invalid GLib2 G2 parent directory.");

            string combined = parent < 0 ? segment : CombinePath(directoryNames[parent], segment);
            string path = NormalizePath(combined);
            directoryNames[itemIndex] = path;
            bool isFile = attributes == 0x100;
            if (!isFile) continue;
            Require(path.Length > 0, "GLib2 G2 file entry has an empty path.");

            long infoOffset = infoBase + I32(index, record + 0x10);
            Require(infoOffset >= infoBase && infoOffset <= index.Length - 0x44,
                "Invalid GLib2 G2 file info offset.");
            long size = U32(index, (int)infoOffset + 8);
            uint offsetValue = U32(index, (int)infoOffset + 0xC);
            if (offsetValue == uint.MaxValue) continue;
            long offset = offsetValue;
            Bounds(offset, size, source.Length);

            var schemes = new Glib2G2PermutationScheme?[4];
            for (int keyIndex = 0; keyIndex < 4; keyIndex++)
                schemes[keyIndex] = Glib2G2Crypto.Create(
                    U32(index, (int)infoOffset + 0x10 + 0x10 * keyIndex));
            long entryOffset = offset;
            long entrySize = size;
            yield return new Item(
                path,
                entryOffset,
                entrySize,
                entrySize,
                OpenSource: _ => new Glib2G2EntrySource(
                    source.Slice(entryOffset, entrySize),
                    entrySize,
                    baseOffset: 0,
                    length: entrySize,
                    schemes));
        }
    }

    private static byte[]? DecryptHeader(byte[] encrypted)
    {
        if (encrypted.Length < HeaderSize) return null;
        Glib2G2PermutationScheme? scheme = Glib2G2Crypto.Create(Glib2G2Crypto.HeaderKey);
        if (scheme is null) return null;
        byte[] header = new byte[HeaderSize];
        scheme.Decrypt(encrypted.AsSpan(0, HeaderSize), header);
        if (!header.AsSpan(0, "GLibArchiveData2."u8.Length).SequenceEqual("GLibArchiveData2."u8) ||
            header[0x12] != 0)
            return null;
        if (header[0x11] is not ((byte)'0' or (byte)'1')) return null;
        return header;
    }

    private static string ReadName(byte[] index, long offset, long limit)
    {
        long available = limit - offset;
        Require(available > 0);
        int length = (int)Math.Min(available, 1024);
        ReadOnlySpan<byte> bytes = index.AsSpan((int)offset, length);
        int end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        return NameLenient(bytes);
    }

    private static string CombinePath(string parent, string child)
    {
        string cleanChild = child.Replace('\\', '/').Trim('/');
        if (parent.Length == 0) return cleanChild;
        return parent.TrimEnd('/') + "/" + cleanChild;
    }

    private static string NormalizePath(string value)
    {
        string path = value.Replace('\\', '/').Trim('/');
        if (path.Length == 0) return string.Empty;
        Require(path.Length <= 1024, "GLib2 G2 path is too long.");
        foreach (string segment in path.Split('/'))
        {
            Require(segment.Length > 0 && segment is not "." and not ".." && !segment.Contains(':'),
                "Invalid GLib2 G2 path segment.");
            foreach (char character in segment)
                Require(character >= 0x20 && character != 0x7F, "Invalid GLib2 G2 path character.");
        }
        return path;
    }

    private sealed class Glib2G2EntrySource(
        IBinarySource raw,
        long totalLength,
        long baseOffset,
        long length,
        Glib2G2PermutationScheme?[] schemes) : IBinarySource
    {
        private int _disposed;

        public long Length { get; } = length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (destination.Length == 0 || offset >= Length) return 0;
            int toRead = (int)Math.Min(destination.Length, Length - offset);
            int copied = 0;
            while (copied < toRead)
            {
                long absolute = baseOffset + offset + copied;
                long chunkStart = absolute - absolute % Glib2G2Crypto.EntryChunkSize;
                int chunkLength = (int)Math.Min(Glib2G2Crypto.EntryChunkSize, totalLength - chunkStart);
                int inChunk = (int)(absolute - chunkStart);
                int take = Math.Min(chunkLength - inChunk, toRead - copied);
                byte[] input = ArrayPool<byte>.Shared.Rent(chunkLength);
                byte[]? output = null;
                try
                {
                    ReadExactly(raw, chunkStart, input.AsSpan(0, chunkLength));
                    Glib2G2PermutationScheme? scheme = schemes[(int)((chunkStart /
                        Glib2G2Crypto.EntryChunkSize) & 3)];
                    ReadOnlySpan<byte> plain;
                    if (scheme is null)
                    {
                        plain = input.AsSpan(0, chunkLength);
                    }
                    else
                    {
                        output = ArrayPool<byte>.Shared.Rent(chunkLength);
                        scheme.Decrypt(input.AsSpan(0, chunkLength), output.AsSpan(0, chunkLength));
                        plain = output.AsSpan(0, chunkLength);
                    }
                    plain.Slice(inChunk, take).CopyTo(destination.Slice(copied, take));
                    copied += take;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(input);
                    if (output is not null) ArrayPool<byte>.Shared.Return(output);
                }
            }
            return copied;
        }

        public async ValueTask<int> ReadAtAsync(
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (destination.Length == 0 || offset >= Length) return 0;
            int toRead = (int)Math.Min(destination.Length, Length - offset);
            int copied = 0;
            while (copied < toRead)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long absolute = baseOffset + offset + copied;
                long chunkStart = absolute - absolute % Glib2G2Crypto.EntryChunkSize;
                int chunkLength = (int)Math.Min(Glib2G2Crypto.EntryChunkSize, totalLength - chunkStart);
                int inChunk = (int)(absolute - chunkStart);
                int take = Math.Min(chunkLength - inChunk, toRead - copied);
                byte[] input = ArrayPool<byte>.Shared.Rent(chunkLength);
                byte[]? output = null;
                try
                {
                    await ReadExactlyAsync(raw, chunkStart, input.AsMemory(0, chunkLength), cancellationToken)
                        .ConfigureAwait(false);
                    Glib2G2PermutationScheme? scheme = schemes[(int)((chunkStart /
                        Glib2G2Crypto.EntryChunkSize) & 3)];
                    ReadOnlySpan<byte> plain;
                    if (scheme is null)
                    {
                        plain = input.AsSpan(0, chunkLength);
                    }
                    else
                    {
                        output = ArrayPool<byte>.Shared.Rent(chunkLength);
                        scheme.Decrypt(input.AsSpan(0, chunkLength), output.AsSpan(0, chunkLength));
                        plain = output.AsSpan(0, chunkLength);
                    }
                    plain.Slice(inChunk, take).CopyTo(destination.Span.Slice(copied, take));
                    copied += take;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(input);
                    if (output is not null) ArrayPool<byte>.Shared.Return(output);
                }
            }
            return copied;
        }

        public IBinarySource Slice(long offset, long length)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (offset < 0 || length < 0 || offset > Length - length)
                throw new ArgumentOutOfRangeException(nameof(offset));
            IBinarySource fullLease = raw.Slice(0, totalLength);
            return new Glib2G2EntrySource(
                fullLease,
                totalLength,
                checked(baseOffset + offset),
                length,
                schemes);
        }

        public Stream OpenRead() => new BinarySourceReadStream(this);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) raw.Dispose();
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? raw.DisposeAsync()
            : ValueTask.CompletedTask;

        private static void ReadExactly(IBinarySource source, long offset, Span<byte> destination)
        {
            int done = 0;
            while (done < destination.Length)
            {
                int read = source.ReadAt(offset + done, destination[done..]);
                if (read == 0) throw new EndOfStreamException();
                done += read;
            }
        }

        private static async ValueTask ReadExactlyAsync(
            IBinarySource source,
            long offset,
            Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            int done = 0;
            while (done < destination.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await source.ReadAtAsync(offset + done, destination[done..], cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                done += read;
            }
        }
    }
}
