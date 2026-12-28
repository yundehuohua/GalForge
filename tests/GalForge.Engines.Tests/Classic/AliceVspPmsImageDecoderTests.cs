using System.Buffers.Binary;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class AliceVspPmsImageDecoderTests
{
    [Fact]
    public async Task Vsp4DecodesAllOpcodesAndBrgPaletteOrder()
    {
        // 2 columns x 8 rows = 16x8 image.
        byte[] pal = new byte[48];
        // Store (B, R, G) 4-bit nibbles.
        SetVspPal(pal, 0, b: 1, r: 15, g: 7);   // -> RGBA(255, 119, 17, 255)
        SetVspPal(pal, 1, b: 0, r: 0, g: 15);   // -> RGBA(0, 255, 0, 255)
        SetVspPal(pal, 2, b: 15, r: 0, g: 0);   // -> RGBA(0, 0, 255, 255)
        SetVspPal(pal, 3, b: 5, r: 10, g: 3);   // -> RGBA(170, 51, 85, 255)
        SetVspPal(pal, 4, b: 2, r: 4, g: 6);
        SetVspPal(pal, 7, b: 8, r: 9, g: 10);
        SetVspPal(pal, 15, b: 15, r: 15, g: 15);

        // Column 0 expected plane bytes (height = 8):
        byte[] c0p0 = [0xAA, 0xAA, 0xAA, 0x12, 0x34, 0x12, 0x34, 0x05];
        byte[] c0p1 = [0x55, 0x55, 0x55, 0xED, 0xCB, 0x12, 0x34, 0x05]; // 0x06+0x03(3) inv p0, 0x03(3) copy p0
        byte[] c0p2 = [0x55, 0x55, 0x55, 0xED, 0xCB, 0xED, 0xCB, 0xFA]; // 0x04(5) copy p1, 0x06+0x04(3) inv p1
        byte[] c0p3 = [0xAA, 0xAA, 0xAA, 0x12, 0x34, 0xED, 0xCB, 0xFA]; // 0x06+0x05(5) inv p2, 0x05(3) copy p2

        // Column 1 expected plane bytes:
        byte[] c1p0 = [0xAA, 0xAA, 0xAA, 0x12, 0x0F, 0x0F, 0x0F, 0x0F]; // 0x00(4) prev col, 0x01(4, 0x0F)
        byte[] c1p1 = [0x55, 0x55, 0x55, 0xED, 0xCB, 0x12, 0x34, 0x05]; // 0x00(8) prev col
        byte[] c1p2 = [0x01, 0x02, 0x01, 0x02, 0x01, 0x02, 0x80, 0x81]; // 0x02(3, 0x01, 0x02), lit 0x80, 0x81
        byte[] c1p3 = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]; // 0x01(8, 0x00)

        var stream = new List<byte>();
        // Column 0, plane 0: 0x01(len=2 -> 3x 0xAA), 0x02(len=1 -> 2 pairs: 12 34 12 34), 0x07 0x05
        stream.AddRange([0x01, 2, 0xAA, 0x02, 1, 0x12, 0x34, 0x07, 0x05]);
        // Column 0, plane 1: 0x06 (mask=FF), 0x03(len=4 -> 5), 0x03(len=2 -> 3)
        stream.AddRange([0x06, 0x03, 4, 0x03, 2]);
        // Column 0, plane 2: 0x04(len=4 -> 5), 0x06, 0x04(len=2 -> 3)
        stream.AddRange([0x04, 4, 0x06, 0x04, 2]);
        // Column 0, plane 3: 0x06, 0x05(len=4 -> 5), 0x05(len=2 -> 3)
        stream.AddRange([0x06, 0x05, 4, 0x05, 2]);

        // Column 1, plane 0: 0x00(len=3 -> 4), 0x01(len=3 -> 4, 0x0F)
        stream.AddRange([0x00, 3, 0x01, 3, 0x0F]);
        // Column 1, plane 1: 0x00(len=7 -> 8)
        stream.AddRange([0x00, 7]);
        // Column 1, plane 2: 0x02(len=2 -> 3 pairs), lit 0x80, lit 0x81
        stream.AddRange([0x02, 2, 0x01, 0x02, 0x80, 0x81]);
        // Column 1, plane 3: 0x01(len=7 -> 8, 0x00)
        stream.AddRange([0x01, 7, 0x00]);

        byte[] vsp = BuildVsp4(x0: 3, y0: 12, x1: 5, y1: 20, bank: 5, pal, [.. stream]);
        var decoder = new AliceVspImageDecoder();

        using var src = new MemoryBinarySource(vsp);
        Assert.True(decoder.Probe("sample.vsp", src, OperationContext.Default.Limits).IsMatch);
        Assert.False(decoder.Probe("sample.bin", src, OperationContext.Default.Limits).IsMatch);

        var result = await decoder.DecodeAsync("sample.vsp", src, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        DecodedImage img = Assert.Single(result.Value.Images);
        Assert.Equal(16, img.Width);
        Assert.Equal(8, img.Height);
        Assert.Equal(24, img.OffsetX);
        Assert.Equal(12, img.OffsetY);
        Assert.Equal("vsp4", img.Metadata!["vsp.variant"]);
        Assert.Equal("24", img.Metadata["offsetX"]);
        Assert.Equal("12", img.Metadata["offsetY"]);
        Assert.Equal("5", img.Metadata["paletteBank"]);

        byte[][] col0 = [c0p0, c0p1, c0p2, c0p3];
        byte[][] col1 = [c1p0, c1p1, c1p2, c1p3];
        AssertVspColumnPixels(img, colX: 0, pal, col0);
        AssertVspColumnPixels(img, colX: 8, pal, col1);

        // Verify explicit (B=1, R=15, G=7) * 17 mapping on palette index 0 (col 1, row 6, bit 1 -> idx 0).
        int pOffset = ((6 * 16) + 9) * 4;
        Assert.Equal(255, img.Pixels[pOffset]);
        Assert.Equal(119, img.Pixels[pOffset + 1]);
        Assert.Equal(17, img.Pixels[pOffset + 2]);
        Assert.Equal(255, img.Pixels[pOffset + 3]);
    }

    [Fact]
    public async Task LegacyPms8DecodesAllOpcodesAndDimensions()
    {
        const int width = 12;
        const int height = 4;
        byte[] palette = BuildSamplePalette();

        // Row 0: lit 1, 0xF8 0xFA, 0xFD (len=0 -> 4x 5), 0xFC (len=0 -> 3 pairs of 9, 10) = 12 px
        // Row 1: copy row 0 (0xFF, n=9 -> 12)
        // Row 2: literals 20..31
        // Row 3: copy row 1 (0xFE, n=9 -> 12)
        byte[] expectedIndices =
        [
            1, 0xFA, 5, 5, 5, 5, 9, 10, 9, 10, 9, 10,
            1, 0xFA, 5, 5, 5, 5, 9, 10, 9, 10, 9, 10,
            20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31,
            1, 0xFA, 5, 5, 5, 5, 9, 10, 9, 10, 9, 10
        ];
        byte[] stream =
        [
            1, 0xF8, 0xFA, 0xFD, 0, 5, 0xFC, 0, 9, 10,
            0xFF, 9,
            20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31,
            0xFE, 9
        ];

        // Inclusive x1 = x0 + width - 1 = 21; exclusive y1 = y0 + height = 24.
        byte[] legacy = BuildLegacyPms8(x0: 10, y0: 20, x1: 21, y1: 24, palette, stream);
        var decoder = new AliceVspImageDecoder();

        using var src = new MemoryBinarySource(legacy);
        Assert.True(decoder.Probe("sample.pms", src, OperationContext.Default.Limits).IsMatch);
        Assert.True(decoder.Probe("sample.vsp", src, OperationContext.Default.Limits).IsMatch);
        Assert.False(decoder.Probe("sample.bin", src, OperationContext.Default.Limits).IsMatch);

        var result = await decoder.DecodeAsync("sample.pms", src, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        DecodedImage img = Assert.Single(result.Value.Images);
        Assert.Equal(width, img.Width);
        Assert.Equal(height, img.Height);
        Assert.Equal(10, img.OffsetX);
        Assert.Equal(20, img.OffsetY);
        Assert.Equal("pms8-legacy", img.Metadata!["vsp.variant"]);
        AssertIndexedPixels(img, expectedIndices, palette);
    }

    [Fact]
    public async Task StandardPmPms8MatchesByContentEvenWithBinExtension()
    {
        const int width = 8;
        const int height = 3;
        byte[] palette = BuildSamplePalette();
        byte[] indices =
        [
            1, 2, 3, 4, 5, 6, 7, 8,
            1, 2, 3, 4, 5, 6, 7, 8,
            0xFD, 0xFD, 0xFD, 0xFD, 11, 11, 11, 11
        ];
        byte[] stream =
        [
            1, 2, 3, 4, 5, 6, 7, 8,
            0xFF, 5,
            0xFD, 0, 0xFD, 0xFD, 0, 11
        ];

        byte[] pms = BuildStandardPms(version: 1, headerSize: 0x30, bpp: 8, shadowBpp: 0,
            offsetX: 4, offsetY: 6, width, height, paletteOrAlpha: palette, dataStream: stream);

        var pmsDecoder = new AlicePmsImageDecoder();
        var vspDecoder = new AliceVspImageDecoder();
        using var src = new MemoryBinarySource(pms);
        Assert.True(pmsDecoder.Probe("renamed.bin", src, OperationContext.Default.Limits).IsMatch);
        Assert.True(pmsDecoder.Probe("extensionless", src, OperationContext.Default.Limits).IsMatch);
        Assert.False(vspDecoder.Probe("renamed.pms", src, OperationContext.Default.Limits).IsMatch);

        var result = await pmsDecoder.DecodeAsync("renamed.bin", src, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        DecodedImage img = Assert.Single(result.Value.Images);
        Assert.Equal(width, img.Width);
        Assert.Equal(height, img.Height);
        Assert.Equal("1", img.Metadata!["pms.version"]);
        Assert.Equal("8", img.Metadata["pms.bpp"]);
        AssertIndexedPixels(img, indices, palette);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandardPmPms16DecodesAllOpcodesAndOptionalAlpha(bool withAlpha)
    {
        const int width = 8;
        const int height = 3;
        ushort pxEsc = 0x12FA; // low byte 0xFA -> needs 0xF8 escape
        ushort pxLit = 0x5634; // low byte 0x34 <= 0xF7
        ushort pxPair0 = 0xF800;
        ushort pxPair1 = 0x001F;
        ushort pxFill = 0x07E0;
        byte pc0 = 0b101_10_011;
        byte pc1A = 0b01_1010_01;
        byte pc1B = 0b11_0101_10;
        ushort pxDeltaA = CombineF9(pc0, pc1A);
        ushort pxDeltaB = CombineF9(pc0, pc1B);

        // Row 0: [pxLit, pxEsc, pxPair0, pxPair1, pxPair0, pxPair1, pxDeltaA, pxDeltaB]
        // Row 1: [pxFill, pxFill, pxFill, pxLit(top-right=row0[1]=pxEsc), row0[3]=pxPair1 (top-left), row0[5..7] via 0xFF]
        // Row 2: [row0[0..7] via 0xFE]
        ushort[] expected =
        [
            pxLit, pxEsc, pxPair0, pxPair1, pxPair0, pxPair1, pxDeltaA, pxDeltaB,
            pxFill, pxFill, pxFill, pxEsc, pxPair1, pxPair1, pxDeltaA, pxDeltaB,
            pxLit, pxEsc, pxPair0, pxPair1, pxPair0, pxPair1, pxDeltaA, pxDeltaB
        ];
        // Wait: row 1 x=3: top-right is row 0 [4]=pxPair0; x=4: top-left is row 0 [3]=pxPair1.
        expected[width + 3] = pxPair0;
        expected[width + 4] = pxPair1;

        var stream = new List<byte>();
        // Row 0:
        stream.AddRange([(byte)(pxLit & 0xFF), (byte)(pxLit >> 8)]);
        stream.AddRange([0xF8, (byte)(pxEsc & 0xFF), (byte)(pxEsc >> 8)]);
        stream.AddRange([0xFC, 0, (byte)(pxPair0 & 0xFF), (byte)(pxPair0 >> 8), (byte)(pxPair1 & 0xFF), (byte)(pxPair1 >> 8)]);
        stream.AddRange([0xF9, 1, pc0, pc1A, pc1B]);
        // Row 1:
        stream.AddRange([0xFD, 0, (byte)(pxFill & 0xFF), (byte)(pxFill >> 8)]); // 3 px
        stream.Add(0xFA); // top-right -> row 0 [4] = pxPair0
        stream.Add(0xFB); // top-left  -> row 0 [3] = pxPair1
        stream.AddRange([0xFF, 1]); // 3 px from row 0 [5..7]
        // Row 2:
        stream.AddRange([0xFE, 6]); // 8 px from row 0 [0..7]

        byte[]? alphaStream = null;
        byte[]? expectedAlpha = null;
        if (withAlpha)
        {
            expectedAlpha =
            [
                0, 32, 64, 96, 128, 160, 192, 224,
                0, 32, 64, 96, 128, 160, 192, 224,
                255, 255, 255, 255, 255, 255, 255, 255
            ];
            alphaStream =
            [
                0, 32, 64, 96, 128, 160, 192, 224,
                0xFF, 5,
                0xFD, 4, 0xFF
            ];
        }

        byte[] pms = BuildStandardPms(version: 2, headerSize: 0x40, bpp: 16, shadowBpp: (byte)(withAlpha ? 8 : 0),
            offsetX: 2, offsetY: 3, width, height, paletteOrAlpha: alphaStream, dataStream: [.. stream]);

        var decoder = new AlicePmsImageDecoder();
        using var src = new MemoryBinarySource(pms);
        Assert.True(decoder.Probe("sprite.pms", src, OperationContext.Default.Limits).IsMatch);

        var result = await decoder.DecodeAsync("sprite.pms", src, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        DecodedImage img = Assert.Single(result.Value.Images);
        Assert.Equal(width, img.Width);
        Assert.Equal(height, img.Height);
        Assert.Equal("2", img.Metadata!["pms.version"]);
        Assert.Equal("16", img.Metadata["pms.bpp"]);
        Assert.Equal(withAlpha ? "true" : "false", img.Metadata["hasAlpha"]);

        for (int i = 0; i < expected.Length; i++)
        {
            int px = expected[i];
            int r5 = (px >> 11) & 0x1F;
            int g6 = (px >> 5) & 0x3F;
            int b5 = px & 0x1F;
            byte r = (byte)((r5 << 3) | (r5 >> 2));
            byte g = (byte)((g6 << 2) | (g6 >> 4));
            byte b = (byte)((b5 << 3) | (b5 >> 2));
            byte a = withAlpha ? expectedAlpha![i] : (byte)255;
            int dst = i * 4;
            Assert.Equal(r, img.Pixels[dst]);
            Assert.Equal(g, img.Pixels[dst + 1]);
            Assert.Equal(b, img.Pixels[dst + 2]);
            Assert.Equal(a, img.Pixels[dst + 3]);
        }
    }

    [Fact]
    public async Task RejectsMalformedVspAndPmsInputs()
    {
        var vspDecoder = new AliceVspImageDecoder();
        var pmsDecoder = new AlicePmsImageDecoder();

        // VSP4 palette byte > 15
        byte[] badPal = new byte[48];
        badPal[0] = 16;
        byte[] badVspPal = BuildVsp4(0, 0, 1, 2, 0, badPal, [0x01, 1, 0, 0x01, 1, 0, 0x01, 1, 0, 0x01, 1, 0]);
        using (var s = new MemoryBinarySource(badVspPal))
            Assert.False(vspDecoder.Probe("bad.vsp", s, OperationContext.Default.Limits).IsMatch);

        // VSP4 bank > 15
        byte[] badVspBank = BuildVsp4(0, 0, 1, 2, 16, new byte[48], [0x01, 1, 0, 0x01, 1, 0, 0x01, 1, 0, 0x01, 1, 0]);
        using (var s = new MemoryBinarySource(badVspBank))
            Assert.False(vspDecoder.Probe("bad.vsp", s, OperationContext.Default.Limits).IsMatch);

        // VSP4 truncated stream
        byte[] truncVsp = BuildVsp4(0, 0, 1, 4, 0, new byte[48], [0x01, 1, 0]);
        using (var s = new MemoryBinarySource(truncVsp))
            Assert.False((await vspDecoder.DecodeAsync("trunc.vsp", s, OperationContext.Default)).IsSuccess);

        // VSP4 row overflow
        byte[] overflowVsp = BuildVsp4(0, 0, 1, 2, 0, new byte[48], [0x01, 5, 0]);
        using (var s = new MemoryBinarySource(overflowVsp))
            Assert.False((await vspDecoder.DecodeAsync("overflow.vsp", s, OperationContext.Default)).IsSuccess);

        // Legacy PMS8 non-zero reserved header byte
        byte[] badReserved = BuildLegacyPms8(0, 0, 3, 2, BuildSamplePalette(), [0xFD, 4, 0]);
        badReserved[0x10] = 1;
        using (var s = new MemoryBinarySource(badReserved))
            Assert.False(vspDecoder.Probe("bad.pms", s, OperationContext.Default.Limits).IsMatch);

        // Legacy PMS8 invalid 0xFF on row 0
        byte[] badRow0 = BuildLegacyPms8(0, 0, 3, 2, BuildSamplePalette(), [0xFF, 1]);
        using (var s = new MemoryBinarySource(badRow0))
            Assert.False((await vspDecoder.DecodeAsync("row0.pms", s, OperationContext.Default)).IsSuccess);

        // Legacy PMS8 invalid 0xFE on row 1
        byte[] badRow1 = BuildLegacyPms8(0, 0, 3, 3, BuildSamplePalette(), [0xFD, 0, 1, 0xFE, 1]);
        using (var s = new MemoryBinarySource(badRow1))
            Assert.False((await vspDecoder.DecodeAsync("row1.pms", s, OperationContext.Default)).IsSuccess);

        // Standard PM invalid bpp and out-of-bounds offset and MaxProbeBytes
        byte[] validPm = BuildStandardPms(1, 0x30, 8, 0, 0, 0, 4, 2, BuildSamplePalette(), [0xFD, 4, 1]);
        using (var s = new MemoryBinarySource(validPm))
            Assert.False(pmsDecoder.Probe("small.pms", s, new ResourceLimits { MaxProbeBytes = 16 }).IsMatch);

        byte[] badBpp = (byte[])validPm.Clone();
        badBpp[6] = 24;
        using (var s = new MemoryBinarySource(badBpp))
            Assert.False(pmsDecoder.Probe("bpp.pms", s, OperationContext.Default.Limits).IsMatch);

        byte[] badOff = (byte[])validPm.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badOff.AsSpan(0x20), (uint)(badOff.Length + 10));
        using (var s = new MemoryBinarySource(badOff))
            Assert.False(pmsDecoder.Probe("off.pms", s, OperationContext.Default.Limits).IsMatch);
    }

    [Fact]
    public async Task OldDatArchiveEmitsVspAndPmsExtensionsWhileKeepingLinkTableBin()
    {
        byte[] linkTable = new byte[256];
        linkTable[0] = 0x01; linkTable[1] = 0x01; linkTable[2] = 0x01; linkTable[3] = 0x02;

        byte[] vsp = PadToSector(BuildVsp4(0, 0, 1, 2, 0, new byte[48],
            [0x01, 1, 0xFF, 0x01, 1, 0x00, 0x01, 1, 0x00, 0x01, 1, 0x00]));
        byte[] legacyPms = PadToSector(BuildLegacyPms8(0, 0, 7, 2, BuildSamplePalette(),
            [0xFD, 4, 1, 0xFF, 5]));

        byte[] dat = BuildOldDat([linkTable, vsp, legacyPms]);
        var archive = new AliceSoftOldDatArchiveFormat();
        var vspDecoder = new AliceVspImageDecoder();

        using var src = new MemoryBinarySource(dat);
        var open = await archive.OpenAsync("CG.dat", src, OperationContext.Default);
        Assert.True(open.IsSuccess, open.Error?.Message);
        await using var session = open.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);

        Assert.Equal(["0000.bin", "0001.vsp", "0002.pms"], entries.Select(e => e.OriginalName).ToArray());

        foreach (ArchiveEntry entry in entries.Skip(1))
        {
            var entrySrc = await session.OpenEntrySourceAsync(entry.Id, OperationContext.Default);
            Assert.True(entrySrc.IsSuccess, entrySrc.Error?.Message);
            using var s = entrySrc.Value;
            Assert.True(vspDecoder.Probe(entry.OriginalName, s, OperationContext.Default.Limits).IsMatch);
            var decoded = await vspDecoder.DecodeAsync(entry.OriginalName, s, OperationContext.Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        }
    }

    private static void SetVspPal(byte[] pal, int index, byte b, byte r, byte g)
    {
        pal[index * 3] = b;
        pal[index * 3 + 1] = r;
        pal[index * 3 + 2] = g;
    }

    private static ushort CombineF9(byte pc0, byte pc1) =>
        (ushort)(((pc0 & 0xE0) << 8) | ((pc1 & 0xC0) << 5)
               | ((pc0 & 0x18) << 6) | ((pc1 & 0x3C) << 3)
               | ((pc0 & 0x07) << 2) | (pc1 & 0x03));

    private static byte[] BuildSamplePalette()
    {
        byte[] pal = new byte[768];
        for (int i = 0; i < 256; i++)
        {
            pal[i * 3] = (byte)i;
            pal[i * 3 + 1] = (byte)(255 - i);
            pal[i * 3 + 2] = (byte)((i * 73) & 0xFF);
        }
        return pal;
    }

    private static byte[] BuildVsp4(ushort x0, ushort y0, ushort x1, ushort y1, byte bank, byte[] pal48, byte[] stream)
    {
        byte[] data = new byte[0x3A + stream.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0), x0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), y0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), x1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), y1);
        data[8] = 0;
        data[9] = bank;
        pal48.CopyTo(data, 0x0A);
        stream.CopyTo(data, 0x3A);
        return data;
    }

    private static byte[] BuildLegacyPms8(ushort x0, ushort y0, ushort x1, ushort y1, byte[] pal768, byte[] stream)
    {
        byte[] data = new byte[0x320 + stream.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0), x0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), y0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), x1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), y1);
        data[8] = 1;
        data[9] = 0;
        pal768.CopyTo(data, 0x20);
        stream.CopyTo(data, 0x320);
        return data;
    }

    private static byte[] BuildStandardPms(
        ushort version,
        ushort headerSize,
        byte bpp,
        byte shadowBpp,
        int offsetX,
        int offsetY,
        int width,
        int height,
        byte[]? paletteOrAlpha,
        byte[] dataStream)
    {
        uint palOrAlphaOff = 0;
        uint dataOff = headerSize;
        if (paletteOrAlpha is not null)
        {
            palOrAlphaOff = headerSize;
            dataOff = checked((uint)(headerSize + paletteOrAlpha.Length));
        }
        byte[] data = new byte[dataOff + dataStream.Length];
        data[0] = (byte)'P';
        data[1] = (byte)'M';
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), version);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), headerSize);
        data[6] = bpp;
        data[7] = shadowBpp;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x0A), 0x7FFE);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x10), offsetX);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x14), offsetY);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x18), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x1C), height);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x20), dataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x24), palOrAlphaOff);
        paletteOrAlpha?.CopyTo(data, (int)palOrAlphaOff);
        dataStream.CopyTo(data, (int)dataOff);
        return data;
    }

    private static byte[] PadToSector(byte[] payload)
    {
        int padded = (payload.Length + 255) & ~255;
        byte[] result = new byte[padded];
        payload.CopyTo(result, 0);
        return result;
    }

    private static byte[] BuildOldDat(byte[][] entries)
    {
        int totalPayload = entries.Sum(e => e.Length);
        byte[] dat = new byte[256 + totalPayload];
        int offset = 256;
        for (int i = 0; i < entries.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(i * 2), (ushort)((offset / 256) + 1));
            entries[i].CopyTo(dat, offset);
            offset += entries[i].Length;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(dat.AsSpan(entries.Length * 2), (ushort)((offset / 256) + 1));
        return dat;
    }

    private static void AssertVspColumnPixels(DecodedImage img, int colX, byte[] pal, byte[][] planes)
    {
        for (int row = 0; row < img.Height; row++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                int shift = 7 - bit;
                int idx = ((planes[0][row] >> shift) & 1)
                        | (((planes[1][row] >> shift) & 1) << 1)
                        | (((planes[2][row] >> shift) & 1) << 2)
                        | (((planes[3][row] >> shift) & 1) << 3);
                int dst = ((row * img.Width) + colX + bit) * 4;
                Assert.Equal((byte)(pal[idx * 3 + 1] * 17), img.Pixels[dst]);
                Assert.Equal((byte)(pal[idx * 3 + 2] * 17), img.Pixels[dst + 1]);
                Assert.Equal((byte)(pal[idx * 3] * 17), img.Pixels[dst + 2]);
                Assert.Equal(255, img.Pixels[dst + 3]);
            }
        }
    }

    private static void AssertIndexedPixels(DecodedImage img, byte[] indices, byte[] pal)
    {
        for (int i = 0; i < indices.Length; i++)
        {
            int idx = indices[i];
            int dst = i * 4;
            Assert.Equal(pal[idx * 3], img.Pixels[dst]);
            Assert.Equal(pal[idx * 3 + 1], img.Pixels[dst + 1]);
            Assert.Equal(pal[idx * 3 + 2], img.Pixels[dst + 2]);
            Assert.Equal(255, img.Pixels[dst + 3]);
        }
    }
}
