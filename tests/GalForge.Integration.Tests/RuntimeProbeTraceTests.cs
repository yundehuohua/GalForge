using System.Buffers.Binary;
using System.Text;
using GalForge.Application;

namespace GalForge.Integration.Tests;

public sealed class RuntimeProbeTraceTests
{
    [Fact]
    public void ProbeTraceParserReadsSingleRecordAndStackSnapshot()
    {
        const string path = @"C:\Games\sample\data.xp3";
        byte[] pathBytes = Encoding.Unicode.GetBytes(path);
        byte[] stackBytes = [0xAA, 0xBB, 0xCC, 0xDD];
        byte[] preview = [1, 2];
        var stream = new MemoryStream();
        Span<byte> fileHeader = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(fileHeader[..4], 0x31504647);
        BinaryPrimitives.WriteUInt32LittleEndian(fileHeader.Slice(4, 4), 1);
        stream.Write(fileHeader);

        Span<byte> header = stackalloc byte[84];
        BinaryPrimitives.WriteUInt32LittleEndian(header[..4], 0x45504647);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12, 4), 1234);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 5678);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(20, 4), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(24, 4), 128);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(28, 8), 999);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(36, 8), 0x1111222233334444);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(44, 8), 0x55);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(52, 8), 0x66);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(60, 8), 0x7FF000001000);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(68, 4), (uint)preview.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(72, 4), (uint)path.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(76, 4), (uint)stackBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(80, 4), 0);
        stream.Write(header);
        stream.Write(pathBytes);
        stream.Write(preview);
        stream.Write(stackBytes);

        IReadOnlyList<RuntimeProbeStackSnapshot> snapshots =
            RuntimeProbeSession.ParseTrace(stream.ToArray());
        RuntimeProbeStackSnapshot snapshot = Assert.Single(snapshots);
        Assert.Equal(path, snapshot.ArchivePath);
        Assert.Equal(0x7FF000001000ul, snapshot.StackAddress);
        Assert.Equal(0x1111222233334444ul, snapshot.CallerAddress);
        Assert.Equal(stackBytes, snapshot.Data);
    }
}
