namespace GalForge.Engines.Classic;

/// <summary>Receives the concatenated, inflated file and its XP3 adlr value.</summary>
public interface IXp3Transform
{
    void Apply(Span<byte> file, uint checksum);
}

/// <summary>
/// Optional streaming counterpart to <see cref="IXp3Transform"/> for position-addressable
/// transforms that can decode arbitrary chunks of a file without holding it in memory.
/// </summary>
internal interface IXp3StreamingTransform
{
    void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum);
}

public sealed class Xp3ArchiveFormat(IXp3Transform? transform = null)
    : ClassicArchive("archive.xp3", "Kirikiri XP3", "Kirikiri", ".xp3")
{
    private sealed record Segment(long Offset, long Size, long Raw, bool Compressed);
    private sealed record FileInfo(string Name, bool Protected, uint? Hash, List<Segment> Parts,
        long Packed, long Raw, Dictionary<string, string> Attributes, ulong? Hxv4Id = null);
    private sealed record YuzNameSection(long Offset, uint UnpackedSize, uint PackedSize);
    private sealed record ParsedIndex(
        List<FileInfo> Files,
        Dictionary<uint, List<string>> Aliases,
        Dictionary<string, YuzNameSection> YuzNameSections,
        bool SawCustomProtectionChunk,
        bool SawYuzuCryptChunk,
        int SkippedFileEntries,
        Xp3Hxv4Descriptor? Hxv4,
        byte[]? Hxv4Payload);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("XP3\r"u8) with { MinLength = 19 };

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 19 && limits.MaxProbeBytes >= 11 && Magic(s, [88, 80, 51, 13, 10, 32, 10, 26, 139, 103, 1]);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        ParsedIndex parsed = ParseIndex(s, c.Limits, c.CancellationToken);
        var resolvedFiles = ResolveFiles(parsed);
        if (resolvedFiles.Count == 0 &&
            (parsed.SawCustomProtectionChunk || parsed.SkippedFileEntries > 0))
        {
            throw Protected(true, "xp3_xor_key", "xp3_cxdec_scheme");
        }

        IXp3Transform? selected = transform;
        bool callerSuppliedKey = Key(c, "xp3_xor_key") is not null ||
                                 Key(c, "xp3_cxdec_scheme") is not null;
        if (selected is null && callerSuppliedKey && parsed.Hxv4 is not null)
            selected = FromKeys(c);

        Dictionary<uint, string>? hxv4Names = null;
        if (parsed.Hxv4 is not null && parsed.Hxv4Payload is not null &&
            selected is Hxv4SchemeTransform hxv4Transform)
        {
            try
            {
                hxv4Names = Hxv4NameRecovery.Recover(
                    BuildHxv4Entries(s, parsed, c),
                    parsed.Hxv4,
                    parsed.Hxv4Payload,
                    hxv4Transform,
                    name,
                    c);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (BadInput(ex) || ex is IOException
                                           or System.Security.Cryptography.CryptographicException
                                           or FormatFailure)
            {
            }
        }

        bool hasFlagProtectedNonEmpty = resolvedFiles.Any(item => item.File.Protected && item.File.Raw > 0);
        bool hasAdlerNonEmpty = resolvedFiles.Any(item =>
            item.File.Hash is uint hash && hash != 0 && item.File.Raw > 0);
        bool hasProtectedNonEmpty = hasFlagProtectedNonEmpty || hasAdlerNonEmpty;
        bool sawEncryptedSample = false;
        var verifiedFiles = new HashSet<FileInfo>(ReferenceEqualityComparer.Instance);
        if (selected is null && hasProtectedNonEmpty)
        {
            if (callerSuppliedKey)
                selected = FromKeys(c);
            else if (parsed.Hxv4 is not null)
            {
                throw ProtectedVariant(
                    true,
                    "该 XP3 使用 HXV4 索引保护，需要匹配的 xp3_cxdec_scheme 方案 JSON。",
                    "xp3_cxdec_scheme");
            }
            else
            {
                List<FileInfo> detectionFiles = SelectSeedDiverseFiles(
                    resolvedFiles.Select(item => item.File),
                    6,
                    includeAdlerOnly: true,
                    preferBoundarySamples: true);
                selected = TryDetectAutomaticTransform(
                    name,
                    s,
                    detectionFiles,
                    c,
                    out sawEncryptedSample,
                    out verifiedFiles);
            }
            if (selected is null)
            {
                if (hasFlagProtectedNonEmpty || sawEncryptedSample)
                {
                    selected = parsed.SawYuzuCryptChunk
                        ? Xp3CryptoScheme.CreateKeyless("yuzu-riddle")
                        : FromKeys(c);
                }
                else if (parsed.SawYuzuCryptChunk)
                {
                    selected = Xp3CryptoScheme.CreateKeyless("yuzu-riddle");
                }
            }
        }

        Dictionary<uint, string>? yuzNames = null;
        if (selected is Xp3CryptoScheme.CxDecTransform cxTransform &&
            cxTransform.NameSectionId is string sectionId &&
            parsed.YuzNameSections.TryGetValue(sectionId, out YuzNameSection? nameSection))
        {
            yuzNames = TryRecoverYuzNames(s, nameSection, cxTransform, c.Limits, c.CancellationToken);
        }

        FileInfo? openValidationFile = resolvedFiles
            .Where(item => item.File.Protected && item.File.Hash is uint hash && hash != 0 && item.File.Raw > 0)
            .Select(item => item.File)
            .OrderBy(file => IsStartupTjs(file.Name) ? 1 : 0)
            .ThenBy(file => file.Raw)
            .FirstOrDefault();

        bool hashAfterCrypt = selected is IXp3HashAfterCrypt { HashAfterCrypt: true };
        foreach (var (file, path) in resolvedFiles)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            string itemPath = path;
            if (hxv4Names is not null && file.Hxv4Id is ulong recoveredId &&
                hxv4Names.TryGetValue((uint)recoveredId, out string? recoveredPath) &&
                TryValidateRelativePath(recoveredPath, out string safeHxv4Path))
            {
                itemPath = safeHxv4Path;
            }
            else if (yuzNames is not null && file.Hash is uint hash &&
                     yuzNames.TryGetValue(hash, out string? yuzPath) &&
                     TryValidateRelativePath(yuzPath, out string safeYuzPath))
            {
                itemPath = safeYuzPath;
            }
            if (!TryValidateRelativePath(itemPath, out itemPath))
                continue;

            var first = file.Parts[0];
            bool hasAdler = file.Hash is uint adlrValue && adlrValue != 0;
            bool hasContentTransform = selected is not null && selected is not Xp3CryptoScheme.NoCryptTransform;
            bool direct = !file.Protected &&
                          (!hasAdler || !hasContentTransform) &&
                          file.Parts.Count == 1 && !first.Compressed;
            IReadOnlyDictionary<string, string>? metadata = file.Attributes;
            if (file.Protected)
            {
                var protectedMetadata = new Dictionary<string, string>(file.Attributes, StringComparer.OrdinalIgnoreCase)
                {
                    ["xp3.protected"] = "true",
                    ["xp3.integrityHash"] = !hashAfterCrypt && ReferenceEquals(file, openValidationFile) ? "adlr" : "none"
                };
                metadata = protectedMetadata;
            }
            bool isVerified = verifiedFiles.Contains(file);
            Segment? streamingPart = null;
            IXp3StreamingTransform? streamingTransform = null;
            if (!direct &&
                file.Raw > 0 &&
                file.Parts is [{ Compressed: false } singlePart] &&
                singlePart.Size == file.Raw &&
                selected is IXp3StreamingTransform streaming &&
                selected is not IXp3FileAwareTransform &&
                selected is not IXp3EntryTransform &&
                selected is not IXp3HashAfterCrypt { HashAfterCrypt: true } &&
                !IsProtectedArchiveNotice(file.Name) &&
                !(selected is IXp3NamedTransform named && named.IsPlaintextEntry(file.Name)) &&
                (isVerified ||
                 (file.Protected &&
                  !IsStartupTjs(file.Name) &&
                  file.Raw > 256 * 1024 &&
                  !StartsWithSingleByteXorMarker(s, singlePart))))
            {
                streamingPart = singlePart;
                streamingTransform = streaming;
            }
            if (streamingPart is not null && streamingTransform is not null)
            {
                Segment capturedPart = streamingPart;
                IXp3StreamingTransform capturedTransform = streamingTransform;
                long capturedRaw = file.Raw;
                uint capturedHash = file.Hash ?? 0;
                yield return new(
                    itemPath,
                    0,
                    file.Packed,
                    file.Raw,
                    Decode: null,
                    Metadata: metadata,
                    OpenSource: _ => new Xp3StreamingBinarySource(
                        s.Slice(capturedPart.Offset, capturedPart.Size),
                        capturedTransform,
                        0,
                        capturedRaw,
                        capturedHash),
                    SkipOpenIntegrityCheck: isVerified);
            }
            else
            {
                yield return new(
                    itemPath,
                    direct ? first.Offset : 0,
                    file.Packed,
                    file.Raw,
                    direct ? null : ctx => Extract(
                        s, file, selected, parsed.Hxv4, parsed.Hxv4Payload, ctx),
                    Metadata: metadata,
                    SkipOpenIntegrityCheck: isVerified);
            }
        }
    }

    private static Dictionary<uint, string>? TryRecoverYuzNames(
        IBinarySource s,
        YuzNameSection section,
        Xp3CryptoScheme.CxDecTransform cxTransform,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        try
        {
            long indexBudget = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);
            long maxIndex = Math.Min(indexBudget, 64L * 1024 * 1024);
            Size(section.PackedSize, maxIndex);
            Size(section.UnpackedSize, maxIndex);
            Size(checked((long)section.PackedSize + section.UnpackedSize), limits.MaxMemoryCacheBytes);
            byte[] raw = Bytes(s, section.Offset, section.PackedSize, maxIndex, cancellationToken);
            cxTransform.DecryptNameTablePrefix(raw);
            byte[] inflated = Inflate(raw, section.UnpackedSize, maxIndex, allowTrailingPadding: true);
            using var table = new MemoryBinarySource(inflated);
            var names = new Dictionary<uint, string>();
            long cursor = 0;
            while (table.Length - cursor >= 12)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = table.ReadUInt32LE(cursor);
                long entrySize = table.ReadInt64LE(cursor + 4);
                if (entrySize < 6 || entrySize > table.Length - cursor - 12)
                    break;
                long next = cursor + 12 + entrySize;
                uint hash = table.ReadUInt32LE(cursor + 12);
                int nameLen = table.ReadUInt16LE(cursor + 16);
                if (nameLen > 0 && nameLen * 2L <= entrySize - 6)
                {
                    try
                    {
                        string entryName = Wide.GetString(table.ReadBytesAt(cursor + 18, nameLen * 2))
                            .TrimEnd('\0');
                        if (TryValidateRelativePath(entryName, out string safeEntryName))
                        {
                            if (names.Count >= limits.MaxEntryCount)
                                break;
                            names[hash] = safeEntryName;
                        }
                    }
                    catch (DecoderFallbackException)
                    {
                    }
                }
                cursor = next;
            }
            return names.Count > 0 ? names : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException or FormatFailure)
        {
            return null;
        }
    }

    private static List<Hxv4NameRecovery.Entry> BuildHxv4Entries(
        IBinarySource s,
        ParsedIndex parsed,
        OperationContext context)
    {
        var entries = new List<Hxv4NameRecovery.Entry>();
        foreach (FileInfo file in parsed.Files)
        {
            if (file.Hxv4Id is not ulong id) continue;
            if (id == 0 && !file.Protected) continue;
            FileInfo captured = file;
            entries.Add(new Hxv4NameRecovery.Entry(
                id,
                captured.Hash ?? 0,
                captured.Protected,
                captured.Raw,
                (offset, count) =>
                {
                    try
                    {
                        return ReadFileRange(
                            s,
                            captured,
                            offset,
                            count,
                            context.CancellationToken);
                    }
                    catch (Exception ex) when (BadInput(ex) || ex is IOException)
                    {
                        return null;
                    }
                }));
        }
        return entries;
    }

    private static byte[] ReadFileRange(
        IBinarySource s,
        FileInfo file,
        long offset,
        int count,
        CancellationToken cancellationToken)
    {
        if (offset < 0 || count < 0 || offset > file.Raw) return [];
        int want = (int)Math.Min(count, file.Raw - offset);
        byte[] result = new byte[want];
        int filled = 0;
        long logical = 0;
        foreach (Segment segment in file.Parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long segmentEnd = checked(logical + segment.Raw);
            long overlapStart = Math.Max(offset, logical);
            long overlapEnd = Math.Min(offset + want, segmentEnd);
            if (overlapStart < overlapEnd)
            {
                long skip = overlapStart - logical;
                int need = (int)(overlapEnd - overlapStart);
                if (!segment.Compressed)
                {
                    s.ReadExactlyAt(checked(segment.Offset + skip), result.AsSpan(filled, need));
                    filled += need;
                }
                else
                {
                    using var segmentSource = s.Slice(segment.Offset, segment.Size);
                    using Stream raw = segmentSource.OpenRead();
                    using var zlib = new System.IO.Compression.ZLibStream(
                        raw,
                        System.IO.Compression.CompressionMode.Decompress);
                    SkipExactly(zlib, skip, cancellationToken);
                    int read = 0;
                    while (read < need)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int got = zlib.Read(result, filled + read, need - read);
                        if (got <= 0)
                            throw new InvalidDataException("Truncated compressed XP3 segment.");
                        read += got;
                    }
                    filled += read;
                }
            }
            logical = segmentEnd;
            if (filled >= want) break;
        }
        if (filled != want)
            throw new InvalidDataException("XP3 segment layout ended before requested byte range.");
        return result;
    }

    internal static void SkipExactly(Stream stream, long count, CancellationToken cancellationToken)
    {
        if (count < 0)
            throw new InvalidDataException("Negative skip count.");
        Span<byte> buffer = stackalloc byte[4096];
        while (count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, count);
            int got = stream.Read(buffer[..toRead]);
            if (got <= 0)
                throw new InvalidDataException("Truncated compressed XP3 segment.");
            count -= got;
        }
    }

    internal sealed record SmallEntryScan(
        Xp3Hxv4Descriptor? Hxv4,
        byte[]? Hxv4Payload,
        IReadOnlyList<Hxv4NameRecovery.Entry> Entries);

    internal static SmallEntryScan ReadSmallEntries(
        IBinarySource source,
        CancellationToken cancellationToken,
        int maxEntries = 4096)
    {
        var format = new Xp3ArchiveFormat();
        ParsedIndex parsed = format.ParseIndex(source, ResourceLimits.Default, cancellationToken);
        var entries = new List<Hxv4NameRecovery.Entry>();
        foreach (FileInfo file in parsed.Files.OrderBy(static item => item.Raw))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Raw < 2 || file.Raw > Hxv4NameRecovery.MaxEntryBytes) continue;
            if (entries.Count >= maxEntries) break;
            FileInfo captured = file;
            entries.Add(new Hxv4NameRecovery.Entry(
                captured.Hxv4Id ?? 0,
                captured.Hash ?? 0,
                captured.Protected,
                captured.Raw,
                (offset, count) =>
                {
                    try
                    {
                        return ReadFileRange(
                            source,
                            captured,
                            offset,
                            count,
                            cancellationToken);
                    }
                    catch (Exception ex) when (BadInput(ex) || ex is IOException)
                    {
                        return null;
                    }
                }));
        }
        return new SmallEntryScan(parsed.Hxv4, parsed.Hxv4Payload, entries);
    }

    private static byte[] DecompressIndex(
        byte[] packed,
        long raw,
        long budget,
        CancellationToken cancellationToken)
    {
        if (packed.Length >= 4 &&
            packed[0] == 0x28 && packed[1] == 0xB5 && packed[2] == 0x2F && packed[3] == 0xFD)
        {
            int length = Size(raw, budget);
            try
            {
                using var input = new MemoryStream(packed, writable: false);
                using var zstd = new ZstdSharp.DecompressionStream(input);
                int log = Math.Clamp(
                    System.Numerics.BitOperations.Log2((ulong)Math.Max(1L, budget)),
                    10,
                    30);
                zstd.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, log);
                byte[] output = new byte[length];
                for (int position = 0; position < length;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = zstd.Read(output, position, Math.Min(65536, length - position));
                    if (read <= 0) throw new InvalidDataException("Truncated XP3 Zstd index.");
                    position += read;
                }
                Require(zstd.ReadByte() == -1, "Excess XP3 Zstd index output.");
                return output;
            }
            catch (ZstdSharp.ZstdException ex)
            {
                throw new InvalidDataException("Invalid XP3 Zstd index.", ex);
            }
        }
        return Inflate(packed, raw, budget, allowTrailingPadding: true);
    }

    private ParsedIndex ParseIndex(
        IBinarySource s,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        var aliases = new Dictionary<uint, List<string>>();
        long aliasCount = 0;
        var yuzNameSections = new Dictionary<string, YuzNameSection>(StringComparer.Ordinal);
        var files = new List<FileInfo>();
        var visited = new HashSet<long>();
        bool sawCustomProtectionChunk = false;
        bool sawYuzuCryptChunk = false;
        int skippedFileEntries = 0;
        Xp3Hxv4Descriptor? hxv4 = null;
        long indexBudget = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);
        long maxTable = Math.Min(indexBudget, 64L * 1024 * 1024);
        long pointer = 11, used = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pointer < 11 || s.Length - pointer < 8)
                throw new InvalidDataException("Truncated XP3 index chain pointer.");
            long offset = s.ReadInt64LE(pointer);
            if (visited.Count == 0
                && offset >= 19
                && s.Length - offset >= 13
                && s.ReadUInt32LE(offset) == 0x80)
            {
                offset = s.ReadInt64LE(checked(offset + 9));
            }
            if (offset < 19 || offset >= s.Length)
                throw new InvalidDataException("XP3 index offset is outside the archive.");
            if (!visited.Add(offset))
                throw new InvalidDataException("XP3 cyclic index chain detected.");
            if (s.Length - offset < 9)
                throw new InvalidDataException("Truncated XP3 index header.");
            Size(visited.Count, limits.MaxEntryCount);
            byte flags = s.ReadUInt8(offset);
            if ((flags & 0x7e) != 0)
            {
                throw ProtectedVariant(
                    true,
                    "该 XP3 使用了受保护的索引，需要匹配的 XOR 密钥或 Cxdec/HXV4 方案。",
                    "xp3_xor_key",
                    "xp3_cxdec_scheme");
            }
            long size = s.ReadInt64LE(checked(offset + 1));
            bool zipped = (flags & 1) != 0;
            long raw = zipped ? s.ReadInt64LE(checked(offset + 9)) : size;
            long start = checked(offset + (zipped ? 17 : 9));
            long available = Math.Max(0L, limits.MaxIndexBytes - used);
            long chunkCap = Math.Min(available, indexBudget);
            Size(size, chunkCap);
            if (zipped)
            {
                Size(raw, chunkCap);
                Size(checked(size + raw), limits.MaxMemoryCacheBytes);
            }
            var bytes = Bytes(s, start, size, chunkCap, cancellationToken);
            if (zipped) bytes = DecompressIndex(bytes, raw, chunkCap, cancellationToken);
            used = checked(used + Math.Max(size, raw));
            using var index = new MemoryBinarySource(bytes);
            foreach (var (id, pos, length) in Chunks(index))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var chunk = index.Slice(pos, length);
                if (id == "File")
                {
                    FileInfo? file = TryParseFile(chunk, s.Length, limits);
                    if (file is null)
                    {
                        skippedFileEntries++;
                    }
                    else
                    {
                        Size(files.Count + 1L, limits.MaxEntryCount);
                        files.Add(file);
                    }
                }
                else if (id == "Hxv4")
                {
                    if (chunk.Length < 14)
                    {
                        skippedFileEntries++;
                    }
                    else if (hxv4 is null)
                    {
                        long payloadOffset = chunk.ReadInt64LE(0);
                        int payloadSize = Size(chunk.ReadUInt32LE(8), maxTable);
                        Bounds(payloadOffset, payloadSize, s.Length);
                        hxv4 = new Xp3Hxv4Descriptor(
                            payloadOffset,
                            payloadSize,
                            chunk.ReadUInt16LE(12));
                    }
                }
                else if (id is "hnfn" or "smil" or "eliF" or "Yuzu")
                {
                    if (id == "Yuzu") sawYuzuCryptChunk = true;
                    if (chunk.Length >= 6)
                    {
                        uint aliasHash = chunk.ReadUInt32LE(0);
                        if (TryFileName(chunk, 4, out string? aliasName))
                        {
                            Size(++aliasCount, limits.MaxEntryCount);
                            if (!aliases.TryGetValue(aliasHash, out var names)) aliases[aliasHash] = names = [];
                            names.Add(aliasName!);
                        }
                    }
                }
                else if (id.Length == 4 && id[3] == ':')
                {
                    sawCustomProtectionChunk = true;
                    sawYuzuCryptChunk |= id.Equals("yuz:", StringComparison.Ordinal);
                    if (id is "sen:" or "cbg:" or "dls:" or "yuz:" && chunk.Length >= 16)
                    {
                        long tableOffset = chunk.ReadInt64LE(0);
                        uint tableUnpacked = chunk.ReadUInt32LE(8);
                        uint tablePacked = chunk.ReadUInt32LE(12);
                        if (tableOffset >= 19 &&
                            tablePacked > 0 &&
                            tableOffset <= s.Length &&
                            tablePacked <= s.Length - tableOffset &&
                            tablePacked <= maxTable &&
                            tableUnpacked <= maxTable)
                        {
                            yuzNameSections[id] = new YuzNameSection(tableOffset, tableUnpacked, tablePacked);
                        }
                    }
                }
            }
            if ((flags & 128) == 0) break;
            long nextPointer = checked(start + size);
            if (s.Length - nextPointer < 8)
                throw new InvalidDataException("Truncated XP3 next-index pointer.");
            pointer = nextPointer;
        }

        bool obfuscatedIndex = false;
        foreach (FileInfo file in files)
        {
            if (HasObfuscatedPathSegment(file.Name))
            {
                obfuscatedIndex = true;
                break;
            }
        }
        if (obfuscatedIndex)
        {
            var retained = new List<FileInfo>(files.Count);
            foreach (FileInfo file in files)
            {
                if (HasObfuscatedPathSegment(file.Name)) continue;
                Segment first = file.Parts[0];
                retained.Add(file with { Parts = [first], Packed = first.Size, Raw = first.Raw });
            }
            files = retained;
        }

        byte[]? hxv4Payload = null;
        if (hxv4 is not null)
        {
            files = files
                .Select(file => file with { Hxv4Id = TryHxv4FakeId(file.Name) })
                .ToList();
            hxv4Payload = Bytes(s, hxv4.Offset, hxv4.Size, maxTable, cancellationToken);
        }
        return new ParsedIndex(
            files,
            aliases,
            yuzNameSections,
            sawCustomProtectionChunk,
            sawYuzuCryptChunk,
            skippedFileEntries,
            hxv4,
            hxv4Payload);
    }

    private static List<(FileInfo File, string Path)> ResolveFiles(ParsedIndex parsed)
    {
        var resolved = new List<(FileInfo File, string Path)>(parsed.Files.Count);
        // Shared image payloads have the same adlr but distinct layer names. Pair
        // repeated aliases in index order only when every occurrence has a name.
        var nextAlias = new Dictionary<uint, int>();
        if (parsed.Aliases.Values.Any(names => names.Count > 1))
        {
            var counts = parsed.Files.Where(f => f.Hash is uint h && parsed.Aliases.TryGetValue(h, out var a) && a.Count > 1)
                .CountBy(f => f.Hash!.Value);
            foreach (var (hash, count) in counts)
                if (parsed.Aliases[hash].Count == count) nextAlias[hash] = 0;
        }
        foreach (FileInfo file in parsed.Files)
        {
            if (parsed.Hxv4 is not null && file.Hxv4Id is ulong hxv4Id)
            {
                if (hxv4Id == 0 && !file.Protected) continue;
                resolved.Add((file, $"hxv4/{hxv4Id:x8}.bin"));
                continue;
            }
            string path = file.Name;
            if (file.Hash is uint hash && parsed.Aliases.TryGetValue(hash, out var names))
                path = names.Count > 1 && nextAlias.ContainsKey(hash) ? names[nextAlias[hash]++] : names[^1];
            if (TryValidateRelativePath(path, out string safePath))
                resolved.Add((file with { Name = safePath }, safePath));
        }
        return resolved;
    }

    internal ValueTask<Result<Xp3ValidationPlan>> BuildValidationPlanAsync(
        IBinarySource source,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        try
        {
            ParsedIndex parsed = ParseIndex(source, limits, cancellationToken);
            var candidates = SelectSeedDiverseFiles(
                    ResolveFiles(parsed)
                        .Where(item => item.File.Parts.Count > 0)
                        .Select(item => item.File),
                    6)
                .ToList();
            long maxTotalBytes = Math.Min(Math.Max(1L, limits.MaxMemoryCacheBytes / 2), 128L * 1024 * 1024);
            long remainingBudget = maxTotalBytes;
            var files = new List<Xp3ValidationFile>(Math.Min(6, candidates.Count));
            foreach (FileInfo file in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.Raw <= 0 || file.Raw > remainingBudget || file.Raw > Array.MaxLength) continue;
                if (file.Parts.Any(part => part.Compressed && part.Size > remainingBudget - file.Raw)) continue;
                byte[] data = ReadFileBody(source, file, remainingBudget, cancellationToken);
                remainingBudget -= data.Length;
                files.Add(new Xp3ValidationFile(file.Name, file.Hash!.Value, file.Raw, data, file.Hxv4Id));
                if (files.Count == 6 || remainingBudget <= 0) break;
            }
            return ValueTask.FromResult(Result<Xp3ValidationPlan>.Ok(
                new Xp3ValidationPlan("", files, parsed.Hxv4, parsed.Hxv4Payload)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException)
        {
            return ValueTask.FromResult(Result<Xp3ValidationPlan>.Fail(
                DiagnosticCode.MalformedData,
                ex.Message));
        }
    }

    private IXp3Transform? TryDetectAutomaticTransform(
        string archiveName,
        IBinarySource source,
        IReadOnlyList<FileInfo> files,
        OperationContext context,
        out bool sawEncrypted,
        out HashSet<FileInfo> verifiedFiles)
    {
        sawEncrypted = false;
        var matchedFiles = new HashSet<FileInfo>(ReferenceEqualityComparer.Instance);
        verifiedFiles = matchedFiles;
        ResourceLimits limits = context.Limits;
        CancellationToken cancellationToken = context.CancellationToken;
        long sampleBudget = Math.Min(Math.Max(1L, limits.MaxMemoryCacheBytes / 2), 32L * 1024 * 1024);
        long remainingBudget = sampleBudget;
        var samples = new List<(FileInfo File, byte[] Data, uint Checksum, string Name)>(files.Count);
        var largeCandidates = new List<FileInfo>(2);
        foreach (FileInfo file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Hash is not uint checksum || checksum == 0 || file.Raw <= 0) continue;
            if (file.Raw > remainingBudget ||
                file.Parts.Any(part => part.Compressed && part.Size > remainingBudget - file.Raw))
            {
                if (largeCandidates.Count < 2 &&
                    !IsProtectedArchiveNotice(file.Name) &&
                    file.Raw <= limits.MaxMemoryCacheBytes &&
                    file.Parts is [{ Compressed: false } part] &&
                    part.Size == file.Raw)
                {
                    largeCandidates.Add(file);
                }
                continue;
            }
            try
            {
                byte[] data = ReadFileBody(source, file, remainingBudget, cancellationToken);
                remainingBudget -= data.Length;
                samples.Add((file, data, checksum, file.Name));
                if (remainingBudget <= 0) break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (BadInput(ex) || ex is IOException or FormatFailure)
            {
            }
        }

        var evalSamples = new List<(FileInfo File, byte[] Data, uint Checksum, string Name)>(samples.Count);
        var plaintextVerified = new HashSet<FileInfo>(ReferenceEqualityComparer.Instance);
        bool hasEncryptedSample = false;
        bool sawPlaintextSample = false;
        foreach (var sample in samples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsProtectedArchiveNotice(sample.Name))
            {
                sawPlaintextSample = true;
                continue;
            }
            if (Adler(sample.Data) == sample.Checksum)
            {
                sawPlaintextSample = true;
                plaintextVerified.Add(sample.File);
                continue;
            }
            if (IsSingleByteXorMarker(sample.Data))
            {
                sawPlaintextSample = true;
                continue;
            }
            hasEncryptedSample = true;
            sawEncrypted = true;
            evalSamples.Add(sample);
        }

        var largeSamples = new List<FileInfo>(largeCandidates.Count);
        if (evalSamples.Count == 0)
        {
            foreach (FileInfo file in largeCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (RawLargeFileMatches(source, file, cancellationToken))
                {
                    sawPlaintextSample = true;
                    plaintextVerified.Add(file);
                    continue;
                }
                hasEncryptedSample = true;
                sawEncrypted = true;
                largeSamples.Add(file);
            }
        }

        if (!hasEncryptedSample && (samples.Count > 0 || sawPlaintextSample))
        {
            verifiedFiles = plaintextVerified;
            return Xp3CryptoScheme.CreateKeyless("nocrypt");
        }
        if (evalSamples.Count == 0 && largeSamples.Count == 0)
            return null;

        int maxSampleLen = evalSamples.Count == 0 ? 0 : evalSamples.Max(sample => sample.Data.Length);
        byte[] scratch = new byte[maxSampleLen];

        bool Matches(IXp3Transform candidate, bool allowPrefixShortcut, out bool prefixRejected)
        {
            prefixRejected = false;
            matchedFiles.Clear();
            int verified = 0;
            foreach (var (file, data, checksum, entryName) in evalSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate is IXp3NamedTransform named && named.IsPlaintextEntry(entryName))
                    continue;
                Span<byte> decoded = scratch.AsSpan(0, data.Length);
                data.CopyTo(decoded);
                try
                {
                    if (candidate is IXp3FileAwareTransform fileAware)
                        fileAware.ApplyFile(decoded, checksum, entryName);
                    else
                        candidate.Apply(decoded, checksum);
                }
                catch (InvalidDataException)
                {
                    matchedFiles.Clear();
                    return false;
                }
                if (Adler(decoded) != checksum)
                {
                    matchedFiles.Clear();
                    return false;
                }
                matchedFiles.Add(file);
                verified++;
            }

            if (verified == 0 && largeSamples.Count > 0 && candidate is IXp3StreamingTransform streaming)
            {
                foreach (FileInfo file in largeSamples)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (candidate is IXp3NamedTransform named && named.IsPlaintextEntry(file.Name))
                        continue;
                    if (candidate is IXp3FileAwareTransform or IXp3EntryTransform)
                        continue;
                    if (!VerifyLargeFile(
                            streaming,
                            source,
                            file,
                            allowPrefixShortcut,
                            out bool rejected,
                            cancellationToken))
                    {
                        if (rejected) prefixRejected = true;
                        matchedFiles.Clear();
                        return false;
                    }
                    matchedFiles.Add(file);
                    verified++;
                }
            }
            if (verified == 0)
            {
                matchedFiles.Clear();
                return false;
            }
            return true;
        }

        bool onlyLargeSamples = evalSamples.Count == 0 && largeSamples.Count > 0;
        var deferredCandidates = new List<IXp3Transform>();
        IXp3Transform? TryCandidate(IXp3Transform candidate)
        {
            if (Matches(candidate, onlyLargeSamples, out bool prefixRejected)) return candidate;
            if (prefixRejected) deferredCandidates.Add(candidate);
            return null;
        }

        foreach (Xp3KnownCxScheme scheme in Xp3KnownCxSchemes.Detectable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform? hit = TryCandidate(Xp3CryptoScheme.CreateKnownCxDec(scheme));
            if (hit is not null) return hit;
        }

        if (context.CompanionResolver is not null || (Path.IsPathRooted(archiveName) && File.Exists(archiveName)))
        {
            long maxTpmBytes = Math.Min(limits.MaxMemoryCacheBytes, 16L * 1024 * 1024);
            var tpmCache = new Dictionary<string, uint[]?>(StringComparer.OrdinalIgnoreCase);
            foreach (Xp3KnownCxScheme scheme in Xp3KnownCxSchemes.CompanionTpmCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!tpmCache.TryGetValue(scheme.TpmFileName, out uint[]? control))
                {
                    control = context.CompanionResolver is not null
                        ? Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(
                            context.CompanionResolver,
                            scheme.TpmFileName,
                            maxTpmBytes,
                            context)
                        : Xp3KnownCxSchemes.TryReadCompanionTpmControlBlock(
                            archiveName,
                            scheme.TpmFileName,
                            maxTpmBytes);
                    tpmCache[scheme.TpmFileName] = control;
                }
                if (control is null) continue;
                IXp3Transform? hit = TryCandidate(Xp3CryptoScheme.CreateKnownCxDec(scheme, control));
                if (hit is not null) return hit;
            }
        }

        foreach (IXp3Transform candidate in Xp3TpmSchemeRecovery.CreateCandidates(archiveName, context))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform? hit = TryCandidate(candidate);
            if (hit is not null) return hit;
        }

        foreach (IXp3Transform candidate in Xp3FilterScriptRecovery.EnumerateCandidates(archiveName, context))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform? hit = TryCandidate(candidate);
            if (hit is not null) return hit;
        }

        foreach (string profile in Xp3CryptoScheme.KeylessProfiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform? hit = TryCandidate(Xp3CryptoScheme.CreateKeyless(profile));
            if (hit is not null) return hit;
        }

        foreach (Xp3ExtraScheme scheme in Xp3ExtraSchemes.Detectable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IXp3Transform? hit = TryCandidate(Xp3CryptoScheme.CreateExtra(scheme));
            if (hit is not null) return hit;
        }

        IXp3Transform? embedded = Xp3EmbeddedCxSchemeRecovery.TryCreateTransform(archiveName, context);
        if (embedded is not null)
        {
            IXp3Transform? hit = TryCandidate(embedded);
            if (hit is not null) return hit;
        }

        // The prefix heuristic is only an optimization; retry rejected candidates with the
        // full streamed Adler check so detection stays lossless for unusual file formats.
        foreach (IXp3Transform candidate in deferredCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Matches(candidate, allowPrefixShortcut: false, out _)) return candidate;
        }

        matchedFiles.Clear();
        return null;
    }

    private static bool RawLargeFileMatches(
        IBinarySource source,
        FileInfo file,
        CancellationToken cancellationToken)
    {
        const int bufferSize = 1024 * 1024;
        uint checksum = file.Hash!.Value;
        long length = file.Raw;
        Segment part = file.Parts[0];
        byte[] buffer = new byte[(int)Math.Min(bufferSize, length)];
        uint a = 1, b = 0;
        long position = 0;
        try
        {
            while (position < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, length - position);
                source.ReadExactlyAt(part.Offset + position, buffer.AsSpan(0, count));
                for (int index = 0; index < count; index++)
                {
                    a += buffer[index];
                    if (a >= 65521) a -= 65521;
                    b += a;
                    if (b >= 65521) b -= 65521;
                }
                position += count;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return false;
        }
        return ((b << 16) | a) == checksum;
    }

    private static bool VerifyLargeFile(
        IXp3StreamingTransform streaming,
        IBinarySource source,
        FileInfo file,
        bool allowPrefixShortcut,
        out bool prefixRejected,
        CancellationToken cancellationToken)
    {
        const int prefixLength = 64;
        const int bufferSize = 1024 * 1024;
        prefixRejected = false;
        uint checksum = file.Hash!.Value;
        long length = file.Raw;
        Segment part = file.Parts[0];

        if (allowPrefixShortcut)
        {
            int probeLength = (int)Math.Min(prefixLength, length);
            Span<byte> prefix = stackalloc byte[prefixLength];
            source.ReadExactlyAt(part.Offset, prefix[..probeLength]);
            try
            {
                streaming.ApplyRange(prefix[..probeLength], 0, length, checksum);
            }
            catch (InvalidDataException)
            {
                return false;
            }
            if (!LooksLikePlaintext(prefix[..probeLength]))
            {
                prefixRejected = true;
                return false;
            }
        }

        byte[] buffer = new byte[(int)Math.Min(bufferSize, length)];
        uint a = 1, b = 0;
        long position = 0;
        while (position < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, length - position);
            source.ReadExactlyAt(part.Offset + position, buffer.AsSpan(0, count));
            try
            {
                streaming.ApplyRange(buffer.AsSpan(0, count), position, length, checksum);
            }
            catch (InvalidDataException)
            {
                return false;
            }
            for (int index = 0; index < count; index++)
            {
                a += buffer[index];
                if (a >= 65521) a -= 65521;
                b += a;
                if (b >= 65521) b -= 65521;
            }
            position += count;
        }
        return ((b << 16) | a) == checksum;
    }

    private static bool LooksLikePlaintext(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 2)
        {
            if (data[0] == (byte)'M' && data[1] == (byte)'Z') return true;
            if (data[0] == 0xFF && data[1] is 0xD8 or 0xFE) return true;
            if (data[0] == 0xFE && data[1] == 0xFF) return true;
        }
        if (data.Length >= 3)
        {
            if ((data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) ||
                (data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01) ||
                (data[0] == 0x7F && data[1] == 0x45 && data[2] == 0x4C) ||
                (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E) ||
                (data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF) ||
                (data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F') ||
                (data[0] == (byte)'%' && data[1] == (byte)'P' && data[2] == (byte)'D') ||
                (data[0] == (byte)'C' && data[1] == (byte)'W' && data[2] == (byte)'S') ||
                (data[0] == (byte)'F' && data[1] == (byte)'W' && data[2] == (byte)'S') ||
                (data[0] == (byte)'T' && data[1] == (byte)'L' && data[2] == (byte)'G') ||
                (data[0] == (byte)'P' && data[1] == (byte)'S' && data[2] == (byte)'B') ||
                (data[0] == (byte)'F' && data[1] == (byte)'L' && data[2] == (byte)'V'))
            {
                return true;
            }
        }
        if (data.Length >= 4)
        {
            uint littleEndian = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (littleEndian is 0x75B22630u or 0x46464952u or 0x5367674Fu or 0x43614C66u
                or 0x04034B50u or 0x474E5089u or 0x06054B50u or 0x20445344u
                or 0x6468544Du or 0x53504238u or 0x66696F71u or 0x002A4949u or 0x2A004D4Du)
            {
                return true;
            }
            if (data[0] == (byte)'T' && data[1] == (byte)'J' && data[2] == (byte)'S') return true;
        }
        if (data.Length >= 8 && data[4] == (byte)'f' && data[5] == (byte)'t' &&
            data[6] == (byte)'y' && data[7] == (byte)'p')
        {
            return true;
        }
        int total = Math.Min(data.Length, 64);
        int printable = 0;
        foreach (byte value in data[..total])
        {
            if (value is (>= 0x20 and < 0x7F) or 0x09 or 0x0A or 0x0D) printable++;
        }
        return total > 0 && printable * 10 >= total * 8;
    }

    private static bool HasObfuscatedPathSegment(string name)
    {
        for (int i = 1; i + 3 < name.Length; i++)
        {
            if (name[i] != '/' && name[i] != '\\') continue;
            if (name[i + 1] != '.' || name[i + 2] != '.' ||
                (name[i + 3] != '/' && name[i + 3] != '\\'))
            {
                continue;
            }
            if (name[i - 1] != '/' && name[i - 1] != '\\')
                return true;
        }
        return false;
    }

    private static bool IsStartupTjs(string name) =>
        string.Equals(name, "startup.tjs", StringComparison.OrdinalIgnoreCase);

    private static List<FileInfo> SelectSeedDiverseFiles(
        IEnumerable<FileInfo> files,
        int maxCount,
        bool includeAdlerOnly = false,
        bool preferBoundarySamples = false)
    {
        var selected = new List<FileInfo>(maxCount);
        var seeds = new HashSet<uint>();
        IEnumerable<FileInfo> candidates = files
            .Where(file => file.Hash is uint hash && hash != 0 && file.Raw > 0 &&
                           (file.Protected || includeAdlerOnly) &&
                           !IsProtectedArchiveNotice(file.Name));
        if (!preferBoundarySamples)
        {
            foreach (FileInfo file in candidates
                .OrderBy(file => IsStartupTjs(file.Name) ? 1 : 0)
                .ThenBy(file => file.Raw))
            {
                if (!seeds.Add(file.Hash!.Value & 0x7F)) continue;
                selected.Add(file);
                if (selected.Count >= maxCount) break;
            }
            return selected;
        }

        candidates = candidates.Where(file => !IsProtectedArchiveNotice(file.Name)).ToList();
        // Prefer files large enough to exercise both Cxdec boundary ranges; tiny files alone
        // cannot distinguish schemes that differ only in mask/offset.
        foreach (FileInfo file in candidates
            .Where(file => file.Raw is >= 4096 and <= 262144)
            .OrderBy(file => IsStartupTjs(file.Name) ? 1 : 0)
            .ThenBy(file => file.Raw))
        {
            if (!seeds.Add(file.Hash!.Value & 0x7F)) continue;
            selected.Add(file);
            if (selected.Count >= maxCount) return selected;
        }
        foreach (FileInfo file in candidates
            .Where(file => file.Raw < 4096)
            .OrderBy(file => IsStartupTjs(file.Name) ? 1 : 0)
            .ThenByDescending(file => file.Raw))
        {
            if (!seeds.Add(file.Hash!.Value & 0x7F)) continue;
            selected.Add(file);
            if (selected.Count >= maxCount) return selected;
        }
        foreach (FileInfo file in candidates
            .Where(file => file.Raw > 262144)
            .OrderBy(file => file.Raw))
        {
            if (!seeds.Add(file.Hash!.Value & 0x7F)) continue;
            selected.Add(file);
            if (selected.Count >= maxCount) break;
        }
        return selected;
    }

    private static bool IsProtectedArchiveNotice(string name) =>
        name.StartsWith("$$$", StringComparison.Ordinal);

    internal static bool TryValidateRelativePath(string path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 0x200)
            return false;
        foreach (char ch in path)
        {
            if (char.IsControl(ch) || ch == ':')
                return false;
        }
        string replaced = path.Replace('\\', '/');
        if (replaced.StartsWith('/') || replaced.EndsWith('/') || Path.IsPathRooted(replaced))
            return false;
        foreach (string segment in replaced.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                return false;
        }
        normalized = replaced;
        return true;
    }

    private static ulong? TryHxv4FakeId(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 5) return null;
        ulong id = 0;
        for (int index = 0; index < name.Length; index++)
        {
            int word = name[index];
            if (word is < 0x5000 or > 0x8FFF) return null;
            ulong part = (ulong)(word - 0x5000);
            int shift = index * 14;
            if (shift >= 64) return null;
            if (shift > 50 && part >= 1UL << (64 - shift)) return null;
            id |= part << shift;
        }
        return string.Equals(Hxv4FakeName(id), name, StringComparison.Ordinal) ? id : null;
    }

    private static string Hxv4FakeName(ulong id)
    {
        var builder = new StringBuilder(5);
        do
        {
            builder.Append((char)(0x5000 + (id & 0x3FFF)));
            id >>= 14;
        }
        while (id != 0);
        return builder.ToString();
    }

    private static IEnumerable<(string Id, long Position, long Length)> Chunks(IBinarySource s, bool allowOversizedInfo = false)
    {
        for (long p = 0; s.Length - p >= 12;)
        {
            string id = Encoding.ASCII.GetString(s.ReadBytesAt(p, 4));
            long length = s.ReadInt64LE(p + 4);
            p += 12;
            if (length < 0)
            {
                if (allowOversizedInfo) yield break;
                Require(false, "Invalid chunk length.");
            }
            if (length > s.Length - p)
            {
                if (allowOversizedInfo && id == "info")
                    length = s.Length - p;
                else if (allowOversizedInfo)
                    yield break;
                else
                    Require(false, "Invalid chunk length.");
            }
            yield return (id, p, length);
            p += length;
        }
    }

    private static bool TryFileName(IBinarySource info, long offset, out string? result)
    {
        result = null;
        if (offset < 0 || info.Length - offset < 2) return false;
        int n = info.ReadUInt16LE(offset);
        long remaining = info.Length - offset - 2;
        try
        {
            if (remaining >= n * 2L)
            {
                result = Wide.GetString(info.ReadBytesAt(offset + 2, n * 2)).TrimEnd('\0');
                return true;
            }
            if (remaining == n)
            {
                result = Name(info.ReadBytesAt(offset + 2, n));
                return true;
            }
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        return false;
    }

    private static FileInfo? TryParseFile(IBinarySource chunk, long end, ResourceLimits limits)
    {
        var parts = new List<Segment>();
        var attributes = new Dictionary<string, string>();
        string? path = null;
        uint? hash = null;
        bool encrypted = false;
        long rawSum = 0, packedSum = 0;
        foreach (var (id, pos, length) in Chunks(chunk, allowOversizedInfo: true))
        {
            using var field = chunk.Slice(pos, length);
            switch (id)
            {
                case "info":
                    if (path is not null || field.Length < 22) return null;
                    encrypted = (field.ReadUInt32LE(0) & 0x80000000) != 0;
                    long infoSize = field.ReadInt64LE(4), infoPacked = field.ReadInt64LE(12);
                    if (infoSize < 0 || infoPacked < 0 ||
                        infoSize >= uint.MaxValue || infoPacked > uint.MaxValue)
                    {
                        return null;
                    }
                    if (!TryFileName(field, 20, out path)) return null;
                    break;
                case "segm":
                    if (length % 28 != 0) return null;
                    Size(parts.Count + length / 28, limits.MaxEntryCount);
                    for (long p = 0; p < length; p += 28)
                    {
                        uint method = field.ReadUInt32LE(p);
                        bool compressed = (method & 7u) != 0;
                        long offset = field.ReadInt64LE(p + 4);
                        long unpacked = field.ReadInt64LE(p + 12), size = field.ReadInt64LE(p + 20);
                        if (unpacked < 0 || size < 0 || offset < 0 || size > end - offset) return null;
                        if (size > 0 && offset < 19) return null;
                        if (!compressed && size != unpacked) return null;
                        if (long.MaxValue - rawSum < unpacked || long.MaxValue - packedSum < size) return null;
                        rawSum += unpacked;
                        packedSum += size;
                        parts.Add(new(offset, size, unpacked, compressed));
                    }
                    break;
                case "time":
                    if (field.Length >= 8) attributes["time"] = field.ReadUInt64LE(0).ToString();
                    break;
                case "hnfn" or "smil" or "eliF" or "Yuzu":
                    if (field.Length >= 6 && TryFileName(field, 4, out string? localAlias))
                        attributes["hnfn"] = localAlias!;
                    break;
                case "adlr":
                    if (field.Length == 4)
                    {
                        hash = field.ReadUInt32LE(0);
                        attributes["adlr"] = hash.Value.ToString("X8");
                    }
                    break;
            }
        }
        if (path is null || parts.Count == 0) return null;
        return new(attributes.GetValueOrDefault("hnfn", path), encrypted, hash, parts, packedSum, rawSum, attributes);
    }

    private byte[] Extract(
        IBinarySource s,
        FileInfo file,
        IXp3Transform? selected,
        Xp3Hxv4Descriptor? hxv4,
        byte[]? hxv4Payload,
        OperationContext ctx)
    {
        byte[] result = ReadFileBody(
            s,
            file,
            ctx.Limits.MaxMemoryCacheBytes,
            ctx.CancellationToken);
        if (IsProtectedArchiveNotice(file.Name))
            return result;
        bool hasAdler = file.Hash is uint adlrValue && adlrValue != 0;
        if (file.Raw > 0 && (file.Protected || hasAdler))
        {
            if (selected is IXp3NamedTransform named && named.IsPlaintextEntry(file.Name))
                return result;
            bool hashAfterCrypt = selected is IXp3HashAfterCrypt { HashAfterCrypt: true };
            if (!hashAfterCrypt && file.Hash is uint plainHash && plainHash != 0)
            {
                if (Adler(result) == plainHash) return result;
                if (TryDecodeSingleByteXorMarker(result)) return result;
            }
            if (selected is null)
                throw Protected(false, "xp3_xor_key", "xp3_cxdec_scheme");
            if (hashAfterCrypt && file.Hash is uint preHash && preHash != 0 && Adler(result) != preHash)
                throw Protected(false, "xp3_xor_key", "xp3_cxdec_scheme");

            try
            {
                if (selected is IXp3FileAwareTransform fileAware)
                {
                    fileAware.ApplyFile(result, file.Hash ?? 0, file.Name);
                }
                else if (selected is IXp3EntryTransform entryTransform)
                {
                    entryTransform.ApplyEntry(
                        result,
                        new Xp3EntryTransformContext(
                            file.Hash ?? 0,
                            file.Hxv4Id,
                            hxv4,
                            hxv4Payload ?? ReadOnlyMemory<byte>.Empty));
                }
                else
                {
                    selected!.Apply(result, file.Hash ?? 0);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                throw Protected(false, "xp3_xor_key", "xp3_cxdec_scheme");
            }
            if (!hashAfterCrypt && file.Hash is uint hash && hash != 0 && Adler(result) != hash)
                throw Protected(false, "xp3_xor_key", "xp3_cxdec_scheme");
        }
        return result;
    }

    private static bool TryDecodeSingleByteXorMarker(byte[] data)
    {
        if (!IsSingleByteXorMarker(data)) return false;
        byte key = (byte)(data[0] ^ (byte)'/');
        for (int index = 0; index < data.Length; index++) data[index] ^= key;
        return true;
    }

    private static bool StartsWithSingleByteXorMarker(IBinarySource source, Segment part)
    {
        if (part.Size < 16) return false;
        Span<byte> prefix = stackalloc byte[16];
        source.ReadExactlyAt(part.Offset, prefix);
        return IsSingleByteXorMarker(prefix);
    }

    private static bool IsSingleByteXorMarker(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> marker = "//!XP3FIRSTFILE!"u8;
        if (data.Length < marker.Length) return false;
        byte key = (byte)(data[0] ^ marker[0]);
        if (key == 0) return false;
        for (int index = 1; index < marker.Length; index++)
        {
            if ((byte)(data[index] ^ key) != marker[index]) return false;
        }
        return true;
    }

    private static byte[] ReadFileBody(
        IBinarySource s,
        FileInfo file,
        long max,
        CancellationToken cancellationToken)
    {
        byte[] result = new byte[Size(file.Raw, max)];
        int p = 0;
        foreach (var segment in file.Parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (segment.Compressed)
            {
                Size(segment.Size, max);
                Size(checked(file.Raw + segment.Size), max);
                byte[] packed = Bytes(s, segment.Offset, segment.Size, max, cancellationToken);
                int segRaw = Size(segment.Raw, result.Length - p);
                InflateInto(packed, result.AsSpan(p, segRaw), cancellationToken);
                p += segRaw;
            }
            else
            {
                int segSize = Size(segment.Size, result.Length - p);
                s.ReadExactlyAt(segment.Offset, result.AsSpan(p, segSize));
                p += segSize;
            }
        }
        return result;
    }

    private static void InflateInto(byte[] packed, Span<byte> destination, CancellationToken cancellationToken)
    {
        if (packed.Length >= 4 &&
            packed[0] == 0x28 && packed[1] == 0xB5 && packed[2] == 0x2F && packed[3] == 0xFD)
        {
            InflateZstdInto(packed, destination, cancellationToken);
            return;
        }
        Require(packed.Length >= 6, "Invalid zlib stream.");
        using var ms = new MemoryStream(packed, writable: false);
        using var z = new System.IO.Compression.ZLibStream(
            ms,
            System.IO.Compression.CompressionMode.Decompress);
        int written = 0;
        while (written < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int got = z.Read(destination[written..]);
            if (got <= 0) break;
            written += got;
        }
        Require(written == destination.Length && z.ReadByte() == -1, "Invalid zlib length or checksum.");
        Span<byte> adlerBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(adlerBytes, Adler(destination));
        int searchStart = Math.Max(2, packed.Length - 64);
        Require(packed.AsSpan(searchStart).IndexOf(adlerBytes) >= 0, "Invalid zlib length or checksum.");
    }

    private static void InflateZstdInto(byte[] packed, Span<byte> destination, CancellationToken cancellationToken)
    {
        try
        {
            using var input = new MemoryStream(packed, writable: false);
            using var zstd = new ZstdSharp.DecompressionStream(input);
            int written = 0;
            while (written < destination.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int got = zstd.Read(destination[written..]);
                if (got <= 0) break;
                written += got;
            }
            Require(written == destination.Length && zstd.ReadByte() == -1, "Invalid Zstd segment length.");
        }
        catch (ZstdSharp.ZstdException ex)
        {
            throw new InvalidDataException("Invalid Zstd segment.", ex);
        }
    }

    internal static IXp3Transform ResolveKeyTransform(string? xor, string? json, ResourceLimits limits)
    {
        if (xor != null)
        {
            string text = xor.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? xor[2..] : xor;
            Require(text.Length is > 0 and <= 8192);
            if (text.Length is 1 or 3 && byte.TryParse(text, out byte single)) return new Xor([single]);
            if (text.Length == 1 && Uri.IsHexDigit(text[0])) text = "0" + text;
            return new Xor(Convert.FromHexString(text));
        }
        Size(json!.Length, limits.MaxMetadataBytes);
        return Xp3CryptoScheme.Parse(json);
    }

    private IXp3Transform FromKeys(OperationContext c)
    {
        string? xor = Key(c, "xp3_xor_key"), json = Key(c, "xp3_cxdec_scheme");
        if (xor == null && json == null) throw Protected(true, "xp3_xor_key", "xp3_cxdec_scheme");
        try
        {
            return ResolveKeyTransform(xor, json, c.Limits);
        }
        catch (Exception e) when (BadInput(e) || e is InvalidOperationException or KeyNotFoundException
                                       or FormatException or InvalidDataException
                                       or OverflowException or ArgumentException)
        { throw Protected(false, "xp3_xor_key", "xp3_cxdec_scheme"); }
    }

    private sealed class Xor(byte[] key) : IXp3Transform, IXp3StreamingTransform
    {
        public void Apply(Span<byte> file, uint checksum) =>
            ApplyRange(file, 0, file.Length, checksum);

        public void ApplyRange(Span<byte> data, long offset, long totalLength, uint checksum)
        {
            if (data.IsEmpty) return;
            if (offset < 0 || offset + data.Length > totalLength)
                throw new InvalidDataException("XP3 streamed range is outside the file.");
            if (key.Length == 0) return;
            int keyLen = key.Length;
            int keyPos = (int)(offset % keyLen);
            for (int i = 0; i < data.Length; i++)
            {
                data[i] ^= key[keyPos];
                keyPos++;
                if (keyPos == keyLen) keyPos = 0;
            }
        }
    }
}

internal sealed class Xp3StreamingBinarySource : IBinarySource
{
    private readonly IBinarySource _slice;
    private readonly IXp3StreamingTransform _transform;
    private readonly long _entryBaseOffset;
    private readonly long _totalEntryLength;
    private readonly uint _checksum;
    private int _disposed;

    public Xp3StreamingBinarySource(
        IBinarySource slice,
        IXp3StreamingTransform transform,
        long entryBaseOffset,
        long totalEntryLength,
        uint checksum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(entryBaseOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(totalEntryLength);
        _slice = slice;
        _transform = transform;
        _entryBaseOffset = entryBaseOffset;
        _totalEntryLength = totalEntryLength;
        _checksum = checksum;
    }

    public long Length => _slice.Length;

    public int ReadAt(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (offset < 0 || offset >= _slice.Length || destination.IsEmpty)
            return 0;
        int max = (int)Math.Min(destination.Length, _slice.Length - offset);
        int read = _slice.ReadAt(offset, destination[..max]);
        if (read <= 0) return 0;
        _transform.ApplyRange(destination[..read], checked(_entryBaseOffset + offset), _totalEntryLength, _checksum);
        return read;
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadAt(offset, destination.Span));
    }

    public IBinarySource Slice(long offset, long length)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        Bounds(offset, length, _slice.Length);
        return new Xp3StreamingBinarySource(
            _slice.Slice(offset, length),
            _transform,
            checked(_entryBaseOffset + offset),
            _totalEntryLength,
            _checksum);
    }

    public Stream OpenRead()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return new BinarySourceReadStream(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _slice.Dispose();
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
        ? _slice.DisposeAsync()
        : ValueTask.CompletedTask;
}
