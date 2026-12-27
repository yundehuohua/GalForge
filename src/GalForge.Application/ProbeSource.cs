using System.Buffers;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.Application;

/// <summary>Shares one borrowed source's prefix for a synchronous probe pass only.</summary>
internal sealed class ProbeSource : IBinarySource
{
    private readonly IBinarySource _source;
    private readonly int _capacity;
    private byte[]? _prefix;
    private int _valid;
    private bool _disposed;
    private readonly object _gate = new();

    private ProbeSource(IBinarySource source, ResourceLimits limits)
    {
        _source = source;
        _capacity = (int)Math.Min(4096, limits.MaxProbeBytes);
    }

    public static ProbeSource? Wrap(IBinarySource source, ResourceLimits limits) =>
        source is ProbeSource or MemoryBinarySource || limits.MaxProbeBytes <= 0
            ? null : new ProbeSource(source, limits);

    public long Length => _source.Length;

    public int ReadAt(long offset, Span<byte> destination)
    {
        if (offset < 0 || destination.IsEmpty) return _source.ReadAt(offset, destination);
        long length = Length;
        if (offset >= length) return 0;
        // Clamp to the real EOF, never to a short read from the underlying source.
        int wanted = (int)Math.Min(destination.Length, length - offset);
        if (offset < _capacity && wanted <= _capacity - offset)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_prefix is null)
                {
                    _prefix = ArrayPool<byte>.Shared.Rent(_capacity);
                    try
                    {
                        _valid = _source.ReadAt(0, _prefix.AsSpan(0, (int)Math.Min(_capacity, length)));
                    }
                    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
                    {
                        // A larger speculative read may fail where a small signature read succeeds.
                        _valid = 0;
                    }
                }
                if (offset + wanted <= _valid)
                {
                    _prefix.AsSpan((int)offset, wanted).CopyTo(destination);
                    return wanted;
                }
            }
        }
        return _source.ReadAt(offset, destination);
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        => _source.ReadAtAsync(offset, destination, cancellationToken);

    public IBinarySource Slice(long offset, long length) => _source.Slice(offset, length);
    public Stream OpenRead() => _source.OpenRead();

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_prefix is not null) ArrayPool<byte>.Shared.Return(_prefix);
            _prefix = null;
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
