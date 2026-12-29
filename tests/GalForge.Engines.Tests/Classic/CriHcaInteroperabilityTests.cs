using System.Globalization;
using System.Buffers.Binary;
using VGAudio.Codecs.CriHca;
using VGAudio.Containers.Hca;
using VGAudio.Formats.Pcm16;

namespace GalForge.Engines.Tests.Classic;

public sealed class CriHcaInteroperabilityTests
{
    private static byte[] Encode(int channels, ulong? key)
    {
        // Sparse test impulses, deliberately off frame boundaries.
        short[][] input = new short[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            input[ch] = new short[2687];
            input[ch][137 + ch * 313] = 20000;
            input[ch][1847 + ch * 127] = -15000;
        }
        byte[] data = new HcaWriter().GetFile(new Pcm16Format(input, 44100), new HcaConfiguration());
        if (key is null) return data;
        // 2.2.1's HcaWriter emits type 0 even with EncryptionKey set. Encode our
        // own synthetic frames with the library's matching encryption table.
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

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task ExplicitKeyMatchesPlainPcm(int channels, bool hex)
    {
        const ulong testKey = 0x11223344556677;
        var decoder = new CriHcaAudioDecoder();
        using var plain = new MemoryBinarySource(Encode(channels, null));
        using var encrypted = new MemoryBinarySource(Encode(channels, testKey));
        var expected = await decoder.DecodeAsync("sample.hca", plain, Default);
        Assert.True(expected.IsSuccess, expected.Error?.Message);
        var probe = decoder.Probe("sample.hca", encrypted, Default.Limits);
        Assert.True(probe.IsMatch && probe.IsProtected);
        var provider = new DictionaryKeyMaterialProvider();
        string value = hex ? $"0x{testKey:X}" : testKey.ToString(CultureInfo.InvariantCulture);
        provider.SetForEngine(hex ? decoder.FormatId : decoder.EngineFamily, "hca_key", value);
        var result = await decoder.DecodeAsync("sample.hca", encrypted, new OperationContext { Keys = provider });
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(44 + 2687 * channels * 2, result.Value.Data.Length);
        Assert.Equal(expected.Value.Data, result.Value.Data);
        Assert.Contains(result.Value.Data[44..], b => b != 0);
        for (int ch = 0; ch < channels; ch++)
        {
            int peak = Enumerable.Range(0, 2687).MaxBy(i =>
                Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(result.Value.Data.AsSpan(44 + (i * channels + ch) * 2))));
            Assert.InRange(peak, 136 + ch * 313, 138 + ch * 313);
        }
        var missing = await decoder.DecodeAsync("sample.hca", encrypted, Default);
        Assert.Equal(DiagnosticCode.KeyRequired, missing.Error?.Code);
    }

    [Fact]
    public async Task LegacyDecAndMaskedTagsPreserveFrames()
    {
        byte[] data = Encode(1, null);
        using var original = new MemoryBinarySource((byte[])data.Clone());
        var decoder = new CriHcaAudioDecoder();
        var expected = await decoder.DecodeAsync("a.hca", original, Default);
        Assert.True(expected.IsSuccess);
        "dec\0"u8.CopyTo(data.AsSpan(24));
        data[32] = (byte)(data[34] - 1);
        data[33] = (byte)(data[35] - 1);
        data[34] = 0x11;
        data[35] = 0;
        Array.Copy(data, 40, data, 36, 10);
        foreach (int offset in new[] { 0, 8, 24, 36, 42 })
            for (int j = 0; j < 3; j++) data[offset + j] |= 128;
        int size = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(size - 2), CriHcaAudioDecoder.ComputeChecksum(data.AsSpan(0, size - 2)));
        using var legacy = new MemoryBinarySource(data);
        Assert.True(decoder.Probe("a.hca", legacy, Default.Limits).IsMatch);
        var actual = await decoder.DecodeAsync("a.hca", legacy, Default);
        Assert.True(actual.IsSuccess);
        Assert.Equal(expected.Value.Data, actual.Value.Data);
    }

    [Fact]
    public async Task RejectsInvalidKeySyntaxAndCorruptBlocksWithoutEchoingValues()
    {
        const ulong testKey = 0x123456789;
        byte[] bytes = Encode(1, testKey);
        var decoder = new CriHcaAudioDecoder();
        using var source = new MemoryBinarySource(bytes);
        foreach (string value in new[] { "0xINVALID", "18446744073709551616", "-128", "0x0000" })
        {
            var invalid = await decoder.DecodeAsync("sample.hca", source, With("hca_key", value));
            Assert.Equal(DiagnosticCode.ProtectedResource, invalid.Error?.Code);
            Assert.DoesNotContain(value, invalid.Error!.Message);
        }
        bytes[^3] ^= 1;
        using var broken = new MemoryBinarySource(bytes);
        var failure = await decoder.DecodeAsync("sample.hca", broken, With("hca_key", $"0x{testKey:X}"));
        Assert.Equal(DiagnosticCode.MalformedData, failure.Error?.Code);
    }
}
