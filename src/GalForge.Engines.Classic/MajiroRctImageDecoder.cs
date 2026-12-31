namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Majiro engine .rct (<c>TC00</c>, <c>TC01</c>, <c>TS00</c>, <c>TS01</c>) and .rc8 (<c>8_00</c>) images.
/// Supports encrypted <c>TS00</c>/<c>TS01</c> via explicit <c>rct_key</c>, companion <c>start.mjo</c> / <c>scenario.arc</c>,
/// and embedded GARbro-Mod Wave 3 keys (<c>GalForge.Wave3Schemes.json</c>).
/// Automatically resolves optional differential base frames and <c>_.rc8</c> alpha masks when a companion resolver is available.
/// </summary>
public sealed class MajiroRctImageDecoder() : ClassicImage("image.majiro.rct", "Majiro RCT/RC8", "Majiro", ".rct", ".rc8")
{
    private const string Wave3ResourceName = "GalForge.Wave3Schemes.json";
    private const int HeaderSize = 0x14;
    private const int PaletteBytes = 0x300;
    private const int BaseRecursionLimit = 8;
    private const int MaxKeyTrailBytes = 4;

    private const uint TagTc00 = 0x30304354u; // "TC00" LE
    private const uint TagTc01 = 0x31304354u; // "TC01" LE
    private const uint TagTs00 = 0x30305354u; // "TS00" LE
    private const uint TagTs01 = 0x31305354u; // "TS01" LE
    private const uint TagRc8  = 0x30305F38u; // "8_00" LE

    private static ReadOnlySpan<byte> MagicBytes => [0x98, 0x5A, 0x92, 0x9A];
    private static readonly uint[] Crc32Table = Wave2.MakeCrc32Table();
    private static readonly Lazy<string[]> BundledKeys = new(LoadBundledKeys);

    private static ReadOnlySpan<sbyte> RctShiftTable =>
    [
        -16, -32, -48, -64, -80, -96,
        49, 33, 17, 1, -15, -31, -47,
        50, 34, 18, 2, -14, -30, -46,
        51, 35, 19, 3, -13, -29, -45,
        36, 20, 4, -12, -28
    ];

    private static ReadOnlySpan<sbyte> Rc8ShiftTable =>
    [
        -16, -32, -48, -64,
        49, 33, 17, 1, -15, -31, -47,
        34, 18, 2, -14, -30
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < HeaderSize || s.Length < HeaderSize || !Magic(s, MagicBytes))
        {
            return false;
        }

        Span<byte> tag = stackalloc byte[4];
        s.ReadExactlyAt(4, tag);
        bool isTc00 = tag.SequenceEqual("TC00"u8);
        bool isTc01 = tag.SequenceEqual("TC01"u8);
        bool isTs00 = tag.SequenceEqual("TS00"u8);
        bool isTs01 = tag.SequenceEqual("TS01"u8);
        bool isRc8 = tag.SequenceEqual("8_00"u8);
        if (!isTc00 && !isTc01 && !isTs00 && !isTs01 && !isRc8)
        {
            return false;
        }

        if ((isTc01 || isTs01) && (limits.MaxProbeBytes < HeaderSize + 2 || s.Length < HeaderSize + 2))
        {
            return false;
        }

        uint width = s.ReadUInt32LE(8);
        uint height = s.ReadUInt32LE(12);
        return width > 0 && height > 0;
    }

    protected override bool HasProtection(string name, IBinarySource source)
    {
        if (source.Length < 8)
        {
            return false;
        }

        uint tag = source.ReadUInt32LE(4);
        return tag is TagTs00 or TagTs01;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        uint tag = s.ReadUInt32LE(4);
        if (tag == TagRc8)
        {
            return new([DecodeRc8Image(s, c)]);
        }

        bool isEncrypted = tag is TagTs00 or TagTs01;
        bool hasBaseName = tag is TagTc01 or TagTs01;
        Require(isEncrypted || tag is TagTc00 or TagTc01, "Unsupported Majiro image variant.");

        int width = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(width, height, c.Limits);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFileName(name)
        };
        int maxDepth = c.Limits.MaxNestingDepth > 0
            ? Math.Min(BaseRecursionLimit, c.Limits.MaxNestingDepth)
            : BaseRecursionLimit;

        byte[] bgr = await DecodeRctPixelsAsync(s, width, height, hasBaseName, isEncrypted, c, visited, depth: 0, maxDepth)
            .ConfigureAwait(false);
        byte[] rgba = new byte[rgbaSize];
        int pixelCount = checked(width * height);
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0x3FFF) == 0 && i > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            Bgra(bgr.AsSpan(i * 3, 3), rgba.AsSpan(i * 4, 4), 3);
        }

        if (c.CompanionResolver is not null)
        {
            await TryApplyAlphaMaskAsync(name, width, height, rgba, c).ConfigureAwait(false);
        }

        string variant = tag switch
        {
            TagTc00 => "TC00",
            TagTc01 => "TC01",
            TagTs00 => "TS00",
            TagTs01 => "TS01",
            _ => "UNKNOWN"
        };
        return new([new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string>
        {
            ["majiro.variant"] = variant,
            ["majiro.encrypted"] = isEncrypted ? "true" : "false"
        })]);
    }

    private static DecodedImage DecodeRc8Image(IBinarySource s, OperationContext c)
    {
        int width = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(width, height, c.Limits);

        (byte[] palette, byte[] indices) = DecodeRc8Raw(s, width, height, c);
        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < indices.Length; i++)
        {
            if ((i & 0x3FFF) == 0 && i > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            int palOffset = indices[i] * 3;
            int dst = i * 4;
            rgba[dst] = palette[palOffset];
            rgba[dst + 1] = palette[palOffset + 1];
            rgba[dst + 2] = palette[palOffset + 2];
            rgba[dst + 3] = 255;
        }

        return new DecodedImage(width, height, rgba, metadata: new Dictionary<string, string> { ["majiro.variant"] = "8_00" });
    }

    private static async ValueTask TryApplyAlphaMaskAsync(
        string name,
        int width,
        int height,
        byte[] rgba,
        OperationContext c)
    {
        string maskName = Path.GetFileNameWithoutExtension(name) + "_.rc8";
        var result = await c.CompanionResolver!.TryOpenCompanionAsync(maskName, c).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return;
        }

        try
        {
            using var maskSource = result.Value;
            if (maskSource.Length < HeaderSize + PaletteBytes || !Magic(maskSource, MagicBytes))
            {
                return;
            }

            if (maskSource.ReadUInt32LE(4) != TagRc8)
            {
                return;
            }

            uint maskWidth = maskSource.ReadUInt32LE(8);
            uint maskHeight = maskSource.ReadUInt32LE(12);
            if (maskWidth != width || maskHeight != height)
            {
                return;
            }

            (byte[] palette, byte[] indices) = DecodeRc8Raw(maskSource, width, height, c);
            for (int i = 0; i < indices.Length; i++)
            {
                if ((i & 0x3FFF) == 0 && i > 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                int palOffset = indices[i] * 3;
                int gray = (palette[palOffset] + palette[palOffset + 1] + palette[palOffset + 2]) / 3;
                rgba[i * 4 + 3] = unchecked((byte)(255 - gray));
            }
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            // Keep opaque alpha if optional mask companion is malformed.
        }
    }

    private async ValueTask<byte[]> DecodeRctPixelsAsync(
        IBinarySource s,
        int width,
        int height,
        bool hasBaseName,
        bool isEncrypted,
        OperationContext c,
        HashSet<string> visited,
        int depth,
        int maxDepth)
    {
        long dataOffset = HeaderSize;
        int baseNameLength = 0;
        if (hasBaseName)
        {
            Require(s.Length >= HeaderSize + 2, "Truncated Majiro TC01/TS01 header.");
            baseNameLength = s.ReadUInt16LE(HeaderSize);
            dataOffset = checked(HeaderSize + 2L + baseNameLength);
        }

        int dataSize = Size(s.ReadUInt32LE(16), c.Limits.MaxMemoryCacheBytes);
        int unpackedSize = Size(checked((long)width * height * 3), c.Limits.MaxDecodedImageBytes);
        Size(checked((long)dataSize + unpackedSize), c.Limits.MaxMemoryCacheBytes);

        byte[]? basePixels = null;
        if (baseNameLength > 0 && c.CompanionResolver is not null && depth < maxDepth)
        {
            basePixels = await TryDecodeBaseFrameAsync(
                s, HeaderSize + 2, baseNameLength, width, height, c, visited, depth + 1, maxDepth)
                .ConfigureAwait(false);
        }

        byte[] packed = Bytes(s, dataOffset, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] overlay = isEncrypted
            ? await DecryptAndUnpackRctAsync(packed, width, height, c).ConfigureAwait(false)
            : UnpackRct(packed, width, height, out _, c.CancellationToken);

        if (basePixels is not null)
        {
            // BGR (0, 0, 255) acts as the transparent key color for TC01/TS01 differential overlays.
            for (int i = 0, pixelIndex = 0; i < overlay.Length; i += 3, pixelIndex++)
            {
                if ((pixelIndex & 0x3FFF) == 0 && pixelIndex > 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                if (overlay[i] == 0 && overlay[i + 1] == 0 && overlay[i + 2] == 255)
                {
                    overlay[i] = basePixels[i];
                    overlay[i + 1] = basePixels[i + 1];
                    overlay[i + 2] = basePixels[i + 2];
                }
            }
        }

        return overlay;
    }

    private async ValueTask<byte[]> DecryptAndUnpackRctAsync(byte[] packed, int width, int height, OperationContext c)
    {
        // (a) Explicit caller-supplied key.
        string? explicitKey = Key(c, "rct_key");
        if (!string.IsNullOrEmpty(explicitKey))
        {
            if (TryDecryptAndUnpack(packed, width, height, explicitKey, requireCompactTail: false, c.CancellationToken, out byte[] explicitPixels))
            {
                return explicitPixels;
            }

            throw Protected(false, "rct_key");
        }

        // (b) Companion start.mjo or scenario.arc -> start.mjo.
        bool hadCompanionKey = false;
        if (c.CompanionResolver is not null)
        {
            string? companionKey = await TryFindKeyFromCompanionsAsync(c).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(companionKey))
            {
                hadCompanionKey = true;
                if (TryDecryptAndUnpack(packed, width, height, companionKey, requireCompactTail: true, c.CancellationToken, out byte[] companionPixels))
                {
                    return companionPixels;
                }
            }
        }

        // (c) Bundled keys exported from GARbro-Mod (MIT).
        foreach (string candidate in BundledKeys.Value)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (TryDecryptAndUnpack(packed, width, height, candidate, requireCompactTail: true, c.CancellationToken, out byte[] bundledPixels))
            {
                return bundledPixels;
            }
        }

        // (d) No matching key available.
        throw Protected(!hadCompanionKey, "rct_key");
    }

    private static bool TryDecryptAndUnpack(
        byte[] encrypted,
        int width,
        int height,
        string password,
        bool requireCompactTail,
        CancellationToken ct,
        out byte[] pixels)
    {
        pixels = [];
        byte[] keyTable;
        try
        {
            keyTable = InitDecryptionKey(password);
        }
        catch (EncoderFallbackException)
        {
            return false;
        }

        byte[] decrypted = new byte[encrypted.Length];
        for (int i = 0; i < encrypted.Length; i++)
        {
            if ((i & 0xFFFF) == 0 && i > 0)
                ct.ThrowIfCancellationRequested();
            decrypted[i] = (byte)(encrypted[i] ^ keyTable[i & 0x3FF]);
        }

        try
        {
            byte[] output = UnpackRct(decrypted, width, height, out int consumed, ct);
            if (requireCompactTail && decrypted.Length - consumed > MaxKeyTrailBytes)
            {
                return false;
            }

            pixels = output;
            return true;
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return false;
        }
    }

    private static byte[] InitDecryptionKey(string password)
    {
        byte[] passBytes = Sjis.GetBytes(password);
        uint crc32 = Wave2.Crc32(passBytes);
        byte[] keyTable = new byte[0x400];
        for (int i = 0; i < 0x100; i++)
        {
            uint word = crc32 ^ Crc32Table[(i + crc32) & 0xFF];
            BinaryPrimitives.WriteUInt32LittleEndian(keyTable.AsSpan(i * 4, 4), word);
        }

        return keyTable;
    }

    private static async ValueTask<string?> TryFindKeyFromCompanionsAsync(OperationContext c)
    {
        var resolver = c.CompanionResolver!;
        var direct = await resolver.TryOpenCompanionAsync("start.mjo", c).ConfigureAwait(false);
        if (direct.IsSuccess)
        {
            try
            {
                using var mjoSource = direct.Value;
                byte[] script = Bytes(mjoSource, 0, mjoSource.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                string? key = ExtractKeyFromMjo(script, c.CancellationToken);
                if (!string.IsNullOrEmpty(key))
                {
                    return key;
                }
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
            }
        }

        var scenario = await resolver.TryOpenCompanionAsync("scenario.arc", c).ConfigureAwait(false);
        if (!scenario.IsSuccess)
        {
            return null;
        }

        try
        {
            using var arcSource = scenario.Value;
            byte[]? script = TryReadEntryFromMajiroArc(arcSource, "start.mjo", c);
            return script is null ? null : ExtractKeyFromMjo(script, c.CancellationToken);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return null;
        }
    }

    private static byte[]? TryReadEntryFromMajiroArc(IBinarySource s, string targetName, OperationContext c)
    {
        if (s.Length < 0x1C || !Magic(s, "MajiroArcV"u8))
        {
            return null;
        }

        byte versionByte = s.ReadUInt8(0x0A);
        int version = versionByte - '0';
        if (version is < 1 or > 3 || !Magic(s, ".000\0"u8, 0x0B))
        {
            return null;
        }

        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        long namesOffset = s.ReadUInt32LE(0x14);
        long dataOffset = s.ReadUInt32LE(0x18);
        if (count <= 0 || dataOffset <= namesOffset || dataOffset >= s.Length)
        {
            return null;
        }

        int entrySize = 4 * (version + 1);
        long tableCount = count + (version == 1 ? 1L : 0L);
        long tableSize = Size(checked(tableCount * entrySize), c.Limits.MaxIndexBytes);
        if (checked(0x1C + tableSize) != namesOffset)
        {
            return null;
        }

        int namesSize = Size(dataOffset - namesOffset, c.Limits.MaxMetadataBytes);
        byte[] table = Bytes(s, 0x1C, tableSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] names = Bytes(s, namesOffset, namesSize, c.Limits.MaxMetadataBytes, c.CancellationToken);

        int hashSize = version < 3 ? 4 : 8;
        int namePos = 0;
        int remainingNames = names.Length;
        int tablePos = 0;

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int zero = Array.IndexOf(names, (byte)0, namePos, remainingNames);
            if (zero < 0)
            {
                break;
            }

            int nameLen = zero - namePos;
            string entryName = Sjis.GetString(names, namePos, nameLen);
            namePos = zero + 1;
            remainingNames -= nameLen + 1;

            long offset = U32(table, tablePos + hashSize);
            long size;
            if (version == 1)
            {
                long offsetNext = U32(table, tablePos + entrySize + hashSize);
                size = offsetNext >= offset ? offsetNext - offset : 0;
            }
            else
            {
                size = U32(table, tablePos + hashSize + 4);
            }

            tablePos += entrySize;

            if (offset < dataOffset)
            {
                return null;
            }

            Bounds(offset, size, s.Length);
            if (string.Equals(entryName, targetName, StringComparison.OrdinalIgnoreCase))
            {
                return Bytes(s, offset, size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            }
        }

        return null;
    }

    private static string? ExtractKeyFromMjo(byte[] script, CancellationToken ct)
    {
        if (script.Length < 0x20)
        {
            return null;
        }

        bool isEncrypted = script.AsSpan(0, 15).SequenceEqual("MajiroObjX1.000"u8);
        bool isPlain = script.AsSpan(0, 15).SequenceEqual("MjPlainBytecode"u8);
        if (!isEncrypted && !isPlain)
        {
            return null;
        }

        int tableCount = I32(script, 0x18);
        if (tableCount < 0)
        {
            return null;
        }

        if (isEncrypted)
        {
            long encOffset = 0x1CL + 8L * tableCount;
            if (encOffset < 0x1C || encOffset >= script.Length - 4)
            {
                return null;
            }

            int count = I32(script, (int)encOffset);
            int start = checked((int)encOffset + 4);
            if (count <= 0 || count > script.Length - start)
            {
                return null;
            }

            for (int i = 0; i < count; i++)
            {
                if ((i & 0xFFFF) == 0 && i > 0)
                    ct.ThrowIfCancellationRequested();
                uint tableWord = Crc32Table[(i & 0x3FF) >> 2];
                byte keyByte = (byte)(tableWord >> ((i & 3) * 8));
                script[start + i] ^= keyByte;
            }
        }

        long scanStart = 0x20L + 8L * tableCount;
        if (scanStart < 0x20 || scanStart >= script.Length - 4)
        {
            return null;
        }

        for (int offset = (int)scanStart; offset < script.Length - 10; offset++)
        {
            if ((offset & 0xFFFF) == 0)
                ct.ThrowIfCancellationRequested();
            offset = Array.IndexOf(script, (byte)0x01, offset);
            if (offset < 0 || offset + 10 >= script.Length)
            {
                break;
            }

            if (script[offset + 1] != 0x08)
            {
                continue;
            }

            int strLen = U16(script, offset + 2);
            if (strLen == 0 || strLen + 10 > script.Length - offset)
            {
                continue;
            }

            if (U16(script, offset + strLen + 4) != 0x0835
                || U32(script, offset + strLen + 6) != 0x7A7B6ED4u)
            {
                continue;
            }

            int textStart = offset + 4;
            int nul = Array.IndexOf(script, (byte)0, textStart, strLen);
            int textLen = nul >= 0 ? nul - textStart : strLen;
            if (textLen <= 0)
            {
                continue;
            }

            return Sjis.GetString(script, textStart, textLen);
        }

        return null;
    }

    private static string[] LoadBundledKeys()
    {
        try
        {
            using Stream? stream = typeof(MajiroRctImageDecoder).Assembly.GetManifestResourceStream(Wave3ResourceName);
            if (stream is null)
            {
                return [];
            }

            using JsonDocument doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("RCT", out JsonElement rct)
                || !rct.TryGetProperty("KnownKeys", out JsonElement knownKeys)
                || knownKeys.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var keys = new List<string>();
            foreach (JsonProperty prop in knownKeys.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? pw = prop.Value.GetString();
                    if (!string.IsNullOrEmpty(pw) && seen.Add(pw))
                    {
                        keys.Add(pw);
                    }
                }
            }

            return [.. keys];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    private async ValueTask<byte[]?> TryDecodeBaseFrameAsync(
        IBinarySource s,
        long nameOffset,
        int nameLength,
        int width,
        int height,
        OperationContext c,
        HashSet<string> visited,
        int nextDepth,
        int maxDepth)
    {
        try
        {
            string baseName = Name(Bytes(s, nameOffset, nameLength, c.Limits.MaxMetadataBytes, c.CancellationToken));
            if (string.IsNullOrWhiteSpace(baseName)
                || baseName is "." or ".."
                || Path.IsPathRooted(baseName)
                || baseName.IndexOfAny(['/', '\\', ':']) >= 0
                || baseName.Any(char.IsControl)
                || !visited.Add(baseName))
            {
                return null;
            }

            try
            {
                var result = await c.CompanionResolver!.TryOpenCompanionAsync(baseName, c).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    return null;
                }

                using var baseSource = result.Value;
                if (baseSource.Length < HeaderSize || !Magic(baseSource, MagicBytes))
                {
                    return null;
                }

                uint tag = baseSource.ReadUInt32LE(4);
                bool baseHasBase = tag is TagTc01 or TagTs01;
                bool baseEncrypted = tag is TagTs00 or TagTs01;
                if (!baseHasBase && tag is not TagTc00 and not TagTs00)
                {
                    return null;
                }

                if (baseSource.ReadUInt32LE(8) != width || baseSource.ReadUInt32LE(12) != height)
                {
                    return null;
                }

                return await DecodeRctPixelsAsync(
                    baseSource, width, height, baseHasBase, baseEncrypted, c, visited, nextDepth, maxDepth)
                    .ConfigureAwait(false);
            }
            finally
            {
                visited.Remove(baseName);
            }
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return null;
        }
    }

    private static (byte[] Palette, byte[] Indices) DecodeRc8Raw(IBinarySource s, int width, int height, OperationContext c)
    {
        Bounds(HeaderSize, PaletteBytes, s.Length);
        byte[] palette = s.ReadBytesAt(HeaderSize, PaletteBytes);
        long dataOffset = HeaderSize + PaletteBytes;
        int dataSize = Size(s.ReadUInt32LE(16), c.Limits.MaxMemoryCacheBytes);
        long packedLen = dataSize > 0 ? dataSize : s.Length - dataOffset;
        int unpackedLen = Size(checked((long)width * height), c.Limits.MaxDecodedImageBytes);
        Size(checked(packedLen + unpackedLen), c.Limits.MaxMemoryCacheBytes);
        byte[] packed = Bytes(s, dataOffset, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] indices = UnpackRc8(packed, width, height, c.CancellationToken);
        return (palette, indices);
    }

    private static byte[] UnpackRct(byte[] input, int width, int height, out int src, CancellationToken ct)
    {
        int total = checked(width * height * 3);
        byte[] output = new byte[total];
        int remaining = total;
        src = 0;
        int dst = 0;
        int eax = 0;
        int iter = 0;
        ReadOnlySpan<sbyte> shifts = RctShiftTable;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int count = checked(eax * 3 + 3);
            Require(count <= remaining, "Majiro RCT literal run exceeds image bounds.");
            Bounds(src, count, input.Length);
            input.AsSpan(src, count).CopyTo(output.AsSpan(dst, count));
            src += count;
            dst += count;
            remaining -= count;

            while (remaining > 0)
            {
                if ((++iter & 0x3FF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                Require(src < input.Length, "Truncated Majiro RCT control stream.");
                eax = input[src++];
                if ((eax & 0x80) == 0)
                {
                    if (eax == 0x7F)
                    {
                        Bounds(src, 2, input.Length);
                        eax += BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src, 2));
                        src += 2;
                    }

                    break;
                }

                int shiftIndex = (eax >> 2) & 0x1F;
                eax &= 3;
                if (eax == 3)
                {
                    Bounds(src, 2, input.Length);
                    eax += BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src, 2));
                    src += 2;
                }

                count = checked(eax * 3 + 3);
                Require(count <= remaining, "Majiro RCT match exceeds image bounds.");
                int shift = shifts[shiftIndex];
                int shiftRow = shift & 0x0F;
                shift = checked(((shift >> 4) - shiftRow * width) * 3);
                Require(shift < 0 && dst + shift >= 0, "Invalid Majiro RCT back-reference.");
                int copyFrom = dst + shift;
                for (int i = 0; i < count; i++)
                {
                    if ((i & 0x3FFF) == 0 && i > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    output[dst++] = output[copyFrom++];
                }

                remaining -= count;
            }
        }

        Require(dst == output.Length && remaining == 0, "Truncated Majiro RCT output stream.");
        return output;
    }

    private static byte[] UnpackRc8(byte[] input, int width, int height, CancellationToken ct)
    {
        int total = checked(width * height);
        byte[] output = new byte[total];
        int remaining = total;
        int src = 0;
        int dst = 0;
        int eax = 0;
        int iter = 0;
        ReadOnlySpan<sbyte> shifts = Rc8ShiftTable;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int count = checked(eax + 1);
            Require(count <= remaining, "Majiro RC8 literal run exceeds image bounds.");
            Bounds(src, count, input.Length);
            input.AsSpan(src, count).CopyTo(output.AsSpan(dst, count));
            src += count;
            dst += count;
            remaining -= count;

            while (remaining > 0)
            {
                if ((++iter & 0x3FF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                Require(src < input.Length, "Truncated Majiro RC8 control stream.");
                eax = input[src++];
                if ((eax & 0x80) == 0)
                {
                    if (eax == 0x7F)
                    {
                        Bounds(src, 2, input.Length);
                        eax += BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src, 2));
                        src += 2;
                    }

                    break;
                }

                int shiftIndex = (eax >> 3) & 0x0F;
                eax &= 7;
                if (eax == 7)
                {
                    Bounds(src, 2, input.Length);
                    eax += BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(src, 2));
                    src += 2;
                }

                count = checked(eax + 3);
                Require(count <= remaining, "Majiro RC8 match exceeds image bounds.");
                int shift = shifts[shiftIndex];
                int shiftRow = shift & 0x0F;
                shift = checked((shift >> 4) - shiftRow * width);
                Require(shift < 0 && dst + shift >= 0, "Invalid Majiro RC8 back-reference.");
                int copyFrom = dst + shift;
                for (int i = 0; i < count; i++)
                {
                    if ((i & 0x3FFF) == 0 && i > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    output[dst++] = output[copyFrom++];
                }

                remaining -= count;
            }
        }

        Require(dst == output.Length && remaining == 0, "Truncated Majiro RC8 output stream.");
        return output;
    }
}
