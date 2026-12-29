using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class CadathKgfImageDecoderTests
{
    private static byte[] BuildBaseHeader(int width, int height, int bpp, int mode, byte[] payload)
    {
        byte[] buf = new byte[28 + payload.Length];
        "KGF\0"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), (uint)mode);
        payload.CopyTo(buf.AsSpan(28));
        return buf;
    }

    private static byte[] BuildExtendedHeader(int width, int height, int bpp, int mode, uint e0, uint e1, uint e2, byte[] payload)
    {
        byte[] buf = new byte[40 + payload.Length];
        "KGF\0"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), (uint)mode);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), e0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), e1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), e2);
        payload.CopyTo(buf.AsSpan(40));
        return buf;
    }

    private static byte[] ToPlanarBgr(byte[] rgba, int width, int height, int channels)
    {
        int n = width * height;
        byte[] planar = new byte[n * channels];
        for (int i = 0; i < n; i++)
        {
            planar[i] = rgba[i * 4 + 2];          // B
            planar[n + i] = rgba[i * 4 + 1];      // G
            planar[n * 2 + i] = rgba[i * 4];      // R
            if (channels == 4)
            {
                planar[n * 3 + i] = rgba[i * 4 + 3]; // A
            }
        }

        return planar;
    }

    private static byte[] EncodeMaskBlock(ReadOnlySpan<byte> src, ref byte prev, out byte[] mask)
    {
        mask = new byte[(src.Length + 7) / 8];
        var emitted = new List<byte>(src.Length);
        byte acc = prev;

        for (int i = 0; i < src.Length; i++)
        {
            byte diff = (byte)(src[i] ^ acc);
            acc = src[i];
            if (diff == 0)
            {
                mask[i >> 3] |= (byte)(1 << (i & 7));
            }
            else
            {
                emitted.Add(diff);
            }
        }

        prev = acc;
        return emitted.ToArray();
    }

    private static byte[] EncodeMode5(byte[] rgba, int width, int height, int channels, bool appendEmptyTrailingBlock = false)
    {
        int n = width * height;
        byte[] planar = ToPlanarBgr(rgba, width, height, channels);
        byte[] filtered = new byte[planar.Length];
        byte[] prevRow = new byte[width];

        for (int ch = 0; ch < channels; ch++)
        {
            Array.Clear(prevRow);
            int baseOff = ch * n;
            for (int y = 0; y < height; y++)
            {
                int rowOff = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte val = planar[baseOff + rowOff + x];
                    filtered[baseOff + rowOff + x] = (byte)(val ^ prevRow[x]);
                    prevRow[x] = val;
                }
            }
        }

        var output = new List<byte>();
        byte metaPrev = 0;
        byte dataPrev = 0;

        for (int op = 0; op < filtered.Length; op += 512)
        {
            int take = Math.Min(512, filtered.Length - op);
            byte[] dataEmitted = EncodeMaskBlock(filtered.AsSpan(op, take), ref dataPrev, out byte[] rawDataMask);
            byte[] paddedDataMask = new byte[64];
            rawDataMask.CopyTo(paddedDataMask, 0);
            byte[] metaEmitted = EncodeMaskBlock(paddedDataMask, ref metaPrev, out byte[] metaMask);
            output.AddRange(metaMask);
            output.AddRange(metaEmitted);
            output.AddRange(dataEmitted);
        }

        if (appendEmptyTrailingBlock)
        {
            // Mirrors the native encoder writing a 9-byte empty trailing block on exact 512-byte multiples.
            output.AddRange([0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x0C]);
        }

        return output.ToArray();
    }

    private static (byte[] Flags, byte[] Data, uint BitCount) EncodeMode2Rle(byte[] planar)
    {
        var flags = new List<byte>();
        var data = new List<byte>();
        uint bitCount = 0;
        int pos = 0;

        void WriteBit(bool isRun)
        {
            int byteIdx = (int)(bitCount >> 3);
            if (byteIdx >= flags.Count)
            {
                flags.Add(0);
            }

            if (isRun)
            {
                flags[byteIdx] |= (byte)(1 << (int)(bitCount & 7));
            }

            bitCount++;
        }

        while (pos < planar.Length)
        {
            int run = 1;
            while (pos + run < planar.Length && planar[pos + run] == planar[pos] && run < 258)
            {
                run++;
            }

            if (run >= 3)
            {
                WriteBit(true);
                data.Add(planar[pos]);
                data.Add((byte)(run - 3));
                pos += run;
            }
            else
            {
                WriteBit(false);
                data.Add(planar[pos++]);
            }
        }

        return (flags.ToArray(), data.ToArray(), bitCount);
    }

    [Fact]
    public async Task CadathKgf_DecodesMode0AndMode1For24And32BppAndExtensionless()
    {
        var decoder = new CadathKgfImageDecoder();
        // Top-down 2x2: (R,G,B,A)
        byte[] expected32 =
        [
            255, 0, 0, 128,     0, 255, 0, 255,
            0, 0, 255, 0,       12, 34, 56, 200
        ];
        byte[] expected24 =
        [
            255, 0, 0, 255,     0, 255, 0, 255,
            0, 0, 255, 255,     12, 34, 56, 255
        ];

        byte[] inter32 =
        [
            0, 0, 255, 128,     0, 255, 0, 255,
            255, 0, 0, 0,       56, 34, 12, 200
        ];
        byte[] inter24 =
        [
            0, 0, 255,          0, 255, 0,
            255, 0, 0,          56, 34, 12
        ];

        using (var src = new MemoryBinarySource(BuildBaseHeader(2, 2, 32, 0, inter32)))
        {
            Assert.True(decoder.Probe("no_extension", src, Default.Limits).IsMatch);
            var res = await decoder.DecodeAsync("no_extension", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expected32, set.Images[0].Pixels);
            Assert.Equal("0", set.Metadata["kgf.mode"]);
            Assert.Equal("32", set.Metadata["kgf.bpp"]);
        }

        using (var src = new MemoryBinarySource(BuildBaseHeader(2, 2, 24, 0, inter24)))
        {
            var res = await decoder.DecodeAsync("raw24.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expected24, set.Images[0].Pixels);
        }

        using (var src = new MemoryBinarySource(BuildBaseHeader(2, 2, 32, 1, ToPlanarBgr(expected32, 2, 2, 4))))
        {
            var res = await decoder.DecodeAsync("planar32.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expected32, set.Images[0].Pixels);
            Assert.Equal("1", set.Metadata["kgf.mode"]);
        }

        using (var src = new MemoryBinarySource(BuildBaseHeader(2, 2, 24, 1, ToPlanarBgr(expected24, 2, 2, 3))))
        {
            var res = await decoder.DecodeAsync("planar24.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(expected24, set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task CadathKgf_DecodesMode2BitmaskRlePlanar()
    {
        var decoder = new CadathKgfImageDecoder();
        const int w = 4, h = 2;
        byte[] rgba32 = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            rgba32[i * 4] = i < 5 ? (byte)200 : (byte)(i * 20);
            rgba32[i * 4 + 1] = 100;
            rgba32[i * 4 + 2] = i % 2 == 0 ? (byte)50 : (byte)51;
            rgba32[i * 4 + 3] = 222;
        }

        byte[] planar32 = ToPlanarBgr(rgba32, w, h, 4);
        var (flags32, data32, bits32) = EncodeMode2Rle(planar32);
        using (var src = new MemoryBinarySource(BuildExtendedHeader(w, h, 32, 2, bits32, (uint)flags32.Length, (uint)data32.Length, [.. flags32, .. data32])))
        {
            var res = await decoder.DecodeAsync("rle32.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(rgba32, set.Images[0].Pixels);
            Assert.Equal("2", set.Metadata["kgf.mode"]);
        }

        byte[] rgba24 = (byte[])rgba32.Clone();
        for (int i = 3; i < rgba24.Length; i += 4)
        {
            rgba24[i] = 255;
        }

        byte[] planar24 = ToPlanarBgr(rgba24, w, h, 3);
        var (flags24, data24, bits24) = EncodeMode2Rle(planar24);
        using (var src = new MemoryBinarySource(BuildExtendedHeader(w, h, 24, 2, bits24, (uint)flags24.Length, (uint)data24.Length, [.. flags24, .. data24])))
        {
            var res = await decoder.DecodeAsync("rle24.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(rgba24, set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task CadathKgf_DecodesMode5SinglePartialBlockMultiBlockAndExact512Multiple()
    {
        var decoder = new CadathKgfImageDecoder();

        // 1. Single tiny 1x1 32bpp partial block (< 512 bytes).
        byte[] tiny = [12, 34, 56, 78];
        byte[] tinyPacked = EncodeMode5(tiny, 1, 1, 4);
        using (var src = new MemoryBinarySource(BuildExtendedHeader(1, 1, 32, 5, 0, 0, (uint)tinyPacked.Length, tinyPacked)))
        {
            var res = await decoder.DecodeAsync("tiny.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(tiny, set.Images[0].Pixels);
            Assert.Equal("5", set.Metadata["kgf.mode"]);
        }

        // 2. Multi-block non-512-multiple 32bpp (20x10x4 = 800 bytes).
        const int mw = 20, mh = 10;
        byte[] multi = new byte[mw * mh * 4];
        for (int i = 0; i < multi.Length; i++)
        {
            multi[i] = (byte)((i * 19 + i / 40) & 0xFF);
        }

        byte[] multiPacked = EncodeMode5(multi, mw, mh, 4);
        using (var src = new MemoryBinarySource(BuildExtendedHeader(mw, mh, 32, 5, 0, 0, (uint)multiPacked.Length, multiPacked)))
        {
            var res = await decoder.DecodeAsync("multi.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(multi, set.Images[0].Pixels);
        }

        // 3. Exact 512-multiple 24bpp (32x16x3 = 1536 = 3 * 512 bytes) with trailing empty 9-byte block.
        const int ew = 32, eh = 16;
        byte[] exact = new byte[ew * eh * 4];
        for (int i = 0; i < ew * eh; i++)
        {
            exact[i * 4] = (byte)((i * 7) & 0xFF);
            exact[i * 4 + 1] = (byte)((i / ew) * 15);
            exact[i * 4 + 2] = (byte)(((i % ew) ^ (i / ew)) * 8);
            exact[i * 4 + 3] = 255;
        }

        byte[] exactPacked = EncodeMode5(exact, ew, eh, 3, appendEmptyTrailingBlock: true);
        using (var src = new MemoryBinarySource(BuildExtendedHeader(ew, eh, 24, 5, 0, 0, (uint)exactPacked.Length, exactPacked)))
        {
            var res = await decoder.DecodeAsync("exact512.kgf", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(exact, set.Images[0].Pixels);
            Assert.Equal("5", set.Metadata["kgf.mode"]);
            Assert.Equal("24", set.Metadata["kgf.bpp"]);
        }
    }

    [Fact]
    public async Task CadathKgf_RejectsInvalidHeadersAndTruncation()
    {
        var decoder = new CadathKgfImageDecoder();
        byte[] valid0 = BuildBaseHeader(1, 1, 24, 0, [1, 2, 3]);
        byte[] valid5 = BuildExtendedHeader(1, 1, 32, 5, 0, 0, 9, [0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01]);

        using (var src = new MemoryBinarySource(valid0))
        {
            Assert.False(decoder.Probe("a.kgf", src, new ResourceLimits { MaxProbeBytes = 27 }).IsMatch);
        }

        using (var src = new MemoryBinarySource(valid5))
        {
            Assert.False(decoder.Probe("a.kgf", src, new ResourceLimits { MaxProbeBytes = 39 }).IsMatch);
        }

        // Unsupported bpp (8, 16), unsupported modes (3, 4, 6), zero dimensions.
        using (var src = new MemoryBinarySource(BuildBaseHeader(1, 1, 16, 0, new byte[8])))
            Assert.False(decoder.Probe("b16.kgf", src, Default.Limits).IsMatch);
        using (var src = new MemoryBinarySource(BuildBaseHeader(1, 1, 8, 0, new byte[8])))
            Assert.False(decoder.Probe("b8.kgf", src, Default.Limits).IsMatch);
        using (var src = new MemoryBinarySource(BuildBaseHeader(1, 1, 24, 3, new byte[16])))
            Assert.False(decoder.Probe("m3.kgf", src, Default.Limits).IsMatch);
        using (var src = new MemoryBinarySource(BuildBaseHeader(1, 1, 24, 4, new byte[16])))
            Assert.False(decoder.Probe("m4.kgf", src, Default.Limits).IsMatch);
        using (var src = new MemoryBinarySource(BuildBaseHeader(1, 1, 24, 6, new byte[16])))
            Assert.False(decoder.Probe("m6.kgf", src, Default.Limits).IsMatch);
        using (var src = new MemoryBinarySource(BuildBaseHeader(0, 1, 24, 0, [1, 2, 3])))
            Assert.False(decoder.Probe("w0.kgf", src, Default.Limits).IsMatch);

        // Truncated mode 0, 2, and 5 payloads.
        using (var src = new MemoryBinarySource(valid0.AsMemory(0, valid0.Length - 1)))
            Assert.False(decoder.Probe("t0.kgf", src, Default.Limits).IsMatch);
        using (var src = new MemoryBinarySource(valid5.AsMemory(0, valid5.Length - 1)))
            Assert.False(decoder.Probe("t5.kgf", src, Default.Limits).IsMatch);

        // Mode 2 RLE overflow (run = 0 + 3 = 3 into 3-byte image with extra literal).
        byte[] rleOverflow = BuildExtendedHeader(1, 1, 24, 2, 2, 1, 3, [0x01, 0xAA, 0x00, 0xBB]);
        using (var src = new MemoryBinarySource(rleOverflow))
        {
            var res = await decoder.DecodeAsync("ovf.kgf", src, Default);
            Assert.False(res.IsSuccess);
        }

        // Mode 2 RLE short output (only 2 bytes for 3-byte image).
        byte[] rleShort = BuildExtendedHeader(1, 1, 24, 2, 2, 1, 2, [0x00, 0xAA, 0xBB]);
        using (var src = new MemoryBinarySource(rleShort))
        {
            var res = await decoder.DecodeAsync("short.kgf", src, Default);
            Assert.False(res.IsSuccess);
        }
    }

    [Fact]
    public async Task CadathKgf_EnforcesMemoryAndImageDimensionLimits()
    {
        var decoder = new CadathKgfImageDecoder();
        byte[] valid = BuildBaseHeader(2, 2, 24, 0, new byte[12]);

        using (var src = new MemoryBinarySource(valid))
        {
            Assert.False(decoder.Probe("big.kgf", src, new ResourceLimits { MaxImageDimension = 1 }).IsMatch);

            var decLimit = await decoder.DecodeAsync("big.kgf", src, new OperationContext { Limits = new() { MaxDecodedImageBytes = 8 } });
            Assert.False(decLimit.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, decLimit.Error!.Code);

            var memLimit = await decoder.DecodeAsync("big.kgf", src, new OperationContext { Limits = new() { MaxMemoryCacheBytes = 8 } });
            Assert.False(memLimit.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, memLimit.Error!.Code);
        }
    }
}
