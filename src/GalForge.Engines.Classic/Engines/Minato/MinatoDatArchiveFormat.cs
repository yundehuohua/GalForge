// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Minato CRC32 big-endian DAT (ref ArcFormats/NonColor/ArcMinato.cs) — STRUCTURAL
public sealed class MinatoDatArchiveFormat()
    : ClassicFormat("archive.minato.dat", "Minato DAT", "Minato", ".dat"), IArchiveFormat
{
    private const int HeaderSize = 4;
    private const int RecordSize = 17;
    private const int MaxProbeEntries = 4;

    private static uint ExtendSignedByte(byte v) => unchecked((uint)(int)(sbyte)v);

    private static bool IsPlausibleUnpackedField(uint val, long maxLen) =>
        val <= maxLen + 0xFFL || (~val) <= maxLen + 0xFFL;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < HeaderSize + RecordSize || s.Length < HeaderSize + RecordSize)
            return false;

        uint count = s.ReadUInt32BE(0) ^ NonColorFileMap.NonColorSignatureKey;
        if (count == 0 || count > l.MaxEntryCount) return false;
        long tableBytes = checked((long)count * RecordSize);
        long tableEnd = checked(HeaderSize + tableBytes);
        if (tableBytes > l.MaxIndexBytes || tableEnd > s.Length) return false;

        long probeCount = Math.Min(count, Math.Min(MaxProbeEntries, (l.MaxProbeBytes - HeaderSize) / RecordSize));
        if (probeCount <= 0) return false;
        byte[] buf = Bytes(s, HeaderSize, probeCount * RecordSize, probeCount * RecordSize);
        for (int i = 0; i < probeCount; i++)
        {
            ReadOnlySpan<byte> rec = buf.AsSpan(i * RecordSize, RecordSize);
            uint key = BinaryPrimitives.ReadUInt32BigEndian(rec);
            int flags = rec[4] ^ (byte)key;
            if ((flags & ~7) != 0) return false;
            uint off = BinaryPrimitives.ReadUInt32BigEndian(rec[5..]) ^ key;
            uint psz = BinaryPrimitives.ReadUInt32BigEndian(rec[9..]) ^ key;
            if ((flags & 2) != 0)
            {
                if (psz < 6 || off < tableEnd || checked((long)off + psz) > s.Length)
                    return false;
            }
            else
            {
                if (!IsPlausibleUnpackedField(off, s.Length) || !IsPlausibleUnpackedField(psz, s.Length))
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
            var ct = context.CancellationToken;
            var limits = context.Limits;
            ct.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, limits), "Invalid Minato DAT header or index.");

            uint count = source.ReadUInt32BE(0) ^ NonColorFileMap.NonColorSignatureKey;
            int entryCount = Size(count, limits.MaxEntryCount);
            long tableBytes = Size((long)entryCount * RecordSize, limits.MaxIndexBytes);
            byte[] table = Bytes(source, HeaderSize, tableBytes, limits.MaxIndexBytes, ct);

            var rawEntries = new NonColorFileMap.RawEntry[entryCount];
            var allHashes = new HashSet<ulong>();
            NonColorFileMap.RawEntry? firstPacked = null;
            for (int i = 0, p = 0; i < entryCount; i++, p += RecordSize)
            {
                uint key = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p));
                int flags = table[p + 4] ^ (byte)key;
                uint off = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 5)) ^ key;
                uint psz = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 9)) ^ key;
                uint usz = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(p + 13)) ^ key;
                bool packed = (flags & 2) != 0;
                var rec = new NonColorFileMap.RawEntry(i, key, flags, off, psz, usz, packed);
                rawEntries[i] = rec;
                allHashes.Add(key);
                if (packed && firstPacked is null && psz >= 6 && checked((long)off + psz) <= source.Length)
                    firstPacked = rec;
            }

            string? fileList = Key(context, "minato_filelist") ?? Key(context, "noncolor_filelist");
            string? masterKeyText = Key(context, "minato_key") ?? Key(context, "noncolor_key");
            var fileMap = LoadMinatoFileList(fileList, limits.MaxMetadataBytes, ct);
            bool hasExplicitKey = TryParseMinatoKey(masterKeyText, out ulong explicitKey, out bool explicitZero);

            ulong masterKey = 0;
            bool hasMasterKey = false;
            bool xorUnflaggedPacked = false;
            if (hasExplicitKey)
            {
                masterKey = explicitZero ? 0ul : explicitKey;
                hasMasterKey = !explicitZero;
            }
            else if (firstPacked is not null)
            {
                (masterKey, xorUnflaggedPacked) = DetectMinatoMasterKey(source, firstPacked, context);
                hasMasterKey = masterKey != 0;
            }

            if (fileMap.Count == 0 && allHashes.Count > 0)
            {
                fileMap = NonColorFileMap.TryResolveFromBuiltIn(
                    allHashes, masterKey, hasMasterKey, rawEntries, source.Length, 0u, context);
                if (context.CompanionResolver is not null)
                {
                    var companion = await NonColorFileMap.TryResolveFromCompanionAsync(
                        context.CompanionResolver, allHashes, masterKey, hasMasterKey, rawEntries, source.Length, 0u, context)
                        .ConfigureAwait(false);
                    foreach (var pair in companion)
                        fileMap[pair.Key] = pair.Value;
                }
            }

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var suffixes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<NonColorFileMap.NonColorEntry>();
            long metadataBytes = 0;
            foreach (var entry in rawEntries)
            {
                ct.ThrowIfCancellationRequested();
                bool hasName = fileMap.TryGetValue(entry.Hash, out var nameInfo);
                string entryPath = hasName
                    ? XuseSupport.DeduplicatePath(nameInfo!.NormalizedPath, used, suffixes)
                    : XuseSupport.DeduplicatePath(FormattableString.Invariant($"{entry.Index:D5}#{entry.Hash:X8}"), used, suffixes);

                long off = entry.RawOffset;
                long size = entry.RawSize;
                long unpacked = entry.RawUnpacked;
                if (!entry.Packed)
                {
                    if (!hasName) continue;
                    byte[] nb = nameInfo!.RawSjisBytes;
                    off = entry.RawOffset ^ ExtendSignedByte(nb[nb.Length >> 1]);
                    size = entry.RawSize ^ ExtendSignedByte(nb[nb.Length >> 2]);
                    unpacked = entry.RawUnpacked ^ ExtendSignedByte(nb[nb.Length >> 3]);
                    if (off < 0 || size < 0 || checked(off + size) > source.Length) continue;
                    metadataBytes = checked(metadataBytes + entryPath.Length * 2L);
                    Size(metadataBytes, limits.MaxMetadataBytes);
                    if (size == 0 || entry.Flags == 0)
                    {
                        entries.Add(new NonColorFileMap.NonColorEntry(entryPath, off, size, size, null));
                    }
                    else
                    {
                        byte[] capturedName = nb;
                        long capOff = off, capSize = size;
                        entries.Add(new NonColorFileMap.NonColorEntry(entryPath, capOff, capSize, capSize, ctx =>
                        {
                            long budget = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                            byte[] data = Bytes(source, capOff, capSize, budget, ctx.CancellationToken);
                            NonColorFileMap.DecryptWithName(data, capturedName, ctx.CancellationToken);
                            return data;
                        }));
                    }
                    continue;
                }

                if (off < 0 || size <= 0 || checked(off + size) > source.Length) continue;
                metadataBytes = checked(metadataBytes + entryPath.Length * 2L);
                Size(metadataBytes, limits.MaxMetadataBytes);
                bool shouldXor = masterKey != 0 || entry.Flags == 6 || xorUnflaggedPacked;
                uint xorKey = masterKey != 0 ? unchecked((uint)(entry.Hash ^ masterKey)) : (uint)entry.Hash;
                long declaredUnpacked = unpacked > 0 ? unpacked : size;
                long capOffP = off, capSizeP = size, capUnpP = unpacked;
                entries.Add(new NonColorFileMap.NonColorEntry(entryPath, capOffP, capSizeP, declaredUnpacked, ctx =>
                {
                    if (declaredUnpacked > ctx.Limits.MaxExtractionBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                    long cacheBudget = ctx.Limits.MaxMemoryCacheBytes;
                    Size(checked(capSizeP + (capUnpP > 0 ? capUnpP : 0)), cacheBudget);
                    byte[] data = Bytes(source, capOffP, capSizeP, cacheBudget, ctx.CancellationToken);
                    if (shouldXor) NonColorFileMap.DecryptDwords(data, xorKey, ctx.CancellationToken);
                    long maxOut = Math.Min(ctx.Limits.MaxExtractionBytes, checked(cacheBudget - data.Length));
                    return NonColorFileMap.InflateBounded(data, maxOut, capUnpP, ctx.CancellationToken, allowSmallerUnpacked: true);
                }));
            }

            if (entries.Count == 0)
                throw Protected(true, "minato_filelist", "minato_key");

            return Result<IArchiveSession>.Ok(new NonColorFileMap.NonColorSession(this, virtualName, source, entries));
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

    private static Dictionary<ulong, NonColorFileMap.ResolvedName> LoadMinatoFileList(string? text, long maxBytes, CancellationToken ct)
    {
        var map = new Dictionary<ulong, NonColorFileMap.ResolvedName>();
        if (string.IsNullOrWhiteSpace(text)) return map;
        long used = 0;
        ReadOnlySpan<char> remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int nl = remaining.IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line = (nl < 0 ? remaining : remaining[..nl]).Trim();
            remaining = nl < 0 ? ReadOnlySpan<char>.Empty : remaining[(nl + 1)..];
            if (line.IsEmpty) continue;
            used = checked(used + line.Length * 2L);
            Size(used, maxBytes);
            string s = line.ToString();
            string normalized = Wave6Batch4Helper.NormalizeRelativePath(s);
            byte[] raw = Sjis.GetBytes(s);
            byte[] lowered = (byte[])raw.Clone();
            Wave6Batch4Helper.ToLowerShiftJisInPlace(lowered);
            uint hash = Wave2.Crc32(lowered);
            map[hash] = new NonColorFileMap.ResolvedName(normalized, raw);
        }
        return map;
    }

    private static bool TryParseMinatoKey(string? text, out ulong key, out bool explicitZero)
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
            if (sc.IsCrc32 && (string.Equals(sc.Key, trimmed, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(sc.Title, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                key = sc.IgnoreScriptKey ? 0ul : sc.Hash;
                explicitZero = key == 0;
                return true;
            }
        }
        string hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint u32))
        {
            key = u32;
            explicitZero = key == 0;
            return true;
        }
        throw new InvalidDataException("Invalid minato_key (expected 32-bit hex hash or built-in scheme name).");
    }

    private static (ulong MasterKey, bool XorUnflaggedPacked) DetectMinatoMasterKey(
        IBinarySource source,
        NonColorFileMap.RawEntry probe,
        OperationContext context)
    {
        long budget = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
        if (probe.RawSize < 6 || probe.RawSize > budget || checked((long)probe.RawOffset + probe.RawSize) > source.Length)
            return (0ul, false);

        byte[] sample = source.ReadBytesAt(probe.RawOffset, (int)probe.RawSize);

        bool TryCandidate(bool doXor, uint xorKey)
        {
            byte[] buf = (byte[])sample.Clone();
            if (doXor) NonColorFileMap.DecryptDwords(buf, xorKey, context.CancellationToken);
            if (!NonColorFileMap.LooksLikeZlibHeader(buf)) return false;
            try
            {
                long rem = budget - buf.Length;
                if (rem <= 0) return false;
                _ = NonColorFileMap.InflateBounded(buf, rem, probe.RawUnpacked, context.CancellationToken, allowSmallerUnpacked: true);
                return true;
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure)
            {
                return false;
            }
        }

        if (probe.Flags != 6 && TryCandidate(false, 0))
            return (0ul, false);
        if (TryCandidate(true, (uint)probe.Hash))
            return (0ul, true);
        foreach (var sc in Wave1Schemes.NonColorSchemes.Value)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!sc.IsCrc32 || sc.IgnoreScriptKey || sc.Hash == 0) continue;
            if (TryCandidate(true, unchecked((uint)(probe.Hash ^ sc.Hash))))
                return (sc.Hash, true);
        }
        return (0ul, false);
    }
}
