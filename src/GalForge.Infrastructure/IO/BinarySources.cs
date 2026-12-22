using GalForge.Core.IO;

namespace GalForge.Infrastructure.IO;

/// <summary>
/// Thread-safe read-only binary source backed by an in-memory buffer.
/// Track A1 will harden and accompany this with RandomAccess FileBinarySource and leased SubBinarySource.
/// </summary>
public sealed class MemoryBinarySource : IBinarySource
{
    private readonly ReadOnlyMemory<byte> _data;
    private int _disposed;

    public long Length => _data.Length;

    public MemoryBinarySource(ReadOnlyMemory<byte> data)
    {
        _data = data;
    }

    public int ReadAt(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (offset >= _data.Length || destination.Length == 0) return 0;

        int available = (int)Math.Min(_data.Length - offset, destination.Length);
        _data.Span.Slice((int)offset, available).CopyTo(destination);
        return available;
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadAt(offset, destination.Span));
    }

    public IBinarySource Slice(long offset, long length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0 || length < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        long end = checked(offset + length);
        if (end > _data.Length) throw new ArgumentOutOfRangeException(nameof(length));
        return new MemoryBinarySource(_data.Slice((int)offset, (int)length));
    }

    public Stream OpenRead()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new BinarySourceReadStream(this);
    }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Baseline RandomAccess-backed read-only file binary source with ref-counted slice leasing.
/// Track A1 owns hardening and >4 GiB sparse verification.
/// </summary>
public sealed class FileBinarySource : IBinarySource
{
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;
    private readonly long _baseOffset;
    private readonly long _length;
    private readonly SharedLease _lease;
    private int _disposed;

    public long Length => _length;

    public FileBinarySource(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        _baseOffset = 0;
        _length = RandomAccess.GetLength(_handle);
        _lease = new SharedLease(_handle);
    }

    private FileBinarySource(SharedLease lease, long baseOffset, long length)
    {
        _lease = lease;
        _handle = lease.Handle;
        _baseOffset = baseOffset;
        _length = length;
    }

    public int ReadAt(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (offset >= _length || destination.Length == 0) return 0;

        int toRead = (int)Math.Min(_length - offset, destination.Length);
        return RandomAccess.Read(_handle, destination[..toRead], checked(_baseOffset + offset));
    }

    public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (offset >= _length || destination.Length == 0) return 0;

        int toRead = (int)Math.Min(_length - offset, destination.Length);
        return await RandomAccess.ReadAsync(_handle, destination[..toRead], checked(_baseOffset + offset), cancellationToken)
            .ConfigureAwait(false);
    }

    public IBinarySource Slice(long offset, long length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0 || length < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        long end = checked(offset + length);
        if (end > _length) throw new ArgumentOutOfRangeException(nameof(length));

        _lease.Retain();
        return new FileBinarySource(_lease, checked(_baseOffset + offset), length);
    }

    public Stream OpenRead()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new BinarySourceReadStream(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lease.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class SharedLease
    {
        private int _refCount = 1;
        public Microsoft.Win32.SafeHandles.SafeFileHandle Handle { get; }

        public SharedLease(Microsoft.Win32.SafeHandles.SafeFileHandle handle) => Handle = handle;

        public void Retain()
        {
            if (Interlocked.Increment(ref _refCount) <= 1)
            {
                Interlocked.Decrement(ref _refCount);
                throw new ObjectDisposedException(nameof(FileBinarySource));
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                Handle.Dispose();
            }
        }
    }
}

public sealed class BinarySourceReadStream : Stream
{
    private readonly IBinarySource _source;
    private long _position;

    public BinarySourceReadStream(IBinarySource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _source.Length;

    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        int read = _source.ReadAt(_position, buffer.AsSpan(offset, count));
        _position += read;
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        int read = _source.ReadAt(_position, buffer);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await _source.ReadAtAsync(_position, buffer, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_source.Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0) throw new IOException("Attempted to seek before the beginning of the stream.");
        _position = target;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
