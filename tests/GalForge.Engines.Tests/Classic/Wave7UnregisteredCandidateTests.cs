using System.Buffers.Binary;
using GalForge.Application;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.Engines.Tests.Classic;

public sealed class Wave7UnregisteredCandidateTests
{
    private static readonly byte[] Payload = "TEST"u8.ToArray();

    private static byte[] Make1x1Bmp(byte r, byte g, byte b)
    {
        byte[] bmp = new byte[58];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), 4);
        bmp[54] = b;
        bmp[55] = g;
        bmp[56] = r;
        return bmp;
    }

    private static byte[] Make1x1Png(byte r, byte g, byte b, byte a)
    {
        using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(1, 1, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul));
        surface.Canvas.Clear(new SkiaSharp.SKColor(r, g, b, a));
        using var img = surface.Snapshot();
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] MakeTinyWav()
    {
        return ClassicWavHelper.CreatePcmWav([1, 2, 3, 4], 22050, 1, 16, 1024);
    }

    private static byte[] CherryXor(byte[] input)
    {
        byte[] output = (byte[])input.Clone();
        for (int i = 0; i + 1 < output.Length; i += 2)
        {
            output[i] = (byte)(input[i + 1] ^ 0x33);
            output[i + 1] = (byte)(input[i] ^ 0xCC);
        }
        return output;
    }

    private static void StrikesKnuthDecrypt(byte[] data, int seed)
    {
        int[] state = new int[56];
        int n = 1;
        state[55] = seed;
        for (int i = 1; i <= 54; i++)
        {
            int pos = 21 * i % 55;
            state[pos] = n;
            n = seed - n;
            if (n < 0) n += 1000000000;
            seed = state[pos];
        }
        void Shuffle()
        {
            for (int i = 1; i <= 24; i++)
            {
                state[i] -= state[i + 31];
                if (state[i] < 0) state[i] += 1000000000;
            }
            for (int i = 25; i <= 55; i++)
            {
                state[i] -= state[i - 24];
                if (state[i] < 0) state[i] += 1000000000;
            }
        }
        Shuffle(); Shuffle(); Shuffle();
        int count = 55;
        for (int i = 0; i + 3 < data.Length; i += 4)
        {
            if (++count > 55) { Shuffle(); count = 1; }
            uint key = (uint)state[count];
            data[i] ^= (byte)(key >> 24);
            data[i + 1] ^= (byte)(key >> 16);
            data[i + 2] ^= (byte)(key >> 8);
            data[i + 3] ^= (byte)key;
        }
    }

    private static FormatRegistry BuildRegistry()
    {
        using var provider = GalForgeServices.BuildServiceProvider();
        return provider.GetRequiredService<FormatRegistry>();
    }

    private static async Task AssertArchiveAsync(IArchiveFormat format, string name, byte[] data, string expectedEntry, byte[] expectedBytes)
    {
        using var src = new MemoryBinarySource(data);
        Assert.True(format.Probe(name, src, Default.Limits).IsMatch, format.FormatId);
        var opened = await format.OpenAsync(name, src, Default);
        Assert.True(opened.IsSuccess, $"{format.FormatId}: {opened.Error?.Message}");
        await using var session = opened.Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Equal(expectedEntry, entry.NormalizedPath);
        var read = await session.OpenEntrySourceAsync(entry.Id, Default);
        Assert.True(read.IsSuccess, $"{format.FormatId}: {read.Error?.Message}");
        await using var entrySrc = read.Value;
        byte[] actual = new byte[entrySrc.Length];
        await entrySrc.ReadExactlyAtAsync(0, actual, CancellationToken.None);
        Assert.Equal(expectedBytes, actual);

        // Truncation, limit, and cancellation checks
        using var truncated = new MemoryBinarySource(data[..Math.Max(1, data.Length / 2)]);
        var truncRes = await format.OpenAsync(name, truncated, Default);
        Assert.False(truncRes.IsSuccess, $"{format.FormatId} should reject truncated input.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await format.OpenAsync(name, src, new() { CancellationToken = new(true) }));
    }

    public static IEnumerable<object[]> ArchiveCases()
    {
        // 1. AdvDxPkdArchiveFormat
        {
            byte key = 0x55;
            byte[] pkd = new byte[8 + 0x88 + 4];
            "PACK"u8.CopyTo(pkd);
            BinaryPrimitives.WriteInt32LittleEndian(pkd.AsSpan(4, 4), 1);
            Encoding.ASCII.GetBytes("a.txt").CopyTo(pkd, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(pkd.AsSpan(8 + 0x80, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(pkd.AsSpan(8 + 0x84, 4), 8 + 0x88);
            for (int i = 8; i < 8 + 0x88; i++) pkd[i] ^= key;
            for (int i = 0; i < 4; i++) pkd[8 + 0x88 + i] = (byte)(Payload[i] ^ key);
            yield return ["archive.advdx.pkd", "a.pkd", pkd, "a.txt", Payload];
        }
        // 2. KScriptKpcArchiveFormat
        {
            byte[] kpc = new byte[0x40 + 4];
            "SCRPACK1"u8.CopyTo(kpc);
            BinaryPrimitives.WriteInt32LittleEndian(kpc.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(kpc.AsSpan(0xC, 4), 0x20);
            Encoding.ASCII.GetBytes("a.bin").CopyTo(kpc, 0x20);
            BinaryPrimitives.WriteUInt32LittleEndian(kpc.AsSpan(0x38, 4), 0x40);
            BinaryPrimitives.WriteUInt32LittleEndian(kpc.AsSpan(0x3C, 4), 4);
            for (int i = 0x20; i < 0x40; i++) kpc[i] ^= 0x45;
            Payload.CopyTo(kpc, 0x40);
            yield return ["archive.kscript.kpc", "a.kpc", kpc, "a.bin", Payload];
        }
        // 3. CarriereScenarioArcArchiveFormat
        {
            byte[] idx = new byte[4 + 0x10C];
            BinaryPrimitives.WriteInt32LittleEndian(idx.AsSpan(0, 4), 1);
            Encoding.ASCII.GetBytes("s.txt").CopyTo(idx, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(4 + 0x104, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(4 + 0x108, 4), 16);
            for (int i = 0; i < idx.Length; i++) idx[i] ^= 0xFF;

            byte[] dataChunk = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(dataChunk.AsSpan(0, 4), 16);
            BinaryPrimitives.WriteInt32LittleEndian(dataChunk.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(dataChunk.AsSpan(8, 4), 4);
            for (int i = 0; i < 4; i++) dataChunk[12 + i] = (byte)(Payload[i] ^ 0xFF);

            byte[] arc = new byte[8 + 12 + idx.Length + dataChunk.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(0, 4), 0xB7BCADBEu);
            BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(4, 4), 0xFFBAA9B6u);
            BinaryPrimitives.WriteUInt32LittleEndian(arc.AsSpan(8, 4), (uint)(12 + idx.Length));
            BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(12, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(arc.AsSpan(16, 4), idx.Length);
            idx.CopyTo(arc, 20);
            dataChunk.CopyTo(arc, 20 + idx.Length);
            yield return ["archive.carriere.scenario", "scenario.arc", arc, "s.txt", Payload];
        }
        // 4. CherryPak2ArchiveFormat
        {
            byte[] pak2 = new byte[0x1C + 0x18 + 4];
            "CHERRY PACK 2.0\0"u8.CopyTo(pak2);
            BinaryPrimitives.WriteInt32LittleEndian(pak2.AsSpan(0x10, 4), 0);
            BinaryPrimitives.WriteInt32LittleEndian(pak2.AsSpan(0x14, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(pak2.AsSpan(0x18, 4), 0x1C + 0x18);
            Encoding.ASCII.GetBytes("c.bin").CopyTo(pak2, 0x1C);
            BinaryPrimitives.WriteUInt32LittleEndian(pak2.AsSpan(0x1C + 0x10, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(pak2.AsSpan(0x1C + 0x14, 4), 4);
            Payload.CopyTo(pak2, 0x1C + 0x18);
            yield return ["archive.cherry.pak2", "a.pak", pak2, "c.bin", Payload];
        }
        // 5. HspDpmArchiveFormat
        {
            byte[] dpm = new byte[0x30 + 4];
            "DPMX"u8.CopyTo(dpm);
            BinaryPrimitives.WriteUInt32LittleEndian(dpm.AsSpan(4, 4), 0x30);
            BinaryPrimitives.WriteInt32LittleEndian(dpm.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(dpm.AsSpan(0xC, 4), 0);
            Encoding.ASCII.GetBytes("h.txt").CopyTo(dpm, 0x10);
            BinaryPrimitives.WriteUInt32LittleEndian(dpm.AsSpan(0x10 + 0x18, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(dpm.AsSpan(0x10 + 0x1C, 4), 4);
            Payload.CopyTo(dpm, 0x30);
            yield return ["archive.hsp.dpm", "data.dpm", dpm, "h.txt", Payload];
        }
        // 6. StudioEgoPak0ArchiveFormat
        {
            byte[] nameBytes = "ego.bin"u8.ToArray();
            int tableSize = 0x10 + 8 + 0x10 + 1 + nameBytes.Length;
            byte[] pak0 = new byte[tableSize + 4];
            "PAK0"u8.CopyTo(pak0);
            BinaryPrimitives.WriteUInt32LittleEndian(pak0.AsSpan(4, 4), (uint)tableSize);
            BinaryPrimitives.WriteInt32LittleEndian(pak0.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(pak0.AsSpan(0xC, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(pak0.AsSpan(0x10, 4), -1);
            BinaryPrimitives.WriteInt32LittleEndian(pak0.AsSpan(0x14, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(pak0.AsSpan(0x18, 4), (uint)tableSize);
            BinaryPrimitives.WriteUInt32LittleEndian(pak0.AsSpan(0x1C, 4), 4);
            pak0[0x28] = (byte)nameBytes.Length;
            nameBytes.CopyTo(pak0, 0x29);
            Payload.CopyTo(pak0, tableSize);
            yield return ["archive.ego.pak0", "data.pak", pak0, "ego.bin", Payload];
        }
        // 7. CherryPakArchiveFormat
        {
            byte[] pak = new byte[8 + 0x18 + 4];
            BinaryPrimitives.WriteInt32LittleEndian(pak.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(4, 4), 8 + 0x18);
            Encoding.ASCII.GetBytes("p1.bin").CopyTo(pak, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(8 + 0x10, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(8 + 0x14, 4), 4);
            Payload.CopyTo(pak, 8 + 0x18);
            yield return ["archive.cherry.pak", "a.pak", pak, "p1.bin", Payload];
        }
        // 8. StrikesPckArchiveFormat
        {
            byte[] idx = new byte[16 + 0x38];
            BinaryPrimitives.WriteInt32BigEndian(idx.AsSpan(12, 4), 1);
            Encoding.ASCII.GetBytes("st.bin").CopyTo(idx, 16);
            BinaryPrimitives.WriteUInt32BigEndian(idx.AsSpan(16 + 0x28, 4), 0);
            BinaryPrimitives.WriteUInt32BigEndian(idx.AsSpan(16 + 0x2C, 4), 4);
            BinaryPrimitives.WriteInt32LittleEndian(idx.AsSpan(16 + 0x30, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(16 + 0x34, 4), 4);

            int idxPos = 4;
            int chunkLen = 4 + 4 + 28 + 4 + (idx.Length - 32); // 80
            int total = idxPos + chunkLen + 104;
            byte[] pck = new byte[total];
            Payload.CopyTo(pck, 0);
            BinaryPrimitives.WriteUInt32BigEndian(pck.AsSpan(idxPos, 4), (uint)idx.Length);
            idx.AsSpan(0, 4).CopyTo(pck.AsSpan(idxPos + 4, 4));
            idx.AsSpan(4, 28).CopyTo(pck.AsSpan(idxPos + 8, 28));
            BinaryPrimitives.WriteUInt32BigEndian(pck.AsSpan(idxPos + 36, 4), (uint)idx.Length);
            idx.AsSpan(32).CopyTo(pck.AsSpan(idxPos + 40, idx.Length - 32));

            int seed = 123456;
            byte[] trailer = new byte[100];
            uint len = (uint)total;
            uint chk = len ^ 0xDEFD32D3u;
            trailer[0] = (byte)(chk >> 16);
            trailer[1] = (byte)chk;
            trailer[2] = (byte)(chk >> 8);
            trailer[3] = (byte)(chk >> 24);
            BinaryPrimitives.WriteUInt32BigEndian(trailer.AsSpan(24, 4), len);
            BinaryPrimitives.WriteUInt32BigEndian(trailer.AsSpan(28, 4), (uint)idxPos);
            StrikesKnuthDecrypt(trailer, seed);
            BinaryPrimitives.WriteInt32BigEndian(pck.AsSpan(total - 104, 4), seed);
            trailer.CopyTo(pck, total - 100);
            yield return ["archive.strikes.pck", "a.pck", pck, "0000/st.bin", Payload];
        }
    }

    [Theory]
    [MemberData(nameof(ArchiveCases))]
    public async Task AllCandidateArchivesRoundTrip(string formatId, string name, byte[] data, string entryName, byte[] expected)
    {
        var registry = BuildRegistry();
        var fmt = Assert.Single(registry.ArchiveFormats, f => f.FormatId == formatId);
        await AssertArchiveAsync(fmt, name, data, entryName, expected);
    }

    public static IEnumerable<object[]> ImageCases()
    {
        // 1. BeFAloImageDecoder
        {
            byte[] alo = Make1x1Bmp(10, 20, 30);
            alo[0] = 0;
            alo[1] = 0;
            yield return ["image.bef.alo", "a.alo", alo, new byte[] { 10, 20, 30, 255 }];
        }
        // 2. KScriptKgpImageDecoder
        {
            byte key = 0x25;
            byte[] png = Make1x1Png(40, 50, 60, 255);
            byte[] kgp = new byte[0x14 + png.Length];
            "GRPH"u8.CopyTo(kgp);
            kgp[4] = 0x10;
            kgp[5] = 0x35; // 0x10 ^ 0x35 = 0x25
            for (int i = 0; i < png.Length; i++) kgp[0x14 + i] = (byte)(png[i] ^ key);
            yield return ["image.kscript.kgp", "a.kgp", kgp, new byte[] { 40, 50, 60, 255 }];
        }
        // 3. KScriptKslImageDecoder
        {
            byte key = 0x20;
            byte[] ksl = new byte[0x14 + 4];
            "KSLM"u8.CopyTo(ksl);
            ksl[4] = 0x11;
            ksl[5] = 0x31; // key 0x20
            BinaryPrimitives.WriteInt32LittleEndian(ksl.AsSpan(8, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(ksl.AsSpan(0xC, 4), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(ksl.AsSpan(0x10, 4), 2);
            ksl[0x14] = (byte)(12 ^ key);
            ksl[0x15] = (byte)(34 ^ key);
            ksl[0x16] = (byte)(56 ^ key);
            ksl[0x17] = (byte)(78 ^ key);
            yield return ["image.kscript.ksl", "a.ksl", ksl, new byte[] { 12, 12, 12, 255, 34, 34, 34, 255, 56, 56, 56, 255, 78, 78, 78, 255 }];
        }
        // 4. CherryGrpImageDecoder (v2 uncompressed 24bpp)
        {
            byte[] grp = new byte[0x18 + 3];
            BinaryPrimitives.WriteUInt32LittleEndian(grp.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(grp.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(grp.AsSpan(8, 4), 24);
            BinaryPrimitives.WriteInt32LittleEndian(grp.AsSpan(0xC, 4), 0);
            BinaryPrimitives.WriteInt32LittleEndian(grp.AsSpan(0x10, 4), 3);
            BinaryPrimitives.WriteInt32LittleEndian(grp.AsSpan(0x14, 4), 0x0F0F0F0F);
            grp[0x18] = 90; grp[0x19] = 80; grp[0x1A] = 70; // BGR
            yield return ["image.cherry.grp", "a.grp", grp, new byte[] { 70, 80, 90, 255 }];
        }
        // 5. CherryGrp3ImageDecoder (24bpp LZSS literal)
        {
            byte[] grp3 = new byte[0x28 + 4];
            BinaryPrimitives.WriteInt32LittleEndian(grp3.AsSpan(0, 4), 4);
            BinaryPrimitives.WriteInt32LittleEndian(grp3.AsSpan(4, 4), 3);
            BinaryPrimitives.WriteInt32LittleEndian(grp3.AsSpan(8, 4), 0xFFFF);
            BinaryPrimitives.WriteUInt32LittleEndian(grp3.AsSpan(0x10, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(grp3.AsSpan(0x14, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(grp3.AsSpan(0x18, 4), 24);
            grp3[0x28] = 0x07; grp3[0x29] = 33; grp3[0x2A] = 22; grp3[0x2B] = 11;
            yield return ["image.cherry.grp3", "a.grp", grp3, new byte[] { 11, 22, 33, 255 }];
        }
        // 6. CherryGrpEncImageDecoder (24bpp encrypted header + CherryXor'd LZSS)
        {
            byte[] grpEnc = new byte[0x18 + 4];
            BinaryPrimitives.WriteUInt32LittleEndian(grpEnc.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(grpEnc.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(grpEnc.AsSpan(8, 4), 24);
            BinaryPrimitives.WriteInt32LittleEndian(grpEnc.AsSpan(0xC, 4), 4);
            BinaryPrimitives.WriteInt32LittleEndian(grpEnc.AsSpan(0x10, 4), 3);
            grpEnc[0] ^= 0x5A; grpEnc[1] ^= 0xC3; grpEnc[2] ^= 0x3C; grpEnc[3] ^= 0xA5;
            grpEnc[4] ^= 0x05; grpEnc[5] ^= 0x10; grpEnc[6] ^= 0x42; grpEnc[7] ^= 0x35;
            grpEnc[0x10] ^= 0x5D; grpEnc[0x11] ^= 0x35; grpEnc[0x12] ^= 0x42; grpEnc[0x13] ^= 0xCF;
            CherryXor([0x07, 66, 55, 44]).CopyTo(grpEnc, 0x18);
            yield return ["image.cherry.grpenc", "a.grp", grpEnc, new byte[] { 44, 55, 66, 255 }];
        }
    }

    [Theory]
    [MemberData(nameof(ImageCases))]
    public async Task AllCandidateImagesDecode(string formatId, string name, byte[] data, byte[] expectedRgba)
    {
        var registry = BuildRegistry();
        var dec = Assert.Single(registry.ImageDecoders, d => d.FormatId == formatId);
        using var src = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, src, Default.Limits).IsMatch, formatId);
        var match = registry.MatchImage(name, src, Default.Limits);
        Assert.Equal(formatId, match?.Decoder.FormatId);
        var res = await dec.DecodeAsync(name, src, Default);
        Assert.True(res.IsSuccess, $"{formatId}: {res.Error?.Message}");
        using var set = res.Value;
        Assert.Equal(expectedRgba, Assert.Single(set.Images).Pixels);

        var limited = new OperationContext { Limits = Default.Limits with { MaxDecodedImageBytes = 3 } };
        Assert.False((await dec.DecodeAsync(name, src, limited)).IsSuccess);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync(name, src, new() { CancellationToken = new(true) }));
    }

    [Fact]
    public async Task BeFVzyAudioDecodesAndChecksLimits()
    {
        byte[] expectedWav = MakeTinyWav();
        byte[] vzy = (byte[])expectedWav.Clone();
        vzy.AsSpan(0, 4).Clear();
        vzy.AsSpan(8, 8).Clear();

        var registry = BuildRegistry();
        var dec = Assert.Single(registry.AudioDecoders, d => d.FormatId == "audio.bef.vzy");
        using var src = new MemoryBinarySource(vzy);
        Assert.True(dec.Probe("sound.vzy", src, Default.Limits).IsMatch);
        Assert.Equal("audio.bef.vzy", registry.MatchAudio("sound.vzy", src, Default.Limits)?.Decoder.FormatId);
        var res = await dec.DecodeAsync("sound.vzy", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal(expectedWav, res.Value.Data);

        using var trunc = new MemoryBinarySource(vzy[..^1]);
        Assert.False((await dec.DecodeAsync("sound.vzy", trunc, Default)).IsSuccess);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync("sound.vzy", src, new() { CancellationToken = new(true) }));
    }

    [Fact]
    public void CandidateFormatsDoNotStealStandardFormats()
    {
        var registry = BuildRegistry();

        // Standard PE executable should NOT match HspDpmArchiveFormat.
        byte[] pe = new byte[0x200];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), 0x80);
        "PE\0\0"u8.CopyTo(pe.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x86, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x94, 2), 0x60);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x108, 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x10C, 4), 0x180);
        using (var src = new MemoryBinarySource(pe))
            Assert.NotEqual("archive.hsp.dpm", registry.MatchArchive("game.exe", src, Default.Limits)?.Format.FormatId);

        // Standard ZIP should NOT match any candidate archive.
        byte[] zip = [0x50, 0x4B, 0x03, 0x04, .. new byte[128]];
        using (var src = new MemoryBinarySource(zip))
        {
            var m = registry.MatchArchive("a.zip", src, Default.Limits)?.Format.FormatId ?? "";
            Assert.DoesNotContain("cherry", m);
            Assert.DoesNotContain("strikes", m);
            Assert.DoesNotContain("advdx", m);
            Assert.DoesNotContain("hsp", m);
        }

        // Standard BMP should NOT match BeFAloImageDecoder or Cherry images.
        byte[] bmp = Make1x1Bmp(1, 2, 3);
        using (var src = new MemoryBinarySource(bmp))
        {
            string? m = registry.MatchImage("test.bmp", src, Default.Limits)?.Decoder.FormatId;
            Assert.NotEqual("image.bef.alo", m);
            Assert.NotEqual("image.cherry.grp", m);
        }

        // Plain TXT should NOT match any candidate.
        byte[] txt = "Hello world\r\nThis is a plain text file.\r\n"u8.ToArray();
        using (var src = new MemoryBinarySource(txt))
        {
            Assert.Null(registry.MatchImage("notes.txt", src, Default.Limits));
            Assert.Null(registry.MatchArchive("notes.txt", src, Default.Limits));
        }

        // Unrelated "PACK" file with offset < indexEnd should NOT match AdvDxPkdArchiveFormat.
        byte[] fakePack = new byte[8 + 0x88 + 16];
        "PACK"u8.CopyTo(fakePack);
        BinaryPrimitives.WriteInt32LittleEndian(fakePack.AsSpan(4, 4), 1);
        Encoding.ASCII.GetBytes("bad.bin").CopyTo(fakePack, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(fakePack.AsSpan(8 + 0x80, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(fakePack.AsSpan(8 + 0x84, 4), 0x10); // < indexEnd
        using (var src = new MemoryBinarySource(fakePack))
            Assert.NotEqual("archive.advdx.pkd", registry.MatchArchive("other.pkd", src, Default.Limits)?.Format.FormatId);

        // Standard WAV should NOT match BeFVzyAudioDecoder.
        byte[] wav = MakeTinyWav();
        using (var src = new MemoryBinarySource(wav))
            Assert.NotEqual("audio.bef.vzy", registry.MatchAudio("a.wav", src, Default.Limits)?.Decoder.FormatId);
    }
}
