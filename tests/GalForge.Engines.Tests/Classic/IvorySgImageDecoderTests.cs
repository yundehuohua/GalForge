using System.Buffers.Binary;
using System.Numerics;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class IvorySgImageDecoderTests
{
    private readonly IvorySgImageDecoder _decoder = new();

    private static byte[] BuildCrgb(
        int mode,
        int width,
        int height,
        int bpp,
        byte[] payload,
        int offsetX = 0,
        int offsetY = 0,
        int canvasWidth = 0,
        int canvasHeight = 0)
    {
        int headerSize = 44;
        var buf = new byte[8 + headerSize + payload.Length];
        "fSG "u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)buf.Length);
        "cRGB"u8.CopyTo(buf.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x0C, 4), (uint)(headerSize + payload.Length));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x10, 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x14, 4), payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x18, 2), (ushort)mode);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x1C, 2), (ushort)(canvasWidth == 0 ? width : canvasWidth));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x1E, 2), (ushort)(canvasHeight == 0 ? height : canvasHeight));
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0x20, 2), (short)offsetX);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0x22, 2), (short)offsetY);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x24, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x26, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x2A, 2), (ushort)bpp);
        payload.CopyTo(buf.AsSpan(8 + headerSize));
        return buf;
    }

    private static byte[] BuildCjpg(
        int width,
        int height,
        byte[] payload,
        uint jpegKey,
        int offsetX = 0,
        int offsetY = 0,
        int canvasWidth = 0,
        int canvasHeight = 0)
    {
        int headerSize = 36;
        var buf = new byte[8 + headerSize + payload.Length];
        "fSG "u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)buf.Length);
        "cJPG"u8.CopyTo(buf.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x0C, 4), (uint)(headerSize + payload.Length));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x10, 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0x14, 4), payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x18, 2), (ushort)(canvasWidth == 0 ? width : canvasWidth));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x1A, 2), (ushort)(canvasHeight == 0 ? height : canvasHeight));
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0x1C, 2), (short)offsetX);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0x1E, 2), (short)offsetY);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x20, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x22, 2), (ushort)height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x28, 4), jpegKey);
        payload.CopyTo(buf.AsSpan(8 + headerSize));
        return buf;
    }

    private static byte[] EncryptPayload(byte[] plain, uint seed)
    {
        var data = (byte[])plain.Clone();
        if (seed == 0 || data.Length < 4)
            return data;

        uint[] key = new uint[32];
        uint[] keep = new uint[32];
        uint[] swapLo = new uint[32];
        uint[] swapHi = new uint[32];
        uint current = seed;
        for (int i = 0; i < 32; i++)
        {
            uint code = 0;
            uint k = current;
            for (int j = 0; j < 16; j++)
            {
                code = (((k ^ (k >> 1)) << 15) | ((code & 0xFFFFu) >> 1)) & 0xFFFFu;
                k >>= 2;
            }

            key[i] = current;
            uint sl = 0;
            for (int j = 0; j < 16; j++)
            {
                if (((code >> j) & 1u) != 0)
                    sl |= 1u << (2 * j);
            }

            swapLo[i] = sl;
            swapHi[i] = sl << 1;
            keep[i] = ~(sl | (sl << 1));
            current = BitOperations.RotateLeft(current, 1);
        }

        // Inverse of DecryptPayload (swap bits -> XOR key): XOR key first, then swap bits.
        int words = data.Length / 4;
        for (int i = 0; i < words; i++)
        {
            int off = i * 4;
            int idx = i & 0x1F;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4)) ^ key[idx];
            uint enc = (v & keep[idx]) | ((v & swapLo[idx]) << 1) | ((v & swapHi[idx]) >> 1);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(off, 4), enc);
        }

        return data;
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private uint _bits;
        private int _bitCount;

        public void WriteBits(int value, int count)
        {
            _bits |= ((uint)value & ((1u << count) - 1u)) << _bitCount;
            _bitCount += count;
            while (_bitCount >= 8)
            {
                _bytes.Add((byte)(_bits & 0xFF));
                _bits >>= 8;
                _bitCount -= 8;
            }
        }

        public byte[] ToArray()
        {
            if (_bitCount > 0)
            {
                _bytes.Add((byte)(_bits & 0xFF));
                _bits = 0;
                _bitCount = 0;
            }

            return _bytes.ToArray();
        }
    }

    [Fact]
    public async Task DecodesCrgbMode0_24And32Bit()
    {
        byte[] raw24 =
        [
            0x10, 0x20, 0x30,
            0x40, 0x50, 0x60
        ];
        using (var src24 = new MemoryBinarySource(BuildCrgb(0, 2, 1, 24, raw24, offsetX: -3, offsetY: 7, canvasWidth: 10, canvasHeight: 8)))
        {
            var res = await _decoder.DecodeAsync("sample24.sg", src24, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(2, img.Width);
            Assert.Equal(1, img.Height);
            Assert.Equal(-3, img.OffsetX);
            Assert.Equal(7, img.OffsetY);
            Assert.Equal(10, img.CanvasWidth);
            Assert.Equal(8, img.CanvasHeight);
            Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 0xFF, 0x60, 0x50, 0x40, 0xFF }, img.Pixels);
        }

        byte[] raw32 =
        [
            0x01, 0x02, 0x03, 0x80,
            0x11, 0x22, 0x33, 0x00
        ];
        using (var src32 = new MemoryBinarySource(BuildCrgb(0, 2, 1, 32, raw32)))
        {
            var res = await _decoder.DecodeAsync("sample32.sg", src32, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(new byte[] { 0x03, 0x02, 0x01, 0x80, 0x33, 0x22, 0x11, 0x00 }, img.Pixels);
            Assert.Equal("0", img.Metadata["ivory.sg.mode"]);
            Assert.Equal("32", img.Metadata["ivory.sg.bpp"]);
        }
    }

    [Fact]
    public async Task DecodesCrgbMode1_PlanarRle24And32Bit()
    {
        // Row width 70 forces 2-byte extended count (0x40 | hi, lo).
        const int w = 70;
        var stream24 = new List<byte>();
        // B plane: 2-byte repeat of 0x11 for 70 pixels.
        stream24.AddRange([0xC0, 70, 0x11]);
        // G plane: 1-byte repeat of 0x22 for 63 pixels + literal run of 7 bytes.
        stream24.AddRange([0x80 | 63, 0x22, 7, 1, 2, 3, 4, 5, 6, 7]);
        // R plane: 2-byte literal run of 70 bytes (all 0x33 except last 0x99).
        stream24.AddRange([0x40, 70]);
        for (int i = 0; i < 69; i++) stream24.Add(0x33);
        stream24.Add(0x99);

        using (var src24 = new MemoryBinarySource(BuildCrgb(1, w, 1, 24, stream24.ToArray())))
        {
            var res = await _decoder.DecodeAsync("v1_24.sg", src24, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(w, img.Width);
            Assert.Equal(new byte[] { 0x33, 0x22, 0x11, 0xFF }, img.Pixels.AsSpan(0, 4).ToArray());
            Assert.Equal(new byte[] { 0x33, 1, 0x11, 0xFF }, img.Pixels.AsSpan(63 * 4, 4).ToArray());
            Assert.Equal(new byte[] { 0x99, 7, 0x11, 0xFF }, img.Pixels.AsSpan(69 * 4, 4).ToArray());
        }

        byte[] stream32 =
        [
            0x82, 0xAA,
            0x82, 0xBB,
            0x02, 0xCC, 0xDD,
            0x82, 0x77
        ];
        using (var src32 = new MemoryBinarySource(BuildCrgb(1, 2, 1, 32, stream32)))
        {
            var res = await _decoder.DecodeAsync("v1_32.sg", src32, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(new byte[] { 0xCC, 0xBB, 0xAA, 0x77, 0xDD, 0xBB, 0xAA, 0x77 }, img.Pixels);
        }
    }

    [Fact]
    public async Task DecodesCrgbMode2_Indexed24Bit()
    {
        const int w = 66;
        const int h = 2;
        var payload = new List<byte>();
        var palette = new byte[256 * 4];
        // Entry 1: B=10, G=20, R=30, X=99 (ignored)
        palette[4] = 10; palette[5] = 20; palette[6] = 30; palette[7] = 99;
        // Entry 2: B=40, G=50, R=60
        palette[8] = 40; palette[9] = 50; palette[10] = 60;
        payload.AddRange(palette);

        // Row 0: extended repeat (count=66, index=1). ctl=(66&0x3F)<<2 | 2 | 1 = 0x0B, ext=66>>6 = 1
        byte[] row0 = [0x0B, 0x01, 0x01];
        // Row 1: zero-count no-op (ctl=0), repeat 64 (ctl=2, ext=1 | 1 => 3,1,index=2), literal 2 (ctl=2<<2=8, 1, 2)
        byte[] row1 = [0x00, 0x03, 0x01, 0x02, 0x08, 0x01, 0x02];

        payload.AddRange(I(0));
        payload.AddRange(I(row0.Length));
        payload.AddRange(row0);
        payload.AddRange(row1);

        using var src = new MemoryBinarySource(BuildCrgb(2, w, h, 24, payload.ToArray()));
        var res = await _decoder.DecodeAsync("v2_idx.sg", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        var img = Assert.Single(res.Value.Images);
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels.AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 60, 50, 40, 255 }, img.Pixels.AsSpan(w * 4, 4).ToArray());
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels.AsSpan((w + 64) * 4, 4).ToArray());
        Assert.Equal(new byte[] { 60, 50, 40, 255 }, img.Pixels.AsSpan((w + 65) * 4, 4).ToArray());
    }

    [Fact]
    public async Task DecodesCrgbMode2_Alpha32BitLsbBitstream()
    {
        const int w = 5;
        const int h = 2;
        var palette = new byte[256 * 4];
        palette[4] = 10; palette[5] = 20; palette[6] = 30; palette[7] = 0xAA;
        palette[8] = 40; palette[9] = 50; palette[10] = 60; palette[11] = 0xBB;
        palette[12] = 70; palette[13] = 80; palette[14] = 90; palette[15] = 0xCC;

        // Row 0: zero-count padding (ctl=0, cnt=0), literal 2 pixels ((a=0,c=1), (a=1,c=2)),
        //        extended repeat 3 pixels (ctl=3, cnt10=3, a=8, c=3).
        var bw0 = new BitWriter();
        bw0.WriteBits(0, 2);
        bw0.WriteBits(0, 2);
        bw0.WriteBits(0, 2);
        bw0.WriteBits(2, 2);
        bw0.WriteBits(0, 4); bw0.WriteBits(1, 8);
        bw0.WriteBits(1, 4); bw0.WriteBits(2, 8);
        bw0.WriteBits(3, 2);
        bw0.WriteBits(3, 10);
        bw0.WriteBits(8, 4); bw0.WriteBits(3, 8);
        byte[] row0 = bw0.ToArray();

        // Row 1: short repeat 5 via 2-bit/10-bit (ctl=3, cnt10=5, a=15, c=1).
        var bw1 = new BitWriter();
        bw1.WriteBits(3, 2);
        bw1.WriteBits(5, 10);
        bw1.WriteBits(15, 4); bw1.WriteBits(1, 8);
        byte[] row1 = bw1.ToArray();

        var payload = new List<byte>();
        payload.AddRange(palette);
        payload.AddRange(I(0));
        payload.AddRange(I(row0.Length));
        payload.AddRange(row0);
        payload.AddRange(row1);

        using var src = new MemoryBinarySource(BuildCrgb(2, w, h, 32, payload.ToArray()));
        var res = await _decoder.DecodeAsync("v2_alpha.sg", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        var img = Assert.Single(res.Value.Images);
        Assert.Equal(new byte[] { 30, 20, 10, 0x00 }, img.Pixels.AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 60, 50, 40, 0x1F }, img.Pixels.AsSpan(4, 4).ToArray());
        Assert.Equal(new byte[] { 90, 80, 70, 0x8F }, img.Pixels.AsSpan(8, 4).ToArray());
        Assert.Equal(new byte[] { 90, 80, 70, 0x8F }, img.Pixels.AsSpan(16, 4).ToArray());
        Assert.Equal(new byte[] { 30, 20, 10, 0xFF }, img.Pixels.AsSpan(w * 4, 4).ToArray());
        Assert.Equal(new byte[] { 30, 20, 10, 0xFF }, img.Pixels.AsSpan((w + 4) * 4, 4).ToArray());
    }

    [Fact]
    public async Task DecodesCrgbMode3_RowIndexedRle24And32Bit()
    {
        const int w = 66;
        // 24-bit: row 0 uses extended repeat (66 px), row 1 uses literal (2) + repeat (64)
        byte[] r0_24 = [0xC0, 66, 1, 2, 3];
        byte[] r1_24 = [2, 10, 20, 30, 40, 50, 60, 0xC0, 64, 70, 80, 90];
        var p24 = new List<byte>();
        p24.AddRange(I(0));
        p24.AddRange(I(r0_24.Length));
        p24.AddRange(r0_24);
        p24.AddRange(r1_24);

        using (var src24 = new MemoryBinarySource(BuildCrgb(3, w, 2, 24, p24.ToArray())))
        {
            var res = await _decoder.DecodeAsync("v3_24.sg", src24, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(new byte[] { 3, 2, 1, 255 }, img.Pixels.AsSpan(0, 4).ToArray());
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels.AsSpan(w * 4, 4).ToArray());
            Assert.Equal(new byte[] { 60, 50, 40, 255 }, img.Pixels.AsSpan((w + 1) * 4, 4).ToArray());
            Assert.Equal(new byte[] { 90, 80, 70, 255 }, img.Pixels.AsSpan((w + 65) * 4, 4).ToArray());
        }

        byte[] r0_32 = [0x81, 0x10, 0x20, 0x30, 0x40, 0x01, 0x50, 0x60, 0x70, 0x80];
        var p32 = new List<byte>();
        p32.AddRange(I(0));
        p32.AddRange(I(0)); // row 1 reuses row 0 offset
        p32.AddRange(r0_32);

        using (var src32 = new MemoryBinarySource(BuildCrgb(3, 2, 2, 32, p32.ToArray())))
        {
            var res = await _decoder.DecodeAsync("v3_32.sg", src32, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            byte[] expectedRow = [0x30, 0x20, 0x10, 0x40, 0x70, 0x60, 0x50, 0x80];
            Assert.Equal(expectedRow, img.Pixels.AsSpan(0, 8).ToArray());
            Assert.Equal(expectedRow, img.Pixels.AsSpan(8, 8).ToArray());
        }
    }

    [Fact]
    public async Task DecodesCjpg_EncryptedAndUnencryptedJpeg()
    {
        using var bmp = new SKBitmap(new SKImageInfo(16, 12, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bmp.Erase(new SKColor(200, 40, 20));
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 100);
        byte[] jpeg = data.ToArray();
        // Ensure a non-4-byte-aligned payload length is exercised.
        if ((jpeg.Length & 3) == 0)
            jpeg = [.. jpeg, 0x00];

        foreach (uint key in new uint[] { 0u, 0x13579BDFu })
        {
            byte[] payload = EncryptPayload(jpeg, key);
            byte[] sg = BuildCjpg(16, 12, payload, key, offsetX: 4, offsetY: 6, canvasWidth: 32, canvasHeight: 24);
            using var src = new MemoryBinarySource(sg);
            var res = await _decoder.DecodeAsync("photo.sg", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var decoded = Assert.Single(res.Value.Images);
            Assert.Equal(16, decoded.Width);
            Assert.Equal(12, decoded.Height);
            Assert.Equal(4, decoded.OffsetX);
            Assert.Equal(6, decoded.OffsetY);
            Assert.Equal(32, decoded.CanvasWidth);
            Assert.Equal(24, decoded.CanvasHeight);
            Assert.Equal("cJPG", decoded.Metadata["ivory.sg.chunk"]);
            Assert.InRange(decoded.Pixels[0], 190, 210);
            Assert.InRange(decoded.Pixels[1], 30, 50);
            Assert.InRange(decoded.Pixels[2], 10, 30);
            Assert.Equal(255, decoded.Pixels[3]);
        }
    }

    [Fact]
    public void MatchesByMagicWithoutSgExtensionAndHonorsMaxProbeBytes()
    {
        byte[] sg = BuildCrgb(0, 1, 1, 24, [1, 2, 3]);
        using var src = new MemoryBinarySource(sg);
        Assert.True(_decoder.Probe("image.bin", src, Default.Limits).IsMatch);
        Assert.True(_decoder.Probe("noext", src, Default.Limits).IsMatch);
        Assert.False(_decoder.Probe("sample.sg", src, new ResourceLimits { MaxProbeBytes = 43 }).IsMatch);
    }

    [Fact]
    public async Task RejectsMalformedTruncatedAndOverflowPayloads()
    {
        // Wrong JPEG key -> invalid decrypted SOI
        using (var wrongKey = new MemoryBinarySource(BuildCjpg(2, 2, [0x01, 0x02, 0x03, 0x04, 0x05], 0xAABBCCDDu)))
        {
            var res = await _decoder.DecodeAsync("bad.sg", wrongKey, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Negative row offset (v3)
        using (var negOff = new MemoryBinarySource(BuildCrgb(3, 1, 1, 24, I(-1))))
        {
            var res = await _decoder.DecodeAsync("neg.sg", negOff, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // RLE count exceeds row width (v1)
        using (var ovf1 = new MemoryBinarySource(BuildCrgb(1, 2, 1, 24, [0x83, 0x11])))
        {
            var res = await _decoder.DecodeAsync("ovf1.sg", ovf1, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // RLE count exceeds row width (v3)
        using (var ovf3 = new MemoryBinarySource(BuildCrgb(3, 2, 1, 24, [.. I(0), 0x83, 1, 2, 3])))
        {
            var res = await _decoder.DecodeAsync("ovf3.sg", ovf3, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Truncated v2Alpha bitstream
        using (var truncV2a = new MemoryBinarySource(BuildCrgb(2, 2, 1, 32, [.. new byte[1024], .. I(0), 0x00])))
        {
            var res = await _decoder.DecodeAsync("trunc.sg", truncV2a, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error?.Code);
        }

        // Unsupported mode 4 and bpp 16 fail probe/decode
        using (var badMode = new MemoryBinarySource(BuildCrgb(4, 1, 1, 24, [1, 2, 3])))
        {
            Assert.False(_decoder.Probe("badmode.sg", badMode, Default.Limits).IsMatch);
            Assert.False((await _decoder.DecodeAsync("badmode.sg", badMode, Default)).IsSuccess);
        }
        using (var badBpp = new MemoryBinarySource(BuildCrgb(0, 1, 1, 16, [1, 2])))
        {
            Assert.False(_decoder.Probe("badbpp.sg", badBpp, Default.Limits).IsMatch);
            Assert.False((await _decoder.DecodeAsync("badbpp.sg", badBpp, Default)).IsSuccess);
        }

        // MaxImageDimension limit exceeded
        using (var tooWide = new MemoryBinarySource(BuildCrgb(0, 100, 1, 24, new byte[300])))
        {
            var limited = new OperationContext { Limits = new ResourceLimits { MaxImageDimension = 50 } };
            var res = await _decoder.DecodeAsync("wide.sg", tooWide, limited);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error?.Code);
        }
    }
}
