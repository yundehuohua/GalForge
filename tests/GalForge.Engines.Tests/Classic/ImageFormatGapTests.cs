using System.Buffers.Binary;
using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public sealed class ImageFormatGapTests
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint value = index;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[index] = value;
        }
        return table;
    }

    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in bytes)
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static byte[] Chunk(string tag, ReadOnlySpan<byte> body)
    {
        byte[] result = new byte[12 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, body.Length);
        Encoding.ASCII.GetBytes(tag).CopyTo(result, 4);
        body.CopyTo(result.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(
            result.AsSpan(8 + body.Length),
            Crc(result.AsSpan(4, 4 + body.Length)));
        return result;
    }

    private static byte[] OnePixelPng(byte r, byte g, byte b, byte a = 255)
    {
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, 1);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), 1);
        header[8] = 8;
        header[9] = 6;
        byte[] packed;
        using (var memory = new MemoryStream())
        {
            using (var zlib = new ZLibStream(memory, CompressionLevel.Fastest, true))
                zlib.Write([0, r, g, b, a]);
            packed = memory.ToArray();
        }
        return [137, 80, 78, 71, 13, 10, 26, 10, .. Chunk("IHDR", header),
            .. Chunk("IDAT", packed), .. Chunk("IEND", [])];
    }

    private static byte[] Ico(params (byte Width, byte Height, byte Bits, byte[] Data)[] frames)
    {
        int headerSize = 6 + frames.Length * 16;
        using var result = new MemoryStream();
        result.Write([0, 0, 1, 0]);
        result.Write(BitConverter.GetBytes((ushort)frames.Length));
        int offset = headerSize;
        foreach (var frame in frames)
        {
            result.Write([frame.Width, frame.Height, 0, 0]);
            result.Write(BitConverter.GetBytes((ushort)1));
            result.Write(BitConverter.GetBytes((ushort)frame.Bits));
            result.Write(BitConverter.GetBytes((uint)frame.Data.Length));
            result.Write(BitConverter.GetBytes((uint)offset));
            offset += frame.Data.Length;
        }
        foreach (var frame in frames)
            result.Write(frame.Data);
        return result.ToArray();
    }

    private static byte[] Dib32(int width, int height, params byte[] bgra)
    {
        using var result = new MemoryStream();
        result.Write(I(40));
        result.Write(I(width));
        result.Write(I(height * 2));
        result.Write(BitConverter.GetBytes((ushort)1));
        result.Write(BitConverter.GetBytes((ushort)32));
        result.Write(I(0));
        result.Write(new byte[20]);
        result.Write(bgra);
        int andStride = ((width + 31) / 32) * 4;
        result.Write(new byte[andStride * height]);
        return result.ToArray();
    }

    private static byte[] Dib8(int width, int height, byte[] paletteBgr, params byte[] indices)
    {
        using var result = new MemoryStream();
        result.Write(I(40));
        result.Write(I(width));
        result.Write(I(height * 2));
        result.Write(BitConverter.GetBytes((ushort)1));
        result.Write(BitConverter.GetBytes((ushort)8));
        result.Write(I(0));
        result.Write(new byte[12]);
        result.Write(I(paletteBgr.Length / 3));
        result.Write(new byte[4]);
        for (int index = 0; index < paletteBgr.Length; index += 3)
        {
            result.Write([paletteBgr[index], paletteBgr[index + 1], paletteBgr[index + 2], 0]);
        }
        int xorStride = ((width + 3) / 4) * 4;
        for (int y = 0; y < height; y++)
        {
            result.Write(indices.AsSpan(y * width, width));
            result.Write(new byte[xorStride - width]);
        }
        int andStride = ((width + 31) / 32) * 4;
        result.Write(new byte[andStride * height]);
        return result.ToArray();
    }

    private static byte[] Dib16BitFields()
    {
        using var result = new MemoryStream();
        result.Write(I(40));
        result.Write(I(1));
        result.Write(I(2));
        result.Write(BitConverter.GetBytes((ushort)1));
        result.Write(BitConverter.GetBytes((ushort)16));
        result.Write(I(3));
        result.Write(new byte[20]);
        result.Write(I(0xF800));
        result.Write(I(0x07E0));
        result.Write(I(0x001F));
        result.Write([0x00, 0xF8, 0, 0]);
        result.Write(new byte[4]);
        return result.ToArray();
    }

    private static async Task<DecodedImageSet> Decode(
        IImageDecoder decoder,
        string name,
        byte[] data,
        OperationContext? context = null)
    {
        using var source = new MemoryBinarySource(data);
        Assert.True(decoder.Probe(name, source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync(name, source, context ?? Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    [Fact]
    public async Task IcoPrefersLargestDibFrameAndKeepsAlpha()
    {
        byte[] png = OnePixelPng(1, 2, 3);
        byte[] dib = Dib32(2, 1, 30, 20, 10, 255, 60, 50, 40, 128);
        byte[] file = Ico((1, 1, 32, png), (2, 1, 32, dib));

        using var set = await Decode(new IcoImageDecoder(), "game.ico", file);
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal<byte[]>([10, 20, 30, 255, 40, 50, 60, 128], image.Pixels);
        Assert.Equal("2", image.Metadata["ico.frames"]);
    }

    [Fact]
    public async Task IcoSupportsEmbeddedPngAndPaletteDib()
    {
        byte[] png = OnePixelPng(7, 8, 9, 200);
        using (var set = await Decode(new IcoImageDecoder(), "one.ico", Ico((1, 1, 32, png))))
        {
            var image = Assert.Single(set.Images);
            Assert.Equal<byte[]>([7, 8, 9, 200], image.Pixels);
        }

        byte[] palette = [30, 20, 10, 60, 50, 40];
        byte[] dib = Dib8(2, 1, palette, 0, 1);
        using var indexed = await Decode(
            new IcoImageDecoder(),
            "indexed.ico",
            Ico((2, 1, 8, dib)));
        Assert.Equal<byte[]>([10, 20, 30, 255, 40, 50, 60, 255],
            Assert.Single(indexed.Images).Pixels);

        using var sixteen = await Decode(
            new IcoImageDecoder(),
            "sixteen.ico",
            Ico((1, 1, 16, Dib16BitFields())));
        Assert.Equal<byte[]>([255, 0, 0, 255], Assert.Single(sixteen.Images).Pixels);
    }

    [Fact]
    public async Task IcoRejectsTruncatedDirectoryAndPayload()
    {
        byte[] valid = Ico((1, 1, 32, OnePixelPng(1, 2, 3)));
        foreach (byte[] truncated in new[] { valid[..^1], valid[..12] })
        {
            using var source = new MemoryBinarySource(truncated);
            Assert.False(new IcoImageDecoder().Probe("bad.ico", source, Default.Limits).IsMatch);
            Assert.False((await new IcoImageDecoder().DecodeAsync("bad.ico", source, Default)).IsSuccess);
        }
    }

    [Fact]
    public async Task DpngStitchesPngTilesIntoCanvas()
    {
        byte[] left = OnePixelPng(255, 0, 0);
        byte[] right = OnePixelPng(0, 255, 0);
        using var file = new MemoryStream();
        file.Write("DPNG"u8);
        file.Write(I(1));
        file.Write(I(2));
        file.Write(I(2));
        file.Write(I(1));
        WriteTile(file, 0, 0, left);
        WriteTile(file, 1, 0, right, flags: 1);

        using var set = await Decode(new DpngImageDecoder(), "bg.png", file.ToArray());
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal<byte[]>([255, 0, 0, 255, 0, 255, 0, 255], image.Pixels);
        Assert.Equal("2", image.Metadata["dpng.tiles"]);
    }

    private static void WriteTile(Stream stream, int x, int y, byte[] png, uint flags = 0)
    {
        stream.Write(I(x));
        stream.Write(I(y));
        stream.Write(I(1));
        stream.Write(I(1));
        stream.Write(I(png.Length));
        stream.Write(I(checked((int)flags)));
        stream.Write(I(0));
        stream.Write(png);
    }

    [Fact]
    public async Task DpngRejectsTileOutsideCanvasAndUnsupportedFlags()
    {
        byte[] png = OnePixelPng(1, 2, 3);

        using var outside = new MemoryStream();
        outside.Write("DPNG"u8);
        outside.Write(I(1));
        outside.Write(I(1));
        outside.Write(I(1));
        outside.Write(I(1));
        WriteTile(outside, 1, 0, png);
        using var outsideSource = new MemoryBinarySource(outside.ToArray());
        Assert.False((await new DpngImageDecoder().DecodeAsync("bad.png", outsideSource, Default)).IsSuccess);

        byte[] flagged = outside.ToArray();
        I(2).CopyTo(flagged, 12);
        I(2).CopyTo(flagged, 20 + 20);
        using var flaggedSource = new MemoryBinarySource(flagged);
        var result = await new DpngImageDecoder().DecodeAsync("bad.png", flaggedSource, Default);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, result.Error!.Code);
    }

    [Fact]
    public async Task TlgAcceptsSingleByteXorObfuscation()
    {
        byte[] raw = [.. "TLG5.0\0raw\x1a"u8, 4, .. I(2), .. I(1), .. I(1), .. I(29),
            1, .. I(2), 10, 1, 0, .. I(3), 0, 20, 2, 1, .. I(2), 30, 3, 1, .. I(2), 128, 255];
        byte[] pixels = [50, 20, 30, 128, 55, 22, 33, 127];
        byte[] encoded = raw.Select(value => (byte)(value ^ 0x57)).ToArray();

        using var set = await Decode(new TlgImageDecoder(), "image.tlg", encoded);
        Assert.Equal(pixels, Assert.Single(set.Images).Pixels);

        encoded[0] ^= 1;
        using var source = new MemoryBinarySource(encoded);
        Assert.False(new TlgImageDecoder().Probe("image.tlg", source, Default.Limits).IsMatch);
    }
}
