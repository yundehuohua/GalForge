namespace GalForge.Engines.Classic;

// A short read at a disk boundary is intentional. ReadExactlyAt and Stream callers
// can continue on the next disk without materializing an entire joined archive.
internal sealed class ZipParts : IBinarySource
{
    private readonly IBinarySource[] _parts;
    private readonly long[] _starts;
    private int _disposed;
    public int Count => _parts.Length;
    public bool IsSpanned { get; }
    public long Length { get; }

    public ZipParts(IBinarySource[] parts, bool spanned)
    {
        _parts = parts;
        IsSpanned = spanned;
        _starts = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            _starts[i] = Length;
            Require(parts[i].Length > 0);
            Length = checked(Length + parts[i].Length);
        }
    }

    public long Absolute(long disk, long relative)
    {
        Require(disk >= 0 && disk < Count && relative >= 0 && relative < _parts[disk].Length,
            "Invalid ZIP disk or disk-relative offset.");
        return _starts[disk] + relative;
    }

    private int Locate(long offset)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length) return -1;
        int i = Array.BinarySearch(_starts, offset);
        return i >= 0 ? i : ~i - 1;
    }

    public int ReadAt(long offset, Span<byte> destination)
    {
        int i = Locate(offset);
        return i < 0 ? 0 : _parts[i].ReadAt(offset - _starts[i], destination);
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int i = Locate(offset);
        return i < 0 ? ValueTask.FromResult(0) : _parts[i].ReadAtAsync(offset - _starts[i], destination, cancellationToken);
    }

    public IBinarySource Slice(long offset, long length)
    {
        int i = Locate(offset);
        Bounds(offset, length, Length);
        if (length == 0) return new MemoryBinarySource(Array.Empty<byte>());
        if (length <= _parts[i].Length - (offset - _starts[i])) return _parts[i].Slice(offset - _starts[i], length);
        var slices = new List<IBinarySource>();
        try
        {
            while (length > 0)
            {
                long within = offset - _starts[i];
                long take = Math.Min(length, _parts[i].Length - within);
                slices.Add(_parts[i].Slice(within, take));
                length -= take;
                offset += take;
                i++;
            }
            return new ZipParts(slices.ToArray(), false);
        }
        catch
        {
            foreach (var part in slices) part.Dispose();
            throw;
        }
    }

    public Stream OpenRead() => new BinarySourceReadStream(this);
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var part in _parts) part.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
