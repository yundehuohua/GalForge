using System.Buffers.Binary;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class MngImageDecoderTests
{
    private readonly MngImageDecoder _decoder = new();
    private static readonly byte[] MngSig = [0x8A, 0x4D, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static byte[] Chunk(string type, ReadOnlySpan<byte> payload)
    {
        var chunk = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0, 4), (uint)payload.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        payload.CopyTo(chunk.AsSpan(8));
        uint crc = Wave2.Crc32(chunk.AsSpan(4, 4 + payload.Length));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + payload.Length, 4), crc);
        return chunk;
    }

    private static byte[] Mhdr(int width, int height)
    {
        var p = new byte[28];
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4, 4), (uint)height);
        return Chunk("MHDR", p);
    }

    private static byte[] Defi(ushort id, int x, int y)
    {
        var p = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(0, 2), id);
        BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(4, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(8, 4), y);
        return Chunk("DEFI", p);
    }

    private static byte[] Offs(int x, int y, byte unit = 0)
    {
        var p = new byte[9];
        BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(0, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(4, 4), y);
        p[8] = unit;
        return Chunk("oFFs", p);
    }

    private static byte[] TextChunk(string key, byte[] value)
    {
        byte[] keyBytes = Encoding.Latin1.GetBytes(key);
        var p = new byte[keyBytes.Length + 1 + value.Length];
        keyBytes.CopyTo(p, 0);
        value.CopyTo(p, keyBytes.Length + 1);
        return Chunk("tEXt", p);
    }

    private static byte[] EncodePngChunks(int width, int height, SKColor color, params byte[][] extraChunksBeforeIdat)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        byte[] png = data.ToArray();

        // Strip 8-byte PNG signature and optionally insert extra chunks immediately after IHDR.
        int ihdrLen = checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(8, 4)));
        int afterIhdr = 8 + 12 + ihdrLen;
        using var ms = new MemoryStream();
        ms.Write(png, 8, afterIhdr - 8);
        foreach (byte[] chunk in extraChunksBeforeIdat)
            ms.Write(chunk);
        ms.Write(png, afterIhdr, png.Length - afterIhdr);
        return ms.ToArray();
    }

    private static byte[] BuildMng(int canvasW, int canvasH, params byte[][] items)
    {
        using var ms = new MemoryStream();
        ms.Write(MngSig);
        ms.Write(Mhdr(canvasW, canvasH));
        foreach (byte[] item in items)
            ms.Write(item);
        ms.Write(Chunk("MEND", []));
        return ms.ToArray();
    }

    [Fact]
    public async Task DecodesSingleFrameMngWithCanvasAndOffsets()
    {
        byte[] mng = BuildMng(
            100, 80,
            Defi(0, 12, 34),
            EncodePngChunks(4, 3, new SKColor(200, 50, 25, 180)));

        using var src = new MemoryBinarySource(mng);
        var res = await _decoder.DecodeAsync("single.mng", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal(100, set.CanvasWidth);
        Assert.Equal(80, set.CanvasHeight);
        var img = Assert.Single(set.Images);
        Assert.Equal(4, img.Width);
        Assert.Equal(3, img.Height);
        Assert.Equal(12, img.OffsetX);
        Assert.Equal(34, img.OffsetY);
        Assert.Equal(100, img.CanvasWidth);
        Assert.Equal(80, img.CanvasHeight);
        Assert.Equal(new byte[] { 200, 50, 25, 180 }, img.Pixels.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public async Task DecodesMultiLayerMngWithDefiOffsAndShiftJisTextMetadata()
    {
        var sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
        byte[] frame0 = EncodePngChunks(
            2, 2, new SKColor(255, 0, 0, 255),
            Offs(1, 2),
            TextChunk("Title", sjis.GetBytes("ベース")),
            TextChunk("Group", Encoding.ASCII.GetBytes("0")),
            TextChunk("Mode", sjis.GetBytes("norm (通常)")),
            TextChunk("Opacity", Encoding.ASCII.GetBytes("255 (100%)")),
            TextChunk("Visible", Encoding.ASCII.GetBytes("1")));
        byte[] frame1 = EncodePngChunks(
            3, 2, new SKColor(0, 255, 0, 255),
            Offs(7, 9));
        byte[] frame2 = EncodePngChunks(
            2, 3, new SKColor(0, 0, 255, 255));

        byte[] mng = BuildMng(64, 48, Defi(1, 10, 20), frame0, frame1, frame2);
        using var src = new MemoryBinarySource(mng);
        var res = await _decoder.DecodeAsync("layers.mng", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal(3, set.Images.Count);
        Assert.Equal(64, set.CanvasWidth);
        Assert.Equal(48, set.CanvasHeight);

        // Layer 0 prefers DEFI over oFFs and preserves Shift-JIS metadata.
        var l0 = set.Images[0];
        Assert.Equal("ベース", l0.Name);
        Assert.Equal(10, l0.OffsetX);
        Assert.Equal(20, l0.OffsetY);
        Assert.Equal("0", l0.Metadata["mng.group"]);
        Assert.Equal("norm (通常)", l0.Metadata["mng.mode"]);
        Assert.Equal("255 (100%)", l0.Metadata["mng.opacity"]);
        Assert.Equal("1", l0.Metadata["mng.visible"]);
        Assert.Equal("0", l0.Metadata["mng.frame"]);

        // Layer 1 uses oFFs when no DEFI precedes it.
        var l1 = set.Images[1];
        Assert.Equal("frame-1", l1.Name);
        Assert.Equal(7, l1.OffsetX);
        Assert.Equal(9, l1.OffsetY);

        // Layer 2 defaults to (0, 0) and fallback name frame-2.
        var l2 = set.Images[2];
        Assert.Equal("frame-2", l2.Name);
        Assert.Equal(0, l2.OffsetX);
        Assert.Equal(0, l2.OffsetY);
    }

    [Fact]
    public async Task SubstitutesGlobalPlteAndTrnsForIndexedMngFrame()
    {
        var ihdrData = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(4, 4), 1);
        ihdrData[8] = 8; // bit depth
        ihdrData[9] = 3; // indexed color

        byte[] globalPlte = Chunk("PLTE", [255, 0, 0, 0, 255, 0]);
        byte[] globalTrns = Chunk("tRNS", [0x80, 0xFF]);
        byte[] idat = Chunk("IDAT", Z([0x00, 0x00, 0x01]));
        byte[] mng = BuildMng(
            2, 1,
            globalPlte,
            globalTrns,
            Chunk("IHDR", ihdrData),
            Chunk("PLTE", []),
            Chunk("tRNS", []),
            idat,
            Chunk("IEND", []));

        using var src = new MemoryBinarySource(mng);
        var res = await _decoder.DecodeAsync("indexed.mng", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        var img = Assert.Single(set.Images);
        Assert.Equal(new byte[] { 255, 0, 0, 0x80, 0, 255, 0, 0xFF }, img.Pixels);
    }

    [Fact]
    public void MatchesByMagicWithoutMngExtensionAndHonorsMaxProbeBytes()
    {
        byte[] mng = BuildMng(2, 2, EncodePngChunks(2, 2, new SKColor(1, 2, 3)));
        using var src = new MemoryBinarySource(mng);
        Assert.True(_decoder.Probe("entry.bin", src, Default.Limits).IsMatch);
        Assert.True(_decoder.Probe("noext", src, Default.Limits).IsMatch);
        Assert.False(_decoder.Probe("sample.mng", src, new ResourceLimits { MaxProbeBytes = 23 }).IsMatch);

        var badMhdrLen = (byte[])mng.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(badMhdrLen.AsSpan(8, 4), 24);
        using var badSrc = new MemoryBinarySource(badMhdrLen);
        Assert.False(_decoder.Probe("bad.mng", badSrc, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task RejectsMalformedTruncatedAndLimitExceededMng()
    {
        // Truncated chunk length past EOF
        byte[] truncated = [.. MngSig, .. Mhdr(2, 2), 0x00, 0x00, 0x01, 0x00, .. "tEXt"u8, 0, 0, 0, 0];
        using (var src = new MemoryBinarySource(truncated))
        {
            var res = await _decoder.DecodeAsync("trunc.mng", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Unterminated IHDR before MEND
        var ihdrData = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(4, 4), 1);
        ihdrData[8] = 8;
        ihdrData[9] = 6;
        using (var src = new MemoryBinarySource(BuildMng(1, 1, Chunk("IHDR", ihdrData))))
        {
            var res = await _decoder.DecodeAsync("unterm.mng", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Nested IHDR without IEND
        using (var src = new MemoryBinarySource(BuildMng(1, 1, Chunk("IHDR", ihdrData), Chunk("IHDR", ihdrData))))
        {
            var res = await _decoder.DecodeAsync("nested.mng", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // No PNG frames -> UnsupportedVariant
        using (var src = new MemoryBinarySource(BuildMng(1, 1)))
        {
            var res = await _decoder.DecodeAsync("empty.mng", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, res.Error?.Code);
        }

        // Cumulative decoded bytes exceed MaxDecodedImageBytes
        byte[] twoFrames = BuildMng(
            4, 4,
            EncodePngChunks(4, 4, new SKColor(1, 2, 3)),
            EncodePngChunks(4, 4, new SKColor(4, 5, 6)));
        using (var src = new MemoryBinarySource(twoFrames))
        {
            var limited = new OperationContext { Limits = new ResourceLimits { MaxDecodedImageBytes = 4 * 4 * 4 } };
            var res = await _decoder.DecodeAsync("budget.mng", src, limited);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
        }

        // Frame count exceeds MaxEntryCount
        using (var src = new MemoryBinarySource(twoFrames))
        {
            var limited = new OperationContext { Limits = new ResourceLimits { MaxEntryCount = 1 } };
            var res = await _decoder.DecodeAsync("count.mng", src, limited);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
        }
    }
}
