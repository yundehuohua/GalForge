namespace GalForge.Core.IO;

/// <summary>
/// Bounded, position-independent, concurrent random-access binary source.
/// Implementations must allow independent concurrent reads without shared mutable cursor state.
/// Slices retain a lease on the underlying resource so disposing a child slice never invalidates siblings.
/// </summary>
public interface IBinarySource : IDisposable, IAsyncDisposable
{
    long Length { get; }

    int ReadAt(long offset, Span<byte> destination);

    ValueTask<int> ReadAtAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken = default);

    IBinarySource Slice(long offset, long length);

    Stream OpenRead();
}
