using System.Buffers.Binary;
using VGAudio.Codecs.CriAdx;

namespace GalForge.Engines.Tests.Classic;

public class CriAdxAndMioVariantTests
{
    private static byte[] Adx(byte type, CriAdxKey? key = null)
    {
        byte[] data = new byte[40 + 18 * 6];
        new byte[] { 128, 0, 0, 36, 3, 18, 4, 2 }.CopyTo(data, 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8), 44100);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12), 75);
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(16), 500);
        data[18] = 4;
        data[19] = type;
        "(c)CRI"u8.CopyTo(data.AsSpan(34));
        int state = key?.Seed ?? 0;
        for (int i = 0; i < 6; i++)
        {
            int p = 40 + 18 * i;
            if (i != 2)
            {
                int scale = (10 + i) ^ (state & (type == 9 ? 0x1fff : 0x7fff));
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(p), (ushort)scale);
                data[p + 2] = (byte)(i % 2 == 0 ? 0x10 : 0xf0);
            }
            if (key != null) state = (state * key.Mult + key.Inc) & 0x7fff;
        }
        return data;
    }

    [Theory]
    [InlineData(8, "sample passphrase")]
    [InlineData(9, "0x123456789")]
    [InlineData(8, "0x7210,3,1")]
    [InlineData(9, "29200,3,1")]
    public async Task AdxCallerKeyRestoresInterleavedFrames(byte type, string value)
    {
        var decoder = new CriAdxAudioDecoder();
        var key = value.Contains(',') ? new CriAdxKey(0x7210, 3, 1) :
            type == 8 ? new CriAdxKey(24359, 17183, 23227) : new CriAdxKey(36, 13397, 20241);
        using var source = new MemoryBinarySource(Adx(type, key));
        using var plain = new MemoryBinarySource(Adx(0));
        var provider = new DictionaryKeyMaterialProvider();
        provider.SetForEngine(type == 8 ? decoder.EngineFamily : decoder.FormatId, "adx_key", value);
        var result = await decoder.DecodeAsync("sample.adx", source, new() { Keys = provider });
        Assert.True(result.IsSuccess, result.Error?.Message);
        var expected = await decoder.DecodeAsync("sample.adx", plain, Default);
        Assert.Equal(expected.Value.Data, result.Value.Data);
        Assert.Equal(44 + 75 * 4, result.Value.Data.Length);
    }

    [Theory]
    [InlineData(8, null)]
    [InlineData(9, null)]
    [InlineData(8, "1,2")]
    [InlineData(8, "0x8000,2,3")]
    [InlineData(8, "1,3,1")]
    [InlineData(9, "no code")]
    [InlineData(9, "0")]
    public async Task AdxKeyDiagnostics(byte type, string? value)
    {
        using var source = new MemoryBinarySource(Adx(type, new CriAdxKey(0x7210, 3, 1)));
        var result = await new CriAdxAudioDecoder().DecodeAsync("sample.adx", source,
            value == null ? Default : With("adx_key", value));
        Assert.Equal(value == null ? DiagnosticCode.KeyRequired : DiagnosticCode.ProtectedResource, result.Error?.Code);
        var parameter = Assert.Single(result.Error!.Requirement!.RequiredParameters);
        Assert.Equal("adx_key", parameter.KeyName);
        Assert.True(parameter.IsSecret);
    }

    [Fact]
    public async Task AdxBoundsCancellationAndUnknownFlags()
    {
        var decoder = new CriAdxAudioDecoder();
        var context = With("adx_key", "29200,3,1");
        byte[] encoded = Adx(8, new CriAdxKey(0x7210, 3, 1));
        using var shortInput = new MemoryBinarySource(encoded[..^1]);
        Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("bad.adx", shortInput, context)).Error?.Code);
        using var unknown = new MemoryBinarySource(Adx(7));
        Assert.Equal(DiagnosticCode.UnsupportedVariant, (await decoder.DecodeAsync("bad.adx", unknown, context)).Error?.Code);
        using var full = new MemoryBinarySource(encoded);
        var limited = new OperationContext { Keys = context.Keys, Limits = Default.Limits with { MaxMemoryCacheBytes = 150 } };
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("a.adx", full, limited)).Error?.Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await decoder.DecodeAsync("a.adx", full, new() { Keys = context.Keys, CancellationToken = new(true) }));
    }

    private static byte[] Stereo(int angle, int[] divisions, int samples)
    {
        var bits = new List<int>();
        void Put(int value, int length)
        {
            for (int i = length - 1; i >= 0; i--) bits.Add((value >> i) & 1);
        }
        void Parameters(bool boundary)
        {
            Put(boundary ? angle : 6, boundary ? 2 : 4);
            Put(0x1ef7bdef, 32);
            Put(128, 16);
        }

        Put(0, 1);
        int last = -1;
        foreach (int division in divisions)
        {
            Put(division, 2);
            if (last >= 0 && division != last) Parameters(true);
            for (int i = 0; i < 1 << division; i++) Parameters(i == 0 && last != division);
            last = division;
        }
        Parameters(true);
        Put(0, 1);
        // A single nonzero high byte in the first channel, then an ERINA zero run.
        Put(1, 8);
        Put(0, 8);
        string gamma = Convert.ToString(divisions.Length * 1024 - 1, 2);
        foreach (char bit in gamma[1..]) { Put(1, 1); Put(bit - '0', 1); }
        Put(0, 1);
        var data = new byte[0xb0 + (bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++) data[0xb0 + i / 8] |= (byte)(bits[i] << (7 - i % 8));

        "Entis\x1a"u8.CopyTo(data);
        I(0x03000100).CopyTo(data, 8);
        "Music Interleaved and Orthogonal"u8.CopyTo(data.AsSpan(16));
        "Header  "u8.CopyTo(data.AsSpan(64));
        L(56).CopyTo(data, 72);
        "SoundInf"u8.CopyTo(data.AsSpan(80));
        L(40).CopyTo(data, 88);
        int[] info = [0x20300, 0x105, -4, 2, 44100, 1, 8, samples, 1, 16];
        Buffer.BlockCopy(info, 0, data, 96, 40);
        "Stream  "u8.CopyTo(data.AsSpan(0x88));
        L(data.Length - 0x98).CopyTo(data, 0x90);
        "SoundStm"u8.CopyTo(data.AsSpan(0x98));
        L(data.Length - 0xa8).CopyTo(data, 0xa0);
        data[0xa9] = 1;
        I(samples).CopyTo(data, 0xac);
        return data;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task StereoRotationAndOverlap(int angle)
    {
        using var source = new MemoryBinarySource(Stereo(angle, [0, 0, 1, 2], 917));
        var result = await new MioAudioDecoder().DecodeAsync("test.mio", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, result.Value.Channels);
        byte[] data = result.Value.Data;
        Assert.Equal(44 + 917 * 4, data.Length);
        Assert.Contains(data[44..], b => b != 0);
        for (int i = 44; i < data.Length; i += 4)
            Assert.Equal(angle == 0 ? 0 : BitConverter.ToInt16(data, i), BitConverter.ToInt16(data, i + 2));
    }

    [Theory]
    [InlineData(0x68, -16, DiagnosticCode.UnsupportedVariant)]
    [InlineData(0xac, int.MaxValue, DiagnosticCode.MalformedData)]
    [InlineData(0xb0, -1, DiagnosticCode.MalformedData)]
    [InlineData(0xa0, 9, DiagnosticCode.MalformedData)]
    public async Task RejectBadStereo(int offset, int value, DiagnosticCode code)
    {
        var data = Stereo(2, [0], 256);
        I(value).CopyTo(data, offset);
        using var source = new MemoryBinarySource(data);
        var result = await new MioAudioDecoder().DecodeAsync("test.mio", source, Default);
        Assert.Equal(code, result.Error?.Code);
    }

    [Fact]
    public async Task EnforcePaddedStereoWorkspaceAndCancellation()
    {
        using var source = new MemoryBinarySource(Stereo(1, [0], 1));
        var decoder = new MioAudioDecoder();
        var result = await decoder.DecodeAsync("a.mio", source, new() { Limits = Default.Limits with { MaxMemoryCacheBytes = 1024 } });
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, result.Error?.Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await decoder.DecodeAsync("a.mio", source, new() { CancellationToken = new(true) }));
    }
}
