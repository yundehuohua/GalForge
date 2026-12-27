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
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Xp3Magic = [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1];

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
        if (plan.Files.All(file => file.Data.Length > 0 && Adler32(file.Data) == file.Checksum))
            return ["""{"profile":"nocrypt"}"""];

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void TryAdd(string json)
        {
            if (seen.Add(json))
                found.Add(json);
        }

        foreach (Xp3KnownCxScheme scheme in Xp3KnownCxSchemes.Detectable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform transform = Xp3CryptoScheme.CreateKnownCxDec(scheme);
            if (ValidateTransform(plan, transform, $"Cxdec({scheme.Name})", cancellationToken).IsStronglyVerified)
            {
                TryAdd(Xp3CryptoScheme.SerializeKnownCxDec(scheme));
                if (found.Count >= 4) return found;
            }
        }

        foreach (string profile in Xp3CryptoScheme.KeylessProfiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform transform = Xp3CryptoScheme.CreateKeyless(profile);
            if (ValidateTransform(plan, transform, profile, cancellationToken).IsStronglyVerified)
            {
                TryAdd($$"""{"profile":"{{profile}}"}""");
                if (found.Count >= 4) return found;
            }
        }

        foreach (Xp3ExtraScheme scheme in Xp3ExtraSchemes.Detectable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform transform = Xp3CryptoScheme.CreateExtra(scheme);
            if (ValidateTransform(plan, transform, scheme.Name, cancellationToken).IsStronglyVerified)
            {
                TryAdd(Xp3CryptoScheme.SerializeExtra(scheme));
                if (found.Count >= 4) return found;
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
        for (int key = 0; key <= 255; key++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform transform = Xp3CryptoScheme.CreateStripe((byte)key);
            if (!PassesPrefixProbe(plan, transform, cancellationToken)) continue;
            var validation = ValidateTransform(plan, transform, "stripe", cancellationToken);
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
        foreach (Xp3ValidationFile file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int prefixLength = Math.Min(file.Data.Length, 512);
            for (int key = 0; key <= 255; key++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] prefix = file.Data.AsSpan(0, prefixLength).ToArray();
                for (int i = 0; i < prefix.Length; i++) prefix[i] ^= (byte)key;
                if (!LooksDecoded(file.Name, prefix)) continue;

                byte[] plain = (byte[])file.Data.Clone();
                for (int i = 0; i < plain.Length; i++) plain[i] ^= (byte)key;
                if (Adler32(plain) == file.Checksum)
                {
                    candidates.Add((byte)key);
                }
            }
        }
        foreach (byte key in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var transform = new ByteXorTransform([key]);
            if (!PassesPrefixProbe(plan, transform, cancellationToken)) continue;
            RuntimeKeyValidation validation = ValidateTransform(plan, transform, $"XP3 单字节 XOR（{key:X2}）", cancellationToken);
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

    private sealed class ByteXorTransform(byte[] key) : IXp3Transform
    {
        public void Apply(Span<byte> file, uint checksum)
        {
            for (int i = 0; i < file.Length; i++)
                file[i] ^= key[i % key.Length];
        }
    }

    private static RuntimeKeyValidation ValidateTransform(
        Xp3ValidationPlan plan,
        IXp3Transform transform,
        string label,
        CancellationToken cancellationToken)
    {
        bool isNoCrypt = transform is Xp3CryptoScheme.NoCryptTransform;
        bool hashAfterCrypt = transform is IXp3HashAfterCrypt { HashAfterCrypt: true };
        int verified = 0;
        int evaluated = 0;
        foreach (Xp3ValidationFile file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Data.Length == 0) continue;
            if (!isNoCrypt && transform is IXp3NamedTransform named && named.IsPlaintextEntry(file.Name))
                continue;
            if (!isNoCrypt && !hashAfterCrypt &&
                string.Equals(file.Name, "startup.tjs", StringComparison.OrdinalIgnoreCase) &&
                Adler32(file.Data) == file.Checksum)
                continue;

            evaluated++;
            byte[] data = (byte[])file.Data.Clone();
            if (hashAfterCrypt && Adler32(data) != file.Checksum)
                return RuntimeKeyValidation.Invalid;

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
        foreach (Xp3ValidationFile file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int length = Math.Min(file.Data.Length, 1024);
            byte[] prefix = file.Data.AsSpan(0, length).ToArray();
            try
            {
                transform.Apply(prefix, file.Checksum);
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
        if (data.StartsWith("RIFF"u8) && data.Length >= 12 && data.Slice(8, 4).SequenceEqual("WAVE"u8))
            return true;
        if (data.StartsWith(JpegMagic)) return true;
        if (data.StartsWith("BM"u8) && data.Length >= 14) return true;
        if (data.StartsWith("8BPS"u8)) return true;
        if (data.StartsWith("TLG0"u8) || data.StartsWith("TLG5"u8) || data.StartsWith("TLG6"u8))
            return true;
        if (data.StartsWith("PK\x03\x04"u8)) return true;
        if (data.StartsWith(Xp3Magic)) return true;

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

    internal static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint first = 1, second = 0;
        foreach (byte value in data)
        {
            first = (first + value) % AdlerModulus;
            second = (second + first) % AdlerModulus;
        }
        return (second << 16) | first;
    }
}
