using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace GalForge.Engines.Classic;

internal interface IXp3NamedTransform
{
    bool IsPlaintextEntry(string name);
}

internal interface IXp3FileAwareTransform
{
    void ApplyFile(Span<byte> file, uint checksum, string name);
}

internal interface IXp3HashAfterCrypt
{
    bool HashAfterCrypt { get; }
}

internal interface IXp3EncryptTransform
{
    void ApplyEncrypt(Span<byte> file, uint checksum);
}

internal static class Xp3CryptoScheme
{
    private const int CxControlWordCount = 0x400;
    private const uint CxImmediateFlag = 0x100;
    private const uint DefaultRiddleKey1 = 0xAAAAAAAAu;
    private const uint DefaultRiddleKey2 = 0x55555555u;

    public static readonly IReadOnlyList<string> KeylessProfiles =
    [
        "yuzu",
        "yuzu-riddle",
        "haikuo",
        "highrunning",
        "festival",
        "hybrid",
        "pinpoint",
        "exa",
        "kiss",
        "puca",
        "rhapsody",
        "hash",
        "flyingshine",
        "poringsoft",
        "dieselmine",
        "applique",
        "natsupochi",
        "nephrite",
        "sourire",
        "alteredpink",
        "damegane",
        "hibiki",
        "okiba",
        "seiten",
        "honeycomb",
        "kano2",
        "miburo",
        "syangrilasmart"
    ];

    public static readonly IReadOnlyList<string> SeedProfiles = ["akabei", "mado"];

    public static bool IsSeedProfile(string profile) =>
        SeedProfiles.Contains(profile, StringComparer.OrdinalIgnoreCase);

    public static string SerializeSeed(string profile, uint seed) =>
        $"{{" +
        $"\"profile\":\"{profile.ToLowerInvariant()}\"," +
        $"\"seed\":\"0x{seed:X8}\"" +
        $"}}";

    public static string SerializeStripe(byte key) =>
        $"{{" + $"\"profile\":\"stripe\",\"key\":\"0x{key:X2}\"" + $"}}";

    public static string SerializeExtra(Xp3ExtraScheme scheme) =>
        scheme.Algo switch
        {
            "akabei" or "mado" => SerializeSeed(scheme.Algo, scheme.Seed),
            "stripe" => SerializeStripe(scheme.Key),
            "xor" => $$"""{"profile":"xor","key":"0x{{scheme.Key:X2}}"}""",
            "smx" => JsonSerializer.Serialize(new
            {
                profile = "smx",
                mask = scheme.Mask,
                keySeq = scheme.KeySeq ?? []
            }),
            "smile" => JsonSerializer.Serialize(new
            {
                profile = "smile",
                keyXor = scheme.KeyXor,
                firstXor = scheme.FirstXor,
                zeroXor = scheme.ZeroXor
            }),
            "puca" when scheme.HashTable is { Length: > 0 } && scheme.KeyTable is { Length: > 0 } =>
                JsonSerializer.Serialize(new
                {
                    profile = "puca",
                    hashTable = scheme.HashTable,
                    keyTable = scheme.KeyTable
                }),
            "nekoworks" => JsonSerializer.Serialize(new
            {
                profile = "nekoworks",
                defaultKey = scheme.DefaultKey ?? []
            }),
            "ninkiseiyuu" => JsonSerializer.Serialize(new
            {
                profile = "ninkiseiyuu",
                key1 = scheme.Key1,
                key2 = scheme.Key2,
                key3 = scheme.Key3
            }),
            _ => $$"""{"profile":"{{scheme.Algo}}"}"""
        };

    public static IXp3Transform Parse(string json)
    {
        using var document = JsonDocument.Parse(
            json,
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("XP3 scheme must be a JSON object.");

        if (!root.TryGetProperty("profile", out JsonElement profileElement))
            return ParseControlBlocks(root);

        if (profileElement.ValueKind != JsonValueKind.String)
            throw new FormatException("XP3 scheme profile must be a string.");
        string profile = profileElement.GetString()!.Trim().ToLowerInvariant();
        if (profile == "cxdec")
            return ParseCxDec(root);
        if (profile == "hxv4")
            return Hxv4SchemeTransform.Parse(root);

        switch (profile)
        {
            case "nocrypt":
                EnsureOnlyProperties(root, profile, ["profile"]);
                return NoCryptTransform.Instance;
            case "fate":
                EnsureOnlyProperties(root, profile, ["profile"]);
                return FateTransform.Instance;
            case "mizukake":
                EnsureOnlyProperties(root, profile, ["profile"]);
                return MizukakeTransform.Instance;
            case "tokidoki":
                EnsureOnlyProperties(root, profile, ["profile"]);
                return TokidokiTransform.Instance;
            case "stripe":
                EnsureOnlyProperties(root, profile, ["profile", "key"]);
                return new ProfileTransform(profile, StripeKey: checked((byte)ReadUInt32(root, "key")));
            case "xor":
            {
                EnsureOnlyProperties(root, profile, ["profile", "key"]);
                string value = ReadString(root, "key");
                string hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
                if (hex.Length is 0 or > 8192 || hex.Length % 2 != 0)
                    throw new FormatException("Invalid XOR key.");
                return new XorTransform(Convert.FromHexString(hex));
            }
            case "smx":
            {
                EnsureOnlyProperties(root, profile, ["profile", "mask", "keySeq"]);
                int mask = checked((int)ReadUInt32(root, "mask"));
                byte[] keySeq = ReadByteArrayProperty(root, "keySeq");
                if (mask < 0 || keySeq.Length <= mask + 1)
                    throw new FormatException("Invalid SmxCrypt mask or keySeq.");
                return new SmxTransform(mask, keySeq);
            }
            case "smile":
            {
                EnsureOnlyProperties(root, profile, ["profile", "keyXor", "firstXor", "zeroXor"]);
                uint keyXor = ReadUInt32(root, "keyXor");
                byte firstXor = checked((byte)ReadUInt32(root, "firstXor"));
                byte zeroXor = checked((byte)ReadUInt32(root, "zeroXor"));
                return new SmileTransform(keyXor, firstXor, zeroXor);
            }
            case "puca":
            {
                EnsureOnlyProperties(root, profile, ["profile", "hashTable", "keyTable"]);
                bool hasHash = root.TryGetProperty("hashTable", out JsonElement hashEl);
                bool hasKey = root.TryGetProperty("keyTable", out JsonElement keyEl);
                if (hasHash != hasKey)
                    throw new FormatException("PuCaCrypt requires both hashTable and keyTable.");
                if (!hasHash)
                    return new ProfileTransform(profile);
                uint[] hashTable = ReadUInt32Array(hashEl, "hashTable");
                byte[] keyTable = ReadByteArray(keyEl, "keyTable");
                if (hashTable.Length != keyTable.Length)
                    throw new FormatException("PuCaCrypt hashTable and keyTable lengths must match.");
                return new PuCaTransform(hashTable, keyTable);
            }
            case "nekoworks":
            {
                EnsureOnlyProperties(root, profile, ["profile", "defaultKey"]);
                byte[] defaultKey = ReadByteArrayProperty(root, "defaultKey");
                if (defaultKey.Length < 31)
                    throw new FormatException("NekoWorksCrypt defaultKey must contain at least 31 bytes.");
                return new NekoWorksTransform(defaultKey);
            }
            case "ninkiseiyuu":
            {
                EnsureOnlyProperties(root, profile, ["profile", "key1", "key2", "key3"]);
                return new NinkiSeiyuuTransform(
                    ReadUInt64(root, "key1"),
                    ReadUInt64(root, "key2"),
                    ReadUInt64(root, "key3"));
            }
        }

        if (IsSeedProfile(profile))
        {
            EnsureOnlyProperties(root, profile, ["profile", "seed"]);
            return CreateSeed(profile, ReadUInt32(root, "seed"));
        }

        EnsureOnlyProperties(root, profile, ["profile", "key"]);
        if (!KeylessProfiles.Contains(profile, StringComparer.OrdinalIgnoreCase))
            throw new FormatException($"Unknown XP3 scheme profile '{profile}'.");
        return new ProfileTransform(profile);
    }

    public static IXp3Transform CreateSeed(string profile, uint seed)
    {
        string normalized = profile.Trim().ToLowerInvariant();
        if (!IsSeedProfile(normalized))
            throw new ArgumentOutOfRangeException(nameof(profile));
        return new ProfileTransform(normalized, Seed: seed);
    }

    public static IXp3Transform CreateKeyless(string profile)
    {
        string normalized = profile.Trim().ToLowerInvariant();
        return normalized switch
        {
            "nocrypt" => NoCryptTransform.Instance,
            "fate" => FateTransform.Instance,
            "mizukake" => MizukakeTransform.Instance,
            "tokidoki" => TokidokiTransform.Instance,
            _ => new ProfileTransform(normalized)
        };
    }

    public static IXp3Transform CreateExtra(Xp3ExtraScheme scheme) =>
        scheme.Algo switch
        {
            "nocrypt" => NoCryptTransform.Instance,
            "fate" => FateTransform.Instance,
            "mizukake" => MizukakeTransform.Instance,
            "tokidoki" => TokidokiTransform.Instance,
            "akabei" or "mado" => CreateSeed(scheme.Algo, scheme.Seed),
            "stripe" => CreateStripe(scheme.Key),
            "xor" => new XorTransform([scheme.Key]),
            "smx" => new SmxTransform(
                scheme.Mask,
                scheme.KeySeq ?? throw new InvalidDataException("SmxCrypt scheme is missing keySeq.")),
            "smile" => new SmileTransform(scheme.KeyXor, scheme.FirstXor, scheme.ZeroXor),
            "puca" when scheme.HashTable is { Length: > 0 } && scheme.KeyTable is { Length: > 0 } =>
                new PuCaTransform(scheme.HashTable, scheme.KeyTable),
            "nekoworks" => new NekoWorksTransform(
                scheme.DefaultKey ?? throw new InvalidDataException("NekoWorksCrypt scheme is missing defaultKey.")),
            "ninkiseiyuu" => new NinkiSeiyuuTransform(scheme.Key1, scheme.Key2, scheme.Key3),
            _ => new ProfileTransform(scheme.Algo)
        };

    public static IXp3Transform CreateKnownCxDec(Xp3KnownCxScheme scheme, uint[]? controlBlockOverride = null) =>
        new CxDecTransform(
            scheme.Mask,
            scheme.Offset,
            scheme.Prolog,
            scheme.Odd,
            scheme.Even,
            controlBlockOverride ?? scheme.ControlBlock
                ?? throw new InvalidDataException("Known Cxdec scheme has no control block."),
            scheme.StartupTjsNotEncrypted,
            scheme.Kind,
            scheme.RandomSeed,
            scheme.YuzKey,
            scheme.RiddleKey1,
            scheme.RiddleKey2);

    public static string SerializeKnownCxDec(Xp3KnownCxScheme scheme) =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["profile"] = "cxdec",
            ["known"] = scheme.Name
        });

    public static IXp3Transform CreateStripe(byte key) =>
        new ProfileTransform("stripe", StripeKey: key);

    private static IXp3Transform ParseControlBlocks(JsonElement root)
    {
        EnsureOnlyProperties(root, "legacy", ["mask", "offset", "blocks"]);
        uint mask = ReadUInt32(root, "mask");
        uint offset = ReadUInt32(root, "offset");
        if (!root.TryGetProperty("blocks", out JsonElement blocksElement) ||
            blocksElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("XP3 control-block scheme requires a blocks object.");

        var blocks = new Dictionary<uint, byte[]>();
        foreach (JsonProperty property in blocksElement.EnumerateObject())
        {
            if (property.Name.Length != 8 || property.Value.ValueKind != JsonValueKind.String)
                throw new FormatException("Invalid XP3 control-block entry.");
            string? hex = property.Value.GetString();
            if (hex is null || hex.Length != 16)
                throw new FormatException("Invalid XP3 control-block entry.");
            uint key = uint.Parse(property.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (!blocks.TryAdd(key, Convert.FromHexString(hex)))
                throw new FormatException("Duplicate XP3 control-block entry.");
        }
        if (blocks.Count == 0)
            throw new FormatException("XP3 control-block scheme is empty.");
        return new ControlBlockTransform(mask, offset, blocks);
    }

    private static IXp3Transform ParseCxDec(JsonElement root)
    {
        if (root.TryGetProperty("known", out JsonElement knownElement))
        {
            EnsureOnlyProperties(root, "cxdec", ["profile", "known"]);
            if (knownElement.ValueKind != JsonValueKind.String)
                throw new FormatException("Cxdec known scheme name must be a string.");
            string knownName = knownElement.GetString() ?? string.Empty;
            Xp3KnownCxScheme scheme = Xp3KnownCxSchemes.Find(knownName)
                ?? throw new FormatException($"Unknown Cxdec scheme '{knownName}'.");
            if (!scheme.HasControlBlock)
                throw new FormatException($"Cxdec scheme '{knownName}' requires its TPM control block.");
            return CreateKnownCxDec(scheme);
        }

        EnsureOnlyProperties(root, "cxdec",
            [
                "profile", "kind", "mask", "offset", "prolog", "odd", "even",
                "controlBlock", "controlBlockRaw", "startupTjsNotEncrypted",
                "randomSeed", "yuzKey", "riddleKey1", "riddleKey2"
            ]);
        uint mask = ReadUInt32(root, "mask");
        uint offset = ReadUInt32(root, "offset");
        byte[] prolog = ReadOrder(root, "prolog", 3);
        byte[] odd = ReadOrder(root, "odd", 6);
        byte[] even = ReadOrder(root, "even", 8);

        bool hasControl = root.TryGetProperty("controlBlock", out JsonElement controlElement);
        bool hasRaw = root.TryGetProperty("controlBlockRaw", out JsonElement rawElement);
        if (hasControl == hasRaw)
            throw new FormatException("Cxdec scheme requires exactly one control block representation.");

        uint[] control = ReadControlBlock(hasControl ? controlElement : rawElement);
        if (hasRaw)
        {
            for (int i = 0; i < control.Length; i++)
                control[i] = ~control[i];
        }

        Xp3CxKind kind = ReadCxKind(root);
        bool startup = root.TryGetProperty("startupTjsNotEncrypted", out JsonElement startupEl) &&
                       startupEl.GetBoolean();
        uint randomSeed = kind >= Xp3CxKind.Cabbage ? ReadUInt32(root, "randomSeed") : 0u;
        uint[]? yuzKey = null;
        if (kind >= Xp3CxKind.Nana)
        {
            if (!root.TryGetProperty("yuzKey", out JsonElement yuzKeyEl))
                throw new FormatException("Missing XP3 scheme array 'yuzKey'.");
            yuzKey = ReadUInt32Array(yuzKeyEl, "yuzKey");
            if (yuzKey.Length != 6)
                throw new FormatException("Cxdec yuzKey must contain 6 entries.");
        }
        uint riddleKey1 = root.TryGetProperty("riddleKey1", out JsonElement rk1El)
            ? ParseUInt32Element(rk1El, "riddleKey1")
            : DefaultRiddleKey1;
        uint riddleKey2 = root.TryGetProperty("riddleKey2", out JsonElement rk2El)
            ? ParseUInt32Element(rk2El, "riddleKey2")
            : DefaultRiddleKey2;

        return new CxDecTransform(
            mask,
            offset,
            prolog,
            odd,
            even,
            control,
            startup,
            kind,
            randomSeed,
            yuzKey,
            riddleKey1,
            riddleKey2);
    }

    private static Xp3CxKind ReadCxKind(JsonElement root)
    {
        if (!root.TryGetProperty("kind", out JsonElement element))
            return Xp3CxKind.Standard;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt32(out uint num) && num <= 4)
            return (Xp3CxKind)num;
        if (element.ValueKind == JsonValueKind.String)
        {
            return (element.GetString() ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "standard" or "cx" => Xp3CxKind.Standard,
                "senren" => Xp3CxKind.Senren,
                "cabbage" => Xp3CxKind.Cabbage,
                "nana" => Xp3CxKind.Nana,
                "riddle" => Xp3CxKind.Riddle,
                _ => throw new FormatException("Unknown Cxdec kind.")
            };
        }
        throw new FormatException("Invalid Cxdec kind.");
    }

    private static byte[] ReadOrder(JsonElement root, string name, int expectedLength)
    {
        if (!root.TryGetProperty(name, out JsonElement array) ||
            array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() != expectedLength)
            throw new FormatException($"Cxdec scheme requires '{name}' with {expectedLength} entries.");

        byte[] result = new byte[expectedLength];
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            int value = item.ValueKind == JsonValueKind.Number
                ? item.GetInt32()
                : int.Parse(item.GetString() ?? string.Empty, CultureInfo.InvariantCulture);
            if (value < 0 || value >= expectedLength)
                throw new FormatException($"Invalid Cxdec order entry '{name}'.");
            result[index++] = (byte)value;
        }
        return result;
    }

    private static uint[] ReadControlBlock(JsonElement element)
    {
        byte[] bytes;
        if (element.ValueKind == JsonValueKind.Array)
        {
            if (element.GetArrayLength() != CxControlWordCount)
                throw new FormatException($"Cxdec control block must contain {CxControlWordCount} words.");
            uint[] words = new uint[CxControlWordCount];
            int index = 0;
            foreach (JsonElement item in element.EnumerateArray())
                words[index++] = ParseUInt32Element(item, "controlBlock");
            return words;
        }

        if (element.ValueKind != JsonValueKind.String)
            throw new FormatException("Cxdec control block must be an array, hex string, or base64 string.");
        string text = element.GetString()!.Trim();
        if (text.Length == CxControlWordCount * 8 && text.All(Uri.IsHexDigit))
        {
            bytes = Convert.FromHexString(text);
        }
        else
        {
            try
            {
                bytes = Convert.FromBase64String(text);
            }
            catch (FormatException)
            {
                throw new FormatException("Invalid Cxdec control block encoding.");
            }
        }

        if (bytes.Length != CxControlWordCount * 4)
            throw new FormatException($"Cxdec control block must contain {CxControlWordCount} words.");
        uint[] result = new uint[CxControlWordCount];
        for (int i = 0; i < result.Length; i++)
            result[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));
        return result;
    }

    private static byte[] ReadByteArrayProperty(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement element))
            throw new FormatException($"Missing XP3 scheme array '{name}'.");
        return ReadByteArray(element, name);
    }

    private static byte[] ReadByteArray(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw new FormatException($"Property '{name}' must be an array.");
        int length = element.GetArrayLength();
        if (length > 4096)
            throw new FormatException($"Array '{name}' exceeds maximum length.");
        byte[] result = new byte[length];
        int index = 0;
        foreach (JsonElement item in element.EnumerateArray())
            result[index++] = checked((byte)ParseUInt32Element(item, name));
        return result;
    }

    private static uint[] ReadUInt32Array(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw new FormatException($"Property '{name}' must be an array.");
        int length = element.GetArrayLength();
        if (length > 4096)
            throw new FormatException($"Array '{name}' exceeds maximum length.");
        uint[] result = new uint[length];
        int index = 0;
        foreach (JsonElement item in element.EnumerateArray())
            result[index++] = ParseUInt32Element(item, name);
        return result;
    }

    private static void EnsureOnlyProperties(JsonElement root, string scheme, string[] allowed)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!allowedSet.Contains(property.Name))
                throw new FormatException($"Unknown property '{property.Name}' for XP3 scheme '{scheme}'.");
        }
    }

    private static uint ReadUInt32(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement element))
            throw new FormatException($"Missing XP3 scheme property '{name}'.");
        return ParseUInt32Element(element, name);
    }

    private static uint ParseUInt32Element(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt32(out uint number))
            return number;
        if (element.ValueKind == JsonValueKind.String)
            return ReadUInt32Text(element.GetString() ?? string.Empty);
        throw new FormatException($"Invalid integer property '{name}'.");
    }

    private static ulong ReadUInt64(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement element))
            throw new FormatException($"Missing XP3 scheme property '{name}'.");
        if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt64(out ulong number))
            return number;
        if (element.ValueKind == JsonValueKind.String)
        {
            string text = (element.GetString() ?? string.Empty).Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return ulong.Parse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return ulong.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        }
        throw new FormatException($"Invalid uint64 property '{name}'.");
    }

    private static uint ReadUInt32Text(string text)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.Parse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return uint.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static string ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.String)
            throw new FormatException($"Missing XP3 scheme string '{name}'.");
        return element.GetString() ?? string.Empty;
    }

    private static byte RotByteR(byte value, int shift)
    {
        int s = shift & 7;
        return s == 0 ? value : (byte)((value >> s) | (value << (8 - s)));
    }

    private static byte RotByteL(byte value, int shift)
    {
        int s = shift & 7;
        return s == 0 ? value : (byte)((value << s) | (value >> (8 - s)));
    }

    internal sealed class NoCryptTransform : IXp3Transform, IXp3StreamingTransform
    {
        public static readonly NoCryptTransform Instance = new();
        public void Apply(Span<byte> file, uint checksum) { }
        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
        }
    }

    private sealed class FateTransform : IXp3Transform, IXp3HashAfterCrypt
    {
        public static readonly FateTransform Instance = new();
        public bool HashAfterCrypt => true;

        public void Apply(Span<byte> file, uint checksum)
        {
            for (int i = 0; i < file.Length; i++) file[i] ^= 0x36;
            if (file.Length > 0x2EA29) file[0x2EA29] ^= 3;
            if (file.Length > 0x13) file[0x13] ^= 1;
        }
    }

    private sealed class MizukakeTransform : IXp3Transform, IXp3HashAfterCrypt, IXp3EncryptTransform
    {
        public static readonly MizukakeTransform Instance = new();
        public bool HashAfterCrypt => true;

        public void Apply(Span<byte> file, uint checksum)
        {
            if (file.Length > 0x103) file[0x103] = unchecked((byte)(file[0x103] - 1));
            for (int i = 0; i < file.Length; i++) file[i] ^= 0xB6;
            if (file.Length > 0x3F82) file[0x3F82] ^= 1;
            if (file.Length > 0x83) file[0x83] ^= 3;
        }

        public void ApplyEncrypt(Span<byte> file, uint checksum)
        {
            if (file.Length > 0x83) file[0x83] ^= 3;
            if (file.Length > 0x3F82) file[0x3F82] ^= 1;
            for (int i = 0; i < file.Length; i++) file[i] ^= 0xB6;
            if (file.Length > 0x103) file[0x103] = unchecked((byte)(file[0x103] + 1));
        }
    }

    private sealed class TokidokiTransform : IXp3Transform, IXp3FileAwareTransform, IXp3HashAfterCrypt
    {
        public static readonly TokidokiTransform Instance = new();
        public bool HashAfterCrypt => true;

        public void Apply(Span<byte> file, uint checksum) =>
            ApplyFile(file, checksum, string.Empty);

        public void ApplyFile(Span<byte> file, uint checksum, string name)
        {
            string ext = Path.GetExtension(name).ToLowerInvariant();
            uint key = uint.MaxValue;
            int limit = Math.Min(file.Length, 0x100);
            if (!string.IsNullOrEmpty(ext))
            {
                Span<byte> extBin = stackalloc byte[4];
                int n = Math.Min(4, ext.Length);
                for (int i = 0; i < n; i++)
                    extBin[i] = ext[i] <= 0x7F ? (byte)ext[i] : (byte)'?';
                key = ~BinaryPrimitives.ReadUInt32LittleEndian(extBin);
                if (".asd.tjs.ks".Contains(ext, StringComparison.Ordinal))
                    limit = file.Length;
            }
            for (int i = 0; i < limit; i++)
                file[i] ^= (byte)(key >> ((i & 3) << 3));
        }
    }

    private sealed class XorTransform(byte[] key) : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum)
        {
            for (int i = 0; i < file.Length; i++)
                file[i] ^= key[i % key.Length];
        }

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            int start = (int)(offset % key.Length);
            for (int i = 0; i < data.Length; i++)
                data[i] ^= key[(start + i) % key.Length];
        }
    }

    private sealed class SmxTransform(int mask, byte[] keySeq) : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            byte startKey = (byte)(checksum >> keySeq[0]);
            Span<byte> key = stackalloc byte[Math.Min(keySeq.Length - 1, 256)];
            for (int i = 0; i < key.Length; i++)
                key[i] = (byte)(checksum >> keySeq[i + 1]);
            int firstEnd = offset < 101 ? (int)Math.Min(data.Length, 101 - offset) : 0;
            for (int i = 0; i < firstEnd; i++)
                data[i] ^= startKey;
            for (int i = firstEnd; i < data.Length; i++)
                data[i] ^= key[(int)((offset + i) & mask)];
        }
    }

    private sealed class SmileTransform(uint keyXor, byte firstXor, byte zeroXor)
        : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            uint hash = checksum ^ keyXor;
            byte key = (byte)(hash ^ (hash >> 8) ^ (hash >> 16) ^ (hash >> 24));
            if (key == 0) key = zeroXor;
            if (offset == 0)
            {
                byte first = (hash & 0xFF) == 0 ? firstXor : (byte)hash;
                data[0] ^= first;
            }
            for (int i = 0; i < data.Length; i++)
                data[i] ^= key;
        }
    }

    private sealed class PuCaTransform(uint[] hashTable, byte[] keyTable)
        : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            int index = Array.IndexOf(hashTable, checksum);
            if (index >= 0 && index < keyTable.Length)
            {
                byte singleKey = keyTable[index];
                for (int i = 0; i < data.Length; i++)
                    data[i] ^= singleKey;
                return;
            }
            ProfileTransform.ApplyPuCaFallbackRange(data, offset, checksum);
        }
    }

    private sealed class NekoWorksTransform(byte[] defaultKey) : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            uint hash = checksum & 0x7FFFFFFFu;
            hash = (hash << 31) | hash;
            Span<byte> key = stackalloc byte[31];
            for (int i = 0; i < 31; i++)
            {
                key[i] = (byte)(defaultKey[i] ^ (byte)hash);
                hash = ((hash & 0xFFFFFFFEu) << 23) | (hash >> 8);
            }
            for (int i = 0; i < data.Length; i++)
                data[i] ^= key[(int)((offset + i) % 31)];
        }
    }

    private sealed class NinkiSeiyuuTransform : IXp3Transform, IXp3StreamingTransform, IXp3EncryptTransform
    {
        private readonly byte[] _tbl2;
        private readonly byte[] _tbl3;

        public NinkiSeiyuuTransform(ulong key1, ulong key2, ulong key3)
        {
            _tbl2 = BuildTable2(3080);
            _tbl3 = BuildTable3(3080, key1, key2, key3);
        }

        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyEncrypt(Span<byte> file, uint checksum)
        {
            if (file.Length == 0) return;
            Span<byte> tbl1 = stackalloc byte[31];
            uint v48 = checksum & 0x7FFFFFFFu;
            for (int i = 0; i < 31; i++)
            {
                tbl1[i] = (byte)v48;
                v48 = (v48 >> 8) | ((uint)(byte)v48 << 23);
            }
            for (int i = 0; i < file.Length; i++)
            {
                int tIndex = i % 0x3D;
                byte value = unchecked((byte)(file[i] - (byte)(_tbl2[tIndex] ^ _tbl3[tIndex])));
                file[i] = (byte)(value ^ tbl1[i % 0x1F]);
            }
        }

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            Span<byte> tbl1 = stackalloc byte[31];
            uint v48 = checksum & 0x7FFFFFFFu;
            for (int i = 0; i < 31; i++)
            {
                tbl1[i] = (byte)v48;
                v48 = (v48 >> 8) | ((uint)(byte)v48 << 23);
            }
            for (int i = 0; i < data.Length; i++)
            {
                long pos = offset + i;
                byte value = (byte)(data[i] ^ tbl1[(int)(pos % 0x1F)]);
                int tIndex = (int)(pos % 0x3D);
                data[i] = unchecked((byte)(value + (byte)(_tbl2[tIndex] ^ _tbl3[tIndex])));
            }
        }

        private static byte[] BuildTable2(uint seed)
        {
            byte[] key = new byte[61];
            uint v51 = seed & 0xFFFu;
            ulong v52 = (v51 | (v51 << 13)) | ((ulong)(v51 >> 19) << 32);
            uint v53 = v51 | ((uint)v52 << 13);
            uint v54 = (uint)((((uint)v52 << 7) & 0x1FFFFFFFu) | (v52 >> 19));
            for (int i = 0; i < 61; i++)
            {
                byte v56 = (byte)v53;
                key[i] = v56;
                v53 = (uint)((((ulong)v54 << 32) | v53) >> 8);
                v54 = (v54 >> 8) | ((uint)v56 << 21);
            }
            return key;
        }

        private static byte[] BuildTable3(uint seed, ulong key1, ulong key2, ulong key3)
        {
            byte[] key = new byte[61];
            uint v88 = seed & 0xFFFu;
            ulong v89 = (v88 | (v88 << 13)) | ((ulong)(v88 >> 19) << 32);
            uint v90 = (uint)((key1 + key2) ^ (v88 | ((uint)v89 << 13)));
            uint v91 = (uint)((((key1 + ((key3 & 0xFFFFFFFF00000000UL) | (key2 & 0xFFFFFFFFUL))) >> 32) & 0x1FFFFFFFUL)
                              ^ ((((uint)v89 << 7) & 0x1FFFFFFFu) | (v89 >> 19)));
            for (int i = 0; i < 61; i++)
            {
                byte v93 = (byte)v90;
                key[i] = v93;
                v90 = (uint)((((ulong)v91 << 32) | v90) >> 8);
                v91 = (v91 >> 8) | ((uint)v93 << 21);
            }
            return key;
        }
    }

    private sealed class ControlBlockTransform(uint mask, uint offset, Dictionary<uint, byte[]> blocks)
        : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum)
        {
            int split = (int)Math.Min((long)(checksum & mask) + offset, file.Length);
            ApplyRange(file, 0, split, checksum);
            ApplyRange(file, split, file.Length, (checksum >> 16) ^ checksum);
        }

        public void ApplyRange(Span<byte> data, long fileOffset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (fileOffset < 0 || fileOffset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            long split = Math.Min((long)(checksum & mask) + offset, totalLength);
            long chunkEnd = fileOffset + data.Length;
            DecodeRange(data, fileOffset, chunkEnd, 0, split, checksum);
            if (chunkEnd > split)
                DecodeRange(data, fileOffset, chunkEnd, split, totalLength, (checksum >> 16) ^ checksum);
        }

        private void DecodeRange(
            Span<byte> data,
            long chunkStart,
            long chunkEnd,
            long rangeStart,
            long rangeEnd,
            uint hash)
        {
            long from = Math.Max(chunkStart, rangeStart);
            long to = Math.Min(chunkEnd, rangeEnd);
            if (from >= to) return;
            if (!blocks.TryGetValue(hash, out byte[]? block) || block.Length != 8 || block[7] != 0)
                throw new InvalidDataException("Missing XP3 Cxdec control block.");
            Span<byte> slice = data.Slice((int)(from - chunkStart), (int)(to - from));
            for (int i = 0; i < slice.Length; i++) slice[i] ^= block[6];
            for (int j = 0; j < 2; j++)
            {
                int index = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(j * 2, 2));
                if (index >= from && index < to)
                    slice[index - (int)from] ^= block[4 + j];
            }
        }

        private void ApplyRange(Span<byte> data, int from, int to, uint hash)
        {
            if (from == to) return;
            if (!blocks.TryGetValue(hash, out byte[]? block) || block.Length != 8 || block[7] != 0)
                throw new InvalidDataException("Missing XP3 Cxdec control block.");
            for (int i = from; i < to; i++)
                data[i] ^= block[6];
            for (int j = 0; j < 2; j++)
            {
                int index = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(j * 2, 2));
                if (index >= from && index < to)
                    data[index] ^= block[4 + j];
            }
        }
    }

    private sealed class ProfileTransform(
        string profile,
        uint Seed = 0,
        byte StripeKey = 0) : IXp3Transform, IXp3StreamingTransform, IXp3EncryptTransform
    {
        private static readonly byte[] AlteredPinkKeyTable =
        [
            0x43, 0xF8, 0xAD, 0x08, 0xDF, 0xB7, 0x26, 0x44, 0xF0, 0xD9, 0xE9, 0x24, 0x1A, 0xC1, 0xEE, 0xB4,
            0x11, 0x4B, 0xE4, 0xAF, 0x01, 0x5B, 0xF0, 0xAB, 0x6A, 0x70, 0x78, 0x84, 0xB0, 0x78, 0x4F, 0xED,
            0x39, 0x52, 0x69, 0xAF, 0xC4, 0x92, 0x2A, 0x21, 0xDE, 0xDC, 0x6E, 0x63, 0x9D, 0x9B, 0x63, 0xE1,
            0xB1, 0x94, 0x40, 0x6E, 0x3A, 0x52, 0x5A, 0x28, 0x08, 0x4D, 0xFB, 0x22, 0x18, 0xEB, 0xBA, 0x98,
            0x49, 0x77, 0xBF, 0xAA, 0x43, 0x75, 0xF5, 0xD3, 0x83, 0x71, 0x58, 0xA4, 0xAF, 0x1B, 0x53, 0x99,
            0x8A, 0x27, 0x5B, 0xC2, 0x7F, 0x7A, 0xCD, 0x8D, 0x33, 0x59, 0xEB, 0xA6, 0xFA, 0x7C, 0x00, 0x19,
            0xC4, 0xAA, 0x24, 0xF8, 0x84, 0xCD, 0xF7, 0x20, 0x4B, 0xAB, 0xF1, 0xD5, 0x01, 0x6F, 0x7C, 0x91,
            0x08, 0x7D, 0x8D, 0x89, 0x7C, 0x71, 0x65, 0x99, 0x9B, 0x6F, 0x3A, 0x1C, 0x49, 0xE3, 0xAF, 0x1F,
            0xC6, 0xA5, 0x79, 0xFE, 0xAE, 0xA1, 0xCA, 0x59, 0x3C, 0xEE, 0xC1, 0x02, 0xBD, 0x2B, 0x8E, 0xC5,
            0x7D, 0x38, 0x80, 0x8F, 0x72, 0xF3, 0x86, 0x5D, 0xF4, 0x20, 0x0A, 0x5B, 0xA0, 0xE3, 0x85, 0xB5,
            0x67, 0x43, 0x96, 0xBB, 0x75, 0x86, 0x8D, 0x7E, 0x7E, 0xE6, 0xAA, 0x18, 0x57, 0xC4, 0xAA, 0x87,
            0xDC, 0x74, 0x05, 0xAA, 0xBD, 0x5E, 0x4F, 0xA9, 0xB5, 0x5E, 0xC5, 0xE8, 0x11, 0x6D, 0x68, 0x89,
            0x17, 0x7C, 0x10, 0x05, 0xA2, 0xBA, 0x43, 0x01, 0xD6, 0xFD, 0x26, 0x19, 0x57, 0xFA, 0x4D, 0x01,
            0xB0, 0xED, 0x3A, 0x55, 0xEB, 0x65, 0x8E, 0xD1, 0x58, 0x27, 0xAD, 0xA1, 0x5E, 0x57, 0x3F, 0xA0,
            0xEF, 0x59, 0x3E, 0xA4, 0xEB, 0x12, 0x15, 0x60, 0xBE, 0x95, 0x61, 0x0B, 0x98, 0xF5, 0xF4, 0x12,
            0x1C, 0xD8, 0x62, 0x3F, 0xFD, 0xCF, 0x01, 0x3A, 0xE7, 0xC2, 0x19, 0x38, 0x6C, 0xC3, 0x90, 0x3E
        ];

        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyEncrypt(Span<byte> file, uint checksum)
        {
            if (file.Length == 0) return;
            switch (profile)
            {
                case "flyingshine":
                {
                    int shift = (int)(checksum & 0xFFu);
                    if (shift == 0) shift = 0x0F;
                    byte xor = (byte)(checksum >> 8);
                    if (xor == 0) xor = 0xF0;
                    for (int i = 0; i < file.Length; i++)
                        file[i] = (byte)(RotByteL(file[i], shift) ^ xor);
                    break;
                }
                case "dieselmine":
                {
                    byte key = (byte)checksum;
                    byte k1 = unchecked((byte)(21 * key));
                    byte k2 = unchecked((byte)(-32 * key));
                    byte k3 = unchecked((byte)(43 * key));
                    byte k4 = unchecked((byte)(-54 * key));
                    for (int i = 0; i < file.Length; i++)
                    {
                        if (i < 123) file[i] ^= k1;
                        else if (i < 246) file[i] = unchecked((byte)(file[i] - k2));
                        else if (i < 369) file[i] ^= k3;
                        else file[i] = unchecked((byte)(file[i] - k4));
                    }
                    break;
                }
                case "seiten":
                {
                    for (int i = 0; i < file.Length; i++)
                    {
                        uint key = checksum ^ (uint)i;
                        byte v = file[i];
                        if ((key & 8) != 0)
                            v = unchecked((byte)(v + (byte)(key >> (int)(key & 0x10))));
                        if ((key & 4) != 0)
                            v = unchecked((byte)(v - (byte)key));
                        if ((key & 2) != 0)
                        {
                            int shift = (int)(key & 0x18);
                            uint ebx = key >> shift;
                            shift &= 8;
                            v ^= (byte)(ebx | (key >> shift));
                        }
                        file[i] = v;
                    }
                    break;
                }
                case "pinpoint":
                    for (int i = 0; i < file.Length; i++)
                    {
                        int bits = BitOperations.PopCount(file[i]);
                        if (bits != 0)
                            file[i] = RotByteR(file[i], bits);
                    }
                    break;
                case "stripe":
                    for (int i = 0; i < file.Length; i++)
                        file[i] = (byte)(unchecked((byte)(file[i] - 1)) ^ StripeKey);
                    break;
                default:
                    Apply(file, checksum);
                    break;
            }
        }

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            switch (profile)
            {
                case "yuzu":
                    ApplyUniform(data, YuzuKey(checksum));
                    break;
                case "yuzu-riddle":
                    ApplyYuzuRiddle(data, offset, checksum);
                    break;
                case "hash":
                    ApplyUniform(data, (byte)checksum);
                    break;
                case "flyingshine":
                    ApplyFlyingShine(data, checksum);
                    break;
                case "poringsoft":
                    ApplyUniform(data, (byte)~(checksum + 1));
                    break;
                case "dieselmine":
                    ApplyDieselmine(data, offset, checksum);
                    break;
                case "applique":
                {
                    int start = offset < 5 ? (int)Math.Min(5 - offset, data.Length) : 0;
                    if (start < data.Length)
                        ApplyUniform(data[start..], (byte)(checksum >> 12));
                    break;
                }
                case "natsupochi":
                    ApplyUniform(data, (byte)(checksum >> 3));
                    break;
                case "nephrite":
                    for (int i = 0; i < data.Length; i++)
                    {
                        long pos = offset + i;
                        data[i] ^= (pos & 1) != 0 ? (byte)pos : (byte)checksum;
                    }
                    break;
                case "damegane":
                    for (int i = 0; i < data.Length; i++)
                    {
                        long pos = offset + i;
                        data[i] ^= (pos & 1) != 0 ? (byte)checksum : (byte)pos;
                    }
                    break;
                case "sourire":
                    ApplyUniform(data, (byte)(checksum ^ 0xCD));
                    break;
                case "hibiki":
                    ApplyHibiki(data, offset, checksum);
                    break;
                case "okiba":
                    ApplyOkiba(data, offset, checksum);
                    break;
                case "seiten":
                    ApplySeiten(data, offset, checksum);
                    break;
                case "alteredpink":
                    for (int i = 0; i < data.Length; i++)
                        data[i] ^= AlteredPinkKeyTable[(int)((offset + i) & 0xFF)];
                    break;
                case "honeycomb":
                    ApplyHoneyComb(data, checksum);
                    break;
                case "kano2":
                {
                    int rem = (int)(offset & 7);
                    int start = rem == 0 ? 0 : 8 - rem;
                    byte key = (byte)checksum;
                    for (int i = start; i < data.Length; i += 8)
                        data[i] ^= key;
                    break;
                }
                case "miburo":
                    ApplyMiburo(data, offset, checksum);
                    break;
                case "syangrilasmart":
                    ApplySyangrilaSmart(data, offset, checksum);
                    break;
                case "akabei":
                    ApplySeedTable(data, offset, checksum, Seed, useModulo31: false);
                    break;
                case "mado":
                    ApplySeedTable(data, offset, checksum, Seed, useModulo31: true);
                    break;
                case "haikuo":
                    ApplyUniform(data, (byte)(checksum ^ (checksum >> 8)));
                    break;
                case "highrunning":
                    ApplyHighRunning(data, offset, checksum);
                    break;
                case "festival":
                    ApplyUniform(data, (byte)~(checksum >> 7));
                    break;
                case "hybrid":
                    ApplyUniform(data, (byte)(checksum >> 5));
                    break;
                case "pinpoint":
                    for (int i = 0; i < data.Length; i++)
                    {
                        int bits = BitOperations.PopCount(data[i]);
                        if (bits != 0)
                            data[i] = RotByteL(data[i], bits);
                    }
                    break;
                case "exa":
                    for (int i = 0; i < data.Length; i++)
                        data[i] ^= (byte)(checksum >> (int)((offset + i) % 5));
                    break;
                case "kiss":
                    ApplyKiss(data, offset, checksum);
                    break;
                case "puca":
                    ApplyPuCaFallbackRange(data, offset, checksum);
                    break;
                case "rhapsody":
                    ApplyRhapsody(data, offset, checksum);
                    break;
                case "stripe":
                    for (int i = 0; i < data.Length; i++)
                        data[i] = unchecked((byte)((data[i] ^ StripeKey) + 1));
                    break;
                default:
                    throw new InvalidDataException($"Unknown XP3 profile '{profile}'.");
            }
        }

        private static byte YuzuKey(uint checksum)
        {
            uint mixed = checksum ^ 0x1DDB6E7Au;
            byte key = (byte)(mixed ^ (mixed >> 8) ^ (mixed >> 16) ^ (mixed >> 24));
            return key == 0 ? (byte)0xD0 : key;
        }

        private static void ApplyUniform(Span<byte> file, byte key)
        {
            if (key == 0) return;
            for (int i = 0; i < file.Length; i++) file[i] ^= key;
        }

        private static void ApplyFlyingShine(Span<byte> file, uint checksum)
        {
            int shift = (int)(checksum & 0xFFu);
            if (shift == 0) shift = 0x0F;
            byte xor = (byte)(checksum >> 8);
            if (xor == 0) xor = 0xF0;
            for (int i = 0; i < file.Length; i++)
                file[i] = RotByteR((byte)(file[i] ^ xor), shift);
        }

        private static void ApplyDieselmine(Span<byte> data, long offset, uint checksum)
        {
            byte key = (byte)checksum;
            byte k1 = unchecked((byte)(21 * key));
            byte k2 = unchecked((byte)(-32 * key));
            byte k3 = unchecked((byte)(43 * key));
            byte k4 = unchecked((byte)(-54 * key));
            for (int i = 0; i < data.Length; i++)
            {
                long pos = offset + i;
                if (pos < 123) data[i] ^= k1;
                else if (pos < 246) data[i] = unchecked((byte)(data[i] + k2));
                else if (pos < 369) data[i] ^= k3;
                else data[i] = unchecked((byte)(data[i] + k4));
            }
        }

        private static void ApplyHibiki(Span<byte> data, long offset, uint checksum)
        {
            byte key1 = (byte)(checksum >> 5);
            byte key2 = (byte)(checksum >> 8);
            for (int i = 0; i < data.Length; i++)
            {
                long pos = offset + i;
                data[i] ^= ((pos & 4) != 0 || pos <= 0x64) ? key1 : key2;
            }
        }

        private static void ApplyOkiba(Span<byte> data, long offset, uint checksum)
        {
            int firstEnd = offset < 0x65 ? (int)Math.Min(data.Length, 0x65 - offset) : 0;
            byte firstKey = (byte)(checksum >> 4);
            for (int i = 0; i < firstEnd; i++)
                data[i] ^= firstKey;
            if (firstEnd >= data.Length) return;
            uint swapped = ((checksum & 0x00FF0000u) << 8)
                         | ((checksum & 0xFF000000u) >> 8)
                         | ((checksum & 0x0000FF00u) >> 8)
                         | ((checksum & 0x000000FFu) << 8);
            for (int i = firstEnd; i < data.Length; i++)
                data[i] ^= (byte)(swapped >> (8 * (int)((offset + i - 0x65) & 3)));
        }

        private static void ApplySeiten(Span<byte> data, long offset, uint checksum)
        {
            for (int i = 0; i < data.Length; i++)
            {
                uint key = checksum ^ (uint)(offset + i);
                byte v = data[i];
                if ((key & 2) != 0)
                {
                    int shift = (int)(key & 0x18);
                    uint ebx = key >> shift;
                    shift &= 8;
                    v ^= (byte)(ebx | (key >> shift));
                }
                if ((key & 4) != 0)
                    v = unchecked((byte)(v + (byte)key));
                if ((key & 8) != 0)
                    v = unchecked((byte)(v - (byte)(key >> (int)(key & 0x10))));
                data[i] = v;
            }
        }

        private static void ApplyHoneyComb(Span<byte> file, uint checksum)
        {
            uint seed = checksum ^ 0xABCD9876u;
            byte key = (byte)((seed >> 24) ^ (seed >> 16) ^ (seed >> 8) ^ seed);
            if (key == 0) key = 0xA5;
            ApplyUniform(file, key);
        }

        private static void ApplyMiburo(Span<byte> data, long offset, uint checksum)
        {
            const int KeySize = 29;
            uint hash = checksum & 0x1FFFFFFFu;
            hash |= (hash & 1u) << KeySize;
            Span<byte> key = stackalloc byte[KeySize];
            for (int i = 0; i < KeySize; i++)
            {
                key[i] = (byte)hash;
                hash = (hash >> 8) | ((hash << 0x15) & 0xFF000000u);
            }
            for (int i = 0; i < data.Length; i++)
                data[i] ^= key[(int)((offset + i) % KeySize)];
        }

        private static void ApplySyangrilaSmart(Span<byte> data, long offset, uint checksum)
        {
            Span<byte> key =
            [
                (byte)(checksum >> 5),
                (byte)(checksum >> 5),
                (byte)(checksum >> 7),
                (byte)(checksum >> 1),
                (byte)(checksum >> 4)
            ];
            int firstEnd = offset < 0x65 ? (int)Math.Min(data.Length, 0x65 - offset) : 0;
            for (int i = 0; i < firstEnd; i++)
                data[i] ^= key[4];
            for (int i = firstEnd; i < data.Length; i++)
                data[i] ^= key[(int)((offset + i) & 3)];
        }

        private static void ApplyYuzuRiddle(Span<byte> data, long offset, uint checksum)
        {
            if (offset < 8)
                ApplyRiddleFirstBytesRange(data, offset, checksum, DefaultRiddleKey1, DefaultRiddleKey2);
            int first = offset < 8 ? (int)Math.Min(8 - offset, data.Length) : 0;
            if (first < data.Length)
                ApplyUniform(data[first..], YuzuKey(checksum));
        }

        private static void ApplySeedTable(Span<byte> data, long offset, uint checksum, uint seed, bool useModulo31)
        {
            Span<byte> key = stackalloc byte[0x20];
            uint hash = (checksum ^ seed) & 0x7FFFFFFFu;
            hash = (hash << 31) | hash;
            for (int i = 0; i < key.Length; i++)
            {
                key[i] = (byte)hash;
                hash = ((hash & 0xFFFFFFFEu) << 23) | (hash >> 8);
            }
            if (useModulo31)
            {
                for (int i = 0; i < data.Length; i++)
                    data[i] ^= key[(int)((offset + i) % 0x1F)];
            }
            else
            {
                for (int i = 0; i < data.Length; i++)
                    data[i] ^= key[(int)((offset + i) & 0x1F)];
            }
        }

        private static void ApplyHighRunning(Span<byte> data, long offset, uint checksum)
        {
            byte key = (byte)checksum;
            if (key == 0) return;
            for (int i = 0; i < data.Length; i++)
            {
                if ((offset + i) % key != 0) data[i] ^= key;
            }
        }

        private static void ApplyKiss(Span<byte> data, long offset, uint checksum)
        {
            uint key = checksum ^ (checksum >> 19) ^ 0x4A9EEFF0u;
            int rem = (int)(offset & 15);
            int start = rem == 0 ? 0 : 16 - rem;
            for (int i = start; i < data.Length; i += 16)
                data[i] ^= (byte)(key ^ (uint)(offset + i));
        }

        internal static void ApplyPuCaFallback(Span<byte> file, uint checksum) =>
            ApplyPuCaFallbackRange(file, 0, checksum);

        internal static void ApplyPuCaFallbackRange(Span<byte> data, long offset, uint checksum)
        {
            Span<byte> table = stackalloc byte[32];
            uint hash = checksum;
            for (int i = 0; i < table.Length; i += 4)
            {
                if ((hash & 1) != 0) hash |= 0x80000000u;
                else hash &= 0x7FFFFFFFu;
                BinaryPrimitives.WriteUInt32LittleEndian(table[i..], hash);
                hash >>= 1;
            }
            for (int i = 0; i < data.Length; i++)
            {
                long pos = offset + i;
                data[i] ^= (byte)(~table[(int)((pos >> 5) & 0x1F)] ^ table[(int)(pos & 0x1F)]);
            }
        }

        private static void ApplyRhapsody(Span<byte> data, long offset, uint checksum)
        {
            Span<byte> key = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(key[..4], checksum);
            BinaryPrimitives.WriteUInt32LittleEndian(key[4..8], 0x6E1DA9B2u);
            BinaryPrimitives.WriteUInt32LittleEndian(key[8..12], 0x0040C800u);
            for (int i = 0; i < data.Length; i++)
                data[i] ^= key[(int)((offset + i) % key.Length)];
        }
    }

    private static void ApplyRiddleFirstBytes(Span<byte> file, uint hash, uint key1, uint key2) =>
        ApplyRiddleFirstBytesRange(file, 0, hash, key1, key2);

    private static void ApplyRiddleFirstBytesRange(Span<byte> data, long offset, uint hash, uint key1, uint key2)
    {
        if (offset >= 8 || data.Length == 0) return;
        uint lo = hash ^ key2;
        uint hi = (hash << 13) ^ hash;
        hi ^= hi >> 17;
        hi ^= (hi << 5) ^ key1;
        ulong key = ((ulong)hi << 32) | lo;
        int start = (int)offset;
        int end = (int)Math.Min(8L, offset + data.Length);
        for (int i = start; i < end; i++)
            data[i - start] ^= (byte)(key >> (8 * i));
    }

    internal sealed class CxDecTransform(
        uint mask,
        uint offset,
        byte[] prologOrder,
        byte[] oddOrder,
        byte[] evenOrder,
        uint[] controlBlock,
        bool startupTjsNotEncrypted = false,
        Xp3CxKind kind = Xp3CxKind.Standard,
        uint randomSeed = 0,
        uint[]? yuzKey = null,
        uint riddleKey1 = DefaultRiddleKey1,
        uint riddleKey2 = DefaultRiddleKey2) : IXp3Transform, IXp3NamedTransform, IXp3StreamingTransform
    {
        private readonly CxProgram?[] _programs = new CxProgram?[0x80];

        public Xp3CxKind Kind => kind;

        public string? NameSectionId => kind switch
        {
            Xp3CxKind.Senren => "sen:",
            Xp3CxKind.Cabbage => "cbg:",
            Xp3CxKind.Nana => "dls:",
            Xp3CxKind.Riddle => "yuz:",
            _ => null
        };

        public bool IsPlaintextEntry(string name) =>
            startupTjsNotEncrypted &&
            string.Equals(name, "startup.tjs", StringComparison.OrdinalIgnoreCase);

        public void DecryptNameTablePrefix(Span<byte> data)
        {
            int length = Math.Min(data.Length, 0x100);
            if (length <= 0) return;
            if (kind == Xp3CxKind.Nana)
            {
                if (yuzKey is not { Length: 6 })
                    throw new InvalidDataException("NanaCxCrypt scheme is missing YuzKey.");
                new NanaDecryptor(yuzKey, yuzKey[4], yuzKey[5]).Decrypt(data[..length]);
            }
            else if (kind == Xp3CxKind.Riddle)
            {
                if (yuzKey is not { Length: 6 })
                    throw new InvalidDataException("RiddleCxCrypt scheme is missing YuzKey.");
                new YuzDecryptor(controlBlock, yuzKey, yuzKey[4], yuzKey[5]).Decrypt(data[..length]);
            }
        }

        public void Apply(Span<byte> file, uint checksum)
        {
            if (kind == Xp3CxKind.Riddle)
                ApplyRiddleFirstBytes(file, checksum, riddleKey1, riddleKey2);

            int split = (int)Math.Min((long)(checksum & mask) + offset, file.Length);
            DecodeRange(file, 0, split, checksum);
            if (split < file.Length)
                DecodeRange(file, split, file.Length, (checksum >> 16) ^ checksum);
        }

        public void ApplyRange(Span<byte> data, long fileOffset, long totalLength, uint checksum)
        {
            if (data.Length == 0) return;
            if (fileOffset < 0 || fileOffset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            long chunkEnd = fileOffset + data.Length;
            if (kind == Xp3CxKind.Riddle && fileOffset < 8)
            {
                uint lo = checksum ^ riddleKey2;
                uint hi = (checksum << 13) ^ checksum;
                hi ^= hi >> 17;
                hi ^= (hi << 5) ^ riddleKey1;
                ulong key = ((ulong)hi << 32) | lo;
                int firstEnd = (int)Math.Min(8, chunkEnd);
                for (int i = (int)fileOffset; i < firstEnd; i++)
                    data[i - (int)fileOffset] ^= (byte)(key >> (8 * i));
            }

            long split = Math.Min((long)(checksum & mask) + offset, totalLength);
            ApplyRangePart(data, fileOffset, chunkEnd, 0, split, checksum);
            if (chunkEnd > split)
                ApplyRangePart(data, fileOffset, chunkEnd, split, totalLength, (checksum >> 16) ^ checksum);
        }

        private void ApplyRangePart(
            Span<byte> data,
            long chunkStart,
            long chunkEnd,
            long rangeStart,
            long rangeEnd,
            uint hash)
        {
            long from = Math.Max(chunkStart, rangeStart);
            long to = Math.Min(chunkEnd, rangeEnd);
            if (from >= to) return;
            (uint first, uint second) = Execute(hash);
            uint key1 = second >> 16;
            uint key2 = second & 0xFFFF;
            byte key3 = (byte)first;
            if (key1 == key2) key2++;
            if (key3 == 0) key3 = 1;
            Span<byte> slice = data.Slice((int)(from - chunkStart), (int)(to - from));
            if (key2 >= from && key2 < to)
                slice[(int)(key2 - from)] ^= (byte)(first >> 16);
            if (key1 >= from && key1 < to)
                slice[(int)(key1 - from)] ^= (byte)(first >> 8);
            for (int i = 0; i < slice.Length; i++) slice[i] ^= key3;
        }

        private void DecodeRange(Span<byte> file, int from, int to, uint hash)
        {
            if (from >= to) return;
            (uint first, uint second) = Execute(hash);
            uint key1 = second >> 16;
            uint key2 = second & 0xFFFF;
            byte key3 = (byte)first;
            if (key1 == key2) key2++;
            if (key3 == 0) key3 = 1;

            if (key2 >= from && key2 < to)
                file[(int)key2] ^= (byte)(first >> 16);
            if (key1 >= from && key1 < to)
                file[(int)key1] ^= (byte)(first >> 8);
            for (int i = from; i < to; i++) file[i] ^= key3;
        }

        private (uint First, uint Second) Execute(uint hash)
        {
            uint seed = hash & 0x7F;
            CxProgram program = _programs[seed] ??= CreateProgram(seed);
            hash >>= 7;
            return (program.Execute(hash), program.Execute(~hash));
        }

        private CxProgram CreateProgram(uint seed)
        {
            bool useNanaRng = kind >= Xp3CxKind.Cabbage;
            var program = new CxProgram(seed, controlBlock, useNanaRng, randomSeed);
            for (int stage = 5; stage > 0; stage--)
            {
                if (program.EmitCode(stage, prologOrder, oddOrder, evenOrder))
                    return program;
                program.Clear();
            }
            throw new InvalidDataException("Cxdec program exceeded its instruction limit.");
        }
    }

    private sealed class NanaDecryptor
    {
        private readonly uint[] _state = new uint[27];
        private readonly ulong _seed;

        public NanaDecryptor(uint[] key, uint seed1, uint seed2)
        {
            _seed = ((ulong)seed2 << 32) | seed1;
            uint k = key[0];
            uint s0 = key[1];
            uint s1 = key[2];
            uint s2 = key[3];
            _state[0] = k;
            for (uint i = 0; i < 26; i++)
            {
                int src = (int)(i % 3);
                uint current = src switch { 0 => s0, 1 => s1, _ => s2 };
                uint m = BitOperations.RotateRight(current, 8);
                uint n = unchecked(i ^ (k + m));
                k = n ^ BitOperations.RotateLeft(k, 3);
                _state[i + 1] = k;
                if (src == 0) s0 = n;
                else if (src == 1) s1 = n;
                else s2 = n;
            }
        }

        public void Decrypt(Span<byte> data)
        {
            int pos = 0;
            int remaining = data.Length;
            ulong offset = 0;
            while (remaining > 0)
            {
                ulong key = TransformKey(++offset ^ _seed);
                int count = Math.Min(8, remaining);
                for (int j = 0; j < count; j++)
                {
                    data[pos++] ^= (byte)key;
                    key >>= 8;
                }
                remaining -= count;
            }
        }

        private ulong TransformKey(ulong key)
        {
            uint lo = (uint)key;
            uint hi = (uint)(key >> 32);
            for (int i = 0; i < 27; i++)
            {
                hi = BitOperations.RotateRight(hi, 8);
                hi = unchecked(hi + lo);
                hi ^= _state[i];
                lo = BitOperations.RotateLeft(lo, 3);
                lo ^= hi;
            }
            return ((ulong)hi << 32) | lo;
        }
    }

    private sealed class YuzDecryptor
    {
        private readonly uint[] _state = new uint[16];

        public YuzDecryptor(uint[] key1, uint[] key2, uint seed1, uint seed2)
        {
            _state[0] = key2[0];
            _state[1] = key2[1];
            _state[2] = key2[2];
            _state[3] = key2[3];
            Array.Copy(key1, 0, _state, 4, 8);
            _state[12] = ~0u;
            _state[13] = ~0u;
            _state[14] = ~seed1;
            _state[15] = ~seed2;
        }

        public void Decrypt(Span<byte> data)
        {
            Span<uint> st1 = stackalloc uint[16];
            Span<uint> tmp = stackalloc uint[16];
            Span<byte> block = stackalloc byte[64];
            int pos = 0;
            int remaining = data.Length;
            ulong offset = 0;
            while (remaining > 0)
            {
                _state.AsSpan().CopyTo(st1);
                ulong invOffset = ~offset++;
                st1[12] = (uint)invOffset;
                st1[13] = (uint)(invOffset >> 32);
                TransformState(st1, tmp, block);
                int count = Math.Min(64, remaining);
                for (int j = 0; j < count; j++)
                    data[pos++] ^= block[j];
                remaining -= count;
            }
        }

        private static void TransformState(ReadOnlySpan<uint> state1, Span<uint> tmp, Span<byte> target)
        {
            for (int i = 0; i < 16; i++)
                tmp[i] = ~state1[i];

            for (int count = 0; count < 4; count++)
            {
                uint t1 = unchecked(tmp[4] + tmp[0]);
                uint t2 = BitOperations.RotateLeft(t1 ^ tmp[12], 16);
                uint t3 = unchecked(t2 + tmp[8]);
                uint t4 = BitOperations.RotateLeft(tmp[4] ^ t3, 12);
                uint t5 = unchecked(t4 + t1);
                uint t6 = BitOperations.RotateLeft(t5 ^ t2, 8);
                tmp[12] = t6;
                t6 = unchecked(t6 + t3);
                tmp[4] = BitOperations.RotateLeft(t4 ^ t6, 7);

                t4 = BitOperations.RotateLeft(unchecked(tmp[5] + tmp[1]) ^ tmp[13], 16);
                t3 = BitOperations.RotateLeft(tmp[5] ^ unchecked(t4 + tmp[9]), 12);
                t2 = unchecked(t3 + tmp[5] + tmp[1]);
                tmp[13] = BitOperations.RotateLeft(t2 ^ t4, 8);
                tmp[9] = unchecked(tmp[9] + tmp[13] + t4);
                tmp[5] = BitOperations.RotateLeft(t3 ^ tmp[9], 7);

                t4 = BitOperations.RotateLeft(unchecked(tmp[6] + tmp[2]) ^ tmp[14], 16);
                tmp[10] = unchecked(tmp[10] + t4);
                t1 = BitOperations.RotateLeft(tmp[6] ^ tmp[10], 12);
                t3 = unchecked(t1 + tmp[6] + tmp[2]);
                tmp[14] = BitOperations.RotateLeft(t3 ^ t4, 8);
                tmp[6] = BitOperations.RotateLeft(t1 ^ unchecked(tmp[14] + tmp[10]), 7);
                tmp[10] = unchecked(tmp[10] + tmp[14]);

                t4 = unchecked(tmp[7] + tmp[3]) ^ tmp[15];
                tmp[3] = unchecked(tmp[3] + tmp[7]);
                t4 = BitOperations.RotateLeft(t4, 16);
                tmp[11] = unchecked(tmp[11] + t4);
                t1 = BitOperations.RotateLeft(tmp[7] ^ tmp[11], 12);
                t4 ^= unchecked(t1 + tmp[3]);
                tmp[3] = unchecked(tmp[3] + t1);
                t4 = BitOperations.RotateLeft(t4, 8);
                tmp[11] = unchecked(tmp[11] + t4);
                t1 = BitOperations.RotateLeft(t1 ^ tmp[11], 7);

                t5 = unchecked(t5 + tmp[5]);
                t2 = unchecked(t2 + tmp[6]);
                t4 = BitOperations.RotateLeft(t5 ^ t4, 16);
                tmp[10] = unchecked(tmp[10] + t4);
                tmp[5] = BitOperations.RotateLeft(tmp[5] ^ tmp[10], 12);
                tmp[0] = unchecked(tmp[5] + t5);
                t4 = BitOperations.RotateLeft(tmp[0] ^ t4, 8);
                tmp[15] = t4;
                tmp[10] = unchecked(tmp[10] + t4);
                tmp[5] = BitOperations.RotateLeft(tmp[5] ^ tmp[10], 7);

                tmp[12] = BitOperations.RotateLeft(tmp[12] ^ t2, 16);
                tmp[11] = unchecked(tmp[11] + tmp[12]);
                t4 = BitOperations.RotateLeft(tmp[11] ^ tmp[6], 12);
                tmp[1] = unchecked(t4 + t2);
                tmp[12] = BitOperations.RotateLeft(tmp[12] ^ tmp[1], 8);
                tmp[11] = unchecked(tmp[11] + tmp[12]);
                tmp[6] = BitOperations.RotateLeft(t4 ^ tmp[11], 7);

                t3 = unchecked(t3 + t1);
                t4 = BitOperations.RotateLeft(tmp[13] ^ t3, 16);
                t2 = unchecked(t4 + t6);
                t1 = BitOperations.RotateLeft(t2 ^ t1, 12);
                tmp[2] = unchecked(t1 + t3);
                tmp[13] = BitOperations.RotateLeft(t4 ^ tmp[2], 8);
                tmp[8] = unchecked(tmp[13] + t2);
                tmp[7] = BitOperations.RotateLeft(tmp[8] ^ t1, 7);

                t6 = BitOperations.RotateLeft(tmp[14] ^ unchecked(tmp[4] + tmp[3]), 16);
                t1 = BitOperations.RotateLeft(tmp[4] ^ unchecked(t6 + tmp[9]), 12);
                tmp[3] = unchecked(tmp[3] + t1 + tmp[4]);
                t3 = BitOperations.RotateLeft(t6 ^ tmp[3], 8);
                tmp[9] = unchecked(tmp[9] + t3 + t6);
                tmp[4] = BitOperations.RotateLeft(t1 ^ tmp[9], 7);
                tmp[14] = t3;
            }

            for (int i = 0; i < 16; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(target.Slice(i * 4, 4), unchecked(tmp[i] + ~state1[i]));
        }
    }

    private enum CxOp : uint
    {
        Nop,
        Return,
        LoadArgument,
        PushBx,
        PopBx,
        PushCx,
        PopCx,
        MoveBxToAx,
        MoveAxToBx,
        MoveBxToCx,
        MoveAxToDx,
        LoadIndirect,
        AddBx,
        SubBx,
        MultiplyBx,
        MaskCx,
        ShiftBxRight,
        ShiftAxLeft,
        ShiftAxRightByCx,
        ShiftAxLeftByCx,
        OrBx,
        NotAx,
        NegateAx,
        DecrementAx,
        IncrementAx,
        ImmediateFlag = CxImmediateFlag,
        LoadAxImmediate = CxImmediateFlag + 1,
        MaskBxImmediate = CxImmediateFlag + 2,
        MaskAxImmediate = CxImmediateFlag + 3,
        XorAxImmediate = CxImmediateFlag + 4,
        AddAxImmediate = CxImmediateFlag + 5,
        SubAxImmediate = CxImmediateFlag + 6
    }

    private sealed class CxProgram(
        uint seed,
        uint[] controlBlock,
        bool useNanaRng,
        uint nanaRandomSeed)
    {
        private const int InstructionLimit = 0x80;
        private readonly List<uint> _code = new(InstructionLimit);
        private uint _randomState = seed;
        private uint _nanaRandomSeed = nanaRandomSeed;
        private int _length;

        public void Clear()
        {
            _code.Clear();
            _length = 0;
        }

        public bool EmitCode(int stage, byte[] prolog, byte[] odd, byte[] even)
        {
            return EmitNop(5) &&
                   Emit(CxOp.LoadArgument, 4) &&
                   EmitBody(stage, prolog, odd, even) &&
                   EmitNop(5) &&
                   Emit(CxOp.Return);
        }

        private bool EmitBody(int stage, byte[] prolog, byte[] odd, byte[] even)
        {
            if (stage == 1) return EmitProlog(prolog);
            if (!Emit(CxOp.PushBx)) return false;
            if (!((NextRandom() & 1) != 0
                    ? EmitBody(stage - 1, prolog, odd, even)
                    : EmitBody2(stage - 1, prolog, odd, even)))
                return false;
            if (!Emit(CxOp.MoveAxToBx, 2)) return false;
            if (!((NextRandom() & 1) != 0
                    ? EmitBody(stage - 1, prolog, odd, even)
                    : EmitBody2(stage - 1, prolog, odd, even)))
                return false;
            return EmitOdd(odd) && Emit(CxOp.PopBx);
        }

        private bool EmitBody2(int stage, byte[] prolog, byte[] odd, byte[] even)
        {
            if (stage == 1) return EmitProlog(prolog);
            bool ok = (NextRandom() & 1) != 0
                ? EmitBody(stage - 1, prolog, odd, even)
                : EmitBody2(stage - 1, prolog, odd, even);
            return ok && EmitEven(even);
        }

        private bool EmitProlog(byte[] prolog)
        {
            return prolog[NextRandom() % 3] switch
            {
                2 => EmitNop(5) &&
                     Emit(CxOp.LoadAxImmediate, 2) &&
                     EmitUInt32(NextRandom() & 0x3FF) &&
                     Emit(CxOp.LoadIndirect, 0),
                1 => Emit(CxOp.MoveAxToDx, 2),
                _ => Emit(CxOp.LoadAxImmediate) && EmitUInt32(NextRandom())
            };
        }

        private bool EmitEven(byte[] even)
        {
            return even[NextRandom() & 7] switch
            {
                0 => Emit(CxOp.NotAx, 2),
                1 => Emit(CxOp.DecrementAx),
                2 => Emit(CxOp.NegateAx, 2),
                3 => Emit(CxOp.IncrementAx),
                4 => EmitNop(5) &&
                     Emit(CxOp.MaskAxImmediate) &&
                     EmitUInt32(0x3FF) &&
                     Emit(CxOp.LoadIndirect, 3),
                5 => Emit(CxOp.PushBx) &&
                     Emit(CxOp.MoveAxToBx, 2) &&
                     Emit(CxOp.MaskBxImmediate, 2) &&
                     EmitUInt32(0xAAAAAAAAu) &&
                     Emit(CxOp.MaskAxImmediate) &&
                     EmitUInt32(0x55555555u) &&
                     Emit(CxOp.ShiftBxRight, 2) &&
                     Emit(CxOp.ShiftAxLeft, 2) &&
                     Emit(CxOp.OrBx, 2) &&
                     Emit(CxOp.PopBx),
                6 => Emit(CxOp.XorAxImmediate) && EmitUInt32(NextRandom()),
                _ => ((NextRandom() & 1) != 0
                         ? Emit(CxOp.AddAxImmediate)
                         : Emit(CxOp.SubAxImmediate)) &&
                     EmitUInt32(NextRandom())
            };
        }

        private bool EmitOdd(byte[] odd)
        {
            return odd[NextRandom() % 6] switch
            {
                0 => Emit(CxOp.PushCx) &&
                     Emit(CxOp.MoveBxToCx, 2) &&
                     Emit(CxOp.MaskCx, 3) &&
                     Emit(CxOp.ShiftAxRightByCx, 2) &&
                     Emit(CxOp.PopCx),
                1 => Emit(CxOp.PushCx) &&
                     Emit(CxOp.MoveBxToCx, 2) &&
                     Emit(CxOp.MaskCx, 3) &&
                     Emit(CxOp.ShiftAxLeftByCx, 2) &&
                     Emit(CxOp.PopCx),
                2 => Emit(CxOp.AddBx, 2),
                3 => Emit(CxOp.NegateAx, 2) && Emit(CxOp.AddBx, 2),
                4 => Emit(CxOp.MultiplyBx, 3),
                _ => Emit(CxOp.SubBx, 2)
            };
        }

        private bool Emit(CxOp op, int length = 1)
        {
            if (_length + length > InstructionLimit) return false;
            _length += length;
            _code.Add((uint)op);
            return true;
        }

        private bool EmitNop(int count)
        {
            if (_length + count > InstructionLimit) return false;
            _length += count;
            return true;
        }

        private bool EmitUInt32(uint value)
        {
            if (_length + 4 > InstructionLimit) return false;
            _length += 4;
            _code.Add(value);
            return true;
        }

        private uint NextRandom()
        {
            if (!useNanaRng)
            {
                uint seed = _randomState;
                _randomState = unchecked(1103515245u * seed + 12345u);
                return _randomState ^ (seed << 16) ^ (seed >> 16);
            }
            uint s = _randomState ^ (_randomState << 17);
            s ^= (s << 18) | (s >> 15);
            _randomState = ~s;
            uint r = _nanaRandomSeed ^ (_nanaRandomSeed << 13);
            r ^= r >> 17;
            _nanaRandomSeed = r ^ (r << 5);
            return _randomState ^ _nanaRandomSeed;
        }

        public uint Execute(uint hash)
        {
            uint ax = 0, bx = 0, cx = 0, dx = 0;
            var stack = new Stack<uint>();
            for (int index = 0; index < _code.Count; index++)
            {
                uint op = _code[index];
                uint immediate = 0;
                if ((op & CxImmediateFlag) != 0)
                {
                    if (++index >= _code.Count)
                        throw new InvalidDataException("Incomplete Cxdec immediate operand.");
                    immediate = _code[index];
                }
                switch ((CxOp)op)
                {
                    case CxOp.Nop:
                    case CxOp.ImmediateFlag:
                        break;
                    case CxOp.Return:
                        return stack.Count == 0 ? ax : throw new InvalidDataException("Unbalanced Cxdec stack.");
                    case CxOp.LoadArgument:
                        dx = hash;
                        break;
                    case CxOp.PushBx:
                        stack.Push(bx);
                        break;
                    case CxOp.PopBx:
                        bx = Pop(stack);
                        break;
                    case CxOp.PushCx:
                        stack.Push(cx);
                        break;
                    case CxOp.PopCx:
                        cx = Pop(stack);
                        break;
                    case CxOp.MoveBxToAx:
                        ax = bx;
                        break;
                    case CxOp.MoveAxToBx:
                        bx = ax;
                        break;
                    case CxOp.MoveBxToCx:
                        cx = bx;
                        break;
                    case CxOp.MoveAxToDx:
                        ax = dx;
                        break;
                    case CxOp.LoadIndirect:
                        if (ax >= controlBlock.Length)
                            throw new InvalidDataException("Cxdec control block index is out of range.");
                        ax = ~controlBlock[ax];
                        break;
                    case CxOp.AddBx:
                        ax += bx;
                        break;
                    case CxOp.SubBx:
                        ax -= bx;
                        break;
                    case CxOp.MultiplyBx:
                        ax *= bx;
                        break;
                    case CxOp.MaskCx:
                        cx &= 0xF;
                        break;
                    case CxOp.ShiftBxRight:
                        bx >>= 1;
                        break;
                    case CxOp.ShiftAxLeft:
                        ax <<= 1;
                        break;
                    case CxOp.ShiftAxRightByCx:
                        ax >>= (int)cx;
                        break;
                    case CxOp.ShiftAxLeftByCx:
                        ax <<= (int)cx;
                        break;
                    case CxOp.OrBx:
                        ax |= bx;
                        break;
                    case CxOp.NotAx:
                        ax = ~ax;
                        break;
                    case CxOp.NegateAx:
                        ax = unchecked(0u - ax);
                        break;
                    case CxOp.DecrementAx:
                        ax--;
                        break;
                    case CxOp.IncrementAx:
                        ax++;
                        break;
                    case CxOp.LoadAxImmediate:
                        ax = immediate;
                        break;
                    case CxOp.MaskBxImmediate:
                        bx &= immediate;
                        break;
                    case CxOp.MaskAxImmediate:
                        ax &= immediate;
                        break;
                    case CxOp.XorAxImmediate:
                        ax ^= immediate;
                        break;
                    case CxOp.AddAxImmediate:
                        ax += immediate;
                        break;
                    case CxOp.SubAxImmediate:
                        ax -= immediate;
                        break;
                    default:
                        throw new InvalidDataException("Invalid Cxdec instruction.");
                }
            }
            throw new InvalidDataException("Cxdec program is missing a return instruction.");
        }

        private static uint Pop(Stack<uint> stack) =>
            stack.Count > 0 ? stack.Pop() : throw new InvalidDataException("Cxdec stack underflow.");
    }
}
