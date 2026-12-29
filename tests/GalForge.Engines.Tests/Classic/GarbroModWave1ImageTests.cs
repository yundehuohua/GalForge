using System.Buffers.Binary;
using System.IO.Compression;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class GarbroModWave1ImageTests
{
    private sealed class MapCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context) =>
            files.TryGetValue(referencePath, out byte[]? data)
                ? ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)))
                : ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, "Missing."));

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryOrEmpty, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToList());
    }

    private static byte[] LzssLiteralOnly(ReadOnlySpan<byte> raw)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < raw.Length; i += 8)
        {
            int count = Math.Min(8, raw.Length - i);
            byte mask = (byte)((1 << count) - 1);
            ms.WriteByte(mask);
            ms.Write(raw.Slice(i, count));
        }
        return ms.ToArray();
    }

    private static byte[] BuildAkb(int w, int h, bool bpp32, bool hasAlpha, byte[] rgba, string? baseName = null,
        int ox = 0, int oy = 0, int? innerW = null, int? innerH = null, byte[]? bg = null)
    {
        int iw = innerW ?? w;
        int ih = innerH ?? h;
        int ps = bpp32 ? 4 : 3;
        uint flags = (bpp32 ? 0u : 0x40000000u) | (bpp32 && hasAlpha ? 0x80000000u : 0u);
        bool inc = baseName is not null;
        int hdrLen = inc ? 0x40 : 0x20;
        byte[] topDown = new byte[iw * ih * ps];
        for (int y = 0; y < ih; y++)
        {
            for (int x = 0; x < iw; x++)
            {
                int sp = ((oy + y) * w + (ox + x)) * 4;
                int dp = (y * iw + x) * ps;
                topDown[dp] = rgba[sp + 2];
                topDown[dp + 1] = rgba[sp + 1];
                topDown[dp + 2] = rgba[sp];
                if (ps == 4) topDown[dp + 3] = rgba[sp + 3];
            }
        }
        int innerStride = iw * ps;
        byte[] delta = (byte[])topDown.Clone();
        for (int i = delta.Length - 1; i >= innerStride; i--)
            delta[i] = unchecked((byte)(delta[i] - delta[i - innerStride]));
        for (int i = innerStride - 1; i >= ps; i--)
            delta[i] = unchecked((byte)(delta[i] - delta[i - ps]));

        byte[] bottomUp = new byte[delta.Length];
        for (int r = 0; r < ih; r++)
            delta.AsSpan((ih - 1 - r) * innerStride, innerStride).CopyTo(bottomUp.AsSpan(r * innerStride, innerStride));

        using var ms = new MemoryStream();
        ms.Write(inc ? "AKB+"u8 : "AKB "u8);
        ms.Write(BitConverter.GetBytes((ushort)w));
        ms.Write(BitConverter.GetBytes((ushort)h));
        ms.Write(BitConverter.GetBytes(flags));
        ms.Write(bg ?? [0, 0, 0, 0]);
        ms.Write(I(ox));
        ms.Write(I(oy));
        ms.Write(I(ox + iw));
        ms.Write(I(oy + ih));
        if (inc)
        {
            byte[] nb = new byte[0x20];
            Encoding.ASCII.GetBytes(baseName!).AsSpan().CopyTo(nb);
            ms.Write(nb);
        }
        if (iw > 0 && ih > 0)
            ms.Write(LzssLiteralOnly(bottomUp));
        Assert.Equal(hdrLen + (iw > 0 && ih > 0 ? LzssLiteralOnly(bottomUp).Length : 0), ms.Length);
        return ms.ToArray();
    }

    private static byte[] EncodeSkiaImage(int w, int h, byte[] rgba, SKEncodedImageFormat fmt)
    {
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bmp.GetPixels(), rgba.Length);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(fmt, 100);
        return data.ToArray();
    }

    private static byte[] BuildG00Type0(int w, int h, byte[] bgra)
    {
        byte[] raw = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            raw[i * 3] = bgra[i * 4];
            raw[i * 3 + 1] = bgra[i * 4 + 1];
            raw[i * 3 + 2] = bgra[i * 4 + 2];
        }
        using var packed = new MemoryStream();
        for (int i = 0; i < w * h; i += 8)
        {
            int n = Math.Min(8, w * h - i);
            packed.WriteByte((byte)((1 << n) - 1));
            packed.Write(raw, i * 3, n * 3);
        }
        byte[] comp = packed.ToArray();
        using var ms = new MemoryStream();
        ms.WriteByte(0);
        ms.Write(BitConverter.GetBytes((ushort)w));
        ms.Write(BitConverter.GetBytes((ushort)h));
        ms.Write(I(comp.Length + 8));
        ms.Write(I(raw.Length));
        ms.Write(comp);
        return ms.ToArray();
    }

    private static byte[] BuildTzRaw(byte[] raw)
    {
        using var ms = new MemoryStream();
        ms.Write("tZ"u8);
        ms.Write(I(raw.Length));
        ms.Write(BitConverter.GetBytes((ushort)0x7453)); // 'St'
        ms.Write(BitConverter.GetBytes((ushort)raw.Length));
        ms.Write(BitConverter.GetBytes((ushort)raw.Length));
        ms.Write(BitConverter.GetBytes((ushort)0)); // key
        uint key = 0;
        for (int i = 0; i + 2 <= raw.Length; i += 2)
        {
            unchecked
            {
                key = key * 0x1465D9u + 0x0FB5u;
                ushort v = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i, 2));
                ms.Write(BitConverter.GetBytes((ushort)(v + (ushort)(key >> 16))));
            }
        }
        if ((raw.Length & 1) != 0) ms.WriteByte(raw[^1]);
        return ms.ToArray();
    }

    private static byte[] WriteBitsLsb(ReadOnlySpan<int> bits)
    {
        byte[] buf = new byte[(bits.Length + 7) / 8];
        for (int i = 0; i < bits.Length; i++)
            if (bits[i] != 0) buf[i >> 3] |= (byte)(1 << (i & 7));
        return buf;
    }

    private static void WriteGamma(List<int> bits, int value)
    {
        int len = 0;
        while ((1 << (len + 1)) <= value) len++;
        for (int i = 0; i < len; i++) bits.Add(0);
        bits.Add(1);
        for (int i = len - 1; i >= 0; i--) bits.Add((value >> i) & 1);
    }

    private static byte[] BuildHg2(int version, int w, int h, int bpp, int depth, byte[] rgba)
    {
        int ch = bpp / 8;
        int stride = w * ch;
        int rawSize = stride * h;
        byte[] raw = new byte[rawSize];
        bool flip = version > 0x10;
        for (int y = 0; y < h; y++)
        {
            int sy = flip ? h - 1 - y : y;
            for (int x = 0; x < w; x++)
            {
                int sp = (sy * w + x) * 4;
                int dp = y * stride + x * ch;
                raw[dp] = rgba[sp + 2];
                raw[dp + 1] = rgba[sp + 1];
                raw[dp + 2] = rgba[sp];
                if (ch == 4) raw[dp + 3] = flip ? rgba[sp + 3] : (byte)(rgba[sp + 3] ^ 0xFF);
            }
        }
        byte[] delta = (byte[])raw.Clone();
        for (int i = rawSize - 1; i >= stride; i--)
            delta[i] = unchecked((byte)(delta[i] - delta[i - stride]));
        for (int x = stride - 1; x >= ch; x--)
            delta[x] = unchecked((byte)(delta[x] - delta[x - ch]));

        int planeSize = rawSize / 4;
        byte[] planes = new byte[rawSize];
        for (int i = 0; i < rawSize; i++)
        {
            int s = (sbyte)delta[i];
            int zz = (s << 1) ^ (s >> 31);
            for (int k = 0; k < 4; k++)
            {
                int two = (zz >> (6 - k * 2)) & 3;
                planes[k * planeSize + (i >> 2)] |= (byte)(two << (2 * (i & 3)));
            }
        }

        var ctlBits = new List<int> { 1 };
        WriteGamma(ctlBits, planes.Length);
        WriteGamma(ctlBits, planes.Length);
        byte[] ctl = WriteBitsLsb(ctlBits.ToArray());
        byte[] packedData = Z(planes);
        byte[] packedCtl = Z(ctl);
        int hdrSize = version == 0x25 ? 0x58 : version == 0x20 ? 0x50 : 0x30;
        byte[] hdr = new byte[hdrSize];
        "HG-2"u8.CopyTo(hdr);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), version);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x0C), (uint)w);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x10), (uint)h);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x14), (short)bpp);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x16), (short)depth);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x20), packedData.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x24), planes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x28), packedCtl.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x2C), ctl.Length);
        if (hdrSize > 0x30)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x38), (uint)w);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x3C), (uint)h);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x40), 3);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x44), 5);
        }
        return [.. hdr, .. packedData, .. packedCtl];
    }

    private static byte[] EncryptPb2Header(byte[] file)
    {
        int kb = file.Length - 27;
        byte k24 = file[kb + 24], k25 = file[kb + 25];
        for (int i = 8; i < 0x20; i += 2)
        {
            file[i] = unchecked((byte)((file[i] + file[kb + i - 8]) ^ k24));
            file[i + 1] = unchecked((byte)((file[i + 1] + file[kb + i - 7]) ^ k25));
        }
        return file;
    }

    private static byte[] EncodePb2LzssLiteral(byte[] data, out byte[] bits)
    {
        bits = new byte[(data.Length + 7) / 8];
        return (byte[])data.Clone();
    }

    private static byte[] IarEncodeLiterals(ReadOnlySpan<byte> raw)
    {
        using var ms = new MemoryStream();
        for (int i = 0; i < raw.Length; i += 16)
        {
            int n = Math.Min(16, raw.Length - i);
            ushort flag = (ushort)((1 << n) - 1);
            ms.Write(BitConverter.GetBytes(flag));
            ms.Write(raw.Slice(i, n));
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task G00_ChgExtension_MatchesAndDecodes()
    {
        byte[] bgra = [10, 20, 30, 255, 40, 50, 60, 255];
        byte[] g00 = BuildG00Type0(2, 1, bgra);
        var dec = new G00ImageDecoder();
        using var src = new MemoryBinarySource(g00);
        Assert.True(dec.Probe("scene.chg", src, Default.Limits).IsMatch);
        var res = await dec.DecodeAsync("scene.chg", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        using var set = res.Value;
        Assert.Equal([30, 20, 10, 255, 60, 50, 40, 255], set.Images[0].Pixels);
    }

    [Fact]
    public async Task SilkyAkb_RoundTrip_24And32AndIncrementalOverlay()
    {
        byte[] rgba =
        [
            200, 10, 20, 128,   30, 40, 50, 255,
            60, 70, 80, 200,    90, 100, 110, 10
        ];
        var dec = new SilkyAkbImageDecoder();

        byte[] akb32 = BuildAkb(2, 2, true, true, rgba);
        using (var s = new MemoryBinarySource(akb32))
        {
            var r = await dec.DecodeAsync("full32.akb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(rgba, r.Value.Images[0].Pixels);
        }

        byte[] akb24 = BuildAkb(2, 2, false, false, rgba);
        using (var s = new MemoryBinarySource(akb24))
        {
            var r = await dec.DecodeAsync("full24.akb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            byte[] expected = (byte[])rgba.Clone();
            expected[3] = expected[7] = expected[11] = expected[15] = 255;
            Assert.Equal(expected, r.Value.Images[0].Pixels);
        }

        // AKB+ incremental overlay using chroma green (0,255,0) to preserve base pixels.
        byte[] overlayRgba = [0, 255, 0, 255, 11, 22, 33, 255, 0, 0, 0, 255, 0, 0, 0, 255];
        byte[] inc = BuildAkb(2, 2, false, false, overlayRgba, baseName: "base.akb", ox: 0, oy: 0, innerW: 2, innerH: 1);
        var ctx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]>
        {
            ["base.akb"] = akb24
        }));
        using (var s = new MemoryBinarySource(inc))
        {
            var r = await dec.DecodeAsync("ov.akb", s, ctx);
            Assert.True(r.IsSuccess, r.Error?.Message);
            byte[] p = r.Value.Images[0].Pixels;
            Assert.Equal([200, 10, 20, 255], p[0..4]);   // kept from base
            Assert.Equal([11, 22, 33, 255], p[4..8]);    // replaced by overlay
            Assert.Equal([60, 70, 80, 255], p[8..12]);   // row 1 kept from base
        }

        // Empty inner rect (innerW=0, innerH=0) fills with background.
        byte[] empty = BuildAkb(2, 1, false, false, rgba, innerW: 0, innerH: 0, bg: [5, 6, 7, 0]);
        using (var s = new MemoryBinarySource(empty))
        {
            var r = await dec.DecodeAsync("empty.akb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([7, 6, 5, 255, 7, 6, 5, 255], r.Value.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task KaguyaAp_AllFiveVariants_AP_AO_AP0_AP2_AP3()
    {
        var dec = new KaguyaApImageDecoder();
        // Bottom row then top row in file (B,G,R,A).
        byte[] botRow = [1, 2, 3, 255];
        byte[] topRow = [4, 5, 6, 128];
        byte[] expected2Row = [6, 5, 4, 128, 3, 2, 1, 255];

        byte[] ap = [.. "AP"u8, .. I(1), .. I(2), 32, 0, .. botRow, .. topRow];
        using (var s = new MemoryBinarySource(ap))
        {
            var r = await dec.DecodeAsync("a.bg_", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(expected2Row, r.Value.Images[0].Pixels);
        }

        byte[] ao = [.. "AO"u8, .. I(1), .. I(2), 32, 0, .. I(7), .. I(9), .. botRow, .. topRow];
        using (var s = new MemoryBinarySource(ao))
        {
            var r = await dec.DecodeAsync("a.sp_", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(expected2Row, r.Value.Images[0].Pixels);
            Assert.Equal(7, r.Value.Images[0].OffsetX);
            Assert.Equal(9, r.Value.Images[0].OffsetY);
        }

        byte[] ap0 = [.. "AP-0"u8, .. I(1), .. I(2), 10, 200];
        using (var s = new MemoryBinarySource(ap0))
        {
            var r = await dec.DecodeAsync("a.alp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([200, 200, 200, 255, 10, 10, 10, 255], r.Value.Images[0].Pixels);
        }

        byte[] ap2 = [.. "AP-2"u8, .. I(2), .. I(4), .. I(1), .. I(2), .. I(0), .. botRow, .. topRow];
        using (var s = new MemoryBinarySource(ap2))
        {
            var r = await dec.DecodeAsync("b.alp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(expected2Row, r.Value.Images[0].Pixels);
        }

        byte[] ap3 = [.. "AP-3"u8, .. I(1), .. I(3), .. I(1), .. I(2), .. I(24), 1, 2, 3, 4, 5, 6];
        using (var s = new MemoryBinarySource(ap3))
        {
            var r = await dec.DecodeAsync("c.alp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([6, 5, 4, 255, 3, 2, 1, 255], r.Value.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task Sas5Iar_RawIarbin_CompressedAndComposite_AndIntermediate()
    {
        var dec = new Sas5IarImageDecoder();
        byte[] BuildRaw(ushort flags, int w, int h, int stride, byte[] payload, bool comp, int ox = 0, int oy = 0)
        {
            byte[] hdr = new byte[0x48];
            BinaryPrimitives.WriteUInt16LittleEndian(hdr, flags);
            hdr[3] = comp ? (byte)1 : (byte)0;
            byte[] stored = comp ? IarEncodeLiterals(payload) : payload;
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x10), stored.Length);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x18), ox);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x1C), oy);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x20), w);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x24), h);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x28), stride);
            return [.. hdr, .. stored];
        }

        byte[] baseBgra = [10, 20, 30, 255, 40, 50, 60, 255];
        byte[] entry0 = BuildRaw(0x003C, 2, 1, 8, baseBgra, comp: true, ox: 2, oy: 3);
        using (var s = new MemoryBinarySource(entry0))
        {
            var r = await dec.DecodeAsync("cg#00000.iarbin", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([30, 20, 10, 255, 60, 50, 40, 255], r.Value.Images[0].Pixels);
            Assert.Equal(-2, r.Value.Images[0].OffsetX);
            Assert.Equal(-3, r.Value.Images[0].OffsetY);
        }

        // Diff overlay (0x800): replace pixel 1 with (100,110,120,255).
        byte[] diffStream = [.. I(0), .. I(0), .. I(1), 1, 0, 1, 0, 1, 0, 120, 110, 100, 255];
        byte[] entry1 = BuildRaw(0x083C, 2, 1, 8, diffStream, comp: false);
        var ctx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]>
        {
            ["cg#00000.iarbin"] = entry0
        }));
        using (var s = new MemoryBinarySource(entry1))
        {
            var r = await dec.DecodeAsync("cg#00001.iarbin", s, ctx);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([30, 20, 10, 255, 100, 110, 120, 255], r.Value.Images[0].Pixels);
        }

        // Layer composition (0x1000).
        byte[] layerCmd = [0x00, .. I(0)];
        byte[] entry2 = BuildRaw(0x103C, 2, 1, 8, layerCmd, comp: false, ox: 2, oy: 3);
        using (var s = new MemoryBinarySource(entry2))
        {
            var r = await dec.DecodeAsync("cg#00002.iarbin", s, ctx);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([30, 20, 10, 255, 60, 50, 40, 255], r.Value.Images[0].Pixels);
        }

        // Intermediate "IAR\0SAS5".
        byte[] inter = [.. "IAR\0SAS5"u8, .. I(2), .. I(1), .. I(-4), .. I(-5), .. I(32), .. I(8), .. I(0), .. I(8), .. baseBgra];
        using (var s = new MemoryBinarySource(inter))
        {
            var r = await dec.DecodeAsync("inter.iarbin", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([30, 20, 10, 255, 60, 50, 40, 255], r.Value.Images[0].Pixels);
            Assert.Equal(4, r.Value.Images[0].OffsetX);
        }
    }

    [Fact]
    public async Task AliceAjp_JpegWithZlibAlphaAndPms8Alpha()
    {
        byte[] key = [0x5D, 0x91, 0xAE, 0x87, 0x4A, 0x56, 0x41, 0xCD, 0x83, 0xEC, 0x4C, 0x92, 0xB5, 0xCB, 0x16, 0x34];
        byte[] solidRgba = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
        {
            solidRgba[i * 4] = 200;
            solidRgba[i * 4 + 1] = 100;
            solidRgba[i * 4 + 2] = 50;
            solidRgba[i * 4 + 3] = 255;
        }
        byte[] jpg = EncodeSkiaImage(4, 4, solidRgba, SKEncodedImageFormat.Jpeg);
        for (int i = 0; i < 16 && i < jpg.Length; i++) jpg[i] ^= key[i];

        byte[] alpha = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160];
        byte[] alphaZ = Z(alpha);
        for (int i = 0; i < 16 && i < alphaZ.Length; i++) alphaZ[i] ^= key[i];

        byte[] fileV1 =
        [
            .. "AJP\0"u8, .. I(1), .. I(0), .. I(4), .. I(4),
            .. I(0x28), .. I(jpg.Length),
            .. I(0x28 + jpg.Length), .. I(alphaZ.Length),
            .. I(alpha.Length),
            .. jpg, .. alphaZ
        ];
        var dec = new AliceAjpImageDecoder();
        using (var s = new MemoryBinarySource(fileV1))
        {
            var r = await dec.DecodeAsync("a.ajp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            byte[] p = r.Value.Images[0].Pixels;
            for (int i = 0; i < 16; i++)
                Assert.Equal(alpha[i], p[i * 4 + 3]);
        }

        // Version 0 with PMS8 alpha mask (literal bytes + gray palette).
        byte[] pms = new byte[0x40 + 16 + 0x300];
        BinaryPrimitives.WriteInt32LittleEndian(pms.AsSpan(0x18), 4);
        BinaryPrimitives.WriteInt32LittleEndian(pms.AsSpan(0x1C), 4);
        BinaryPrimitives.WriteInt32LittleEndian(pms.AsSpan(0x20), 0x40);
        BinaryPrimitives.WriteInt32LittleEndian(pms.AsSpan(0x24), 0x50);
        for (int i = 0; i < 16; i++) pms[0x40 + i] = (byte)i;
        for (int i = 0; i < 256; i++)
        {
            pms[0x50 + i * 3] = (byte)i;
            pms[0x50 + i * 3 + 1] = (byte)i;
            pms[0x50 + i * 3 + 2] = (byte)i;
        }
        for (int i = 0; i < 16; i++) pms[i] ^= key[i];
        byte[] fileV0 =
        [
            .. "AJP\0"u8, .. I(0), .. I(0), .. I(4), .. I(4),
            .. I(0x24), .. I(jpg.Length),
            .. I(0x24 + jpg.Length), .. I(pms.Length),
            .. jpg, .. pms
        ];
        using (var s = new MemoryBinarySource(fileV0))
        {
            var r = await dec.DecodeAsync("b.ajp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(15, r.Value.Images[0].Pixels[15 * 4 + 3]);
        }
    }

    [Fact]
    public async Task Hg2_V10AndV25_RoundTrip()
    {
        byte[] rgba =
        [
            10, 20, 30, 200,  40, 50, 60, 255,
            70, 80, 90, 128,  100, 110, 120, 0
        ];
        var dec = new Hg2ImageDecoder();
        foreach (int ver in new[] { 0x10, 0x25 })
        {
            byte[] hg2 = BuildHg2(ver, 2, 2, 32, 8, rgba);
            using var s = new MemoryBinarySource(hg2);
            Assert.True(dec.Probe("t.hg2", s, Default.Limits).IsMatch);
            var r = await dec.DecodeAsync("t.hg2", s, Default);
            Assert.True(r.IsSuccess, $"ver=0x{ver:X}: {r.Error?.Message}");
            Assert.Equal(rgba, r.Value.Images[0].Pixels);
            if (ver == 0x25)
            {
                Assert.Equal(3, r.Value.Images[0].OffsetX);
                Assert.Equal(5, r.Value.Images[0].OffsetY);
            }
        }
    }

    [Fact]
    public async Task YuRisYcg_ZlibRoundTrip_AndYssnpUnsupported()
    {
        byte[] bgra1 = [1, 2, 3, 255];
        byte[] bgra2 = [4, 5, 6, 128];
        byte[] p1 = Z(bgra1), p2 = Z(bgra2);
        byte[] hdr = new byte[0x38];
        "YCG\0"u8.CopyTo(hdr);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(12), 32);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(16), 1);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x20), bgra1.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x24), p1.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x30), bgra2.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x34), p2.Length);

        var dec = new YuRisYcgImageDecoder();
        using (var s = new MemoryBinarySource((byte[])[.. hdr, .. p1, .. p2]))
        {
            var r = await dec.DecodeAsync("a.ycg", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([3, 2, 1, 255, 6, 5, 4, 128], r.Value.Images[0].Pixels);
        }

        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(16), 2);
        using (var s = new MemoryBinarySource((byte[])[.. hdr, .. p1, .. p2]))
        {
            var r = await dec.DecodeAsync("b.ycg", s, Default);
            Assert.False(r.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, r.Error?.Code);
        }
    }

    [Fact]
    public async Task NexasGrp_V1V2V3_8_16_24_32bpp()
    {
        var dec = new NexasGrpImageDecoder();
        byte[] v1 = [.. "GR1"u8, 24, 0, .. I(1), .. I(1), 10, 20, 30];
        using (var s = new MemoryBinarySource(v1))
        {
            var r = await dec.DecodeAsync("a.grp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([30, 20, 10, 255], r.Value.Images[0].Pixels);
        }

        byte[] v2_16 = [.. "GR2"u8, 16, 0, .. I(1), .. I(1), .. I(2), .. I(2), 0x00, .. I(0), 0x00, 0xF8]; // pure red in RGB565
        using (var s = new MemoryBinarySource(v2_16))
        {
            var r = await dec.DecodeAsync("b.grp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([255, 0, 0, 255], r.Value.Images[0].Pixels);
        }

        byte[] pal = new byte[0x300];
        pal[3] = 12; pal[4] = 34; pal[5] = 56;
        byte[] body8 = [1, .. pal];
        byte[] v3_8 = [.. "GR3"u8, 8, 0, .. I(1), .. I(1), .. I(body8.Length), .. I(body8.Length), .. new byte[(body8.Length + 7) / 8], .. I(0), .. body8];
        using (var s = new MemoryBinarySource(v3_8))
        {
            var r = await dec.DecodeAsync("c.grp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([12, 34, 56, 255], r.Value.Images[0].Pixels);
        }

        byte[] v3_32 = [.. "GR3"u8, 32, 0, .. I(1), .. I(1), .. I(4), .. I(4), 0, .. I(0), 1, 2, 3, 99];
        using (var s = new MemoryBinarySource(v3_32))
        {
            var r = await dec.DecodeAsync("d.grp", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([3, 2, 1, 255], r.Value.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task PalettePga_DeobfuscatesPng()
    {
        byte[] png = EncodeSkiaImage(2, 1, [255, 0, 0, 255, 0, 255, 0, 128], SKEncodedImageFormat.Png);
        byte[] pga = png[5..];
        pga[0] = (byte)'P'; pga[1] = (byte)'G'; pga[2] = (byte)'A';
        ReadOnlySpan<byte> key = "PGAECODE"u8;
        for (int i = 0; i < 8; i++) pga[3 + i] ^= key[i];

        var dec = new PalettePgaImageDecoder();
        using var s = new MemoryBinarySource(pga);
        Assert.True(dec.Probe("a.pga", s, Default.Limits).IsMatch);
        var r = await dec.DecodeAsync("a.pga", s, Default);
        Assert.True(r.IsSuccess, r.Error?.Message);
        Assert.Equal([255, 0, 0, 255, 0, 255, 0, 128], r.Value.Images[0].Pixels);
    }

    [Fact]
    public async Task CaramelBoxFcb_Method1ZlibAndMethod0Tz()
    {
        // Two pixels starting from ref (B=0x80, G=0x80, R=0x80, A=0xFF):
        // px0: 0x00 -> d0=-4, d1=-2, d2=-2, d3=0 -> B=0x7A, G=0x7C, R=0x7A, A=0xFF
        // px1: 0xFE, 128, 128, 128 -> d0=0, d1=0, d2=0, d3=0 -> same as px0
        byte[] stream = [0x00, 0xFE, 128, 128, 128];
        byte[] expected = [0x7A, 0x7C, 0x7A, 0xFF, 0x7A, 0x7C, 0x7A, 0xFF];
        var dec = new CaramelBoxFcbImageDecoder();

        byte[] z = Z(stream);
        byte[] beLen = [(byte)(stream.Length >> 24), (byte)(stream.Length >> 16), (byte)(stream.Length >> 8), (byte)stream.Length];
        byte[] m1 = [.. "fcb1"u8, .. I(2), .. I(1), .. I(1), .. I(0), .. beLen, .. I(z.Length), .. z];
        using (var s = new MemoryBinarySource(m1))
        {
            var r = await dec.DecodeAsync("a.fcb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(expected, r.Value.Images[0].Pixels);
        }

        byte[] tz = BuildTzRaw(stream);
        byte[] m0 = [.. "fcb1"u8, .. I(2), .. I(1), .. I(0), .. tz];
        using (var s = new MemoryBinarySource(m0))
        {
            var r = await dec.DecodeAsync("b.fcb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal(expected, r.Value.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task AzSysCpb_V0Zlib_V1Zlib_AndV0Type3Lz()
    {
        var dec = new AzSysCpbImageDecoder();
        byte[] WrapZ(byte[] plane) => [0, 0, 0, 0, .. Z(plane)];

        // v0: streamMap = {0,1,2,3}, rgbaDest = {0(R), 1(G), 2(B), 3(A)}
        byte[] c0 = WrapZ([10, 20]), c1 = WrapZ([30, 40]), c2 = WrapZ([50, 60]), c3 = WrapZ([70, 80]);
        byte[] v0 =
        [
            .. "CPB\x1A"u8, 0, 32, 0, 0, 2, 0, 1, 0, 0, 0, 0, 0,
            .. I(c0.Length), .. I(c1.Length), .. I(c2.Length), .. I(c3.Length),
            .. c0, .. c1, .. c2, .. c3
        ];
        using (var s = new MemoryBinarySource(v0))
        {
            var r = await dec.DecodeAsync("v0.cpb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([10, 30, 50, 70, 20, 40, 60, 80], r.Value.Images[0].Pixels);
        }

        // v1: streamMap = {0(A), 3(B), 1(G), 2(R)}
        byte[] a = WrapZ([255, 128]), g = WrapZ([30, 40]), red = WrapZ([10, 20]), b = WrapZ([50, 60]);
        byte[] v1 =
        [
            .. "CPB\x1A"u8, 0, 32, 1, 0, 0, 0, 0, 0, 2, 0, 1, 0,
            .. I(a.Length), .. I(g.Length), .. I(red.Length), .. I(b.Length),
            .. a, .. b, .. g, .. red
        ];
        using (var s = new MemoryBinarySource(v1))
        {
            var r = await dec.DecodeAsync("v1.cpb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([10, 30, 50, 255, 20, 40, 60, 128], r.Value.Images[0].Pixels);
        }

        // v0 type 3 custom LZ plane.
        byte[] BuildLzPlane(byte[] raw) => [.. I(0), .. I(1), .. I(0), .. I(0), .. I(raw.Length), 0, (byte)(raw.Length - 1), .. raw];
        byte[] lr = BuildLzPlane([11, 22]), lg = BuildLzPlane([33, 44]), lb = BuildLzPlane([55, 66]), la = BuildLzPlane([77, 88]);
        byte[] v0t3 =
        [
            .. "CPB\x1A"u8, 3, 32, 0, 0, 2, 0, 1, 0, 0, 0, 0, 0,
            .. I(lr.Length), .. I(lg.Length), .. I(lb.Length), .. I(la.Length),
            .. lr, .. lg, .. lb, .. la
        ];
        using (var s = new MemoryBinarySource(v0t3))
        {
            var r = await dec.DecodeAsync("v0t3.cpb", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([11, 33, 55, 77, 22, 44, 66, 88], r.Value.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task CmvsMsk0_GrayscaleRoundTrip()
    {
        byte[] msk = [.. "MSK0"u8, .. I(0), .. I(2), .. I(1), 50, 200];
        var dec = new CmvsMsk0ImageDecoder();
        using var s = new MemoryBinarySource(msk);
        Assert.True(dec.Probe("a.msk", s, Default.Limits).IsMatch);
        var r = await dec.DecodeAsync("a.msk", s, Default);
        Assert.True(r.IsSuccess, r.Error?.Message);
        Assert.Equal([50, 50, 50, 255, 200, 200, 200, 255], r.Value.Images[0].Pixels);
    }

    [Fact]
    public async Task CmvsPb2_V1_V2_V6_AndUnsupportedV5()
    {
        var dec = new CmvsPb2ImageDecoder();
        byte[] tail = new byte[27];
        tail[24] = 0x5A; tail[25] = 0xA5;

        // V1: 2x1 24bpp BGR -> planar B,G,R
        byte[] bgrPlanes = [10, 20, 30, 40, 50, 60];
        byte[] data1 = EncodePb2LzssLiteral(bgrPlanes, out byte[] bits1);
        byte[] hdr1 = new byte[0x20];
        "PB2A"u8.CopyTo(hdr1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr1.AsSpan(0x10), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr1.AsSpan(0x12), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr1.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr1.AsSpan(0x16), 24);
        BinaryPrimitives.WriteInt32LittleEndian(hdr1.AsSpan(0x18), 0x20);
        BinaryPrimitives.WriteInt32LittleEndian(hdr1.AsSpan(0x1C), 0x20 + bits1.Length);
        using (var s = new MemoryBinarySource(EncryptPb2Header([.. hdr1, .. bits1, .. data1, .. tail])))
        {
            var r = await dec.DecodeAsync("v1.pb2", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([50, 30, 10, 255, 60, 40, 20, 255], r.Value.Images[0].Pixels);
        }

        // V2: 2x1 24bpp solid blocks (flag 0x80 for each channel).
        byte[] MakeV2Ctl(byte solid) => [.. I(1), .. I(1), .. I(0), 0x80, solid];
        byte[] c0 = MakeV2Ctl(11), c1 = MakeV2Ctl(22), c2 = MakeV2Ctl(33);
        byte[] hdr2 = new byte[0x20];
        "PB2A"u8.CopyTo(hdr2);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr2.AsSpan(0x10), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr2.AsSpan(0x12), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr2.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr2.AsSpan(0x16), 24);
        BinaryPrimitives.WriteInt32LittleEndian(hdr2.AsSpan(0x18), 0x20);
        BinaryPrimitives.WriteInt32LittleEndian(hdr2.AsSpan(0x1C), 0x20 + 12 + c0.Length + c1.Length + c2.Length);
        byte[] v2Body = [.. I(c0.Length), .. I(c1.Length), .. I(c2.Length), .. c0, .. c1, .. c2, .. I(0), .. I(0), .. I(0)];
        using (var s = new MemoryBinarySource(EncryptPb2Header([.. hdr2, .. v2Body, .. tail])))
        {
            var r = await dec.DecodeAsync("v2.pb2", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([33, 22, 11, 255, 33, 22, 11, 255], r.Value.Images[0].Pixels);
        }

        // V6: 1x1 XOR-chained RGBA channels (a=200, r=50, g=80, b=10).
        byte ch3 = 200, ch2 = 50 ^ 200, ch1 = 80 ^ 50, ch0 = 10 ^ 80;
        byte[] hdr6 = new byte[0x28];
        "PB2A"u8.CopyTo(hdr6);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr6.AsSpan(0x10), 6);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr6.AsSpan(0x12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr6.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr6.AsSpan(0x16), 32);
        byte[] v6Table = [.. I(0), .. I(1), .. I(0), .. I(2), .. I(0), .. I(3), .. I(0), .. I(4)];
        byte[] v6Data = [0, ch0, ch1, ch2, ch3];
        using (var s = new MemoryBinarySource(EncryptPb2Header([.. hdr6, .. v6Table, .. v6Data, .. tail])))
        {
            var r = await dec.DecodeAsync("v6.pb2", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([50, 80, 10, 200], r.Value.Images[0].Pixels);
        }

        // V5: unsupported variant.
        byte[] hdr5 = new byte[0x20];
        "PB2A"u8.CopyTo(hdr5);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr5.AsSpan(0x10), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr5.AsSpan(0x12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr5.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr5.AsSpan(0x16), 32);
        using (var s = new MemoryBinarySource(EncryptPb2Header([.. hdr5, .. tail])))
        {
            var r = await dec.DecodeAsync("v5.pb2", s, Default);
            Assert.False(r.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, r.Error?.Code);
        }
    }

    // 2x1 24bpp PB2A v2 image with one control and one LZSS data stream per B, G, R channel.
    private static byte[] BuildPb2V2(byte[][] controls, byte[][] data)
    {
        byte[] header = new byte[0x20];
        "PB2A"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x10), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x12), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x16), 24);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x18), 0x20);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x1C), 0x20 + 12 + controls.Sum(c => c.Length));
        byte[] tail = new byte[27];
        tail[24] = 0x5A; tail[25] = 0xA5;
        return EncryptPb2Header([
            .. header,
            .. controls.SelectMany(c => I(c.Length)), .. controls.SelectMany(c => c),
            .. data.SelectMany(d => I(d.Length)), .. data.SelectMany(d => d),
            .. tail]);
    }

    [Fact]
    public async Task CmvsPb2V2_DecodesBlockDataIncludingAMatchPastTheVisiblePixels()
    {
        byte[] Control(int unpacked, byte lzssBits) => [.. I(1), .. I(0), .. I(unpacked), 0x00, lzssBits];
        // The red channel is a single 34-byte match although only two bytes are visible.
        byte[] file = BuildPb2V2(
            [Control(2, 0x00), Control(2, 0x00), Control(34, 0x80)],
            [[10, 11], [20, 21], [0x1F, 0x00]]);
        using var s = new MemoryBinarySource(file);
        var r = await new CmvsPb2ImageDecoder().DecodeAsync("v2.pb2", s, Default);
        Assert.True(r.IsSuccess, r.Error?.Message);
        using var set = r.Value;
        Assert.Equal([0, 20, 10, 255, 0, 21, 11, 255], set.Images[0].Pixels);
    }

    [Theory]
    [InlineData(500_000_000)]
    [InlineData(int.MaxValue)]
    public async Task CmvsPb2V2_RejectsImpossibleBlockSizeBeforeAllocating(int unpacked)
    {
        byte[] control = [.. I(1), .. I(1), .. I(unpacked), 0x80, 11];
        using var s = new MemoryBinarySource(BuildPb2V2([control, control, control], [[], [], []]));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var r = await new CmvsPb2ImageDecoder().DecodeAsync("bad.pb2", s, Default);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(r.IsSuccess);
        Assert.Equal(DiagnosticCode.MalformedData, r.Error?.Code);
        Assert.InRange(allocated, 0, 16L * 1024 * 1024);
    }

    [Fact]
    public async Task RealLivePdt_Pdt10WithAlpha_AndPdt11Indexed()
    {
        var dec = new RealLivePdtImageDecoder();
        // PDT10: 2x1 literal pixels + 8-bit alpha stream.
        byte[] hdr0 = new byte[0x20];
        "PDT10"u8.CopyTo(hdr0);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr0.AsSpan(0x0C), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr0.AsSpan(0x10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr0.AsSpan(0x1C), 0x27);
        byte[] pdt10 = [.. hdr0, 0xFF, 10, 20, 30, 40, 50, 60, 0xFF, 128, 255];
        using (var s = new MemoryBinarySource(pdt10))
        {
            var r = await dec.DecodeAsync("a.pdt", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([30, 20, 10, 128, 60, 50, 40, 255], r.Value.Images[0].Pixels);
        }

        // PDT11: 2x1 indexed with palette + offset table + alpha.
        byte[] hdr1 = new byte[0x20];
        "PDT11"u8.CopyTo(hdr1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr1.AsSpan(0x0C), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr1.AsSpan(0x10), 1);
        byte[] pal = new byte[0x400];
        pal[4] = 1; pal[5] = 2; pal[6] = 3; // color 1: BGR(1,2,3) -> RGB(3,2,1)
        pal[8] = 4; pal[9] = 5; pal[10] = 6; // color 2: BGR(4,5,6) -> RGB(6,5,4)
        byte[] offsets = new byte[0x40];
        for (int i = 0; i < 16; i++) BinaryPrimitives.WriteInt32LittleEndian(offsets.AsSpan(i * 4), 1);
        byte[] pdt11 = [.. hdr1, .. pal, .. offsets, 0xFF, 1, 2];
        using (var s = new MemoryBinarySource(pdt11))
        {
            var r = await dec.DecodeAsync("b.pdt", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([3, 2, 1, 255, 6, 5, 4, 255], r.Value.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task LeafLfg_RowAndColumnMajor_KeyColorTransparency()
    {
        var dec = new LeafLfgImageDecoder();
        byte[] BuildLfg(byte mode)
        {
            byte[] hdr = new byte[0x30];
            "LEAFCODE"u8.CopyTo(hdr);
            // Color 0 = RGB(0x00, 0x00, 0x00) [key], Color 1 = RGB(0xFF, 0x00, 0x00)
            hdr[8] = 0x00; hdr[9] = 0x0F; hdr[10] = 0x00;
            // x1=0, y1=0, x2=0, y2=1 -> width=8, height=2, stride=4, total=8 bytes
            BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x20), 0);
            BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x22), 0);
            BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x24), 0);
            BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(0x26), 1);
            hdr[0x28] = mode;
            hdr[0x29] = 0; // color 0 transparent
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0x2C), 8);
            // ColorMap[0x01] = 0x01 (hi=0 transparent, lo=1 red)
            return [.. hdr, 0xFF, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        }

        using (var s = new MemoryBinarySource(BuildLfg(1)))
        {
            var r = await dec.DecodeAsync("row.lfg", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            byte[] p = r.Value.Images[0].Pixels;
            Assert.Equal([0, 0, 0, 0], p[0..4]);
            Assert.Equal([255, 0, 0, 255], p[4..8]);
        }

        using (var s = new MemoryBinarySource(BuildLfg(0)))
        {
            var r = await dec.DecodeAsync("col.lfg", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([255, 0, 0, 255], r.Value.Images[0].Pixels[4..8]);
        }
    }

    [Fact]
    public async Task QlieAbmp6_And_ArtemisIpg0()
    {
        byte[] png = EncodeSkiaImage(1, 1, [12, 34, 56, 255], SKEncodedImageFormat.Png);
        byte[] abmp = [.. "ABMP6\0"u8, 0, 0, 0, 0, 0, 0, .. I(0), .. I(png.Length), .. png];
        var abmpDec = new QlieAbmpImageDecoder();
        using (var s = new MemoryBinarySource(abmp))
        {
            Assert.True(abmpDec.Probe("a.b", s, Default.Limits).IsMatch);
            var r = await abmpDec.DecodeAsync("a.b", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([12, 34, 56, 255], r.Value.Images[0].Pixels);
        }

        byte[] ipg = [.. "IPG0"u8, .. I(2), .. I(1), 1, 2, 3, 255, 4, 5, 6, 128];
        var ipgDec = new ArtemisIpgImageDecoder();
        using (var s = new MemoryBinarySource(ipg))
        {
            Assert.True(ipgDec.Probe("a.ipg", s, Default.Limits).IsMatch);
            var r = await ipgDec.DecodeAsync("a.ipg", s, Default);
            Assert.True(r.IsSuccess, r.Error?.Message);
            Assert.Equal([1, 2, 3, 255, 4, 5, 6, 128], r.Value.Images[0].Pixels);
        }
    }

    [Fact]
    public async Task AllWave1Decoders_RejectTruncatedAndSmallProbeLimits()
    {
        IImageDecoder[] decoders =
        [
            new SilkyAkbImageDecoder(), new KaguyaApImageDecoder(), new Sas5IarImageDecoder(),
            new AliceAjpImageDecoder(), new Hg2ImageDecoder(), new YuRisYcgImageDecoder(),
            new NexasGrpImageDecoder(), new PalettePgaImageDecoder(), new CaramelBoxFcbImageDecoder(),
            new AzSysCpbImageDecoder(), new CmvsMsk0ImageDecoder(), new CmvsPb2ImageDecoder(),
            new RealLivePdtImageDecoder(), new LeafLfgImageDecoder(), new QlieAbmpImageDecoder(),
            new ArtemisIpgImageDecoder()
        ];
        var tinyLimits = new ResourceLimits { MaxProbeBytes = 4 };
        using var junk = new MemoryBinarySource(new byte[64]);
        foreach (var d in decoders)
        {
            Assert.False(d.Probe("test" + d.KnownExtensions[0], junk, tinyLimits).IsMatch, d.FormatId);
            var failed = await d.DecodeAsync("test" + d.KnownExtensions[0], junk, Default);
            Assert.False(failed.IsSuccess, d.FormatId);
        }
    }
}
