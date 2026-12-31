using System.Numerics;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT implementation of the Lucifen Easy Game System LPK1 archive format.
/// Supports default key folding, optional caller-supplied lpk_scheme overrides, and
/// automatic per-archive key derivation from companion SCRIPT.LPK (gameinit.sob or
/// white04*.sob scripts paired with the game executable's GUID).
/// </summary>
public sealed class LucifenLpkArchiveFormat()
    : ClassicFormat("archive.lucifen.lpk", "Lucifen LPK Archive", "Lucifen", ".lpk"), IArchiveFormat
{
    private const uint DefaultBaseKey1 = 0xA5B9AC6Bu;
    private const uint DefaultBaseKey2 = 0x9A639DE5u;
    private const byte DefaultContentXor = 0x5D;
    private const uint DefaultRotatePattern = 0x31746285u;
    private const string SchemeKeyName = "lpk_scheme";

    private sealed record LpkSchemeConfig(
        uint BaseKey1,
        uint BaseKey2,
        byte ContentXor,
        uint RotatePattern,
        LpkFileKey? ExplicitFileKey = null);

    private readonly record struct LpkFileKey(uint Key1, uint Key2);

    private sealed record LpkEntryRecord(
        string Path,
        long Offset,
        long Size,
        long UnpackedSize,
        bool IsPacked,
        byte Flag,
        bool IsRangeValid);

    private sealed record LpkArchiveData(
        LpkSchemeConfig Scheme,
        bool IsEncrypted,
        bool WholeCrypt,
        uint EntryKey,
        byte[]? Prefix,
        List<LpkEntryRecord> Entries);

    private static readonly LpkSchemeConfig DefaultScheme =
        new(DefaultBaseKey1, DefaultBaseKey2, DefaultContentXor, DefaultRotatePattern);

    private static readonly Lazy<Dictionary<string, List<LpkFileKey>>> KnownAuxKeys = new(LoadKnownAuxKeys);

    private static Dictionary<string, List<LpkFileKey>> LoadKnownAuxKeys()
    {
        var map = new Dictionary<string, List<LpkFileKey>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = typeof(LucifenLpkArchiveFormat).Assembly
                .GetManifestResourceStream("GalForge.LucifenKnownKeys.json");
            if (stream is null) return map;
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            if (!doc.RootElement.TryGetProperty("games", out var games) ||
                games.ValueKind != JsonValueKind.Object)
            {
                return map;
            }

            foreach (var game in games.EnumerateObject())
            {
                if (game.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var file in game.Value.EnumerateObject())
                {
                    if (file.Value.ValueKind != JsonValueKind.Array || file.Value.GetArrayLength() < 2) continue;
                    if (!file.Value[0].TryGetUInt32(out uint key1) || !file.Value[1].TryGetUInt32(out uint key2))
                        continue;
                    if (!map.TryGetValue(file.Name, out var list))
                        map[file.Name] = list = [];
                    var pair = new LpkFileKey(key1, key2);
                    if (!list.Contains(pair)) list.Add(pair);
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException)
        {
            // A missing or malformed optional database must not block normal opening paths.
        }
        return map;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
        => Extension(name) && source.Length >= 8 && Magic(source, "LPK1"u8);

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Lucifen LPK signature.");

            string fileName = Path.GetFileName(virtualName);
            string upperFileName = fileName.ToUpperInvariant();
            string baseNameText = Path.GetFileNameWithoutExtension(upperFileName);
            Require(!string.IsNullOrEmpty(baseNameText), "Invalid Lucifen LPK filename.");
            byte[] basename = Sjis.GetBytes(baseNameText);

            string? rawSchemeJson = Key(context, SchemeKeyName);
            bool hasCustomScheme = rawSchemeJson is not null;
            LpkSchemeConfig scheme = rawSchemeJson is not null
                ? ParseScheme(rawSchemeJson, context.Limits)
                : DefaultScheme;
            string? companionFailure = null;

            // 1. Direct open with configured scheme (and optional explicit fileKey).
            var archiveData = TryOpenCore(basename, source, scheme, scheme.ExplicitFileKey, context, out _);
            if (archiveData is not null)
            {
                ReportInvalidEntryRanges(virtualName, archiveData, context);
                return Result<IArchiveSession>.Ok(new LpkSession(this, virtualName, source, archiveData));
            }

            // 2. For non-SCRIPT archives without an explicit file key, attempt companion SCRIPT.LPK -> gameinit.sob.
            if (upperFileName != "SCRIPT.LPK"
                && scheme.ExplicitFileKey is null
                && context.CompanionResolver is not null)
            {
                var companionKeys = await TryLoadCompanionKeysAsync(scheme, context).ConfigureAwait(false);
                if (companionKeys is null)
                {
                    companionFailure = "未能从同目录 SCRIPT.LPK 的 gameinit.sob 或 white*.sob 读取文件密钥映射。";
                }
                else if (!companionKeys.TryGetValue(upperFileName, out var derivedKeys) || derivedKeys.Count == 0)
                {
                    companionFailure = $"SCRIPT.LPK 脚本已解析 {companionKeys.Count} 条映射，但未找到 {upperFileName}。";
                }
                else
                {
                    string? openFailure = null;
                    foreach (var derivedKey in derivedKeys)
                    {
                        archiveData = TryOpenCore(basename, source, scheme, derivedKey, context, out openFailure);
                        if (archiveData is not null)
                        {
                            ReportInvalidEntryRanges(virtualName, archiveData, context);
                            return Result<IArchiveSession>.Ok(new LpkSession(this, virtualName, source, archiveData));
                        }
                    }

                    companionFailure = $"已找到 {upperFileName} 的脚本密钥候选（{derivedKeys.Count} 个），但均未能解析封包索引（{openFailure}）。";
                }
            }

            // 3. Built-in database of published per-title LPK auxiliary keys for titles whose
            //    gameinit.sob no longer embeds the key table (e.g. Ore-tachi ni Tsubasa wa Nai AfterStory).
            if (!hasCustomScheme && KnownAuxKeys.Value.TryGetValue(upperFileName, out var knownKeys))
            {
                foreach (var candidate in knownKeys)
                {
                    archiveData = TryOpenCore(basename, source, scheme, candidate, context, out _);
                    if (archiveData is null) continue;
                    ReportInvalidEntryRanges(virtualName, archiveData, context);
                    return Result<IArchiveSession>.Ok(new LpkSession(this, virtualName, source, archiveData));
                }
            }

            throw LpkProtected(missing: !hasCustomScheme, companionFailure);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private Exception LpkProtected(bool missing, string? detail = null)
    {
        const string message =
            "无法使用默认参数或同目录 SCRIPT.LPK 自动打开此 LPK 封包。请确认同目录存在 SCRIPT.LPK，或在密钥页提供 lpk_scheme JSON 参数。";
        return new FormatFailure(
            missing ? DiagnosticCode.KeyRequired : DiagnosticCode.ProtectedResource,
            detail is null ? message : $"{message} 自动识别诊断：{detail}",
            new ProtectionRequirement(
                FormatId,
                DisplayName,
                message,
                [
                    new ProtectionParameterSpec(
                        SchemeKeyName,
                        "Lucifen LPK Scheme JSON",
                        "JSON 对象，支持 baseKey1、baseKey2、contentXor、rotatePattern 及可选 fileKey1、fileKey2（数值或 0x 十六进制字符串）。")
                ]));
    }

    private LpkSchemeConfig ParseScheme(string json, ResourceLimits limits)
    {
        try
        {
            Size(json.Length, limits.MaxMetadataBytes);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 4
            });
            var root = doc.RootElement;
            Require(root.ValueKind == JsonValueKind.Object);

            uint baseKey1 = DefaultBaseKey1;
            uint baseKey2 = DefaultBaseKey2;
            byte contentXor = DefaultContentXor;
            uint rotatePattern = DefaultRotatePattern;
            uint? fileKey1 = null;
            uint? fileKey2 = null;

            foreach (var prop in root.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "baseKey1": baseKey1 = ParseUInt32(prop.Value); break;
                    case "baseKey2": baseKey2 = ParseUInt32(prop.Value); break;
                    case "contentXor":
                        uint x = ParseUInt32(prop.Value);
                        Require(x <= 0xFFu);
                        contentXor = (byte)x;
                        break;
                    case "rotatePattern": rotatePattern = ParseUInt32(prop.Value); break;
                    case "fileKey1": fileKey1 = ParseUInt32(prop.Value); break;
                    case "fileKey2": fileKey2 = ParseUInt32(prop.Value); break;
                    default: throw new InvalidDataException($"Unknown lpk_scheme property: {prop.Name}");
                }
            }

            Require((fileKey1.HasValue) == (fileKey2.HasValue), "fileKey1 and fileKey2 must be supplied together.");
            LpkFileKey? fk = fileKey1.HasValue ? new LpkFileKey(fileKey1.Value, fileKey2!.Value) : null;
            return new LpkSchemeConfig(baseKey1, baseKey2, contentXor, rotatePattern, fk);
        }
        catch (Exception e) when (BadInput(e) || e is InvalidOperationException)
        {
            throw LpkProtected(missing: false);
        }
    }

    private static uint ParseUInt32(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.GetUInt32();
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            string? text = value.GetString()?.Trim();
            Require(!string.IsNullOrEmpty(text));
            if (text!.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return Convert.ToUInt32(text[2..], 16);
            }

            return uint.TryParse(text, out uint dec) ? dec : Convert.ToUInt32(text, 16);
        }

        throw new InvalidDataException("Expected uint32 number or hex string.");
    }

    private static (uint Key1, uint Key2) DeriveKeys(byte[] basename, LpkSchemeConfig scheme, LpkFileKey? fileKey)
    {
        uint key1 = scheme.BaseKey1;
        uint key2 = scheme.BaseKey2;
        for (int b = 0, e = basename.Length - 1; e >= 0; ++b, --e)
        {
            key1 ^= basename[e];
            key2 ^= basename[b];
            key1 = BitOperations.RotateRight(key1, 7);
            key2 = BitOperations.RotateLeft(key2, 7);
        }

        if (fileKey is { } fk)
        {
            key1 ^= fk.Key1;
            key2 ^= fk.Key2;
        }

        return (key1, key2);
    }

    private static void DecryptContent(byte[] data, byte contentXor)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte v = (byte)(data[i] ^ contentXor);
            // 8-bit nibble rotation (matches GARbro RotByteR(v, 4)).
            data[i] = (byte)((v >> 4) | (v << 4));
        }
    }

    private static void DecryptEntry(byte[] data, int length, uint key, uint rotatePattern)
    {
        uint pattern = rotatePattern;
        int words = length / 4;
        for (int i = 0; i < words; i++)
        {
            int pos = i * 4;
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), value);
            pattern = BitOperations.RotateRight(pattern, 4);
            key = BitOperations.RotateLeft(key, (int)pattern);
        }
    }

    private static void DecryptIndex(byte[] data, int length, uint key, uint rotatePattern)
    {
        uint pattern = rotatePattern;
        int words = length / 4;
        for (int i = 0; i < words; i++)
        {
            int pos = i * 4;
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos, 4), value);
            // Opposite rotation directions relative to DecryptEntry.
            pattern = BitOperations.RotateLeft(pattern, 4);
            key = BitOperations.RotateRight(key, (int)pattern);
        }
    }

    private static LpkArchiveData? TryOpenCore(
        byte[] basename,
        IBinarySource source,
        LpkSchemeConfig scheme,
        LpkFileKey? fileKey,
        OperationContext context,
        out string? failure)
    {
        failure = null;
        context.CancellationToken.ThrowIfCancellationRequested();
        if (source.Length < 13)
        {
            failure = "文件过短";
            return null;
        }

        var (key1, key2) = DeriveKeys(basename, scheme, fileKey);
        uint code = source.ReadUInt32LE(4) ^ key2;
        long indexSize = code & 0xFFFFFFu;
        byte flags = (byte)(code >> 24);
        bool alignedOffset = (flags & 0x01) != 0;
        bool flag1 = (flags & 0x02) != 0;
        bool isEncrypted = (flags & 0x04) != 0;
        bool packedEntries = (flags & 0x08) != 0;
        bool wholeCrypt = (flags & 0x10) != 0;

        if (!flag1)
        {
            failure = "索引标志无效";
            return null;
        }
        if (alignedOffset)
        {
            indexSize = (indexSize << 11) - 8;
        }

        // Wrong key material commonly produces huge random index sizes; return null so SCRIPT.LPK fallback can run.
        if (indexSize < 5 || indexSize > source.Length - 8 || indexSize > context.Limits.MaxIndexBytes || indexSize > Array.MaxLength)
        {
            failure = "索引长度超出有效范围";
            return null;
        }

        byte[] index = source.ReadBytesAt(8, (int)indexSize);
        DecryptIndex(index, index.Length, key2, scheme.RotatePattern);

        var parsed = TryReadIndex(
            index,
            source.Length,
            alignedOffset,
            packedEntries,
            context.Limits.MaxEntryCount,
            context.CancellationToken,
            out failure);
        if (parsed is null)
        {
            return null;
        }

        if (wholeCrypt && basename.AsSpan().SequenceEqual("PATCH"u8))
        {
            wholeCrypt = false;
        }

        return new LpkArchiveData(scheme, isEncrypted, wholeCrypt, key1, parsed.Value.Prefix, parsed.Value.Entries);
    }

    private static (byte[]? Prefix, List<LpkEntryRecord> Entries)? TryReadIndex(
        byte[] index,
        long archiveLength,
        bool alignedOffset,
        bool packedEntries,
        int maxEntryCount,
        CancellationToken ct,
        out string? failure)
    {
        failure = "解密后的索引结构无效";
        if (index.Length < 11)
        {
            failure = "解密后的索引过短";
            return null;
        }

        int count = I32(index, 0);
        if (count <= 0 || count > maxEntryCount)
        {
            failure = "索引声明的条目数无效";
            return null;
        }

        int pos = 4;
        int prefixLength = index[pos++];
        if (prefixLength > index.Length - pos)
        {
            failure = "索引前缀长度无效";
            return null;
        }

        byte[]? prefix = null;
        if (prefixLength > 0)
        {
            prefix = index.AsSpan(pos, prefixLength).ToArray();
            pos += prefixLength;
        }

        if (index.Length - pos < 5)
        {
            failure = "索引元数据不完整";
            return null;
        }
        int indexWidth = index[pos++] != 0 ? 4 : 2;
        int letterTableLength = I32(index, pos);
        pos += 4;
        if (letterTableLength <= 0 || letterTableLength > index.Length - pos)
        {
            failure = "索引字典长度无效";
            return null;
        }

        int trieStart = pos;
        int entriesOffset = trieStart + letterTableLength;
        if (entriesOffset >= index.Length)
        {
            failure = "索引条目区缺失";
            return null;
        }

        int entrySize = packedEntries ? 13 : 9;
        int entriesArea = index.Length - entriesOffset;
        if (entriesArea / entrySize < count)
        {
            entrySize = entriesArea / count;
        }

        if (entrySize < 8 || (packedEntries && entrySize < 12))
        {
            failure = "索引条目结构过短";
            return null;
        }

        var entries = new List<LpkEntryRecord>(Math.Min(count, 4096));
        var nameBuf = new byte[260];
        var stack = new Stack<(int Cursor, int Remaining, int NameLen)>();

        long maxVisits = Math.Min(Math.Max((long)maxEntryCount * 16L, 65_536L), 4_000_000L);
        long visited = 0;

        int rootCount = index[trieStart];
        if (rootCount > 0)
        {
            stack.Push((trieStart + 1, rootCount, 0));
        }

        while (stack.Count > 0)
        {
            if ((visited & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            if (++visited > maxVisits)
            {
                failure = "索引字典遍历超限";
                return null;
            }

            var (cursor, remaining, nameLen) = stack.Pop();
            if (cursor < trieStart || entriesOffset - cursor < 1 + indexWidth)
            {
                failure = "索引字典游标越界";
                return null;
            }

            byte nextLetter = index[cursor++];
            int nextOffset = indexWidth == 4 ? I32(index, cursor) : U16(index, cursor);
            cursor += indexWidth;

            if (remaining > 1)
            {
                stack.Push((cursor, remaining - 1, nameLen));
            }

            if (nextLetter != 0)
            {
                if (nameLen >= nameBuf.Length - 1)
                {
                    failure = "索引文件名过长";
                    return null;
                }
                nameBuf[nameLen] = nextLetter;

                long childOffset = (long)cursor + nextOffset;
                if (childOffset < trieStart || childOffset >= entriesOffset)
                {
                    failure = "索引字典子节点偏移无效";
                    return null;
                }

                int childCount = index[(int)childOffset];
                if (childCount > 0)
                {
                    stack.Push(((int)childOffset + 1, childCount, nameLen + 1));
                }
            }
            else
            {
                if (nameLen < 1)
                {
                    failure = "索引中存在空文件名";
                    return null;
                }
                string entryName;
                try
                {
                    entryName = Sjis.GetString(nameBuf, 0, nameLen);
                }
                catch (DecoderFallbackException)
                {
                    failure = "索引文件名编码无效";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(entryName) || entryName.Any(char.IsControl))
                {
                    failure = "索引文件名内容无效";
                    return null;
                }

                int entryNum = nextOffset;
                if (entryNum < 0)
                {
                    failure = "索引条目编号无效";
                    return null;
                }
                long entryPos = (long)entriesOffset + (long)entrySize * entryNum;
                if (entryPos < entriesOffset || entryPos > index.Length - entrySize)
                {
                    failure = "索引条目位置无效";
                    return null;
                }

                int p = (int)entryPos;
                byte flag = 0;
                if ((entrySize & 1) != 0)
                {
                    flag = index[p++];
                }

                long offset = U32(index, p);
                if (alignedOffset) offset <<= 11;
                long size = U32(index, p + 4);
                bool isPacked = false;
                long unpacked = size;
                if (packedEntries)
                {
                    uint declaredUnpacked = U32(index, p + 8);
                    if (declaredUnpacked != 0)
                    {
                        isPacked = true;
                        unpacked = declaredUnpacked;
                    }
                }

                if (entries.Count >= count)
                {
                    failure = "索引字典条目数超出声明值";
                    return null;
                }

                bool isRangeValid = offset >= 0 && size >= 0 && offset <= archiveLength - size;
                entries.Add(new LpkEntryRecord(entryName, offset, size, unpacked, isPacked, flag, isRangeValid));
            }
        }

        if (entries.Count != count)
        {
            failure = $"索引声明 {count} 项，字典仅解析出 {entries.Count} 项";
            return null;
        }
        failure = null;
        return (prefix, entries);
    }

    private static async ValueTask<Dictionary<string, List<LpkFileKey>>?> TryLoadCompanionKeysAsync(
        LpkSchemeConfig scheme,
        OperationContext context)
    {
        var resolver = context.CompanionResolver!;
        var openResult = await resolver.TryOpenCompanionAsync("SCRIPT.LPK", context).ConfigureAwait(false);
        if (!openResult.IsSuccess) return null;

        using var scriptSource = openResult.Value;
        if (scriptSource.Length < 13 || !Magic(scriptSource, "LPK1"u8)) return null;

        var scriptData = TryOpenCore("SCRIPT"u8.ToArray(), scriptSource, scheme, fileKey: null, context, out _);
        if (scriptData is null) return null;

        var result = new Dictionary<string, List<LpkFileKey>>(StringComparer.OrdinalIgnoreCase);

        var gameInitEntry = scriptData.Entries.FirstOrDefault(
            e => string.Equals(e.Path, "gameinit.sob", StringComparison.OrdinalIgnoreCase));
        if (gameInitEntry is not null)
        {
            byte[]? gameInit = TryExtractScriptEntry(scriptSource, scriptData, gameInitEntry, context);
            if (gameInit is not null)
            {
                var keys = ParseGameInit(gameInit);
                if (keys is not null)
                {
                    foreach (var pair in keys)
                    {
                        AddKeyCandidate(result, pair.Key, pair.Value);
                    }
                }
            }
        }

        var whiteEntries = scriptData.Entries
            .Where(e => e.Path.EndsWith(".sob", StringComparison.OrdinalIgnoreCase))
            .Where(e =>
            {
                string stem = Path.GetFileNameWithoutExtension(e.Path);
                return stem.StartsWith("white", StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
        if (whiteEntries.Length > 0)
        {
            var guids = await CollectCompanionGuidsAsync(resolver, context).ConfigureAwait(false);
            if (guids.Count > 0)
            {
                foreach (var entry in whiteEntries)
                {
                    byte[]? sob = TryExtractScriptEntry(scriptSource, scriptData, entry, context);
                    if (sob is not null)
                    {
                        ParseWhiteScriptKeys(sob, guids, result);
                    }
                }
            }
        }

        return result.Count > 0 ? result : null;
    }

    private static byte[]? TryExtractScriptEntry(
        IBinarySource scriptSource,
        LpkArchiveData scriptData,
        LpkEntryRecord entry,
        OperationContext context)
    {
        long totalSize = entry.UnpackedSize + (entry.Size > 0 ? scriptData.Prefix?.Length ?? 0 : 0);
        if (totalSize > context.Limits.MaxExtractionBytes || totalSize > context.Limits.MaxMemoryCacheBytes)
        {
            return null;
        }

        try
        {
            return ExtractEntry(scriptSource, scriptData, entry, context);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return null;
        }
    }

    private static void AddKeyCandidate(
        Dictionary<string, List<LpkFileKey>> result,
        string archiveName,
        LpkFileKey key)
    {
        if (!result.TryGetValue(archiveName, out var list))
        {
            result[archiveName] = list = [];
        }
        if (!list.Contains(key)) list.Add(key);
    }

    /// <summary>
    /// Newer Lucifen titles ship a white04*.sob bootstrap whose key blob is XOR-masked with
    /// 4-byte slices of the game's GUID string (present in the game executable).
    /// </summary>
    private static async ValueTask<List<string>> CollectCompanionGuidsAsync(
        ICompanionResolver resolver,
        OperationContext context)
    {
        var guids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        IReadOnlyList<string> names;
        try
        {
            names = await resolver.ListSiblingsAsync(string.Empty, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return guids;
        }

        var candidates = names
            .Where(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Concat(names.Where(n => n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(32);

        foreach (string name in candidates)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var open = await resolver.TryOpenCompanionAsync(name, context).ConfigureAwait(false);
            if (!open.IsSuccess) continue;

            using var source = open.Value;
            if (source.Length <= 0 || source.Length > 64L * 1024 * 1024) continue;
            int readLength = (int)Math.Min(source.Length, 16L * 1024 * 1024);
            byte[] data;
            try
            {
                data = Bytes(source, 0, readLength, readLength, context.CancellationToken);
            }
            catch (Exception e) when (BadInput(e) || e is IOException)
            {
                continue;
            }

            ScanGuidStrings(data, guids, seen);
            if (guids.Count >= 16) break;
        }

        return guids;
    }

    private static void ScanGuidStrings(byte[] data, List<string> guids, HashSet<string> seen)
    {
        // {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}
        const int GuidLength = 38;
        for (int i = 0; i + GuidLength <= data.Length; i++)
        {
            if (data[i] != (byte)'{' || data[i + 37] != (byte)'}') continue;

            bool valid = true;
            for (int j = 1; j < 37; j++)
            {
                bool dash = j is 9 or 14 or 19 or 24;
                byte c = data[i + j];
                if (dash ? c != (byte)'-' : !IsHexAscii(c))
                {
                    valid = false;
                    break;
                }
            }
            if (!valid) continue;

            string raw = Encoding.ASCII.GetString(data, i, GuidLength);
            AddGuid(raw, guids, seen);
            AddGuid(raw.ToUpperInvariant(), guids, seen);
            if (guids.Count >= 16) return;
        }
    }

    private static void AddGuid(string guid, List<string> guids, HashSet<string> seen)
    {
        if (seen.Add(guid)) guids.Add(guid);
    }

    private static bool IsHexAscii(byte c)
        => (c >= (byte)'0' && c <= (byte)'9')
           || (c >= (byte)'A' && c <= (byte)'F')
           || (c >= (byte)'a' && c <= (byte)'f');

    private static bool TryGuidChunk(string guid, int chunkIndex, out uint value)
    {
        value = 0;
        if (guid.Length < 38 || chunkIndex < 0) return false;
        int offset = chunkIndex * 4;
        if (offset + 4 > guid.Length) return false;
        for (int i = 0; i < 4; i++)
        {
            if (guid[offset + i] > 0x7F) return false;
        }
        value = (uint)(guid[offset] | (guid[offset + 1] << 8) | (guid[offset + 2] << 16) | (guid[offset + 3] << 24));
        return true;
    }

    private static void ParseWhiteScriptKeys(
        byte[] sob,
        IReadOnlyList<string> guids,
        Dictionary<string, List<LpkFileKey>> result)
    {
        if (sob.Length < 24 || !sob.AsSpan(0, 4).SequenceEqual("SOB0"u8)) return;

        long relocSize = U32(sob, 4);
        long afterReloc = 8 + relocSize;
        if (relocSize < 8 || afterReloc > sob.Length - 8) return;

        uint imageSizeU = U32(sob, (int)afterReloc + 4);
        long imageStart = afterReloc + 8;
        if (imageSizeU < 32 || imageSizeU > 8 * 1024 * 1024 || imageStart + imageSizeU > sob.Length) return;
        int imageSize = (int)imageSizeU;

        // Parse SOB0 relocation table: 5 sections, each count followed by (offset, operand) pairs.
        var imageRelocations = new Dictionary<int, int>();
        long p = 8;
        for (int kind = 0; kind < 5; kind++)
        {
            if (p + 4 > afterReloc) return;
            uint count = U32(sob, (int)p);
            p += 4;
            if ((long)count * 8 > afterReloc - p) return;
            for (uint i = 0; i < count; i++)
            {
                int offset = (int)U32(sob, (int)p);
                int operand = (int)U32(sob, (int)p + 4);
                p += 8;
                if (kind == 4 && offset >= 0 && offset + 4 <= imageSize)
                {
                    imageRelocations[offset] = operand;
                }
            }
        }

        var image = sob.AsSpan((int)imageStart, imageSize);
        int marker = image.IndexOf(".lpk\0"u8);
        if (marker < 0) return;

        int cur = marker + 5;
        var names = new List<string>();
        var nameOffsets = new List<int>();
        while (cur < imageSize && names.Count < 16)
        {
            int zero = image[cur..].IndexOf((byte)0);
            if (zero <= 0 || zero > 16) break;
            bool valid = true;
            for (int j = 0; j < zero; j++)
            {
                byte c = image[cur + j];
                if (!((c >= (byte)'a' && c <= (byte)'z')
                      || (c >= (byte)'A' && c <= (byte)'Z')
                      || (c >= (byte)'0' && c <= (byte)'9')
                      || c == (byte)'_'))
                {
                    valid = false;
                    break;
                }
            }
            if (!valid) break;
            nameOffsets.Add(cur);
            names.Add(Encoding.ASCII.GetString(image.Slice(cur, zero)).ToUpperInvariant());
            cur += zero + 1;
        }
        if (names.Count < 2) return;

        // The relocated pointer slots immediately after the string table point back to each name in reverse order.
        for (int i = 0; i < names.Count; i++)
        {
            if (!imageRelocations.TryGetValue(cur + 4 * i, out int target)) return;
            if (target != nameOffsets[names.Count - 1 - i]) return;
        }

        int blobStart = cur + 4 * names.Count;
        int blobLength = 8 * names.Count;
        if (blobStart < 0 || blobStart + blobLength > imageSize) return;

        int[] slotChunk1 = [3, 2, 7, 0, 3, 2, 7];
        int[] slotChunk2 = [1, 8, 5, 6, 1, 8, 5];
        for (int i = 0; i < names.Count; i++)
        {
            string name = names[names.Count - 1 - i];
            (int chunk1, int chunk2) = name switch
            {
                "SYS" or "SE" => (3, 1),
                "CHR" or "VOICE" => (2, 8),
                "PIC" or "DATA" => (7, 5),
                "BGM" => (0, 6),
                _ when i < slotChunk1.Length => (slotChunk1[i], slotChunk2[i]),
                _ => (-1, -1)
            };
            if (chunk1 < 0) continue;

            uint raw1 = U32(image, blobStart + 8 * i);
            uint raw2 = U32(image, blobStart + 8 * i + 4);
            string archiveName = name + ".LPK";
            foreach (string guid in guids)
            {
                if (!TryGuidChunk(guid, chunk1, out uint mask1) ||
                    !TryGuidChunk(guid, chunk2, out uint mask2))
                {
                    continue;
                }
                AddKeyCandidate(result, archiveName, new LpkFileKey(raw1 ^ mask1, raw2 ^ mask2));
            }
        }
    }

    private static void ReportInvalidEntryRanges(
        string archiveName,
        LpkArchiveData archive,
        OperationContext context)
    {
        var invalidEntries = archive.Entries.Where(entry => !entry.IsRangeValid).ToArray();
        if (invalidEntries.Length == 0) return;

        string sampleNames = string.Join(", ", invalidEntries.Take(3).Select(entry => entry.Path));
        if (invalidEntries.Length > 3) sampleNames += ", …";
        context.Diagnostics.Report(DiagnosticMessage.Warn(
            DiagnosticCode.MalformedData,
            $"LPK 索引中有 {invalidEntries.Length} 个条目的数据范围超出封包边界，已标记为不可提取：{sampleNames}",
            archiveName));
    }

    private static Dictionary<string, LpkFileKey>? ParseGameInit(byte[] sob)
    {
        if (sob.Length < 16 || !sob.AsSpan(0, 4).SequenceEqual("SOB0"u8)) return null;

        long offset = (long)I32(sob, 4) + 8;
        if (offset <= 0 || offset > sob.Length - 8) return null;

        long indexLen = U32(sob, (int)offset);
        if (indexLen < 29 * 4 || offset + 8 + indexLen > sob.Length) return null;

        long wordBase = offset + 8;
        long wordCount = indexLen / 4;
        long lastIdx = wordCount - 28;
        var result = new Dictionary<string, LpkFileKey>(StringComparer.OrdinalIgnoreCase);

        for (long i = 0; i < lastIdx; i++)
        {
            int bp = (int)(wordBase + i * 4);
            if (bp > sob.Length - 29 * 4) break;

            if (U32(sob, bp + 0 * 4) == 0x28u
                && U32(sob, bp + 1 * 4) == 0u
                && U32(sob, bp + 2 * 4) != 0u
                && U32(sob, bp + 3 * 4) == 8u
                && U32(sob, bp + 4 * 4) == 1u
                && U32(sob, bp + 5 * 4) == 8u
                && U32(sob, bp + 6 * 4) == 1u
                && U32(sob, bp + 7 * 4) == 8u
                && U32(sob, bp + 8 * 4) != 0u
                && U32(sob, bp + 9 * 4) == 8u
                && U32(sob, bp + 10 * 4) != 0u
                && U32(sob, bp + 11 * 4) == 5u
                && U32(sob, bp + 17 * 4) == 0x28u
                && U32(sob, bp + 18 * 4) == 0u
                && U32(sob, bp + 19 * 4) != 0u
                && U32(sob, bp + 20 * 4) == 8u
                && U32(sob, bp + 21 * 4) != 0u
                && U32(sob, bp + 22 * 4) == 8u
                && U32(sob, bp + 23 * 4) == 0xFFFFFFFFu
                && U32(sob, bp + 24 * 4) == 8u
                && U32(sob, bp + 25 * 4) == 1u
                && U32(sob, bp + 26 * 4) == 8u
                && U32(sob, bp + 27 * 4) == 1u
                && U32(sob, bp + 28 * 4) == 5u)
            {
                long nameIdx = bp + (long)U32(sob, bp + 21 * 4) - U32(sob, bp + 2 * 4) + 0x34;
                if (nameIdx < 0 || nameIdx >= sob.Length) continue;

                int maxLen = (int)Math.Min(260, sob.Length - nameIdx);
                var span = sob.AsSpan((int)nameIdx, maxLen);
                int zero = span.IndexOf((byte)0);
                if (zero <= 0) continue;

                string archiveName;
                try
                {
                    archiveName = Sjis.GetString(span[..zero]).ToUpperInvariant();
                }
                catch (DecoderFallbackException)
                {
                    continue;
                }

                result[archiveName] = new LpkFileKey(U32(sob, bp + 8 * 4), U32(sob, bp + 10 * 4));
                i += 0x21; // Loop increments by 1 => net +0x22.
            }
        }

        return result.Count > 0 ? result : null;
    }

    private static byte[] ExtractEntry(
        IBinarySource source,
        LpkArchiveData archive,
        LpkEntryRecord entry,
        OperationContext context)
    {
        if (entry.Size == 0) return [];

        long max = Math.Min(context.Limits.MaxExtractionBytes, context.Limits.MaxMemoryCacheBytes);
        int unpackedSize = Size(entry.UnpackedSize, max);
        int prefixLength = archive.Prefix?.Length ?? 0;
        Size((long)unpackedSize + prefixLength, max);

        byte[] data = Bytes(source, entry.Offset, entry.Size, max);
        if (entry.IsPacked)
        {
            data = DecompressLzss(data, unpackedSize, context.CancellationToken);
        }
        else
        {
            Require(data.Length == unpackedSize, "LPK entry size mismatch.");
        }

        if (archive.WholeCrypt)
        {
            DecryptContent(data, archive.Scheme.ContentXor);
        }

        if (archive.IsEncrypted && data.Length > 0)
        {
            DecryptEntry(data, Math.Min(data.Length, 0x100), archive.EntryKey, archive.Scheme.RotatePattern);
        }

        if (prefixLength == 0) return data;

        var combined = new byte[prefixLength + data.Length];
        archive.Prefix!.CopyTo(combined, 0);
        data.CopyTo(combined, prefixLength);
        return combined;
    }

    private static byte[] DecompressLzss(byte[] input, int unpackedSize, CancellationToken ct)
    {
        const int frameSize = 0x1000;
        const int frameMask = 0x0FFF;
        var frame = new byte[frameSize];
        int framePos = 0x0FEE;
        var output = new byte[unpackedSize];

        int src = 0, dst = 0, bits = 2;
        while (dst < unpackedSize)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            bits >>= 1;
            if (bits == 1)
            {
                if (src >= input.Length) break;
                bits = input[src++] | 0x100;
            }

            if ((bits & 1) != 0)
            {
                if (src >= input.Length) break;
                byte literal = input[src++];
                output[dst++] = literal;
                frame[framePos] = literal;
                framePos = (framePos + 1) & frameMask;
            }
            else
            {
                if (src + 1 >= input.Length) break;
                int lo = input[src++];
                int hi = input[src++];
                int offset = ((hi & 0xF0) << 4) | lo;
                int count = Math.Min(3 + (hi & 0x0F), unpackedSize - dst);
                for (int i = 0; i < count; i++)
                {
                    byte v = frame[offset];
                    offset = (offset + 1) & frameMask;
                    output[dst++] = v;
                    frame[framePos] = v;
                    framePos = (framePos + 1) & frameMask;
                }
            }
        }

        Require(dst == unpackedSize, "Truncated LZSS stream in Lucifen LPK entry.");
        return output;
    }

    private sealed class LpkSession(
        LucifenLpkArchiveFormat format,
        string name,
        IBinarySource source,
        LpkArchiveData data) : IArchiveSession
    {
        private int _disposed;

        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => name;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["encrypted"] = data.IsEncrypted.ToString(),
            ["wholeCrypt"] = data.WholeCrypt.ToString(),
            ["hasPrefix"] = (data.Prefix is { Length: > 0 }).ToString(),
            ["unreadableEntryCount"] = data.Entries.Count(entry => !entry.IsRangeValid).ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            int prefixLen = data.Prefix?.Length ?? 0;
            for (int i = 0; i < data.Entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var entry = data.Entries[i];
                long unpacked = entry.Size == 0 ? 0 : checked(entry.UnpackedSize + prefixLen);
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    entry.Path,
                    entry.Path.Replace('\\', '/'),
                    entry.Size,
                    unpacked,
                    entry.IsRangeValid
                        ? ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess
                        : ArchiveEntryCapabilities.None,
                    Metadata: entry.IsRangeValid
                        ? null
                            : new Dictionary<string, string> { ["unavailableReason"] = "条目数据范围超出封包边界，无法预览或提取。" });
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < data.Entries.Count);
                var entry = data.Entries[(int)entryId.Value];
                if (!entry.IsRangeValid)
                {
                    return ValueTask.FromResult(Result<IBinarySource>.Fail(
                        DiagnosticCode.MalformedData,
                        $"LPK entry '{entry.Path}' extends beyond archive bounds and cannot be extracted.",
                        name));
                }
                long prefixLen = entry.Size == 0 ? 0 : data.Prefix?.Length ?? 0;
                if (checked(entry.UnpackedSize + prefixLen) > context.Limits.MaxExtractionBytes)
                {
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                }

                byte[] bytes = ExtractEntry(source, data, entry, context);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(bytes)));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, name));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync()
            => Interlocked.Exchange(ref _disposed, 1) == 0 ? source.DisposeAsync() : ValueTask.CompletedTask;
    }
}
