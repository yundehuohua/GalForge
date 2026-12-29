using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class GarbroModWave1AudioTests
{
    private static byte[] BuildAdx(byte version, byte flags, int channels, uint sampleRate, int sampleCount,
        int highpassFreq, byte[] frames)
    {
        const ushort copyrightOffset = 0x1A; // data starts at 4 + 0x1A = 0x1E (30)
        byte[] header = new byte[4 + copyrightOffset];
        header[0] = 0x80;
        header[1] = 0x00;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), copyrightOffset);
        header[4] = 3;    // ADX encoding
        header[5] = 0x12; // frame size 18
        header[6] = 4;    // 4-bit ADPCM
        header[7] = (byte)channels;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), sampleRate);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), sampleCount);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(16), (ushort)highpassFreq);
        header[18] = version;
        header[19] = flags;
        "(c)CRI"u8.CopyTo(header.AsSpan(header.Length - 6, 6));
        return [.. header, .. frames];
    }

    private static byte[] MakeAdxFrame(short scaleMinusOne, params int[] nibbles)
    {
        byte[] frame = new byte[18];
        BinaryPrimitives.WriteInt16BigEndian(frame.AsSpan(0), scaleMinusOne);
        for (int i = 0; i < 32 && i < nibbles.Length; i++)
        {
            byte n = (byte)(nibbles[i] & 0x0F);
            if ((i & 1) == 0) frame[2 + (i >> 1)] |= (byte)(n << 4);
            else frame[2 + (i >> 1)] |= n;
        }
        return frame;
    }

    [Fact]
    public async Task CriAdx_MonoAndStereo_V3AndV4_DecodesPlayableWav()
    {
        var dec = new CriAdxAudioDecoder();
        byte[] f0 = MakeAdxFrame(9, 1, 0, -1 & 0xF); // scale = 10, sample 0 = +10
        byte[] monoV4 = BuildAdx(4, 0, 1, 44100, 32, 500, f0);
        using (var s = new MemoryBinarySource(monoV4))
        {
            Assert.True(dec.Probe("voice.adx", s, Default.Limits).IsMatch);
            var r = await dec.DecodeAsync("voice.adx", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            byte[] wav = r.Value.Data;
            Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
            Assert.Equal(44 + 32 * 2, wav.Length);
            Assert.Equal(10, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44)));
        }

        byte[] chL = MakeAdxFrame(4, 2);  // scale=5, L0=10
        byte[] chR = MakeAdxFrame(4, -2 & 0xF); // scale=5, R0=-10
        byte[] stereoV3 = BuildAdx(3, 0, 2, 48000, 16, 500, [.. chL, .. chR]);
        using (var s = new MemoryBinarySource(stereoV3))
        {
            var r = await dec.DecodeAsync("bgm.adx", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            byte[] wav = r.Value.Data;
            Assert.Equal(44 + 16 * 2 * 2, wav.Length);
            Assert.Equal(10, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44)));
            Assert.Equal(-10, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(46)));
        }

        byte[] encrypted = BuildAdx(4, 8, 1, 44100, 32, 500, f0);
        using (var s = new MemoryBinarySource(encrypted))
        {
            Assert.True(dec.Probe("enc.adx", s, Default.Limits).IsProtected);
            var r = await dec.DecodeAsync("enc.adx", s, Default);
            Assert.False(r.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, r.Error?.Code);
        }

        byte[] truncated = monoV4[..^4];
        using (var s = new MemoryBinarySource(truncated))
        {
            var r = await dec.DecodeAsync("bad.adx", s, Default);
            Assert.False(r.IsSuccess);
        }

        using (var s = new MemoryBinarySource(monoV4))
        {
            Assert.False(dec.Probe("voice.adx", s, new ResourceLimits { MaxProbeBytes = 8 }).IsMatch);
        }
    }

    [Fact]
    public async Task SoftpalBgm_StripsHeaderToOgg_AndRejectsInvalid()
    {
        var dec = new SoftpalBgmAudioDecoder();
        byte[] oggPayload = [.. "OggS"u8, 0, 2, 0, 0, 1, 2, 3, 4];
        byte[] wrapped = [.. "BGM "u8, 0, 0, 0, 0, 10, 0, 0, 0, .. oggPayload];
        using (var s = new MemoryBinarySource(wrapped))
        {
            Assert.True(dec.Probe("01.bgm", s, Default.Limits).IsMatch);
            var r = await dec.DecodeAsync("01.bgm", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal("ogg", r.Value.ContainerFormat);
            Assert.Equal(oggPayload, r.Value.Data);
        }

        using (var bad = new MemoryBinarySource((byte[])[.. "BGM "u8, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5]))
        {
            Assert.False(dec.Probe("01.bgm", bad, Default.Limits).IsMatch);
            Assert.False((await dec.DecodeAsync("01.bgm", bad, Default)).IsSuccess);
        }
    }
}
