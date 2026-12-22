using System.Runtime.InteropServices;
using GalForge.Core.IO;
using GalForge.Infrastructure.IO;
using Microsoft.Win32.SafeHandles;

namespace GalForge.Core.Tests.IO;

public class BinarySourceTests
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputLength,
        IntPtr output, uint outputLength, out uint returned, IntPtr overlapped);

    [Fact]
    public void SparseFilePreservesHighOffsetBits()
    {
        const long position = 0x1_0000_0042;
        string path = Path.GetTempFileName();
        try
        {
            using (var file = File.OpenWrite(path))
            {
                if (OperatingSystem.IsWindows() &&
                    !DeviceIoControl(file.SafeFileHandle, 0x900C4, 0, 0, 0, 0, out _, 0)) return;
                file.SetLength(position + 3);
                file.Position = position;
                file.Write([9, 7, 5]);
            }
            using var source = new FileBinarySource(path);
            Assert.Equal(0, source.ReadUInt8(66));
            Assert.Equal(new byte[] { 9, 7, 5 }, source.ReadBytesAt(position, 3));
            using var slice = source.Slice(position - 2, 5);
            Assert.Equal(7, slice.ReadUInt8(3));
            using var stream = source.OpenRead();
            Assert.Equal(position, stream.Seek(-3, SeekOrigin.End));
            Assert.Equal(9, stream.ReadByte());
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeasesConcurrencyAndBounds(bool file)
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] data = Enumerable.Range(0, 8192).Select(i => (byte)(i * 13)).ToArray();
            File.WriteAllBytes(path, data);
            using IBinarySource root = file ? new FileBinarySource(path) : new MemoryBinarySource(data);
            using var first = root.Slice(1, 10);
            using var second = root.Slice(2, 8000);
            using var nested = first.Slice(1, 5);
            first.Dispose();
            Assert.Equal(26, second.ReadUInt8(0));
            Assert.Equal(26, root.ReadUInt8(2));
            root.Dispose();
            Assert.Throws<ObjectDisposedException>(() => root.ReadAt(0, new byte[1]));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await root.ReadAtAsync(0, new byte[1]));
            Assert.Throws<ObjectDisposedException>(() => root.Slice(0, 0));
            Assert.Throws<ObjectDisposedException>(() => root.OpenRead());
            await Parallel.ForAsync(0, 512, async (i, token) =>
            {
                int address = i * 15;
                byte[] actual = new byte[11];
                Assert.Equal(11, await second.ReadAtAsync(address, actual, token));
                Assert.Equal(data[(address + 2)..(address + 13)], actual);
                Assert.Equal(data[address + 3], second.ReadUInt8(address + 1));
            });
            Assert.Equal(1, nested.ReadAt(4, new byte[2]));
            Assert.Equal(0, await nested.ReadAtAsync(5, new byte[2]));
            Assert.Throws<ArgumentOutOfRangeException>(() => nested.ReadAt(-1, new byte[1]));
            Assert.Throws<EndOfStreamException>(() => nested.ReadBytesAt(4, 2));
            Assert.Throws<OverflowException>(() => nested.Slice(long.MaxValue, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => nested.Slice(4, 2));
            using var a = nested.OpenRead();
            using var b = nested.OpenRead();
            nested.Dispose();
            second.Dispose();
            Assert.Equal(26, a.ReadByte());
            Assert.Equal(0, b.Position);
            Assert.Equal(4, await a.ReadAsync(new byte[10]));
            Assert.Equal(5, a.Position);
            Assert.Throws<OverflowException>(() => a.Seek(long.MaxValue, SeekOrigin.Current));
            Assert.Throws<IOException>(() => b.Seek(-1, SeekOrigin.Current));
            Assert.Throws<IOException>(() => b.Seek(1, SeekOrigin.End));
            Assert.Throws<ArgumentOutOfRangeException>(() => b.Seek(0, (SeekOrigin)9));
            a.Dispose();
            Assert.Throws<ObjectDisposedException>(() => a.ReadByte());
            Assert.Equal(26, b.ReadByte());
            b.Dispose();
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { File.Delete(path); }
    }

    private sealed class OneByteSource(IBinarySource inner) : IBinarySource
    {
        public long Length => inner.Length;
        public int ReadAt(long offset, Span<byte> buffer) => inner.ReadAt(offset, buffer[..Math.Min(1, buffer.Length)]);
        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> buffer, CancellationToken token = default) =>
            inner.ReadAtAsync(offset, buffer[..Math.Min(1, buffer.Length)], token);
        public IBinarySource Slice(long offset, long length) => new OneByteSource(inner.Slice(offset, length));
        public Stream OpenRead() => new BinarySourceReadStream(this);
        public void Dispose() => inner.Dispose();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task ShortReadsOnlyAdvanceByBytesReturned()
    {
        using var input = new OneByteSource(new MemoryBinarySource(new byte[] { 42, 31, 20, 9 }));
        using var stream = input.OpenRead();
        byte[] bytes = new byte[4];
        Assert.Equal(1, stream.Read(bytes, 0, 4));
        Assert.Equal(1, stream.Position);
        Assert.Equal(1, await stream.ReadAsync(bytes.AsMemory(1, 3)));
        Assert.Equal(2, stream.Position);
        await stream.ReadExactlyAsync(bytes.AsMemory(2));
        Assert.Equal(new byte[] { 42, 31, 20, 9 }, bytes);
        Assert.Equal(-1, stream.ReadByte());
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Position = 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(bytes, 1, 4));
        Assert.Equal(4, stream.Position);
    }
}
