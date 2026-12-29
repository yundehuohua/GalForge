using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Modern;
using GalForge.Infrastructure.IO;
using NVorbis;

namespace GalForge.Engines.Tests.Modern;

public sealed class Fsb5AudioDecoderTests
{
    private const uint KnownVorbisSetupId = 0xD6E0BBD4;

    private static byte[] BuildBank(
        int codec,
        byte[] data,
        int numSamples,
        int channelsCode = 0,
        int rateCode = 8,
        uint flags = 0,
        uint? setupId = null)
    {
        byte[] sampleHeader = BuildSampleHeader(numSamples, channelsCode, rateCode, setupId);
        const int baseHeader = 0x3C;
        byte[] bank = new byte[baseHeader + sampleHeader.Length + data.Length];
        "FSB5"u8.CopyTo(bank);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(12, 4), (uint)sampleHeader.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(16, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(20, 4), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(24, 4), (uint)codec);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(32, 4), flags);
        sampleHeader.CopyTo(bank, baseHeader);
        data.CopyTo(bank, baseHeader + sampleHeader.Length);
        return bank;
    }

    private static byte[] BuildSampleHeader(int numSamples, int channelsCode, int rateCode, uint? setupId)
    {
        ulong mode = ((ulong)(uint)numSamples << 34)
            | ((ulong)(uint)channelsCode << 5)
            | ((ulong)(uint)rateCode << 1)
            | (setupId.HasValue ? 1UL : 0UL);
        using var ms = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, mode);
        ms.Write(buffer);
        if (setupId.HasValue)
        {
            uint flag = (0x0Bu << 25) | (4u << 1);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, flag);
            ms.Write(buffer[..4]);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, setupId.Value);
            ms.Write(buffer[..4]);
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task Pcm16BankProbesAndDecodesToPlayableWav()
    {
        short[] input = [-32768, 0, 1000, -1000, 32767, 1, -2, 3];
        byte[] data = new byte[input.Length * 2];
        for (int i = 0; i < input.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2, 2), input[i]);

        byte[] bank = BuildBank(
            Fsb5AudioDecoder.CodecPcm16, data, numSamples: 4, channelsCode: 1, rateCode: 8);

        var decoder = new Fsb5AudioDecoder();
        using var source = new MemoryBinarySource(bank);
        Assert.True(decoder.Probe("bgm.fsb", source, ResourceLimits.Default).IsMatch);

        var result = await decoder.DecodeAsync("bgm.fsb", source, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("wav", result.Value.ContainerFormat);
        Assert.Equal(".wav", result.Value.SuggestedExtension);
        Assert.Equal(2, result.Value.Channels);
        Assert.Equal(44100, result.Value.SampleRate);
        Assert.Equal(16, result.Value.BitsPerSample);

        byte[] wav = result.Value.Data;
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.Equal(44100, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34, 2)));
        Assert.Equal(data.Length, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40, 4)));
        Assert.Equal(data, wav.AsSpan(44).ToArray());
    }

    [Fact]
    public async Task BigEndianPcm16FlagIsNormalizedToLittleEndian()
    {
        byte[] bigEndianData = [0x80, 0x00, 0x7F, 0xFF, 0x00, 0x64];
        byte[] bank = BuildBank(
            Fsb5AudioDecoder.CodecPcm16,
            bigEndianData,
            numSamples: 3,
            channelsCode: 0,
            rateCode: 8,
            flags: 1);

        var decoder = new Fsb5AudioDecoder();
        using var source = new MemoryBinarySource(bank);
        var result = await decoder.DecodeAsync("be.fsb", source, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal([0x00, 0x80, 0xFF, 0x7F, 0x64, 0x00], result.Value.Data.AsSpan(44).ToArray());
        Assert.Equal(1, result.Value.Channels);
    }

    [Fact]
    public async Task Pcm8Pcm24Pcm32AndFloatVariantsDecodeToWav()
    {
        var decoder = new Fsb5AudioDecoder();

        // PCM8 keeps unsigned bytes and is wrapped with 8-bit formatting.
        byte[] pcm8 = [0x00, 0x80, 0xFF, 0x40];
        byte[] bank8 = BuildBank(Fsb5AudioDecoder.CodecPcm8, pcm8, numSamples: 4, channelsCode: 0);
        using (var source = new MemoryBinarySource(bank8))
        {
            var result = await decoder.DecodeAsync("pcm8.fsb", source, OperationContext.Default);
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal(8, result.Value.BitsPerSample);
            Assert.Equal(pcm8, result.Value.Data.AsSpan(44).ToArray());
        }

        // PCM24 drops the lowest byte into 16-bit PCM.
        byte[] pcm24 = [0x00, 0x00, 0x80, 0xFF, 0xFF, 0x7F];
        byte[] bank24 = BuildBank(Fsb5AudioDecoder.CodecPcm24, pcm24, numSamples: 2, channelsCode: 0);
        using (var source = new MemoryBinarySource(bank24))
        {
            var result = await decoder.DecodeAsync("pcm24.fsb", source, OperationContext.Default);
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal(16, result.Value.BitsPerSample);
            Assert.Equal([0x00, 0x80, 0xFF, 0x7F], result.Value.Data.AsSpan(44).ToArray());
        }

        // PCM32 keeps the high 16 bits.
        byte[] pcm32 = [0x00, 0x00, 0x00, 0x80, 0x00, 0x00, 0xFF, 0x7F];
        byte[] bank32 = BuildBank(Fsb5AudioDecoder.CodecPcm32, pcm32, numSamples: 2, channelsCode: 0);
        using (var source = new MemoryBinarySource(bank32))
        {
            var result = await decoder.DecodeAsync("pcm32.fsb", source, OperationContext.Default);
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal([0x00, 0x80, 0xFF, 0x7F], result.Value.Data.AsSpan(44).ToArray());
        }

        // Float samples are scaled and clipped to signed 16-bit PCM.
        float[] floats = [0f, 0.5f, -0.5f, 1f, -1f, 2f];
        byte[] floatData = new byte[floats.Length * 4];
        for (int i = 0; i < floats.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(i * 4, 4), floats[i]);
        byte[] bankFloat = BuildBank(Fsb5AudioDecoder.CodecPcmFloat, floatData, numSamples: 6, channelsCode: 0);
        using (var source = new MemoryBinarySource(bankFloat))
        {
            var result = await decoder.DecodeAsync("float.fsb", source, OperationContext.Default);
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal(16, result.Value.BitsPerSample);
            short[] decoded = new short[6];
            for (int i = 0; i < decoded.Length; i++)
                decoded[i] = BinaryPrimitives.ReadInt16LittleEndian(result.Value.Data.AsSpan(44 + i * 2, 2));
            Assert.Equal(0, decoded[0]);
            Assert.InRange(decoded[1], 16382, 16384);
            Assert.InRange(decoded[2], -16384, -16382);
            Assert.Equal(32767, decoded[3]);
            Assert.Equal(-32767, decoded[4]);
            Assert.Equal(32767, decoded[5]);
        }
    }

    [Fact]
    public async Task UnsupportedCodec_ReportsUnsupportedVariant()
    {
        byte[] bank = BuildBank(0x0B, new byte[32], numSamples: 1, channelsCode: 0);
        var decoder = new Fsb5AudioDecoder();
        using var source = new MemoryBinarySource(bank);
        var probe = decoder.Probe("mpeg.fsb", source, ResourceLimits.Default);
        Assert.True(probe.IsMatch);
        Assert.True(probe.IsUnsupportedVariant);

        var result = await decoder.DecodeAsync("mpeg.fsb", source, OperationContext.Default);
        Assert.False(result.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, result.Error!.Code);
    }

    [Fact]
    public async Task TruncatedOrMalformedBankIsRejectedWithoutThrowing()
    {
        byte[] data = new byte[16];
        byte[] bank = BuildBank(Fsb5AudioDecoder.CodecPcm16, data, numSamples: 4, channelsCode: 1);
        var decoder = new Fsb5AudioDecoder();

        using (var truncated = new MemoryBinarySource(bank[..^8]))
        {
            Assert.False(decoder.Probe("trunc.fsb", truncated, ResourceLimits.Default).IsMatch);
            var result = await decoder.DecodeAsync("trunc.fsb", truncated, OperationContext.Default);
            Assert.False(result.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, result.Error!.Code);
        }

        using (var tiny = new MemoryBinarySource(new byte[16]))
        {
            Assert.False(decoder.Probe("tiny.fsb", tiny, ResourceLimits.Default).IsMatch);
            var result = await decoder.DecodeAsync("tiny.fsb", tiny, OperationContext.Default);
            Assert.False(result.IsSuccess);
        }
    }

    [Fact]
    public async Task DecodeRespectsMemoryBudget()
    {
        byte[] data = new byte[4096 * 4];
        byte[] bank = BuildBank(Fsb5AudioDecoder.CodecPcm16, data, numSamples: 4096, channelsCode: 1);
        var decoder = new Fsb5AudioDecoder();
        using var source = new MemoryBinarySource(bank);
        var context = new OperationContext
        {
            Limits = new ResourceLimits { MaxMemoryCacheBytes = 256 }
        };

        var result = await decoder.DecodeAsync("big.fsb", source, context);
        Assert.False(result.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, result.Error!.Code);
    }

    [Fact]
    public async Task VorbisBankWithoutBundledSetupIsReportedGracefully()
    {
        byte[] bank = BuildBank(
            Fsb5AudioDecoder.CodecVorbis,
            new byte[64],
            numSamples: 100,
            channelsCode: 0,
            setupId: 0xDEADBEEF);
        var decoder = new Fsb5AudioDecoder();
        using var source = new MemoryBinarySource(bank);
        Assert.True(decoder.Probe("vorbis.fsb", source, ResourceLimits.Default).IsMatch);

        var result = await decoder.DecodeAsync("vorbis.fsb", source, OperationContext.Default);
        Assert.False(result.IsSuccess);
        Assert.Equal(DiagnosticCode.UnsupportedVariant, result.Error!.Code);
    }

    [Fact]
    public void BundledVorbisCodebooksContainKnownSetupPacket()
    {
        Assert.True(Fsb5VorbisCodebooks.TryGet(KnownVorbisSetupId, out byte[] setup));
        Assert.True(setup.Length > 1000);
        Assert.Equal(0x05, setup[0]);
        Assert.Equal("vorbis"u8.ToArray(), setup.AsSpan(1, 6).ToArray());
        Assert.False(Fsb5VorbisCodebooks.TryGet(0xDEADBEEF, out _));
    }

    [Fact]
    public void VorbisOggBuilderWritesValidPagesAndHandlesLargePackets()
    {
        Assert.True(Fsb5VorbisCodebooks.TryGet(KnownVorbisSetupId, out byte[] setup));

        byte[] small1 = [.. Enumerable.Range(0, 10).Select(i => (byte)(i + 1))];
        byte[] large = new byte[66000];
        for (int i = 0; i < large.Length; i++) large[i] = (byte)(i * 31 + 7);
        byte[] small2 = [.. Enumerable.Range(0, 20).Select(i => (byte)(0xA0 + i))];

        var packetList = new List<(int Offset, int Length)>();
        using var streamMs = new MemoryStream();
        Span<byte> len = stackalloc byte[2];
        foreach (byte[] packet in new[] { small1, large, small2 })
        {
            BinaryPrimitives.WriteUInt16LittleEndian(len, (ushort)packet.Length);
            streamMs.Write(len);
            packetList.Add(((int)streamMs.Position, packet.Length));
            streamMs.Write(packet);
        }

        byte[] stream = streamMs.ToArray();
        byte[] ogg = Fsb5AudioDecoder.BuildVorbisOgg(
            stream, packetList, setup, channels: 1, sampleRate: 44100, totalSamples: 123456);

        var pages = ParseOgg(ogg, out var packets);
        Assert.True(pages.Count >= 4);
        Assert.Equal(0x02, pages[0].Flags & 0x02);
        Assert.Equal(0u, pages[0].Sequence);
        Assert.Equal(0x04, pages[^1].Flags & 0x04);
        Assert.Equal(123456, pages[^1].Granule);
        for (int i = 0; i < pages.Count; i++)
        {
            Assert.Equal((uint)i, pages[i].Sequence);
            Assert.InRange(pages[i].SegmentCount, 1, 255);
        }

        Assert.Equal(3 + 3, packets.Count);
        Assert.Equal(setup, packets[2]);
        Assert.Equal(small1, packets[3]);
        Assert.Equal(large, packets[4]);
        Assert.Equal(small2, packets[5]);

        using var oggStream = new MemoryStream(ogg);
        using var reader = new VorbisReader(oggStream, closeOnDispose: false);
        Assert.Equal(1, reader.Channels);
        Assert.Equal(44100, reader.SampleRate);
        Assert.Equal(123456, reader.TotalSamples);
    }

    [Fact]
    public async Task UnityResourceFsbEntriesDecodeThroughAudioDecoder()
    {
        short[] samples = [100, -100, 200, -200];
        byte[] pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), samples[i]);
        byte[] bank = BuildBank(
            Fsb5AudioDecoder.CodecPcm16, pcm, numSamples: 2, channelsCode: 1, rateCode: 8);
        byte[] file = [.. bank];

        using var source = new MemoryBinarySource(file);
        var archive = new UnityResourceArchiveFormat();
        var opened = await archive.OpenAsync("resources.resource", source, OperationContext.Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(OperationContext.Default))
            entries.Add(entry);
        Assert.Single(entries);
        Assert.True(entries[0].Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewAudio));

        var entrySource = await session.OpenEntrySourceAsync(entries[0].Id, OperationContext.Default);
        Assert.True(entrySource.IsSuccess, entrySource.Error?.Message);
        await using var inner = entrySource.Value;

        var decoder = new Fsb5AudioDecoder();
        var result = await decoder.DecodeAsync(entries[0].NormalizedPath, inner, OperationContext.Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("wav", result.Value.ContainerFormat);
        Assert.Equal(pcm, result.Value.Data.AsSpan(44).ToArray());
    }

    private readonly record struct OggPageInfo(
        byte Flags, long Granule, uint Sequence, int SegmentCount);

    private static List<OggPageInfo> ParseOgg(byte[] ogg, out List<byte[]> packets)
    {
        var pages = new List<OggPageInfo>();
        packets = [];
        var current = new MemoryStream();
        int pos = 0;
        while (pos + 27 <= ogg.Length)
        {
            Assert.Equal("OggS", Encoding.ASCII.GetString(ogg, pos, 4));
            byte flags = ogg[pos + 5];
            long granule = (long)BinaryPrimitives.ReadUInt64LittleEndian(ogg.AsSpan(pos + 6, 8));
            uint serial = BinaryPrimitives.ReadUInt32LittleEndian(ogg.AsSpan(pos + 14, 4));
            uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(ogg.AsSpan(pos + 18, 4));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(ogg.AsSpan(pos + 22, 4));
            int segmentCount = ogg[pos + 26];
            int dataLength = 0;
            for (int i = 0; i < segmentCount; i++)
                dataLength += ogg[pos + 27 + i];
            int pageLength = 27 + segmentCount + dataLength;
            Assert.True(pos + pageLength <= ogg.Length);

            byte[] crcPage = ogg.AsSpan(pos, pageLength).ToArray();
            crcPage.AsSpan(22, 4).Clear();
            Assert.Equal(Fsb5AudioDecoder.OggCrc.Compute(crcPage, Fsb5AudioDecoder.OggCrc.Table), crc);
            Assert.NotEqual(0u, serial);

            pages.Add(new OggPageInfo(flags, granule, sequence, segmentCount));

            int dataPos = pos + 27 + segmentCount;
            for (int i = 0; i < segmentCount; i++)
            {
                int len = ogg[pos + 27 + i];
                current.Write(ogg, dataPos, len);
                dataPos += len;
                if (len < 255)
                {
                    packets.Add(current.ToArray());
                    current.SetLength(0);
                }
            }

            pos += pageLength;
        }

        Assert.Equal(ogg.Length, pos);
        Assert.Equal(0, current.Length);
        return pages;
    }
}
