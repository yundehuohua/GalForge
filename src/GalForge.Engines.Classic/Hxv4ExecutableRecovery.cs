using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using GalForge.Core.Catalog;
using Org.BouncyCastle.Crypto.Digests;

namespace GalForge.Engines.Classic;

public sealed record Xp3Hxv4RecoveryResult(
    string SchemeJson,
    string Evidence,
    int PeOffset,
    int PrefixCandidatesTested);

public static class Xp3Hxv4ExecutableRecovery
{
    private const int MaxExecutableBytes = 512 * 1024 * 1024;
    private const int ResourceSaltBytes = 0x2000;
    private const int MaxBootstrapBytes = 128 * 1024 * 1024;
    private const int MaxResourceBytes = 64 * 1024 * 1024;
    private const int MaxPrefixCandidates = 4096;
    private const uint KnownArchiveSeedRva = 0x81758;

    private static readonly byte[] DefaultArchiveSeed =
        [0xCE, 0xEA, 0xAF, 0x2C, 0xEF, 0xBE, 0xAD, 0xDE];

    private static readonly byte[] XoptMarker =
    [
        0x2D, 0x00, 0x2D, 0x00, 0x78, 0x00, 0x6F, 0x00,
        0x70, 0x00, 0x74, 0x00, 0x2D, 0x00, 0x2D, 0x00,
        0x6E, 0x00, 0x6F, 0x00, 0x00, 0x00, 0x00, 0x00
    ];

    private static readonly string[] KirikiriMarkers =
    [
        "tTVPXP3Archive",
        "tTVPCryptoFilter",
        "Kirikiri Z",
        "STARTUP.TJS",
        "BOOTSTRAP",
        "bres://./"
    ];

    public static async ValueTask<Result<Xp3Hxv4RecoveryResult>> RecoverAsync(
        string executablePath,
        Xp3ValidationPlan plan,
        ResourceLimits limits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Hxv4 is null || plan.Hxv4Payload is not { Length: > 0 })
        {
            return Result<Xp3Hxv4RecoveryResult>.Fail(
                DiagnosticCode.UnsupportedVariant,
                "该 XP3 不包含可用的 HXV4 Special index。");
        }
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return Result<Xp3Hxv4RecoveryResult>.Fail(
                DiagnosticCode.MissingCompanion,
                $"用于 HXV4 静态恢复的游戏程序不存在：{executablePath}");
        }

        try
        {
            await using var source = new FileBinarySource(executablePath);
            if (source.Length > MaxExecutableBytes)
            {
                return Result<Xp3Hxv4RecoveryResult>.Fail(
                    DiagnosticCode.ResourceLimitExceeded,
                    $"游戏程序超过 HXV4 分析上限 {MaxExecutableBytes / (1024 * 1024)} MiB。");
            }
            byte[] bytes = await source.ReadAllBytesBoundedAsync(
                MaxExecutableBytes,
                cancellationToken).ConfigureAwait(false);
            var result = await Task.Run(
                () => RecoverCore(bytes, executablePath, plan, limits, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or ArgumentException
                                       or OverflowException or IndexOutOfRangeException
                                       or DecoderFallbackException or CryptographicException)
        {
            return Result<Xp3Hxv4RecoveryResult>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"HXV4 静态恢复失败：{ex.Message}");
        }
    }

    private static Result<Xp3Hxv4RecoveryResult> RecoverCore(
        byte[] bytes,
        string executablePath,
        Xp3ValidationPlan plan,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<PeCandidate> candidates = PeImage.FindCandidates(bytes);
        if (candidates.Count == 0)
        {
            return Result<Xp3Hxv4RecoveryResult>.Fail(
                DiagnosticCode.UnsupportedVariant,
                "可执行文件中未找到有效的 PE 映像。");
        }

        var failures = new List<string>();
        foreach (PeCandidate candidate in candidates
                     .OrderByDescending(item => item.HasResources)
                     .ThenByDescending(item => item.KirikiriMarkers)
                     .ThenBy(item => item.Offset)
                     .Take(64))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!PeImage.TryRead(bytes, candidate.Offset, out PeImage? pe) || pe is null)
                continue;
            try
            {
                var recovered = RecoverFromPe(
                    pe,
                    candidate,
                    executablePath,
                    plan,
                    limits,
                    cancellationToken);
                if (recovered is not null) return recovered.Value;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException
                                           or OverflowException or IndexOutOfRangeException
                                           or DecoderFallbackException or CryptographicException)
            {
                failures.Add($"PE@0x{candidate.Offset:X}: {ex.Message}");
            }
        }

        string detail = failures.Count == 0 ? "未找到可恢复的 Kirikiri bres 资源。" : string.Join("；", failures.Take(4));
        return Result<Xp3Hxv4RecoveryResult>.Fail(
            DiagnosticCode.UnsupportedVariant,
            $"无法从可执行文件恢复 HXV4 方案：{detail}");
    }

    private static Result<Xp3Hxv4RecoveryResult>? RecoverFromPe(
        PeImage pe,
        PeCandidate candidate,
        string executablePath,
        Xp3ValidationPlan plan,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        if (!pe.TryReadResource(10, "STARTUP.TJS", out byte[] startupCipher) ||
            !pe.TryReadResource(10, "BOOTSTRAP", out byte[] bootstrapCipher) ||
            !pe.TryReadResource("TEXT", 127, out byte[] textResource))
        {
            return null;
        }

        string? startupPathKey = DecodeBresRoot(textResource);
        if (startupPathKey is null) return null;

        IReadOnlyList<uint> saltRvas = PeImage.FindSaltCandidateRvas(pe);
        foreach (uint saltRva in saltRvas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pe.TryReadRva(saltRva, ResourceSaltBytes, out byte[] salt)) continue;
            byte[] startup = BresResourceCrypto.Decrypt(startupCipher, startupPathKey, salt);
            if (!startup.AsSpan().StartsWith("TJS2100\0"u8)) continue;
            if (!Tjs2StringPool.TryExtract(startup, out IReadOnlyList<string> startupStrings)) continue;

            IReadOnlyList<string> bootstrapPathKeys = FindBootstrapPathKeys(startupStrings);
            foreach (string bootstrapPathKey in bootstrapPathKeys)
            {
                byte[] bootstrapPlain = BresResourceCrypto.Decrypt(bootstrapCipher, bootstrapPathKey, salt);
                if (!TryUnpackBootstrap(bootstrapPlain, out byte[] bootstrapDll)) continue;

                byte[] parameters;
                string warning;
                string unique;
                byte[] uniqueUtf16;
                try
                {
                    parameters = FindBootstrapItem(bootstrapDll, "PARAMS", value =>
                        value.Length == Hxv4Crypto.ParameterBytes &&
                        Hxv4Crypto.IsValidParameterBytes(value));
                    byte[] warningBytes = FindBootstrapItem(bootstrapDll, "WARNING", IsValidWarning);
                    warning = Encoding.ASCII.GetString(warningBytes);
                    uniqueUtf16 = FindBootstrapItem(bootstrapDll, "UNIQUE", IsValidUnique);
                    unique = DecodeUtf16Le(uniqueUtf16);
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                IReadOnlyList<byte[]> seeds = FindArchiveSeedCandidates(bootstrapDll);
                IReadOnlyList<string> prefixes = BuildPrefixCandidates(startupStrings, unique);
                int tested = 0;
                foreach (string prefix in prefixes.Take(MaxPrefixCandidates))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    tested++;
                    Hxv4DerivedShared shared;
                    try
                    {
                        shared = Hxv4Crypto.DeriveShared(parameters, warning, prefix);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
                    {
                        continue;
                    }

                    bool useNonce1 = (plan.Hxv4!.Flags & Hxv4Crypto.Nonce1Flag) != 0;
                    if (useNonce1 &&
                        !Hxv4SchemeTransform.TryValidateSpecialIndex(
                            shared.Key,
                            shared.Nonce1,
                            plan.Hxv4Payload!))
                    {
                        continue;
                    }

                    foreach (byte[] seed in seeds)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        byte[] nonce0 = Hxv4Crypto.DeriveNonce0(uniqueUtf16, seed);
                        byte[] selectedNonce = useNonce1 ? shared.Nonce1 : nonce0;
                        if (!useNonce1 &&
                            !Hxv4SchemeTransform.TryValidateSpecialIndex(
                                shared.Key,
                                selectedNonce,
                                plan.Hxv4Payload!))
                        {
                            continue;
                        }

                        uint[] table = Hxv4Crypto.DeriveControlTable(parameters, shared.Material);
                        var scheme = new Hxv4SchemeParameters(
                            shared.Key,
                            nonce0,
                            shared.Nonce1,
                            parameters,
                            table,
                            BinaryPrimitives.ReadUInt32LittleEndian(nonce0.AsSpan(0, 4)),
                            BinaryPrimitives.ReadUInt32LittleEndian(nonce0.AsSpan(4, 4)));
                        string schemeJson = Hxv4Crypto.SerializeScheme(scheme);
                        RuntimeKeyValidation validation = Xp3SchemeValidator.ValidateScheme(plan, schemeJson);
                        if (!validation.IsStronglyVerified) continue;

                        string evidence =
                            $"HXV4 静态恢复通过：{validation.Evidence}（PE@0x{candidate.Offset:X}，测试 {tested} 个前缀候选）";
                        return Result<Xp3Hxv4RecoveryResult>.Ok(
                            new Xp3Hxv4RecoveryResult(schemeJson, evidence, candidate.Offset, tested));
                    }
                }
            }
        }

        return null;
    }

    internal static string? DecodeBresRoot(byte[] textResource)
    {
        string text = DecodeUtf16Le(textResource).TrimEnd('\0');
        const string prefix = "bres://./";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !text.EndsWith('/'))
            return null;
        string inner = text[prefix.Length..^1];
        if (inner.Length == 0 || inner.Contains('/') || inner.Contains('\\')) return null;
        return inner;
    }

    internal static IReadOnlyList<string> FindBootstrapPathKeys(IReadOnlyList<string> strings)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string value in strings)
        {
            const string prefix = "bres://./";
            const string suffix = "/bootstrap";
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string inner = value[prefix.Length..^suffix.Length];
            if (inner.Length == 0 || inner.Contains('/') || inner.Contains('\\')) continue;
            if (seen.Add(inner)) found.Add(inner);
        }
        return found;
    }

    internal static IReadOnlyList<string> BuildPrefixCandidates(
        IReadOnlyList<string> startupStrings,
        string unique)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new List<string>();
        foreach (string raw in startupStrings)
        {
            string value = raw.Trim();
            if (value.Length is < 4 or > 1024 ||
                value.StartsWith("bres://", StringComparison.OrdinalIgnoreCase) ||
                value.Any(ch => ch == '\0' || char.IsControl(ch)))
            {
                continue;
            }
            if (seen.Add(value)) values.Add(value);
        }
        if (seen.Add(unique)) values.Add(unique);
        return values
            .OrderBy(value =>
            {
                string lower = value.ToLowerInvariant();
                bool rights = !lower.Contains("rights reserved", StringComparison.Ordinal);
                bool copyright = !(lower.Contains("copyright", StringComparison.Ordinal) ||
                                   lower.Contains("(c)", StringComparison.Ordinal));
                bool all = !lower.Contains("all", StringComparison.Ordinal);
                return (rights, copyright, all, value.Length, value);
            })
            .ToList();
    }

    internal static bool TryUnpackBootstrap(byte[] plain, out byte[] unpacked)
    {
        unpacked = [];
        if (plain.Length < 8) return false;
        uint packed = BinaryPrimitives.ReadUInt32LittleEndian(plain);
        uint outputSize = BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(4, 4));
        if (packed != plain.Length - 8 || outputSize is 0 or > MaxBootstrapBytes) return false;
        try
        {
            byte[] output = new byte[outputSize];
            using var input = new MemoryStream(plain, 8, plain.Length - 8, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            zlib.ReadExactly(output);
            if (zlib.ReadByte() != -1 || !output.AsSpan().StartsWith("MZ"u8)) return false;
            unpacked = output;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal static byte[] FindBootstrapItem(
        byte[] bootstrapDll,
        string name,
        Func<byte[], bool> validator)
    {
        byte[] tag = [.. Encoding.ASCII.GetBytes(name), 0];
        ReadOnlySpan<byte> data = bootstrapDll;
        int search = 0;
        while (search < data.Length)
        {
            int relative = data[search..].IndexOf(tag);
            if (relative < 0) break;
            int at = search + relative;
            int lengthAt = at + tag.Length;
            if (lengthAt + 2 > data.Length) break;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(lengthAt, 2));
            int payloadAt = lengthAt + 2;
            if (payloadAt + length <= data.Length)
            {
                byte[] value = data.Slice(payloadAt, length).ToArray();
                if (validator(value)) return value;
            }
            search = at + 1;
        }
        throw new InvalidDataException($"BOOTSTRAP 中未找到有效的 {name} 配置项。");
    }

    private static bool IsValidWarning(byte[] data) =>
        data.Length is > 0 and <= 4096 &&
        data.All(value => value is >= 0x20 and <= 0x7E) &&
        Encoding.ASCII.GetString(data).StartsWith("Warning!", StringComparison.Ordinal) &&
        Encoding.ASCII.GetString(data).Contains("author", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidUnique(byte[] data)
    {
        if (data.Length < 2 || data.Length % 2 != 0) return false;
        try
        {
            string value = DecodeUtf16Le(data);
            return value.StartsWith('{') && value.EndsWith('}');
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal static IReadOnlyList<byte[]> FindArchiveSeedCandidates(byte[] bootstrapDll)
    {
        var values = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Convert.ToHexString(DefaultArchiveSeed)] = (byte[])DefaultArchiveSeed.Clone()
        };

        if (PeImage.TryRead(bootstrapDll, 0, out PeImage? pe) && pe is not null &&
            pe.TryReadRva(KnownArchiveSeedRva, 8, out byte[] knownSeed) &&
            knownSeed.Any(value => value != 0))
        {
            values[Convert.ToHexString(knownSeed)] = knownSeed;
        }

        int xopt = bootstrapDll.AsSpan().IndexOf(XoptMarker);
        if (xopt >= 0)
        {
            int at = xopt + XoptMarker.Length;
            if (at + 8 <= bootstrapDll.Length)
            {
                byte[] seed = bootstrapDll.AsSpan(at, 8).ToArray();
                if (seed.Any(value => value != 0)) values[Convert.ToHexString(seed)] = seed;
            }
        }

        for (int pos = 0; pos + 0x50 <= bootstrapDll.Length; pos++)
        {
            if (bootstrapDll[pos] != 0xC7 || bootstrapDll[pos + 1] != 0x45 ||
                bootstrapDll[pos + 7] != 0xC7 || bootstrapDll[pos + 8] != 0x45 ||
                bootstrapDll[pos + 9] != unchecked((byte)(bootstrapDll[pos + 2] + 4)) ||
                bootstrapDll[pos + 14] != 0x0F ||
                bootstrapDll[pos + 15] != 0x45 ||
                bootstrapDll[pos + 16] != 0xF0 ||
                !HasUniqueKdfUse(bootstrapDll.AsSpan(pos + 17, 0x50 - 17)))
            {
                continue;
            }
            byte[] seed =
            [
                bootstrapDll[pos + 3], bootstrapDll[pos + 4],
                bootstrapDll[pos + 5], bootstrapDll[pos + 6],
                bootstrapDll[pos + 10], bootstrapDll[pos + 11],
                bootstrapDll[pos + 12], bootstrapDll[pos + 13]
            ];
            if (seed.Any(value => value != 0)) values[Convert.ToHexString(seed)] = seed;
        }

        return values.Values.ToList();
    }

    private static bool HasUniqueKdfUse(ReadOnlySpan<byte> window)
    {
        int xor = window.IndexOf(new byte[] { 0xFF, 0x36 });
        if (xor < 0) return false;
        ReadOnlySpan<byte> tail = window[(xor + 2)..];
        bool hasPush8 = false;
        bool hasPushEsi = false;
        bool hasCall = false;
        for (int index = 0; index + 1 < tail.Length; index++)
        {
            if (tail[index] == 0x6A && tail[index + 1] == 0x08) hasPush8 = true;
            if (tail[index] == 0x56) hasPushEsi = true;
            if (tail[index] == 0xE8) hasCall = true;
        }
        return hasPush8 && hasPushEsi && hasCall;
    }

    private static string DecodeUtf16Le(byte[] data)
    {
        if (data.Length % 2 != 0) throw new InvalidDataException("UTF-16LE 数据长度无效。");
        return Encoding.Unicode.GetString(data).TrimEnd('\0');
    }

    internal sealed class PeImage
    {
        private sealed record Section(
            uint VirtualAddress,
            uint VirtualSize,
            uint RawOffset,
            uint RawSize);

        private readonly byte[] _data;
        private readonly int _baseOffset;
        private readonly int _imageLength;
        private readonly List<Section> _sections;
        private readonly uint _resourceRva;
        private readonly uint _resourceSize;

        private PeImage(
            byte[] data,
            int baseOffset,
            int imageLength,
            ulong imageBase,
            ushort machine,
            ushort sectionCount,
            List<Section> sections,
            uint resourceRva,
            uint resourceSize)
        {
            _data = data;
            _baseOffset = baseOffset;
            _imageLength = imageLength;
            ImageBase = imageBase;
            Machine = machine;
            SectionCount = sectionCount;
            _sections = sections;
            _resourceRva = resourceRva;
            _resourceSize = resourceSize;
        }

        public ulong ImageBase { get; }
        public ushort Machine { get; }
        public ushort SectionCount { get; }
        public ReadOnlySpan<byte> Image => _data.AsSpan(_baseOffset, _imageLength);

        public static List<PeCandidate> FindCandidates(byte[] data)
        {
            var candidates = new List<PeCandidate>();
            int position = 0;
            while (position + 0x40 <= data.Length)
            {
                int relative = data.AsSpan(position).IndexOf((byte)'M');
                if (relative < 0) break;
                int at = position + relative;
                position = at + 2;
                if (at + 1 >= data.Length || data[at] != (byte)'M' || data[at + 1] != (byte)'Z')
                    continue;
                if (!TryRead(data, at, out PeImage? image) || image is null) continue;
                int markers = KirikiriMarkers.Count(marker =>
                    image.Image.IndexOf(Encoding.ASCII.GetBytes(marker)) >= 0);
                candidates.Add(new PeCandidate(
                    at,
                    image.Machine,
                    image.SectionCount,
                    image._resourceRva != 0 && image._resourceSize >= 16,
                    markers));
            }
            return candidates;
        }

        public static bool TryRead(byte[] data, int offset, out PeImage? image)
        {
            image = null;
            if (offset < 0 || offset + 0x40 > data.Length ||
                data[offset] != (byte)'M' || data[offset + 1] != (byte)'Z')
            {
                return false;
            }
            uint peRelative = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 0x3C, 4));
            if (peRelative > 0x20_0000 || offset + peRelative + 24 > data.Length) return false;
            int peOffset = checked(offset + (int)peRelative);
            if (!data.AsSpan(peOffset, 4).SequenceEqual("PE\0\0"u8)) return false;
            ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(peOffset + 4, 2));
            ushort sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(peOffset + 6, 2));
            ushort optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(peOffset + 20, 2));
            if (sectionCount is 0 or > 96) return false;
            int optional = peOffset + 24;
            if (optional + optionalSize > data.Length || optionalSize < 96) return false;
            ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(optional, 2));
            ulong imageBase;
            int dataDirectory;
            if (magic == 0x10B)
            {
                imageBase = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(optional + 28, 4));
                dataDirectory = optional + 96;
            }
            else if (magic == 0x20B)
            {
                imageBase = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(optional + 24, 8));
                dataDirectory = optional + 112;
            }
            else
            {
                return false;
            }
            if (dataDirectory + 24 > data.Length) return false;
            uint resourceRva = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(dataDirectory + 16, 4));
            uint resourceSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(dataDirectory + 20, 4));

            int sectionTable = checked(optional + optionalSize);
            if (sectionTable + sectionCount * 40 > data.Length) return false;
            var sections = new List<Section>(sectionCount);
            int mappedEnd = 0;
            for (int index = 0; index < sectionCount; index++)
            {
                int at = sectionTable + index * 40;
                uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 8, 4));
                uint virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 12, 4));
                uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 16, 4));
                uint rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 20, 4));
                long rawEnd = (long)rawOffset + rawSize;
                if (rawEnd > int.MaxValue || offset + rawEnd > data.Length) return false;
                sections.Add(new Section(virtualAddress, virtualSize, rawOffset, rawSize));
                mappedEnd = Math.Max(mappedEnd, (int)rawEnd);
            }

            int imageLength = Math.Min(data.Length - offset, Math.Max(mappedEnd, optional + optionalSize));
            if (imageLength <= 0) return false;
            image = new PeImage(
                data,
                offset,
                imageLength,
                imageBase,
                machine,
                sectionCount,
                sections,
                resourceRva,
                resourceSize);
            return true;
        }

        public bool TryReadRva(uint rva, int length, out byte[] bytes)
        {
            bytes = [];
            if (!TryRvaToLocalOffset(rva, out int localOffset)) return false;
            if (length < 0 || localOffset + length > _imageLength || localOffset + length > _data.Length - _baseOffset)
                return false;
            bytes = _data.AsSpan(_baseOffset + localOffset, length).ToArray();
            return true;
        }

        public bool TryLocalOffsetToRva(int localOffset, out uint rva)
        {
            rva = 0;
            foreach (Section section in _sections)
            {
                if (localOffset >= section.RawOffset &&
                    localOffset < (long)section.RawOffset + section.RawSize)
                {
                    rva = checked(section.VirtualAddress + (uint)(localOffset - section.RawOffset));
                    return true;
                }
            }
            return false;
        }

        public bool TryReadResource(uint typeId, string name, out byte[] bytes) =>
            TryFindResource(new ResourceKey(false, typeId, null), new ResourceKey(true, 0, name), out bytes);

        public bool TryReadResource(string type, uint nameId, out byte[] bytes) =>
            TryFindResource(new ResourceKey(true, 0, type), new ResourceKey(false, nameId, null), out bytes);

        private bool TryFindResource(ResourceKey type, ResourceKey name, out byte[] bytes)
        {
            bytes = [];
            if (_resourceRva == 0 || _resourceSize < 16 ||
                !TryRvaToLocalOffset(_resourceRva, out int resourceBase))
            {
                return false;
            }
            long resourceEnd = (long)resourceBase + _resourceSize;
            if (resourceEnd > _imageLength) resourceEnd = _imageLength;
            if (!TryReadDirectory(resourceBase, resourceEnd, 0, out var types)) return false;
            foreach (var typeEntry in types)
            {
                if (!typeEntry.IsDirectory || !typeEntry.Key.Matches(type)) continue;
                if (!TryReadDirectory(resourceBase, resourceEnd, typeEntry.Child, out var names)) continue;
                foreach (var nameEntry in names)
                {
                    if (!nameEntry.IsDirectory || !nameEntry.Key.Matches(name)) continue;
                    if (!TryReadDirectory(resourceBase, resourceEnd, nameEntry.Child, out var languages)) continue;
                    foreach (var language in languages)
                    {
                        if (language.IsDirectory) continue;
                        int dataEntry = resourceBase + language.Child;
                        if (dataEntry + 16 > resourceEnd) continue;
                        uint dataRva = BinaryPrimitives.ReadUInt32LittleEndian(
                            _data.AsSpan(_baseOffset + dataEntry, 4));
                        uint size = BinaryPrimitives.ReadUInt32LittleEndian(
                            _data.AsSpan(_baseOffset + dataEntry + 4, 4));
                        if (size == 0 || size > MaxResourceBytes) continue;
                        if (TryReadRva(dataRva, (int)size, out bytes)) return true;
                    }
                }
            }
            return false;
        }

        private bool TryReadDirectory(
            int resourceBase,
            long resourceEnd,
            int relativeDirectory,
            out List<ResourceEntry> entries)
        {
            entries = [];
            long directory = (long)resourceBase + relativeDirectory;
            if (directory < resourceBase || directory + 16 > resourceEnd) return false;
            int position = (int)directory;
            int named = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_baseOffset + position + 12, 2));
            int ids = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_baseOffset + position + 14, 2));
            int count = named + ids;
            if (count is < 0 or > 4096 || position + 16 + count * 8 > resourceEnd) return false;
            for (int index = 0; index < count; index++)
            {
                int entry = position + 16 + index * 8;
                uint nameRaw = BinaryPrimitives.ReadUInt32LittleEndian(
                    _data.AsSpan(_baseOffset + entry, 4));
                uint childRaw = BinaryPrimitives.ReadUInt32LittleEndian(
                    _data.AsSpan(_baseOffset + entry + 4, 4));
                ResourceKey key;
                if ((nameRaw & 0x80000000u) != 0)
                {
                    if (!TryReadResourceName(resourceBase, (int)(nameRaw & 0x7FFFFFFFu), resourceEnd, out string? value))
                        return false;
                    key = new ResourceKey(true, 0, value);
                }
                else
                {
                    key = new ResourceKey(false, nameRaw, null);
                }
                entries.Add(new ResourceEntry(
                    key,
                    (int)(childRaw & 0x7FFFFFFFu),
                    (childRaw & 0x80000000u) != 0));
            }
            return true;
        }

        private bool TryReadResourceName(int resourceBase, int relative, long resourceEnd, out string? value)
        {
            value = null;
            long at = (long)resourceBase + relative;
            if (at < resourceBase || at + 2 > resourceEnd) return false;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_baseOffset + (int)at, 2));
            if (at + 2 + length * 2L > resourceEnd) return false;
            value = Encoding.Unicode.GetString(
                _data,
                _baseOffset + (int)at + 2,
                length * 2).TrimEnd('\0');
            return true;
        }

        public static IReadOnlyList<uint> FindSaltCandidateRvas(PeImage pe)
        {
            var found = new HashSet<uint>();
            ReadOnlySpan<byte> image = pe.Image;
            for (int i = 0; i + 24 <= image.Length; i++)
            {
                if (image[i] != 0xC7 || image[i + 1] != 0x05) continue;
                uint saltVa = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(i + 6, 4));
                if (saltVa < pe.ImageBase) continue;
                uint rva = (uint)(saltVa - pe.ImageBase);
                if (!pe.IsMapped(rva, ResourceSaltBytes)) continue;
                int end = Math.Min(image.Length - 10, i + 64);
                for (int sizeAt = i + 10; sizeAt < end; sizeAt++)
                {
                    if (image[sizeAt] != 0xC7 || image[sizeAt + 1] != 0x05) continue;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(sizeAt + 6, 4)) != ResourceSaltBytes)
                        continue;
                    found.Add(rva);
                    break;
                }
            }

            for (int i = 0; i + 39 <= image.Length; i++)
            {
                if (image[i] != 0x83 || image[i + 1] != 0x3D ||
                    image[i + 6] != 0x00 || image[i + 7] != 0x0F || image[i + 8] != 0x86)
                {
                    continue;
                }
                int stores = image[i + 13] == 0x8B && image[i + 14] == 0x35 ? 19 : 13;
                if (i + stores + 20 > image.Length) continue;
                ReadOnlySpan<byte> pair = image.Slice(i + stores, 20);
                if (pair[0] != 0xC7 || pair[1] != 0x05 ||
                    pair[10] != 0xC7 || pair[11] != 0x05 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(pair[16..20]) != ResourceSaltBytes)
                {
                    continue;
                }
                uint saltVa = BinaryPrimitives.ReadUInt32LittleEndian(pair[6..10]);
                if (saltVa < pe.ImageBase) continue;
                uint rva = (uint)(saltVa - pe.ImageBase);
                if (pe.IsMapped(rva, ResourceSaltBytes)) found.Add(rva);
            }

            AddNeighborhoodSaltCandidates(pe, image, found);
            return found.Order().ToList();
        }

        private static void AddNeighborhoodSaltCandidates(
            PeImage pe,
            ReadOnlySpan<byte> image,
            HashSet<uint> found)
        {
            byte[] v2link = "V2Link\0\0"u8.ToArray();
            int cursor = 0;
            while (cursor < image.Length)
            {
                int at = image[cursor..].IndexOf(v2link);
                if (at < 0) break;
                int anchor = cursor + at;
                cursor = anchor + 1;
                int candidate = anchor - ResourceSaltBytes;
                if (candidate >= 0 && pe.TryLocalOffsetToRva(candidate, out uint rva) &&
                    pe.IsMapped(rva, ResourceSaltBytes))
                {
                    found.Add(rva);
                }
            }

            byte[] marker = "forcedataxp3\0"u8.ToArray();
            cursor = 0;
            while (cursor < image.Length)
            {
                int at = image[cursor..].IndexOf(marker);
                if (at < 0) break;
                int anchor = cursor + at;
                cursor = anchor + 1;
                int start = (anchor + marker.Length + 0xF) & ~0xF;
                int end = Math.Min(anchor + 0x100, image.Length - ResourceSaltBytes);
                for (int candidate = start; candidate <= end; candidate += 0x10)
                {
                    if (pe.TryLocalOffsetToRva(candidate, out uint rva) &&
                        pe.IsMapped(rva, ResourceSaltBytes))
                    {
                        found.Add(rva);
                    }
                }
            }
        }

        private bool IsMapped(uint rva, int length)
        {
            if (!TryRvaToLocalOffset(rva, out int localOffset)) return false;
            return localOffset >= 0 && localOffset + length <= _imageLength;
        }

        private bool TryRvaToLocalOffset(uint rva, out int localOffset)
        {
            localOffset = 0;
            foreach (Section section in _sections)
            {
                if (rva < section.VirtualAddress || rva >= (long)section.VirtualAddress + section.RawSize)
                    continue;
                localOffset = checked((int)(section.RawOffset + (rva - section.VirtualAddress)));
                return localOffset >= 0 && localOffset <= _imageLength;
            }
            return false;
        }

        private readonly record struct ResourceKey(bool IsString, uint Id, string? Name)
        {
            public bool Matches(ResourceKey other)
            {
                if (IsString != other.IsString) return false;
                return IsString
                    ? string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase)
                    : Id == other.Id;
            }
        }

        private sealed record ResourceEntry(ResourceKey Key, int Child, bool IsDirectory);
    }

    internal sealed record PeCandidate(
        int Offset,
        ushort Machine,
        ushort Sections,
        bool HasResources,
        int KirikiriMarkers);

    internal static class Tjs2StringPool
    {
        public static bool TryExtract(byte[] startup, out IReadOnlyList<string> strings)
        {
            strings = [];
            try
            {
                if (startup.Length < 28 || !startup.AsSpan().StartsWith("TJS2100\0"u8)) return false;
                uint declared = BinaryPrimitives.ReadUInt32LittleEndian(startup.AsSpan(8, 4));
                if (declared != startup.Length ||
                    !startup.AsSpan(12, 4).SequenceEqual("DATA"u8))
                {
                    return false;
                }
                uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(startup.AsSpan(16, 4));
                long dataEnd = 12L + dataSize;
                if (dataSize < 8 || dataEnd > startup.Length) return false;
                var reader = new PoolReader(startup.AsSpan(20, (int)dataEnd - 20));
                int bytes = reader.ReadCount();
                reader.Skip(bytes);
                reader.Align4();
                int shorts = reader.ReadCount();
                reader.Skip(checked(shorts * 2));
                if ((shorts & 1) != 0) reader.Skip(2);
                foreach (int width in new[] { 4, 8, 8 })
                {
                    int count = reader.ReadCount();
                    reader.Skip(checked(count * width));
                }
                int stringCount = reader.ReadCount();
                if (stringCount > reader.Length / 4) return false;
                var values = new List<string>(stringCount);
                for (int index = 0; index < stringCount; index++)
                {
                    int characters = reader.ReadCount();
                    byte[] raw = reader.ReadBytes(checked(characters * 2));
                    values.Add(Encoding.Unicode.GetString(raw));
                    if ((characters & 1) != 0) reader.Skip(2);
                }
                int octets = reader.ReadCount();
                for (int index = 0; index < octets; index++)
                {
                    int length = reader.ReadCount();
                    reader.Skip(length);
                    reader.Align4();
                }
                if (reader.Position != reader.Length) return false;
                strings = values;
                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException
                                           or OverflowException or IndexOutOfRangeException)
            {
                return false;
            }
        }

        private ref struct PoolReader
        {
            private readonly ReadOnlySpan<byte> _data;
            private int _position;

            public PoolReader(ReadOnlySpan<byte> data) => _data = data;

            public int Position => _position;
            public int Length => _data.Length;

            public int ReadCount()
            {
                uint value = BinaryPrimitives.ReadUInt32LittleEndian(ReadBytes(4));
                if (value > int.MaxValue) throw new InvalidDataException("TJS2 pool count overflow.");
                return (int)value;
            }

            public byte[] ReadBytes(int count)
            {
                if (count < 0 || _position + count > _data.Length)
                    throw new InvalidDataException("TJS2 constant pool truncated.");
                byte[] result = _data.Slice(_position, count).ToArray();
                _position += count;
                return result;
            }

            public void Skip(int count)
            {
                if (count < 0 || _position + count > _data.Length)
                    throw new InvalidDataException("TJS2 constant pool truncated.");
                _position += count;
            }

            public void Align4()
            {
                int aligned = (_position + 3) & ~3;
                if (aligned > _data.Length) throw new InvalidDataException("TJS2 aligned pool overflow.");
                _position = aligned;
            }
        }
    }

    internal static class BresResourceCrypto
    {
        public static byte[] Decrypt(byte[] input, string pathKey, ReadOnlySpan<byte> salt)
        {
            byte[] pathBytes = Encoding.Unicode.GetBytes(pathKey);
            var sha3 = new Sha3Digest(384);
            sha3.BlockUpdate(pathBytes, 0, pathBytes.Length);
            byte[] saltBytes = salt.ToArray();
            sha3.BlockUpdate(saltBytes, 0, saltBytes.Length);
            byte[] digest = new byte[48];
            sha3.DoFinal(digest, 0);

            uint[] baseState = new uint[16];
            baseState[0] = 0x61707865;
            baseState[1] = 0x3320646E;
            baseState[2] = 0x79622D32;
            baseState[3] = 0x6B206574;
            for (int index = 0; index < 8; index++)
                baseState[4 + index] = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(index * 4, 4));
            uint counterBase = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(40, 4));
            uint counterHigh = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(44, 4));
            baseState[14] = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(32, 4));
            baseState[15] = BinaryPrimitives.ReadUInt32LittleEndian(digest.AsSpan(36, 4));

            byte[] output = new byte[input.Length];
            Span<uint> state = stackalloc uint[16];
            Span<uint> working = stackalloc uint[16];
            Span<byte> block = stackalloc byte[64];
            for (int offset = 0, blockIndex = 0; offset < input.Length; offset += 64, blockIndex++)
            {
                baseState.AsSpan().CopyTo(state);
                state[12] = unchecked(counterBase ^ (uint)blockIndex);
                state[13] = counterHigh;
                state.CopyTo(working);
                for (int round = 0; round < 4; round++)
                {
                    QuarterRound(working, 0, 4, 8, 12);
                    QuarterRound(working, 1, 5, 9, 13);
                    QuarterRound(working, 2, 6, 10, 14);
                    QuarterRound(working, 3, 7, 11, 15);
                    QuarterRound(working, 0, 5, 10, 15);
                    QuarterRound(working, 1, 6, 11, 12);
                    QuarterRound(working, 2, 7, 8, 13);
                    QuarterRound(working, 3, 4, 9, 14);
                }
                for (int index = 0; index < 16; index++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(
                        block.Slice(index * 4, 4),
                        unchecked(working[index] + state[index]));
                }
                int count = Math.Min(64, input.Length - offset);
                for (int index = 0; index < count; index++)
                    output[offset + index] = (byte)(input[offset + index] ^ block[index]);
            }
            return output;
        }

        private static void QuarterRound(Span<uint> state, int a, int b, int c, int d)
        {
            state[a] = unchecked(state[a] + state[b]);
            state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 16);
            state[c] = unchecked(state[c] + state[d]);
            state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 12);
            state[a] = unchecked(state[a] + state[b]);
            state[d] = BitOperations.RotateLeft(state[d] ^ state[a], 8);
            state[c] = unchecked(state[c] + state[d]);
            state[b] = BitOperations.RotateLeft(state[b] ^ state[c], 7);
        }
    }
}
