using System.Buffers.Binary;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Classic;

public sealed record Xp3ValidationFile(
    string Name,
    uint Checksum,
    long RawSize,
    byte[] Data,
    ulong? Hxv4Id = null);

public sealed record Xp3ValidationPlan(
    string ArchiveName,
    IReadOnlyList<Xp3ValidationFile> Files,
    Xp3Hxv4Descriptor? Hxv4 = null,
    byte[]? Hxv4Payload = null);

public static class Xp3SchemeValidator
{
    private const uint AdlerModulus = 65521;
    private const int AdlerChunkSize = 5552;
    private const int StreamChunkSize = 1024 * 1024;
    private const int PrefixProbeLength = 1024;
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Xp3Magic = [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1];
    private static readonly byte[] AsfHeaderMagic =
    [
        0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
        0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C
    ];
    private static readonly byte[] EbmlMagic = [0x1A, 0x45, 0xDF, 0xA3];
    private static readonly byte[] MpegPsMagic = [0x00, 0x00, 0x01, 0xBA];
    private static readonly byte[] MpegSeqMagic = [0x00, 0x00, 0x01, 0xB3];

    public static async ValueTask<Result<Xp3ValidationPlan>> LoadPlanAsync(
        string archiveName,
        IBinarySource source,
        ResourceLimits limits,
        CancellationToken cancellationToken = default)
    {
        var format = new Xp3ArchiveFormat();
        var result = await format.BuildValidationPlanAsync(source, limits, cancellationToken)
            .ConfigureAwait(false);
        return result.IsSuccess
            ? Result<Xp3ValidationPlan>.Ok(result.Value with { ArchiveName = archiveName })
            : Result<Xp3ValidationPlan>.Fail(result.Error!);
    }

    public static RuntimeKeyValidation ValidateScheme(
        Xp3ValidationPlan plan,
        string schemeJson,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Files.Count == 0) return RuntimeKeyValidation.Invalid;
        IXp3Transform transform;
        try
        {
            transform = Xp3CryptoScheme.Parse(schemeJson);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException
                                       or System.Text.Json.JsonException
                                       or OverflowException or ArgumentException)
        {
            return RuntimeKeyValidation.Invalid;
        }
        return transform is IXp3EntryTransform entryTransform
            ? ValidateEntryTransform(plan, entryTransform, "XP3 方案", cancellationToken)
            : ValidateTransform(plan, transform, "XP3 方案", cancellationToken);
    }

    public static RuntimeKeyValidation ValidateXor(
        Xp3ValidationPlan plan,
        string hexKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string text = hexKey.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (text.Length == 1) text = "0" + text;
        if (text.Length is 0 or > 8192 || text.Length % 2 != 0 || !text.All(Uri.IsHexDigit))
            return RuntimeKeyValidation.Invalid;
        byte[] key = Convert.FromHexString(text);
        var transform = new ByteXorTransform(key);
        if (!PassesPrefixProbe(plan, transform, cancellationToken)) return RuntimeKeyValidation.Invalid;
        return ValidateTransform(plan, transform, "XP3 XOR", cancellationToken);
    }

    public static string SerializeSeedScheme(string profile, uint seed) =>
        Xp3CryptoScheme.SerializeSeed(profile, seed);

    public static string SerializeStripeScheme(byte key) =>
        Xp3CryptoScheme.SerializeStripe(key);

    public static RuntimeKeyValidation ValidateSeed(
        Xp3ValidationPlan plan,
        string profile,
        uint seed,
        bool quickOnly = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Xp3CryptoScheme.IsSeedProfile(profile)) return RuntimeKeyValidation.Invalid;
        IXp3Transform transform = Xp3CryptoScheme.CreateSeed(profile, seed);
        if (!PassesPrefixProbe(plan, transform, cancellationToken))
            return RuntimeKeyValidation.Invalid;
        if (quickOnly)
        {
            return new RuntimeKeyValidation(
                true,
                false,
                $"{profile} 种子前缀特征匹配（尚未完成 Adler-32 校验）",
                0.55);
        }
        return ValidateTransform(plan, transform, $"{profile} 种子", cancellationToken);
    }

    public static IReadOnlyList<string> FindKeylessSchemes(
        Xp3ValidationPlan plan,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Hxv4 is not null || plan.Files.Count == 0) return [];

        uint?[] rawChecksums = new uint?[plan.Files.Count];
        bool allRawMatch = true;
        for (int i = 0; i < plan.Files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Xp3ValidationFile file = plan.Files[i];
            if (file.Data.Length == 0 || GetRawChecksum(file, i, rawChecksums) != file.Checksum)
            {
                allRawMatch = false;
                break;
            }
        }
        if (allRawMatch)
            return ["""{"profile":"nocrypt"}"""];

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var deferred = new List<(IXp3Transform Transform, string Label, string Json)>();
        byte[]? scratch = null;

        void TryAdd(string json)
        {
            if (seen.Add(json))
                found.Add(json);
        }

        void EvaluateCandidate(IXp3Transform transform, string label, string json)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (transform is IXp3HashAfterCrypt { HashAfterCrypt: true } &&
                !MatchesAllRawChecksums(plan, transform, rawChecksums, cancellationToken))
            {
                return;
            }
            if (!PassesPrefixProbe(plan, transform, cancellationToken))
            {
                deferred.Add((transform, label, json));
                return;
            }
            if (ValidateTransform(plan, transform, label, ref scratch, rawChecksums, cancellationToken)
                .IsStronglyVerified)
            {
                TryAdd(json);
            }
        }

        foreach (Xp3KnownCxScheme scheme in Xp3KnownCxSchemes.Detectable)
        {
            EvaluateCandidate(
                Xp3CryptoScheme.CreateKnownCxDec(scheme),
                $"Cxdec({scheme.Name})",
                Xp3CryptoScheme.SerializeKnownCxDec(scheme));
            if (found.Count >= 4) return found;
        }

        foreach (string profile in Xp3CryptoScheme.KeylessProfiles)
        {
            EvaluateCandidate(
                Xp3CryptoScheme.CreateKeyless(profile),
                profile,
                $$"""{"profile":"{{profile}}"}""");
            if (found.Count >= 4) return found;
        }

        foreach (Xp3ExtraScheme scheme in Xp3ExtraSchemes.Detectable)
        {
            EvaluateCandidate(
                Xp3CryptoScheme.CreateExtra(scheme),
                scheme.Name,
                Xp3CryptoScheme.SerializeExtra(scheme));
            if (found.Count >= 4) return found;
        }

        if (found.Count == 0)
        {
            foreach (var (transform, label, json) in deferred)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ValidateTransform(plan, transform, label, ref scratch, rawChecksums, cancellationToken)
                    .IsStronglyVerified)
                {
                    TryAdd(json);
                    if (found.Count >= 4) return found;
                }
            }
        }

        return found;
    }

    public static RuntimeKeyValidation FindStripeScheme(
        Xp3ValidationPlan plan,
        out byte foundKey,
        CancellationToken cancellationToken = default)
    {
        foundKey = 0;
        byte[]? scratch = null;
        for (int key = 0; key <= 255; key++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform transform = Xp3CryptoScheme.CreateStripe((byte)key);
            if (!PassesPrefixProbe(plan, transform, cancellationToken)) continue;
            var validation = ValidateTransform(plan, transform, "stripe", ref scratch, null, cancellationToken);
            if (validation.IsStronglyVerified)
            {
                foundKey = (byte)key;
                return new RuntimeKeyValidation(
                    true,
                    true,
                    $"stripe 单字节穷举通过（{validation.Evidence}）",
                    validation.Confidence);
            }
        }
        return RuntimeKeyValidation.Invalid;
    }

    public static RuntimeKeyValidation FindSingleByteXor(
        Xp3ValidationPlan plan,
        out byte foundKey,
        CancellationToken cancellationToken = default)
    {
        foundKey = 0;
        var candidates = new SortedSet<byte>();
        byte[]? scratch = null;
        Span<byte> prefixBuffer = stackalloc byte[512];
        foreach (Xp3ValidationFile file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Data.Length == 0) continue;
            int prefixLength = Math.Min(file.Data.Length, prefixBuffer.Length);
            Span<byte> prefix = prefixBuffer[..prefixLength];
            for (int key = 0; key <= 255; key++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte xorKey = (byte)key;
                for (int i = 0; i < prefixLength; i++)
                    prefix[i] = (byte)(file.Data[i] ^ xorKey);
                if (!LooksDecoded(file.Name, prefix)) continue;

                var singleByte = new ByteXorTransform([xorKey]);
                if (MatchesStreamingAdler32(singleByte, file, ref scratch, cancellationToken))
                {
                    candidates.Add(xorKey);
                }
            }
        }
        foreach (byte key in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var transform = new ByteXorTransform([key]);
            if (!PassesPrefixProbe(plan, transform, cancellationToken)) continue;
            RuntimeKeyValidation validation = ValidateTransform(
                plan,
                transform,
                $"XP3 单字节 XOR（{key:X2}）",
                ref scratch,
                null,
                cancellationToken);
            if (!validation.IsStronglyVerified) continue;
            foundKey = key;
            return new RuntimeKeyValidation(
                true,
                true,
                $"{validation.Evidence}；候选值 {key:X2}",
                validation.Confidence);
        }
        return RuntimeKeyValidation.Invalid;
    }

    private sealed class ByteXorTransform(byte[] key) : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (key.Length == 0) return;
            if (key.Length == 1)
            {
                byte single = key[0];
                for (int i = 0; i < data.Length; i++)
                    data[i] ^= single;
                return;
            }
            int keyIndex = (int)(offset % key.Length);
            for (int i = 0; i < data.Length; i++)
            {
                data[i] ^= key[keyIndex];
                keyIndex++;
                if (keyIndex == key.Length) keyIndex = 0;
            }
        }
    }

    private static RuntimeKeyValidation ValidateTransform(
        Xp3ValidationPlan plan,
        IXp3Transform transform,
        string label,
        CancellationToken cancellationToken)
    {
        byte[]? scratch = null;
        return ValidateTransform(plan, transform, label, ref scratch, null, cancellationToken);
    }

    private static RuntimeKeyValidation ValidateTransform(
        Xp3ValidationPlan plan,
        IXp3Transform transform,
        string label,
        ref byte[]? scratch,
        uint?[]? rawChecksums,
        CancellationToken cancellationToken)
    {
        bool isNoCrypt = transform is Xp3CryptoScheme.NoCryptTransform;
        bool hashAfterCrypt = transform is IXp3HashAfterCrypt { HashAfterCrypt: true };
        bool canStream = !hashAfterCrypt &&
                         transform is IXp3StreamingTransform &&
                         transform is not IXp3FileAwareTransform &&
                         transform is not IXp3EntryTransform;
        int verified = 0;
        int evaluated = 0;
        for (int fileIndex = 0; fileIndex < plan.Files.Count; fileIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Xp3ValidationFile file = plan.Files[fileIndex];
            if (file.Data.Length == 0) continue;
            if (!isNoCrypt && transform is IXp3NamedTransform named && named.IsPlaintextEntry(file.Name))
                continue;
            if (!isNoCrypt && !hashAfterCrypt &&
                string.Equals(file.Name, "startup.tjs", StringComparison.OrdinalIgnoreCase) &&
                GetRawChecksum(file, fileIndex, rawChecksums) == file.Checksum)
                continue;

            evaluated++;
            if (hashAfterCrypt && GetRawChecksum(file, fileIndex, rawChecksums) != file.Checksum)
                return RuntimeKeyValidation.Invalid;

            if (canStream)
            {
                bool matched;
                try
                {
                    matched = MatchesStreamingAdler32(
                        (IXp3StreamingTransform)transform,
                        file,
                        ref scratch,
                        cancellationToken);
                }
                catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException)
                {
                    return RuntimeKeyValidation.Invalid;
                }
                if (!matched)
                    return RuntimeKeyValidation.Invalid;
                verified++;
                continue;
            }

            byte[] buffer = EnsureBuffer(ref scratch, file.Data.Length);
            Span<byte> data = buffer.AsSpan(0, file.Data.Length);
            file.Data.AsSpan().CopyTo(data);

            try
            {
                if (transform is IXp3FileAwareTransform fileAware)
                    fileAware.ApplyFile(data, file.Checksum, file.Name);
                else
                    transform.Apply(data, file.Checksum);
            }
            catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException)
            {
                return RuntimeKeyValidation.Invalid;
            }

            if (hashAfterCrypt)
            {
                if (!LooksDecoded(file.Name, data))
                    return RuntimeKeyValidation.Invalid;
            }
            else if (Adler32(data) != file.Checksum)
            {
                return RuntimeKeyValidation.Invalid;
            }
            verified++;
        }
        if (verified == 0) return RuntimeKeyValidation.Invalid;
        bool strong = !hashAfterCrypt && verified == evaluated;
        return new RuntimeKeyValidation(
            true,
            strong,
            hashAfterCrypt
                ? $"{label} 密文 Adler-32 与解码头部均匹配（{verified}/{evaluated} 个受保护条目）"
                : $"{label} 解密后 Adler-32 校验通过（{verified}/{evaluated} 个受保护条目）",
            strong ? 0.99 : 0.85);
    }

    private static bool MatchesStreamingAdler32(
        IXp3StreamingTransform streaming,
        Xp3ValidationFile file,
        ref byte[]? scratch,
        CancellationToken cancellationToken)
    {
        int chunkCapacity = Math.Min(file.Data.Length, StreamChunkSize);
        byte[] chunkBuffer = EnsureBuffer(ref scratch, chunkCapacity);
        uint first = 1, second = 0;
        long totalLength = file.Data.Length;
        for (int offset = 0; offset < file.Data.Length; offset += StreamChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(StreamChunkSize, file.Data.Length - offset);
            Span<byte> span = chunkBuffer.AsSpan(0, count);
            file.Data.AsSpan(offset, count).CopyTo(span);
            streaming.ApplyRange(span, offset, totalLength, file.Checksum);
            UpdateAdler32(span, ref first, ref second);
        }
        return ((second << 16) | first) == file.Checksum;
    }

    private static bool MatchesAllRawChecksums(
        Xp3ValidationPlan plan,
        IXp3Transform transform,
        uint?[] rawChecksums,
        CancellationToken cancellationToken)
    {
        bool isNoCrypt = transform is Xp3CryptoScheme.NoCryptTransform;
        int evaluated = 0;
        for (int i = 0; i < plan.Files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Xp3ValidationFile file = plan.Files[i];
            if (file.Data.Length == 0) continue;
            if (!isNoCrypt && transform is IXp3NamedTransform named && named.IsPlaintextEntry(file.Name))
                continue;
            evaluated++;
            if (GetRawChecksum(file, i, rawChecksums) != file.Checksum)
                return false;
        }
        return evaluated > 0;
    }

    private static uint GetRawChecksum(Xp3ValidationFile file, int index, uint?[]? rawChecksums)
    {
        if (rawChecksums is null)
            return Adler32(file.Data);
        ref uint? cached = ref rawChecksums[index];
        if (!cached.HasValue)
            cached = Adler32(file.Data);
        return cached.Value;
    }

    private static byte[] EnsureBuffer(ref byte[]? buffer, int length)
    {
        if (buffer is null || buffer.Length < length)
            buffer = new byte[length];
        return buffer;
    }

    private static RuntimeKeyValidation ValidateEntryTransform(
        Xp3ValidationPlan plan,
        IXp3EntryTransform transform,
        string label,
        CancellationToken cancellationToken)
    {
        if (plan.Hxv4 is null || plan.Hxv4Payload is not { Length: > 0 })
            return RuntimeKeyValidation.Invalid;
        int verified = 0;
        foreach (Xp3ValidationFile file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Hxv4Id is not ulong id) return RuntimeKeyValidation.Invalid;
            byte[] data = (byte[])file.Data.Clone();
            try
            {
                transform.ApplyEntry(
                    data,
                    new Xp3EntryTransformContext(
                        file.Checksum,
                        id,
                        plan.Hxv4,
                        plan.Hxv4Payload));
            }
            catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException
                                           or ArgumentException or ArgumentOutOfRangeException)
            {
                return RuntimeKeyValidation.Invalid;
            }
            if (Adler32(data) != file.Checksum)
                return RuntimeKeyValidation.Invalid;
            verified++;
        }
        if (verified == 0) return RuntimeKeyValidation.Invalid;
        return new RuntimeKeyValidation(
            true,
            verified == plan.Files.Count,
            $"{label} 解密后 Adler-32 校验通过（{verified}/{plan.Files.Count} 个受保护条目）",
            verified == plan.Files.Count ? 0.99 : 0.93);
    }

    private static bool PassesPrefixProbe(
        Xp3ValidationPlan plan,
        IXp3Transform transform,
        CancellationToken cancellationToken)
    {
        bool isNoCrypt = transform is Xp3CryptoScheme.NoCryptTransform;
        Span<byte> prefixBuffer = stackalloc byte[PrefixProbeLength];
        foreach (Xp3ValidationFile file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Data.Length == 0) continue;
            if (!isNoCrypt && transform is IXp3NamedTransform named && named.IsPlaintextEntry(file.Name))
                continue;

            int length = Math.Min(file.Data.Length, prefixBuffer.Length);
            Span<byte> prefix = prefixBuffer[..length];
            file.Data.AsSpan(0, length).CopyTo(prefix);
            try
            {
                if (transform is IXp3StreamingTransform streaming &&
                    transform is not IXp3FileAwareTransform &&
                    transform is not IXp3EntryTransform)
                {
                    streaming.ApplyRange(prefix, 0, file.Data.Length, file.Checksum);
                }
                else if (transform is IXp3FileAwareTransform fileAware)
                {
                    fileAware.ApplyFile(prefix, file.Checksum, file.Name);
                }
                else
                {
                    transform.Apply(prefix, file.Checksum);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException)
            {
                continue;
            }
            if (LooksDecoded(file.Name, prefix))
                return true;
        }
        return false;
    }

    private static bool LooksDecoded(string name, ReadOnlySpan<byte> data)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (data.StartsWith(PngMagic)) return true;
        if (data.StartsWith("OggS"u8)) return true;
        if (data.StartsWith("RIFF"u8) && data.Length >= 12)
        {
            ReadOnlySpan<byte> formType = data.Slice(8, 4);
            if (formType.SequenceEqual("WAVE"u8) ||
                formType.SequenceEqual("AVI "u8) ||
                formType.SequenceEqual("WEBP"u8))
                return true;
        }
        if (data.StartsWith(JpegMagic)) return true;
        if (data.StartsWith("BM"u8) && data.Length >= 14) return true;
        if (data.StartsWith("8BPS"u8)) return true;
        if (data.StartsWith("TLG0"u8) || data.StartsWith("TLG5"u8) || data.StartsWith("TLG6"u8))
            return true;
        if (data.StartsWith("PK\x03\x04"u8)) return true;
        if (data.StartsWith(Xp3Magic)) return true;
        if (data.StartsWith(AsfHeaderMagic)) return true;
        if (IsIsoBmffHeader(data)) return true;
        if (data.StartsWith(EbmlMagic)) return true;
        if (data.StartsWith(MpegPsMagic) || data.StartsWith(MpegSeqMagic)) return true;
        if (data.StartsWith("FLV\x01"u8)) return true;
        if (data.Length >= 4 &&
            ((data.StartsWith("BIK"u8) && data[3] is >= (byte)'a' and <= (byte)'z') ||
             data.StartsWith("KB2"u8)))
            return true;
        if (data.Length >= 32 && data.StartsWith("CRID"u8)) return true;
        if (data.StartsWith("Entis\x1A\x00\x00"u8)) return true;
        if (data.StartsWith(".RMF"u8)) return true;
        if (data.StartsWith("fLaC"u8)) return true;
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return true;
        if (data.StartsWith("PSB\0"u8)) return true;
        if (data.StartsWith("TJS2100\0"u8)) return true;
        if (data.Length >= 8 &&
            (data.StartsWith("FWS"u8) || data.StartsWith("CWS"u8) || data.StartsWith("ZWS"u8)))
            return true;

        int sample = Math.Min(data.Length, 512);
        if (sample >= 32)
        {
            int printable = 0;
            int control = 0;
            foreach (byte value in data[..sample])
            {
                if (value is >= 0x20 and <= 0x7E or 0x09 or 0x0A or 0x0D or >= 0x80)
                    printable++;
                else
                    control++;
            }
            if (extension is ".tjs" or ".ks" or ".txt" or ".csv" or ".json" or ".xml" or ".ini" &&
                control * 100 <= sample * 2 &&
                printable * 100 >= sample * 96)
                return true;

            int utf16Units = sample / 2;
            int plausible = 0;
            for (int i = 0; i + 1 < sample; i += 2)
            {
                ushort unit = (ushort)(data[i] | (data[i + 1] << 8));
                if (unit is >= 0x20 and <= 0x7E or 0x09 or 0x0A or 0x0D ||
                    unit is >= 0x3000 and <= 0x30FF ||
                    unit is >= 0x4E00 and <= 0x9FFF ||
                    unit is >= 0xFF01 and <= 0xFF5E)
                    plausible++;
            }
            if (extension is ".tjs" or ".ks" or ".txt" && utf16Units > 0 &&
                plausible * 100 >= utf16Units * 90)
                return true;
        }
        return false;
    }

    private static bool IsIsoBmffHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 || !data.Slice(4, 4).SequenceEqual("ftyp"u8))
            return false;
        uint boxSize = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (boxSize != 0 && boxSize is < 16 or > 4096)
            return false;
        return IsAsciiBrand(data.Slice(8, 4));
    }

    private static bool IsAsciiBrand(ReadOnlySpan<byte> brand)
    {
        if (brand.Length != 4 || brand[0] == (byte)' ')
            return false;
        foreach (byte b in brand)
        {
            bool valid = b is >= (byte)'0' and <= (byte)'9'
                or >= (byte)'A' and <= (byte)'Z'
                or >= (byte)'a' and <= (byte)'z'
                or (byte)' ' or (byte)'-' or (byte)'_' or (byte)'.';
            if (!valid) return false;
        }
        return true;
    }

    private static void UpdateAdler32(ReadOnlySpan<byte> data, ref uint first, ref uint second)
    {
        int index = 0;
        while (index < data.Length)
        {
            int count = Math.Min(AdlerChunkSize, data.Length - index);
            ReadOnlySpan<byte> block = data.Slice(index, count);
            for (int i = 0; i < block.Length; i++)
            {
                first += block[i];
                second += first;
            }
            first %= AdlerModulus;
            second %= AdlerModulus;
            index += count;
        }
    }

    internal static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint first = 1, second = 0;
        UpdateAdler32(data, ref first, ref second);
        return (second << 16) | first;
    }
}
