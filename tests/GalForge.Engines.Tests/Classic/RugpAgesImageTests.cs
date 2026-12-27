using System.Buffers.Binary;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class RugpAgesImageTests
{
    [Fact]
    public void ParsesKind2Cr6TiHeader()
    {
        byte[] header = BuildHeader(kind: 2, depth: 3, payload: 4096);
        Assert.True(RugpAgesImageDecoder.TryParseHeader(header, ResourceLimits.Default, out var parsed));
        Assert.Equal(2, parsed.Kind);
        Assert.Equal(42, parsed.HeaderBytes);
        Assert.Equal(4096, parsed.PayloadLength);
        Assert.Equal(128, parsed.Width);
        Assert.Equal(96, parsed.Height);

        Assert.True(RugpRioArchiveFormat.TryParseRawAgesImageHeader(
            header, ResourceLimits.Default, out var className, out var headerBytes,
            out var payloadLength, out var width, out var height));
        Assert.Equal("Cr6Ti", className);
        Assert.Equal(42, headerBytes);
        Assert.Equal(4096, payloadLength);
        Assert.Equal(128, width);
        Assert.Equal(96, height);
    }

    [Fact]
    public void ParsesKind3Crip008Header()
    {
        byte[] header = BuildHeader(kind: 3, depth: 3, payload: 2048);
        Assert.True(RugpAgesImageDecoder.TryParseHeader(header, ResourceLimits.Default, out var parsed));
        Assert.Equal(3, parsed.Kind);
        Assert.Equal(35, parsed.HeaderBytes);
        Assert.Equal(2048, parsed.PayloadLength);
    }

    [Fact]
    public void RejectsInvalidHeaders()
    {
        byte[] badMagic = BuildHeader(kind: 2, depth: 3, payload: 4096);
        badMagic[0] = 0x44;
        Assert.False(RugpAgesImageDecoder.TryParseHeader(badMagic, ResourceLimits.Default, out _));

        byte[] badDepth = BuildHeader(kind: 2, depth: 5, payload: 4096);
        Assert.False(RugpAgesImageDecoder.TryParseHeader(badDepth, ResourceLimits.Default, out _));

        byte[] dirtyPadding = BuildHeader(kind: 2, depth: 3, payload: 4096);
        dirtyPadding[34] = 1;
        Assert.False(RugpAgesImageDecoder.TryParseHeader(dirtyPadding, ResourceLimits.Default, out _));
    }

    [Fact]
    public void DecoderMatchesSerializedRecord()
    {
        byte[] header = BuildHeader(kind: 2, depth: 3, payload: 64);
        byte[] record = new byte[42 + 64];
        header.CopyTo(record, 0);
        using var src = new MemoryBinarySource(record);
        var decoder = new RugpAgesImageDecoder();
        Assert.True(decoder.Probe("Cr6Ti_00000.rip", src, ResourceLimits.Default).IsMatch);
        using var random = new MemoryBinarySource(new byte[64]);
        Assert.False(decoder.Probe("random.bin", random, ResourceLimits.Default).IsMatch);
    }

    private static byte[] BuildHeader(int kind, int depth, int payload)
    {
        byte[] header = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x45);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 128);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 96);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), 128);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), 96);
        header[16] = (byte)kind;
        header[17] = (byte)depth;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(18), 0x81);
        header[21] = 5;
        header[22] = 5;
        header[23] = 5;
        if (kind == 2)
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(30), payload);
        else
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(27), payload);
        return header;
    }
}
