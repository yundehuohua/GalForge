using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class Fc01ImageDecoderTests
{
    private static byte RotR8(byte v, int n) => (byte)((v >> n) | (v << (8 - n)));

    private static byte[] FcEncrypt(byte[] plain, int length, byte key)
    {
        byte[] output = (byte[])plain.Clone();
        byte k = key;
        int rem = length;
        for (int i = 0; i < length; i++)
        {
            output[i] = RotR8((byte)(plain[i] ^ k), 1);
            k = unchecked((byte)(k + rem));
            rem--;
        }
        return output;
    }

    private static byte[] EncodeLzssLiterals(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        int i = 0;
        while (i < data.Length)
        {
            int count = Math.Min(8, data.Length - i);
            byte ctl = (byte)((1 << count) - 1);
            ms.WriteByte(ctl);
            ms.Write(data.Slice(i, count));
            i += count;
        }
        return ms.ToArray();
    }

    private static byte[] EncodeLzssWithMatches(ReadOnlySpan<byte> data)
    {
        // Use a simple greedy match encoder compatible with FC01 4 KB ring buffer (init pos 0xFEE).
        byte[] ring = new byte[0x1000];
        int ringPos = 0xFEE;
        using var ms = new MemoryStream();
        int src = 0;
        while (src < data.Length)
        {
            byte ctl = 0;
            using var chunk = new MemoryStream();
            for (int bit = 0; bit < 8 && src < data.Length; bit++)
            {
                int bestLen = 0, bestOff = 0;
                int maxLen = Math.Min(18, data.Length - src);
                if (maxLen >= 3)
                {
                    for (int dist = 1; dist <= 64 && dist <= src; dist++)
                    {
                        int off = (ringPos - dist) & 0xFFF;
                        int len = 0;
                        while (len < maxLen && ring[(off + len) & 0xFFF] == data[src + len])
                            len++;
                        if (len > bestLen)
                        {
                            bestLen = len;
                            bestOff = off;
                        }
                    }
                }
                if (bestLen >= 3)
                {
                    ushort token = (ushort)((bestOff & 0xFFF) | ((bestLen - 3) << 12));
                    chunk.WriteByte((byte)(token & 0xFF));
                    chunk.WriteByte((byte)(token >> 8));
                    for (int k = 0; k < bestLen; k++)
                    {
                        byte b = data[src++];
                        ring[ringPos] = b;
                        ringPos = (ringPos + 1) & 0xFFF;
                    }
                }
                else
                {
                    ctl |= (byte)(1 << bit);
                    byte b = data[src++];
                    chunk.WriteByte(b);
                    ring[ringPos] = b;
                    ringPos = (ringPos + 1) & 0xFFF;
                }
            }
            ms.WriteByte(ctl);
            chunk.WriteTo(ms);
        }
        return ms.ToArray();
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _current;
        private int _count;

        public void WriteBit(int bit)
        {
            _current = (_current << 1) | (bit & 1);
            _count++;
            if (_count == 8)
            {
                _bytes.Add((byte)_current);
                _current = 0;
                _count = 0;
            }
        }

        public byte[] ToArray()
        {
            if (_count > 0)
                _bytes.Add((byte)(_current << (8 - _count)));
            return _bytes.ToArray();
        }
    }

    private static byte[] BuildAcd(int width, int height, byte[] pctValues, int declaredUnpackedExtra = 0)
    {
        // pctValues holds 0 (transparent), 100 (opaque), or 1..99 (variable-length 10 + 7 bits).
        var bw = new BitWriter();
        foreach (byte p in pctValues)
        {
            if (p == 0)
            {
                bw.WriteBit(0);
            }
            else if (p >= 100)
            {
                bw.WriteBit(1);
                bw.WriteBit(1);
            }
            else
            {
                bw.WriteBit(1);
                bw.WriteBit(0);
                for (int b = 6; b >= 0; b--)
                    bw.WriteBit((p >> b) & 1);
            }
        }
        byte[] bitBytes = bw.ToArray();
        byte[] packed = EncodeLzssLiterals(bitBytes);
        byte[] file = new byte[0x1C + packed.Length];
        "ACD 1.00"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(8, 4), 0x1C);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12, 4), packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16, 4), bitBytes.Length + declaredUnpackedExtra);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(20, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(24, 4), height);
        packed.CopyTo(file, 0x1C);
        return file;
    }

    private static byte[] BuildMcg101(int width, int height, int bpp, byte[] rawPixels, byte key, byte[]? palette = null,
        int offsetX = 0, int offsetY = 0)
    {
        byte[] compressed = EncodeLzssWithMatches(rawPixels);
        byte[] payloadWithPad = [.. compressed, 0x00]; // 1 trailing byte as in MCG 1.01
        if (key != 0)
            payloadWithPad = FcEncrypt(payloadWithPad, payloadWithPad.Length - 1, key);

        int headerSize = 0x40;
        int palLen = bpp == 8 ? 0x400 : 0;
        int total = headerSize + palLen + payloadWithPad.Length;
        byte[] file = new byte[total];
        "MCG 1.01"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x10, 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x14, 4), offsetX);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x18, 4), offsetY);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x1C, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x20, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x24, 4), bpp);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x38, 4), total);
        palette?.CopyTo(file, headerSize);
        payloadWithPad.CopyTo(file, headerSize + palLen);
        return file;
    }

    private static byte[] EncodeRangePlane(byte[] plane, byte key)
    {
        // Build simple valid frequency table where every symbol appearing in plane gets count 1..255 summing to <= 0x10000.
        int[] counts = new int[256];
        foreach (byte v in plane)
            counts[v]++;

        byte[] freqTable = new byte[256];
        int total = 0;
        ushort[] start = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] > 0)
                freqTable[i] = (byte)Math.Clamp(counts[i], 1, 255);
            total += freqTable[i];
        }
        // Keep total >= 256 so 32-bit ((range >> 8) * (0x10000 / total)) does not overflow.
        for (int i = 0; i < 256 && total < 256; i++)
        {
            int add = Math.Min(255 - freqTable[i], 256 - total);
            freqTable[i] = (byte)(freqTable[i] + add);
            total += add;
        }
        int running = 0;
        for (int i = 0; i < 256; i++)
        {
            start[i] = (ushort)running;
            running += freqTable[i];
        }

        // Standard range encoder matching Fc01Codec.TryRangeDecodePlane.
        uint d = ((uint)total - 1) >> 8;
        uint mask = 0xFFu;
        while (d > 0) { d >>= 1; mask = (mask << 1) | 1u; }
        uint scale = 0x10000u / (uint)total;

        uint low = 0, range = 0xFFFFFFFFu;
        var outBytes = new List<byte>();

        void ShiftOut()
        {
            outBytes.Add((byte)(low >> 24));
            low <<= 8;
        }

        foreach (byte sym in plane)
        {
            range = ((range >> 8) * scale) >> 8;
            low += start[sym] * range;
            range *= freqTable[sym];
            while (((range + low) ^ low) < 0x01000000u)
            {
                ShiftOut();
                range <<= 8;
            }
            while (range <= mask)
            {
                range = (~low & mask) << 8;
                ShiftOut();
            }
        }
        // Flush final 4 bytes so decoder's initial 32-bit window plus shifted bytes align exactly with the next plane.
        for (int i = 0; i < 4; i++)
            ShiftOut();

        // Encrypt frequency table with inverse of InitTable: c = RotR8(plain ^ k, 1); k -= i.
        byte[] encTable = new byte[256];
        byte k = key;
        for (int i = 0; i < 256; i++)
        {
            encTable[i] = key == 0 ? freqTable[i] : RotR8((byte)(freqTable[i] ^ k), 1);
            if (key != 0) k = unchecked((byte)(k - i));
        }

        return [.. encTable, .. outBytes];
    }

    private sealed class MemoryCompanionResolver(string fileName, byte[] data) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context) =>
            string.Equals(Path.GetFileName(referencePath), fileName, StringComparison.OrdinalIgnoreCase)
                ? ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)))
                : ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Not found."));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([fileName]);
    }

    [Fact]
    public async Task AcdDecodesBitStreamMaskAndHandlesOversizedUnpackedHeader()
    {
        byte[] acd = BuildAcd(4, 1, [0, 50, 100, 25], declaredUnpackedExtra: 512);
        var decoder = new Fc01AcdImageDecoder();
        using var src = new MemoryBinarySource(acd);

        Assert.True(decoder.Probe("mask.acd", src, Default.Limits).IsMatch);
        var res = await decoder.DecodeAsync("mask.acd", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        var img = Assert.Single(set.Images);
        Assert.Equal((4, 1), (img.Width, img.Height));
        Assert.Equal(0, img.Pixels[0]);
        Assert.Equal(255, img.Pixels[3]);
        byte expected50 = (byte)(((50u + 1u) * 0x28CCCCDu) >> 24);
        byte expected25 = (byte)(((25u + 1u) * 0x28CCCCDu) >> 24);
        Assert.Equal(expected50, img.Pixels[4]);
        Assert.Equal(255, img.Pixels[8]);
        Assert.Equal(expected25, img.Pixels[12]);

        // Truncated ACD is rejected.
        using var bad = new MemoryBinarySource(acd[..^2]);
        Assert.False(decoder.Probe("mask.acd", bad, Default.Limits).IsMatch);
        Assert.False((await decoder.DecodeAsync("mask.acd", bad, Default)).IsSuccess);
    }

    [Fact]
    public async Task McgAutoRecoversKeyForV101AndMergesCompanionAcdAlpha()
    {
        // 4x2 24bpp BGR image (stride 12, total 24 bytes).
        byte[] bgr24 = new byte[24];
        for (int i = 0; i < 8; i++)
        {
            bgr24[i * 3] = (byte)(i * 20);       // B
            bgr24[i * 3 + 1] = (byte)(100 + i);  // G
            bgr24[i * 3 + 2] = (byte)(200 - i);  // R
        }

        byte[] mcg24 = BuildMcg101(4, 2, 24, bgr24, key: 0x63, offsetX: 12, offsetY: 34);
        byte[] acdMask = BuildAcd(4, 2, [0, 50, 100, 100, 0, 100, 50, 0]);
        var decoder = new Fc01McgImageDecoder();

        // Auto-recovery without explicit key + companion .acd alpha merge.
        using (var src = new MemoryBinarySource(mcg24))
        {
            Assert.True(decoder.Probe("sprite.mcg", src, Default.Limits).IsMatch);
            var ctx = new OperationContext { CompanionResolver = new MemoryCompanionResolver("sprite.acd", acdMask) };
            var res = await decoder.DecodeAsync("sprite.mcg", src, ctx);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            var img = Assert.Single(set.Images);
            Assert.Equal((4, 2, 12, 34), (img.Width, img.Height, img.OffsetX, img.OffsetY));
            Assert.Equal("0x63", img.Metadata["mcg.key"]);
            Assert.Equal("sprite.acd", img.Metadata["mcg.alphaCompanion"]);
            Assert.Equal(200, img.Pixels[0]);
            Assert.Equal(100, img.Pixels[1]);
            Assert.Equal(0, img.Pixels[2]);
            Assert.Equal(0, img.Pixels[3]);
            Assert.Equal(255, img.Pixels[2 * 4 + 3]);
            Assert.Equal((byte)(((50u + 1u) * 0x28CCCCDu) >> 24), img.Pixels[1 * 4 + 3]);
        }

        // Wrong explicit key fails with ProtectedResource.
        using (var src = new MemoryBinarySource(mcg24))
        {
            var wrong = await decoder.DecodeAsync("sprite.mcg", src, With("fc01_key", "0x11"));
            Assert.False(wrong.IsSuccess);
            Assert.Equal(DiagnosticCode.ProtectedResource, wrong.Error!.Code);
        }

        // 8bpp indexed MCG 1.01 without companion stays opaque (use 16x8 so 1-byte key recovery is unambiguous).
        byte[] palette = new byte[0x400];
        palette[0] = 10; palette[1] = 20; palette[2] = 30;
        palette[4] = 40; palette[5] = 50; palette[6] = 60;
        byte[] idxPixels = new byte[16 * 8];
        for (int i = 0; i < idxPixels.Length; i++)
            idxPixels[i] = (byte)(i & 1);
        byte[] mcg8 = BuildMcg101(16, 8, 8, idxPixels, key: 0x37, palette: palette);
        using (var src = new MemoryBinarySource(mcg8))
        {
            var res = await decoder.DecodeAsync("panel.mcg", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            var img = Assert.Single(set.Images);
            Assert.Equal<byte[]>([30, 20, 10, 255, 60, 50, 40, 255], img.Pixels[..8]);
        }
    }

    [Fact]
    public async Task McgDecodesV200RangeCodedPlanesAndColorTransform()
    {
        // Construct a 2x2 image in V200 forward-transformed plane domain (all mid-gray neutral: 0x80).
        const int width = 2, height = 2;
        byte[] planeG = [0x80, 0x80, 0x80, 0x80];
        byte[] planeB = [0x80, 0x80, 0x80, 0x80];
        byte[] planeR = [0x80, 0x80, 0x80, 0x80];
        // V200 order is G (ch 1), B (ch 0), R (ch 2). Use two symbols in G to exercise multi-symbol range coding.
        planeG[0] = 0x70;
        planeG[2] = 0x70;

        byte key = 0x4B;
        byte[] payload = [.. EncodeRangePlane(planeG, key), .. EncodeRangePlane(planeB, key), .. EncodeRangePlane(planeR, key)];
        byte[] file = new byte[0x40 + payload.Length];
        "MCG 2.00"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x10, 4), 0x40);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x1C, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x20, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x24, 4), 24);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x38, 4), file.Length);
        payload.CopyTo(file, 0x40);

        var decoder = new Fc01McgImageDecoder();
        using var src = new MemoryBinarySource(file);
        Assert.True(decoder.Probe("cg.mcg", src, Default.Limits).IsMatch);
        var res = await decoder.DecodeAsync("cg.mcg", src, With("fc01_key", $"0x{key:X2}"));
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        var img = Assert.Single(set.Images);
        Assert.Equal((2, 2), (img.Width, img.Height));
        Assert.Equal(255, img.Pixels[3]);
    }

    [Fact]
    public async Task McaDecodesMultiFrameAnimationIncludingUncompressedFrames()
    {
        byte key = 0x5A;
        // Frame 0: uncompressed (method 0), 8x4 BGR24 (stride 24 -> 96 bytes) at offset (4, 2).
        byte[] raw0 = new byte[96];
        for (int i = 0; i < raw0.Length; i++) raw0[i] = (byte)(i + 1);
        raw0[0] = 10; raw0[1] = 20; raw0[2] = 30;
        byte[] payload0 = FcEncrypt(raw0, raw0.Length, key);

        // Frame 1: compressed (method 1), 8x4 BGR24 (stride 24 -> 96 bytes) at offset (0, 0).
        byte[] raw1 = new byte[96];
        for (int i = 0; i < raw1.Length; i++) raw1[i] = (byte)((i * 3) & 0x7F);
        raw1[0] = 40; raw1[1] = 50; raw1[2] = 60;
        byte[] lzss1 = EncodeLzssWithMatches(raw1);
        byte[] payload1 = FcEncrypt(lzss1, lzss1.Length, key);

        using var ms = new MemoryStream();
        ms.Write(new byte[0x30]);
        int tableOff = 0x30;
        int f0Off = tableOff + 8;
        int f1Off = f0Off + 0x20 + payload0.Length;
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(f0Off);
            bw.Write(f1Off);

            bw.Write(0); bw.Write(4); bw.Write(2); bw.Write(8); bw.Write(4); bw.Write(payload0.Length); bw.Write(raw0.Length); bw.Write(0);
            bw.Write(payload0);

            bw.Write(1); bw.Write(0); bw.Write(0); bw.Write(8); bw.Write(4); bw.Write(payload1.Length); bw.Write(raw1.Length); bw.Write(0);
            bw.Write(payload1);
        }
        byte[] mca = ms.ToArray();
        "MCA "u8.CopyTo(mca);
        BinaryPrimitives.WriteInt32LittleEndian(mca.AsSpan(0x10, 4), tableOff);
        BinaryPrimitives.WriteInt32LittleEndian(mca.AsSpan(0x14, 4), 24);
        BinaryPrimitives.WriteInt32LittleEndian(mca.AsSpan(0x20, 4), 2);

        var decoder = new Fc01McaImageDecoder();
        using var src = new MemoryBinarySource(mca);
        Assert.True(decoder.Probe("anim.mca", src, Default.Limits).IsMatch);
        var res = await decoder.DecodeAsync("anim.mca", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal(2, set.Images.Count);
        Assert.Equal((12, 6), (set.CanvasWidth, set.CanvasHeight));
        Assert.Equal("anim#0000", set.Images[0].Name);
        Assert.Equal((4, 2), (set.Images[0].OffsetX, set.Images[0].OffsetY));
        Assert.Equal<byte[]>([30, 20, 10, 255], set.Images[0].Pixels[..4]);
        Assert.Equal("anim#0001", set.Images[1].Name);
        Assert.Equal<byte[]>([60, 50, 40, 255], set.Images[1].Pixels[..4]);
        Assert.Equal($"0x{key:X2}", set.Metadata["mca.key"]);
    }

    [Fact]
    public async Task ClmAndWindowsCurDecodeCleanly()
    {
        // CLM 1.00 8bpp indexed (2x1).
        byte[] pal = new byte[0x400];
        pal[0] = 9; pal[1] = 8; pal[2] = 7;
        pal[4] = 3; pal[5] = 2; pal[6] = 1;
        byte[] packed = EncodeLzssLiterals([0, 1]);
        byte[] clm = new byte[0x40 + 0x400 + packed.Length];
        "CLM 1.00"u8.CopyTo(clm);
        BinaryPrimitives.WriteInt32LittleEndian(clm.AsSpan(0x10, 4), 0x40);
        BinaryPrimitives.WriteInt32LittleEndian(clm.AsSpan(0x1C, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(clm.AsSpan(0x20, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(clm.AsSpan(0x24, 4), 8);
        BinaryPrimitives.WriteInt32LittleEndian(clm.AsSpan(0x28, 4), 2);
        pal.CopyTo(clm, 0x40);
        packed.CopyTo(clm, 0x440);

        var clmDecoder = new Fc01ClmImageDecoder();
        using (var src = new MemoryBinarySource(clm))
        {
            Assert.True(clmDecoder.Probe("map.clm", src, Default.Limits).IsMatch);
            var res = await clmDecoder.DecodeAsync("map.clm", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            Assert.Equal<byte[]>([7, 8, 9, 255, 1, 2, 3, 255], Assert.Single(set.Images).Pixels);
        }

        // Synthetic Windows .cur (resource type = 2) with 1x1 32bpp DIB frame and hotspot (5, 7).
        byte[] dib = new byte[40 + 4 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), 2); // XOR + AND mask height
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);
        dib[40] = 30; dib[41] = 20; dib[42] = 10; dib[43] = 200; // BGRA

        byte[] cur = new byte[6 + 16 + dib.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(cur.AsSpan(2, 2), 2); // cursor type
        BinaryPrimitives.WriteUInt16LittleEndian(cur.AsSpan(4, 2), 1);
        cur[6] = 1; cur[7] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(cur.AsSpan(10, 2), 5); // hotspot X
        BinaryPrimitives.WriteUInt16LittleEndian(cur.AsSpan(12, 2), 7); // hotspot Y
        BinaryPrimitives.WriteUInt32LittleEndian(cur.AsSpan(14, 4), (uint)dib.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(cur.AsSpan(18, 4), 22);
        dib.CopyTo(cur, 22);

        var icoDecoder = new IcoImageDecoder();
        using (var src = new MemoryBinarySource(cur))
        {
            Assert.True(icoDecoder.Probe("pointer.cur", src, Default.Limits).IsMatch);
            var res = await icoDecoder.DecodeAsync("pointer.cur", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            using var set = res.Value;
            var img = Assert.Single(set.Images);
            Assert.Equal<byte[]>([10, 20, 30, 200], img.Pixels);
            Assert.Equal("5,7", img.Metadata["cur.hotspot"]);
        }
    }
}
