namespace GalForge.Engines.Classic;

/// <summary>
/// Read-only view of an underlying source where the first bytes can be replaced by a decrypted buffer.
/// Used by PSB/E-mote documents whose metadata region is encrypted but whose resource data is not.
/// </summary>
internal sealed class PrefixOverlayBinarySource(
    IBinarySource inner,
    ReadOnlyMemory<byte> prefix,
    long baseOffset = 0,
    long? length = null) : IBinarySource
{
    private readonly IBinarySource _inner = inner;
    private readonly ReadOnlyMemory<byte> _prefix = prefix;
    private readonly long _baseOffset = baseOffset;
    private readonly long _length = length ?? inner.Length - baseOffset;

    public long Length => _length;

    public int ReadAt(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= _length || destination.Length == 0) return 0;
        int want = (int)Math.Min(destination.Length, _length - offset);
        long absolute = _baseOffset + offset;
        int done = 0;
        if (absolute < _prefix.Length)
        {
            int fromPrefix = (int)Math.Min(want, _prefix.Length - absolute);
            _prefix.Span.Slice((int)absolute, fromPrefix).CopyTo(destination);
            done = fromPrefix;
        }
        if (done < want)
        {
            int read = _inner.ReadAt(absolute + done, destination[done..want]);
            done += read;
        }
        return done;
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadAt(offset, destination.Span));
    }

    public IBinarySource Slice(long offset, long sliceLength)
    {
        Require(offset >= 0 && sliceLength >= 0 && offset + sliceLength <= _length,
            "Overlay source slice is out of range.");
        return new PrefixOverlayBinarySource(_inner, _prefix, _baseOffset + offset, sliceLength);
    }

    public Stream OpenRead()
    {
        long length = _length;
        Require(length <= Array.MaxLength, "Overlay source is too large to materialize.");
        var data = new byte[length];
        int read = ReadAt(0, data);
        Require(read == length, "Overlay source read was incomplete.");
        return new MemoryStream(data, writable: false);
    }

    public void Dispose() { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
