using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class ClassicWave5MediaTests
{
    private static async Task<DecodedImageSet> DecodeImage(IImageDecoder d, string name, byte[] bytes, ICompanionResolver? resolver = null)
    {
        using var s = new MemoryBinarySource(bytes);
        Assert.True(d.Probe(name, s, Default.Limits).IsMatch, $"{d.FormatId} failed Probe on {name}");
        var ctx = new OperationContext { CompanionResolver = resolver };
        var res = await d.DecodeAsync(name, s, ctx);
        Assert.True(res.IsSuccess, $"{d.FormatId}: {res.Error?.Message}");
        return res.Value;
    }

    private sealed class MapCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativePath, OperationContext context) =>
            files.TryGetValue(relativePath, out var data)
                ? ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)))
                : ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, "Not found."));
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string relativePath, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);
    }

    private static byte[] MakePng(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] MakeBmp24Unpadded(int w, int h, byte r, byte g, byte b)
    {
        byte[] bmp = new byte[54 + w * h * 3];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), w);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), h);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 24);
        for (int i = 54; i < bmp.Length; i += 3) { bmp[i] = b; bmp[i + 1] = g; bmp[i + 2] = r; }
        return bmp;
    }

    private static byte[] EncodeEpaLiterals(byte[] data)
    {
        var list = new List<byte>();
        for (int i = 0; i < data.Length; i += 15)
        {
            int n = Math.Min(15, data.Length - i);
            list.Add((byte)n);
            for (int j = 0; j < n; j++) list.Add(data[i + j]);
        }
        return [.. list];
    }

    private static byte[] EncodeRiddleCmpLiterals(byte[] data)
    {
        var bytes = new List<byte>();
        int cur = 0, bits = 0;
        void Write(int v, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                cur = (cur << 1) | ((v >> i) & 1);
                if (++bits == 8) { bytes.Add((byte)cur); cur = 0; bits = 0; }
            }
        }
        foreach (byte b in data) { Write(1, 1); Write(b, 8); }
        if (bits > 0) bytes.Add((byte)(cur << (8 - bits)));
        return [.. bytes];
    }

    private static byte[] EncodeLzssLiterals(byte[] data)
    {
        var list = new List<byte>();
        for (int i = 0; i < data.Length; i += 8)
        {
            list.Add(0xFF);
            for (int j = 0; j < 8 && i + j < data.Length; j++) list.Add(data[i + j]);
        }
        return [.. list];
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    public async Task PajamasEpa_DecodesAllColorTypesAndModes(byte colorType, byte mode)
    {
        byte[] hdr = new byte[mode == 2 ? 0x18 : 0x10];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0), mode == 2 ? 0x02015045u : 0x01015045u);
        hdr[4] = colorType;
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), 2);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(12), 1);
        if (mode == 2)
        {
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x10), 12);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x14), -4);
        }

        byte[] pal = new byte[0x300];
        pal[3] = 20; pal[4] = 100; pal[5] = 200; // BGR for index 1 -> RGB (200, 100, 20)
        byte[] stream = colorType switch
        {
            0 => [..pal, ..EncodeEpaLiterals([1, 1])],
            4 => [..pal, ..EncodeEpaLiterals([1, 1]), ..EncodeEpaLiterals([128, 255])],
            1 => EncodeEpaLiterals([20, 20, 100, 100, 200, 200]), // planar B, G, R
            2 => EncodeEpaLiterals([20, 20, 100, 100, 200, 200, 180, 255]), // planar B, G, R, A
            3 => EncodeEpaLiterals([0, 0, 0xF8, 0xF8]), // plane 0/1 -> non-zero 565
            _ => throw new ArgumentOutOfRangeException(nameof(colorType))
        };

        using var set = await DecodeImage(new PajamasEpaImageDecoder(), "test.epa", [..hdr, ..stream]);
        var img = Assert.Single(set.Images);
        Assert.Equal(2, img.Width);
        Assert.Equal(1, img.Height);
        if (mode == 2) { Assert.Equal(12, img.OffsetX); Assert.Equal(-4, img.OffsetY); }
        if (colorType is 0 or 1)
            Assert.Equal([200, 100, 20, 255], img.Pixels[..4]);
        else if (colorType == 4)
            Assert.Equal([200, 100, 20, 128], img.Pixels[..4]);
        else if (colorType == 2)
            Assert.Equal([200, 100, 20, 180], img.Pixels[..4]);
    }

    [Fact]
    public async Task NSystemMgd_Modes0_1_2()
    {
        byte[] MakeMgd(int mode, byte[] payload, int unpacked)
        {
            byte[] h = new byte[0x1C];
            "MGD "u8.CopyTo(h);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(4), 0x1C);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0xC), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0xE), 1);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x10), unpacked);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x18), mode);
            return [..h, ..I(payload.Length), ..payload];
        }

        // Mode 0 opaque (alpha all 0 -> A=255)
        using (var s0 = await DecodeImage(new NSystemMgdImageDecoder(), "m0.mgd", MakeMgd(0, [10, 20, 30, 0, 40, 50, 60, 0], 8)))
            Assert.Equal([30, 20, 10, 255], s0.Images[0].Pixels[..4]);

        // Mode 1 RLE alpha + literal color
        byte[] alphaStream = [0x01, 0x80, 200]; // signed -32767 -> run 2? No, 0x8001 = -32767 = 0x0001 + 1 = 2
        byte[] colorStream = [2, 11, 22, 33, 44, 55, 66];
        byte[] m1Payload = [..I(alphaStream.Length), ..alphaStream, ..I(colorStream.Length), ..colorStream];
        using (var s1 = await DecodeImage(new NSystemMgdImageDecoder(), "m1.mgd", MakeMgd(1, m1Payload, 8)))
            Assert.Equal([33, 22, 11, 200], s1.Images[0].Pixels[..4]);

        // Mode 2 embedded PNG
        byte[] png = MakePng(2, 1, new SKColor(200, 100, 50, 255));
        using (var s2 = await DecodeImage(new NSystemMgdImageDecoder(), "m2.mgd", MakeMgd(2, png, 8)))
            Assert.Equal([200, 100, 50, 255], s2.Images[0].Pixels[..4]);
    }

    [Fact]
    public async Task FrontWingFwgi_DirectAndFweiCompanion()
    {
        byte[] bmp = MakeBmp24Unpadded(4, 2, 220, 110, 55);
        byte[] fwgi = new byte[0x1B0 + bmp.Length];
        "FWGI"u8.CopyTo(fwgi);
        BinaryPrimitives.WriteInt32LittleEndian(fwgi.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(fwgi.AsSpan(0x0C), 5);
        BinaryPrimitives.WriteInt32LittleEndian(fwgi.AsSpan(0x10), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(fwgi.AsSpan(0x128), 0x1B0 - 4);
        BinaryPrimitives.WriteUInt32LittleEndian(fwgi.AsSpan(0x12C), (uint)bmp.Length);
        bmp.CopyTo(fwgi, 0x1B0);

        using (var direct = await DecodeImage(new FrontWingFwgiImageDecoder(), "cg.fg", fwgi))
        {
            Assert.Equal(5, direct.Images[0].OffsetX);
            Assert.Equal(7, direct.Images[0].OffsetY);
            Assert.Equal([220, 110, 55, 255], direct.Images[0].Pixels[..4]);
        }

        // FWEI raw and zlib-compressed
        foreach (bool compressed in new[] { false, true })
        {
            byte[] full = compressed ? Z(fwgi) : fwgi;
            byte[] fge = new byte[0x818];
            int c1 = 16, c2Off = 32, c2 = 16;
            BinaryPrimitives.WriteInt32LittleEndian(fge.AsSpan(0), c1);
            full.AsSpan(0, c1).CopyTo(fge.AsSpan(4));
            BinaryPrimitives.WriteInt32LittleEndian(fge.AsSpan(0x404), c2Off);
            BinaryPrimitives.WriteInt32LittleEndian(fge.AsSpan(0x408), c2);
            full.AsSpan(c2Off, c2).CopyTo(fge.AsSpan(0x40C));
            BinaryPrimitives.WriteInt32LittleEndian(fge.AsSpan(0x810), compressed ? 1 : 0);

            byte[] fg = [.."FWEI\0"u8, ..full[c1..c2Off], ..full[(c2Off + c2)..]];
            var resolver = new MapCompanionResolver(new() { ["dir/cg.fge"] = fge });
            using var res = await DecodeImage(new FrontWingFwgiImageDecoder(), "dir/cg.fg", fg, resolver);
            Assert.Equal([220, 110, 55, 255], res.Images[0].Pixels[..4]);
        }
    }

    [Fact]
    public async Task KeyCz_Versions0_1_2_3_4_AndOffset()
    {
        static byte[] WrapCz1(byte[] raw)
        {
            byte[] pairs = new byte[raw.Length * 2];
            for (int i = 0; i < raw.Length; i++) pairs[i * 2] = raw[i];
            return [..I(1), ..I(raw.Length), ..I(raw.Length), ..pairs];
        }
        static byte[] CzHeader(int ver, ushort w, ushort h, ushort bpp, short ox = 0, short oy = 0)
        {
            int hl = ox != 0 || oy != 0 ? 0x1C : 0x10;
            byte[] hdr = new byte[hl];
            hdr[0] = (byte)'C'; hdr[1] = (byte)'Z'; hdr[2] = (byte)('0' + ver);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4), (uint)hl);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(8), w);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(10), h);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(12), bpp);
            if (hl > 0x18)
            {
                BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x10), ox);
                BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x12), oy);
            }
            return hdr;
        }

        byte[] rgba2x3 =
        [
            10, 20, 30, 255, 40, 50, 60, 200,
            10, 20, 30, 255, 40, 50, 60, 200,
            10, 20, 30, 255, 40, 50, 60, 200
        ];
        using (var c0 = await DecodeImage(new KeyCzImageDecoder(), "a.cz0", [..CzHeader(0, 2, 3, 32, 3, -2), ..rgba2x3]))
        {
            Assert.Equal(3, c0.Images[0].OffsetX);
            Assert.Equal(-2, c0.Images[0].OffsetY);
            Assert.Equal(rgba2x3, c0.Images[0].Pixels);
        }
        using (var c1 = await DecodeImage(new KeyCzImageDecoder(), "a.cz1", [..CzHeader(1, 2, 3, 32), ..WrapCz1(rgba2x3)]))
            Assert.Equal(rgba2x3, c1.Images[0].Pixels);

        byte[] pal = new byte[0x400];
        pal[4] = 99; pal[5] = 88; pal[6] = 77; pal[7] = 123;
        byte[] idx8 = [1, 1, 1, 1];
        using (var c2 = await DecodeImage(new KeyCzImageDecoder(), "a.cz2", [..CzHeader(2, 4, 1, 8), ..pal, ..WrapCz1(idx8)]))
            Assert.Equal([99, 88, 77, 123], c2.Images[0].Pixels[..4]);

        byte[] cz3Raw = [10, 20, 30, 255, 1, 2, 3, 0]; // 1x2, third = (2+2)/3 = 1 -> row 1 unchanged
        using (var c3 = await DecodeImage(new KeyCzImageDecoder(), "a.cz3", [..CzHeader(3, 1, 2, 32), ..WrapCz1(cz3Raw)]))
            Assert.Equal([10, 20, 30, 255, 1, 2, 3, 0], c3.Images[0].Pixels);

        // CZ4: 1x3 so third = (3+2)/3 = 1 (Wait: 1x4 -> third = 2, row 1 delta adds row 0)
        byte[] cz4Raw = [10, 20, 30, 5, 5, 5, 100, 100, 100, 1, 1, 1, 200, 10, 150, 20];
        using (var c4 = await DecodeImage(new KeyCzImageDecoder(), "a.cz4", [..CzHeader(4, 1, 4, 32), ..WrapCz1(cz4Raw)]))
        {
            Assert.Equal([10, 20, 30, 200], c4.Images[0].Pixels[..4]);
            Assert.Equal([15, 25, 35, 210], c4.Images[0].Pixels[4..8]);
        }
    }

    [Fact]
    public async Task BishopBsg_ModesAndComposition()
    {
        static byte[] MakeBsg(byte colorMode, byte compMode, byte[] payload, byte[]? pal = null, bool wrapComp = false)
        {
            byte[] h = new byte[0x40];
            "BSS-Graphics\0"u8.CopyTo(h);
            int unpacked = colorMode == 2 ? 2 : 8;
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x12), unpacked);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0x16), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0x18), 2);
            BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(0x20), 4);
            BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(0x22), 6);
            h[0x30] = colorMode;
            h[0x31] = compMode;
            int dataOff = 0x40 + (pal?.Length ?? 0);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x32), dataOff);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x36), payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x3A), pal is not null ? 0x40 : 0);
            byte[] body = [..h, ..(pal ?? []), ..payload];
            if (!wrapComp) return body;
            byte[] comp = new byte[0x20];
            "BSS-Composition\0"u8.CopyTo(comp);
            comp[0x11] = 1;
            return [..comp, ..body];
        }

        // Bottom-up 1x2 BGRA: row0=(B=10,G=20,R=30,A=200), row1=(B=1,G=2,R=3,A=255)
        byte[] raw0 = [10, 20, 30, 200, 1, 2, 3, 255];
        using (var s0 = await DecodeImage(new BishopBsgImageDecoder(), "a.bsg", MakeBsg(0, 0, raw0, wrapComp: true)))
        {
            Assert.Equal([3, 2, 1, 255], s0.Images[0].Pixels[..4]); // flipped top row
            Assert.Equal([30, 20, 10, 200], s0.Images[0].Pixels[4..8]);
            Assert.Equal(4, s0.Images[0].OffsetX);
        }

        // Mode 1 RLE (3 channels, each literal 2 bytes)
        byte[] rle1 = [..I(3), 1, 10, 1, ..I(3), 1, 20, 2, ..I(3), 1, 30, 3];
        using (var s1 = await DecodeImage(new BishopBsgImageDecoder(), "b.bsg", MakeBsg(1, 1, rle1)))
            Assert.Equal([3, 2, 1, 255], s1.Images[0].Pixels[..4]);

        // Mode 2 LZ with palette (control=0xEE)
        byte[] pal = new byte[0x400];
        pal[4] = 5; pal[5] = 15; pal[6] = 25;
        pal[8] = 6; pal[9] = 16; pal[10] = 26;
        byte[] lz2 = [0xEE, ..I(7), 1, 0]; // deltas: 1, 1+0=1
        using (var s2 = await DecodeImage(new BishopBsgImageDecoder(), "c.bsg", MakeBsg(2, 2, lz2, pal)))
            Assert.Equal([25, 15, 5, 255], s2.Images[0].Pixels[..4]);
    }

    [Fact]
    public async Task RiddleSoftGcp_And_Gpk2Gfb_And_KeyOggPak()
    {
        byte[] oddBmp = MakeBmp24Unpadded(3, 2, 210, 120, 30);
        byte[] packed = EncodeRiddleCmpLiterals(oddBmp);
        byte[] gcp = [.."CMP1"u8, ..I(oddBmp.Length), ..I(packed.Length), ..packed];
        using (var gs = await DecodeImage(new RiddleSoftGcpImageDecoder(), "odd.gcp", gcp))
        {
            Assert.Equal(3, gs.Images[0].Width);
            Assert.Equal(2, gs.Images[0].Height);
            Assert.Equal([210, 120, 30, 255], gs.Images[0].Pixels[..4]);
        }

        // GFB 8bpp palette + LZSS
        byte[] gfbPal = new byte[0x400];
        gfbPal[4] = 10; gfbPal[5] = 20; gfbPal[6] = 30;
        byte[] gfbPx = EncodeLzssLiterals([1, 1]);
        byte[] gfbHdr = new byte[0x40];
        "GFB "u8.CopyTo(gfbHdr);
        BinaryPrimitives.WriteInt32LittleEndian(gfbHdr.AsSpan(0x0C), gfbPx.Length);
        BinaryPrimitives.WriteInt32LittleEndian(gfbHdr.AsSpan(0x10), 2);
        BinaryPrimitives.WriteInt32LittleEndian(gfbHdr.AsSpan(0x14), 0x440);
        BinaryPrimitives.WriteInt32LittleEndian(gfbHdr.AsSpan(0x1C), 2);
        BinaryPrimitives.WriteInt32LittleEndian(gfbHdr.AsSpan(0x20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(gfbHdr.AsSpan(0x26), 8);
        using (var gf = await DecodeImage(new Gpk2GfbImageDecoder(), "p.gfb", [..gfbHdr, ..gfbPal, ..gfbPx]))
            Assert.Equal([30, 20, 10, 255], gf.Images[0].Pixels[..4]);

        // GFB 16bpp, 24bpp, 32bpp raw
        foreach (ushort bpp in new ushort[] { 16, 24, 32 })
        {
            byte[] px = bpp switch
            {
                16 => [0x00, 0xF8],
                24 => [5, 15, 25],
                _ => [5, 15, 25, 128]
            };
            byte[] h = new byte[0x40];
            "GFB "u8.CopyTo(h);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x10), px.Length);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x14), 0x40);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x1C), 1);
            BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x20), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0x26), bpp);
            using var s = await DecodeImage(new Gpk2GfbImageDecoder(), "r.gfb", [..h, ..px]);
            Assert.Equal(bpp == 16 ? (byte)255 : (byte)25, s.Images[0].Pixels[0]);
            Assert.Equal(bpp == 32 ? (byte)128 : (byte)255, s.Images[0].Pixels[3]);
        }

        // Key OGGPAK audio + reject non-Ogg
        byte[] ogg = [.."OggS"u8, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] pak = [.."OGGPAK"u8, ..new byte[5], ..I(ogg.Length), ..ogg];
        var dec = new KeyOggPakAudioDecoder();
        using (var src = new MemoryBinarySource(pak))
        {
            Assert.True(dec.Probe("bgm.oggpak", src, Default.Limits).IsMatch);
            var audio = await dec.DecodeAsync("bgm.oggpak", src, Default);
            Assert.True(audio.IsSuccess);
            Assert.Equal(".ogg", audio.Value.SuggestedExtension);
            Assert.Equal(ogg, audio.Value.Data);
        }
        byte[] badPak = [.."OGGPAK"u8, ..new byte[5], ..I(4), .."NOPE"u8];
        using (var badSrc = new MemoryBinarySource(badPak))
        {
            Assert.False(dec.Probe("bad.oggpak", badSrc, Default.Limits).IsMatch);
            Assert.False((await dec.DecodeAsync("bad.oggpak", badSrc, Default)).IsSuccess);
        }
    }
}
