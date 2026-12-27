using GalForge.Core.IO;

namespace GalForge.Infrastructure.IO;

/// <summary>
/// Thread-safe read-only binary source backed by an in-memory buffer.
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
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
/// RandomAccess-backed read-only file binary source with ref-counted slice leasing.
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
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess | FileOptions.Asynchronous);
        _baseOffset = 0;
        try { _length = RandomAccess.GetLength(_handle); }
        catch { _handle.Dispose(); throw; }
        _lease = new SharedLease(_handle);
    }

    /// <summary>Keep scratch data only until the last source, slice or stream is closed.</summary>
    public static FileBinarySource CreateTemporary(string? directory, Action<Stream> write)
    {
        var path = Path.Combine(directory ?? Path.GetTempPath(), Path.GetRandomFileName());
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.DeleteOnClose | FileOptions.RandomAccess | FileOptions.Asynchronous);
        try
        {
            write(file);
            file.Flush();
            return new FileBinarySource(new SharedLease(file.SafeFileHandle, file), 0, file.Length);
        }
        catch { file.Dispose(); throw; }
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
        _lease.Retain();
        try { return RandomAccess.Read(_handle, destination[..toRead], checked(_baseOffset + offset)); }
        finally { _lease.Release(); }
    }

    public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (offset >= _length || destination.Length == 0) return 0;

        int toRead = (int)Math.Min(_length - offset, destination.Length);
        _lease.Retain();
        try
        {
            return await RandomAccess.ReadAsync(_handle, destination[..toRead], checked(_baseOffset + offset), cancellationToken)
                .ConfigureAwait(false);
        }
        finally { _lease.Release(); }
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

        private readonly IDisposable _owner;
        public SharedLease(Microsoft.Win32.SafeHandles.SafeFileHandle handle, IDisposable? owner = null)
        {
            Handle = handle;
            _owner = owner ?? handle;
        }

        public void Retain()
        {
            int count;
            do
            {
                count = Volatile.Read(ref _refCount);
                ObjectDisposedException.ThrowIf(count == 0, this);
            } while (Interlocked.CompareExchange(ref _refCount, checked(count + 1), count) != count);
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                _owner.Dispose();
            }
        }
    }
}

public sealed class BinarySourceReadStream : Stream
{
    private IBinarySource? _lease;
    private IBinarySource Source => _lease ?? throw new ObjectDisposedException(nameof(BinarySourceReadStream));
    private long _position;

    public BinarySourceReadStream(IBinarySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _lease = source.Slice(0, source.Length);
    }

    public override bool CanRead => _lease is not null;
    public override bool CanSeek => _lease is not null;
    public override bool CanWrite => false;
    public override long Length => Source.Length;

    public override long Position
    {
        get { _ = Source; return _position; }
        set
        {
            _ = Source;
            if (value < 0 || value > Length) throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        int read = Source.ReadAt(_position, buffer.AsSpan(offset, count));
        _position = checked(_position + read);
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        int read = Source.ReadAt(_position, buffer);
        _position = checked(_position + read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await Source.ReadAtAsync(_position, buffer, cancellationToken).ConfigureAwait(false);
        _position = checked(_position + read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        _ = Source;
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(Source.Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0 || target > Length) throw new IOException("Seek outside the binary source.");
        _position = target;
        return _position;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Interlocked.Exchange(ref _lease, null)?.Dispose();
        base.Dispose(disposing);
    }

    public override void Flush() => _ = Source;
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
