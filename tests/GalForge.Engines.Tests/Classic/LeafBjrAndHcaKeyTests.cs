using System.Buffers.Binary;
using VGAudio.Codecs.CriHca;
using VGAudio.Containers.Hca;
using VGAudio.Formats.Pcm16;

namespace GalForge.Engines.Tests.Classic;

public sealed class LeafBjrAndHcaKeyTests
{
    [Theory]
    [InlineData(24, 1)]
    [InlineData(32, -1)]
    [InlineData(8, 1)]
    public async Task LeafBjrDecodesFilenameObfuscatedBitmap(int bpp, int heightSign)
    {
        const string name = "sample.bjr";
        const int width = 5, height = 4;
        int stride = ((width * (bpp / 8)) + 3) & ~3;
        byte[] pixels = new byte[stride * height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 37 + 11);
        byte[] file = BuildBjr(name, width, height * heightSign, bpp, pixels);
        using var source = new MemoryBinarySource(file);
        var decoder = new LeafBjrImageDecoder();
        Assert.True(decoder.Probe(name, source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync(name, source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal(width, image.Width);
        Assert.Equal(height, image.Height);
        Assert.Equal(width * height * 4, image.Pixels.Length);

        byte[] expected = ReferenceDecode(name, width, height, heightSign > 0, bpp, stride, pixels);
        Assert.Equal(expected, image.Pixels);
    }

    [Fact]
    public async Task LeafBjrRejectsInvalidHeadersAndTruncatedData()
    {
        const string name = "broken.bjr";
        byte[] file = BuildBjr(name, 4, 3, 24, new byte[12 * 3]);
        var decoder = new LeafBjrImageDecoder();
        using (var badBpp = new MemoryBinarySource(Modify(file, 0x1C, BitConverter.GetBytes((ushort)16))))
            Assert.False(decoder.Probe(name, badBpp, Default.Limits).IsMatch);
        using (var truncated = new MemoryBinarySource(file[..^4]))
        {
            Assert.False(decoder.Probe(name, truncated, Default.Limits).IsMatch);
            var result = await decoder.DecodeAsync(name, truncated, Default);
            Assert.False(result.IsSuccess);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(24)]
    [InlineData(32)]
    public void RegistryDoesNotHijackStandardBmpWithLeafBjr(int bpp)
    {
        var decoders = new List<IImageDecoder>();
        ClassicEngineRegistration.Register(_ => { }, decoders.Add, _ => { });
        int stride = ((4 * (bpp / 8)) + 3) & ~3;
        byte[] bmp = BuildBjr("sample.bmp", 4, 2, bpp, new byte[stride * 2]);

        IImageDecoder? MatchBest(string fileName)
        {
            IImageDecoder? best = null;
            double confidence = -1;
            using var source = new MemoryBinarySource(bmp);
            foreach (IImageDecoder decoder in decoders)
            {
                var probe = decoder.Probe(fileName, source, Default.Limits);
                if (probe.IsMatch && probe.Confidence > confidence)
                {
                    best = decoder;
                    confidence = probe.Confidence;
                }
            }
            return best;
        }

        Assert.Null(MatchBest("sample.bmp"));
        Assert.Equal("image.standard.magic", MatchBest("sample.bin")?.FormatId);
        Assert.Equal("image.leaf.bjr", MatchBest("sample.bjr")?.FormatId);
    }

    [Fact]
    public async Task LeafBjrDecodesPaletted8BitBitmap()
    {
        const string name = "palette.bjr";
        const int width = 4, height = 2, stride = 4, headerSize = 0x36, paletteSize = 1024;
        byte[] palette = new byte[paletteSize];
        for (int i = 0; i < 256; i++)
        {
            palette[i * 4] = (byte)(255 - i);
            palette[i * 4 + 1] = (byte)(i * 3);
            palette[i * 4 + 2] = (byte)(i * 7);
        }
        byte[] rawIndices = [1, 2, 3, 4, 10, 20, 30, 40];
        byte[] file = new byte[headerSize + paletteSize + rawIndices.Length];
        "BM"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(2), (uint)file.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x0A), headerSize + paletteSize);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x0E), 40);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x12), width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x16), -height);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x1C), 8);
        palette.CopyTo(file, headerSize);
        rawIndices.CopyTo(file, headerSize + paletteSize);

        using var source = new MemoryBinarySource(file);
        var decoder = new LeafBjrImageDecoder();
        Assert.True(decoder.Probe(name, source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync(name, source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);

        byte[] unscrambledGray = ReferenceDecode(name, width, height, false, 8, stride, rawIndices);
        for (int i = 0; i < width * height; i++)
        {
            int idx = unscrambledGray[i * 4];
            Assert.Equal(palette[idx * 4 + 2], image.Pixels[i * 4]);
            Assert.Equal(palette[idx * 4 + 1], image.Pixels[i * 4 + 1]);
            Assert.Equal(palette[idx * 4], image.Pixels[i * 4 + 2]);
            Assert.Equal(255, image.Pixels[i * 4 + 3]);
        }
    }

    [Fact]
    public void HcaKeyValidatorSkipsLeadingSilenceAndRejectsWrongKeys()
    {
        const ulong key = 0x1122334455667788UL;
        short[] mono = new short[10 * 1024 + 3072];
        for (int i = 10 * 1024; i < mono.Length; i++)
            mono[i] = (short)(Math.Sin(i * 0.13) * 18000);
        byte[] data = EncodePcmHca([mono], key);

        var sampleResult = CriHcaKeyValidator.TryReadSample(data, Default.Limits);
        Assert.True(sampleResult.IsSuccess, sampleResult.Error?.Message);
        var sample = sampleResult.Value;
        Assert.True(sample.SampledFrames > 0);
        Assert.True(CriHcaKeyValidator.ValidateCode(sample, key).IsValid);
        Assert.False(CriHcaKeyValidator.ValidateCode(sample, key ^ 1).IsValid);
        Assert.False(CriHcaKeyValidator.ValidateCode(sample, 0x6F72702073696854UL).IsValid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HcaKeyValidatorAcceptsOnlyMatchingKeyCode(bool hex)
    {
        const ulong key = 0x1122334455667788UL;
        byte[] data = EncodeHca(2, key);
        var sampleResult = CriHcaKeyValidator.TryReadSample(data, Default.Limits);
        Assert.True(sampleResult.IsSuccess, sampleResult.Error?.Message);
        var sample = sampleResult.Value;
        Assert.Equal(56, sample.CipherType);
        Assert.True(sample.SampledFrames > 0);
        Assert.True(CriHcaKeyValidator.ValidateCode(sample, key).IsValid);
        Assert.False(CriHcaKeyValidator.ValidateCode(sample, key ^ 1).IsValid);
        string text = hex ? $"0x{key:X}" : key.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(CriHcaKeyValidator.ValidateHex(sample, text).IsValid);
        Assert.False(CriHcaKeyValidator.ValidateHex(sample, "0x1").IsValid);
        Assert.False(CriHcaKeyValidator.ValidateHex(sample, "not-a-key").IsValid);

        // Using the explicit key through the decoder still matches the plain stream.
        byte[] plain = EncodeHca(2, null);
        using var plainSource = new MemoryBinarySource(plain);
        using var encryptedSource = new MemoryBinarySource(data);
        var decoder = new CriHcaAudioDecoder();
        var expected = await decoder.DecodeAsync("a.hca", plainSource, Default);
        var provider = new DictionaryKeyMaterialProvider();
        provider.SetForEngine("audio.cri.hca", "hca_key", text);
        var actual = await decoder.DecodeAsync("a.hca", encryptedSource, new OperationContext { Keys = provider });
        Assert.True(actual.IsSuccess, actual.Error?.Message);
        Assert.Equal(expected.Value.Data, actual.Value.Data);
    }

    [Fact]
    public void HcaKnownKeyTableRecoversVgaudioKey()
    {
        const ulong known = 0x4C8UL;
        byte[] data = EncodeHca(1, known);
        var sample = CriHcaKeyValidator.TryReadSample(data, Default.Limits);
        Assert.True(sample.IsSuccess, sample.Error?.Message);
        Assert.True(CriHcaKeyValidator.TryKnownKey(sample.Value, out ulong code, out string evidence));
        Assert.Equal(known, code);
        Assert.False(string.IsNullOrWhiteSpace(evidence));
    }

    [Fact]
    public void HcaSampleRejectsCorruptOrNonProtectedStreams()
    {
        byte[] data = EncodeHca(1, null);
        Assert.False(CriHcaKeyValidator.TryReadSample(data, Default.Limits).IsSuccess);
        byte[] encrypted = EncodeHca(1, 0x123456789UL);
        int headerSize = BinaryPrimitives.ReadUInt16BigEndian(encrypted.AsSpan(6));
        int frameSize = BinaryPrimitives.ReadUInt16BigEndian(encrypted.AsSpan(28));
        for (int p = headerSize; p + frameSize <= encrypted.Length; p += frameSize)
            encrypted[p + frameSize - 1] ^= 0x5A;
        Assert.False(CriHcaKeyValidator.TryReadSample(encrypted, Default.Limits).IsSuccess);
        Assert.False(CriHcaKeyValidator.TryReadSample(new byte[12], Default.Limits).IsSuccess);
    }

    private static byte[] EncodeHca(int channels, ulong? key)
    {
        short[][] input = new short[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            input[ch] = new short[2687];
            input[ch][137 + ch * 313] = 20000;
            input[ch][1847 + ch * 127] = -15000;
        }
        return EncodePcmHca(input, key);
    }

    private static byte[] EncodePcmHca(short[][] input, ulong? key)
    {
        byte[] data = new HcaWriter().GetFile(new Pcm16Format(input, 44100), new HcaConfiguration());
        if (key is null) return data;
        int headerSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        int frameSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(28));
        int ciph = data.AsSpan(0, headerSize).IndexOf("ciph"u8);
        Assert.True(ciph > 0);
        data[ciph + 5] = 56;
        SetCrc(data.AsSpan(0, headerSize));
        byte[] table = new CriHcaKey(key.Value).EncryptionTable;
        for (int p = headerSize; p < data.Length; p += frameSize)
        {
            var frame = data.AsSpan(p, frameSize);
            for (int i = 0; i < frame.Length - 2; i++) frame[i] = table[frame[i]];
            SetCrc(frame);
        }
        return data;

        static void SetCrc(Span<byte> bytes) =>
            BinaryPrimitives.WriteUInt16BigEndian(bytes[^2..], CriHcaAudioDecoder.ComputeChecksum(bytes[..^2]));
    }

    private static byte[] BuildBjr(string name, int width, int signedHeight, int bpp, byte[] pixels)
    {
        int height = Math.Abs(signedHeight);
        int stride = ((width * (bpp / 8)) + 3) & ~3;
        Assert.Equal(stride * height, pixels.Length);
        byte[] file = new byte[0x36 + pixels.Length];
        "BM"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(2), (uint)file.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0xA), 0x36);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0xE), 40);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x12), (uint)width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x16), signedHeight);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x1C), (ushort)bpp);
        pixels.CopyTo(file, 0x36);
        return file;
    }

    private static byte[] Modify(byte[] data, int offset, byte[] replacement)
    {
        byte[] copy = (byte[])data.Clone();
        replacement.CopyTo(copy, offset);
        return copy;
    }

    private static byte[] ReferenceDecode(string name, int width, int height, bool flip,
        int bpp, int stride, byte[] source)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        byte[] nameBytes = Encoding.GetEncoding(932).GetBytes(name);
        int lineKey = 0, evenKey = 0xFF, oddKey = 0;
        unchecked
        {
            foreach (byte value in nameBytes)
            {
                lineKey ^= value;
                evenKey += value;
                oddKey -= value;
            }
        }
        byte[] rows = new byte[source.Length];
        int dst = 0;
        unchecked
        {
            for (int y = 0; y < height; y++)
            {
                lineKey += 7;
                int src = (lineKey % height) * stride;
                for (int x = 0; x < stride; x++)
                {
                    rows[dst + x] = (x & 1) == 0
                        ? (byte)(evenKey - source[src + x])
                        : (byte)(oddKey + source[src + x]);
                }
                dst += stride;
            }
        }
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int sy = flip ? height - 1 - y : y;
            int src = sy * stride;
            int outPos = y * width * 4;
            if (bpp == 8)
            {
                for (int x = 0; x < width; x++)
                {
                    byte v = rows[src + x];
                    rgba[outPos++] = v; rgba[outPos++] = v; rgba[outPos++] = v; rgba[outPos++] = 255;
                }
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    int p = src + x * (bpp / 8);
                    rgba[outPos++] = rows[p + 2];
                    rgba[outPos++] = rows[p + 1];
                    rgba[outPos++] = rows[p];
                    rgba[outPos++] = 255;
                }
            }
        }
        return rgba;
    }
}
