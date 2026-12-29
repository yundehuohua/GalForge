using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class MnoVioletGraImageDecoderTests
{
    private readonly MnoVioletGraImageDecoder _decoder = new();

    private static byte[] LzssStore(ReadOnlySpan<byte> raw)
    {
        var output = new List<byte>(raw.Length + (raw.Length + 7) / 8);
        for (int i = 0; i < raw.Length; i += 8)
        {
            int count = Math.Min(8, raw.Length - i);
            output.Add((byte)((1 << count) - 1));
            for (int j = 0; j < count; j++)
                output.Add(raw[i + j]);
        }
        return output.ToArray();
    }

    private static byte[] BuildMagic(string tag, int width, int height, byte[] packed, int unpacked)
    {
        var buf = new byte[20 + packed.Length];
        Encoding.ASCII.GetBytes(tag).CopyTo(buf, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), unpacked);
        packed.CopyTo(buf, 20);
        return buf;
    }

    private static byte[] BuildType1(int width, int height, int bpp, byte[] packed, int unpacked)
    {
        var buf = new byte[24 + packed.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), bpp);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), unpacked);
        packed.CopyTo(buf, 24);
        return buf;
    }

    private static byte[] BuildType2(int width, int height, int bpp, byte[] packedIndex, int unpackedIndex, byte[] packedDiff, int unpackedDiff, int diffCount)
    {
        int totalPacked = packedIndex.Length + packedDiff.Length;
        int totalUnpacked = unpackedIndex + unpackedDiff;
        var buf = new byte[44 + totalPacked];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), bpp);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), totalPacked);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), totalUnpacked);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(24, 4), packedDiff.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(28, 4), unpackedDiff);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(32, 4), packedIndex.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(36, 4), unpackedIndex);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(40, 4), diffCount);
        // Compressed index precedes compressed diff data.
        packedIndex.CopyTo(buf, 44);
        packedDiff.CopyTo(buf, 44 + packedIndex.Length);
        return buf;
    }

    [Fact]
    public async Task DecodesType1_24Bit32BitAnd8BitBottomUpWithStridePadding()
    {
        // 3x2 24-bit: stride=12 (9 data bytes + 3 padding bytes)
        byte[] raw24 =
        [
            1, 2, 3, 4, 5, 6, 7, 8, 9, 0xAA, 0xBB, 0xCC,       // bottom row
            11, 22, 33, 44, 55, 66, 77, 88, 99, 0xDD, 0xEE, 0xFF // top row
        ];
        using (var s24 = new MemoryBinarySource(BuildType1(3, 2, 24, LzssStore(raw24), raw24.Length)))
        {
            var res = await _decoder.DecodeAsync("BG000", s24, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal("type1", img.Metadata["mnoviolet.variant"]);
            Assert.Equal("24", img.Metadata["mnoviolet.bpp"]);
            Assert.Equal(new byte[] { 33, 22, 11, 255, 66, 55, 44, 255, 99, 88, 77, 255 }, img.Pixels.AsSpan(0, 12).ToArray());
            Assert.Equal(new byte[] { 3, 2, 1, 255, 6, 5, 4, 255, 9, 8, 7, 255 }, img.Pixels.AsSpan(12, 12).ToArray());
        }

        // 3x2 8-bit: stride=4 (3 data bytes + 1 padding byte)
        byte[] raw8 = [10, 20, 30, 0xEE, 40, 50, 60, 0xFF];
        using (var s8 = new MemoryBinarySource(BuildType1(3, 2, 8, LzssStore(raw8), raw8.Length)))
        {
            var res = await _decoder.DecodeAsync("MASK0", s8, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(new byte[] { 40, 40, 40, 255, 50, 50, 50, 255, 60, 60, 60, 255 }, img.Pixels.AsSpan(0, 12).ToArray());
            Assert.Equal(new byte[] { 10, 10, 10, 255, 20, 20, 20, 255, 30, 30, 30, 255 }, img.Pixels.AsSpan(12, 12).ToArray());
        }

        // 2x1 32-bit BGRA
        byte[] raw32 = [1, 2, 3, 128, 4, 5, 6, 0];
        using (var s32 = new MemoryBinarySource(BuildType1(2, 1, 32, LzssStore(raw32), raw32.Length)))
        {
            var res = await _decoder.DecodeAsync("SPR0", s32, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(new byte[] { 3, 2, 1, 128, 6, 5, 4, 0 }, img.Pixels);
        }
    }

    [Fact]
    public async Task DecodesGraAndMasMagicHeadersWithBackReferences()
    {
        // 4x1 24-bit "gra\0" with LZSS literal (B=10,G=20,R=30) + back-reference repeating it 3 more times.
        // Init pos 0xFEE: first 3 literals land at 0xFEE, 0xFEF, 0xFF0.
        // Back-ref: lo=0xEE, hi=(0xF<<4)|(9-3)=0xF6 -> offset=0xFEE, length=9.
        byte[] packedGra = [0x07, 10, 20, 30, 0xEE, 0xF6];
        using (var sGra = new MemoryBinarySource(BuildMagic("gra\0", 4, 1, packedGra, 12)))
        {
            var res = await _decoder.DecodeAsync("legacy.gra", sGra, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal("gra", img.Metadata["mnoviolet.variant"]);
            Assert.Equal(new byte[] { 30, 20, 10, 255, 30, 20, 10, 255, 30, 20, 10, 255, 30, 20, 10, 255 }, img.Pixels);
        }

        // 2x1 8-bit "mas\0": stride=4
        byte[] rawMas = [0x22, 0x88, 0x00, 0x00];
        using (var sMas = new MemoryBinarySource(BuildMagic("mas\0", 2, 1, LzssStore(rawMas), 4)))
        {
            var res = await _decoder.DecodeAsync("legacy.mas", sMas, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal("mas", img.Metadata["mnoviolet.variant"]);
            Assert.Equal(new byte[] { 0x22, 0x22, 0x22, 255, 0x88, 0x88, 0x88, 255 }, img.Pixels);
        }
    }

    [Fact]
    public async Task DecodesType2_SparseDiffOverlayAndEmptyDiff()
    {
        // 4x3 24-bit bottom-up canvas: stride=12.
        // Span 0: bottom row (srcRow=0 -> dstRow=2), pixel x=1..2 (offset=3, len=6)
        // Span 1: top row (srcRow=2 -> dstRow=0), pixel x=0 (offset=24, len=3)
        byte[] index = [.. I(3), .. I(6), .. I(24), .. I(3)];
        byte[] diff = [10, 20, 30, 40, 50, 60, 70, 80, 90];
        byte[] t2 = BuildType2(4, 3, 24, LzssStore(index), index.Length, LzssStore(diff), diff.Length, 2);

        using (var src = new MemoryBinarySource(t2))
        {
            var res = await _decoder.DecodeAsync("diff_01", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal("type2_diff", img.Metadata["mnoviolet.variant"]);

            // Top row (y=0): x=0 is colored (90,80,70,255), x=1..3 transparent
            Assert.Equal(new byte[] { 90, 80, 70, 255 }, img.Pixels.AsSpan(0, 4).ToArray());
            Assert.Equal(0, img.Pixels[4 + 3]);
            // Middle row (y=1): all transparent
            Assert.All(img.Pixels.AsSpan(16, 16).ToArray(), b => Assert.Equal(0, b));
            // Bottom row (y=2): x=0 transparent, x=1 (30,20,10,255), x=2 (60,50,40,255), x=3 transparent
            Assert.Equal(0, img.Pixels[32 + 3]);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels.AsSpan(36, 4).ToArray());
            Assert.Equal(new byte[] { 60, 50, 40, 255 }, img.Pixels.AsSpan(40, 4).ToArray());
            Assert.Equal(0, img.Pixels[44 + 3]);
        }

        // Empty diff (diffCount=0, 44 bytes total) -> transparent 2x2 canvas
        byte[] empty = BuildType2(2, 2, 24, [], 0, [], 0, 0);
        using (var srcEmpty = new MemoryBinarySource(empty))
        {
            var res = await _decoder.DecodeAsync("empty_diff", srcEmpty, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(16, img.Pixels.Length);
            Assert.All(img.Pixels, b => Assert.Equal(0, b));
        }
    }

    [Fact]
    public void MatchesExtensionlessAndRejectsFalsePositivesAndMaxProbeBytes()
    {
        byte[] raw = new byte[4];
        byte[] type1 = BuildType1(1, 1, 24, LzssStore(raw), 4);
        using (var src = new MemoryBinarySource(type1))
        {
            Assert.True(_decoder.Probe("BG000", src, Default.Limits).IsMatch);
            Assert.False(_decoder.Probe("BG000", src, new ResourceLimits { MaxProbeBytes = 23 }).IsMatch);
        }

        // Trailing garbage invalidates exact-length check for weak tag 1.
        byte[] withTrailing = [.. type1, 0x00];
        using (var trailing = new MemoryBinarySource(withTrailing))
            Assert.False(_decoder.Probe("BG000", trailing, Default.Limits).IsMatch);

        // Wrong unpacked size
        using (var badUnp = new MemoryBinarySource(BuildType1(1, 1, 24, LzssStore(raw), 8)))
            Assert.False(_decoder.Probe("BG000", badUnp, Default.Limits).IsMatch);

        // Type 2 requires MaxProbeBytes >= 44
        byte[] empty = BuildType2(2, 2, 24, [], 0, [], 0, 0);
        using (var src2 = new MemoryBinarySource(empty))
        {
            Assert.True(_decoder.Probe("diff0", src2, Default.Limits).IsMatch);
            Assert.False(_decoder.Probe("diff0", src2, new ResourceLimits { MaxProbeBytes = 43 }).IsMatch);
        }
    }

    [Fact]
    public async Task RejectsTruncatedLzssOutOfBoundsDiffSpanAndLimitExceeded()
    {
        // Truncated LZSS stream
        using (var trunc = new MemoryBinarySource(BuildType1(2, 1, 24, [0xFF, 1, 2], 8)))
        {
            var res = await _decoder.DecodeAsync("trunc", trunc, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Out-of-bounds diff span
        byte[] badIndex = [.. I(100), .. I(3)];
        byte[] diff = [1, 2, 3];
        using (var oob = new MemoryBinarySource(BuildType2(2, 1, 24, LzssStore(badIndex), badIndex.Length, LzssStore(diff), diff.Length, 1)))
        {
            var res = await _decoder.DecodeAsync("oob", oob, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Dimension limit exceeded -> ResourceLimitExceeded (Decode fails cleanly even though Probe rejects)
        byte[] wideRaw = new byte[100 * 4];
        byte[] wide = BuildMagic("mas\0", 100, 1, LzssStore(wideRaw), wideRaw.Length);
        using (var srcWide = new MemoryBinarySource(wide))
        {
            var limited = new OperationContext { Limits = new ResourceLimits { MaxImageDimension = 50 } };
            Assert.False(_decoder.Probe("wide.mas", srcWide, limited.Limits).IsMatch);
            Assert.False((await _decoder.DecodeAsync("wide.mas", srcWide, limited)).IsSuccess);
        }
    }
}
