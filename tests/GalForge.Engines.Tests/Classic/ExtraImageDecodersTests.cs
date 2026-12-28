using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class ExtraImageDecodersTests
{
    private sealed class MapCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            if (files.TryGetValue(referencePath, out byte[]? data))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            }

            return ValueTask.FromResult(
                Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, $"Missing {referencePath}.", referencePath));
        }
    }

    private static readonly Encoding Sjis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static byte[] InitRctKey(string password)
    {
        uint crc = ComputeCrc32(Sjis.GetBytes(password));
        byte[] key = new byte[0x400];
        for (int i = 0; i < 0x100; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(i * 4, 4), crc ^ Crc32Table[(i + crc) & 0xFF]);
        }

        return key;
    }

    private static byte[] U16(ushort v)
    {
        byte[] b = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        return b;
    }

    private static byte[] PackGlibLzssLiterals(ReadOnlySpan<byte> data)
    {
        List<byte> outBytes = [];
        for (int i = 0; i < data.Length; i += 8)
        {
            int count = Math.Min(8, data.Length - i);
            outBytes.Add(0xFF);
            for (int j = 0; j < count; j++)
            {
                outBytes.Add(data[i + j]);
            }
        }

        return [.. outBytes];
    }

    private static byte[] BuildPb3V1(int width, int height, int bpp, byte[] bgra, bool encryptHeader = false)
    {
        int channels = bpp / 8;
        int pixelCount = width * height;
        List<byte[]> data1Chunks = [];
        List<byte[]> data2Chunks = [];

        for (int ch = 0; ch < channels; ch++)
        {
            List<byte> plane = [];
            for (int i = 0; i < pixelCount; i++)
            {
                plane.Add(bgra[i * 4 + ch]);
            }

            int flagBytes = (plane.Count + 7) / 8;
            List<byte> c1 = [.. I(1), .. I(0), .. I(plane.Count), 0x00];
            for (int i = 0; i < flagBytes; i++)
            {
                c1.Add(0x00);
            }

            data1Chunks.Add([.. c1]);
            data2Chunks.Add([.. plane]);
        }

        List<byte> data1 = [];
        foreach (byte[] c in data1Chunks) data1.AddRange(I(c.Length));
        foreach (byte[] c in data1Chunks) data1.AddRange(c);

        List<byte> data2 = [];
        foreach (byte[] c in data2Chunks) data2.AddRange(I(c.Length));
        foreach (byte[] c in data2Chunks) data2.AddRange(c);

        int data1Offset = 0x34;
        int data2Offset = data1Offset + data1.Count;
        int inputSize = data2Offset + data2.Count;

        byte[] header = new byte[0x34];
        "PB3B"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)inputSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x18), 0x10);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1C), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1E), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x20), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x22), (ushort)bpp);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x2C), data1Offset);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x30), data2Offset);

        List<byte> file = [.. header, .. data1, .. data2];
        if (encryptHeader)
        {
            byte[] tail = new byte[0x2F];
            for (int i = 0; i < tail.Length; i++) tail[i] = (byte)(i * 3 + 7);
            file.AddRange(tail);
            byte[] arr = [.. file];
            byte key1 = arr[^3];
            byte key2 = arr[^2];
            int src = arr.Length - 0x2F;
            for (int i = 8; i < 0x34; i += 2)
            {
                arr[i] = unchecked((byte)((arr[i] + arr[src++]) ^ key1));
                arr[i + 1] = unchecked((byte)((arr[i + 1] + arr[src++]) ^ key2));
            }

            return arr;
        }

        return [.. file];
    }

    private static byte[] BuildPb3V5(int width, int height, int bpp, byte[] bgra)
    {
        int pixelCount = width * height;
        List<int> rels = [];
        List<byte> bitStreams = [];
        List<byte> dataStreams = [];

        for (int ch = 0; ch < 4; ch++)
        {
            List<byte> deltas = [];
            byte prev = 0;
            for (int i = 0; i < pixelCount; i++)
            {
                byte val = bgra[i * 4 + ch];
                deltas.Add(unchecked((byte)(val - prev)));
                prev = val;
            }

            bitStreams.Add(0x00);
            dataStreams.AddRange(deltas);
        }

        int bitBase = 0;
        int dataBase = 4;
        for (int ch = 0; ch < 4; ch++)
        {
            rels.Add(bitBase + ch);
            rels.Add(dataBase + ch * pixelCount);
        }

        int totalSize = 0x54 + bitStreams.Count + dataStreams.Count;
        byte[] header = new byte[0x34];
        "PB3B"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)totalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1C), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1E), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x20), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x22), (ushort)bpp);

        List<byte> file = [.. header];
        foreach (int r in rels) file.AddRange(I(r));
        file.AddRange(bitStreams);
        file.AddRange(dataStreams);
        return [.. file];
    }

    private static byte[] BuildPb3V6(int width, int height, string baseStem, byte flagByte, byte[] blockBgra)
    {
        byte[] nameKey =
            [0xA6, 0x75, 0xF3, 0x9C, 0xC5, 0x69, 0x78, 0xA3, 0x3E, 0xA5, 0x4F, 0x79, 0x59, 0xFE, 0x3A, 0xC7];
        byte[] nameField = new byte[0x20];
        byte[] stemBytes = Sjis.GetBytes(baseStem);
        stemBytes.CopyTo(nameField, 0);
        for (int i = 0; i < nameField.Length; i++)
        {
            nameField[i] ^= nameKey[i & 0xF];
        }

        byte[] overlay = [.. I(1), .. I(0), flagByte, .. blockBgra];
        int lzFlagLen = (overlay.Length + 7) / 8;
        byte[] lzFlags = new byte[lzFlagLen];
        int bitSrc = 0x54;
        int dataSrc = bitSrc + lzFlagLen;
        int totalSize = dataSrc + overlay.Length;

        byte[] header = new byte[0x34];
        "PB3B"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)totalSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x0C), bitSrc - 0x20);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x18), overlay.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1C), 6);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1E), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x20), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x22), 32);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x2C), dataSrc - bitSrc);

        return [.. header, .. nameField, .. lzFlags, .. overlay];
    }

    private static byte[] BuildPgx(int width, int height, ushort flags0, ushort flags1, byte[] payloadData, byte[]? gmsUnpacked = null)
    {
        List<byte> gmsBytes = [];
        if (gmsUnpacked is not null)
        {
            byte[] gmsHeader = new byte[0x10];
            "GMS\0"u8.CopyTo(gmsHeader);
            BinaryPrimitives.WriteInt32LittleEndian(gmsHeader.AsSpan(12), gmsUnpacked.Length);
            (gmsHeader[13], gmsHeader[9]) = (gmsHeader[9], gmsHeader[13]);
            (gmsHeader[15], gmsHeader[11]) = (gmsHeader[11], gmsHeader[15]);
            (gmsHeader[4], gmsHeader[8]) = (gmsHeader[8], gmsHeader[4]);
            (gmsHeader[6], gmsHeader[10]) = (gmsHeader[10], gmsHeader[6]);
            gmsBytes.AddRange(gmsHeader);
            gmsBytes.AddRange(PackGlibLzssLiterals(gmsUnpacked));
        }

        byte[] header = new byte[0x20];
        "PGX\0"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)height);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x10), flags0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x12), flags1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14), (uint)payloadData.Length);

        return [.. header, .. gmsBytes, .. payloadData];
    }

    private static byte[] BuildQnt(
        int version,
        int headerSize,
        int offsetX,
        int offsetY,
        int width,
        int height,
        byte[] bgrOrBgra,
        bool hasAlpha,
        int alphaLayout = 0)
    {
        int channels = hasAlpha ? 4 : 3;
        int stride = width * channels;
        byte[] filtered = (byte[])bgrOrBgra.Clone();
        int dst = filtered.Length - 1;
        for (int y = height - 1; y >= 1; y--)
        {
            for (int x = width - 1; x >= 1; x--)
            {
                for (int c = channels - 1; c >= 0; c--)
                {
                    int idx = y * stride + x * channels + c;
                    int avg = (bgrOrBgra[idx - stride] + bgrOrBgra[idx - channels]) >> 1;
                    filtered[idx] = unchecked((byte)(avg - bgrOrBgra[idx]));
                }
            }

            for (int c = channels - 1; c >= 0; c--)
            {
                int idx = y * stride + c;
                filtered[idx] = unchecked((byte)(bgrOrBgra[idx - stride] - bgrOrBgra[idx]));
            }
        }

        for (int x = width - 1; x >= 1; x--)
        {
            for (int c = channels - 1; c >= 0; c--)
            {
                int idx = x * channels + c;
                filtered[idx] = unchecked((byte)(bgrOrBgra[idx - channels] - bgrOrBgra[idx]));
            }
        }

        _ = dst;
        int alignedW = (width + 1) & ~1;
        int alignedH = (height + 1) & ~1;
        byte[] rgbPlane = new byte[alignedW * alignedH * 3];
        int p = 0;
        for (int ch = 0; ch < 3; ch++)
        {
            for (int y = 0; y < height; y += 2)
            {
                for (int x = 0; x < width; x++)
                {
                    rgbPlane[p++] = filtered[y * stride + x * channels + ch];
                    rgbPlane[p++] = y + 1 < height ? filtered[(y + 1) * stride + x * channels + ch] : (byte)0;
                }

                p += 2 * (width & 1);
            }
        }

        byte[] rgbPacked = Z(rgbPlane);
        byte[] alphaPacked = [];
        if (hasAlpha)
        {
            byte[] alphaPlane = alphaLayout switch
            {
                0 => new byte[alignedW * height],
                1 => new byte[alignedW * alignedH],
                2 => new byte[width * height],
                _ => new byte[width * height - 1]
            };
            int strideAlpha = alphaLayout == 2 ? width : alignedW;
            if (alphaLayout == 3)
            {
                for (int i = 0; i < alphaPlane.Length; i++)
                    alphaPlane[i] = 0x11;
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    int rowDst = y * strideAlpha;
                    for (int x = 0; x < width; x++)
                        alphaPlane[rowDst + x] = filtered[y * stride + x * 4 + 3];
                }
            }

            alphaPacked = Z(alphaPlane);
        }

        byte[] header = new byte[headerSize];
        "QNT\0"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), version);
        if (version == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x08), offsetX);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x0C), offsetY);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x10), (uint)width);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14), (uint)height);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x18), channels * 8);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x20), (uint)rgbPacked.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x24), (uint)alphaPacked.Length);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x08), headerSize);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x0C), offsetX);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x10), offsetY);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14), (uint)width);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x18), (uint)height);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x1C), channels * 8);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x24), (uint)rgbPacked.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x28), (uint)alphaPacked.Length);
        }

        return [.. header, .. rgbPacked, .. alphaPacked];
    }

    private static byte[] BuildRct4x4Payload(byte[] row0Bgr)
    {
        // Initial literal run is always 1 pixel (eax = 0 => 3 bytes), followed by control byte 0x02
        // (next literal run = 2 * 3 + 3 = 9 bytes = 3 pixels), then a match with shiftIndex=9
        // (RctShiftTable[9] = 1 => row -1, col 0) and length 12 pixels (eax = 3 + u16(8) => 36 bytes).
        byte[] ctl = [(byte)((9 << 2) | 0x80 | 3), .. U16(8)];
        return [.. row0Bgr.AsSpan(0, 3), 0x02, .. row0Bgr.AsSpan(3, 9), .. ctl];
    }

    private static byte[] BuildRctFile(string tag, int width, int height, byte[] payload, string? password = null, string? baseName = null)
    {
        byte[] body = (byte[])payload.Clone();
        if (password is not null)
        {
            byte[] key = InitRctKey(password);
            for (int i = 0; i < body.Length; i++)
            {
                body[i] ^= key[i & 0x3FF];
            }
        }

        List<byte> file = [0x98, 0x5A, 0x92, 0x9A, .. Encoding.ASCII.GetBytes(tag), .. I(width), .. I(height), .. I(body.Length)];
        if (tag is "TC01" or "TS01")
        {
            byte[] nameBytes = baseName is null ? [] : Sjis.GetBytes(baseName);
            file.AddRange(U16((ushort)nameBytes.Length));
            file.AddRange(nameBytes);
        }

        file.AddRange(body);
        return [.. file];
    }

    private static byte[] BuildStartMjo(string password, bool encrypted)
    {
        byte[] pwBytes = Sjis.GetBytes(password);
        byte[] bytecode =
        [
            0x01, 0x08, .. U16((ushort)pwBytes.Length), .. pwBytes,
            0x35, 0x08, 0xD4, 0x6E, 0x7B, 0x7A, 0x00, 0x00
        ];

        byte[] header = new byte[0x1C];
        Encoding.ASCII.GetBytes(encrypted ? "MajiroObjX1.000" : "MjPlainBytecode").CopyTo(header, 0);
        // tableCount = 0 at offset 0x18.
        byte[] body = (byte[])bytecode.Clone();
        if (encrypted)
        {
            for (int i = 0; i < body.Length; i++)
            {
                uint word = Crc32Table[(i & 0x3FF) >> 2];
                body[i] ^= (byte)(word >> ((i & 3) * 8));
            }
        }

        return [.. header, .. I(body.Length), .. body];
    }

    private static byte[] BuildMajiroArcV1(string entryName, byte[] entryData)
    {
        byte[] nameBytes = [.. Sjis.GetBytes(entryName), 0x00];
        int namesOffset = 0x1C + 2 * 8;
        int dataOffset = namesOffset + nameBytes.Length;
        int endOffset = dataOffset + entryData.Length;

        List<byte> arc =
        [
            .. Encoding.ASCII.GetBytes("MajiroArcV1.000\0"),
            .. I(1),
            .. I(namesOffset),
            .. I(dataOffset),
            .. I(0), .. I(dataOffset),
            .. I(0), .. I(endOffset),
            .. nameBytes,
            .. entryData
        ];
        return [.. arc];
    }

    [Fact]
    public async Task G01SupportsTrueColorAndPaletteAndEnforcesLimits()
    {
        var decoder = new G00ImageDecoder();
        Assert.Contains(".g01", decoder.KnownExtensions);

        byte[] color = [0, 2, 0, 1, 0, .. I(14), .. I(8), 1, 3, 2, 1, 16, 0];
        using (var src = new MemoryBinarySource(color))
        {
            Assert.True(decoder.Probe("bg.g01", src, Default.Limits).IsMatch);
            Assert.False(decoder.Probe("bg.g01", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);

            var ok = await decoder.DecodeAsync("bg.g01", src, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal([1, 2, 3, 255, 1, 2, 3, 255], img.Images[0].Pixels);

            // packed = 6, unpacked = 6 => combined 12 > 11 must fail with ResourceLimitExceeded.
            var tooSmall = await decoder.DecodeAsync("bg.g01", src, new() { Limits = new() { MaxMemoryCacheBytes = 11 } });
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, tooSmall.Error!.Code);
        }

        byte[] palette = [1, 1, 0, 1, 0, .. I(16), .. I(7), 127, 1, 0, 70, 60, 50, 40, 0];
        using (var src = new MemoryBinarySource(palette))
        {
            var ok = await decoder.DecodeAsync("pal.g01", src, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal([50, 60, 70, 40], img.Images[0].Pixels);
        }

        using var truncated = new MemoryBinarySource(color.AsMemory(0, color.Length - 1));
        Assert.False((await decoder.DecodeAsync("bg.g01", truncated, Default)).IsSuccess);
    }

    [Fact]
    public async Task PurplePb3DecodesV1V5V6AndRejectsPngOrUnsupported()
    {
        var decoder = new PurplePb3ImageDecoder();

        // Plain PNG carrying .pb3 extension must NOT match PB3B probe.
        byte[] pngLike = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[64]];
        using (var pngSrc = new MemoryBinarySource(pngLike))
        {
            Assert.False(decoder.Probe("h_mr04_01a.pb3", pngSrc, Default.Limits).IsMatch);
        }

        byte[] bgra2x1 = [10, 20, 30, 255, 40, 50, 60, 128];
        byte[] expected2x1 = [30, 20, 10, 255, 60, 50, 40, 128];

        foreach (bool encryptedHeader in new[] { false, true })
        {
            byte[] v1 = BuildPb3V1(2, 1, 32, bgra2x1, encryptedHeader);
            using var src = new MemoryBinarySource(v1);
            Assert.True(decoder.Probe("ev.pb3", src, Default.Limits).IsMatch);
            Assert.False(decoder.Probe("ev.pb3", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);

            var ok = await decoder.DecodeAsync("ev.pb3", src, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal(expected2x1, img.Images[0].Pixels);

            var memFail = await decoder.DecodeAsync("ev.pb3", src, new() { Limits = new() { MaxMemoryCacheBytes = 100 } });
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, memFail.Error!.Code);

            using var trunc = new MemoryBinarySource(v1.AsMemory(0, v1.Length - 1));
            Assert.False((await decoder.DecodeAsync("ev.pb3", trunc, Default)).IsSuccess);
        }

        byte[] v5 = BuildPb3V5(2, 1, 32, bgra2x1);
        using (var src5 = new MemoryBinarySource(v5))
        {
            var ok5 = await decoder.DecodeAsync("v5.pb3", src5, Default);
            Assert.True(ok5.IsSuccess, ok5.Error?.Message);
            using var img5 = ok5.Value;
            Assert.Equal(expected2x1, img5.Images[0].Pixels);
        }

        // Unsupported PB3 v4 returns UnsupportedVariant.
        byte[] v4 = new byte[0x34];
        "PB3B"u8.CopyTo(v4);
        BinaryPrimitives.WriteUInt32LittleEndian(v4.AsSpan(4), 0x34);
        BinaryPrimitives.WriteUInt16LittleEndian(v4.AsSpan(0x1C), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(v4.AsSpan(0x1E), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(v4.AsSpan(0x20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(v4.AsSpan(0x22), 32);
        using (var src4 = new MemoryBinarySource(v4))
        {
            var r4 = await decoder.DecodeAsync("v4.pb3", src4, Default);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, r4.Error!.Code);
        }

        // PB3 v6 differential merges block 0 from overlay onto PB3 v1 base and keeps block 1.
        byte[] baseBgra = new byte[16 * 4];
        for (int i = 0; i < 16; i++)
        {
            baseBgra[i * 4] = 1;
            baseBgra[i * 4 + 1] = 2;
            baseBgra[i * 4 + 2] = 3;
            baseBgra[i * 4 + 3] = 255;
        }

        byte[] baseFile = BuildPb3V1(16, 1, 32, baseBgra);
        byte[] block0 = new byte[8 * 4];
        for (int i = 0; i < 8; i++)
        {
            block0[i * 4] = 9;
            block0[i * 4 + 1] = 8;
            block0[i * 4 + 2] = 7;
            block0[i * 4 + 3] = 200;
        }

        // flagByte = 0x40 => bit 7 (block 0) is 0 (replace), bit 6 (block 1) is 1 (keep base).
        byte[] v6 = BuildPb3V6(16, 1, "base", 0x40, block0);
        using (var src6 = new MemoryBinarySource(v6))
        {
            var ctx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]>
            {
                ["base.pb3"] = baseFile
            }));
            var ok6 = await decoder.DecodeAsync("diff.pb3", src6, ctx);
            Assert.True(ok6.IsSuccess, ok6.Error?.Message);
            using var img6 = ok6.Value;
            Assert.Equal([7, 8, 9, 200], img6.Images[0].Pixels[..4]);
            Assert.Equal([3, 2, 1, 255], img6.Images[0].Pixels.AsSpan(8 * 4, 4).ToArray());

            var pngBaseCtx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]>
            {
                ["base.pb3"] = pngLike
            }));
            var pngBaseRes = await decoder.DecodeAsync("diff.pb3", src6, pngBaseCtx);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, pngBaseRes.Error!.Code);
        }
    }

    [Fact]
    public async Task Glib2PgxDecodes24Bit32BitGmsAndBackRef()
    {
        var decoder = new Glib2PgxImageDecoder();

        // 24-bit PGX: alpha must be forced to 255 even when raw alpha byte is 0.
        byte[] raw24 = [10, 20, 30, 0, 40, 50, 60, 0];
        byte[] pgx24 = BuildPgx(2, 1, flags0: 0, flags1: 0, PackGlibLzssLiterals(raw24));
        using (var src24 = new MemoryBinarySource(pgx24))
        {
            Assert.True(decoder.Probe("b.pgx", src24, Default.Limits).IsMatch);
            Assert.False(decoder.Probe("b.pgx", src24, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);

            var ok = await decoder.DecodeAsync("b.pgx", src24, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal([30, 20, 10, 255, 60, 50, 40, 255], img.Images[0].Pixels);

            var memFail = await decoder.DecodeAsync("b.pgx", src24, new() { Limits = new() { MaxMemoryCacheBytes = 10 } });
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, memFail.Error!.Code);
        }

        // 32-bit PGX with GMS metadata block and inverted-nibble LZSS back-reference:
        // ctl=0x01 => literal 0xAA into frame[0xFEE], then (lo=0xEE, hi=0xFF) => offset 0xFEE, count=(~0xF & 0xF)+3 = 3.
        byte[] lzss1x1 = [0x01, 0xAA, 0xEE, 0xFF];
        byte[] pgx32 = BuildPgx(1, 1, flags0: 1, flags1: 0x1000, lzss1x1, gmsUnpacked: [1, 2, 3]);
        using (var src32 = new MemoryBinarySource(pgx32))
        {
            var ok = await decoder.DecodeAsync("cmn.pgx", src32, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal([0xAA, 0xAA, 0xAA, 0xAA], img.Images[0].Pixels);
        }

        using var trunc = new MemoryBinarySource(pgx24.AsMemory(0, pgx24.Length - 1));
        Assert.False((await decoder.DecodeAsync("b.pgx", trunc, Default)).IsSuccess);
    }

    [Fact]
    public async Task AliceQntDecodesV0AndV2AndValidatesChecksum()
    {
        var decoder = new AliceQntImageDecoder();

        byte[] bgr = [30, 20, 10, 35, 25, 15];
        byte[] qntV0 = BuildQnt(version: 0, headerSize: 0x30, offsetX: 0, offsetY: 0, width: 2, height: 1, bgr, hasAlpha: false);
        using (var src0 = new MemoryBinarySource(qntV0))
        {
            Assert.True(decoder.Probe("a.qnt", src0, Default.Limits).IsMatch);
            Assert.False(decoder.Probe("a.qnt", src0, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);

            var ok = await decoder.DecodeAsync("a.qnt", src0, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal([10, 20, 30, 255, 15, 25, 35, 255], img.Images[0].Pixels);
        }

        byte[] bgra =
        [
            30, 20, 10, 255, 35, 25, 15, 200,
            40, 30, 20, 150, 45, 35, 25, 100
        ];
        byte[] qntV2 = BuildQnt(version: 2, headerSize: 0x44, offsetX: -3, offsetY: 5, width: 2, height: 2, bgra, hasAlpha: true);
        using (var src2 = new MemoryBinarySource(qntV2))
        {
            var ok = await decoder.DecodeAsync("b.qnt", src2, Default);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal((-3, 5), (img.Images[0].OffsetX, img.Images[0].OffsetY));
            Assert.Equal(
                [
                    10, 20, 30, 255, 15, 25, 35, 200,
                    20, 30, 40, 150, 25, 35, 45, 100
                ],
                img.Images[0].Pixels);

            var memFail = await decoder.DecodeAsync("b.qnt", src2, new() { Limits = new() { MaxMemoryCacheBytes = 20 } });
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, memFail.Error!.Code);
        }

        // Flip Adler-32 trailer byte inside RGB zlib stream.
        byte[] badAdler = (byte[])qntV0.Clone();
        badAdler[^1] ^= 1;
        using (var badSrc = new MemoryBinarySource(badAdler))
        {
            Assert.False((await decoder.DecodeAsync("bad.qnt", badSrc, Default)).IsSuccess);
        }

        using var trunc = new MemoryBinarySource(qntV2.AsMemory(0, qntV2.Length - 1));
        Assert.False((await decoder.DecodeAsync("trunc.qnt", trunc, Default)).IsSuccess);
    }

    [Theory]
    [InlineData(0)] // alignedWidth * height
    [InlineData(1)] // alignedWidth * alignedHeight
    [InlineData(2)] // width * height (unpadded)
    public async Task AliceQntDecodesOddDimensionsAcrossAlphaLayouts(int alphaLayout)
    {
        var decoder = new AliceQntImageDecoder();
        byte[] bgra =
        [
            30, 20, 10, 255, 35, 25, 15, 220, 40, 30, 20, 180,
            50, 40, 30, 160, 55, 45, 35, 140, 60, 50, 40, 120,
            70, 60, 50, 100, 75, 65, 55, 80,  80, 70, 60, 60
        ];
        byte[] qnt = BuildQnt(version: 2, headerSize: 0x44, offsetX: 0, offsetY: 0, width: 3, height: 3, bgra, hasAlpha: true, alphaLayout: alphaLayout);
        using var src = new MemoryBinarySource(qnt);
        var ok = await decoder.DecodeAsync("odd.qnt", src, Default);
        Assert.True(ok.IsSuccess, ok.Error?.Message);
        using var img = ok.Value;
        Assert.Equal(
            [
                10, 20, 30, 255, 15, 25, 35, 220, 20, 30, 40, 180,
                30, 40, 50, 160, 35, 45, 55, 140, 40, 50, 60, 120,
                50, 60, 70, 100, 55, 65, 75, 80,  60, 70, 80, 60
            ],
            img.Images[0].Pixels);
    }

    [Fact]
    public async Task AliceQntRejectsInvalidAlphaLengthAndCorruptAlphaAdler()
    {
        var decoder = new AliceQntImageDecoder();
        byte[] bgra =
        [
            30, 20, 10, 255, 35, 25, 15, 220, 40, 30, 20, 180,
            50, 40, 30, 160, 55, 45, 35, 140, 60, 50, 40, 120,
            70, 60, 50, 100, 75, 65, 55, 80,  80, 70, 60, 60
        ];

        byte[] badAlphaLen = BuildQnt(version: 2, headerSize: 0x44, offsetX: 0, offsetY: 0, width: 3, height: 3, bgra, hasAlpha: true, alphaLayout: 3);
        using (var src = new MemoryBinarySource(badAlphaLen))
            Assert.False((await decoder.DecodeAsync("bad_alpha_len.qnt", src, Default)).IsSuccess);

        byte[] validOdd = BuildQnt(version: 2, headerSize: 0x44, offsetX: 0, offsetY: 0, width: 3, height: 3, bgra, hasAlpha: true, alphaLayout: 1);
        validOdd[^1] ^= 1;
        using (var src = new MemoryBinarySource(validOdd))
            Assert.False((await decoder.DecodeAsync("bad_alpha_adler.qnt", src, Default)).IsSuccess);
    }

    [Fact]
    public async Task MajiroRctTs00AndTs01SupportKeyResolutionAndRejectWrongKeys()
    {
        var decoder = new MajiroRctImageDecoder();
        byte[] row0 = [10, 20, 30, 40, 50, 60, 70, 80, 90, 11, 22, 33];
        byte[] payload = BuildRct4x4Payload(row0);
        const string customPassword = "synthetic_majiro_test_key_99";
        byte[] ts00 = BuildRctFile("TS00", 4, 4, payload, customPassword);

        using (var src = new MemoryBinarySource(ts00))
        {
            var probe = decoder.Probe("cg.rct", src, Default.Limits);
            Assert.True(probe.IsMatch);
            Assert.True(probe.IsProtected);
            Assert.False(decoder.Probe("cg.rct", src, new ResourceLimits { MaxProbeBytes = 1 }).IsMatch);

            // Explicit key succeeds.
            var ok = await decoder.DecodeAsync("cg.rct", src, With("rct_key", customPassword));
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            Assert.Equal([30, 20, 10, 255], img.Images[0].Pixels[..4]);
            Assert.Equal([33, 22, 11, 255], img.Images[0].Pixels.AsSpan(3 * 4, 4).ToArray());
            Assert.Equal([30, 20, 10, 255], img.Images[0].Pixels.AsSpan(4 * 4, 4).ToArray());

            // Wrong explicit key yields ProtectedResource.
            var wrong = await decoder.DecodeAsync("cg.rct", src, With("rct_key", "wrong_password"));
            Assert.Equal(DiagnosticCode.ProtectedResource, wrong.Error!.Code);

            // Missing key with no companion yields KeyRequired.
            var missing = await decoder.DecodeAsync("cg.rct", src, Default);
            Assert.Equal(DiagnosticCode.KeyRequired, missing.Error!.Code);

            // Companion start.mjo (encrypted MajiroObjX1.000) resolves key automatically.
            var mjoCtx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]>
            {
                ["start.mjo"] = BuildStartMjo(customPassword, encrypted: true)
            }));
            var fromMjo = await decoder.DecodeAsync("cg.rct", src, mjoCtx);
            Assert.True(fromMjo.IsSuccess, fromMjo.Error?.Message);

            // Companion scenario.arc -> start.mjo resolves key automatically.
            byte[] scenarioArc = BuildMajiroArcV1("start.mjo", BuildStartMjo(customPassword, encrypted: true));
            var arcCtx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]>
            {
                ["scenario.arc"] = scenarioArc
            }));
            var fromArc = await decoder.DecodeAsync("cg.rct", src, arcCtx);
            Assert.True(fromArc.IsSuccess, fromArc.Error?.Message);

            // Combined packed + unpacked memory budget enforced.
            var memFail = await decoder.DecodeAsync("cg.rct", src, new()
            {
                Limits = new() { MaxMemoryCacheBytes = 40 }
            });
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, memFail.Error!.Code);
        }

        // Bundled Wave3Schemes.json key resolves automatically without explicit key or companion.
        const string amberQuartzKey = "夕焼け。学校の屋上。そこに伸びる二つの影。";
        byte[] ts00Bundled = BuildRctFile("TS00", 4, 4, payload, amberQuartzKey);
        using (var bundledSrc = new MemoryBinarySource(ts00Bundled))
        {
            var bundledRes = await decoder.DecodeAsync("bundled.rct", bundledSrc, Default);
            Assert.True(bundledRes.IsSuccess, bundledRes.Error?.Message);
        }

        // TS01 differential overlay substitutes BGR (0, 0, 255) from base TS00 frame.
        byte[] overlayRow0 = [0, 0, 255, 1, 2, 3, 0, 0, 255, 4, 5, 6];
        byte[] ts01 = BuildRctFile("TS01", 4, 4, BuildRct4x4Payload(overlayRow0), customPassword, "base.rct");
        using (var ts01Src = new MemoryBinarySource(ts01))
        {
            var ctx = new OperationContext
            {
                Keys = new DictionaryKeyMaterialProvider([new("rct_key", customPassword)]),
                CompanionResolver = new MapCompanionResolver(new Dictionary<string, byte[]>
                {
                    ["base.rct"] = ts00
                })
            };
            var ok = await decoder.DecodeAsync("diff.rct", ts01Src, ctx);
            Assert.True(ok.IsSuccess, ok.Error?.Message);
            using var img = ok.Value;
            // Pixel 0 was transparent key (0,0,255) -> inherits base RGBA (30,20,10,255).
            Assert.Equal([30, 20, 10, 255], img.Images[0].Pixels[..4]);
            // Pixel 1 was BGR (1,2,3) -> RGBA (3,2,1,255).
            Assert.Equal([3, 2, 1, 255], img.Images[0].Pixels.AsSpan(4, 4).ToArray());
        }

        using var trunc = new MemoryBinarySource(ts00.AsMemory(0, ts00.Length - 1));
        Assert.False((await decoder.DecodeAsync("cg.rct", trunc, With("rct_key", customPassword))).IsSuccess);
    }

    private sealed class CountingCompanionResolver(IReadOnlyDictionary<string, byte[]> files) : ICompanionResolver
    {
        public Dictionary<string, int> OpenCounts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(
            string directoryOrEmpty,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([.. files.Keys]);

        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string referencePath, OperationContext context)
        {
            OpenCounts[referencePath] = OpenCounts.GetValueOrDefault(referencePath) + 1;
            if (files.TryGetValue(referencePath, out byte[]? data))
            {
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            }

            return ValueTask.FromResult(
                Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, $"Missing {referencePath}.", referencePath));
        }
    }

    private static byte[] BuildPb3JbpHeaderOnly(int pb3Width, int pb3Height, int jbpWidth, int jbpHeight, int alignMode)
    {
        byte[] file = new byte[0x34 + 0x24];
        "PB3B"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)file.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x1C), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x1E), (ushort)pb3Width);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x20), (ushort)pb3Height);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x22), 24);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x34 + 4), 0x24);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x34 + 8), (uint)alignMode << 28);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x34 + 0x10), (ushort)jbpWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x34 + 0x12), (ushort)jbpHeight);
        return file;
    }

    [Fact]
    public async Task PurplePb3EnforcesCyclesDepthBudgetJbpValidationAndV1Bounds()
    {
        var decoder = new PurplePb3ImageDecoder();

        // H5: multi-file cycle A -> B -> A must fail with MalformedData.
        byte[] block0 = new byte[8 * 4];
        byte[] cycA = BuildPb3V6(16, 1, "b", 0x40, block0);
        byte[] cycB = BuildPb3V6(16, 1, "a", 0x40, block0);
        using (var srcA = new MemoryBinarySource(cycA))
        {
            var ctx = Default.WithCompanionResolver(new MapCompanionResolver(new Dictionary<string, byte[]>
            {
                ["b.pb3"] = cycB,
                ["a.pb3"] = cycA
            }));
            var res = await decoder.DecodeAsync("a.pb3", srcA, ctx);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }

        // H5: MaxNestingDepth and cumulative MaxMemoryCacheBytes across top -> mid -> base chain.
        byte[] baseBgra = new byte[16 * 4];
        for (int i = 0; i < 16; i++)
        {
            baseBgra[i * 4] = 1;
            baseBgra[i * 4 + 1] = 2;
            baseBgra[i * 4 + 2] = 3;
            baseBgra[i * 4 + 3] = 255;
        }

        byte[] baseFile = BuildPb3V1(16, 1, 32, baseBgra);
        byte[] midFile = BuildPb3V6(16, 1, "base", 0x40, block0);
        byte[] topFile = BuildPb3V6(16, 1, "mid", 0x40, block0);
        var chainResolver = new MapCompanionResolver(new Dictionary<string, byte[]>
        {
            ["base.pb3"] = baseFile,
            ["mid.pb3"] = midFile
        });

        using (var topSrc = new MemoryBinarySource(topFile))
        using (var baseSrc = new MemoryBinarySource(baseFile))
        {
            var depth1 = new OperationContext
            {
                Limits = new ResourceLimits { MaxNestingDepth = 1 },
                CompanionResolver = chainResolver
            };
            Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("top.pb3", topSrc, depth1)).Error!.Code);

            var depth2 = new OperationContext
            {
                Limits = new ResourceLimits { MaxNestingDepth = 2 },
                CompanionResolver = chainResolver
            };
            Assert.True((await decoder.DecodeAsync("top.pb3", topSrc, depth2)).IsSuccess);

            // base alone fits in 350 bytes (208 raw + 16 plane + 64 rgba = 288); chain exceeds 350.
            var tightMem = new OperationContext
            {
                Limits = new ResourceLimits { MaxMemoryCacheBytes = 350 },
                CompanionResolver = chainResolver
            };
            Assert.True((await decoder.DecodeAsync("base.pb3", baseSrc, tightMem)).IsSuccess);
            Assert.Equal(DiagnosticCode.ResourceLimitExceeded, (await decoder.DecodeAsync("top.pb3", topSrc, tightMem)).Error!.Code);
        }

        // M4: alignment mode 0 with non-multiple-of-16 aligned dimensions fails with UnsupportedVariant.
        foreach (int badWidth in new[] { 8, 24 })
        {
            using var alignSrc = new MemoryBinarySource(BuildPb3JbpHeaderOnly(badWidth, 16, badWidth, 16, alignMode: 0));
            var alignRes = await decoder.DecodeAsync("align0.pb3", alignSrc, Default);
            Assert.False(alignRes.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, alignRes.Error!.Code);
        }

        // M5: narrower or shorter embedded JBP1 must be rejected.
        using (var narrowSrc = new MemoryBinarySource(BuildPb3JbpHeaderOnly(32, 16, 16, 16, alignMode: 1)))
        {
            var narrowRes = await decoder.DecodeAsync("narrow.pb3", narrowSrc, Default);
            Assert.False(narrowRes.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, narrowRes.Error!.Code);
        }

        using (var shortSrc = new MemoryBinarySource(BuildPb3JbpHeaderOnly(32, 16, 32, 8, alignMode: 1)))
        {
            var shortRes = await decoder.DecodeAsync("short.pb3", shortSrc, Default);
            Assert.False(shortRes.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, shortRes.Error!.Code);
        }

        // M6: PB3B v1 negative/oversized component lengths and invalid block stream length must fail.
        byte[] bgra2x1 = [10, 20, 30, 255, 40, 50, 60, 128];
        byte[] validV1 = BuildPb3V1(2, 1, 32, bgra2x1);
        int data1Off = BinaryPrimitives.ReadInt32LittleEndian(validV1.AsSpan(0x2C));
        int data2Off = BinaryPrimitives.ReadInt32LittleEndian(validV1.AsSpan(0x30));

        byte[] negLen = (byte[])validV1.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(negLen.AsSpan(data1Off), -1);
        using (var src = new MemoryBinarySource(negLen))
            Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("neg.pb3", src, Default)).Error!.Code);

        byte[] hugeLen = (byte[])validV1.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(hugeLen.AsSpan(data1Off), int.MaxValue);
        using (var src = new MemoryBinarySource(hugeLen))
            Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("huge.pb3", src, Default)).Error!.Code);

        byte[] overData2 = (byte[])validV1.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(overData2.AsSpan(data2Off + 4), validV1.Length);
        using (var src = new MemoryBinarySource(overData2))
            Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("over2.pb3", src, Default)).Error!.Code);

        byte[] badBlockBit = (byte[])validV1.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badBlockBit.AsSpan(data1Off + 16), validV1.Length);
        using (var src = new MemoryBinarySource(badBlockBit))
            Assert.Equal(DiagnosticCode.MalformedData, (await decoder.DecodeAsync("bbit.pb3", src, Default)).Error!.Code);
    }

    [Fact]
    public async Task Glib2PgxBoundsPackedPayloadAndRejectsOversizedMatch()
    {
        var decoder = new Glib2PgxImageDecoder();

        // M10: LZSS must NOT read trailing bytes past declaredPacked (5 bytes declared, 4 extra appended).
        byte[] truncatedPacked = [0xFF, 1, 2, 3, 4];
        byte[] pgxOverRead = [.. BuildPgx(2, 1, flags0: 0, flags1: 0, truncatedPacked), 5, 6, 7, 8];
        using (var src = new MemoryBinarySource(pgxOverRead))
        {
            var res = await decoder.DecodeAsync("over.pgx", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }

        // M10: final match length 3 with only 2 output bytes remaining must fail instead of clipping.
        byte[] oversizedMatch = [0x03, 0x11, 0x22, 0xEE, 0xFF];
        byte[] pgxOversized = BuildPgx(1, 1, flags0: 1, flags1: 0, oversizedMatch);
        using (var src = new MemoryBinarySource(pgxOversized))
        {
            var res = await decoder.DecodeAsync("match.pgx", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }
    }

    [Fact]
    public async Task Glib2PgxAcceptsCleanEofTailPadding()
    {
        var decoder = new Glib2PgxImageDecoder();
        byte[] lzssTail = [0x07, 0xFF, 0x00, 0x00];
        byte[] pgx = BuildPgx(1, 1, flags0: 1, flags1: 0x1000, lzssTail, gmsUnpacked: [1, 2, 3]);
        using var src = new MemoryBinarySource(pgx);

        var result = await decoder.DecodeAsync("placeholder.pgx", src, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var image = result.Value;
        Assert.Equal([0, 0, 0xFF, 0], image.Images[0].Pixels);
    }

    [Fact]
    public async Task MajiroRctRespectsMaxNestingDepthAndPreventsCycles()
    {
        var decoder = new MajiroRctImageDecoder();
        const string pw = "synthetic_majiro_depth_key";
        byte[] baseRow = [10, 20, 30, 10, 20, 30, 10, 20, 30, 10, 20, 30];
        byte[] transparentRow = [0, 0, 255, 1, 2, 3, 0, 0, 255, 4, 5, 6];

        byte[] baseFile = BuildRctFile("TS00", 4, 4, BuildRct4x4Payload(baseRow), pw);
        byte[] midFile = BuildRctFile("TS01", 4, 4, BuildRct4x4Payload(transparentRow), pw, "base.rct");
        byte[] topFile = BuildRctFile("TS01", 4, 4, BuildRct4x4Payload(transparentRow), pw, "mid.rct");

        using (var topSrc = new MemoryBinarySource(topFile))
        {
            var r1 = new CountingCompanionResolver(new Dictionary<string, byte[]>
            {
                ["mid.rct"] = midFile,
                ["base.rct"] = baseFile
            });
            var ctx1 = new OperationContext
            {
                Limits = new ResourceLimits { MaxNestingDepth = 1 },
                Keys = new DictionaryKeyMaterialProvider([new("rct_key", pw)]),
                CompanionResolver = r1
            };
            var ok1 = await decoder.DecodeAsync("top.rct", topSrc, ctx1);
            Assert.True(ok1.IsSuccess, ok1.Error?.Message);
            Assert.Equal(0, r1.OpenCounts.GetValueOrDefault("base.rct"));
            Assert.Equal([255, 0, 0, 255], ok1.Value.Images[0].Pixels[..4]);

            var r2 = new CountingCompanionResolver(new Dictionary<string, byte[]>
            {
                ["mid.rct"] = midFile,
                ["base.rct"] = baseFile
            });
            var ctx2 = new OperationContext
            {
                Limits = new ResourceLimits { MaxNestingDepth = 2 },
                Keys = new DictionaryKeyMaterialProvider([new("rct_key", pw)]),
                CompanionResolver = r2
            };
            var ok2 = await decoder.DecodeAsync("top.rct", topSrc, ctx2);
            Assert.True(ok2.IsSuccess, ok2.Error?.Message);
            Assert.Equal(1, r2.OpenCounts.GetValueOrDefault("base.rct"));
            Assert.Equal([30, 20, 10, 255], ok2.Value.Images[0].Pixels[..4]);
        }

        byte[] cycA = BuildRctFile("TS01", 4, 4, BuildRct4x4Payload(transparentRow), pw, "cyc_b.rct");
        byte[] cycB = BuildRctFile("TS01", 4, 4, BuildRct4x4Payload(transparentRow), pw, "cyc_a.rct");
        var cycResolver = new CountingCompanionResolver(new Dictionary<string, byte[]>
        {
            ["cyc_a.rct"] = cycA,
            ["cyc_b.rct"] = cycB
        });
        using (var cycSrc = new MemoryBinarySource(cycA))
        {
            var cycCtx = new OperationContext
            {
                Limits = new ResourceLimits { MaxNestingDepth = 4 },
                Keys = new DictionaryKeyMaterialProvider([new("rct_key", pw)]),
                CompanionResolver = cycResolver
            };
            var cycOk = await decoder.DecodeAsync("cyc_a.rct", cycSrc, cycCtx);
            Assert.True(cycOk.IsSuccess, cycOk.Error?.Message);
            Assert.Equal(1, cycResolver.OpenCounts.GetValueOrDefault("cyc_b.rct"));
            Assert.Equal(0, cycResolver.OpenCounts.GetValueOrDefault("cyc_a.rct"));
        }
    }
}
