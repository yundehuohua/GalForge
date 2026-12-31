using System.Globalization;
using System.IO.Compression;

namespace GalForge.Engines.Classic;

// Shared NonColor / Mirai ACV1 crypto, zlib, and GARbro NCFileMap.idx/dat companion lookup helpers.
// Reference: MIT GARbro-Mod (ArcFormats/NonColor/ArcDAT.cs, ArcACV.cs, ArcMinato.cs, Crc64.cs).
internal static class NonColorFileMap
{
    internal const uint AcvSignatureKey = 0x8B6A4E5Fu;
    internal const uint NonColorSignatureKey = 0x26ACA46Eu;
    private const int MaxFileMapSchemes = 4096;
    private const int MaxFileMapNameBytes = 1024;
    private const int MaxChunkBytes = 65536;

    private static readonly Lazy<byte[]?> BuiltInIndex = new(() => LoadBuiltIn("GalForge.NCFileMap.idx"));
    private static readonly Lazy<byte[]?> BuiltInData = new(() => LoadBuiltIn("GalForge.NCFileMap.dat"));

    internal sealed record ResolvedName(string NormalizedPath, byte[] RawSjisBytes);

    internal sealed record RawEntry(
        int Index,
        ulong Hash,
        int Flags,
        uint RawOffset,
        uint RawSize,
        uint RawUnpacked,
        bool Packed);

    internal enum BinarySearchStatus
    {
        Found,
        NotFound,
        Unsorted
    }

    private sealed record SchemeRecord(ulong SchemeHash, uint IdxOffset, uint EntryCount);

    internal static async ValueTask<Dictionary<ulong, ResolvedName>> TryResolveFromCompanionAsync(
        ICompanionResolver? resolver,
        IReadOnlySet<ulong> targetHashes,
        ulong preferredMasterKey,
        bool hasPreferredMasterKey,
        IReadOnlyList<RawEntry> allEntries,
        long archiveLength,
        uint offsetXorKey,
        OperationContext context)
    {
        var result = new Dictionary<ulong, ResolvedName>();
        if (resolver is null || targetHashes.Count == 0)
            return result;

        var ct = context.CancellationToken;
        var limits = context.Limits;
        ct.ThrowIfCancellationRequested();

        var idxOpen = await resolver.TryOpenCompanionAsync("NCFileMap.idx", context).ConfigureAwait(false);
        if (!idxOpen.IsSuccess)
            return result;

        await using var idxSource = idxOpen.Value;
        var datOpen = await resolver.TryOpenCompanionAsync("NCFileMap.dat", context).ConfigureAwait(false);
        if (!datOpen.IsSuccess)
            return result;

        await using var datSource = datOpen.Value;
        if (idxSource.Length < 16 || datSource.Length <= 0)
            return result;

        return ResolveFromSources(
            idxSource,
            datSource,
            targetHashes,
            preferredMasterKey,
            hasPreferredMasterKey,
            allEntries,
            archiveLength,
            offsetXorKey,
            context);
    }

    internal static Dictionary<ulong, ResolvedName> TryResolveFromBuiltIn(
        IReadOnlySet<ulong> targetHashes,
        ulong preferredMasterKey,
        bool hasPreferredMasterKey,
        IReadOnlyList<RawEntry> allEntries,
        long archiveLength,
        uint offsetXorKey,
        OperationContext context)
    {
        byte[]? index = BuiltInIndex.Value;
        byte[]? data = BuiltInData.Value;
        if (targetHashes.Count == 0 || index is null || data is null || index.Length < 16 || data.Length == 0)
            return new Dictionary<ulong, ResolvedName>();

        using var idxSource = new MemoryBinarySource(index);
        using var datSource = new MemoryBinarySource(data);
        return ResolveFromSources(
            idxSource,
            datSource,
            targetHashes,
            preferredMasterKey,
            hasPreferredMasterKey,
            allEntries,
            archiveLength,
            offsetXorKey,
            context);
    }

    private static byte[]? LoadBuiltIn(string resourceName)
    {
        try
        {
            using var stream = typeof(NonColorFileMap).Assembly.GetManifestResourceStream(resourceName);
            if (stream is null || stream.Length <= 0 || stream.Length > int.MaxValue)
                return null;
            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<ulong, ResolvedName> ResolveFromSources(
        IBinarySource idxSource,
        IBinarySource datSource,
        IReadOnlySet<ulong> targetHashes,
        ulong preferredMasterKey,
        bool hasPreferredMasterKey,
        IReadOnlyList<RawEntry> allEntries,
        long archiveLength,
        uint offsetXorKey,
        OperationContext context)
    {
        var result = new Dictionary<ulong, ResolvedName>();
        var ct = context.CancellationToken;
        var limits = context.Limits;
        ct.ThrowIfCancellationRequested();

        long scannedIndexBytes = 0;
        byte[] header = new byte[16];
        idxSource.ReadExactlyAt(0, header);
        scannedIndexBytes += 16;
        if (scannedIndexBytes > limits.MaxIndexBytes)
            return result;

        uint schemeCount = U32(header, 0);
        if (schemeCount == 0 || schemeCount > MaxFileMapSchemes)
            return result;

        long schemeTableBytes = checked((long)schemeCount * 16L);
        if (checked(16L + schemeTableBytes) > idxSource.Length
            || checked(scannedIndexBytes + schemeTableBytes) > limits.MaxIndexBytes
            || schemeTableBytes > limits.MaxMemoryCacheBytes)
            return result;

        byte[] schemeBuf = new byte[(int)schemeTableBytes];
        idxSource.ReadExactlyAt(16, schemeBuf);
        scannedIndexBytes += schemeTableBytes;

        var schemes = new List<SchemeRecord>((int)schemeCount);
        long sectionStartMin = checked(16L + schemeTableBytes);
        for (int i = 0; i < (int)schemeCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            int p = i * 16;
            ulong schemeHash = BinaryPrimitives.ReadUInt64LittleEndian(schemeBuf.AsSpan(p));
            uint idxOff = U32(schemeBuf, p + 8);
            uint entryCnt = U32(schemeBuf, p + 12);
            if (entryCnt == 0) continue;
            if (idxOff < sectionStartMin || checked((long)idxOff + entryCnt * 16L) > idxSource.Length)
                continue;
            schemes.Add(new SchemeRecord(schemeHash, idxOff, entryCnt));
        }

        if (schemes.Count == 0)
            return result;

        List<(ulong Hash, uint NameOff, uint NameLen)>? bestMatches = null;
        if (hasPreferredMasterKey)
        {
            SchemeRecord? matchedScheme = FindMatchingScheme(schemes, preferredMasterKey);
            if (matchedScheme is not null)
            {
                bestMatches = CollectMatchesFromScheme(
                    idxSource, matchedScheme, targetHashes, ref scannedIndexBytes, limits, ct);
            }
        }
        else
        {
            // Unpacked-only archive: pick the scheme with the highest count of valid matching entries.
            int bestScore = 0;
            Dictionary<ulong, RawEntry>? entryByHash = null;
            foreach (var scheme in schemes)
            {
                ct.ThrowIfCancellationRequested();
                var matches = CollectMatchesFromScheme(
                    idxSource, scheme, targetHashes, ref scannedIndexBytes, limits, ct);
                if (matches.Count <= bestScore) continue;

                entryByHash ??= BuildFirstUnpackedMap(allEntries);
                if (!VerifySchemeSampleBounds(matches, entryByHash, datSource, archiveLength, offsetXorKey, ct))
                    continue;

                bestScore = matches.Count;
                bestMatches = matches;
                if (bestScore >= targetHashes.Count)
                    break;
            }
        }

        if (bestMatches is null || bestMatches.Count == 0)
            return result;

        // Sort by NCFileMap.dat offset ascending so string reads are sequential and never load the full 9 MB file.
        bestMatches.Sort((a, b) => a.NameOff.CompareTo(b.NameOff));
        long metadataBytes = 0;
        byte[] nameBuf = new byte[MaxFileMapNameBytes];
        foreach (var (hash, nameOff, nameLen) in bestMatches)
        {
            ct.ThrowIfCancellationRequested();
            if (nameLen == 0 || nameLen > MaxFileMapNameBytes)
                continue;
            if (checked((long)nameOff + nameLen) > datSource.Length)
                continue;

            metadataBytes = checked(metadataBytes + checked((long)nameLen));
            Size(metadataBytes, limits.MaxMetadataBytes);

            Span<byte> span = nameBuf.AsSpan(0, (int)nameLen);
            datSource.ReadExactlyAt(nameOff, span);
            byte[] rawBytes = span.ToArray();
            string decoded = Sjis.GetString(rawBytes);
            string normalized = XuseSupport.NormalizeSafePath(decoded);
            long utf16Bytes = checked((long)normalized.Length * 2L);
            if (utf16Bytes > nameLen)
            {
                metadataBytes = checked(metadataBytes + (utf16Bytes - nameLen));
                Size(metadataBytes, limits.MaxMetadataBytes);
            }
            result[hash] = new ResolvedName(normalized, rawBytes);
        }

        return result;
    }

    private static SchemeRecord? FindMatchingScheme(List<SchemeRecord> schemes, ulong masterKey)
    {
        foreach (var s in schemes)
            if (s.SchemeHash == masterKey)
                return s;

        uint low32 = (uint)masterKey;
        if (masterKey != 0 && masterKey != low32)
        {
            foreach (var s in schemes)
                if (s.SchemeHash == low32)
                    return s;
        }
        return null;
    }

    private static Dictionary<ulong, RawEntry> BuildFirstUnpackedMap(IReadOnlyList<RawEntry> entries)
    {
        var map = new Dictionary<ulong, RawEntry>();
        foreach (var e in entries)
            if (!e.Packed && !map.ContainsKey(e.Hash))
                map[e.Hash] = e;
        return map;
    }

    private static bool VerifySchemeSampleBounds(
        List<(ulong Hash, uint NameOff, uint NameLen)> matches,
        Dictionary<ulong, RawEntry> entryByHash,
        IBinarySource datSource,
        long archiveLength,
        uint offsetXorKey,
        CancellationToken ct)
    {
        int checkedCount = 0;
        int validCount = 0;
        byte[] buf = new byte[MaxFileMapNameBytes];
        foreach (var (hash, nameOff, nameLen) in matches)
        {
            ct.ThrowIfCancellationRequested();
            if (!entryByHash.TryGetValue(hash, out var entry)) continue;
            if (nameLen == 0 || nameLen > MaxFileMapNameBytes || checked((long)nameOff + nameLen) > datSource.Length)
                continue;
            Span<byte> nb = buf.AsSpan(0, (int)nameLen);
            datSource.ReadExactlyAt(nameOff, nb);
            long off = entry.RawOffset ^ offsetXorKey ^ nb[nb.Length >> 1];
            long sz = entry.RawSize ^ nb[nb.Length >> 2];
            checkedCount++;
            if (off >= 0 && sz >= 0 && checked(off + sz) <= archiveLength)
                validCount++;
            if (checkedCount >= 16)
                break;
        }
        return validCount > 0 && validCount * 2 >= checkedCount;
    }

    private static List<(ulong Hash, uint NameOff, uint NameLen)> CollectMatchesFromScheme(
        IBinarySource idxSource,
        SchemeRecord scheme,
        IReadOnlySet<ulong> targetHashes,
        ref long scannedIndexBytes,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var matches = new List<(ulong Hash, uint NameOff, uint NameLen)>();
        long sectionOffset = scheme.IdxOffset;
        long sectionBytes = checked((long)scheme.EntryCount * 16L);

        // Fast binary-search path for small queries on sorted sections (zero full-section load).
        if (targetHashes.Count <= 64 && IsLikelySorted(idxSource, sectionOffset, scheme.EntryCount))
        {
            bool allSorted = true;
            foreach (ulong h in targetHashes)
            {
                ct.ThrowIfCancellationRequested();
                long estBudget = checked(scannedIndexBytes + 16L);
                if (estBudget > limits.MaxIndexBytes)
                    return matches;

                var status = BinarySearchSortedSection(
                    idxSource, sectionOffset, scheme.EntryCount, h,
                    out uint nameOff, out uint nameLen, ref scannedIndexBytes, limits.MaxIndexBytes, ct);
                if (status == BinarySearchStatus.Unsorted)
                {
                    allSorted = false;
                    matches.Clear();
                    break;
                }
                if (status == BinarySearchStatus.Found)
                    matches.Add((h, nameOff, nameLen));
            }
            if (allSorted)
                return matches;
        }

        // Bounded chunked streaming scan (handles unsorted real GARbro NCFileMap.idx without loading the full 8 MB file).
        long chunkBudget = Math.Min(MaxChunkBytes, Math.Max(16L, limits.MaxMemoryCacheBytes));
        int chunkSize = (int)((chunkBudget / 16L) * 16L);
        if (chunkSize < 16)
            return matches;

        byte[] chunk = new byte[chunkSize];
        var found = new HashSet<ulong>();
        long offset = 0;
        while (offset < sectionBytes && found.Count < targetHashes.Count)
        {
            ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min(chunkSize, sectionBytes - offset);
            if (checked(scannedIndexBytes + want) > limits.MaxIndexBytes)
                break;

            idxSource.ReadExactlyAt(sectionOffset + offset, chunk.AsSpan(0, want));
            scannedIndexBytes += want;

            for (int p = 0; p + 16 <= want; p += 16)
            {
                ulong h = BinaryPrimitives.ReadUInt64LittleEndian(chunk.AsSpan(p));
                if (targetHashes.Contains(h) && found.Add(h))
                {
                    uint nameOff = U32(chunk, p + 8);
                    uint nameLen = U32(chunk, p + 12);
                    matches.Add((h, nameOff, nameLen));
                }
            }
            offset += want;
        }
        return matches;
    }

    private static bool IsLikelySorted(IBinarySource idxSource, long sectionOffset, uint entryCount)
    {
        if (entryCount == 0) return false;
        if (entryCount == 1) return true;
        Span<byte> buf = stackalloc byte[8];
        idxSource.ReadExactlyAt(sectionOffset, buf);
        ulong first = BinaryPrimitives.ReadUInt64LittleEndian(buf);
        idxSource.ReadExactlyAt(sectionOffset + (long)(entryCount / 2) * 16L, buf);
        ulong mid = BinaryPrimitives.ReadUInt64LittleEndian(buf);
        idxSource.ReadExactlyAt(sectionOffset + (long)(entryCount - 1) * 16L, buf);
        ulong last = BinaryPrimitives.ReadUInt64LittleEndian(buf);
        return first <= mid && mid <= last;
    }

    internal static BinarySearchStatus BinarySearchSortedSection(
        IBinarySource idxSource,
        long sectionOffset,
        uint entryCount,
        ulong targetHash,
        out uint nameOffset,
        out uint nameLength,
        ref long scannedIndexBytes,
        long maxIndexBytes,
        CancellationToken ct)
    {
        nameOffset = 0;
        nameLength = 0;
        if (entryCount == 0) return BinarySearchStatus.NotFound;

        Span<byte> rec = stackalloc byte[16];
        long lo = 0;
        long hi = entryCount - 1L;
        ulong loBound = 0;
        ulong hiBound = ulong.MaxValue;
        bool hasLo = false;
        bool hasHi = false;

        while (lo <= hi)
        {
            ct.ThrowIfCancellationRequested();
            if (checked(scannedIndexBytes + 16L) > maxIndexBytes)
                return BinarySearchStatus.NotFound;

            long mid = lo + ((hi - lo) >> 1);
            idxSource.ReadExactlyAt(sectionOffset + mid * 16L, rec);
            scannedIndexBytes += 16;

            ulong cur = BinaryPrimitives.ReadUInt64LittleEndian(rec);
            if ((hasLo && cur < loBound) || (hasHi && cur > hiBound))
                return BinarySearchStatus.Unsorted;

            if (cur == targetHash)
            {
                nameOffset = U32(rec, 8);
                nameLength = U32(rec, 12);
                return BinarySearchStatus.Found;
            }
            if (cur < targetHash)
            {
                loBound = cur;
                hasLo = true;
                lo = mid + 1;
            }
            else
            {
                hiBound = cur;
                hasHi = true;
                hi = mid - 1;
            }
        }
        return BinarySearchStatus.NotFound;
    }

    internal static (ulong MasterKey, bool XorUnflaggedPacked) DetectMasterKey(
        IBinarySource source,
        RawEntry probe,
        uint offsetXorKey,
        OperationContext context,
        bool allowSmallerUnpacked = false)
    {
        long budget = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        long probeOffset = probe.RawOffset ^ offsetXorKey;
        if (probeOffset < 0 || probe.RawSize < 6 || checked(probeOffset + probe.RawSize) > source.Length)
            return (0ul, false);
        if (probe.RawSize > budget)
            return (0ul, false);

        byte[] sample = source.ReadBytesAt(probeOffset, (int)probe.RawSize);

        bool TryCandidate(byte[] raw, bool doXor, uint xorKey)
        {
            byte[] buf = (byte[])raw.Clone();
            if (doXor) DecryptDwords(buf, xorKey, context.CancellationToken);
            if (!LooksLikeZlibHeader(buf)) return false;
            try
            {
                long remainingBudget = budget - buf.Length;
                if (remainingBudget <= 0) return false;
                _ = InflateBounded(buf, remainingBudget, probe.RawUnpacked, context.CancellationToken, allowSmallerUnpacked);
                return true;
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure)
            {
                return false;
            }
        }

        if (probe.Flags != 6 && TryCandidate(sample, false, 0))
            return (0ul, false);

        if (TryCandidate(sample, true, (uint)probe.Hash))
            return (0ul, true);

        foreach (var sc in Wave1Schemes.NonColorSchemes.Value)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (sc.IgnoreScriptKey || sc.IsCrc32 || sc.Hash == 0) continue;
            uint key = unchecked((uint)(probe.Hash ^ sc.Hash));
            if (TryCandidate(sample, true, key))
                return (sc.Hash, true);
        }
        return (0ul, false);
    }

    internal static bool LooksLikeZlibHeader(ReadOnlySpan<byte> buf) =>
        buf.Length >= 6 && buf[0] == 0x78 && (((buf[0] << 8) | buf[1]) % 31 == 0);

    internal static void DecryptDwords(byte[] data, uint key, CancellationToken ct)
    {
        int words = data.Length / 4;
        for (int i = 0; i < words; i++)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            int o = i * 4;
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(o), v);
        }
    }

    internal static void DecryptWithName(byte[] data, byte[] name, CancellationToken ct)
    {
        if (name.Length <= 1) return;
        int blockLength = data.Length / name.Length;
        int n = 0;
        for (int i = 0; i < name.Length - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            byte k = name[i];
            for (int j = 0; j < blockLength; j++)
            {
                if ((j & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                data[n++] ^= k;
            }
        }
    }

    internal static byte[] InflateBounded(
        byte[] packed,
        long maxOutputBytes,
        long expectedUnpacked,
        CancellationToken ct,
        bool allowSmallerUnpacked = false)
    {
        Require(packed.Length >= 6, "Truncated zlib stream.");
        Require(maxOutputBytes >= 0, "Compressed entry exceeds memory budget.");
        Require(expectedUnpacked >= 0, "Invalid negative expected unpacked size.");
        if (expectedUnpacked > 0 && expectedUnpacked > maxOutputBytes)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Size {expectedUnpacked} exceeds the configured limit.");

        using var z = new ZLibStream(new MemoryStream(packed, false), CompressionMode.Decompress);
        int initial = expectedUnpacked > 0 && expectedUnpacked <= Math.Min(maxOutputBytes, 1024 * 1024) ? (int)expectedUnpacked : 0;
        using var output = new MemoryStream(initial);
        int chunkSize = (int)Math.Clamp(maxOutputBytes, 1, 16384);
        byte[] chunk = new byte[chunkSize];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = z.Read(chunk, 0, chunk.Length);
            if (read == 0) break;
            total = checked(total + read);
            Size(total, maxOutputBytes);
            if (expectedUnpacked > 0 && total > expectedUnpacked)
                throw new InvalidDataException("Inflated zlib payload exceeds declared unpacked size.");
            output.Write(chunk, 0, read);
        }
        Require(z.ReadByte() == -1, "Invalid zlib length or checksum.");
        byte[] inflated = output.ToArray();
        if (expectedUnpacked > 0)
        {
            if (allowSmallerUnpacked)
                Require(inflated.Length <= expectedUnpacked, "Inflated zlib payload exceeds declared unpacked size.");
            else
                Require(inflated.Length == expectedUnpacked, "Inflated zlib payload length does not match declared unpacked size.");
        }
        Require(BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(^4)) == Adler(inflated),
            "Invalid zlib length or checksum.");
        return inflated;
    }

    internal static bool TryParseMasterKey(string? text, string keyName, out ulong key, out bool explicitZero)
    {
        key = 0;
        explicitZero = false;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (trimmed is "0" || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            explicitZero = true;
            return true;
        }
        foreach (var sc in Wave1Schemes.NonColorSchemes.Value)
        {
            if (string.Equals(sc.Key, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(sc.Title, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                key = sc.IgnoreScriptKey ? 0ul : sc.Hash;
                explicitZero = key == 0;
                return true;
            }
        }
        string hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out key))
        {
            explicitZero = key == 0;
            return true;
        }
        throw new InvalidDataException($"Invalid {keyName} (expected 64-bit hex hash or scheme title).");
    }

    internal static Dictionary<ulong, ResolvedName> LoadFileList(string? text, long maxBytes, CancellationToken ct)
    {
        var map = new Dictionary<ulong, ResolvedName>();
        if (string.IsNullOrWhiteSpace(text)) return map;
        long used = 0;
        ReadOnlySpan<char> remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int nl = remaining.IndexOfAny('\r', '\n');
            ReadOnlySpan<char> rawLine;
            if (nl < 0)
            {
                rawLine = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }
            else
            {
                rawLine = remaining[..nl];
                remaining = remaining[(nl + 1)..];
            }

            ReadOnlySpan<char> trimmed = rawLine.Trim();
            if (trimmed.IsEmpty) continue;
            used = checked(used + checked((long)trimmed.Length * 2L));
            Size(used, maxBytes);
            string line = trimmed.ToString();
            string normalized = XuseSupport.NormalizeSafePath(line);
            byte[] bytes = Sjis.GetBytes(line);
            map[MiraiAcvArchiveFormat.ComputeCrc64(bytes)] = new ResolvedName(normalized, bytes);
        }
        return map;
    }

    internal static async ValueTask<IArchiveSession> BuildSessionAsync(
        ClassicFormat format,
        string virtualName,
        IBinarySource source,
        int headerOffset,
        uint offsetXorKey,
        string fileListKeyName,
        string masterKeyName,
        string? fileListText,
        string? masterKeyText,
        OperationContext context)
    {
        var ct = context.CancellationToken;
        var limits = context.Limits;
        ct.ThrowIfCancellationRequested();

        Require(source.Length >= headerOffset + 21, $"Truncated {format.DisplayName} directory.");
        uint rawCount = source.ReadUInt32LE(headerOffset - 4) ^ (headerOffset == 8 ? AcvSignatureKey : NonColorSignatureKey);
        if (rawCount == 0 || rawCount > limits.MaxEntryCount)
            throw new FormatFailure(DiagnosticCode.ProtectedResource, $"Unrecognized or corrupted {format.DisplayName} entry count.");

        int count = Size(rawCount, limits.MaxEntryCount);
        long tableBytes = Size(count * 21L, limits.MaxIndexBytes);
        Size(tableBytes, limits.MaxMemoryCacheBytes);
        Bounds(headerOffset, tableBytes, source.Length);
        byte[] table = source.ReadBytesAt(headerOffset, (int)tableBytes);

        var fileMap = LoadFileList(fileListText, limits.MaxMetadataBytes, ct);
        bool hasExplicitKey = TryParseMasterKey(masterKeyText, masterKeyName, out ulong explicitMasterKey, out bool explicitZero);

        var rawEntries = new RawEntry[count];
        var allHashes = new HashSet<ulong>();
        RawEntry? firstPacked = null;
        for (int i = 0, p = 0; i < count; i++, p += 21)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(p));
            int flags = table[p + 8] ^ (byte)hash;
            uint offset = U32(table, p + 9) ^ (uint)hash;
            uint size = U32(table, p + 13) ^ (uint)hash;
            uint unpacked = U32(table, p + 17) ^ (uint)hash;
            bool packed = (flags & 2) != 0;
            var entry = new RawEntry(i, hash, flags, offset, size, unpacked, packed);
            rawEntries[i] = entry;
            allHashes.Add(hash);
            if (packed)
            {
                long resolvedOff = offset ^ offsetXorKey;
                if (firstPacked is null && size >= 6 && resolvedOff >= 0 && checked(resolvedOff + size) <= source.Length)
                    firstPacked = entry;
            }
        }

        bool isAcv1 = headerOffset == 8;
        ulong masterKey = 0;
        bool hasDetectedMasterKey = false;
        bool xorUnflaggedPacked = false;
        if (hasExplicitKey)
        {
            masterKey = explicitZero ? 0ul : explicitMasterKey;
            hasDetectedMasterKey = !explicitZero;
        }
        else if (firstPacked is not null)
        {
            (masterKey, xorUnflaggedPacked) = DetectMasterKey(source, firstPacked, offsetXorKey, context, allowSmallerUnpacked: true);
            hasDetectedMasterKey = masterKey != 0;
        }

        bool allowSmallerUnpacked = isAcv1;
        if (!allowSmallerUnpacked && masterKey != 0)
        {
            foreach (var sc in Wave1Schemes.NonColorSchemes.Value)
            {
                if (sc.Hash == masterKey && sc.AllowSmallerUnpacked)
                {
                    allowSmallerUnpacked = true;
                    break;
                }
            }
        }

        if (fileMap.Count == 0 && allHashes.Count > 0)
        {
            fileMap = TryResolveFromBuiltIn(
                allHashes,
                masterKey,
                hasDetectedMasterKey,
                rawEntries,
                source.Length,
                offsetXorKey,
                context);
            if (context.CompanionResolver is not null)
            {
                var companionMap = await TryResolveFromCompanionAsync(
                    context.CompanionResolver,
                    allHashes,
                    masterKey,
                    hasDetectedMasterKey,
                    rawEntries,
                    source.Length,
                    offsetXorKey,
                    context).ConfigureAwait(false);
                foreach (var pair in companionMap)
                    fileMap[pair.Key] = pair.Value;
            }
        }

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<NonColorEntry>();
        long metadataBytes = 0;
        foreach (var entry in rawEntries)
        {
            ct.ThrowIfCancellationRequested();
            bool hasName = fileMap.TryGetValue(entry.Hash, out var nameInfo);
            string entryPath = hasName
                ? XuseSupport.DeduplicatePath(nameInfo!.NormalizedPath, usedPaths, nextSuffix)
                : XuseSupport.DeduplicatePath(FormattableString.Invariant($"{entry.Index:D5}#{entry.Hash:X16}"), usedPaths, nextSuffix);

            long offset = entry.RawOffset ^ offsetXorKey;
            long size = entry.RawSize;
            long unpacked = entry.RawUnpacked;
            if (!entry.Packed)
            {
                if (!hasName) continue;
                byte[] nb = nameInfo!.RawSjisBytes;
                offset ^= nb[nb.Length >> 1];
                size ^= nb[nb.Length >> 2];
                unpacked ^= nb[nb.Length >> 3];
                if (offset < 0 || size < 0 || checked(offset + size) > source.Length) continue;

                metadataBytes = checked(metadataBytes + checked((long)entryPath.Length * 2L));
                Size(metadataBytes, limits.MaxMetadataBytes);

                if (size == 0 || entry.Flags == 0)
                {
                    entries.Add(new NonColorEntry(entryPath, offset, size, size, null));
                }
                else
                {
                    byte[] capturedName = nb;
                    long capOff = offset;
                    long capSize = size;
                    entries.Add(new NonColorEntry(entryPath, capOff, capSize, capSize, ctx =>
                    {
                        long budget = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] data = Bytes(source, capOff, capSize, budget, ctx.CancellationToken);
                        DecryptWithName(data, capturedName, ctx.CancellationToken);
                        return data;
                    }));
                }
                continue;
            }

            if (offset < 0 || size <= 0 || checked(offset + size) > source.Length) continue;
            metadataBytes = checked(metadataBytes + checked((long)entryPath.Length * 2L));
            Size(metadataBytes, limits.MaxMetadataBytes);

            bool shouldXor = masterKey != 0 || entry.Flags == 6 || xorUnflaggedPacked;
            uint xorKey = masterKey != 0 ? unchecked((uint)(entry.Hash ^ masterKey)) : (uint)entry.Hash;
            long declaredUnpacked = unpacked > 0 ? unpacked : size;
            long capOffP = offset;
            long capSizeP = size;
            long capUnpP = unpacked;
            entries.Add(new NonColorEntry(entryPath, capOffP, capSizeP, declaredUnpacked, ctx =>
            {
                if (declaredUnpacked > ctx.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                long cacheBudget = ctx.Limits.MaxMemoryCacheBytes;
                // Validate combined packed + declared unpacked buffer budget before allocating decompression buffers.
                Size(checked(capSizeP + (capUnpP > 0 ? capUnpP : 0)), cacheBudget);
                byte[] data = Bytes(source, capOffP, capSizeP, cacheBudget, ctx.CancellationToken);
                if (shouldXor) DecryptDwords(data, xorKey, ctx.CancellationToken);
                long maxOut = Math.Min(ctx.Limits.MaxExtractionBytes, checked(cacheBudget - data.Length));
                return InflateBounded(data, maxOut, capUnpP, ctx.CancellationToken, allowSmallerUnpacked: allowSmallerUnpacked);
            }));
        }

        if (entries.Count == 0)
        {
            throw new FormatFailure(
                DiagnosticCode.KeyRequired,
                $"{format.DisplayName} archive contains only unpacked entries; provide NCFileMap.idx/NCFileMap.dat or {fileListKeyName} to recover offsets, sizes, and entry keys.",
                new ProtectionRequirement(
                    format.FormatId,
                    format.DisplayName,
                    $"{format.DisplayName} archive contains only unpacked entries; provide NCFileMap.idx/NCFileMap.dat or {fileListKeyName} to recover offsets, sizes, and entry keys.",
                    [
                        new ProtectionParameterSpec(fileListKeyName, fileListKeyName, "Shift-JIS entry filename list (one path per line)."),
                        new ProtectionParameterSpec(masterKeyName, masterKeyName, "64-bit hex master hash key or built-in scheme title.")
                    ]));
        }

        return new NonColorSession(format, virtualName, source, entries);
    }

    internal sealed record NonColorEntry(
        string Path,
        long Offset,
        long Size,
        long UnpackedSize,
        Func<OperationContext, byte[]>? Decode);

    internal sealed class NonColorSession(
        ClassicFormat format,
        string sourceName,
        IBinarySource source,
        List<NonColorEntry> entries) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.Path,
                    item.Path,
                    item.Size,
                    item.UnpackedSize,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, "Invalid entry ID.");
                var item = entries[(int)entryId.Value];
                if (item.UnpackedSize > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                IBinarySource result = item.Decode is null
                    ? source.Slice(item.Offset, item.Size)
                    : new MemoryBinarySource(item.Decode(context));
                return ValueTask.FromResult(Result<IBinarySource>.Ok(result));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException e)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, e.Message, sourceName));
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync()
            : ValueTask.CompletedTask;
    }
}

/// <summary>
/// NonColor / Minato DAT archive reader (signature key 0x26ACA46E, CRC64-hashed 21-byte records).
/// Reference: MIT GARbro-Mod (ArcFormats/NonColor/ArcDAT.cs, ArcMinato.cs).
/// </summary>
public sealed class NonColorDatArchiveFormat()
    : ClassicFormat("archive.noncolor.dat", "NonColor DAT", "NonColor", ".dat"), IArchiveFormat
{
    private const int HeaderSize = 4;
    private const int RecordSize = 21;
    private const int MaxProbeEntries = 4;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < HeaderSize + RecordSize || source.Length < HeaderSize + RecordSize)
            return false;

        uint count = source.ReadUInt32LE(0) ^ NonColorFileMap.NonColorSignatureKey;
        if (count == 0 || count > limits.MaxEntryCount)
            return false;

        long tableBytes = checked((long)count * RecordSize);
        long tableEnd = checked(HeaderSize + tableBytes);
        if (tableBytes > limits.MaxIndexBytes || tableEnd > source.Length)
            return false;

        long probeCount = Math.Min(count, Math.Min(MaxProbeEntries, (limits.MaxProbeBytes - HeaderSize) / RecordSize));
        if (probeCount <= 0)
            return false;

        byte[] buf = new byte[(int)(probeCount * RecordSize)];
        source.ReadExactlyAt(HeaderSize, buf);

        for (int i = 0; i < probeCount; i++)
        {
            ReadOnlySpan<byte> rec = buf.AsSpan(i * RecordSize, RecordSize);
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(rec);
            int flags = rec[8] ^ (byte)hash;
            if ((flags & ~7) != 0)
                return false;

            uint off = U32(rec, 9) ^ (uint)hash;
            uint psz = U32(rec, 13) ^ (uint)hash;
            uint usz = U32(rec, 17) ^ (uint)hash;

            if ((flags & 2) != 0)
            {
                if (psz < 6 || off < tableEnd || checked((long)off + psz) > source.Length)
                    return false;
            }
            else
            {
                // Unpacked entries XOR only the low byte of offset/size/unpacked with filename bytes.
                long minOff = Math.Max(0L, tableEnd - 255L);
                if (off < minOff || off > source.Length + 255L)
                    return false;
                if (psz > source.Length + 255L || checked((long)off + psz) > source.Length + 510L)
                    return false;
                if ((flags & 6) == 0 && (psz ^ usz) > 0xFFu)
                    return false;
            }
        }
        return true;
    }

    protected override bool HasProtection(string name, IBinarySource source) => true;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid NonColor DAT archive header or index.");
            string? fileList = Key(context, "noncolor_filelist") ?? Key(context, "acv_filelist");
            string? masterKey = Key(context, "noncolor_key") ?? Key(context, "acv_key");
            var session = await NonColorFileMap.BuildSessionAsync(
                this,
                virtualName,
                source,
                headerOffset: HeaderSize,
                offsetXorKey: 0u,
                fileListKeyName: "noncolor_filelist",
                masterKeyName: "noncolor_key",
                fileList,
                masterKey,
                context).ConfigureAwait(false);
            return Result<IArchiveSession>.Ok(session);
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
}
