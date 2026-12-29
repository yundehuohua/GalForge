using System.Buffers.Binary;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Recovers Cxdec parameters from a companion TPM plugin. Newer TPMs keep the CxProgram
/// generator in an obfuscated <c>.decc</c> PE section (or occasionally store it decoded);
/// mask/offset constants and the three branch-order switch tables can be read statically.
/// </summary>
internal static class Xp3TpmSchemeRecovery
{
    private const long MaxTpmBytes = 16L * 1024 * 1024;
    private const int MaxTpmCandidates = 32;
    private const int MaxSeedSearchDistance = 320;

    private static ReadOnlySpan<byte> LcgPattern => [0x81, 0xc1, 0x01, 0x1b, 0x00, 0x00];
    private static ReadOnlySpan<byte> DecodeJumpPattern => [0xff, 0x24, 0x8d];
    private static ReadOnlySpan<byte> PrologMarker => [0xb9, 0x03, 0x00, 0x00, 0x00, 0xf7, 0xf1];
    private static ReadOnlySpan<byte> OddMarker => [0xb9, 0x06, 0x00, 0x00, 0x00, 0xf7, 0xf1];
    private static ReadOnlySpan<byte> EvenMarker => [0x83, 0xe0, 0x07, 0x83, 0xf8, 0x07];
    private static ReadOnlySpan<byte> EvenJumpPattern => [0xff, 0x24, 0x85];
    private static ReadOnlySpan<byte> OddJumpPattern => [0xff, 0x24, 0x95];
    private static ReadOnlySpan<byte> AndEdiPattern => [0x81, 0xe7];
    private static ReadOnlySpan<byte> AddEdiPattern => [0x81, 0xc7];

    private readonly record struct PeSection(
        string Name,
        uint VirtualSize,
        uint VirtualAddress,
        uint RawSize,
        uint RawOffset);

    private sealed record PeInfo(
        uint ImageBase,
        List<PeSection> Sections,
        int DeccRawOffset,
        int DeccLength,
        uint DeccRva);

    private readonly record struct TpmCandidate(string ReferencePath, string? HostPath, string FileName);

    internal static List<IXp3Transform> CreateCandidates(string archiveName, OperationContext context)
    {
        var candidates = new List<IXp3Transform>();
        CancellationToken cancellationToken = context.CancellationToken;
        try
        {
            foreach (TpmCandidate candidate in EnumerateTpmFiles(archiveName, context))
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[]? bytes = TryReadTpm(candidate, context);
                if (bytes is null) continue;
                Xp3KnownCxScheme? scheme = TryParseTpm(bytes, candidate.FileName);
                if (scheme is null) continue;
                try
                {
                    candidates.Add(Xp3CryptoScheme.CreateKnownCxDec(scheme));
                }
                catch (InvalidDataException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or ArgumentException)
        {
        }
        return candidates;
    }

    internal static Xp3KnownCxScheme? TryParseTpm(byte[] data, string fileName)
    {
        try
        {
            if (!TryReadPe(data, out PeInfo? pe) || pe is null) return null;
            uint[]? controlBlock = Xp3KnownCxSchemes.TryExtractControlBlock(data);
            if (controlBlock is null) return null;

            ReadOnlySpan<byte> raw = data.AsSpan(pe.DeccRawOffset, pe.DeccLength);
            if (raw.Length < 8) return null;

            byte[] decoded;
            uint? seed = null;
            if (raw.Length >= 3 && raw[0] == 0x6a && raw[1] == 0xff && raw[2] == 0x68)
            {
                decoded = raw.ToArray();
                if (TryFindSeed(data, out int lcgIndex, out uint foundSeed))
                    seed = foundSeed;
            }
            else if (TryDecodeDecc(data, pe, raw, out byte[]? decodedBytes, out uint decodedSeed))
            {
                decoded = decodedBytes;
                seed = decodedSeed;
            }
            else
            {
                return null;
            }

            if (!TryFindMaskOffset(decoded, seed, out uint mask, out uint offset)) return null;
            uint decodedBaseVa = unchecked(pe.ImageBase + pe.DeccRva);
            if (!TryExtractOrders(decoded, decodedBaseVa,
                    out byte[]? prolog, out byte[]? odd, out byte[]? even))
                return null;

            string name = string.IsNullOrWhiteSpace(fileName) ? "companion TPM" : Path.GetFileName(fileName);
            return new Xp3KnownCxScheme(
                $"TPM:{name}",
                mask,
                offset,
                prolog!,
                odd!,
                even!,
                StartupTjsNotEncrypted: false,
                ObfuscatedIndex: false,
                ControlBlock: controlBlock,
                TpmFileName: name);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException
                                       or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static List<TpmCandidate> EnumerateTpmFiles(string archiveName, OperationContext context)
    {
        var result = new List<TpmCandidate>();
        var seenReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenHostPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (context.CompanionResolver is IHostCompanionDirectory { HostDirectory: { } hostDirectory })
        {
            AddHostDirectoryCandidates(hostDirectory, result, seenHostPaths);
        }
        else if (context.CompanionResolver is { } resolver)
        {
            AddResolverCandidates(resolver, context, result, seenReferences);
        }
        else if (!string.IsNullOrWhiteSpace(archiveName))
        {
            string? directory = null;
            try
            {
                if (Path.IsPathRooted(archiveName) || File.Exists(archiveName))
                    directory = Path.GetDirectoryName(Path.GetFullPath(archiveName));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
            if (!string.IsNullOrEmpty(directory))
                AddHostDirectoryCandidates(directory, result, seenHostPaths);
        }
        return result;
    }

    private static void AddHostDirectoryCandidates(
        string startDirectory,
        List<TpmCandidate> result,
        HashSet<string> seenHostPaths)
    {
        var directories = new List<string>(3);
        string? current;
        try
        {
            current = Path.GetFullPath(startDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }
        for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(current); depth++)
        {
            if (!Directory.Exists(current) || SafePathValidator.IsReparsePoint(current)) break;
            directories.Add(current);
            current = Path.GetDirectoryName(current);
        }

        foreach (string directory in directories)
        {
            foreach (string candidateDir in new[] { Path.Combine(directory, "plugin"), directory })
            {
                if (!Directory.Exists(candidateDir) || SafePathValidator.IsReparsePoint(candidateDir))
                    continue;
                IEnumerable<string> paths;
                try
                {
                    paths = Directory.EnumerateFiles(candidateDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (string path in paths)
                {
                    if (!path.EndsWith(".tpm", StringComparison.OrdinalIgnoreCase)) continue;
                    string fullPath;
                    try
                    {
                        fullPath = Path.GetFullPath(path);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        continue;
                    }
                    if (!seenHostPaths.Add(fullPath)) continue;
                    if (SafePathValidator.IsReparsePoint(fullPath)) continue;
                    result.Add(new TpmCandidate(fullPath, fullPath, Path.GetFileName(fullPath)));
                    if (result.Count >= MaxTpmCandidates) return;
                }
            }
        }
    }

    private static void AddResolverCandidates(
        ICompanionResolver resolver,
        OperationContext context,
        List<TpmCandidate> result,
        HashSet<string> seenReferences)
    {
        CancellationToken cancellationToken = context.CancellationToken;
        foreach (string directory in new[] { "plugin", "", "../plugin", "..", "../../plugin", "../.." })
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<string> names;
            try
            {
                names = Task.Run(
                        async () => await resolver.ListSiblingsAsync(directory, cancellationToken).ConfigureAwait(false),
                        cancellationToken)
                    .GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }
            foreach (string name in names)
            {
                if (!name.EndsWith(".tpm", StringComparison.OrdinalIgnoreCase)) continue;
                if (name is "." or ".." || name.Contains('/') || name.Contains('\\')) continue;
                string reference = string.IsNullOrEmpty(directory)
                    ? name
                    : $"{directory.TrimEnd('/')}/{name}";
                if (!seenReferences.Add(reference)) continue;
                result.Add(new TpmCandidate(reference, null, name));
                if (result.Count >= MaxTpmCandidates) return;
            }
        }
    }

    private static byte[]? TryReadTpm(TpmCandidate candidate, OperationContext context)
    {
        CancellationToken cancellationToken = context.CancellationToken;
        try
        {
            if (candidate.HostPath is not null)
            {
                if (SafePathValidator.IsReparsePoint(candidate.HostPath)) return null;
                using IBinarySource fileSource = new FileBinarySource(candidate.HostPath);
                return TryReadBounded(fileSource, cancellationToken);
            }
            if (context.CompanionResolver is null) return null;
            Result<IBinarySource> opened = Task.Run(
                    async () => await context.CompanionResolver.TryOpenCompanionAsync(
                        candidate.ReferencePath,
                        context).ConfigureAwait(false),
                    cancellationToken)
                .GetAwaiter().GetResult();
            if (!opened.IsSuccess) return null;
            using IBinarySource source = opened.Value;
            return TryReadBounded(source, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    private static byte[]? TryReadBounded(IBinarySource source, CancellationToken cancellationToken)
    {
        if (source.Length < 0x200 || source.Length > MaxTpmBytes || source.Length > Array.MaxLength)
            return null;
        byte[] data = new byte[(int)source.Length];
        int offset = 0;
        while (offset < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = source.ReadAt(offset, data.AsSpan(offset));
            if (read <= 0) return null;
            offset += read;
        }
        return data;
    }

    private static bool TryReadPe(byte[] data, out PeInfo? pe)
    {
        pe = null;
        ReadOnlySpan<byte> span = data;
        if (span.Length < 0x40 || span[0] != (byte)'M' || span[1] != (byte)'Z') return false;
        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(span[0x3c..]);
        if (peOffset < 0 || peOffset > span.Length - 24) return false;
        if (span[peOffset] != (byte)'P' || span[peOffset + 1] != (byte)'E' ||
            span[peOffset + 2] != 0 || span[peOffset + 3] != 0)
            return false;

        int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(span[(peOffset + 6)..]);
        int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(span[(peOffset + 20)..]);
        if (sectionCount is < 1 or > 96) return false;
        int optionalOffset = peOffset + 24;
        if (optionalSize < 32 || optionalOffset > span.Length - optionalSize) return false;
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(span[optionalOffset..]);
        uint imageBase;
        if (magic == 0x10b)
            imageBase = BinaryPrimitives.ReadUInt32LittleEndian(span[(optionalOffset + 28)..]);
        else if (magic == 0x20b)
        {
            ulong wideBase = BinaryPrimitives.ReadUInt64LittleEndian(span[(optionalOffset + 24)..]);
            if (wideBase > uint.MaxValue) return false;
            imageBase = (uint)wideBase;
        }
        else return false;

        int sectionOffset = optionalOffset + optionalSize;
        if (sectionCount > (span.Length - sectionOffset) / 40) return false;
        var sections = new List<PeSection>(sectionCount);
        int deccRawOffset = -1;
        int deccLength = 0;
        uint deccRva = 0;
        for (int index = 0; index < sectionCount; index++)
        {
            ReadOnlySpan<byte> header = span.Slice(sectionOffset + index * 40, 40);
            int nameLength = 0;
            while (nameLength < 8 && header[nameLength] != 0) nameLength++;
            string name = System.Text.Encoding.ASCII.GetString(header[..nameLength]);
            uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            uint virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
            uint rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
            sections.Add(new PeSection(name, virtualSize, virtualAddress, rawSize, rawOffset));
            if (deccRawOffset >= 0 || !string.Equals(name, ".decc", StringComparison.Ordinal))
                continue;
            long length = Math.Min(virtualSize == 0 ? rawSize : virtualSize, rawSize);
            if (length <= 0 || rawOffset > (long)span.Length ||
                length > span.Length - (long)rawOffset)
                continue;
            deccRawOffset = (int)rawOffset;
            deccLength = (int)length;
            deccRva = virtualAddress;
        }
        if (deccRawOffset < 0) return false;

        pe = new PeInfo(imageBase, sections, deccRawOffset, deccLength, deccRva);
        return true;
    }

    private static bool TryMapRva(PeInfo pe, uint rva, int length, out int offset)
    {
        offset = -1;
        foreach (PeSection section in pe.Sections)
        {
            ulong start = section.VirtualAddress;
            ulong span = Math.Max(section.VirtualSize, section.RawSize);
            if (rva < start || rva >= start + span) continue;
            ulong delta = rva - start;
            ulong fileOffset = (ulong)section.RawOffset + delta;
            if (delta >= section.RawSize || fileOffset + (ulong)length > int.MaxValue)
                return false;
            offset = (int)fileOffset;
            return true;
        }
        return false;
    }

    private static bool TryFindSeed(byte[] data, out int lcgIndex, out uint seed)
    {
        lcgIndex = -1;
        seed = 0;
        ReadOnlySpan<byte> span = data;
        int search = 0;
        while (search < span.Length)
        {
            int relative = span[search..].IndexOf(LcgPattern);
            if (relative < 0) return false;
            int position = search + relative;
            search = position + 1;
            if (!TryFindSeedNear(data, position, out uint candidate)) continue;
            lcgIndex = position;
            seed = candidate;
            return true;
        }
        return false;
    }

    private static bool TryFindSeedNear(byte[] data, int lcgIndex, out uint seed)
    {
        seed = 0;
        int lower = Math.Max(0, lcgIndex - MaxSeedSearchDistance);
        for (int index = lcgIndex - 1; index >= lower; index--)
        {
            if (data[index] != 0xbf || index + 5 > lcgIndex) continue;
            uint candidate = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index + 1, 4));
            if (candidate == 0 || candidate > 0x100000) continue;
            if (!LooksLikeLoopBranchAfter(data, index + 5, lcgIndex)) continue;
            seed = candidate;
            return true;
        }
        return false;
    }

    private static bool LooksLikeLoopBranchAfter(byte[] data, int start, int limit)
    {
        int end = Math.Min(Math.Min(data.Length, limit), start + 10);
        for (int index = start; index < end; index++)
        {
            byte value = data[index];
            if (value is 0x74 or 0x75 or 0x76 or 0x77 or 0xeb or 0xe9) return true;
            if (value == 0x0f && index + 1 < end && data[index + 1] is >= 0x84 and <= 0x87) return true;
        }
        return false;
    }

    private static bool TryDecodeDecc(
        byte[] data,
        PeInfo pe,
        ReadOnlySpan<byte> raw,
        out byte[] decoded,
        out uint seed)
    {
        decoded = [];
        seed = 0;
        ReadOnlySpan<byte> span = data;
        int lcgSearch = 0;
        while (lcgSearch < span.Length)
        {
            int relativeLcg = span[lcgSearch..].IndexOf(LcgPattern);
            if (relativeLcg < 0) return false;
            int lcgIndex = lcgSearch + relativeLcg;
            lcgSearch = lcgIndex + 1;
            if (!TryFindSeedNear(data, lcgIndex, out uint candidateSeed)) continue;

            int regionStart = Math.Max(0, lcgIndex - 192);
            int regionEnd = Math.Min(span.Length, lcgIndex + 192);
            ReadOnlySpan<byte> region = span.Slice(regionStart, regionEnd - regionStart);
            int jumpSearch = 0;
            while (jumpSearch < region.Length)
            {
                int relativeJump = region[jumpSearch..].IndexOf(DecodeJumpPattern);
                if (relativeJump < 0) break;
                int jumpIndex = regionStart + jumpSearch + relativeJump;
                jumpSearch = relativeJump + 1;
                if (jumpIndex + 7 > span.Length) continue;

                uint tableVa = BinaryPrimitives.ReadUInt32LittleEndian(span[(jumpIndex + 3)..]);
                if (!TryMapRva(pe, unchecked(tableVa - pe.ImageBase), 16, out int tableOffset))
                    continue;
                Span<int> permutationTypes = stackalloc int[4];
                bool valid = true;
                for (int slot = 0; slot < 4; slot++)
                {
                    uint targetVa = BinaryPrimitives.ReadUInt32LittleEndian(span[(tableOffset + slot * 4)..]);
                    if (!TryMapRva(pe, unchecked(targetVa - pe.ImageBase), 16, out int targetOffset))
                    {
                        valid = false;
                        break;
                    }
                    int type = ClassifyPermutation(span.Slice(targetOffset, 16));
                    if (type < 0)
                    {
                        valid = false;
                        break;
                    }
                    permutationTypes[slot] = type;
                }
                if (!valid || !IsPermutation(permutationTypes, 4)) continue;

                bool permuteBeforeUpdate = jumpIndex < lcgIndex;
                bool arithmeticShift = lcgIndex + 9 <= span.Length &&
                                       span[lcgIndex + 6] == 0xc1 &&
                                       span[lcgIndex + 7] == 0xff &&
                                       span[lcgIndex + 8] == 0x03;
                byte[] output = new byte[raw.Length];
                uint state = candidateSeed;
                for (int index = 0; index < raw.Length; index++)
                {
                    uint old = state;
                    if (permuteBeforeUpdate)
                    {
                        output[index] = Permute(raw[index], permutationTypes[(int)(state & 3)]);
                        state = UpdateState(old, arithmeticShift);
                    }
                    else
                    {
                        state = UpdateState(old, arithmeticShift);
                        output[index] = Permute(raw[index], permutationTypes[(int)(state & 3)]);
                    }
                }
                if (output.Length < 3 || output[0] != 0x6a || output[1] != 0xff || output[2] != 0x68)
                    continue;
                decoded = output;
                seed = candidateSeed;
                return true;
            }
        }
        return false;
    }

    private static uint UpdateState(uint previous, bool arithmeticShift)
    {
        uint product = unchecked(previous * 12869u + 0x1b01u);
        uint shifted = arithmeticShift
            ? unchecked((uint)((int)previous >> 3))
            : previous >> 3;
        return shifted ^ product;
    }

    private static byte Permute(byte value, int type) => type switch
    {
        0 => (byte)(((value & 0x55) << 1) | ((value >> 1) & 0x55)),
        1 => (byte)(((value & 0x7f) << 1) | (value >> 7)),
        2 => (byte)(((value & 0x0f) << 4) | (value >> 4)),
        _ => (byte)(((value & 0x33) << 2) | ((value >> 2) & 0x33))
    };

    private static int ClassifyPermutation(ReadOnlySpan<byte> block)
    {
        int limit = Math.Min(block.Length, 16);
        for (int index = 0; index + 2 < limit; index++)
        {
            if (block[index] != 0x80 || block[index + 1] is not (0xe1 or 0xe2 or 0xe3))
                continue;
            return block[index + 2] switch
            {
                0x55 => 0,
                0x7f => 1,
                0x0f => 2,
                0x33 => 3,
                _ => -1
            };
        }
        return -1;
    }

    private static bool TryFindMaskOffset(
        ReadOnlySpan<byte> decoded,
        uint? seed,
        out uint mask,
        out uint offset)
    {
        mask = 0;
        offset = 0;
        bool haveFallback = false;
        uint fallbackMask = 0;
        uint fallbackOffset = 0;
        for (int index = 0; index + 6 <= decoded.Length; index++)
        {
            if (decoded[index] != 0x81 || decoded[index + 1] != 0xe7) continue;
            uint candidateMask = BinaryPrimitives.ReadUInt32LittleEndian(decoded[(index + 2)..]);
            int end = Math.Min(decoded.Length - 6, index + 40);
            for (int cursor = index + 6; cursor <= end; cursor++)
            {
                if (decoded[cursor] != 0x81 || decoded[cursor + 1] != 0xc7) continue;
                uint candidateOffset = BinaryPrimitives.ReadUInt32LittleEndian(decoded[(cursor + 2)..]);
                if (seed.HasValue && candidateOffset == seed.Value)
                {
                    mask = candidateMask;
                    offset = candidateOffset;
                    return true;
                }
                if (!haveFallback)
                {
                    haveFallback = true;
                    fallbackMask = candidateMask;
                    fallbackOffset = candidateOffset;
                }
            }
        }
        if (!haveFallback) return false;
        mask = fallbackMask;
        offset = fallbackOffset;
        return true;
    }

    private static bool TryExtractOrders(
        ReadOnlySpan<byte> decoded,
        uint decodedBaseVa,
        out byte[]? prolog,
        out byte[]? odd,
        out byte[]? even)
    {
        prolog = null;
        odd = null;
        even = null;

        int prologMarker = decoded.IndexOf(PrologMarker);
        if (prologMarker < 0 || !TryExtractProlog(decoded, prologMarker, out byte[]? prologOrder))
            return false;

        int evenMarker = decoded.IndexOf(EvenMarker);
        if (evenMarker < 0) return false;
        if (!TryReadOrderTable(decoded, decodedBaseVa, evenMarker, EvenJumpPattern, 8,
                ClassifyEvenBlock, out byte[]? evenOrder))
            return false;

        int oddMarker = decoded.IndexOf(OddMarker);
        if (oddMarker < 0) return false;
        if (!TryReadOrderTable(decoded, decodedBaseVa, oddMarker, OddJumpPattern, 6,
                ClassifyOddBlock, out byte[]? oddOrder))
            return false;

        prolog = prologOrder;
        odd = oddOrder;
        even = evenOrder;
        return true;
    }

    private static bool TryReadOrderTable(
        ReadOnlySpan<byte> decoded,
        uint decodedBaseVa,
        int marker,
        ReadOnlySpan<byte> jumpPattern,
        int count,
        Func<ReadOnlySpan<byte>, int> classify,
        out byte[]? order)
    {
        order = null;
        int searchEnd = Math.Min(decoded.Length, marker + 32);
        if (searchEnd <= marker) return false;
        int relative = decoded.Slice(marker, searchEnd - marker).IndexOf(jumpPattern);
        if (relative < 0) return false;
        int jumpIndex = marker + relative;
        if (jumpIndex + 7 > decoded.Length) return false;
        uint tableVa = BinaryPrimitives.ReadUInt32LittleEndian(decoded[(jumpIndex + 3)..]);
        if (!TryResolveDecodedVa(decodedBaseVa, decoded.Length, tableVa, out int tableOffset))
            return false;
        if (tableOffset + count * 4 > decoded.Length) return false;

        byte[] result = new byte[count];
        var used = new bool[count];
        for (int slot = 0; slot < count; slot++)
        {
            uint targetVa = BinaryPrimitives.ReadUInt32LittleEndian(decoded[(tableOffset + slot * 4)..]);
            if (!TryResolveDecodedVa(decodedBaseVa, decoded.Length, targetVa, out int targetOffset))
                return false;
            int semantic = classify(decoded[targetOffset..]);
            if (semantic < 0 || semantic >= count || used[semantic]) return false;
            used[semantic] = true;
            result[slot] = (byte)semantic;
        }
        order = result;
        return true;
    }

    private static bool TryResolveDecodedVa(uint decodedBaseVa, int length, uint targetVa, out int offset)
    {
        long relative = (long)targetVa - decodedBaseVa;
        if (relative < 0 || relative >= length)
        {
            offset = -1;
            return false;
        }
        offset = (int)relative;
        return true;
    }

    private static int ClassifyEvenBlock(ReadOnlySpan<byte> block)
    {
        if (TryPushValueLength(block, 0x48, out _)) return 1;
        if (TryPushValueLength(block, 0x40, out _)) return 3;
        if (TryPushValueLength(block, 0x53, out _)) return 5;
        if (TryPushValueLength(block, 0x35, out _)) return 6;
        if (TryPushValueLength(block, 0xd0, out _)) return 0;
        if (TryPushValueLength(block, 0xd8, out _)) return 2;
        if (TryPushValueLength(block, 0xbe, out _)) return 4;
        if (block.Length >= 2 && block[0] == 0x8b && block[1] == 0xce) return 7;
        return -1;
    }

    private static int ClassifyOddBlock(ReadOnlySpan<byte> block)
    {
        if (TryPushValueLength(block, 0x51, out _))
        {
            int second = block.Length >= 2 && block[0] == 0x6a ? 2 : 5;
            int limit = Math.Min(block.Length, 0x60);
            ReadOnlySpan<byte> window = block[..limit];
            int shiftLeft = IndexOfAnyPush(window, second, 0xe0);
            int shiftRight = IndexOfAnyPush(window, second, 0xe8);
            if (shiftLeft < 0 && shiftRight < 0) return -1;
            if (shiftRight < 0 || (shiftLeft >= 0 && shiftLeft < shiftRight)) return 1;
            return 0;
        }
        if (TryPushValueLength(block, 0xd8, out int pushLength))
        {
            if (pushLength >= block.Length) return -1;
            ReadOnlySpan<byte> rest = block[pushLength..];
            if (TryPushValueLength(rest, 0x01, out _)) return 2;
            if (TryPushValueLength(rest, 0x29, out _)) return 5;
            if (TryPushValueLength(rest, 0xf7, out _)) return 3;
            return -1;
        }
        if (TryPushValueLength(block, 0xc3, out _)) return 4;
        return -1;
    }

    private static int IndexOfAnyPush(ReadOnlySpan<byte> block, int start, byte value)
    {
        for (int index = start; index + 5 <= block.Length; index++)
        {
            if (block[index] != 0x68) continue;
            if (BinaryPrimitives.ReadUInt32LittleEndian(block[(index + 1)..]) == value) return index;
        }
        return -1;
    }

    private static bool TryPushValueLength(ReadOnlySpan<byte> block, byte value, out int length)
    {
        length = 0;
        if (block.Length >= 2 && block[0] == 0x6a && value < 0x80 && block[1] == value)
        {
            length = 2;
            return true;
        }
        if (block.Length >= 5 && block[0] == 0x68 &&
            BinaryPrimitives.ReadUInt32LittleEndian(block[1..]) == value)
        {
            length = 5;
            return true;
        }
        return false;
    }

    private static bool TryExtractProlog(ReadOnlySpan<byte> decoded, int marker, out byte[]? order)
    {
        order = null;
        var result = new byte[3];
        for (int remainder = 0; remainder < 3; remainder++)
        {
            int pc = marker + PrologMarker.Length;
            uint edx = (uint)remainder;
            bool zeroFlag = false;
            int target = -1;
            for (int step = 0; step < 32; step++)
            {
                if (pc < 0 || pc >= decoded.Length) return false;
                byte opcode = decoded[pc];
                if (opcode == 0x83 && pc + 2 < decoded.Length && decoded[pc + 1] == 0xea)
                {
                    int immediate = (sbyte)decoded[pc + 2];
                    edx = unchecked(edx - (uint)immediate);
                    zeroFlag = edx == 0;
                    pc += 3;
                }
                else if (opcode == 0x4a)
                {
                    edx = unchecked(edx - 1);
                    zeroFlag = edx == 0;
                    pc++;
                }
                else if (opcode == 0x85 && pc + 1 < decoded.Length && decoded[pc + 1] == 0xd2)
                {
                    zeroFlag = edx == 0;
                    pc += 2;
                }
                else if (opcode is 0x74 or 0x75)
                {
                    if (pc + 1 >= decoded.Length) return false;
                    int displacement = (sbyte)decoded[pc + 1];
                    bool taken = opcode == 0x74 ? zeroFlag : !zeroFlag;
                    pc = taken ? pc + 2 + displacement : pc + 2;
                }
                else if (opcode == 0x0f && pc + 5 < decoded.Length &&
                         decoded[pc + 1] is 0x84 or 0x85)
                {
                    int displacement = BinaryPrimitives.ReadInt32LittleEndian(decoded[(pc + 2)..]);
                    bool taken = decoded[pc + 1] == 0x84 ? zeroFlag : !zeroFlag;
                    pc = taken ? pc + 6 + displacement : pc + 6;
                }
                else if (opcode == 0xeb)
                {
                    if (pc + 1 >= decoded.Length) return false;
                    int displacement = (sbyte)decoded[pc + 1];
                    pc = pc + 2 + displacement;
                }
                else if (opcode == 0xe9)
                {
                    if (pc + 4 >= decoded.Length) return false;
                    int displacement = BinaryPrimitives.ReadInt32LittleEndian(decoded[(pc + 1)..]);
                    pc = pc + 5 + displacement;
                }
                else
                {
                    target = pc;
                    break;
                }
            }
            if (target < 0 || target >= decoded.Length) return false;
            ReadOnlySpan<byte> block = decoded[target..];
            if (TryPushValueLength(block, 0xb8, out _)) result[remainder] = 0;
            else if (TryPushValueLength(block, 0xc7, out _)) result[remainder] = 1;
            else if (TryPushValueLength(block, 0xbe, out _)) result[remainder] = 2;
            else return false;
        }
        if (result[0] == result[1] || result[0] == result[2] || result[1] == result[2])
            return false;
        order = result;
        return true;
    }

    private static bool IsPermutation(ReadOnlySpan<int> values, int count)
    {
        if (values.Length < count) return false;
        Span<bool> seen = stackalloc bool[count];
        for (int index = 0; index < count; index++)
        {
            int value = values[index];
            if (value < 0 || value >= count || seen[value]) return false;
            seen[value] = true;
        }
        return true;
    }
}
