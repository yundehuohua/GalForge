using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

internal enum Xp3CxKind : byte
{
    Standard = 0,
    Senren = 1,
    Cabbage = 2,
    Nana = 3,
    Riddle = 4
}

internal sealed record Xp3KnownCxScheme(
    string Name,
    uint Mask,
    uint Offset,
    byte[] Prolog,
    byte[] Odd,
    byte[] Even,
    bool StartupTjsNotEncrypted,
    bool ObfuscatedIndex,
    uint[]? ControlBlock,
    string TpmFileName,
    Xp3CxKind Kind = Xp3CxKind.Standard,
    uint RandomSeed = 0,
    uint[]? YuzKey = null,
    uint RiddleKey1 = 0xAAAAAAAAu,
    uint RiddleKey2 = 0x55555555u)
{
    public bool HasControlBlock => ControlBlock is { Length: 0x400 };

    public string? NameSectionId => Kind switch
    {
        Xp3CxKind.Senren => "sen:",
        Xp3CxKind.Cabbage => "cbg:",
        Xp3CxKind.Nana => "dls:",
        Xp3CxKind.Riddle => "yuz:",
        _ => null
    };
}

/// <summary>
/// Bundled Kirikiri Cxdec schemes imported from GARbro-Mod (MIT).
/// Supports both legacy XCS1 and XCS2 (adding Cxdec kind, Cabbage/Nana/Riddle random seed,
/// Nana/Riddle YuzKey[6], and Riddle key1/key2).
/// </summary>
internal static class Xp3KnownCxSchemes
{
    private const string ResourceName = "GalForge.Xp3CxSchemes.bin";
    private const int ControlWordCount = 0x400;
    private const int MaxSchemes = 4096;
    private const long MaxTpmBytesHardCap = 16L * 1024 * 1024;
    private static readonly byte[] TpmSignature = " Encryption control block"u8.ToArray();

    private static readonly Xp3KnownCxScheme[] s_extraCompanionSchemes =
    [
        new("Dolphin Divers companion TPM", 0x2d5u, 0xf6u,
            [1, 0, 2], [0, 4, 1, 5, 2, 3], [6, 7, 5, 2, 0, 4, 3, 1],
            false, false, null, "Dolphin Divers.tpm"),
        new("Hyakka Ryouran Elysion companion TPM", 0x2afu, 0x9fu,
            [1, 2, 0], [0, 3, 1, 4, 2, 5], [6, 4, 2, 3, 1, 5, 0, 7],
            false, false, null, "百花繚乱エリクシル.tpm"),
        new("Mercuria companion TPM", 0x217u, 0x151u,
            [0, 1, 2], [5, 2, 1, 3, 0, 4], [1, 4, 2, 0, 7, 5, 3, 6],
            false, false, null, "Mercuria.tpm"),
        new("Osanafd companion TPM", 0x100u, 0x17fu,
            [2, 0, 1], [5, 1, 3, 2, 0, 4], [2, 0, 7, 4, 5, 3, 6, 1],
            false, false, null, "osanafd.tpm")
    ];

    private static readonly Lazy<IReadOnlyList<Xp3KnownCxScheme>> s_all = new(LoadEmbedded);
    private static readonly Lazy<Dictionary<string, Xp3KnownCxScheme>> s_byName = new(() =>
    {
        var map = new Dictionary<string, Xp3KnownCxScheme>(StringComparer.OrdinalIgnoreCase);
        foreach (Xp3KnownCxScheme scheme in s_all.Value)
            map.TryAdd(scheme.Name, scheme);
        return map;
    });

    public static IReadOnlyList<Xp3KnownCxScheme> All => s_all.Value;

    public static Xp3KnownCxScheme? Find(string name) =>
        s_byName.Value.TryGetValue(name.Trim(), out Xp3KnownCxScheme? scheme) ? scheme : null;

    public static IEnumerable<Xp3KnownCxScheme> Detectable =>
        s_all.Value.Where(scheme => scheme.HasControlBlock && !scheme.ObfuscatedIndex);

    public static IEnumerable<Xp3KnownCxScheme> CompanionTpmCandidates =>
        s_all.Value.Where(scheme =>
            !scheme.HasControlBlock &&
            !scheme.ObfuscatedIndex &&
            !string.IsNullOrWhiteSpace(scheme.TpmFileName));

    internal static IReadOnlyList<Xp3KnownCxScheme> LoadFromStream(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        Span<byte> magic = stackalloc byte[4];
        ReadExactly(stream, magic);
        bool isV2;
        if (magic.SequenceEqual("XCS1"u8))
            isV2 = false;
        else if (magic.SequenceEqual("XCS2"u8))
            isV2 = true;
        else
            throw new InvalidDataException("Invalid XP3 Cxdec scheme resource.");

        int count = reader.ReadInt32();
        if (count is < 1 or > MaxSchemes)
            throw new InvalidDataException("Invalid XP3 Cxdec scheme count.");

        var result = new List<Xp3KnownCxScheme>(count);
        byte[] buffer = new byte[ControlWordCount * 4];
        for (int item = 0; item < count; item++)
        {
            string name = ReadUtf8String(stream, reader.ReadUInt16());
            Xp3CxKind kind = Xp3CxKind.Standard;
            if (isV2)
            {
                byte kindByte = reader.ReadByte();
                if (kindByte > (byte)Xp3CxKind.Riddle)
                    throw new InvalidDataException("Invalid XP3 Cxdec scheme kind.");
                kind = (Xp3CxKind)kindByte;
            }

            uint mask = reader.ReadUInt32();
            uint offset = reader.ReadUInt32();
            byte[] prolog = ReadBytesExact(stream, 3);
            byte[] odd = ReadBytesExact(stream, 6);
            byte[] even = ReadBytesExact(stream, 8);
            ValidateBranchOrder(prolog, 3, "prolog");
            ValidateBranchOrder(odd, 6, "odd");
            ValidateBranchOrder(even, 8, "even");

            byte flags = reader.ReadByte();
            bool startup = (flags & 1) != 0;
            bool obfuscated = (flags & 2) != 0;

            uint randomSeed = 0;
            uint[]? yuzKey = null;
            uint riddleKey1 = 0xAAAAAAAAu;
            uint riddleKey2 = 0x55555555u;
            if (isV2)
            {
                if (kind >= Xp3CxKind.Cabbage)
                    randomSeed = reader.ReadUInt32();
                if (kind >= Xp3CxKind.Nana)
                {
                    yuzKey = new uint[6];
                    for (int k = 0; k < 6; k++)
                        yuzKey[k] = reader.ReadUInt32();
                }
                if (kind == Xp3CxKind.Riddle)
                {
                    riddleKey1 = reader.ReadUInt32();
                    riddleKey2 = reader.ReadUInt32();
                }
            }

            uint[]? control = null;
            string tpm = string.Empty;
            if (reader.ReadByte() != 0)
            {
                ReadExactly(stream, buffer);
                control = new uint[ControlWordCount];
                for (int word = 0; word < control.Length; word++)
                    control[word] = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(word * 4, 4));
            }
            else
            {
                tpm = ReadUtf8String(stream, reader.ReadUInt16());
            }

            result.Add(new Xp3KnownCxScheme(
                name,
                mask,
                offset,
                prolog,
                odd,
                even,
                startup,
                obfuscated,
                control,
                tpm,
                kind,
                randomSeed,
                yuzKey,
                riddleKey1,
                riddleKey2));
        }
        return result;
    }

    private static IReadOnlyList<Xp3KnownCxScheme> LoadEmbedded()
    {
        using Stream? stream = typeof(Xp3KnownCxSchemes).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return [];
        return [.. LoadFromStream(stream), .. s_extraCompanionSchemes];
    }

    private static void ValidateBranchOrder(byte[] order, int expectedLength, string fieldName)
    {
        if (order.Length != expectedLength)
            throw new InvalidDataException($"Invalid XP3 Cxdec {fieldName} length.");
        foreach (byte value in order)
        {
            if (value >= expectedLength)
                throw new InvalidDataException($"Invalid XP3 Cxdec {fieldName} entry.");
        }
    }

    private static string ReadUtf8String(Stream stream, int byteLength) =>
        byteLength == 0 ? string.Empty : Encoding.UTF8.GetString(ReadBytesExact(stream, byteLength));

    private static byte[] ReadBytesExact(Stream stream, int byteLength)
    {
        byte[] data = new byte[byteLength];
        ReadExactly(stream, data);
        return data;
    }

    private static void ReadExactly(Stream stream, Span<byte> destination)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            int read = stream.Read(destination[offset..]);
            if (read <= 0)
                throw new InvalidDataException("Truncated XP3 Cxdec scheme resource.");
            offset += read;
        }
    }

    /// <summary>
    /// Reads a " Encryption control block" signature (1024 inverted dwords) from a TPM plugin.
    /// Rejects reparse points on the target file and its parent directory and reads bounded bytes
    /// from a single opened stream.
    /// </summary>
    public static uint[]? TryReadTpmControlBlock(string tpmPath, long maxBytes = MaxTpmBytesHardCap)
    {
        if (string.IsNullOrWhiteSpace(tpmPath)) return null;
        long limitBytes = Math.Min(maxBytes, MaxTpmBytesHardCap);
        if (limitBytes < ControlWordCount * 4) return null;
        try
        {
            string? parent = Path.GetDirectoryName(tpmPath);
            if (!string.IsNullOrEmpty(parent) && SafePathValidator.IsReparsePoint(parent))
                return null;
            if (SafePathValidator.IsReparsePoint(tpmPath))
                return null;

            using var stream = new FileStream(
                tpmPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    Options = FileOptions.SequentialScan
                });
            long length = stream.Length;
            if (length < ControlWordCount * 4 || length > limitBytes)
                return null;
            byte[] data = new byte[(int)length];
            int offset = 0;
            while (offset < data.Length)
            {
                int read = stream.Read(data, offset, data.Length - offset);
                if (read <= 0)
                    return null;
                offset += read;
            }
            if (stream.ReadByte() != -1)
                return null;
            return TryExtractControlBlock(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return null;
    }

    /// <summary>
    /// Safely probes companion TPM plugins through an <see cref="ICompanionResolver"/>.
    /// </summary>
    internal static uint[]? TryReadCompanionTpmControlBlock(
        ICompanionResolver resolver,
        string tpmFileName,
        long maxBytes,
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string? fileName = TryNormalizeTpmFileName(tpmFileName);
        if (fileName is null)
            return null;

        long limitBytes = Math.Min(maxBytes, MaxTpmBytesHardCap);
        if (limitBytes < ControlWordCount * 4)
            return null;

        var candidates = new List<string>(12);
        string prefix = string.Empty;
        for (int depth = 0; depth < 3; depth++)
        {
            candidates.Add($"{prefix}plugin/{fileName}");
            candidates.Add($"{prefix}{fileName}");
            prefix += "../";
        }
        foreach (string relative in candidates)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Result<IBinarySource> opened;
            try
            {
                opened = Task.Run(async () =>
                        await resolver.TryOpenCompanionAsync(relative, context).ConfigureAwait(false),
                    context.CancellationToken).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }
            if (!opened.IsSuccess)
                continue;

            try
            {
                using IBinarySource source = opened.Value;
                if (source.Length < ControlWordCount * 4 || source.Length > limitBytes)
                    continue;
                byte[] data = new byte[(int)source.Length];
                int read = 0;
                while (read < data.Length)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    int got = source.ReadAt(read, data.AsSpan(read));
                    if (got <= 0) break;
                    read += got;
                }
                if (read != data.Length)
                    continue;
                uint[]? control = TryExtractControlBlock(data);
                if (control is not null)
                    return control;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
            }
        }
        return resolver is IHostCompanionDirectory { HostDirectory: { } hostDirectory }
            ? TryReadCompanionTpmControlBlockFromDirectory(hostDirectory, fileName, limitBytes)
            : null;
    }

    /// <summary>
    /// Safely probes companion TPM plugins beside an archive: the archive directory, then up to two parent
    /// directories (covering backup/patch subfolders), each with and without a plugin subdirectory.
    /// </summary>
    public static uint[]? TryReadCompanionTpmControlBlock(
        string archivePath,
        string tpmFileName,
        long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(archivePath) ||
            string.IsNullOrWhiteSpace(tpmFileName) ||
            !Path.IsPathRooted(archivePath))
            return null;

        string? directory = Path.GetDirectoryName(archivePath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory) ||
            SafePathValidator.IsReparsePoint(directory))
            return null;

        string? fileName = TryNormalizeTpmFileName(tpmFileName);
        if (fileName is null)
            return null;

        return TryReadCompanionTpmControlBlockFromDirectory(directory, fileName, maxBytes);
    }

    internal static uint[]? TryReadCompanionTpmControlBlockFromDirectory(
        string directory,
        string fileName,
        long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory) ||
            SafePathValidator.IsReparsePoint(directory))
            return null;

        var directories = new List<string>(3) { directory };
        for (int depth = 0; depth < 2; depth++)
        {
            string? parent = Path.GetDirectoryName(directories[^1]);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent) ||
                SafePathValidator.IsReparsePoint(parent))
                break;
            directories.Add(parent);
        }

        string rootFull = Path.GetFullPath(directories[^1]);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        foreach (string dir in directories)
        {
            string pluginDir = Path.Combine(dir, "plugin");
            string[] candidates = SafePathValidator.IsReparsePoint(pluginDir)
                ? [Path.Combine(dir, fileName)]
                : [Path.Combine(pluginDir, fileName), Path.Combine(dir, fileName)];
            foreach (string candidate in candidates)
            {
                string full = Path.GetFullPath(candidate);
                if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                    continue;
                uint[]? control = TryReadTpmControlBlock(full, maxBytes);
                if (control is not null)
                    return control;
            }
        }
        return null;
    }

    private static string? TryNormalizeTpmFileName(string tpmFileName)
    {
        if (string.IsNullOrWhiteSpace(tpmFileName))
            return null;
        string normalized = tpmFileName.Replace('\\', '/');
        string[] parts = normalized.Split('/');
        if (parts.Any(static p => p is "." or ".."))
            return null;

        string fileName = Path.GetFileName(normalized);
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName is "." or ".." ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            fileName.Any(static c => char.IsControl(c) || c == ':'))
            return null;
        return fileName;
    }

    internal static uint[]? TryExtractControlBlock(ReadOnlySpan<byte> data)
    {
        int limit = data.Length - ControlWordCount * 4;
        for (int position = 0; position <= limit; position += 4)
        {
            if (position + TpmSignature.Length > data.Length)
                break;
            if (!data.Slice(position, TpmSignature.Length).SequenceEqual(TpmSignature))
                continue;
            var control = new uint[ControlWordCount];
            for (int word = 0; word < control.Length; word++)
                control[word] = ~BinaryPrimitives.ReadUInt32LittleEndian(
                    data.Slice(position + word * 4, 4));
            return control;
        }
        return null;
    }
}

internal sealed record Xp3ExtraScheme(
    string Name,
    string Algo,
    bool StartupTjsNotEncrypted = false,
    bool ObfuscatedIndex = false,
    bool HashAfterCrypt = false,
    uint Seed = 0,
    byte Key = 0,
    int Mask = 0,
    byte[]? KeySeq = null,
    uint KeyXor = 0,
    byte FirstXor = 0,
    byte ZeroXor = 0,
    uint[]? HashTable = null,
    byte[]? KeyTable = null,
    byte[]? DefaultKey = null,
    ulong Key1 = 0,
    ulong Key2 = 0,
    ulong Key3 = 0);

/// <summary>
/// Bundled non-Cx Kirikiri XP3 encryption schemes imported from GARbro-Mod (MIT).
/// </summary>
internal static class Xp3ExtraSchemes
{
    private const string ResourceName = "GalForge.Xp3ExtraSchemes.json";
    private const int MaxSchemes = 4096;

    private static readonly Lazy<IReadOnlyList<Xp3ExtraScheme>> s_all = new(LoadEmbedded);

    public static IReadOnlyList<Xp3ExtraScheme> All => s_all.Value;

    public static bool HasNoCrypt =>
        s_all.Value.Any(scheme => string.Equals(scheme.Algo, "nocrypt", StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<Xp3ExtraScheme> Detectable =>
        s_all.Value.Where(scheme =>
            !scheme.HashAfterCrypt &&
            !scheme.ObfuscatedIndex &&
            !string.Equals(scheme.Algo, "nocrypt", StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<Xp3ExtraScheme> LoadFromJson(string json)
    {
        using var document = JsonDocument.Parse(
            json,
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Schemes", out JsonElement array) ||
            array.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid XP3 extra scheme resource.");

        int length = array.GetArrayLength();
        if (length > MaxSchemes)
            throw new InvalidDataException("Invalid XP3 extra scheme count.");

        var result = new List<Xp3ExtraScheme>(length);
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid XP3 extra scheme entry.");
            string name = item.GetProperty("name").GetString() ?? string.Empty;
            string algo = (item.GetProperty("algo").GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(algo))
                throw new InvalidDataException("XP3 extra scheme entry is missing algo.");

            bool startup = ReadOptionalBool(item, "startupTjsNotEncrypted");
            bool obfuscated = ReadOptionalBool(item, "obfuscatedIndex");
            bool hashAfterCrypt = ReadOptionalBool(item, "hashAfterCrypt");
            uint seed = item.TryGetProperty("seed", out JsonElement seedEl) ? seedEl.GetUInt32() : 0u;
            byte key = item.TryGetProperty("key", out JsonElement keyEl) ? checked((byte)keyEl.GetUInt32()) : (byte)0;
            int mask = item.TryGetProperty("mask", out JsonElement maskEl) ? maskEl.GetInt32() : 0;
            byte[]? keySeq = ReadOptionalByteArray(item, "keySeq");
            uint keyXor = item.TryGetProperty("keyXor", out JsonElement keyXorEl) ? keyXorEl.GetUInt32() : 0u;
            byte firstXor = item.TryGetProperty("firstXor", out JsonElement firstEl) ? checked((byte)firstEl.GetUInt32()) : (byte)0;
            byte zeroXor = item.TryGetProperty("zeroXor", out JsonElement zeroEl) ? checked((byte)zeroEl.GetUInt32()) : (byte)0;
            uint[]? hashTable = ReadOptionalUInt32Array(item, "hashTable");
            byte[]? keyTable = ReadOptionalByteArray(item, "keyTable");
            byte[]? defaultKey = ReadOptionalByteArray(item, "defaultKey");
            ulong key1 = item.TryGetProperty("key1", out JsonElement k1El) ? k1El.GetUInt64() : 0UL;
            ulong key2 = item.TryGetProperty("key2", out JsonElement k2El) ? k2El.GetUInt64() : 0UL;
            ulong key3 = item.TryGetProperty("key3", out JsonElement k3El) ? k3El.GetUInt64() : 0UL;

            if (algo == "smx" && (mask < 0 || keySeq is null || keySeq.Length <= mask + 1))
                throw new InvalidDataException($"Invalid SmxCrypt scheme '{name}'.");
            if (algo == "puca" && (hashTable is null) != (keyTable is null))
                throw new InvalidDataException($"Invalid PuCaCrypt scheme '{name}'.");
            if (hashTable is not null && keyTable is not null && hashTable.Length != keyTable.Length)
                throw new InvalidDataException($"Mismatched PuCaCrypt tables in '{name}'.");
            if (algo == "nekoworks" && (defaultKey is null || defaultKey.Length < 31))
                throw new InvalidDataException($"Invalid NekoWorksCrypt scheme '{name}'.");

            result.Add(new Xp3ExtraScheme(
                name,
                algo,
                startup,
                obfuscated,
                hashAfterCrypt,
                seed,
                key,
                mask,
                keySeq,
                keyXor,
                firstXor,
                zeroXor,
                hashTable,
                keyTable,
                defaultKey,
                key1,
                key2,
                key3));
        }
        return result;
    }

    private static IReadOnlyList<Xp3ExtraScheme> LoadEmbedded()
    {
        using Stream? stream = typeof(Xp3ExtraSchemes).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return [];
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return LoadFromJson(reader.ReadToEnd());
    }

    private static bool ReadOptionalBool(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.GetBoolean();

    private static byte[]? ReadOptionalByteArray(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement array)) return null;
        if (array.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Expected array for '{property}'.");
        byte[] result = new byte[array.GetArrayLength()];
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
            result[index++] = checked((byte)item.GetUInt32());
        return result;
    }

    private static uint[]? ReadOptionalUInt32Array(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement array)) return null;
        if (array.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Expected array for '{property}'.");
        uint[] result = new uint[array.GetArrayLength()];
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
            result[index++] = item.GetUInt32();
        return result;
    }
}
