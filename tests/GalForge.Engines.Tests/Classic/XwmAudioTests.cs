using System.Buffers.Binary;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Tests.Classic;

public sealed class XwmAudioTests
{
    [Fact]
    public void ParsesRiffXwmaContainer()
    {
        byte[] bytes = BuildXwma();
        XwmaFile file = XwmaRiff.Parse(bytes);

        Assert.Equal((ushort)0x0161, file.FormatTag);
        Assert.Equal((ushort)2, file.Channels);
        Assert.Equal(48000u, file.SampleRate);
        Assert.Equal(12000u, file.AvgBytesPerSec);
        Assert.Equal((ushort)4096, file.BlockAlign);
        Assert.Equal(new uint[] { 0, 4096, 8192 }, file.Dpds);
        Assert.Equal(256, file.Data.Length);
    }

    [Fact]
    public void ParsesExtensibleWma2Subformat()
    {
        byte[] bytes = BuildXwma(extensible: true);
        XwmaFile file = XwmaRiff.Parse(bytes);
        Assert.Equal((ushort)0x0161, file.FormatTag);
    }

    [Fact]
    public void ProbeMatchesXwmaAndRejectsWave()
    {
        var decoder = new XwmAudioDecoder();
        using var xwma = new MemoryBinarySource(BuildXwma());
        var match = decoder.Probe("KUN0572.XWM", xwma, ResourceLimits.Default);
        Assert.True(match.IsMatch);
        Assert.True(match.Confidence >= 0.9);

        byte[] wave = (byte[])BuildXwma().Clone();
        "WAVE"u8.CopyTo(wave.AsSpan(8));
        using var wav = new MemoryBinarySource(wave);
        Assert.False(decoder.Probe("sound.wav", wav, ResourceLimits.Default).IsMatch);
    }

    [Fact]
    public void RejectsNonXwmaStreams()
    {
        byte[] garbage = Enumerable.Range(0, 64).Select(i => (byte)(i * 13 + 7)).ToArray();
        using var src = new MemoryBinarySource(garbage);
        Assert.False(new XwmAudioDecoder().Probe("x.xwm", src, ResourceLimits.Default).IsMatch);
        Assert.Throws<InvalidDataException>(() => XwmaRiff.Parse(garbage));
    }

    [Fact]
    public async Task DecodeReportsUnsupportedVariantForWmaPro()
    {
        var decoder = new XwmAudioDecoder();
        using var src = new MemoryBinarySource(BuildXwma(formatTag: 0x0162));
        var result = await decoder.DecodeAsync("pro.xwm", src, OperationContext.Default);
        Assert.False(result.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, result.Error?.Code);
    }

    private static byte[] BuildXwma(ushort formatTag = 0x0161, bool extensible = false)
    {
        int fmtSize = extensible ? 40 : 16;
        byte[] fmt = new byte[fmtSize];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt, extensible ? (ushort)0xFFFE : formatTag);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4), 48000);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8), 12000);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12), 4096);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14), 16);
        if (extensible)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16), 22);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(24), formatTag);
        }

        byte[] dpds = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(dpds, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dpds.AsSpan(4), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(dpds.AsSpan(8), 8192);
        byte[] data = new byte[256];

        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        ms.Write(BitConverter.GetBytes(4 + 8 + fmtSize + 8 + 12 + 8 + data.Length));
        ms.Write("XWMA"u8);
        ms.Write("fmt "u8);
        ms.Write(BitConverter.GetBytes(fmtSize));
        ms.Write(fmt);
        ms.Write("dpds"u8);
        ms.Write(BitConverter.GetBytes(dpds.Length));
        ms.Write(dpds);
        ms.Write("data"u8);
        ms.Write(BitConverter.GetBytes(data.Length));
        ms.Write(data);
        return ms.ToArray();
    }
}
