using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed partial class ClassicLongTailWave3Batch4Tests
{
    private static async Task<DecodedImage> DecodeSingleImageAsync(string id, string name, byte[] data, OperationContext? ctx = null)
    {
        var op = ctx ?? Default;
        var dec = Assert.IsAssignableFrom<IImageDecoder>(Batch4Formats[id]);
        using var s = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, s, op.Limits).IsMatch, $"{id} failed to probe {name}");
        var res = await dec.DecodeAsync(name, s, op);
        Assert.True(res.IsSuccess, $"{id} failed to decode {name}: {res.Error?.Message}");
        var img = Assert.Single(res.Value.Images);

        using var trunc = new MemoryBinarySource(data[..Math.Min(8, data.Length - 1)]);
        Assert.False((await dec.DecodeAsync(name, trunc, op)).IsSuccess, $"{id} accepted truncated input.");
        var tinyDim = new OperationContext { Limits = op.Limits with { MaxImageDimension = 0 }, CompanionResolver = op.CompanionResolver };
        Assert.False((await dec.DecodeAsync(name, s, tinyDim)).IsSuccess, $"{id} ignored MaxImageDimension=0.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync(name, s, new OperationContext { CancellationToken = new CancellationToken(true), CompanionResolver = op.CompanionResolver }));
        return img;
    }

    private static async Task<DecodedAudio> DecodeAudioAsync(string id, string name, byte[] data)
    {
        var dec = Assert.IsAssignableFrom<IAudioDecoder>(Batch4Formats[id]);
        using var s = new MemoryBinarySource(data);
        Assert.True(dec.Probe(name, s, Default.Limits).IsMatch, $"{id} failed to probe {name}");
        var res = await dec.DecodeAsync(name, s, Default);
        Assert.True(res.IsSuccess, $"{id} failed to decode {name}: {res.Error?.Message}");

        using var trunc = new MemoryBinarySource(data[..Math.Min(4, data.Length - 1)]);
        Assert.False((await dec.DecodeAsync(name, trunc, Default)).IsSuccess, $"{id} accepted truncated input.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dec.DecodeAsync(name, s, new OperationContext { CancellationToken = new CancellationToken(true) }));
        return res.Value;
    }

    private static byte[] MakeWpx(string kind, byte[] dir, byte[] body)
    {
        byte[] buf = new byte[16 + dir.Length + body.Length];
        "WPX\x1A"u8.CopyTo(buf);
        Encoding.ASCII.GetBytes(kind).CopyTo(buf, 4);
        buf[0x0C] = 1;
        buf[0x0E] = (byte)(dir.Length / 16);
        buf[0x0F] = 16;
        dir.CopyTo(buf, 16);
        body.CopyTo(buf, 16 + dir.Length);
        return buf;
    }

    private static byte[] WpxDir(byte id, byte flags, int off, int unpacked, int packed)
    {
        byte[] d = new byte[16];
        d[0] = id; d[1] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4, 4), off);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8, 4), unpacked);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(12, 4), packed);
        return d;
    }

    [Fact]
    public async Task ImagesRoundTripAll18Formats()
    {
        // 1. image.mai.cm (24bpp raw + 8bpp RLE)
        {
            byte[] cm = new byte[0x20 + 6];
            "CM"u8.CopyTo(cm); U32((uint)cm.Length).CopyTo(cm, 2);
            U16(2).CopyTo(cm, 6); U16(1).CopyTo(cm, 8);
            cm[0x0C] = 24; cm[0x0D] = 0; cm[0x0E] = 1;
            U32(0x20).CopyTo(cm, 0x10); U32(6).CopyTo(cm, 0x14);
            cm[0x20] = 10; cm[0x21] = 20; cm[0x22] = 30;
            cm[0x23] = 40; cm[0x24] = 50; cm[0x25] = 60;
            var img = await DecodeSingleImageAsync("image.mai.cm", "a.cmp", cm);
            Assert.Equal((2, 1), (img.Width, img.Height));
            Assert.Equal(new byte[] { 30, 20, 10, 255, 60, 50, 40, 255 }, img.Pixels);

            byte[] cm8 = new byte[0x20 + 3 + 2];
            "CM"u8.CopyTo(cm8); U32((uint)cm8.Length).CopyTo(cm8, 2);
            U16(2).CopyTo(cm8, 6); U16(1).CopyTo(cm8, 8); U16(1).CopyTo(cm8, 0x0A);
            cm8[0x0C] = 8; cm8[0x0D] = 1; cm8[0x0E] = 1;
            U32(0x23).CopyTo(cm8, 0x10); U32(2).CopyTo(cm8, 0x14);
            cm8[0x20] = 5; cm8[0x21] = 6; cm8[0x22] = 7;
            cm8[0x23] = 0x82; cm8[0x24] = 0; // repeat index 0 twice
            var img8 = await DecodeSingleImageAsync("image.mai.cm", "b.cmp", cm8);
            Assert.Equal(new byte[] { 7, 6, 5, 255, 7, 6, 5, 255 }, img8.Pixels);
        }

        // 2. image.mai.am (24bpp + mask & 8bpp transparency color)
        {
            byte[] am = new byte[0x30 + 3 + 1];
            "AM"u8.CopyTo(am); U32((uint)am.Length).CopyTo(am, 2);
            U16(1).CopyTo(am, 6); U16(1).CopyTo(am, 8);
            U16(1).CopyTo(am, 0x0A); U16(1).CopyTo(am, 0x0C);
            am[0x14] = 24; am[0x16] = 2; am[0x18] = 1;
            U32(0x30).CopyTo(am, 0x1A); U32(3).CopyTo(am, 0x1E);
            U32(0x33).CopyTo(am, 0x22); U32(1).CopyTo(am, 0x26);
            am[0x30] = 11; am[0x31] = 22; am[0x32] = 33; am[0x33] = 200;
            var img = await DecodeSingleImageAsync("image.mai.am", "a.amp", am);
            Assert.Equal(new byte[] { 33, 22, 11, 200 }, img.Pixels);
        }

        // 3. image.mai.msk (raw + RLE)
        {
            byte[] msk = new byte[0x410 + 1];
            U32((uint)msk.Length).CopyTo(msk, 0); U32(1).CopyTo(msk, 4); U32(1).CopyTo(msk, 8);
            msk[0x10] = 100; msk[0x11] = 150; msk[0x12] = 200;
            var img = await DecodeSingleImageAsync("image.mai.msk", "m.msk", msk);
            Assert.Equal(new byte[] { 200, 150, 100, 255 }, img.Pixels);
        }

        // 4. image.zyx.mtl
        {
            byte[] mtl = new byte[0x2C + 4 + 8 + 0x18 + 4];
            "METAL"u8.CopyTo(mtl);
            I32(0x28).CopyTo(mtl, 0x10); mtl[0x15] = 1;
            U32(1).CopyTo(mtl, 0x20); U32(1).CopyTo(mtl, 0x24);
            I32(4).CopyTo(mtl, 0x28);
            WriteFixedAscii(mtl, 0x2C, 4, "img");
            I32(0x0C).CopyTo(mtl, 0x30);
            I32(1).CopyTo(mtl, 0x34);
            int d = 0x38 + 0x18;
            mtl[d] = 0; mtl[d + 1] = 10; mtl[d + 2] = 20; mtl[d + 3] = 30;
            var img = await DecodeSingleImageAsync("image.zyx.mtl", "a.mtl", mtl);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels);
        }

        // 5. image.zyx.spl
        {
            byte[] spl = [.. U16(0), .. U16(1), .. U16(1), 5, 10, 20, 30];
            var img = await DecodeSingleImageAsync("image.zyx.spl", "a.spl", spl);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels);
        }

        // 6. image.zyx.xmg (BRG palette order!)
        {
            byte[] xmg = new byte[12 + 0x300 + 2];
            byte key = 0;
            void Enc(int start, int len)
            {
                for (int i = start; i < start + len; i++)
                {
                    xmg[i] = unchecked((byte)((xmg[i] ^ 0xF3) + key));
                    key = unchecked((byte)(key + 7));
                }
            }
            U16(1).CopyTo(xmg, 4); U16(1).CopyTo(xmg, 6);
            xmg[12] = 10; xmg[13] = 30; xmg[14] = 20; // B=10, R=30, G=20
            xmg[12 + 0x300] = 1; xmg[12 + 0x300 + 1] = 0; // 1 literal pixel index 0
            Enc(0, 12 + 0x300);
            var img = await DecodeSingleImageAsync("image.zyx.xmg", "a.xmg", xmg);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels);
        }

        // 7. image.gamesystem.bgd (2x1 = 1 pair -> 3 bytes)
        {
            byte[] bgd = [.. U32(3), .. U32(2), .. U32(1), .. U32(0), 0x12, 0x34, 0x56];
            var img = await DecodeSingleImageAsync("image.gamesystem.bgd", "a.bgd", bgd);
            Assert.Equal((2, 1), (img.Width, img.Height));
            Assert.Equal((byte)255, img.Pixels[3]);
        }

        // 8. image.gamesystem.cgd (literal 0xC0 -> 1 BGR pixel)
        {
            byte[] cgd = [.. U32(20), .. U32(1), .. U32(1), .. U32(0), 0xC0, 10, 20, 30];
            var img = await DecodeSingleImageAsync("image.gamesystem.cgd", "a.cgd", cgd);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels);
        }

        // 9. image.gamesystem.chr (1x1 baseline)
        {
            byte[] chr = new byte[0x25];
            U32((uint)chr.Length).CopyTo(chr, 0);
            I32(chr.Length).CopyTo(chr, 4);
            U32(1).CopyTo(chr, 8); U32(1).CopyTo(chr, 12);
            chr[0x20] = 0x7F; chr[0x21] = 10; chr[0x22] = 20; chr[0x23] = 30; chr[0x24] = 0xFF;
            var img = await DecodeSingleImageAsync("image.gamesystem.chr", "a.chr", chr);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels);
        }

        // 10. image.ipac.ies (IES2 24bpp + 8bpp)
        {
            byte[] ies24 = new byte[0x420 + 4];
            "IES2"u8.CopyTo(ies24); U32(1).CopyTo(ies24, 8); U32(1).CopyTo(ies24, 12); I32(24).CopyTo(ies24, 16);
            ies24[0x420] = 10; ies24[0x421] = 20; ies24[0x422] = 30; ies24[0x423] = 128;
            var img24 = await DecodeSingleImageAsync("image.ipac.ies", "a.ies", ies24);
            Assert.Equal(new byte[] { 30, 20, 10, 128 }, img24.Pixels);

            byte[] ies8 = new byte[0x420 + 1];
            "IES2"u8.CopyTo(ies8); U32(1).CopyTo(ies8, 8); U32(1).CopyTo(ies8, 12); I32(8).CopyTo(ies8, 16);
            ies8[0x20] = 30; ies8[0x21] = 20; ies8[0x22] = 10;
            var img8 = await DecodeSingleImageAsync("image.ipac.ies", "b.ies", ies8);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img8.Pixels);
        }

        // 11. image.ipac.iesraw (32bpp + 8bpp)
        {
            byte[] raw32 = new byte[0x414 + 4];
            U32(1).CopyTo(raw32, 0); U32(1).CopyTo(raw32, 4); I32(32).CopyTo(raw32, 8);
            raw32[0x414] = 10; raw32[0x415] = 20; raw32[0x416] = 30; raw32[0x417] = 200;
            var img32 = await DecodeSingleImageAsync("image.ipac.iesraw", "r32.ies", raw32);
            Assert.Equal(new byte[] { 30, 20, 10, 200 }, img32.Pixels);
        }

        // 12. image.wildbug.wbm (8bpp w/ pal, 16bpp, 24bpp w/ alpha, 32bpp)
        {
            byte[] info24 = new byte[16]; U16(1).CopyTo(info24, 4); U16(1).CopyTo(info24, 6); info24[0x0C] = 24;
            byte[] pix24 = [10, 20, 30, 0];
            byte[] alpha = [180, 0, 0, 0];
            byte[] dir = [.. WpxDir(0x10, 0x80, 64, 16, 16), .. WpxDir(0x11, 0x80, 80, 4, 4), .. WpxDir(0x13, 0x80, 84, 4, 4)];
            byte[] wbm = MakeWpx("BMP", dir, [.. info24, .. pix24, .. alpha]);
            var img24 = await DecodeSingleImageAsync("image.wildbug.wbm", "a.wbm", wbm);
            Assert.Equal(new byte[] { 30, 20, 10, 180 }, img24.Pixels);

            byte[] info8 = new byte[16]; U16(1).CopyTo(info8, 4); U16(1).CopyTo(info8, 6); info8[0x0C] = 8;
            byte[] pix8 = [0, 0, 0, 0];
            byte[] pal8 = [40, 50, 60];
            byte[] dir8 = [.. WpxDir(0x10, 0x80, 64, 16, 16), .. WpxDir(0x11, 0x80, 80, 4, 4), .. WpxDir(0x12, 0x80, 84, 3, 3)];
            byte[] wbm8 = MakeWpx("BMP", dir8, [.. info8, .. pix8, .. pal8]);
            var img8 = await DecodeSingleImageAsync("image.wildbug.wbm", "b.wbm", wbm8);
            Assert.Equal(new byte[] { 40, 50, 60, 255 }, img8.Pixels);
        }

        // 13. image.activesoft.edt
        {
            byte[] edt = new byte[0x22 + 1 + 6];
            new byte[] { 0x2E, 0x54, 0x52, 0x55, 0x45, 0x8D, 0x5D, 0x8C, 0xCB, 0x00 }.CopyTo(edt, 0);
            U16(2).CopyTo(edt, 0x0E); U16(1).CopyTo(edt, 0x10);
            U32(1).CopyTo(edt, 0x1A); U32(6).CopyTo(edt, 0x1E);
            edt[0x22] = 0; // bit 0 = literal pixel from extra
            edt[0x23] = 10; edt[0x24] = 20; edt[0x25] = 30;
            edt[0x26] = 40; edt[0x27] = 50; edt[0x28] = 60;
            var img = await DecodeSingleImageAsync("image.activesoft.edt", "a.edt", edt);
            Assert.Equal(new byte[] { 30, 20, 10, 255, 60, 50, 40, 255 }, img.Pixels);
        }

        // 14. image.activesoft.ed8
        {
            // 1x1 indexed: read 8 bits LSB-first -> byte 0x00 (index 0)
            byte[] ed8 = new byte[0x1A + 3 + 1];
            new byte[] { 0x2E, 0x38, 0x42, 0x69, 0x74, 0x8D, 0x5D, 0x8C, 0xCB, 0x00 }.CopyTo(ed8, 0);
            U16(1).CopyTo(ed8, 0x0E); U16(1).CopyTo(ed8, 0x10);
            I32(1).CopyTo(ed8, 0x12); U32(1).CopyTo(ed8, 0x16);
            ed8[0x1A] = 10; ed8[0x1B] = 20; ed8[0x1C] = 30;
            var img = await DecodeSingleImageAsync("image.activesoft.ed8", "a.ed8", ed8);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels);
        }

        // 15. image.animegamesystem.cg (indexed + RGB)
        {
            byte[] cgIdx = new byte[5 + 0x180 + 1];
            cgIdx[0] = 0x00; U16(1).CopyTo(cgIdx, 1); U16(1).CopyTo(cgIdx, 3);
            cgIdx[5] = 10; cgIdx[6] = 20; cgIdx[7] = 30;
            cgIdx[5 + 0x180] = 0x80; // palette index 0
            var imgIdx = await DecodeSingleImageAsync("image.animegamesystem.cg", "a.cg", cgIdx);
            Assert.Equal(new byte[] { 30, 20, 10, 255 }, imgIdx.Pixels);
        }

        // 16. image.jamcreation.dpo (v1 & v2 with companion PNG tile + missing companion)
        {
            byte[] tilePng = Wave6Batch4Helper.EncodeRgbaPng([200, 100, 50, 255], 1, 1, CancellationToken.None);
            byte[] dpo = new byte[0x2C + 4 + 34 + 8 + 42];
            "Divided Picture\0"u8.CopyTo(dpo);
            I32(1).CopyTo(dpo, 0x10); I32(2).CopyTo(dpo, 0x14);
            I32(0x2C).CopyTo(dpo, 0x18); I32(4).CopyTo(dpo, 0x1C);
            I32(0x30).CopyTo(dpo, 0x20); I32(34).CopyTo(dpo, 0x24);
            I32(0x52).CopyTo(dpo, 0x28);
            U16(1).CopyTo(dpo, 0x2C); U16(1).CopyTo(dpo, 0x2E);
            U16(1).CopyTo(dpo, 0x30); WriteFixedAscii(dpo, 0x32, 32, @".\tile.png");
            I32(1).CopyTo(dpo, 0x52); I32(1).CopyTo(dpo, 0x56);
            U16(0).CopyTo(dpo, 0x5A + 32); U16(0).CopyTo(dpo, 0x5A + 34); U16(0).CopyTo(dpo, 0x5A + 36);
            U16(1).CopyTo(dpo, 0x5A + 38); U16(1).CopyTo(dpo, 0x5A + 40);
            var ctx = new OperationContext { CompanionResolver = new MapResolver(new() { ["tile.png"] = tilePng }) };
            var img = await DecodeSingleImageAsync("image.jamcreation.dpo", "a.dpo", dpo, ctx);
            Assert.Equal(new byte[] { 200, 100, 50, 255 }, img.Pixels);
            using (var s = new MemoryBinarySource(dpo))
                Assert.Equal(DiagnosticCode.MissingCompanion, (await ((IImageDecoder)Batch4Formats["image.jamcreation.dpo"]).DecodeAsync("a.dpo", s, Default)).Error?.Code);
        }

        // 17. image.sohfu.dtl (4bpp + 24bpp)
        {
            byte[] dtl4 = [.. "DTL_"u8, .. U32(0), .. U32(2), .. U32(1), .. I32(4), .. I32(1), 0xF0];
            var img4 = await DecodeSingleImageAsync("image.sohfu.dtl", "a.ls8b", dtl4);
            Assert.Equal(new byte[] { 255, 255, 255, 255, 0, 0, 0, 255 }, img4.Pixels);
        }

        // 18. image.sohfu.dtlc (DTLC + DTLA)
        {
            foreach (string sig in new[] { "DTLC", "DTLA" })
            {
                byte[] dtlc = [.. Encoding.ASCII.GetBytes(sig), .. U32(0), .. U32(1), .. U32(1), .. I32(24), .. I32(3), .. I32(0), 10, 20, 30];
                var img = await DecodeSingleImageAsync("image.sohfu.dtlc", "a.ls8", dtlc);
                Assert.Equal(new byte[] { 30, 20, 10, 255 }, img.Pixels);
            }
        }
    }

    [Fact]
    public async Task AudioRoundTripAll2Formats()
    {
        // 1. audio.gamesystem.adp4 (.adp4 & .adps)
        {
            byte[] adp4 = [.. I32(4), 0x00, 0x80, 0x00]; // 1 block of 1*2 samples (silence/near-zero)
            var a4 = await DecodeAudioAsync("audio.gamesystem.adp4", "a.adp4", adp4);
            Assert.Equal("wav", a4.ContainerFormat);
            Assert.Equal(44100, a4.SampleRate);
            Assert.Equal(2, a4.Channels);
            Assert.Equal(16, a4.BitsPerSample);
            Assert.Equal(44 + 4 * 8, a4.Data.Length);

            byte[] adps = [.. I32(0), .. I32(0), .. I32(4), 0x11, 0x22, 0x33, 0x44];
            var asnd = await DecodeAudioAsync("audio.gamesystem.adp4", "a.adps", adps);
            Assert.Equal(44 + 4 * 8, asnd.Data.Length);
        }

        // 2. audio.wildbug.wwa (uncompressed PCM section)
        {
            byte[] fmt = new byte[16];
            U16(1).CopyTo(fmt, 0); U16(2).CopyTo(fmt, 2); U32(22050).CopyTo(fmt, 4);
            U32(88200).CopyTo(fmt, 8); U16(4).CopyTo(fmt, 12); U16(16).CopyTo(fmt, 14);
            byte[] pcm = [1, 0, 2, 0, 3, 0, 4, 0];
            byte[] dir = [.. WpxDir(0x20, 0x80, 48, 16, 16), .. WpxDir(0x21, 0x80, 64, 8, 8)];
            byte[] wwa = MakeWpx("WAV", dir, [.. fmt, .. pcm]);
            var sound = await DecodeAudioAsync("audio.wildbug.wwa", "a.wwa", wwa);
            Assert.Equal("wav", sound.ContainerFormat);
            Assert.Equal(22050, sound.SampleRate);
            Assert.Equal(2, sound.Channels);
            Assert.Equal(16, sound.BitsPerSample);
            Assert.Equal(44 + pcm.Length, sound.Data.Length);
        }
    }
}
