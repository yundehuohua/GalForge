using System.Buffers.Binary;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class DoIkuraMediaTests
{
    private static void W16(byte[] buffer, int offset, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), (ushort)value);

    private static void W32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), value);

    private static void I32(byte[] buffer, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, 4), value);

    private static byte[] BuildPng(int width, int height, params SKColor[] colors)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int i = 0; i < colors.Length; i++)
            bitmap.SetPixel(i % width, i / width, colors[i]);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] BuildSecret()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        byte[] secret = new byte[2048];
        uint state = 0x12345678;
        for (int i = 0; i < secret.Length; i++)
        {
            state = state * 1664525u + 1013904223u;
            secret[i] = (byte)alphabet[(int)((state >> 8) % (uint)alphabet.Length)];
        }
        return secret;
    }

    private static byte[] BuildGgp(byte[] png, byte[] key)
    {
        byte[] file = new byte[0x24 + png.Length];
        "GGPFAIKE"u8.CopyTo(file);
        for (int i = 0; i < 8; i++) file[0xC + i] = (byte)(file[i] ^ key[i]);
        W32(file, 0x14, 0x24);
        W32(file, 0x18, (uint)png.Length);
        for (int i = 0; i < png.Length; i++) file[0x24 + i] = (byte)(png[i] ^ key[i & 7]);
        return file;
    }

    [Fact]
    public async Task GgpDecryptsXorPng()
    {
        byte[] png = BuildPng(2, 1, new SKColor(255, 0, 0, 255), new SKColor(0, 0, 255, 255));
        byte[] key = [0x20, 0x56, 0x00, 0x00, 0x8A, 0x6A, 0x00, 0x00];
        byte[] file = BuildGgp(png, key);
        var decoder = new DoGgpImageDecoder();
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe("bgt03a.ggp", source, Default.Limits).IsMatch);
        Assert.True(decoder.Probe("ke025ba01.gg", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("bgt03a.ggp", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, image.Pixels[..4]);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, image.Pixels[4..8]);
    }

    [Fact]
    public async Task Gga0DecodesLiteralPixels()
    {
        byte[] file = new byte[48 + 10];
        "GGA00000"u8.CopyTo(file);
        W16(file, 8, 2);
        W16(file, 10, 1);
        file[14] = 32;
        file[15] = 1;
        W32(file, 16, 48);
        W32(file, 20, 10);
        file[48] = 12;
        file[49] = 0x10; file[50] = 0x20; file[51] = 0x30; file[52] = 0x80;
        file[53] = 12;
        file[54] = 0x40; file[55] = 0x50; file[56] = 0x60; file[57] = 0xFF;
        var decoder = new DoGga0ImageDecoder();
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe("mes_bg.gg2", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("mes_bg.gg2", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 0x80 }, image.Pixels[..4]);
        Assert.Equal(new byte[] { 0x60, 0x50, 0x40, 0xFF }, image.Pixels[4..8]);
    }

    [Fact]
    public async Task GgdIndexedDecodesPaletteWithFlippedHeight()
    {
        // 2x2 indexed image with height=-2; LZSS stream of literals: row0=[1,2], row1=[2,1] (stride 4).
        byte[] indices = [1, 2, 0, 0, 2, 1, 0, 0];
        int headerSize = 40;
        int dataOffset = headerSize + 4 + 0x400 + 4;
        byte[] lzss = [0xFF, .. indices];
        byte[] file = new byte[dataOffset + lzss.Length];
        W32(file, 0, unchecked(~0x47363532u));
        W32(file, 4, (uint)headerSize);
        W32(file, 8, 2);
        I32(file, 12, -2);
        W32(file, 24, (uint)indices.Length);
        int paletteOffset = headerSize + 4;
        file[paletteOffset + 4] = 0x10; file[paletteOffset + 5] = 0x20; file[paletteOffset + 6] = 0x30;
        file[paletteOffset + 8] = 0x40; file[paletteOffset + 9] = 0x50; file[paletteOffset + 10] = 0x60;
        lzss.CopyTo(file, dataOffset);
        var decoder = new DoGgdIndexedImageDecoder();
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe("kak_mask.ggd", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("kak_mask.ggd", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 2), (image.Width, image.Height));
        // Flipped (negative height): displayed row 0 comes from stored row 1.
        Assert.Equal(new byte[] { 0x60, 0x50, 0x40, 255 }, image.Pixels[..4]);
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 255 }, image.Pixels[4..8]);
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 255 }, image.Pixels[8..12]);
        Assert.Equal(new byte[] { 0x60, 0x50, 0x40, 255 }, image.Pixels[12..16]);
    }

    [Fact]
    public async Task DrgDecodesFull24BppRle()
    {
        // 2x2 24bpp, stride 8: row0 pixels, 2 pad, row1 pixels, 2 pad.
        byte[] file =
        [
            0xB9, 0xAA, 0xB3, 0xB3, // ~'FULL'
            2, 0, 2, 0,
            6, 1, 2, 3, 4, 5, 6,           // row0 pixels
            6, 0, 0, 7, 8, 9, 10,          // row0 padding + row1 first 4 bytes
            5, 11, 12, 0,                  // row1 pixels + first pad byte
            5, 0                           // last pad byte
        ];
        var decoder = new DoDrgImageDecoder();
        using var source = new MemoryBinarySource(file);
        Assert.True(decoder.Probe("x.drg", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("x.drg", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 2), (image.Width, image.Height));
        Assert.Equal(new byte[] { 3, 2, 1, 255 }, image.Pixels[..4]);
        Assert.Equal(new byte[] { 6, 5, 4, 255 }, image.Pixels[4..8]);
        Assert.Equal(new byte[] { 9, 8, 7, 255 }, image.Pixels[8..12]);
        Assert.Equal(new byte[] { 12, 11, 10, 255 }, image.Pixels[12..16]);
    }

    [Fact]
    public async Task StandardMagicDetectsBmpHiddenUnderBinName()
    {
        byte[] bmp = new byte[54 + 8];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        W32(bmp, 2, (uint)bmp.Length);
        W32(bmp, 10, 54);
        W32(bmp, 14, 40);
        I32(bmp, 18, 2);
        I32(bmp, 22, 1);
        W16(bmp, 26, 1);
        W16(bmp, 28, 24);
        W32(bmp, 34, 8);
        // Bottom-up rows; single row here: BGR (10,20,30), BGR (40,50,60), 2 pad.
        bmp[54] = 10; bmp[55] = 20; bmp[56] = 30;
        bmp[57] = 40; bmp[58] = 50; bmp[59] = 60;
        var decoder = new StandardMagicImageDecoder();
        using var source = new MemoryBinarySource(bmp);
        Assert.True(decoder.Probe("eff00.bin", source, Default.Limits).IsMatch);
        Assert.False(decoder.Probe("eff00.bmp", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("eff00.bin", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, image.Pixels[..4]);
        Assert.Equal(new byte[] { 60, 50, 40, 255 }, image.Pixels[4..8]);
    }

    [Fact]
    public void IsfSecretRecoveryFindsAlnumTableAndIgnoresNoise()
    {
        byte[] secret = BuildSecret();
        byte[] script = new byte[64];
        script[4] = 0x89; script[5] = 0xCE;
        IkuraIsfCodec.Decode(secret, script); // XOR stream is symmetric, produces ciphertext.
        byte[] exe = [.. new byte[] { 1, 2, 3, 0xFF }, .. secret, .. new byte[] { 0, 0x7F }];
        byte[]? found = IkuraIsfCodec.FindSecret(exe, script.AsSpan(0, 16));
        Assert.NotNull(found);
        Assert.Equal(secret, found);

        byte[] decoded = (byte[])script.Clone();
        IkuraIsfCodec.Decode(found!, decoded);
        Assert.Equal((byte)0x89, decoded[4]);
        Assert.Equal((byte)0xCE, decoded[5]);
    }

    [Fact]
    public async Task Sm2RecoversIsfSecretFromCompanionExe()
    {
        byte[] secret = BuildSecret();
        byte[] plain = new byte[80];
        plain[4] = 0x89; plain[5] = 0xCE; // sig 0xCE89 with data[6]=0 -> no post-transform
        for (int i = 8; i < plain.Length; i++) plain[i] = (byte)i;
        byte[] cipher = (byte[])plain.Clone();
        IkuraIsfCodec.Decode(secret, cipher);
        byte[] script = [.. cipher, .. "SECRETFILTER100a"u8];
        byte[] sm2 = [.. "SM2MPX10"u8, .. I(1), .. I(0x14), .. new byte[16],
                      .. Fixed("ED1.ISF", 12), .. I(0x34), .. I(script.Length), .. script];
        var resolver = new DictResolver(new Dictionary<string, byte[]>
        {
            ["KANACHS.EXE"] = [.. new byte[] { 0x4D, 0x5A }, .. secret, 0]
        });
        var ctx = new OperationContext
        {
            CancellationToken = Default.CancellationToken,
            Progress = Default.Progress,
            Limits = Default.Limits,
            CompanionResolver = resolver,
            Diagnostics = Default.Diagnostics,
            Keys = Default.Keys,
            TempDirectory = Default.TempDirectory
        };
        using var source = new MemoryBinarySource(sm2);
        var opened = await new DoSm2ArchiveFormat().OpenAsync("ISF", source, ctx);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entry = Assert.Single(await EnumerateAsync(session));
        Assert.True(entry.Capabilities.HasFlag(ArchiveEntryCapabilities.Extract));
        Assert.False(entry.Metadata?.ContainsKey("unavailableReason") ?? false);
        var payload = await session.OpenEntrySourceAsync(entry.Id, ctx);
        Assert.True(payload.IsSuccess, payload.Error?.Message);
        await using var source2 = payload.Value;
        Assert.Equal(plain, source2.ReadBytesAt(0, plain.Length));
    }

    [Fact]
    public async Task Sm2ReportsUnavailableWhenNoSecretFound()
    {
        byte[] script = [.. new byte[64], .. "SECRETFILTER100a"u8];
        byte[] sm2 = [.. "SM2MPX10"u8, .. I(1), .. I(0x14), .. new byte[16],
                      .. Fixed("ED1.ISF", 12), .. I(0x34), .. I(script.Length), .. script];
        var resolver = new DictResolver(new Dictionary<string, byte[]>
        {
            ["GAME.EXE"] = [0x4D, 0x5A, 0, 0, 0, 0]
        });
        var ctx = new OperationContext
        {
            CancellationToken = Default.CancellationToken,
            Progress = Default.Progress,
            Limits = Default.Limits,
            CompanionResolver = resolver,
            Diagnostics = Default.Diagnostics,
            Keys = Default.Keys,
            TempDirectory = Default.TempDirectory
        };
        using var source = new MemoryBinarySource(sm2);
        var opened = await new DoSm2ArchiveFormat().OpenAsync("ISF", source, ctx);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entry = Assert.Single(await EnumerateAsync(session));
        Assert.NotNull(entry.Metadata);
        Assert.True(entry.Metadata!.ContainsKey("unavailableReason"));
        var payload = await session.OpenEntrySourceAsync(entry.Id, ctx);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public async Task GanArchiveDecodesKeyFrameAndReferencedDelta()
    {
        // Frame 1: key frame, solid color BGR (10,20,30) across 800x600.
        byte[] keyFrame = [10, 20, 30, 10, 20, 30, 0xFF, 0xFF, .. I(800 * 600)];
        // Frame 2: ref=1, replace the first pixel to BGR (40,50,60), skip the remaining pixels.
        byte[] skipControl = [1, 0xFF, 0xFF, .. I(800 * 600 - 1)];
        byte[] deltaFrame = [.. I(4 + skipControl.Length), .. skipControl, 40, 50, 60];
        int dataOffset = 0x2030;
        byte[] file = new byte[dataOffset + keyFrame.Length + deltaFrame.Length];
        "GANM0100"u8.CopyTo(file);
        W32(file, 12, 2);
        W32(file, 0x2010, 1); W32(file, 0x2014, 0); W32(file, 0x2018, (uint)dataOffset); W32(file, 0x201C, (uint)keyFrame.Length);
        W32(file, 0x2010 + 16, 2);
        W32(file, 0x2010 + 20, 1);
        W32(file, 0x2010 + 24, (uint)(dataOffset + keyFrame.Length));
        W32(file, 0x2010 + 28, (uint)deltaFrame.Length);
        keyFrame.CopyTo(file, dataOffset);
        deltaFrame.CopyTo(file, dataOffset + keyFrame.Length);

        var format = new DoGanArchiveFormat();
        using var source = new MemoryBinarySource(file);
        Assert.True(format.Probe("KE022A.GAN", source, Default.Limits).IsMatch);
        var opened = await format.OpenAsync("KE022A.GAN", source, Default);
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        await using var session = opened.Value;
        var entries = await EnumerateAsync(session);
        Assert.Equal(2, entries.Count);

        foreach (var entry in entries)
        {
            var payload = await session.OpenEntrySourceAsync(entry.Id, Default);
            Assert.True(payload.IsSuccess, payload.Error?.Message);
            await using var pngSource = payload.Value;
            byte[] png = pngSource.ReadBytesAt(0, (int)pngSource.Length);
            using var codec = SKCodec.Create(new MemoryStream(png));
            Assert.NotNull(codec);
            Assert.Equal(800, codec!.Info.Width);
            Assert.Equal(600, codec.Info.Height);
            var pixels = new byte[800 * 600 * 4];
            var r = codec.GetPixels(new SKImageInfo(800, 600, SKColorType.Rgba8888, SKAlphaType.Unpremul), pixels);
            Assert.Equal(SKCodecResult.Success, r);
            if (entry.OriginalName.EndsWith("_00.png", StringComparison.Ordinal))
                Assert.Equal(new byte[] { 30, 20, 10, 255 }, pixels[..4]);
            else
                Assert.Equal(new byte[] { 60, 50, 40, 255 }, pixels[..4]);
        }
    }

    private static async Task<List<ArchiveEntry>> EnumerateAsync(IArchiveSession session)
    {
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in session.EnumerateEntriesAsync(Default))
            entries.Add(entry);
        return entries;
    }

    private static byte[] Fixed(string value, int width)
    {
        byte[] buffer = new byte[width];
        Encoding.ASCII.GetBytes(value).CopyTo(buffer, 0);
        return buffer;
    }

    private sealed class DictResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(
            string referencePath, OperationContext context)
        {
            if (files.TryGetValue(referencePath.Replace("../", ""), out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            return ValueTask.FromResult(
                Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, $"Missing {referencePath}.", referencePath));
        }
    }
}
