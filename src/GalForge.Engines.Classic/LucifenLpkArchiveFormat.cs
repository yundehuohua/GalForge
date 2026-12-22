using System.Numerics;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT implementation of the Lucifen Easy Game System LPK1 archive format.
/// Supports default key folding, optional caller-supplied lpk_scheme overrides, and
/// automatic per-archive key derivation from companion SCRIPT.LPK (gameinit.sob).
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
        byte Flag);

    private sealed record LpkArchiveData(
        LpkSchemeConfig Scheme,
        bool IsEncrypted,
        bool WholeCrypt,
        uint EntryKey,
        byte[]? Prefix,
        List<LpkEntryRecord> Entries);

    private static readonly LpkSchemeConfig DefaultScheme =
        new(DefaultBaseKey1, DefaultBaseKey2, DefaultContentXor, DefaultRotatePattern);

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

            // 1. Direct open with configured scheme (and optional explicit fileKey).
            var archiveData = TryOpenCore(basename, source, scheme, scheme.ExplicitFileKey, context);
            if (archiveData is not null)
            {
                return Result<IArchiveSession>.Ok(new LpkSession(this, virtualName, source, archiveData));
            }

            // 2. For non-SCRIPT archives without an explicit file key, attempt companion SCRIPT.LPK -> gameinit.sob.
            if (upperFileName != "SCRIPT.LPK"
                && scheme.ExplicitFileKey is null
                && context.CompanionResolver is not null)
            {
                var companionKeys = await TryLoadCompanionKeysAsync(scheme, context).ConfigureAwait(false);
                if (companionKeys is not null && companionKeys.TryGetValue(upperFileName, out var derivedKey))
                {
                    archiveData = TryOpenCore(basename, source, scheme, derivedKey, context);
                    if (archiveData is not null)
                    {
                        return Result<IArchiveSession>.Ok(new LpkSession(this, virtualName, source, archiveData));
                    }
                }
            }

            throw LpkProtected(missing: !hasCustomScheme);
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

    private Exception LpkProtected(bool missing)
    {
        const string message =
            "无法使用默认参数或同目录 SCRIPT.LPK 自动打开此 LPK 封包。请确认同目录存在 SCRIPT.LPK，或在密钥页提供 lpk_scheme JSON 参数。";
        return new FormatFailure(
            missing ? DiagnosticCode.KeyRequired : DiagnosticCode.ProtectedResource,
            message,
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
        OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (source.Length < 13) return null;

        var (key1, key2) = DeriveKeys(basename, scheme, fileKey);
        uint code = source.ReadUInt32LE(4) ^ key2;
        long indexSize = code & 0xFFFFFFu;
        byte flags = (byte)(code >> 24);
        bool alignedOffset = (flags & 0x01) != 0;
        bool flag1 = (flags & 0x02) != 0;
        bool isEncrypted = (flags & 0x04) != 0;
        bool packedEntries = (flags & 0x08) != 0;
        bool wholeCrypt = (flags & 0x10) != 0;

        if (!flag1) return null;
        if (alignedOffset)
        {
            indexSize = (indexSize << 11) - 8;
        }

        // Wrong key material commonly produces huge random index sizes; return null so SCRIPT.LPK fallback can run.
        if (indexSize < 5 || indexSize > source.Length - 8 || indexSize > context.Limits.MaxIndexBytes || indexSize > Array.MaxLength)
        {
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
            context.CancellationToken);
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
        CancellationToken ct)
    {
        if (index.Length < 11) return null;

        int count = I32(index, 0);
        if (count <= 0 || count > maxEntryCount) return null;

        int pos = 4;
        int prefixLength = index[pos++];
        if (prefixLength > index.Length - pos) return null;

        byte[]? prefix = null;
        if (prefixLength > 0)
        {
            prefix = index.AsSpan(pos, prefixLength).ToArray();
            pos += prefixLength;
        }

        if (index.Length - pos < 5) return null;
        int indexWidth = index[pos++] != 0 ? 4 : 2;
        int letterTableLength = I32(index, pos);
        pos += 4;
        if (letterTableLength <= 0 || letterTableLength > index.Length - pos) return null;

        int trieStart = pos;
        int entriesOffset = trieStart + letterTableLength;
        if (entriesOffset >= index.Length) return null;

        int entrySize = packedEntries ? 13 : 9;
        int entriesArea = index.Length - entriesOffset;
        if (entriesArea / entrySize < count)
        {
            entrySize = entriesArea / count;
        }

        if (entrySize < 8 || (packedEntries && entrySize < 12)) return null;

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
            if (++visited > maxVisits) return null;

            var (cursor, remaining, nameLen) = stack.Pop();
            if (cursor < trieStart || entriesOffset - cursor < 1 + indexWidth) return null;

            byte nextLetter = index[cursor++];
            int nextOffset = indexWidth == 4 ? I32(index, cursor) : U16(index, cursor);
            cursor += indexWidth;

            if (remaining > 1)
            {
                stack.Push((cursor, remaining - 1, nameLen));
            }

            if (nextLetter != 0)
            {
                if (nameLen >= nameBuf.Length - 1) return null;
                nameBuf[nameLen] = nextLetter;

                long childOffset = (long)cursor + nextOffset;
                if (childOffset < trieStart || childOffset >= entriesOffset) return null;

                int childCount = index[(int)childOffset];
                if (childCount > 0)
                {
                    stack.Push(((int)childOffset + 1, childCount, nameLen + 1));
                }
            }
            else
            {
                if (nameLen < 1) return null;
                string entryName;
                try
                {
                    entryName = Sjis.GetString(nameBuf, 0, nameLen);
                }
                catch (DecoderFallbackException)
                {
                    return null;
                }

                if (string.IsNullOrWhiteSpace(entryName) || entryName.Any(char.IsControl))
                {
                    return null;
                }

                int entryNum = nextOffset;
                if (entryNum < 0) return null;
                long entryPos = (long)entriesOffset + (long)entrySize * entryNum;
                if (entryPos < entriesOffset || entryPos > index.Length - entrySize) return null;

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

                if (offset < 0 || size < 0 || offset > archiveLength - size) return null;
                if (entries.Count >= count) return null;

                entries.Add(new LpkEntryRecord(entryName, offset, size, unpacked, isPacked, flag));
            }
        }

        return entries.Count == count ? (prefix, entries) : null;
    }

    private static async ValueTask<Dictionary<string, LpkFileKey>?> TryLoadCompanionKeysAsync(
        LpkSchemeConfig scheme,
        OperationContext context)
    {
        var openResult = await context.CompanionResolver!.TryOpenCompanionAsync("SCRIPT.LPK", context).ConfigureAwait(false);
        if (!openResult.IsSuccess) return null;

        using var scriptSource = openResult.Value;
        if (scriptSource.Length < 13 || !Magic(scriptSource, "LPK1"u8)) return null;

        var scriptData = TryOpenCore("SCRIPT"u8.ToArray(), scriptSource, scheme, fileKey: null, context);
        if (scriptData is null) return null;

        var gameInitEntry = scriptData.Entries.FirstOrDefault(
            e => string.Equals(e.Path, "gameinit.sob", StringComparison.OrdinalIgnoreCase));
        if (gameInitEntry is null) return null;

        long totalSize = gameInitEntry.UnpackedSize + (gameInitEntry.Size > 0 ? scriptData.Prefix?.Length ?? 0 : 0);
        if (totalSize > context.Limits.MaxExtractionBytes || totalSize > context.Limits.MaxMemoryCacheBytes)
        {
            return null;
        }

        byte[] sob = ExtractEntry(scriptSource, scriptData, gameInitEntry, context);
        return ParseGameInit(sob);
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
            ["hasPrefix"] = (data.Prefix is { Length: > 0 }).ToString()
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
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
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
