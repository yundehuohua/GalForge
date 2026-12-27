using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class MediaDecodersWave2Tests
{
    private sealed class MapCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            if (files.TryGetValue(referencePath, out byte[]? data))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            }

            return ValueTask.FromResult(
                Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, $"Missing {referencePath}.", referencePath));
        }
    }

    private sealed class LsbBitWriter
    {
        private readonly List<byte> _bytes = [];
        private uint _buffer;
        private int _bitCount;

        public void WriteBits(int value, int count)
        {
            _buffer |= ((uint)value & ((1u << count) - 1u)) << _bitCount;
            _bitCount += count;
            while (_bitCount >= 8)
            {
                _bytes.Add((byte)(_buffer & 0xFF));
                _buffer >>= 8;
                _bitCount -= 8;
            }
        }

        public byte[] ToArray()
        {
            if (_bitCount > 0)
            {
                _bytes.Add((byte)(_buffer & 0xFF));
                _buffer = 0;
                _bitCount = 0;
            }

            return [.. _bytes];
        }
    }

    private static byte[] BuildNwaHeader(
        ushort channels,
        ushort bps,
        uint sampleRate,
        int compLevel,
        int useRle,
        int blockCount,
        int dataSize,
        int packedSize,
        int sampleCount,
        int blockSize,
        int finalBlockSize)
    {
        byte[] header = new byte[0x2C];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x00, 2), channels);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x02, 2), bps);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x04, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x08, 4), compLevel);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x0C, 4), useRle);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x10, 4), blockCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x14, 4), dataSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x18, 4), packedSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x1C, 4), sampleCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x20, 4), blockSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x24, 4), finalBlockSize);
        return header;
    }

    private static byte[] PackGeLzLiterals(byte[] payload)
    {
        List<byte> chunks = [];
        int pos = 0;
        while (pos < payload.Length)
        {
            int count = Math.Min(255, payload.Length - pos);
            chunks.Add((byte)count);
            chunks.AddRange(payload.AsSpan(pos, count).ToArray());
            pos += count;
        }

        // Group up to 8 literal chunks per 0x00 control byte.
        List<byte> output = [];
        int idx = 0;
        int chunkCount = 0;
        while (idx < chunks.Count)
        {
            if (chunkCount % 8 == 0)
            {
                output.Add(0x00);
            }

            int len = chunks[idx];
            output.Add((byte)len);
            output.AddRange(chunks.Skip(idx + 1).Take(len));
            idx += 1 + len;
            chunkCount++;
        }

        return [.. output];
    }

    private static byte[] BuildPgdGe(int offsetX, int offsetY, uint width, uint height, ushort method, byte[] unpacked)
    {
        byte[] packed = PackGeLzLiterals(unpacked);
        byte[] file = new byte[0x28 + packed.Length];
        "GE \0"u8.CopyTo(file.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x04, 4), offsetX);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x08, 4), offsetY);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x0C, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x10, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x1C, 2), method);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x20, 4), unpacked.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x24, 4), packed.Length);
        packed.CopyTo(file.AsSpan(0x28));
        return file;
    }

    private static byte[] BuildPgd3(ushort offsetX, ushort offsetY, ushort width, ushort height, ushort bpp, string baseName, byte[] unpacked)
    {
        byte[] packed = PackGeLzLiterals(unpacked);
        byte[] file = new byte[0x38 + packed.Length];
        "PGD3"u8.CopyTo(file.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x04, 2), offsetX);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x06, 2), offsetY);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x08, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x0A, 2), height);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x0C, 2), bpp);
        Encoding.ASCII.GetBytes(baseName).CopyTo(file.AsSpan(0x0E));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x30, 4), unpacked.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x34, 4), packed.Length);
        packed.CopyTo(file.AsSpan(0x38));
        return file;
    }

    private static byte[] BuildMajiroHeader(string tag, uint width, uint height, uint dataSize)
    {
        byte[] header = new byte[0x14];
        new byte[] { 0x98, 0x5A, 0x92, 0x9A }.CopyTo(header.AsSpan(0, 4));
        Encoding.ASCII.GetBytes(tag).CopyTo(header.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), dataSize);
        return header;
    }

    [Fact]
    public async Task RealLiveNwaUncompressedPcmDecodesToExactWav()
    {
        short[] samples = [100, -100, 1234, -5678, short.MaxValue, short.MinValue, 0, 42];
        byte[] pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), samples[i]);
        }

        byte[] nwa = [.. BuildNwaHeader(2, 16, 44100, -1, 0, 0, pcm.Length, 0x2C + pcm.Length, samples.Length, 0, 0), .. pcm];
        var decoder = new RealLiveNwaAudioDecoder();
        using var src = new MemoryBinarySource(nwa);

        var probe = decoder.Probe("bgm01.nwa", src, Default.Limits);
        Assert.True(probe.IsMatch);
        Assert.Equal("pcm", probe.VariantHint);

        var decoded = await decoder.DecodeAsync("bgm01.nwa", src, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Equal("wav", decoded.Value.ContainerFormat);
        Assert.Equal(".wav", decoded.Value.SuggestedExtension);
        Assert.Equal(44100, decoded.Value.SampleRate);
        Assert.Equal(2, decoded.Value.Channels);
        Assert.Equal(16, decoded.Value.BitsPerSample);

        byte[] wav = decoded.Value.Data;
        Assert.Equal(44 + pcm.Length, wav.Length);
        Assert.Equal("RIFF"u8.ToArray(), wav[0..4]);
        Assert.Equal((uint)(36 + pcm.Length), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)));
        Assert.Equal("WAVEfmt "u8.ToArray(), wav[8..16]);
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(16, 4)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.Equal(44100u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.Equal(176400u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(28, 4)));
        Assert.Equal((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(32, 2)));
        Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));
        Assert.Equal("data"u8.ToArray(), wav[36..40]);
        Assert.Equal((uint)pcm.Length, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4)));
        Assert.Equal(pcm, wav[44..]);

        using var truncated = new MemoryBinarySource(nwa.AsMemory(0, nwa.Length - 1));
        Assert.False(decoder.Probe("bgm01.nwa", truncated, Default.Limits).IsMatch);
        Assert.False((await decoder.DecodeAsync("bgm01.nwa", truncated, Default)).IsSuccess);

        var tightBudget = new OperationContext { Limits = new() { MaxMemoryCacheBytes = 44 } };
        var limited = await decoder.DecodeAsync("bgm01.nwa", src, tightBudget);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, limited.Error!.Code);
    }

    [Fact]
    public async Task RealLiveNwaCompressedLevel0WithRleDecodesExactSamples()
    {
        // Block 0 (initial 1000, 4 samples):
        //   ctl=1 val=+3 => 1000 + (3 << 3) = 1024
        //   ctl=0 rle=1 repeat=1 => 1024, then repeated => 1024
        //   ctl=7 reset=1 => 0
        var b0 = new LsbBitWriter();
        b0.WriteBits(1, 3);
        b0.WriteBits(3, 5);
        b0.WriteBits(0, 3);
        b0.WriteBits(1, 1);
        b0.WriteBits(1, 2);
        b0.WriteBits(7, 3);
        b0.WriteBits(1, 1);
        byte[] block0 = [.. BitConverter.GetBytes((short)1000), .. b0.ToArray()];

        // Block 1 (initial -500, 2 samples):
        //   ctl=2 val=(sign | 1) => -500 - (1 << 4) = -516
        //   ctl=0 rle=0 => -516
        var b1 = new LsbBitWriter();
        b1.WriteBits(2, 3);
        b1.WriteBits(0x10 | 1, 5);
        b1.WriteBits(0, 3);
        b1.WriteBits(0, 1);
        byte[] block1 = [.. BitConverter.GetBytes((short)-500), .. b1.ToArray()];

        uint off0 = 0x2C + 8;
        uint off1 = off0 + (uint)block0.Length;
        int totalLen = (int)off1 + block1.Length;
        byte[] header = BuildNwaHeader(1, 16, 22050, 0, 1, 2, 12, totalLen, 6, 4, 2);
        byte[] nwa = [.. header, .. BitConverter.GetBytes(off0), .. BitConverter.GetBytes(off1), .. block0, .. block1];

        var decoder = new RealLiveNwaAudioDecoder();
        using var src = new MemoryBinarySource(nwa);
        var probe = decoder.Probe("voice.nwa", src, Default.Limits);
        Assert.True(probe.IsMatch);
        Assert.Equal("comp:0+rle", probe.VariantHint);

        var decoded = await decoder.DecodeAsync("voice.nwa", src, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);

        short[] expected = [1024, 1024, 1024, 0, -516, -516];
        byte[] wav = decoded.Value.Data;
        Assert.Equal(44 + expected.Length * 2, wav.Length);
        short[] actual = Enumerable.Range(0, expected.Length)
            .Select(i => BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + i * 2, 2)))
            .ToArray();
        Assert.Equal(expected, actual);

        using var truncated = new MemoryBinarySource(nwa.AsMemory(0, nwa.Length - 1));
        Assert.False((await decoder.DecodeAsync("voice.nwa", truncated, Default)).IsSuccess);

        // Corrupt second offset past EOF.
        byte[] badOffset = (byte[])nwa.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badOffset.AsSpan(0x2C + 4, 4), (uint)nwa.Length + 10);
        using var badSrc = new MemoryBinarySource(badOffset);
        Assert.False(decoder.Probe("voice.nwa", badSrc, Default.Limits).IsMatch);
        Assert.False((await decoder.DecodeAsync("voice.nwa", badSrc, Default)).IsSuccess);
    }

    [Fact]
    public async Task RealLiveNwaCompressedLevel3Stereo8BitDecodesExactSamples()
    {
        // compLevel=3: for ctl 1..6, bits=6, shift=1+ctl, signBit=32.
        // Initial L=10, R=200.
        // s0 (L): ctl=1, val=2 => 10 + (2 << 2) = 18
        // s1 (R): ctl=1, val=32|1 => 200 - (1 << 2) = 196
        // s2 (L): ctl=0 => 18
        // s3 (R): ctl=7, reset=1 => 0
        var bits = new LsbBitWriter();
        bits.WriteBits(1, 3);
        bits.WriteBits(2, 6);
        bits.WriteBits(1, 3);
        bits.WriteBits(32 | 1, 6);
        bits.WriteBits(0, 3);
        bits.WriteBits(7, 3);
        bits.WriteBits(1, 1);
        byte[] block = [10, 200, .. bits.ToArray()];

        uint off0 = 0x2C + 4;
        byte[] header = BuildNwaHeader(2, 8, 16000, 3, 0, 1, 4, (int)off0 + block.Length, 4, 4, 0);
        byte[] nwa = [.. header, .. BitConverter.GetBytes(off0), .. block];

        var decoder = new RealLiveNwaAudioDecoder();
        using var src = new MemoryBinarySource(nwa);
        Assert.True(decoder.Probe("se.nwa", src, Default.Limits).IsMatch);
        var decoded = await decoder.DecodeAsync("se.nwa", src, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Equal(new byte[] { 18, 196, 18, 0 }, decoded.Value.Data[44..]);
    }

    [Fact]
    public void RealLiveNwaProbeRejectsInvalidHeadersAndExtension()
    {
        var decoder = new RealLiveNwaAudioDecoder();
        byte[] wrongExt = BuildNwaHeader(2, 16, 44100, -1, 0, 0, 4, 48, 2, 0, 0).Concat(new byte[4]).ToArray();
        using (var src = new MemoryBinarySource(wrongExt))
        {
            Assert.False(decoder.Probe("bgm.bin", src, Default.Limits).IsMatch);
        }

        byte[] badChannels = BuildNwaHeader(3, 16, 44100, -1, 0, 0, 6, 50, 3, 0, 0).Concat(new byte[6]).ToArray();
        using (var src = new MemoryBinarySource(badChannels))
        {
            Assert.False(decoder.Probe("bgm.nwa", src, Default.Limits).IsMatch);
        }

        byte[] badComp = BuildNwaHeader(2, 16, 44100, 6, 0, 1, 4, 52, 2, 2, 0).Concat(new byte[8]).ToArray();
        using (var src = new MemoryBinarySource(badComp))
        {
            Assert.False(decoder.Probe("bgm.nwa", src, Default.Limits).IsMatch);
        }
    }

    [Fact]
    public async Task SoftpalPgdGeMethod3DecodesBgraAndBgrAndEnforcesLimits()
    {
        // 2x2 32-bit BGRA:
        //   row0 (filter 1): (10,20,30,200), (15,10,40,255)
        //   row1 (filter 2): (12,22,32,180), (16,12,42,240)
        byte[] unpacked32 =
        [
            0, 0, 32, 0, 2, 0, 2, 0,
            1, 2,
            10, 20, 30, 200, 251, 10, 246, 201,
            254, 254, 254, 20, 255, 254, 254, 15
        ];
        byte[] pgd32 = BuildPgdGe(-3, 7, 2, 2, 3, unpacked32);
        var decoder = new SoftpalPgdImageDecoder();

        using (var src = new MemoryBinarySource(pgd32))
        {
            Assert.True(decoder.Probe("btn.pgd", src, Default.Limits).IsMatch);
            var res = await decoder.DecodeAsync("btn.pgd", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            var img = Assert.Single(set.Images);
            Assert.Equal((-3, 7), (img.OffsetX, img.OffsetY));
            Assert.Equal(
                new byte[] { 30, 20, 10, 200, 40, 10, 15, 255, 32, 22, 12, 180, 42, 12, 16, 240 },
                img.Pixels);

            var tight = new OperationContext { Limits = new() { MaxDecodedImageBytes = 3 } };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("btn.pgd", src, tight)).Error!.Code);
        }

        // 2x2 24-bit BGR using filter 1 on row 0 and filter 0 (average) on row 1.
        //   row0: (10,20,30), (20,40,60)
        //   row1: (30,50,70), (25,45,65) -> avg(row0[1], row1[0]) = ((20+30)/2, (40+50)/2, (60+70)/2) = (25,45,65), delta = 0
        byte[] unpacked24 =
        [
            0, 0, 24, 0, 2, 0, 2, 0,
            1, 0,
            10, 20, 30, 246, 236, 226,
            30, 50, 70, 0, 0, 0
        ];
        byte[] pgd24 = BuildPgdGe(0, 0, 2, 2, 3, unpacked24);
        using (var src = new MemoryBinarySource(pgd24))
        {
            var res = await decoder.DecodeAsync("bg.pgd", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(
                new byte[] { 30, 20, 10, 255, 60, 40, 20, 255, 70, 50, 30, 255, 65, 45, 25, 255 },
                set.Images[0].Pixels);
        }

        // Oversized dimensions must return ResourceLimitExceeded.
        byte[] oversized = (byte[])pgd32.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(0x0C, 4), 30001);
        using (var src = new MemoryBinarySource(oversized))
        {
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("huge.pgd", src, Default)).Error!.Code);
        }

        // Bad header and truncated stream must fail.
        using (var bad = new MemoryBinarySource("XXXX"u8.ToArray().Concat(new byte[40]).ToArray()))
        {
            Assert.False(decoder.Probe("bad.pgd", bad, Default.Limits).IsMatch);
            Assert.False((await decoder.DecodeAsync("bad.pgd", bad, Default)).IsSuccess);
        }

        using (var truncated = new MemoryBinarySource(pgd32.AsMemory(0, pgd32.Length - 1)))
        {
            Assert.False((await decoder.DecodeAsync("btn.pgd", truncated, Default)).IsSuccess);
        }
    }

    [Fact]
    public async Task SoftpalPgdGeMethod1AndMethod2DecodeExactPixels()
    {
        var decoder = new SoftpalPgdImageDecoder();

        // Method 1: 2x1 planar A, R, G, B.
        byte[] method1Data = [200, 128, 10, 20, 30, 40, 50, 60];
        using (var src = new MemoryBinarySource(BuildPgdGe(1, 2, 2, 1, 1, method1Data)))
        {
            var res = await decoder.DecodeAsync("m1.pgd", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(new byte[] { 10, 30, 50, 200, 20, 40, 60, 128 }, set.Images[0].Pixels);
        }

        // Method 2: 2x2 YUV with zero chroma -> grayscale RGBA with opaque alpha.
        byte[] method2Data = [0, 0, 10, 20, 30, 40];
        using (var src = new MemoryBinarySource(BuildPgdGe(0, 0, 2, 2, 2, method2Data)))
        {
            var res = await decoder.DecodeAsync("m2.pgd", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal(
                new byte[] { 10, 10, 10, 255, 20, 20, 20, 255, 30, 30, 30, 255, 40, 40, 40, 255 },
                set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task SoftpalPgd3IncrementalXorDecodesWithBaseAndReportsMissingCompanion()
    {
        byte[] baseUnpacked =
        [
            0, 0, 32, 0, 2, 0, 2, 0,
            1, 2,
            10, 20, 30, 200, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0
        ];
        byte[] basePgd = BuildPgdGe(0, 0, 2, 2, 3, baseUnpacked);

        // 1x1 32-bit XOR overlay at (1, 0): BGR(1,2,3), A=4 => RGBA(3,2,1,4)
        byte[] overlayUnpacked = [1, 1, 2, 3, 4];
        byte[] pgd3 = BuildPgd3(1, 0, 1, 1, 32, "base.pgd", overlayUnpacked);

        var decoder = new SoftpalPgdImageDecoder();
        using var src = new MemoryBinarySource(pgd3);
        Assert.True(decoder.Probe("diff.pgd", src, Default.Limits).IsMatch);

        var missing = await decoder.DecodeAsync("diff.pgd", src, Default);
        Assert.Equal(DiagnosticCode.MissingCompanion, missing.Error!.Code);

        var ctx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]> { ["base.pgd"] = basePgd }));
        var res = await decoder.DecodeAsync("diff.pgd", src, ctx);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal(
            new byte[]
            {
                30, 20, 10, 200,
                (byte)(30 ^ 3), (byte)(20 ^ 2), (byte)(10 ^ 1), (byte)(200 ^ 4),
                30, 20, 10, 200,
                30, 20, 10, 200
            },
            set.Images[0].Pixels);
    }

    [Fact]
    public async Task MajiroRctTc00DecodesWithAndWithoutMaskAndEnforcesLimits()
    {
        // 2x2 TC00:
        //   literal pixel 0: BGR(10, 20, 30)
        //   match code 0x80: shiftIndex=0 (-1 px), count=3 bytes -> copies BGR(10, 20, 30)
        //   literal break 0x01: 2 pixels -> BGR(40, 50, 60), BGR(70, 80, 90)
        byte[] rctData = [10, 20, 30, 0x80, 0x01, 40, 50, 60, 70, 80, 90];
        byte[] rct = [.. BuildMajiroHeader("TC00", 2, 2, (uint)rctData.Length), .. rctData];

        var decoder = new MajiroRctImageDecoder();
        using (var src = new MemoryBinarySource(rct))
        {
            Assert.True(decoder.Probe("a.rct", src, Default.Limits).IsMatch);
            var opaque = await decoder.DecodeAsync("a.rct", src, Default);
            Assert.True(opaque.IsSuccess, opaque.Error?.Message);
            using (var set = opaque.Value)
            {
                Assert.Equal(
                    new byte[] { 30, 20, 10, 255, 30, 20, 10, 255, 60, 50, 40, 255, 90, 80, 70, 255 },
                    set.Images[0].Pixels);
            }

            // Optional 2x2 8_00 mask (a_.rc8): inverted mean RGB alpha.
            byte[] maskPalette = new byte[0x300];
            maskPalette[3] = 255; maskPalette[4] = 255; maskPalette[5] = 255; // idx 1 => alpha 0
            maskPalette[6] = 60; maskPalette[7] = 90; maskPalette[8] = 120;    // idx 2 => alpha 165
            maskPalette[9] = 150; maskPalette[10] = 150; maskPalette[11] = 150; // idx 3 => alpha 105
            byte[] maskData = [0, 0x02, 1, 2, 3];
            byte[] mask = [.. BuildMajiroHeader("8_00", 2, 2, (uint)maskData.Length), .. maskPalette, .. maskData];

            var ctx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]> { ["a_.rc8"] = mask }));
            var masked = await decoder.DecodeAsync("a.rct", src, ctx);
            Assert.True(masked.IsSuccess, masked.Error?.Message);
            using (var set = masked.Value)
            {
                Assert.Equal(
                    new byte[] { 30, 20, 10, 255, 30, 20, 10, 0, 60, 50, 40, 165, 90, 80, 70, 105 },
                    set.Images[0].Pixels);
            }

            var tight = new OperationContext { Limits = new() { MaxDecodedImageBytes = 3 } };
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.rct", src, tight)).Error!.Code);
        }

        using var truncated = new MemoryBinarySource(rct.AsMemory(0, rct.Length - 1));
        Assert.False((await decoder.DecodeAsync("a.rct", truncated, Default)).IsSuccess);

        byte[] badMagic = (byte[])rct.Clone();
        badMagic[0] = 0x00;
        using var badSrc = new MemoryBinarySource(badMagic);
        Assert.False(decoder.Probe("a.rct", badSrc, Default.Limits).IsMatch);
        Assert.False((await decoder.DecodeAsync("a.rct", badSrc, Default)).IsSuccess);
    }

    [Fact]
    public async Task MajiroRctTc01OverlaysBaseFrameAndGracefullyIgnoresMissingBase()
    {
        byte[] baseData = [33, 22, 11, 0x00, 66, 55, 44];
        byte[] baseRct = [.. BuildMajiroHeader("TC00", 2, 1, (uint)baseData.Length), .. baseData];

        byte[] baseName = Encoding.ASCII.GetBytes("base.rct\0");
        byte[] overlayData = [0, 0, 255, 0x00, 99, 88, 77]; // pixel 0 is transparent key BGR(0,0,255)
        byte[] tc01 =
        [
            .. BuildMajiroHeader("TC01", 2, 1, (uint)overlayData.Length),
            .. BitConverter.GetBytes((ushort)baseName.Length),
            .. baseName,
            .. overlayData
        ];

        var decoder = new MajiroRctImageDecoder();
        using var src = new MemoryBinarySource(tc01);
        Assert.True(decoder.Probe("ov.rct", src, Default.Limits).IsMatch);

        var withoutBase = await decoder.DecodeAsync("ov.rct", src, Default);
        Assert.True(withoutBase.IsSuccess, withoutBase.Error?.Message);
        using (var set = withoutBase.Value)
        {
            Assert.Equal(new byte[] { 255, 0, 0, 255, 77, 88, 99, 255 }, set.Images[0].Pixels);
        }

        var ctx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]> { ["base.rct"] = baseRct }));
        var withBase = await decoder.DecodeAsync("ov.rct", src, ctx);
        Assert.True(withBase.IsSuccess, withBase.Error?.Message);
        using (var set = withBase.Value)
        {
            Assert.Equal(new byte[] { 11, 22, 33, 255, 77, 88, 99, 255 }, set.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task MajiroRc8DecodesExactPalettedPixelsAndRejectsTruncation()
    {
        byte[] palette = new byte[0x300];
        palette[0] = 12; palette[1] = 34; palette[2] = 56;
        palette[3] = 98; palette[4] = 76; palette[5] = 54;
        byte[] data = [0, 0x01, 1, 0];
        byte[] rc8 = [.. BuildMajiroHeader("8_00", 3, 1, (uint)data.Length), .. palette, .. data];

        var decoder = new MajiroRctImageDecoder();
        using var src = new MemoryBinarySource(rc8);
        Assert.True(decoder.Probe("pal.rc8", src, Default.Limits).IsMatch);

        var res = await decoder.DecodeAsync("pal.rc8", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal(new byte[] { 12, 34, 56, 255, 98, 76, 54, 255, 12, 34, 56, 255 }, set.Images[0].Pixels);

        using var truncated = new MemoryBinarySource(rc8.AsMemory(0, rc8.Length - 1));
        Assert.False((await decoder.DecodeAsync("pal.rc8", truncated, Default)).IsSuccess);
    }

    private sealed class CountingBinarySource(byte[] data) : IBinarySource
    {
        private readonly MemoryBinarySource _inner = new(data);
        public long TotalBytesRead { get; private set; }
        public long Length => _inner.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            int read = _inner.ReadAt(offset, destination);
            TotalBytesRead += read;
            return read;
        }

        public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            int read = await _inner.ReadAtAsync(offset, destination, cancellationToken).ConfigureAwait(false);
            TotalBytesRead += read;
            return read;
        }

        public IBinarySource Slice(long offset, long length) => _inner.Slice(offset, length);
        public Stream OpenRead() => _inner.OpenRead();
        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    [Fact]
    public void RealLiveNwaProbeRespectsMaxProbeBytes()
    {
        var decoder = new RealLiveNwaAudioDecoder();
        byte[] pcmNwa = [.. BuildNwaHeader(1, 16, 22050, -1, 0, 0, 4, 48, 2, 0, 0), 1, 0, 2, 0];

        using (var src = new CountingBinarySource(pcmNwa))
        {
            Assert.False(decoder.Probe("pcm.nwa", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 1, $"NWA read {src.TotalBytesRead} bytes with MaxProbeBytes=1.");
        }

        using (var src = new CountingBinarySource(pcmNwa))
        {
            Assert.True(decoder.Probe("pcm.nwa", src, new ResourceLimits { MaxProbeBytes = 44 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 44, $"NWA read {src.TotalBytesRead} bytes with MaxProbeBytes=44.");
        }

        byte[] compNwa = [.. BuildNwaHeader(1, 16, 22050, 0, 0, 2, 4, 0x2C + 8 + 6, 2, 1, 1),
            .. BitConverter.GetBytes(0x2Cu + 8u), .. BitConverter.GetBytes(0x2Cu + 11u),
            1, 0, 0, 2, 0, 0];
        using (var src = new CountingBinarySource(compNwa))
        {
            Assert.False(decoder.Probe("comp.nwa", src, new ResourceLimits { MaxProbeBytes = 44 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 44, $"NWA compressed read {src.TotalBytesRead} bytes with MaxProbeBytes=44.");
        }

        using (var src = new CountingBinarySource(compNwa))
        {
            Assert.False(decoder.Probe("comp.nwa", src, new ResourceLimits { MaxProbeBytes = 48 }).IsMatch);
            Assert.True(src.TotalBytesRead <= 48, $"NWA compressed read {src.TotalBytesRead} bytes with MaxProbeBytes=48.");
        }
    }

    [Fact]
    public async Task RealLiveNwaChunkedMultiBlockDecodeCrosses4096BlockBoundary()
    {
        const int blockCount = 4098;
        int tableEnd = 0x2C + blockCount * 4;
        byte[] nwa = new byte[tableEnd + blockCount * 3];
        BuildNwaHeader(1, 16, 22050, 0, 0, blockCount, blockCount * 2, nwa.Length, blockCount, 1, 0)
            .CopyTo(nwa.AsSpan(0, 0x2C));

        for (int i = 0; i < blockCount; i++)
        {
            int blockOff = tableEnd + i * 3;
            BinaryPrimitives.WriteUInt32LittleEndian(nwa.AsSpan(0x2C + i * 4, 4), (uint)blockOff);
            BinaryPrimitives.WriteInt16LittleEndian(nwa.AsSpan(blockOff, 2), (short)(i - 2000));
            nwa[blockOff + 2] = 0; // ctl=0 => keep initial sample
        }

        var decoder = new RealLiveNwaAudioDecoder();
        using var src = new MemoryBinarySource(nwa);
        var decoded = await decoder.DecodeAsync("manyblocks.nwa", src, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        byte[] wav = decoded.Value.Data;
        Assert.Equal(44 + blockCount * 2, wav.Length);

        for (int i = 0; i < blockCount; i++)
        {
            short actual = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + i * 2, 2));
            Assert.Equal((short)(i - 2000), actual);
        }

        // Corrupt an offset in the second chunk (index 4097).
        byte[] bad = (byte[])nwa.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(0x2C + 4097 * 4, 4), (uint)nwa.Length + 4);
        using var badSrc = new MemoryBinarySource(bad);
        Assert.False((await decoder.DecodeAsync("bad.nwa", badSrc, Default)).IsSuccess);

        // Pre-cancelled token surfaces OperationCanceledException.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => decoder.DecodeAsync("cancel.nwa", src, new OperationContext { CancellationToken = cts.Token }).AsTask());
    }
}
