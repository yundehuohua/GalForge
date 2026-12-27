using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class ShiinaRioMediaTests
{
    private static void U32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), value);

    private static void I32(byte[] buffer, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, 4), value);

    private static byte[] BuildMultiFrameS25()
    {
        // Header 16 bytes; frame 0 at 16 (4x2, solid + literal rows); frame 1 at 68 (2x1, RGBA solid).
        byte[] file = new byte[100];
        "S25\0"u8.CopyTo(file);
        U32(file, 4, 2);
        U32(file, 8, 16);
        U32(file, 12, 68);

        U32(file, 16, 4);
        U32(file, 20, 2);
        I32(file, 24, 0);
        I32(file, 28, 0);
        U32(file, 32, 0);
        U32(file, 36, 44);
        U32(file, 40, 52);

        // Row at 44: method 3 (solid RGB), count 4, BGR = 11 22 33.
        file[44] = 0x05;
        file[46] = 0x04;
        file[47] = 0x60;
        file[48] = 0x11;
        file[49] = 0x22;
        file[50] = 0x33;

        // Row at 52: method 2 (literal RGB), count 4.
        file[52] = 0x0E;
        file[54] = 0x04;
        file[55] = 0x40;
        byte[] literals = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        literals.CopyTo(file, 56);

        U32(file, 68, 2);
        U32(file, 72, 1);
        I32(file, 76, 1);
        I32(file, 80, 1);
        U32(file, 84, 0);
        U32(file, 88, 92);

        // Row at 92: method 5 (solid RGBA), count 2, A=80, BGR = 44 55 66.
        file[92] = 0x06;
        file[94] = 0x02;
        file[95] = 0xA0;
        file[96] = 0x80;
        file[97] = 0x44;
        file[98] = 0x55;
        file[99] = 0x66;
        return file;
    }

    private static byte[] BuildIncrementalSharedRowS25()
    {
        // Two incremental frames share one row offset (repeat count 2); method 3 ignores repeat.
        byte[] file = new byte[80];
        "S25\0"u8.CopyTo(file);
        U32(file, 4, 2);
        U32(file, 8, 16);
        U32(file, 12, 48);

        U32(file, 16, 2);
        U32(file, 20, 1);
        I32(file, 24, 0);
        I32(file, 28, 0);
        U32(file, 32, 0x80000000u);
        U32(file, 36, 40);

        file[40] = 0x05;
        file[42] = 0x02;
        file[43] = 0x60;
        file[44] = 0x10;
        file[45] = 0x20;
        file[46] = 0x30;

        U32(file, 48, 2);
        U32(file, 52, 1);
        I32(file, 56, 2);
        I32(file, 60, 0);
        U32(file, 64, 0x80000000u);
        U32(file, 68, 40);
        return file;
    }

    private static byte[] BuildOgvAudio(out byte[] oggPayload)
    {
        // Minimal Ogg page with a 16-byte Vorbis identification header (2 channels, 48000 Hz).
        oggPayload = new byte[44];
        "OggS"u8.CopyTo(oggPayload);
        oggPayload[4] = 0;
        oggPayload[5] = 2;
        oggPayload[26] = 1;
        oggPayload[27] = 16;
        oggPayload[28] = 1;
        "vorbis"u8.CopyTo(oggPayload.AsSpan(29));
        oggPayload[39] = 2;
        U32(oggPayload, 40, 48000);

        byte[] file = new byte[44 + oggPayload.Length];
        "OGV\0"u8.CopyTo(file);
        U32(file, 4, 0);
        U32(file, 8, 0);
        "fmt "u8.CopyTo(file.AsSpan(0x0C));
        U32(file, 0x10, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x14, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x16, 2), 1);
        U32(file, 0x18, 44100);
        U32(file, 0x1C, 88200);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x20, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x22, 2), 16);
        "data"u8.CopyTo(file.AsSpan(0x24));
        U32(file, 0x28, (uint)oggPayload.Length);
        oggPayload.CopyTo(file, 0x2C);
        return file;
    }

    [Fact]
    public async Task S25DecoderReadsAllFramesOffsetsAndPixels()
    {
        byte[] file = BuildMultiFrameS25();
        using var source = new MemoryBinarySource(file);
        var decoder = new ShiinaRioS25ImageDecoder();
        Assert.True(decoder.Probe("CAUTION1.S25", source, Default.Limits).IsMatch);

        var result = await decoder.DecodeAsync("CAUTION1.S25", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(2, set.Images.Count);
        Assert.Equal(4, set.CanvasWidth);
        Assert.Equal(2, set.CanvasHeight);

        DecodedImage frame0 = set.Images[0];
        Assert.Equal(4, frame0.Width);
        Assert.Equal(2, frame0.Height);
        Assert.Equal((0, 0), (frame0.OffsetX, frame0.OffsetY));
        Assert.Equal(new byte[] { 0x33, 0x22, 0x11, 0xFF }, frame0.Pixels[..4]);
        Assert.Equal(new byte[] { 3, 2, 1, 0xFF }, frame0.Pixels[(16)..20]);
        Assert.Equal(new byte[] { 12, 11, 10, 0xFF }, frame0.Pixels[(28)..32]);

        DecodedImage frame1 = set.Images[1];
        Assert.Equal(2, frame1.Width);
        Assert.Equal(1, frame1.Height);
        Assert.Equal((1, 1), (frame1.OffsetX, frame1.OffsetY));
        Assert.Equal(new byte[] { 0x66, 0x55, 0x44, 0x80 }, frame1.Pixels[..4]);
        Assert.Equal(new byte[] { 0x66, 0x55, 0x44, 0x80 }, frame1.Pixels[4..8]);
    }

    [Fact]
    public async Task S25DecoderHandlesIncrementalSharedRows()
    {
        byte[] file = BuildIncrementalSharedRowS25();
        using var source = new MemoryBinarySource(file);
        var decoder = new ShiinaRioS25ImageDecoder();
        Assert.True(decoder.Probe("EXBGM.S25", source, Default.Limits).IsMatch);

        var result = await decoder.DecodeAsync("EXBGM.S25", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Equal(2, set.Images.Count);
        Assert.Equal(4, set.CanvasWidth);
        Assert.Equal(1, set.CanvasHeight);
        Assert.Equal(2, set.Images[1].OffsetX);
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 0xFF }, set.Images[0].Pixels[..4]);
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 0xFF }, set.Images[1].Pixels[4..8]);
    }

    [Fact]
    public async Task S25DecoderIgnoresTrailingZeroFrameSlot()
    {
        // Header (count=3): offsets [20, 0, 52]; the third offset points at a zero-filled
        // 20-byte terminator slot (seen in RUBY.S25) and must be skipped, not rejected.
        byte[] file = new byte[72];
        "S25\0"u8.CopyTo(file);
        U32(file, 4, 3);
        U32(file, 8, 20);
        U32(file, 12, 0);
        U32(file, 16, 52);
        U32(file, 20, 2);
        U32(file, 24, 1);
        I32(file, 28, 0);
        I32(file, 32, 0);
        U32(file, 36, 0);
        U32(file, 40, 44);
        file[44] = 0x05;
        file[46] = 0x02;
        file[47] = 0x60;
        file[48] = 0x10;
        file[49] = 0x20;
        file[50] = 0x30;

        using var source = new MemoryBinarySource(file);
        var decoder = new ShiinaRioS25ImageDecoder();
        Assert.True(decoder.Probe("RUBY.S25", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("RUBY.S25", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        Assert.Single(set.Images);
        Assert.Equal(2, set.Images[0].Width);
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 0xFF }, set.Images[0].Pixels[..4]);
    }

    [Fact]
    public async Task S25DecoderRejectsMalformedInput()
    {
        using var source = new MemoryBinarySource("S25\0"u8.ToArray());
        var decoder = new ShiinaRioS25ImageDecoder();
        Assert.False(decoder.Probe("bad.s25", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("bad.s25", source, Default);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task ShiinaRioOgvDecoderExtractsRawOggVorbisStream()
    {
        byte[] file = BuildOgvAudio(out byte[] ogg);
        using var source = new MemoryBinarySource(file);
        var decoder = new ShiinaRioOgvAudioDecoder();
        Assert.True(decoder.Probe("02_TITLE_RUJ.OGV", source, Default.Limits).IsMatch);

        var result = await decoder.DecodeAsync("02_TITLE_RUJ.OGV", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(ogg, result.Value.Data);
        Assert.Equal("ogg", result.Value.ContainerFormat);
        Assert.Equal(48000, result.Value.SampleRate);
        Assert.Equal(2, result.Value.Channels);
        Assert.Equal(".ogg", result.Value.SuggestedExtension);
    }

    [Fact]
    public void ShiinaRioOgvDecoderDoesNotMisclassifyPlainOgg()
    {
        byte[] file = BuildOgvAudio(out byte[] ogg);
        using var source = new MemoryBinarySource(ogg);
        var decoder = new ShiinaRioOgvAudioDecoder();
        Assert.False(decoder.Probe("video.ogv", source, Default.Limits).IsMatch);
        byte[] truncated = file[..20];
        using var truncatedSource = new MemoryBinarySource(truncated);
        Assert.False(decoder.Probe("broken.ogv", truncatedSource, Default.Limits).IsMatch);
    }
}
