using System.Buffers.Binary;
using System.IO.Compression;

namespace GalForge.Engines.Tests.Classic;

public sealed class GarbroModWave2AudioTests
{
    private static byte[] MakeZlibChunk(byte[] payload)
    {
        byte[] z = Z(payload);
        byte[] chunk = new byte[4 + z.Length];
        BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(0, 4), payload.Length);
        Buffer.BlockCopy(z, 0, chunk, 4, z.Length);
        return chunk;
    }

    [Fact]
    public void AudioDecoders_RejectAllZeroBuffers()
    {
        IAudioDecoder[] decoders =
        [
            new CriHcaAudioDecoder(),
            new SizeXorOggAudioDecoder(),
            new BasilWhcAudioDecoder(),
            new CadathVwfAudioDecoder(),
            new CmvsMvAudioDecoder(),
            new CmvsMv2AudioDecoder(),
            new CrowdEogAudioDecoder(),
            new CyberworksTinkAudioDecoder(),
            new EushullyAogAudioDecoder(),
            new IvoryCtrkAudioDecoder(),
            new KidWafAudioDecoder(),
            new LeafGAudioDecoder(),
            new LeafWAudioDecoder(),
            new ShiinaRioPadAudioDecoder(),
        ];
        using var zeros = new MemoryBinarySource(new byte[200]);
        foreach (var d in decoders)
        foreach (var ext in d.KnownExtensions)
            Assert.False(d.Probe("sample" + ext, zeros, Default.Limits).IsMatch, d.FormatId);
    }

    [Fact]
    public async Task CriHca_Ciph0_And_Ciph56()
    {
        var dec = new CriHcaAudioDecoder();
        byte[] hca = new byte[40 + 16];
        "HCA\0"u8.CopyTo(hca.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16BigEndian(hca.AsSpan(4, 2), 0x0200);
        BinaryPrimitives.WriteUInt16BigEndian(hca.AsSpan(6, 2), 40);
        "fmt\0"u8.CopyTo(hca.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt32BigEndian(hca.AsSpan(12, 4), (1u << 24) | 44100u);
        BinaryPrimitives.WriteUInt32BigEndian(hca.AsSpan(16, 4), 1);
        "comp"u8.CopyTo(hca.AsSpan(24, 4));
        BinaryPrimitives.WriteUInt16BigEndian(hca.AsSpan(28, 2), 16);
        hca[32] = 1; hca[34] = 8;
        ushort crc = CriHcaAudioDecoder.ComputeChecksum(hca.AsSpan(40, 14));
        BinaryPrimitives.WriteUInt16BigEndian(hca.AsSpan(54, 2), crc);

        using (var src = new MemoryBinarySource(hca))
        {
            Assert.True(dec.Probe("test.hca", src, Default.Limits).IsMatch);
            var res = await dec.DecodeAsync("test.hca", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            Assert.Equal("wav", res.Value.ContainerFormat);
            Assert.Equal(44 + 0x400 * 2, res.Value.Data.Length);
        }

        // Large padded header, one coded block, 128 leading and 32 trailing samples.
        byte[] trimmed = new byte[2048 + 32];
        Array.Copy(hca, trimmed, 40);
        BinaryPrimitives.WriteUInt16BigEndian(trimmed.AsSpan(6), 2048);
        BinaryPrimitives.WriteUInt16BigEndian(trimmed.AsSpan(20), 128);
        BinaryPrimitives.WriteUInt16BigEndian(trimmed.AsSpan(22), 32);
        BinaryPrimitives.WriteUInt16BigEndian(trimmed.AsSpan(28), 32);
        trimmed[34] = trimmed[35] = 1;
        trimmed[2048] = trimmed[2049] = 255;
        trimmed[2052] = 0xDF;
        trimmed[2053] = 0xC0;
        BinaryPrimitives.WriteUInt16BigEndian(trimmed.AsSpan(2078), CriHcaAudioDecoder.ComputeChecksum(trimmed.AsSpan(2048, 30)));
        using (var source = new MemoryBinarySource(trimmed))
        {
            Assert.True(dec.Probe("a.hca", source, Default.Limits).IsMatch);
            var decoded = await dec.DecodeAsync("a.hca", source, Default);
            Assert.True(decoded.IsSuccess, decoded.Error?.Message);
            Assert.Equal(44 + (1024 - 160) * 2, decoded.Value.Data.Length);
            Assert.Contains(decoded.Value.Data[44..], b => b != 0);
        }
        trimmed[2052] ^= 1;
        using (var corrupt = new MemoryBinarySource(trimmed))
            Assert.False((await dec.DecodeAsync("a.hca", corrupt, Default)).IsSuccess);

        // Type 56 must request explicit key material without attempting automatic selection.
        byte[] hca56 = new byte[46 + 16];
        Buffer.BlockCopy(hca, 0, hca56, 0, 40);
        BinaryPrimitives.WriteUInt16BigEndian(hca56.AsSpan(6, 2), 46);
        "ciph"u8.CopyTo(hca56.AsSpan(40, 4));
        BinaryPrimitives.WriteUInt16BigEndian(hca56.AsSpan(44, 2), 56);
        using (var src56 = new MemoryBinarySource(hca56))
        {
            var probe = dec.Probe("enc.hca", src56, Default.Limits);
            Assert.True(probe.IsMatch && probe.IsProtected);
            var res = await dec.DecodeAsync("enc.hca", src56, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.KeyRequired, res.Error?.Code);
        }
    }

    [Fact]
    public async Task SizeXorOgg_RoundTripAndRejectMalformed()
    {
        var dec = new SizeXorOggAudioDecoder();
        byte[] plain = new byte[64];
        "OggS"u8.CopyTo(plain.AsSpan(0, 4));
        plain[4] = 0; plain[5] = 0x02; plain[26] = 1; plain[27] = 16;
        "\x01vorbis"u8.CopyTo(plain.AsSpan(28, 7));

        byte[] enc = (byte[])plain.Clone();
        Span<byte> key = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(key, (uint)enc.Length);
        for (int i = 0; i < enc.Length; i++) enc[i] ^= key[i & 3];

        using var src = new MemoryBinarySource(enc);
        Assert.True(dec.Probe("bgm01.bgm", src, Default.Limits).IsMatch);
        var res = await dec.DecodeAsync("bgm01.bgm", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal("ogg", res.Value.ContainerFormat);
        Assert.Equal(plain, res.Value.Data);

        using var bad = new MemoryBinarySource(new byte[20]);
        Assert.False(dec.Probe("bgm01.bgm", bad, Default.Limits).IsMatch);
    }

    [Fact]
    public async Task BasilWhc_RoundTrip()
    {
        var dec = new BasilWhcAudioDecoder();
        byte[] data = new byte[0x12 + 8];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 88200);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0xC, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0xE, 2), 16);
        data[0x12] = 0x34; data[0x13] = 0x12;

        using var src = new MemoryBinarySource(data);
        Assert.True(dec.Probe("se.whc", src, Default.Limits).IsMatch);
        var res = await dec.DecodeAsync("se.whc", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal(44 + 8, res.Value.Data.Length);
        Assert.Equal(0x34, res.Value.Data[44]);
    }

    [Fact]
    public async Task CadathVwf_RoundTrip()
    {
        var dec = new CadathVwfAudioDecoder();
        byte[] b1 = MakeZlibChunk([0x80]); // first sample negative
        CadathCrypto.Decrypt(b1, 0, b1.Length); // XOR cipher is symmetric
        byte[] b2 = MakeZlibChunk([0x00, 0x00]); // 4 samples
        byte[] vwf = new byte[0x23 + b1.Length + b2.Length];
        "VWF\x1A"u8.CopyTo(vwf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(vwf.AsSpan(5, 4), 8); // 4 samples * 2 bytes
        BinaryPrimitives.WriteUInt32LittleEndian(vwf.AsSpan(0xD, 4), 22050);
        BinaryPrimitives.WriteInt16LittleEndian(vwf.AsSpan(0x11, 2), 100);
        BinaryPrimitives.WriteInt32LittleEndian(vwf.AsSpan(0x13, 4), b1.Length);
        BinaryPrimitives.WriteInt32LittleEndian(vwf.AsSpan(0x17, 4), b2.Length);
        Buffer.BlockCopy(b1, 0, vwf, 0x23, b1.Length);
        Buffer.BlockCopy(b2, 0, vwf, 0x23 + b1.Length, b2.Length);

        using var src = new MemoryBinarySource(vwf);
        Assert.True(dec.Probe("v.vwf", src, Default.Limits).IsMatch);
        var res = await dec.DecodeAsync("v.vwf", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal(44 + 8, res.Value.Data.Length);
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(res.Value.Data.AsSpan(44, 2)) < 0);
    }

    [Fact]
    public async Task CmvsMv_And_Mv2_StereoRoundTrip()
    {
        var mv = new CmvsMvAudioDecoder();
        byte[] buf = new byte[0x12 + 16];
        "MKVS"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 320);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0xA, 2), 44100);
        buf[0xC] = 2; // stereo
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0xE, 4), 1);
        using (var src = new MemoryBinarySource(buf))
        {
            Assert.True(mv.Probe("a.mv", src, Default.Limits).IsMatch);
            var res = await mv.DecodeAsync("a.mv", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            Assert.Equal(44 + 320 * 4, res.Value.Data.Length);
            Assert.Equal(2, res.Value.Channels);
        }

        var mv2 = new CmvsMv2AudioDecoder();
        byte[] buf2 = new byte[0x12 + 16];
        "MV2X"u8.CopyTo(buf2.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf2.AsSpan(4, 4), 320);
        BinaryPrimitives.WriteUInt16LittleEndian(buf2.AsSpan(0xA, 2), 44100);
        buf2[0xC] = 2; buf2[0xD] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(buf2.AsSpan(0xE, 4), 1);
        using (var src2 = new MemoryBinarySource(buf2))
        {
            Assert.True(mv2.Probe("a.mv2", src2, Default.Limits).IsMatch);
            var res2 = await mv2.DecodeAsync("a.mv2", src2, Default);
            Assert.True(res2.IsSuccess, res2.Error?.Message);
            Assert.Equal(44 + 320 * 4, res2.Value.Data.Length);
        }
    }

    [Fact]
    public async Task CrowdEog_And_EushullyAog_RoundTrip()
    {
        byte[] ogg = [.. "OggS\0\x02\0\0\0\0\0\0\0\0"u8];
        byte[] eog = [.. "CRM\0\0\0\0\0"u8, .. ogg];
        var eogDec = new CrowdEogAudioDecoder();
        using (var s = new MemoryBinarySource(eog))
        {
            Assert.True(eogDec.Probe("a.eog", s, Default.Limits).IsMatch);
            var r = await eogDec.DecodeAsync("a.eog", s, Default);
            Assert.True(r.IsSuccess);
            Assert.Equal(ogg, r.Value.Data);
        }

        byte[] aog = [.. "AOGG"u8, .. new byte[16], .. ogg];
        var aogDec = new EushullyAogAudioDecoder();
        using (var s = new MemoryBinarySource(aog))
        {
            Assert.True(aogDec.Probe("a.aog", s, Default.Limits).IsMatch);
            var r = await aogDec.DecodeAsync("a.aog", s, Default);
            Assert.True(r.IsSuccess);
            Assert.Equal(ogg, r.Value.Data);
        }
    }

    [Fact]
    public async Task CyberworksTink_RequiresKeyAndDecrypts()
    {
        var dec = new CyberworksTinkAudioDecoder();
        byte[] key = [0xAA, 0x11, 0x22, 0x33];
        byte[] tink = new byte[32];
        "Tink"u8.CopyTo(tink.AsSpan(0, 4));
        byte[] plain = [0x00, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10];
        int k = 0;
        for (int i = 0; i < plain.Length; i++)
        {
            tink[16 + i] = (byte)(plain[i] ^ key[k++]);
            if (k >= key.Length) k = 1;
        }
        using var src = new MemoryBinarySource(tink);
        Assert.True(dec.Probe("001.j0", src, Default.Limits).IsMatch);

        var noKey = await dec.DecodeAsync("001.j0", src, Default);
        Assert.Equal(DiagnosticCode.KeyRequired, noKey.Error?.Code);

        var ok = await dec.DecodeAsync("001.j0", src, With("tink_key", "AA112233"));
        Assert.True(ok.IsSuccess, ok.Error?.Message);
        Assert.Equal("OggS"u8.ToArray(), ok.Value.Data[..4]);
        Assert.Equal(plain, ok.Value.Data[4..]);
    }

    [Fact]
    public async Task IvoryCtrk_PcmAndAdpcm_RoundTrip()
    {
        var dec = new IvoryCtrkAudioDecoder();
        byte[] trk = new byte[8 + 0x24 + 4];
        "fPX "u8.CopyTo(trk.AsSpan(0, 4));
        "cTRK"u8.CopyTo(trk.AsSpan(8, 4));
        BinaryPrimitives.WriteInt32LittleEndian(trk.AsSpan(12, 4), 0x24 + 4);
        BinaryPrimitives.WriteInt32LittleEndian(trk.AsSpan(0x14, 4), 0x24);
        BinaryPrimitives.WriteUInt32LittleEndian(trk.AsSpan(0x1C, 4), 44100);
        BinaryPrimitives.WriteUInt16LittleEndian(trk.AsSpan(0x22, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(trk.AsSpan(0x24, 2), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(trk.AsSpan(0x26, 2), 0); // raw PCM
        using (var s = new MemoryBinarySource(trk))
        {
            Assert.True(dec.Probe("s.trk", s, Default.Limits).IsMatch);
            var r = await dec.DecodeAsync("s.trk", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(44 + 4, r.Value.Data.Length);
        }

        // Type 2 ADPCM (4 samples, 1ch)
        byte[] adp = new byte[0x24 + 4];
        "cTRK"u8.CopyTo(adp.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(4, 4), adp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(0xC, 4), 0x24);
        BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(0x10, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(adp.AsSpan(0x14, 4), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(adp.AsSpan(0x1A, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(adp.AsSpan(0x1E, 2), 2);
        adp[0x24] = 0x10; adp[0x25] = 0x20; adp[0x26] = 0x11; adp[0x27] = 0x92;
        using (var s2 = new MemoryBinarySource(adp))
        {
            var r2 = await dec.DecodeAsync("s.ctrk", s2, Default);
            Assert.True(r2.IsSuccess, r2.Error?.Message);
            Assert.Equal(44 + 8, r2.Value.Data.Length);
        }
    }

    [Fact]
    public async Task IvoryCtrk_AdpcmNegativeNibbleWithShift()
    {
        var dec = new IvoryCtrkAudioDecoder();
        byte[] adp = new byte[0x24 + 4];
        "cTRK"u8.CopyTo(adp.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(4, 4), adp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(0xC, 4), 0x24);
        BinaryPrimitives.WriteInt32LittleEndian(adp.AsSpan(0x10, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(adp.AsSpan(0x14, 4), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(adp.AsSpan(0x1A, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(adp.AsSpan(0x1E, 2), 2);
        // first = 10 -> +20, shift = 3, firstShift = 0.
        // Nibbles: 0xE (-2<<3=-16 => 4), 0x9 (-7<<3=-56 => -52), 0x2 (+2<<3=+16 => -36), 0xF (-1<<3=-8 => -44).
        adp[0x24] = 0x0A;
        adp[0x25] = 0x30;
        adp[0x26] = 0xE9;
        adp[0x27] = 0x2F;
        using var src = new MemoryBinarySource(adp);
        var res = await dec.DecodeAsync("neg.ctrk", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal(44 + 8, res.Value.Data.Length);
        short[] expected = [4, -52, -36, -44];
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], BinaryPrimitives.ReadInt16LittleEndian(res.Value.Data.AsSpan(44 + i * 2, 2)));
    }

    [Fact]
    public async Task KidWaf_WrapsMsAdpcmWav()
    {
        var dec = new KidWafAudioDecoder();
        byte[] waf = new byte[0x38 + 16];
        "WAF\0"u8.CopyTo(waf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(waf.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(waf.AsSpan(8, 4), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(waf.AsSpan(0xC, 4), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(waf.AsSpan(0x10, 2), 256);
        BinaryPrimitives.WriteUInt16LittleEndian(waf.AsSpan(0x12, 2), 4);
        BinaryPrimitives.WriteInt32LittleEndian(waf.AsSpan(0x34, 4), 16);
        using var src = new MemoryBinarySource(waf);
        Assert.True(dec.Probe("v.waf", src, Default.Limits).IsMatch);
        var res = await dec.DecodeAsync("v.waf", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal("RIFF"u8.ToArray(), res.Value.Data[..4]);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(res.Value.Data.AsSpan(20, 2)));
        Assert.Equal(78 + 16, res.Value.Data.Length);
    }

    [Fact]
    public async Task LeafG_P16_W_And_ShiinaRioPad_RoundTrip()
    {
        // Leaf G: header page with missing OggS and missing "vorbis" after id=1
        byte[] g = new byte[0x1C + 4];
        g[4] = 0; g[5] = 2; g[0x1A] = 1; g[0x1B] = 4;
        g[0x1C] = 1; g[0x1D] = 0; g[0x1E] = 0xAA; g[0x1F] = 0xBB;
        var gDec = new LeafGAudioDecoder();
        using (var s = new MemoryBinarySource(g))
        {
            Assert.True(gDec.Probe("b.g", s, Default.Limits).IsMatch);
            var r = await gDec.DecodeAsync("b.g", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal("OggS"u8.ToArray(), r.Value.Data[..4]);
            Assert.Equal("vorbis"u8.ToArray(), r.Value.Data.AsSpan(29, 6).ToArray());
        }

        // Leaf P16
        var p16Dec = new LeafP16AudioDecoder();
        using (var s = new MemoryBinarySource((byte[])[1, 0, 2, 0]))
        {
            Assert.True(p16Dec.Probe("voice.p16", s, Default.Limits).IsMatch);
            var r = await p16Dec.DecodeAsync("voice.p16", s, Default);
            Assert.True(r.IsSuccess);
            Assert.Equal(44 + 4, r.Value.Data.Length);
        }

        // Leaf W
        byte[] w = new byte[0x12 + 4];
        w[0] = 1; w[1] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(2, 2), 22050);
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(4, 2), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(6, 4), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(0xA, 4), 4);
        var wDec = new LeafWAudioDecoder();
        using (var s = new MemoryBinarySource(w))
        {
            Assert.True(wDec.Probe("se.w", s, Default.Limits).IsMatch);
            var r = await wDec.DecodeAsync("se.w", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(44 + 4, r.Value.Data.Length);
        }

        // ShiinaRio PAD (mono, 1 block + 0xFF terminator)
        byte[] pad = new byte[0x2C + 1 + 1 + 14 + 1];
        "PAD\0"u8.CopyTo(pad.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(pad.AsSpan(0x16, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(pad.AsSpan(0x18, 4), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(pad.AsSpan(0x28, 4), 56);
        pad[0x2C] = 0; // marker
        pad[0x2D] = 0; // filter 0, shift 0
        pad[0x2E] = 0x21;
        pad[^1] = 0xFF;
        var padDec = new ShiinaRioPadAudioDecoder();
        using (var s = new MemoryBinarySource(pad))
        {
            Assert.True(padDec.Probe("a.pad", s, Default.Limits).IsMatch);
            var r = await padDec.DecodeAsync("a.pad", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal("RIFF"u8.ToArray(), r.Value.Data[..4]);
            Assert.Equal(0x2C + 56, r.Value.Data.Length);
        }
    }
}
