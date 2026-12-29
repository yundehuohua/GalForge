using System.IO.Compression;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class CatSystemAtxAndZipCryptoTests
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint value = (uint)i;
        for (int j = 0; j < 8; j++) value = (value >> 1) ^ ((value & 1) != 0 ? 0xEDB88320u : 0);
        return value;
    }).ToArray();

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint state = uint.MaxValue;
        foreach (byte b in data)
            state = (state >> 8) ^ CrcTable[(state ^ b) & 255];
        return ~state;
    }

    private static void UpdateKeys(byte value, ref uint k0, ref uint k1, ref uint k2)
    {
        k0 = (k0 >> 8) ^ CrcTable[(k0 ^ value) & 255];
        k1 = unchecked((k1 + (k0 & 255)) * 134775813u + 1u);
        k2 = (k2 >> 8) ^ CrcTable[(k2 ^ (k1 >> 24)) & 255];
    }

    private static byte[] ZipCryptoEncrypt(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> password, byte checkByte)
    {
        uint k0 = 0x12345678u, k1 = 0x23456789u, k2 = 0x34567890u;
        foreach (byte b in password)
            UpdateKeys(b, ref k0, ref k1, ref k2);

        byte[] output = new byte[12 + payload.Length];
        for (int i = 0; i < 12; i++)
        {
            byte plain = i == 11 ? checkByte : (byte)(0x41 + i);
            uint temp = (k2 | 2u) & 0xFFFFu;
            byte cipher = (byte)(plain ^ ((temp * (temp ^ 1u)) >> 8));
            UpdateKeys(plain, ref k0, ref k1, ref k2);
            output[i] = cipher;
        }
        for (int i = 0; i < payload.Length; i++)
        {
            byte plain = payload[i];
            uint temp = (k2 | 2u) & 0xFFFFu;
            byte cipher = (byte)(plain ^ ((temp * (temp ^ 1u)) >> 8));
            UpdateKeys(plain, ref k0, ref k1, ref k2);
            output[12 + i] = cipher;
        }
        return output;
    }

    private static byte[] BuildZipCryptoArchive(
        string password,
        params (string Name, byte[] Data, ushort Method, bool UseDataDescriptor, ushort ModTime)[] entries)
    {
        byte[] pwdBytes = Encoding.UTF8.GetBytes(password);
        using var body = new MemoryStream();
        using var central = new MemoryStream();

        foreach (var (name, data, method, useDataDescriptor, modTime) in entries)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            uint crc = ComputeCrc32(data);
            ushort flags = (ushort)(0x0801 | (useDataDescriptor ? 0x0008 : 0x0000));
            byte[] compressed;
            if (method == 8)
            {
                using var cms = new MemoryStream();
                using (var ds = new DeflateStream(cms, CompressionLevel.Optimal, leaveOpen: true))
                    ds.Write(data);
                compressed = cms.ToArray();
            }
            else
            {
                compressed = data;
            }

            byte checkByte = useDataDescriptor ? (byte)(modTime >> 8) : (byte)(crc >> 24);
            byte[] encrypted = ZipCryptoEncrypt(compressed, pwdBytes, checkByte);
            uint localOffset = checked((uint)body.Position);

            using (var lw = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
            {
                lw.Write(0x04034B50u);
                lw.Write((ushort)20);
                lw.Write(flags);
                lw.Write(method);
                lw.Write(modTime);
                lw.Write((ushort)0x5421);
                lw.Write(useDataDescriptor ? 0u : crc);
                lw.Write(useDataDescriptor ? 0u : checked((uint)encrypted.Length));
                lw.Write(useDataDescriptor ? 0u : checked((uint)data.Length));
                lw.Write((ushort)nameBytes.Length);
                lw.Write((ushort)0);
                lw.Write(nameBytes);
                lw.Write(encrypted);
                if (useDataDescriptor)
                {
                    lw.Write(0x08074B50u);
                    lw.Write(crc);
                    lw.Write(checked((uint)encrypted.Length));
                    lw.Write(checked((uint)data.Length));
                }
            }

            using (var cw = new BinaryWriter(central, Encoding.UTF8, leaveOpen: true))
            {
                cw.Write(0x02014B50u);
                cw.Write((ushort)20);
                cw.Write((ushort)20);
                cw.Write(flags);
                cw.Write(method);
                cw.Write(modTime);
                cw.Write((ushort)0x5421);
                cw.Write(crc);
                cw.Write(checked((uint)encrypted.Length));
                cw.Write(checked((uint)data.Length));
                cw.Write((ushort)nameBytes.Length);
                cw.Write((ushort)0);
                cw.Write((ushort)0);
                cw.Write((ushort)0);
                cw.Write((ushort)0);
                cw.Write(0u);
                cw.Write(localOffset);
                cw.Write(nameBytes);
            }
        }

        uint cdOffset = checked((uint)body.Position);
        byte[] cdBytes = central.ToArray();
        body.Write(cdBytes);
        using (var ew = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
        {
            ew.Write(0x06054B50u);
            ew.Write((ushort)0);
            ew.Write((ushort)0);
            ew.Write((ushort)entries.Length);
            ew.Write((ushort)entries.Length);
            ew.Write(checked((uint)cdBytes.Length));
            ew.Write(cdOffset);
            ew.Write((ushort)0);
        }
        return body.ToArray();
    }

    private static byte[] EncodeSolidOrPatternSheet(
        int width, int height, Func<int, int, SKColor> pixel, SKEncodedImageFormat format, int quality = 100)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                bmp.SetPixel(x, y, pixel(x, y));
        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(format, quality);
        return encoded.ToArray();
    }

    private static byte[] BuildZip(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                stream.Write(data);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task ZipCryptoDecryptsStoreAndDeflateWithExplicitPassword()
    {
        byte[] storeData = "hello-store-payload"u8.ToArray();
        byte[] deflateData = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("deflate-test-line\n", 8)));
        byte[] archive = BuildZipCryptoArchive("custom_pass_123",
            ("a/store_crc.txt", storeData, 0, false, 0x3A10),
            ("b/deflate_crc.txt", deflateData, 8, false, 0x3A11),
            ("c/store_dd.txt", storeData, 0, true, 0x4B22),
            ("d/deflate_dd.txt", deflateData, 8, true, 0x5C33));

        var format = new ZipGameArchiveFormat();
        using var source = new MemoryBinarySource(archive);

        // Explicit matching password unlocks all four variants.
        var opened = await format.OpenAsync("pack.dat", source, With("zip_password", "custom_pass_123"));
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using (var session = opened.Value)
        {
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
            Assert.Equal(4, entries.Count);
            Assert.All(entries, e => Assert.Null(e.Metadata?.GetValueOrDefault("unavailableReason")));

            for (int i = 0; i < entries.Count; i++)
            {
                using var entrySrc = (await session.OpenEntrySourceAsync(entries[i].Id, Default)).Value;
                byte[] expected = i is 0 or 2 ? storeData : deflateData;
                Assert.Equal(expected, await entrySrc.ReadAllBytesBoundedAsync(4096));
            }
        }

        // Wrong explicit password reports ProtectedResource.
        using var wrongSource = new MemoryBinarySource(archive);
        var wrong = await format.OpenAsync("pack.dat", wrongSource, With("zip_password", "wrong_pass"));
        Assert.False(wrong.IsSuccess);
        Assert.Equal(DiagnosticCode.ProtectedResource, wrong.Error!.Code);

        // Unknown password without explicit key keeps entries listed as unavailable.
        using var lockedSource = new MemoryBinarySource(archive);
        var locked = await format.OpenAsync("pack.dat", lockedSource, Default);
        Assert.True(locked.IsSuccess, locked.Error?.Message);
        await using (var session = locked.Value)
        {
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
            Assert.Equal(4, entries.Count);
            Assert.All(entries, e =>
                Assert.Equal("Encrypted ZIP entry.", e.Metadata?.GetValueOrDefault("unavailableReason")));
        }
    }

    [Fact]
    public async Task ZipCryptoAutoUnlocksBuiltInKeyAndSupportsFastPrefixProbe()
    {
        byte[] large = new byte[20_000];
        for (int i = 0; i < large.Length; i++)
            large[i] = (byte)((i * 31 + 7) & 0xFF);
        byte[] small = "ver1"u8.ToArray();

        byte[] archive = BuildZipCryptoArchive("IrsysPack_CipherKey",
            ("@version", small, 8, false, 0x1000),
            ("data/blob_dd.bin", large, 0, true, 0x2200),
            ("data/blob_deflate.bin", large, 8, true, 0x3300));

        var format = new ZipGameArchiveFormat();
        using var source = new MemoryBinarySource(archive);
        var opened = await format.OpenAsync("data_01.dat", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;

        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Null(e.Metadata?.GetValueOrDefault("unavailableReason")));

        var probeSession = Assert.IsAssignableFrom<IArchiveEntryProbeSession>(session);
        var probeCtx = new OperationContext { Limits = Default.Limits with { MaxProbeBytes = 128 } };

        // Full entry reads match original bytes.
        using (var full = (await session.OpenEntrySourceAsync(entries[1].Id, Default)).Value)
            Assert.Equal(large, await full.ReadAllBytesBoundedAsync(32_768));
        using (var full = (await session.OpenEntrySourceAsync(entries[2].Id, Default)).Value)
            Assert.Equal(large, await full.ReadAllBytesBoundedAsync(32_768));

        // Fast prefix probe returns only MaxProbeBytes prefix while preserving logical Length.
        using (var probed = (await probeSession.OpenEntryProbeSourceAsync(entries[2].Id, probeCtx)).Value)
        {
            Assert.Equal(large.Length, probed.Length);
            byte[] head = new byte[128];
            Assert.Equal(128, probed.ReadAt(0, head));
            Assert.Equal(large.AsSpan(0, 128).ToArray(), head);
            Assert.Throws<EndOfStreamException>(() => probed.ReadAt(128, new byte[16]));
        }
    }

    [Fact]
    public async Task AtxReconstructsShuffledTilesAcrossMultipleTexturesAndBlocks()
    {
        // Two 4x4 logical tile quadrants packed with 3px padding into tex0.png and tex1.webp.
        SKColor Red(int x, int y) => new(255, (byte)(x * 40), (byte)(y * 40), 255);
        SKColor Green(int x, int y) => new((byte)(x * 30), 220, (byte)(y * 50), 255);
        SKColor Blue(int x, int y) => new((byte)(x * 20), (byte)(y * 20), 240, 255);
        SKColor Yellow(int x, int y) => new(245, 225, (byte)(x * 30 + y * 10), 255);

        byte[] tex0 = EncodeSolidOrPatternSheet(32, 32, (x, y) =>
        {
            if (x is >= 3 and < 7 && y is >= 3 and < 7) return Blue(x - 3, y - 3);    // dst (4, 0)
            if (x is >= 12 and < 16 && y is >= 5 and < 9) return Red(x - 12, y - 5); // dst (0, 0)
            return new SKColor(0, 0, 0, 0);
        }, SKEncodedImageFormat.Png);

        byte[] tex1 = EncodeSolidOrPatternSheet(32, 32, (x, y) =>
        {
            if (x is >= 3 and < 7 && y is >= 3 and < 7) return Green(x - 3, y - 3);    // dst (0, 4)
            if (x is >= 10 and < 14 && y is >= 10 and < 14) return Yellow(x - 10, y - 10); // dst (4, 4)
            return new SKColor(0, 0, 0, 0);
        }, SKEncodedImageFormat.Webp, quality: 100);

        const string json = """
        {
          "Canvas": { "Width": 100, "Height": 80 },
          "Block": [
            {
              "filename": "sprite",
              "filenameOld": "sprite_old",
              "blend": "norm",
              "id": 10,
              "anchorX": 12.5,
              "anchorY": 6.0,
              "width": 8.0,
              "height": 8.0,
              "offsetX": 10.0,
              "offsetY": 20.0,
              "priority": 2,
              "Mesh": [
                { "texNo": 0, "viewX": 12.0, "viewY": 5.0, "srcOffsetX": 0.0, "srcOffsetY": 0.0, "width": 4.0, "height": 4.0 },
                { "texNo": 0, "viewX": 3.0,  "viewY": 3.0, "srcOffsetX": 4.0, "srcOffsetY": 0.0, "width": 4.0, "height": 4.0 },
                { "texNo": 1, "viewX": 3.0,  "viewY": 3.0, "srcOffsetX": 0.0, "srcOffsetY": 4.0, "width": 4.0, "height": 4.0 },
                { "texNo": 1, "viewX": 10.0, "viewY": 10.0, "srcOffsetX": 4.0, "srcOffsetY": 4.0, "width": 4.0, "height": 4.0 }
              ]
            },
            {
              "filename": "sprite",
              "blend": "norm",
              "id": 11,
              "width": 4.0,
              "height": 4.0,
              "offsetX": 30.0,
              "offsetY": 40.0,
              "priority": 1,
              "Mesh": [
                { "texNo": 0, "viewX": 12.0, "viewY": 5.0, "srcOffsetX": 0.0, "srcOffsetY": 0.0, "width": 4.0, "height": 4.0 }
              ]
            }
          ]
        }
        """;

        byte[] jsonWithBom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(json)];
        byte[] atx = BuildZip(("tex0.png", tex0), ("tex1.webp", tex1), ("atlas.json", jsonWithBom));

        var decoder = new CatSystemAtxImageDecoder();
        var zipFormat = new ZipGameArchiveFormat();
        using var source = new MemoryBinarySource(atx);

        Assert.True(decoder.Probe("image/sample.atx", source, Default.Limits).IsMatch);
        Assert.False(zipFormat.Probe("image/sample.atx", source, Default.Limits).IsMatch);

        var decoded = await decoder.DecodeAsync("image/sample.atx", source, Default);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        using var set = decoded.Value;
        Assert.Equal(100, set.CanvasWidth);
        Assert.Equal(80, set.CanvasHeight);
        Assert.Equal("2", set.Metadata["atx.blockCount"]);
        Assert.Equal(2, set.Images.Count);

        var b0 = set.Images[0];
        Assert.Equal("sprite_10", b0.Name);
        Assert.Equal(8, b0.Width);
        Assert.Equal(8, b0.Height);
        Assert.Equal(10, b0.OffsetX);
        Assert.Equal(20, b0.OffsetY);
        Assert.Equal(100, b0.CanvasWidth);
        Assert.Equal(80, b0.CanvasHeight);
        Assert.Equal("norm", b0.Metadata["atx.blend"]);
        Assert.Equal("10", b0.Metadata["atx.id"]);
        Assert.Equal("2", b0.Metadata["atx.priority"]);
        Assert.Equal("12.5", b0.Metadata["atx.anchorX"]);
        Assert.Equal("sprite_old", b0.Metadata["atx.filenameOld"]);

        // Verify top-left (Red), top-right (Blue), bottom-left (Green) exact pixels.
        AssertPixel(b0, 1, 2, Red(1, 2));
        AssertPixel(b0, 6, 1, Blue(2, 1));
        AssertPixel(b0, 2, 6, Green(2, 2));
        // Yellow came through WebP lossy encode (or lossless if supported); allow tiny tolerance for YUV.
        var yPx = GetPixel(b0, 5, 5);
        Assert.True(yPx.R > 220 && yPx.G > 200 && yPx.A == 255);

        var b1 = set.Images[1];
        Assert.Equal("sprite_11", b1.Name);
        Assert.Equal(30, b1.OffsetX);
        Assert.Equal(40, b1.OffsetY);
        AssertPixel(b1, 2, 3, Red(2, 3));
    }

    [Fact]
    public async Task AtxRejectsMalformedOutOfBoundsAndLimitExceededInputs()
    {
        var decoder = new CatSystemAtxImageDecoder();
        byte[] tex0 = EncodeSolidOrPatternSheet(16, 16, (_, _) => new SKColor(10, 20, 30, 255), SKEncodedImageFormat.Png);

        // Non-.atx ZIP is rejected.
        byte[] validZip = BuildZip(("tex0.png", tex0), ("atlas.json", Encoding.UTF8.GetBytes("""{"Block":[{"width":4,"height":4,"Mesh":[{"texNo":0,"viewX":0,"viewY":0,"srcOffsetX":0,"srcOffsetY":0,"width":4,"height":4}]}]}""")));
        using (var src = new MemoryBinarySource(validZip))
        {
            Assert.False(decoder.Probe("sample.zip", src, Default.Limits).IsMatch);
            Assert.False(decoder.Probe("sample.atx", src, Default.Limits with { MaxProbeBytes = 16 }).IsMatch);
        }

        // Missing atlas.json fails decode.
        byte[] noJson = BuildZip(("tex0.png", tex0));
        using (var src = new MemoryBinarySource(noJson))
            Assert.False((await decoder.DecodeAsync("nojson.atx", src, Default)).IsSuccess);

        // Missing tex1 fails decode.
        byte[] missingTex = BuildZip(("tex0.png", tex0), ("atlas.json", Encoding.UTF8.GetBytes("""{"Block":[{"width":4,"height":4,"Mesh":[{"texNo":1,"viewX":0,"viewY":0,"srcOffsetX":0,"srcOffsetY":0,"width":4,"height":4}]}]}""")));
        using (var src = new MemoryBinarySource(missingTex))
            Assert.False((await decoder.DecodeAsync("missing.atx", src, Default)).IsSuccess);

        // Out-of-bounds viewX fails decode.
        byte[] oob = BuildZip(("tex0.png", tex0), ("atlas.json", Encoding.UTF8.GetBytes("""{"Block":[{"width":4,"height":4,"Mesh":[{"texNo":0,"viewX":14,"viewY":0,"srcOffsetX":0,"srcOffsetY":0,"width":4,"height":4}]}]}""")));
        using (var src = new MemoryBinarySource(oob))
            Assert.False((await decoder.DecodeAsync("oob.atx", src, Default)).IsSuccess);

        // Exceeded MaxDecodedImageBytes fails with ResourceLimitExceeded.
        using (var src = new MemoryBinarySource(validZip))
        {
            var limited = new OperationContext { Limits = Default.Limits with { MaxDecodedImageBytes = 32 } };
            var res = await decoder.DecodeAsync("limit.atx", src, limited);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
        }
    }

    private static (byte R, byte G, byte B, byte A) GetPixel(DecodedImage image, int x, int y)
    {
        int i = y * image.Stride + x * 4;
        return (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2], image.Pixels[i + 3]);
    }

    private static void AssertPixel(DecodedImage image, int x, int y, SKColor expected)
    {
        var actual = GetPixel(image, x, y);
        Assert.Equal((expected.Red, expected.Green, expected.Blue, expected.Alpha), actual);
    }
}
