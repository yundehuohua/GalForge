using System.Buffers;
using GalForge.Core.Catalog;

namespace GalForge.Engines.Classic;

/// <summary>
/// Validates caller-supplied Siglus Scene.pck keys against a real LZSS-compressed scene chunk.
/// </summary>
public static class SiglusSceneKeyValidator
{
    private const int KeyLength = 16;
    private const int MaxSampleBytes = 512 * 1024;
    private const int MinOrgSize = 32;
    private const int MaxDecompressedBytes = 64 * 1024 * 1024;

    public sealed record Sample(byte[] Data, long EntryLength);

    public static Result<Sample> TryReadSample(IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 92) return Result<Sample>.Fail(DiagnosticCode.MalformedData, "PCK is too short.");

            byte[] header = source.ReadBytesAt(0, 92);
            long headerSize = U32(header, 0);
            long nameCount = U32(header, 56);
            long dataCount = U32(header, 72);
            long count = dataCount > 0 ? dataCount : nameCount;
            long namesIndex = U32(header, 52);
            long names = U32(header, 60);
            long dataIndex = U32(header, 68);
            long data = U32(header, 76);

            if (headerSize is not (84 or 88 or 92) || count <= 0 || count > limits.MaxEntryCount)
            {
                return Result<Sample>.Fail(DiagnosticCode.MalformedData, "Unsupported PCK header.");
            }

            if (namesIndex + 8L * nameCount > names || names > dataIndex || dataIndex + 8L * count > data ||
                data > source.Length)
            {
                return Result<Sample>.Fail(DiagnosticCode.MalformedData, "PCK tables are out of bounds.");
            }

            long bestOffset = -1;
            long bestLength = 0;
            int inspected = (int)Math.Min(count, 64);
            for (int i = 0; i < inspected; i++)
            {
                long entryOffset = data + source.ReadUInt32LE(dataIndex + 8L * i);
                long entryLength = source.ReadUInt32LE(dataIndex + 8L * i + 4);
                if (entryLength < 8 || entryOffset < 0 || entryOffset + entryLength > source.Length) continue;
                if (bestOffset < 0 || entryLength < bestLength)
                {
                    bestLength = entryLength;
                    bestOffset = entryOffset;
                }
            }

            if (bestOffset < 0) return Result<Sample>.Fail(DiagnosticCode.MalformedData, "No usable PCK entry found.");

            int sampleLength = (int)Math.Min(bestLength, MaxSampleBytes);
            byte[] sample = source.ReadBytesAt(bestOffset, sampleLength);
            return Result<Sample>.Ok(new Sample(sample, bestLength));
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException)
        {
            return Result<Sample>.Fail(DiagnosticCode.MalformedData, ex.Message);
        }
    }

    public static RuntimeKeyValidation Validate(Sample sample, ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength || sample.Data.Length < 8) return RuntimeKeyValidation.Invalid;

        if (SiglusCrypto.TryDecodeEntry(sample.Data, key, out byte[] decoded))
        {
            if (SiglusCrypto.LooksLikeScenePayload(decoded))
            {
                return new RuntimeKeyValidation(true, true,
                    $"Siglus 双层 XOR + LZSS 解压与场景头校验通过（{decoded.Length:N0} 字节）", 0.99);
            }
        }

        if (sample.Data.Length > 0 && sample.EntryLength > sample.Data.Length)
        {
            // Header-only proxy: decrypt the first 8 bytes and check the LZSS header.
            Span<byte> header = stackalloc byte[8];
            for (int i = 0; i < 8; i++) header[i] = (byte)(sample.Data[i] ^ key[i]);
            SiglusCrypto.XorCycle(header, SiglusCrypto.EasyTable[..8]);
            if (SiglusCrypto.LooksLikeLzss(header, (int)sample.EntryLength))
            {
                return new RuntimeKeyValidation(true, false,
                    "Siglus LZSS 头匹配（样本不足，未能验证完整解压结构）", 0.75);
            }
        }

        return RuntimeKeyValidation.Invalid;
    }

    public static RuntimeKeyValidation ValidateHex(Sample sample, string hexKey)
    {
        if (!TryParseKeyHex(hexKey, out byte[] key)) return RuntimeKeyValidation.Invalid;
        return Validate(sample, key);
    }

    public static bool TryParseKeyHex(string? hexKey, out byte[] key)
    {
        key = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(hexKey)) return false;
        string cleaned = hexKey.Trim();
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[2..];
        if (cleaned.Length != 32) return false;
        try
        {
            key = Convert.FromHexString(cleaned);
            return key.Length == KeyLength;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryReadLzssHeader(ReadOnlySpan<byte> encrypted, ReadOnlySpan<byte> key,
        out uint arcSize, out uint orgSize)
    {
        Span<byte> header = stackalloc byte[8];
        for (int i = 0; i < 8; i++) header[i] = (byte)(encrypted[i] ^ key[i]);
        arcSize = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        orgSize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        return true;
    }

    private static bool TryWalkLzss(ReadOnlySpan<byte> src, int orgSize)
    {
        int pos = 8;
        int outLength = 0;
        while (outLength < orgSize)
        {
            if (pos >= src.Length) return false;
            byte flags = src[pos++];
            for (int bit = 0; bit < 8 && outLength < orgSize; bit++)
            {
                if ((flags & 1) != 0)
                {
                    if (pos >= src.Length) return false;
                    pos++;
                    outLength++;
                }
                else
                {
                    if (pos + 2 > src.Length) return false;
                    ushort token = (ushort)(src[pos] | (src[pos + 1] << 8));
                    pos += 2;
                    int offset = token >> 4;
                    int length = (token & 0x0F) + 2;
                    if (offset == 0 || offset > outLength) return false;
                    outLength = Math.Min(orgSize, outLength + length);
                }
                flags >>= 1;
            }
        }
        return outLength == orgSize;
    }

    private static bool TryPlaintextHeuristic(ReadOnlySpan<byte> encrypted, ReadOnlySpan<byte> key)
    {
        int length = Math.Min(encrypted.Length, 256);
        if (length < 32) return false;
        Span<byte> decrypted = stackalloc byte[length];
        for (int i = 0; i < length; i++) decrypted[i] = (byte)(encrypted[i] ^ key[i % KeyLength]);

        if (decrypted.StartsWith("pack_scn"u8)) return true;

        int ascii = 0;
        foreach (byte b in decrypted)
        {
            if (b is >= 0x20 and <= 0x7E or 0x09 or 0x0A or 0x0D) ascii++;
        }
        if (ascii >= length * 0.9) return true;

        int units = length / 2;
        int textUnits = 0;
        int zeroHigh = 0;
        int nonAsciiText = 0;
        for (int i = 0; i + 1 < length; i += 2)
        {
            ushort u = (ushort)(decrypted[i] | (decrypted[i + 1] << 8));
            if (decrypted[i + 1] == 0) zeroHigh++;
            bool asciiUnit = u is >= 0x20 and <= 0x7E or 0x09 or 0x0A or 0x0D;
            bool jpUnit = u is (>= 0x3000 and <= 0x30FF) or (>= 0x4E00 and <= 0x9FFF)
                or (>= 0xFF01 and <= 0xFF5E);
            if (asciiUnit || jpUnit)
            {
                textUnits++;
                if (!asciiUnit) nonAsciiText++;
            }
        }

        return units >= 16 && textUnits >= units * 0.85 && (zeroHigh >= units / 2 || nonAsciiText >= units / 3);
    }
}

/// <summary>
/// Fast CatSystem2 v_code2 check: decrypts the first TOC entries and verifies file offsets/lengths.
/// </summary>
public static class CatSystem2KeyValidator
{
    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "bmp", "png", "jpg", "jpeg", "gif", "tif", "tiff", "webp",
        "ogg", "wav", "mp3", "m4a", "flac", "avi", "mpg", "mp4", "wmv", "webm",
        "txt", "csv", "ini", "dat", "bin", "ks", "asd", "ttf", "otf", "ttc", "fnt",
        "scr", "lua", "json", "xml", "html", "htm", "css", "js", "zip", "arc", "int",
        "mes", "ss", "exe", "dll", "anm", "cg", "bg", "fg"
    };

    private static readonly string[] KnownNameTokens =
    [
        "chara", "face", "voice", "bgm", "title", "logo", "opening", "ending",
        "config", "system", "script", "movie"
    ];

    public static RuntimeKeyValidation Validate(IBinarySource source, string? vCode2, ResourceLimits limits)
    {
        if (string.IsNullOrWhiteSpace(vCode2) || vCode2.Length > 256) return RuntimeKeyValidation.Invalid;

        try
        {
            if (source.Length < 8) return RuntimeKeyValidation.Invalid;
            Span<byte> header = stackalloc byte[8];
            source.ReadExactlyAt(0, header);
            if (!header[..4].SequenceEqual("KIF\0"u8)) return RuntimeKeyValidation.Invalid;

            long count = U32(header, 4);
            if (count <= 1 || count > limits.MaxEntryCount) return RuntimeKeyValidation.Invalid;
            long tocLength = count * 72L;
            if (tocLength > limits.MaxIndexBytes || tocLength > Array.MaxLength || 8 + tocLength > source.Length)
            {
                return RuntimeKeyValidation.Invalid;
            }

            byte[] toc = source.ReadBytesAt(8, (int)tocLength);
            int marker = -1;
            for (int i = 0; i < count; i++)
            {
                if (toc.AsSpan(i * 72, 12).SequenceEqual("__key__.dat\0"u8))
                {
                    marker = i;
                    break;
                }
            }
            if (marker < 0) return RuntimeKeyValidation.Invalid;

            uint seed = uint.MaxValue;
            foreach (char ch in vCode2)
            {
                seed ^= (uint)ch << 24;
                for (int j = 0; j < 8; j++) seed = (seed << 1) ^ ((seed >> 31) * 0x04c11db7u);
                seed = ~seed;
            }

            // Fast prefilter: filename obfuscation depends only on v_code2, so wrong
            // passphrases can be rejected without constructing Blowfish.
            int preChecked = 0;
            int preRecognized = 0;
            int preDotted = 0;
            int preLimit = (int)Math.Min(count, 5);
            for (int i = 0; i < preLimit; i++)
            {
                if (i == marker) continue;
                if (!TryDecodeName(toc.AsSpan(i * 72, 64), i, seed, out _, out bool recognized, out bool dotted))
                {
                    return RuntimeKeyValidation.Invalid;
                }
                preChecked++;
                if (dotted) preDotted++;
                if (recognized) preRecognized++;
            }
            if (preChecked >= 2 && preRecognized == 0 && preDotted > 0)
            {
                return RuntimeKeyValidation.Invalid;
            }

            var cipher = new KifBlowfish(FirstRandom(U32(toc, marker * 72 + 68)));
            int verified = 0;
            int recognizedNames = 0;
            int dottedNames = 0;
            int limit = (int)Math.Min(count, 64);
            for (int i = 0; i < limit; i++)
            {
                if (i == marker) continue;
                int p = i * 72;
                BinaryPrimitives.WriteUInt32LittleEndian(
                    toc.AsSpan(p + 64), unchecked(U32(toc, p + 64) + (uint)i));
                cipher.Decrypt(toc.AsSpan(p + 64, 8));
                ulong pos = U32(toc, p + 64);
                ulong length = U32(toc, p + 68);
                if (pos < (ulong)(8 + tocLength) || pos + length < pos ||
                    pos + length > (ulong)source.Length)
                {
                    return RuntimeKeyValidation.Invalid;
                }
                verified++;

                if (!TryDecodeName(toc.AsSpan(p, 64), i, seed, out _, out bool recognized, out bool dotted))
                {
                    return RuntimeKeyValidation.Invalid;
                }
                if (dotted) dottedNames++;
                if (recognized) recognizedNames++;
            }

            if (verified == 0) return RuntimeKeyValidation.Invalid;
            bool mostlyRecognized = recognizedNames > 0 &&
                (verified <= 2 ? recognizedNames == verified : recognizedNames * 5 >= verified * 4);
            if (mostlyRecognized)
            {
                return new RuntimeKeyValidation(true, true,
                    $"CatSystem2 KIF 表项校验通过（{verified} 项偏移有效，{recognizedNames} 项文件名特征匹配）", 0.99);
            }

            // Without any dotted/recognized filenames there is no name signal to reject
            // a wrong passphrase, so report a weaker structural match.
            if (dottedNames == 0)
            {
                return new RuntimeKeyValidation(true, false,
                    $"CatSystem2 KIF 表项偏移校验通过（{verified} 项，未识别文件名特征）", 0.78);
            }

            return RuntimeKeyValidation.Invalid;
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException)
        {
            return RuntimeKeyValidation.Invalid;
        }
    }

    private static bool TryDecodeName(ReadOnlySpan<byte> raw, int index, uint seed,
        out string name, out bool recognized, out bool dotted)
    {
        name = string.Empty;
        recognized = false;
        dotted = false;
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        uint r = FirstRandom(unchecked(seed + (uint)index));
        int shift = (byte)(r + (r >> 8) + (r >> 16) + (r >> 24));
        Span<byte> buffer = stackalloc byte[64];
        raw[..64].CopyTo(buffer);
        for (int j = 0; j < buffer.Length; j++)
        {
            int k = letters.IndexOf((char)buffer[j]);
            if (k >= 0) buffer[j] = (byte)letters[51 - (shift + j + k) % 52];
            byte b = buffer[j];
            if (b != 0 && (b < 0x20 || b == 0x7F)) return false;
        }

        int nameEnd = buffer.IndexOf((byte)0);
        if (nameEnd < 0) nameEnd = buffer.Length;
        try
        {
            string decoded = Sjis.GetString(buffer[..nameEnd]);
            name = decoded;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        string decodeResult = name;
        int dot = decodeResult.LastIndexOf('.');
        if (dot > 0 && dot < decodeResult.Length - 1 && decodeResult.Length - dot - 1 <= 6)
        {
            dotted = true;
            recognized = KnownExtensions.Contains(decodeResult[(dot + 1)..]);
        }
        else
        {
            recognized = KnownNameTokens.Any(t => decodeResult.Contains(t, StringComparison.OrdinalIgnoreCase));
        }
        return true;
    }

    private static uint FirstRandom(uint seed)
    {
        uint Word()
        {
            uint hi = seed & 0xffff0000;
            seed = seed * 69069 + 1;
            uint value = hi | (seed >> 16);
            seed = seed * 69069 + 1;
            return value;
        }

        uint pair = (Word() & 0x80000000) | (Word() & 0x7fffffff);
        for (int i = 2; i < 397; i++) Word();
        uint x = Word() ^ (pair >> 1) ^ ((pair & 1) * 0x9908b0df);
        x ^= x >> 11;
        x ^= (x << 7) & 0x9d2c5680;
        x ^= (x << 15) & 0xefc60000;
        return x ^ (x >> 18);
    }
}

/// <summary>
/// Validates caller-supplied Entis NOA passwords against the first encrypted archive entry.
/// </summary>
public static class EntisNoaKeyValidator
{
    public static RuntimeKeyValidation Validate(IBinarySource source, string password, OperationContext context) =>
        EntisNoaArchiveFormat.ValidatePassword(source, password, context)
            ? new RuntimeKeyValidation(true, true,
                "Entis NOA 加密条目解密校验通过（CRC-32 / Entis 文件头）", 0.99)
            : RuntimeKeyValidation.Invalid;
}
