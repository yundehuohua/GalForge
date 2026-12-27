using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using GalForge.Core.Operations;

namespace GalForge.Engines.Classic;

/// <summary>
/// Recovers HXV4 entry names by mining authenticated hash targets against
/// candidate strings found in decrypted archive content and nearby game files.
/// A candidate is accepted only when its native hash exactly matches a Special
/// index record, so false candidates are harmless.
/// </summary>
internal static class Hxv4NameRecovery
{
    internal const int MaxEntryBytes = 8 * 1024 * 1024;

    internal readonly record struct Entry(
        ulong Hxv4Id,
        uint Checksum,
        bool Protected,
        long RawSize,
        Func<long, int, byte[]?> ReadRange);

    private const long MaxArchiveScanBytes = 256L * 1024 * 1024;
    private const long MaxCompanionScanBytes = 256L * 1024 * 1024;
    private const int MaxBinaryCompanionBytes = 24 * 1024 * 1024;
    private const int MaxTextCompanionBytes = 8 * 1024 * 1024;
    private const int MaxContainerCompanionBytes = 16 * 1024 * 1024;
    private const int MaxCandidates = 6_000_000;
    private const int MaxCompanionCandidates = 4_000_000;
    private const int MaxSiblingArchiveEntries = 4096;
    private const int MaxSiblingArchives = 8;
    private const int MaxCompanionArchiveEntries = 512;
    private const int MaxCompanionFiles = 4096;
    private const int MaxCompanionDirectories = 256;
    private const int NeighborRadius = 128;

    private static readonly Regex TokenPattern = new(
        @"[A-Za-z0-9_\-./\\]{2,96}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Yuzusoft assets often use Japanese names such as ヒロイン_恵凪の部屋a.png.
    // Keep punctuation out so ordinary dialogue sentences are not hashed wholesale.
    private static readonly Regex UnicodeNamePattern = new(
        @"[\p{L}\p{N}][\p{L}\p{N}_\-./\\]{1,95}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] Extensions =
    [
        ".png", ".PNG", ".tlg", ".TLG", ".jpg", ".jpeg", ".bmp", ".webp", ".psb", ".psb.m",
        ".tft", ".dref", ".asd", ".stage", ".stand", ".sinfo", ".event",
        ".pbd", ".PBD", ".sli", ".SLI",
        ".ogg", ".OGG", ".opus", ".wav", ".mp3",
        ".amv", ".wmv", ".mpg", ".mp4", ".avi", ".webm", ".mkv",
        ".tjs", ".TJS", ".ks", ".KS", ".kag", ".csv", ".txt", ".json", ".ini", ".cfg",
        ".xml", ".dat", ".bin",
    ];

    private static readonly string[] Placeholders =
    [
        "TIME", "NUMBER", "NUM", "STAGE", "CHAR", "FACE", "DATE", "SEASON", "WEATHER",
        "COLOR", "MODE", "TYPE", "VERSION", "LIGHT",
    ];

    private static readonly string[] TextExtensions =
    [
        ".tjs", ".TJS", ".ks", ".KS", ".kag", ".csv", ".txt", ".json", ".ini", ".cfg",
        ".xml", ".asd", ".stage", ".sinfo", ".event", ".dref", ".scn", ".psb", ".dat",
        ".pbd", ".sli",
    ];

    internal static Dictionary<uint, string> Recover(
        IReadOnlyList<Entry> entries,
        Xp3Hxv4Descriptor descriptor,
        byte[] payload,
        Hxv4SchemeTransform transform,
        string currentArchiveName,
        OperationContext context)
    {
        Hxv4SchemeTransform.Hxv4IndexSnapshot index = transform.GetIndex(descriptor, payload);
        var session = new RecoverySession(index, entries);
        if (index.ById.Count == 0) return session.Result();
        ApplyCompanionNameLists(session, context);
        ApplyLocalNameLists(session, context);
        var pendingPbdLayers = new Dictionary<uint, IReadOnlyList<int>>();

        var prefixes = new Dictionary<uint, byte[]>();
        const int prefixBytes = 4096;
        foreach (Entry entry in entries.OrderBy(static item => item.RawSize))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            uint id = (uint)entry.Hxv4Id;
            if (!index.ById.ContainsKey(id)) continue;

            byte[]? prefix = entry.ReadRange(0, prefixBytes);
            if (prefix is null || prefix.Length < 2) continue;
            if (!TryDecryptPrefix(transform, entry, prefix, descriptor, payload)) continue;
            prefixes[id] = prefix;
            session.RecordSniffed(id, prefix);
        }
        session.PreferTargetExtensions();

        long scannedBytes = 0;
        foreach (Entry entry in entries.OrderBy(static item => item.RawSize))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            uint id = (uint)entry.Hxv4Id;
            // A resolved name does not mean the entry is useless as a mining source:
            // configuration files such as base.stage often map names for other files.
            if (!index.ById.ContainsKey(id)) continue;
            if (!prefixes.TryGetValue(id, out byte[]? prefix)) continue;

            if (prefix.Length >= 4 && prefix.AsSpan().StartsWith("PSB\0"u8))
            {
                if (PsbStringTable.TryExtract(
                        ReadDecryptedRange(entry, transform, descriptor, payload),
                        entry.RawSize,
                        out IReadOnlyList<string> strings))
                {
                    foreach (string value in strings)
                    {
                        if (session.RemainingTargets == 0) break;
                        if (value.Length >= 2) session.ScanText(value, expandExtensions: true, allowUnicode: true);
                    }
                }
                scannedBytes += Math.Min(entry.RawSize, 256L * 1024);
                session.ExpandNeighbors();
                if (session.RemainingTargets == 0) break;
                if (scannedBytes > MaxArchiveScanBytes) break;
                continue;
            }

            if (PbdDecoder.IsPbd(prefix) && entry.RawSize <= MaxEntryBytes)
            {
                byte[]? full = entry.ReadRange(0, (int)entry.RawSize);
                if (full is not null && entry.Protected)
                {
                    try
                    {
                        transform.ApplyEntry(
                            full,
                            new Xp3EntryTransformContext(
                                entry.Checksum,
                                entry.Hxv4Id,
                                descriptor,
                                payload));
                    }
                    catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                    {
                        continue;
                    }
                }
                if (full is not null && PbdDecoder.TryDecode(full, out byte[] plain))
                {
                    if (PbdDecoder.TryReadLayerIds(plain, out IReadOnlyList<int> layerIds))
                    {
                        pendingPbdLayers[id] = layerIds;
                        if (session.TryGetRecoveredPath(id, out string path))
                            session.ScanPbdLayers(path, layerIds);
                    }
                    ScanBytes(session, plain, binary: true, expandBinaryExtensions: true);
                    session.ExpandNeighbors();
                }
                scannedBytes += entry.RawSize;
                if (session.RemainingTargets == 0) break;
                if (scannedBytes > MaxArchiveScanBytes) break;
                continue;
            }

            if (!NeedsFullScan(prefix) || entry.RawSize < 2 || entry.RawSize > MaxEntryBytes) continue;
            if (scannedBytes + entry.RawSize > MaxArchiveScanBytes) break;
            byte[] bytes;
            if (entry.RawSize <= prefix.Length)
            {
                bytes = prefix;
            }
            else
            {
                byte[]? full = entry.ReadRange(0, (int)entry.RawSize);
                if (full is null || full.Length < 2) continue;
                if (entry.Protected)
                {
                    try
                    {
                        transform.ApplyEntry(
                            full,
                            new Xp3EntryTransformContext(
                                entry.Checksum,
                                entry.Hxv4Id,
                                descriptor,
                                payload));
                    }
                    catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                    {
                        continue;
                    }
                }
                bytes = full;
            }

            scannedBytes += bytes.Length;
            ScanBytes(session, bytes, binary: false);
            session.ExpandNeighbors();
            if (session.RemainingTargets == 0) break;
        }

        ScanPendingPbdLayers(session, pendingPbdLayers);
        session.ExpandNeighbors();
        session.ExpandNumericPatterns();
        session.ExpandNeighbors();
        if (session.RemainingTargets > 0 &&
            (session.TotalCount <= MaxCompanionArchiveEntries ||
             session.ResolvedCount * 4 < session.TotalCount))
        {
            session.CapCandidateBudget(MaxCompanionCandidates);
            MineCompanions(session, transform, descriptor, payload, currentArchiveName, context);
            ScanPendingPbdLayers(session, pendingPbdLayers);
            session.ExpandNeighbors();
            session.ExpandNumericPatterns();
            session.ExpandNeighbors();
        }
        session.AddFallbacks();
        context.Diagnostics.Report(DiagnosticMessage.Info(
            $"HXV4 名称恢复：已识别 {session.ResolvedCount}/{session.TotalCount} 个条目。"));
        return session.Result();
    }

    private static void ScanPendingPbdLayers(
        RecoverySession session,
        IReadOnlyDictionary<uint, IReadOnlyList<int>> pending)
    {
        foreach ((uint id, IReadOnlyList<int> layerIds) in pending)
        {
            if (session.RemainingTargets == 0) break;
            if (session.TryGetRecoveredPath(id, out string path))
                session.ScanPbdLayers(path, layerIds);
        }
    }

    private static bool TryDecryptPrefix(
        Hxv4SchemeTransform transform,
        Entry entry,
        byte[] prefix,
        Xp3Hxv4Descriptor descriptor,
        byte[] payload)
    {
        if (!entry.Protected) return true;
        try
        {
            transform.ApplyEntryPrefix(
                prefix,
                new Xp3EntryTransformContext(entry.Checksum, entry.Hxv4Id, descriptor, payload));
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    private static Func<long, int, byte[]?> ReadDecryptedRange(
        Entry entry,
        Hxv4SchemeTransform transform,
        Xp3Hxv4Descriptor descriptor,
        byte[] payload) =>
        (offset, count) =>
        {
            byte[]? range = entry.ReadRange(offset, count);
            if (range is null || !entry.Protected || range.Length == 0) return range;
            try
            {
                transform.ApplyEntryRange(
                    range,
                    offset,
                    new Xp3EntryTransformContext(
                        entry.Checksum,
                        entry.Hxv4Id,
                        descriptor,
                        payload));
                return range;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                return null;
            }
        };

    private static bool NeedsFullScan(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith("TJS2100\0"u8)) return true;
        if (prefix.Length >= 2 && prefix[0] == 0xFE && prefix[1] == 0xFE) return true;
        if (IsKnownBinaryMagic(prefix)) return false;
        if (LooksUtf16Le(prefix)) return true;
        return LooksTextual(prefix);
    }

    private static bool IsKnownBinaryMagic(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47])) return true;
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return true;
        if (prefix.StartsWith("TLG"u8)) return true;
        if (prefix.StartsWith("OggS"u8)) return true;
        if (prefix.StartsWith("OpusHead"u8)) return true;
        if (prefix.StartsWith("RIFF"u8)) return true;
        if (prefix.StartsWith("PSB\0"u8)) return true;
        if (prefix.StartsWith("BM"u8)) return true;
        if (prefix.StartsWith("GIF8"u8)) return true;
        if (prefix.StartsWith("fLaC"u8)) return true;
        if (prefix.StartsWith("ID3"u8)) return true;
        if (prefix.StartsWith("AJPM"u8)) return true;
        if (prefix.StartsWith((ReadOnlySpan<byte>)[
                0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
                0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C])) return true;
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0xBA])) return true;
        if (prefix.Length >= 8 && prefix.Slice(4, 4).SequenceEqual("ftyp"u8)) return true;
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])) return true;
        return false;
    }

    private static void ScanBytes(
        RecoverySession session,
        byte[] bytes,
        bool binary,
        bool expandBinaryExtensions = false)
    {
        bool expandExtensions = !binary || expandBinaryExtensions;
        if (bytes.AsSpan().StartsWith("TJS2100\0"u8))
        {
            if (!Xp3Hxv4ExecutableRecovery.Tjs2StringPool.TryExtract(bytes, out IReadOnlyList<string> strings))
            {
                ScanUtf16AndLatin1(session, bytes, expandExtensions);
                return;
            }
            foreach (string value in strings)
            {
                if (value.Length >= 2) session.ScanText(value, expandExtensions, allowUnicode: true);
            }
            return;
        }

        if (bytes.Length >= 5 &&
            bytes[0] == 0xFE && bytes[1] == 0xFE && bytes[3] == 0xFF && bytes[4] == 0xFE)
        {
            byte[]? decoded = TryDecodeKiriKiriText(bytes);
            if (decoded is not null)
            {
                session.ScanText(
                    Encoding.Unicode.GetString(decoded, 2, decoded.Length - 2),
                    expandExtensions, allowUnicode: true);
                return;
            }
        }

        if (binary)
        {
            ScanUtf16AndLatin1(session, bytes, expandExtensions);
            return;
        }

        if (LooksUtf16Le(bytes))
        {
            session.ScanText(Encoding.Unicode.GetString(bytes), expandExtensions, allowUnicode: true);
            if (bytes.Length > 2)
            {
                session.ScanText(
                    Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1),
                    expandExtensions, allowUnicode: true);
            }
            return;
        }

        if (LooksTextual(bytes))
        {
            session.ScanText(Encoding.UTF8.GetString(bytes), expandExtensions, allowUnicode: true);
            session.ScanText(Encoding.Latin1.GetString(bytes), expandExtensions);
        }
    }

    private static void ScanUtf16AndLatin1(RecoverySession session, byte[] bytes, bool expandExtensions)
    {
        session.ScanText(Encoding.UTF8.GetString(bytes), expandExtensions);
        session.ScanText(Encoding.Latin1.GetString(bytes), expandExtensions);
        session.ScanText(Encoding.Unicode.GetString(bytes), expandExtensions);
        if (bytes.Length > 2)
        {
            session.ScanText(
                Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1),
                expandExtensions);
        }
    }

    private static bool LooksUtf16Le(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return true;
        if (bytes.Length < 8) return false;
        int sample = Math.Min(bytes.Length, 2048) & ~1;
        int pairs = sample / 2;
        int zeros = 0;
        for (int index = 1; index < sample; index += 2)
        {
            if (bytes[index] == 0) zeros++;
        }
        return zeros * 10 >= pairs * 7;
    }

    private static bool LooksTextual(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return false;
        int sample = Math.Min(bytes.Length, 2048);
        int control = 0;
        for (int index = 0; index < sample; index++)
        {
            byte value = bytes[index];
            if (value is 0x09 or 0x0A or 0x0D) continue;
            if (value < 0x20) control++;
        }
        return control * 20 <= sample;
    }

    private static byte[]? TryDecodeKiriKiriText(byte[] bytes)
    {
        if (bytes.Length < 5 || bytes[0] != 0xFE || bytes[1] != 0xFE ||
            bytes[3] != 0xFF || bytes[4] != 0xFE)
            return null;

        byte mode = bytes[2];
        if (mode is 0 or 1)
        {
            if ((bytes.Length - 5) % 2 != 0) return null;
            byte[] output = new byte[bytes.Length - 3];
            output[0] = 0xFF;
            output[1] = 0xFE;
            int position = 2;
            for (int index = 5; index + 1 < bytes.Length; index += 2)
            {
                ushort value = (ushort)(bytes[index] | (bytes[index + 1] << 8));
                if (mode == 1)
                    value = (ushort)(((value & 0xAAAA) >> 1) | ((value & 0x5555) << 1));
                else if (value >= 0x20)
                    value ^= (ushort)(((value & 0x00FE) << 8) ^ 1);
                output[position++] = (byte)value;
                output[position++] = (byte)(value >> 8);
            }
            return output;
        }

        if (mode != 2 || bytes.Length < 21) return null;
        long compressed = BitConverter.ToInt64(bytes, 5);
        long uncompressed = BitConverter.ToInt64(bytes, 13);
        if (compressed < 0 || uncompressed < 0 || uncompressed > 16 * 1024 * 1024 ||
            21 + compressed != bytes.Length)
            return null;

        try
        {
            using var input = new MemoryStream(bytes, 21, bytes.Length - 21, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            byte[] body = new byte[uncompressed];
            zlib.ReadExactly(body);
            if (body.Length >= 2 && body[0] == 0xFF && body[1] == 0xFE) return body;
            byte[] output = new byte[checked(body.Length + 2)];
            output[0] = 0xFF;
            output[1] = 0xFE;
            body.CopyTo(output, 2);
            return output;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private static void ApplyCompanionNameLists(RecoverySession session, OperationContext context)
    {
        if (context.CompanionResolver is not { } resolver) return;
        try
        {
            Task.Run(async () =>
            {
                string[] directories = ["", "GameData", "names", "hxnames", ".galforge", ".galforge/names"];
                var candidates = new List<string>();
                foreach (string directory in directories)
                {
                    IReadOnlyList<string> names;
                    try
                    {
                        names = await resolver.ListSiblingsAsync(directory, context.CancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    foreach (string name in names)
                    {
                        if (!name.EndsWith(".lst", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!name.Contains("hxname", StringComparison.OrdinalIgnoreCase) &&
                            !name.Contains("hxnames", StringComparison.OrdinalIgnoreCase)) continue;
                        candidates.Add(string.IsNullOrEmpty(directory) ? name : directory + "/" + name);
                    }
                }

                int files = 0;
                long entries = 0;
                int before = session.ResolvedCount;
                foreach (string relative in candidates.Distinct(StringComparer.OrdinalIgnoreCase).Take(8))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var opened = await resolver.TryOpenCompanionAsync(relative, context).ConfigureAwait(false);
                    if (!opened.IsSuccess) continue;
                    try
                    {
                        using IBinarySource source = opened.Value;
                        if (source.Length < 4 || source.Length > 32L * 1024 * 1024) continue;
                        byte[] bytes = source.ReadBytesAt(0, (int)source.Length);
                        int applied = ApplyNameListText(session, DecodeNameList(bytes));
                        entries += applied;
                        if (applied > 0) files++;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException
                                                   or ArgumentException or DecoderFallbackException)
                    {
                    }
                }

                if (entries > 0)
                {
                    context.Diagnostics.Report(DiagnosticMessage.Info(
                        $"HXV4 名称表：读取 {files} 个外部 .lst（{entries} 条），已解析 {session.ResolvedCount - before} 个条目。"));
                }
            }).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    private static void ApplyLocalNameLists(RecoverySession session, OperationContext context)
    {
        string[] directories =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GalForge"),
            Path.Combine(AppContext.BaseDirectory, "data", "hxnames"),
            Path.Combine(AppContext.BaseDirectory, "hxnames"),
        ];
        try
        {
            int files = 0;
            long entries = 0;
            int before = session.ResolvedCount;
            foreach (string directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) continue;
                foreach (string file in Directory.EnumerateFiles(directory, "*.lst")
                             .Where(p => Path.GetFileName(p).Contains("hxname", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                             .Take(16))
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists || info.Length < 4 || info.Length > 32L * 1024 * 1024) continue;
                        int applied = ApplyNameListText(session, DecodeNameList(File.ReadAllBytes(file)));
                        entries += applied;
                        if (applied > 0) files++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                                   or InvalidDataException or ArgumentException)
                    {
                    }
                }
            }
            if (entries > 0)
            {
                context.Diagnostics.Report(DiagnosticMessage.Info(
                    $"HXV4 名称表：读取 {files} 个外部 .lst（{entries} 条），已解析 {session.ResolvedCount - before} 个条目。"));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    private static int ApplyNameListText(RecoverySession session, string text)
    {
        int applied = 0;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length < 66 || line[0] == '#') continue;
            int colon = line.IndexOf(':');
            if (colon != 64) continue;
            string hex = line[..64];
            if (!hex.All(Uri.IsHexDigit)) continue;
            string name = line[(colon + 1)..].Trim();
            if (name.Length is < 2 or > 300) continue;
            byte[] hash = Convert.FromHexString(hex);
            session.ApplyNameEntry(hash, name);
            applied++;
        }
        return applied;
    }

    private static string DecodeNameList(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }

    private static void MineCompanions(
        RecoverySession session,
        Hxv4SchemeTransform transform,
        Xp3Hxv4Descriptor descriptor,
        byte[] payload,
        string currentArchiveName,
        OperationContext context)
    {
        if (context.CompanionResolver is not { } resolver || session.RemainingTargets == 0) return;
        string currentFileName = Path.GetFileName(currentArchiveName);

        try
        {
            Task.Run(async () =>
            {
                IReadOnlyList<string> files;
                try
                {
                    files = await EnumerateCompanionFilesAsync(resolver, context)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                var looseText = new List<string>();
                var containers = new List<string>();
                var binaries = new List<string>();
                var archives = new List<string>();
                foreach (string relativePath in files)
                {
                    if (string.IsNullOrWhiteSpace(relativePath)) continue;
                    string fileName = Path.GetFileName(relativePath);
                    string extension = Path.GetExtension(fileName).ToLowerInvariant();
                    if (extension is ".exe" or ".dll")
                        binaries.Add(relativePath);
                    else if (extension is ".scn" or ".psb" or ".pbd" or ".pimg" or ".mdf" or ".bin")
                        containers.Add(relativePath);
                    else if (extension is ".tjs" or ".ks" or ".kag" or ".csv" or ".txt" or ".json"
                             or ".ini" or ".cfg" or ".xml" or ".asd" or ".stage" or ".sinfo"
                             or ".event" or ".dref" or ".sli")
                        looseText.Add(relativePath);
                    else if (extension == ".xp3" &&
                             !string.Equals(fileName, currentFileName, StringComparison.OrdinalIgnoreCase) &&
                             IsTextBearingArchive(fileName))
                        archives.Add(relativePath);
                }

                foreach (string relativePath in files)
                {
                    if (session.RemainingTargets == 0) break;
                    string fileName = Path.GetFileName(relativePath);
                    string directory = Path.GetDirectoryName(relativePath)
                        ?.Replace('\\', '/')
                        .Trim('/') ?? string.Empty;
                    session.ScanLiteral(fileName, directory);
                }

                long budget = MaxCompanionScanBytes;

                async Task MinePlainAsync(string fileName, bool binary, bool container)
                {
                    if (session.RemainingTargets == 0) return;
                    context.CancellationToken.ThrowIfCancellationRequested();
                    long limit = container
                        ? MaxContainerCompanionBytes
                        : binary ? MaxBinaryCompanionBytes : MaxTextCompanionBytes;
                    var opened = await resolver.TryOpenCompanionAsync(fileName, context).ConfigureAwait(false);
                    if (!opened.IsSuccess) return;
                    try
                    {
                        using IBinarySource source = opened.Value;
                        long length = source.Length;
                        if (length < 2 || length > limit || length > budget) return;
                        if (container && TryScanPsbSource(session, source, length))
                        {
                            budget -= Math.Min(length, 512L * 1024);
                            return;
                        }
                        if (length > int.MaxValue) return;
                        budget -= length;
                        byte[] bytes = source.ReadBytesAt(0, (int)length);
                        if (PbdDecoder.IsPbd(bytes) && PbdDecoder.TryDecode(bytes, out byte[] plain))
                        {
                            bytes = plain;
                            if (PbdDecoder.TryReadLayerIds(plain, out IReadOnlyList<int> layerIds))
                                session.ScanPbdLayers(fileName, layerIds);
                        }
                        ScanBytes(
                            session,
                            bytes,
                            binary || container,
                            expandBinaryExtensions: binary || container);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
                    {
                    }
                }

                async Task<bool> MineArchiveAsync(IBinarySource source)
                {
                    if (session.RemainingTargets == 0 || source.Length < 19) return false;
                    try
                    {
                        Xp3ArchiveFormat.SmallEntryScan scan = Xp3ArchiveFormat.ReadSmallEntries(
                            source,
                            context.CancellationToken,
                            MaxSiblingArchiveEntries);
                        bool usable = scan.Hxv4 is not null && scan.Hxv4Payload is not null;
                        if (usable)
                        {
                            try
                            {
                                _ = transform.GetIndex(scan.Hxv4!, scan.Hxv4Payload!);
                            }
                            catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException or IOException)
                            {
                                usable = false;
                            }
                        }
                        foreach (Entry entry in scan.Entries)
                        {
                            if (session.RemainingTargets == 0) break;
                            if (entry.Protected && !usable) continue;
                            if (!TryScanEntry(
                                    session,
                                    transform,
                                    entry,
                                    scan.Hxv4,
                                    scan.Hxv4Payload,
                                    out int consumed))
                                continue;
                            budget -= Math.Min(budget, consumed);
                        }
                        return scan.Entries.Count > 0;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or FormatFailure)
                    {
                        return false;
                    }
                }

                foreach (string fileName in containers)
                {
                    if (session.RemainingTargets == 0) break;
                    await MinePlainAsync(fileName, binary: false, container: true).ConfigureAwait(false);
                }

                foreach (string fileName in looseText)
                {
                    if (session.RemainingTargets == 0) break;
                    await MinePlainAsync(fileName, binary: false, container: false).ConfigureAwait(false);
                }

                if (session.RemainingTargets > 0)
                {
                    var openedArchives = new List<(IBinarySource Source, long Length, string Name)>();
                    try
                    {
                        foreach (string fileName in archives)
                        {
                            var opened = await resolver.TryOpenCompanionAsync(fileName, context).ConfigureAwait(false);
                            if (opened.IsSuccess)
                                openedArchives.Add((opened.Value, opened.Value.Length, fileName));
                        }
                        openedArchives.Sort(static (left, right) =>
                        {
                            int leftPriority = ArchivePriority(left.Name);
                            int rightPriority = ArchivePriority(right.Name);
                            int priority = leftPriority.CompareTo(rightPriority);
                            return priority != 0 ? priority : left.Length.CompareTo(right.Length);
                        });
                        int scannedArchives = 0;
                        foreach ((IBinarySource source, long _, string _) in openedArchives)
                        {
                            if (session.RemainingTargets == 0 || scannedArchives >= MaxSiblingArchives) break;
                            if (await MineArchiveAsync(source).ConfigureAwait(false)) scannedArchives++;
                        }
                    }
                    finally
                    {
                        foreach ((IBinarySource source, long _, string _) in openedArchives) source.Dispose();
                    }
                }

                foreach (string fileName in binaries)
                {
                    if (session.RemainingTargets == 0) break;
                    await MinePlainAsync(fileName, binary: true, container: false).ConfigureAwait(false);
                }
            }).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    private static bool IsTextBearingArchive(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        return !stem.Contains("voice", StringComparison.Ordinal) &&
               !stem.Contains("video", StringComparison.Ordinal) &&
               !stem.StartsWith("bgm", StringComparison.Ordinal);
    }

    private static int ArchivePriority(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        if (stem.Contains("data", StringComparison.Ordinal)) return 0;
        return 1;
    }

    private static async Task<IReadOnlyList<string>> EnumerateCompanionFilesAsync(
        ICompanionResolver resolver,
        OperationContext context)
    {
        var files = new List<string>();
        var visitedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((string.Empty, 0));

        while (pending.Count > 0 &&
               files.Count < MaxCompanionFiles &&
               visitedDirectories.Count < MaxCompanionDirectories)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            (string directory, int depth) = pending.Dequeue();
            if (!visitedDirectories.Add(directory)) continue;

            IReadOnlyList<string> names;
            try
            {
                names = await resolver.ListSiblingsAsync(directory, context.CancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (string rawName in names)
            {
                if (files.Count >= MaxCompanionFiles) break;
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                string name = Path.GetFileName(rawName);
                if (name.Length == 0) continue;
                string relative = string.IsNullOrEmpty(directory)
                    ? name
                    : directory + "/" + name;

                if (Path.HasExtension(name) || depth >= 2)
                {
                    files.Add(relative);
                    continue;
                }

                IReadOnlyList<string> children;
                try
                {
                    children = await resolver.ListSiblingsAsync(relative, context.CancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    files.Add(relative);
                    continue;
                }

                if (children.Count > 0)
                    pending.Enqueue((relative, depth + 1));
                else
                    files.Add(relative);
            }
        }

        return files;
    }

    private static bool TryScanPsbSource(
        RecoverySession session,
        IBinarySource source,
        long length)
    {
        byte[]? magic;
        try
        {
            if (length < 4) return false;
            magic = source.ReadBytesAt(0, 4);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return false;
        }
        if (!magic.AsSpan().SequenceEqual("PSB\0"u8)) return false;
        if (!PsbStringTable.TryExtract(
                (offset, count) => ReadSourceRange(source, offset, count),
                length,
                out IReadOnlyList<string> strings))
        {
            return false;
        }

        foreach (string value in strings)
        {
            if (session.RemainingTargets == 0) break;
            if (value.Length >= 2) session.ScanText(value, expandExtensions: true, allowUnicode: true);
        }
        return true;
    }

    private static byte[]? ReadSourceRange(IBinarySource source, long offset, int count)
    {
        try
        {
            if (offset < 0 || count < 0 || offset > source.Length) return null;
            int available = (int)Math.Min(count, source.Length - offset);
            return available > 0 ? source.ReadBytesAt(offset, available) : [];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static bool TryScanEntry(
        RecoverySession session,
        Hxv4SchemeTransform transform,
        Entry entry,
        Xp3Hxv4Descriptor? descriptor,
        byte[]? payload,
        out int consumed)
    {
        consumed = 0;
        if (entry.RawSize < 2 || entry.RawSize > MaxEntryBytes) return false;
        byte[]? prefix = entry.ReadRange(0, 4096);
        if (prefix is null || prefix.Length < 2) return false;
        if (entry.Protected)
        {
            if (descriptor is null || payload is null) return false;
            try
            {
                transform.ApplyEntryPrefix(
                    prefix,
                    new Xp3EntryTransformContext(
                        entry.Checksum, entry.Hxv4Id, descriptor, payload));
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                return false;
            }
        }

        if (prefix.Length >= 4 && prefix.AsSpan().StartsWith("PSB\0"u8))
        {
            if (!PsbStringTable.TryExtract(
                    ReadDecryptedRange(entry, transform, descriptor!, payload!),
                    entry.RawSize,
                    out IReadOnlyList<string> strings))
                return false;
            foreach (string value in strings)
            {
                if (session.RemainingTargets == 0) break;
                if (value.Length >= 2) session.ScanText(value, expandExtensions: true, allowUnicode: true);
            }
            consumed = (int)Math.Min(entry.RawSize, 256L * 1024);
            return true;
        }
        if (PbdDecoder.IsPbd(prefix))
        {
            byte[]? full = entry.ReadRange(0, (int)entry.RawSize);
            if (full is not null && entry.Protected)
            {
                try
                {
                    transform.ApplyEntry(
                        full,
                        new Xp3EntryTransformContext(
                            entry.Checksum,
                            entry.Hxv4Id,
                            descriptor!,
                            payload!));
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                {
                    return false;
                }
            }
            if (full is null || !PbdDecoder.TryDecode(full, out byte[] plain)) return false;
            if (PbdDecoder.TryReadLayerIds(plain, out IReadOnlyList<int> layerIds) &&
                entry.Hxv4Id is ulong entryId &&
                session.TryGetRecoveredPath((uint)entryId, out string path))
            {
                session.ScanPbdLayers(path, layerIds);
            }
            ScanBytes(session, plain, binary: true, expandBinaryExtensions: true);
            consumed = full.Length;
            return true;
        }
        if (!NeedsFullScan(prefix)) return false;

        byte[] bytes = prefix;
        if (entry.RawSize > prefix.Length)
        {
            byte[]? full = entry.ReadRange(0, (int)entry.RawSize);
            if (full is null || full.Length < 2) return false;
            if (entry.Protected)
            {
                try
                {
                    transform.ApplyEntry(
                        full,
                        new Xp3EntryTransformContext(
                            entry.Checksum, entry.Hxv4Id, descriptor!, payload!));
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                {
                    return false;
                }
            }
            bytes = full;
        }

        consumed = bytes.Length;
        ScanBytes(session, bytes, binary: false);
        return true;
    }

    private sealed class RecoverySession
    {
        private readonly Hxv4SchemeTransform.Hxv4IndexSnapshot _index;
        private readonly HashSet<uint> _physicalIds = new();
        private readonly Dictionary<(ulong, ulong, ulong, ulong), List<Hxv4SchemeTransform.Hxv4IndexRecord>> _targets = new();
        private readonly Dictionary<uint, string> _resolved = new();
        private readonly HashSet<uint> _recovered = new();
        private readonly Dictionary<uint, string> _fallbackExtension = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly HashSet<string> _usedPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _matchedNames = new();
        private readonly Queue<(string Name, string? Directory)> _neighbors = new();
        private IReadOnlyList<string> _extensionCandidates = Extensions;
        private int _candidateBudget = MaxCandidates;
        private int _unicodeBudget = 1_500_000;

        public RecoverySession(
            Hxv4SchemeTransform.Hxv4IndexSnapshot index,
            IReadOnlyList<Entry> entries)
        {
            _index = index;
            foreach (Entry entry in entries) _physicalIds.Add((uint)entry.Hxv4Id);
            foreach (Hxv4SchemeTransform.Hxv4IndexRecord record in index.ById.Values)
            {
                (ulong, ulong, ulong, ulong) key = ToHashKey(record.NameHash);
                if (!_targets.TryGetValue(key, out List<Hxv4SchemeTransform.Hxv4IndexRecord>? records))
                    _targets[key] = records = new List<Hxv4SchemeTransform.Hxv4IndexRecord>(1);
                records.Add(record);
            }
        }

        private static (ulong, ulong, ulong, ulong) ToHashKey(ReadOnlySpan<byte> hash) =>
            (BinaryPrimitives.ReadUInt64LittleEndian(hash),
             BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]),
             BinaryPrimitives.ReadUInt64LittleEndian(hash[16..]),
             BinaryPrimitives.ReadUInt64LittleEndian(hash[24..]));

        public int TotalCount => _physicalIds.Count;

        public void CapCandidateBudget(int maximum) =>
            _candidateBudget = Math.Min(_candidateBudget, maximum);

        public void PreferTargetExtensions()
        {
            string[] known = _fallbackExtension.Values
                .Where(static extension => extension != ".bin")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (known.Length > 0)
            {
                _extensionCandidates = known
                    .Concat(TextExtensions.Where(extension =>
                        !known.Contains(extension, StringComparer.OrdinalIgnoreCase)))
                    .ToArray();
            }
        }

        public int RemainingTargets
        {
            get
            {
                int remaining = 0;
                foreach (uint id in _physicalIds)
                {
                    if (!_resolved.ContainsKey(id)) remaining++;
                }
                return remaining;
            }
        }

        public int ResolvedCount
        {
            get
            {
                int resolved = 0;
                foreach (uint id in _physicalIds)
                {
                    if (_recovered.Contains(id)) resolved++;
                }
                return resolved;
            }
        }

        public bool IsResolved(uint id) => _resolved.ContainsKey(id);

        public bool TryGetRecoveredPath(uint id, out string path) =>
            _resolved.TryGetValue(id, out path!);

        public void RecordSniffed(uint id, byte[] bytes)
        {
            if (!_fallbackExtension.ContainsKey(id))
                _fallbackExtension[id] = SniffExtension(bytes);
        }

        public void ScanText(string text, bool expandExtensions, bool allowUnicode = false)
        {
            if (text.Length < 2) return;
            if (_candidateBudget > 0)
            {
                foreach (Match match in TokenPattern.Matches(text))
                {
                    if (_candidateBudget <= 0) break;
                    AddToken(match.Value, expandExtensions);
                }
            }
            if (!allowUnicode) return;
            foreach (Match match in UnicodeNamePattern.Matches(text))
            {
                if (_unicodeBudget <= 0) return;
                string token = match.Value;
                bool hasSeparator = token.AsSpan().IndexOfAny("._/\\") >= 0;
                if (!hasSeparator && token.Length > 16) continue;
                int saved = _candidateBudget;
                _candidateBudget = _unicodeBudget;
                AddToken(token, expandExtensions && (hasSeparator || token.Length <= 16));
                _unicodeBudget = Math.Max(0, _candidateBudget);
                _candidateBudget = saved;
            }
        }

        public void ScanLiteral(string name, string directory)
        {
            if (name.Length is < 2 or > 120 || _candidateBudget <= 0) return;
            CheckCandidate(name, directory);
        }

        public void ApplyNameEntry(ReadOnlySpan<byte> hash, string name)
        {
            if (hash.Length != 32) return;
            string normalized = name.Replace('\\', '/').Trim('/');
            int slash = normalized.LastIndexOf('/');
            string directory = slash > 0 ? normalized[..slash] : string.Empty;
            string basename = slash >= 0 ? normalized[(slash + 1)..] : normalized;
            if (basename.Length is < 2 or > 200) return;

            if (!_targets.TryGetValue(ToHashKey(hash), out List<Hxv4SchemeTransform.Hxv4IndexRecord>? records))
                return;
            foreach (Hxv4SchemeTransform.Hxv4IndexRecord record in records)
            {
                if (_resolved.ContainsKey(record.Id)) continue;
                string path = ResolveDisplayPath(record, basename, directory.Length == 0 ? null : directory);
                if (!_usedPaths.Add(path))
                {
                    path = $"hxv4/{record.Id:x8}/{basename}";
                    _usedPaths.Add(path);
                }
                if (_resolved.TryAdd(record.Id, path)) _recovered.Add(record.Id);
            }
        }

        public void ScanPbdLayers(string pbdName, IReadOnlyList<int> layerIds)
        {
            if (_candidateBudget < 500_000) _candidateBudget = 500_000;
            string basename = Path.GetFileName(pbdName);
            if (basename.Length < 2) return;
            string extension = Path.GetExtension(basename);
            string stem = extension.Length > 0 ? basename[..^extension.Length] : basename;
            if (stem.Length == 0) return;
            foreach (int layerId in layerIds)
            {
                if (layerId <= 0) continue;
                CheckExtensions($"{stem}_{layerId}", directory: null);
            }
        }

        private void AddToken(string rawToken, bool expandExtensions)
        {
            string token = rawToken.Replace('\\', '/');
            int first = 0;
            while (first < token.Length && token[first] == '/') first++;
            token = token[first..];
            if (token.StartsWith("./", StringComparison.Ordinal)) token = token[2..];
            token = token.TrimEnd('/', '.', '-');
            if (token.Length < 2) return;

            int slash = token.LastIndexOf('/');
            string directory = slash > 0 ? token[..slash].Trim('/') : string.Empty;
            string basename = slash >= 0 ? token[(slash + 1)..] : token;
            if (basename.Length is < 2 or > 96) return;

            CheckCandidate(basename, directory);
            if (expandExtensions) CheckExtensions(basename, directory);

            if (expandExtensions && basename.Length <= 64)
            {
                string lower = basename.ToLowerInvariant();
                if (lower != basename)
                {
                    CheckCandidate(lower, directory);
                    if (expandExtensions) CheckExtensions(lower, directory);
                }
                string upper = basename.ToUpperInvariant();
                if (upper != basename && upper != lower)
                {
                    CheckCandidate(upper, directory);
                    if (expandExtensions) CheckExtensions(upper, directory);
                }
            }

            foreach (string placeholder in Placeholders)
            {
                if (!basename.Contains(placeholder, StringComparison.Ordinal)) continue;
                for (char replacement = 'a'; replacement <= 'z'; replacement++)
                {
                    string replaced = basename.Replace(placeholder, replacement.ToString(), StringComparison.Ordinal);
                    if (replaced == basename) continue;
                    CheckCandidate(replaced, directory);
                    if (expandExtensions) CheckExtensions(replaced, directory);
                }
                for (char replacement = '0'; replacement <= '9'; replacement++)
                {
                    string replaced = basename.Replace(placeholder, replacement.ToString(), StringComparison.Ordinal);
                    if (replaced == basename) continue;
                    CheckCandidate(replaced, directory);
                    if (expandExtensions) CheckExtensions(replaced, directory);
                }
            }
        }

        private void CheckExtensions(string name, string? directory)
        {
            if (HasExtension(name)) return;
            foreach (string extension in _extensionCandidates)
                CheckCandidate(name + extension, directory);
            if (_extensionCandidates.Contains(".sli", StringComparer.OrdinalIgnoreCase))
            {
                foreach (string audioExtension in new[] { ".ogg", ".wav", ".mp3", ".opus" })
                    CheckCandidate(name + audioExtension + ".sli", directory);
            }
        }

        private static bool HasExtension(string name)
        {
            int dot = name.LastIndexOf('.');
            return dot > 0 && dot < name.Length - 1;
        }

        private void CheckCandidate(string candidate, string? directory)
        {
            if (candidate.Length is < 2 or > 120 || _candidateBudget <= 0) return;
            if (!_seen.Add(candidate)) return;
            _candidateBudget--;
            Span<byte> hash = stackalloc byte[32];
            Hxv4Names.HashFilename(candidate, hash);
            (ulong, ulong, ulong, ulong) key = ToHashKey(hash);
            if (!_targets.TryGetValue(key, out List<Hxv4SchemeTransform.Hxv4IndexRecord>? records)) return;

            bool added = false;
            foreach (Hxv4SchemeTransform.Hxv4IndexRecord record in records)
            {
                if (_resolved.ContainsKey(record.Id)) continue;
                string path = ResolveDisplayPath(record, candidate, directory);
                if (!_usedPaths.Add(path))
                {
                    path = $"hxv4/{record.Id:x8}/{candidate}";
                    _usedPaths.Add(path);
                }
                if (_resolved.TryAdd(record.Id, path))
                {
                    _recovered.Add(record.Id);
                    added = true;
                }
            }
            if (added)
            {
                _matchedNames.Add(candidate);
                int dot = candidate.LastIndexOf('.');
                if (dot > 0)
                {
                    string stem = candidate[..dot];
                    foreach (string extension in _extensionCandidates)
                    {
                        string sibling = stem + extension;
                        if (!string.Equals(sibling, candidate, StringComparison.Ordinal))
                            CheckCandidate(sibling, directory);
                        CheckCandidate(candidate + extension, directory);
                    }
                }
                _neighbors.Enqueue((candidate, directory));
            }
        }

        private static string ResolveDisplayPath(Hxv4SchemeTransform.Hxv4IndexRecord record, string basename, string? directory)
        {
            if (PathHashMatches(record.PathHash, "/")) return basename;
            if (!string.IsNullOrEmpty(directory) && PathHashMatches(record.PathHash, directory!))
                return directory!.Trim('/') + "/" + basename;
            int take = Math.Min(4, record.PathHash.Length);
            return $"hxv4/{Convert.ToHexString(record.PathHash.AsSpan(0, take)).ToLowerInvariant()}/{basename}";
        }

        private static bool PathHashMatches(byte[] stored, string directory)
        {
            string normalized = directory.Trim('/');
            if (normalized.Length == 0)
            {
                return HashMatchesEitherOrder(Hxv4Names.PathHash("/"), stored) ||
                       HashMatchesEitherOrder(Hxv4Names.PathHash(string.Empty), stored);
            }
            return HashMatchesEitherOrder(Hxv4Names.PathHash(normalized), stored) ||
                   HashMatchesEitherOrder(Hxv4Names.PathHash("/" + normalized), stored);
        }

        private static bool HashMatchesEitherOrder(byte[] computed, byte[] stored)
        {
            if (computed.Length != stored.Length) return false;
            bool same = true;
            bool reversed = true;
            for (int index = 0; index < stored.Length; index++)
            {
                if (computed[index] != stored[index]) same = false;
                if (computed[computed.Length - 1 - index] != stored[index]) reversed = false;
            }
            return same || reversed;
        }

        public void ExpandNeighbors()
        {
            while (_neighbors.Count > 0)
            {
                (string name, string? directory) = _neighbors.Dequeue();
                AddNumericNeighbors(name, directory);
            }
        }

        public void ExpandNumericPatterns()
        {
            if (_candidateBudget < 500_000) _candidateBudget = 500_000;
            var groups = new Dictionary<(string Prefix, string Extension, string Tail, int Width), (int Min, int Max)>();
            foreach (string name in _matchedNames)
            {
                int dot = name.LastIndexOf('.');
                if (dot <= 0) continue;
                string stem = name[..dot];
                string extension = name[dot..];
                int end = stem.Length;
                while (end > 0 && !char.IsAsciiDigit(stem[end - 1])) end--;
                if (end == stem.Length) continue;
                int start = end;
                while (start > 0 && char.IsAsciiDigit(stem[start - 1])) start--;
                int width = end - start;
                if (width is < 1 or > 6 ||
                    !int.TryParse(stem.AsSpan(start, width), NumberStyles.None,
                        CultureInfo.InvariantCulture, out int value))
                {
                    continue;
                }
                string prefix = stem[..start];
                string tail = stem[end..];
                var key = (prefix, extension, tail, width);
                groups[key] = groups.TryGetValue(key, out (int Min, int Max) range)
                    ? (Math.Min(range.Min, value), Math.Max(range.Max, value))
                    : (value, value);
            }

            foreach (((string prefix, string extension, string tail, int width), (int min, int max)) in groups)
            {
                bool alphabeticPrefix = prefix.Length >= 2 && prefix.All(char.IsAsciiLetter);
                for (int candidateWidth = 1; candidateWidth <= (alphabeticPrefix ? 3 : width); candidateWidth++)
                {
                    if (candidateWidth != width &&
                        (candidateWidth > 3 || !alphabeticPrefix))
                    {
                        continue;
                    }
                    int low;
                    int high;
                    if (candidateWidth <= 3)
                    {
                        low = 0;
                        high = candidateWidth == 1 ? 9 : candidateWidth == 2 ? 99 : 999;
                    }
                    else
                    {
                        low = Math.Max(0, min - NeighborRadius);
                        high = Math.Min(999_999, max + NeighborRadius);
                    }
                    bool letterTail = candidateWidth <= 3 && tail.Length == 1 && char.IsAsciiLetter(tail[0]);
                    bool emptyTail = candidateWidth <= 3 && tail.Length == 0;
                    for (int candidateValue = low; candidateValue <= high; candidateValue++)
                    {
                        string digits = candidateValue.ToString(
                            $"D{candidateWidth}",
                            CultureInfo.InvariantCulture);
                        CheckCandidate(prefix + digits + tail + extension, directory: null);
                        if (emptyTail || letterTail)
                        {
                            for (char letter = 'a'; letter <= 'z'; letter++)
                                CheckCandidate(prefix + digits + letter + extension, directory: null);
                        }
                    }
                }
            }
        }

        private void AddNumericNeighbors(string seed, string? directory)
        {
            int dot = seed.LastIndexOf('.');
            string stem = dot > 0 ? seed[..dot] : seed;
            string extension = dot > 0 ? seed[dot..] : string.Empty;
            int end = stem.Length - 1;
            while (end >= 0 && !char.IsAsciiDigit(stem[end])) end--;
            if (end < 0) return;
            end++;
            int start = end;
            while (start > 0 && char.IsAsciiDigit(stem[start - 1])) start--;
            if (end - start > 6) return;

            string digits = stem[start..end];
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                return;

            string prefix = stem[..start];
            string tail = stem[end..];
            int width = digits.Length;
            int low = Math.Max(0, value - NeighborRadius);
            int high = Math.Min(999_999, value + NeighborRadius);
            for (int candidateValue = low; candidateValue <= high; candidateValue++)
            {
                if (candidateValue == value) continue;
                string candidate = prefix +
                    candidateValue.ToString($"D{width}", CultureInfo.InvariantCulture) +
                    tail + extension;
                CheckCandidate(candidate, directory);
            }
        }

        public void AddFallbacks()
        {
            foreach ((uint id, string extension) in _fallbackExtension)
            {
                if (_resolved.ContainsKey(id)) continue;
                _resolved[id] = $"hxv4/{id:x8}{extension}";
            }
        }

        public Dictionary<uint, string> Result() => new(_resolved);

        private static string SniffExtension(ReadOnlySpan<byte> bytes)
        {
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47])) return ".png";
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return ".jpg";
            if (bytes.StartsWith("TLG"u8)) return ".tlg";
            if (bytes.StartsWith("OggS"u8)) return ".ogg";
            if (bytes.StartsWith("OpusHead"u8)) return ".opus";
            if (bytes.StartsWith("AJPM"u8)) return ".amv";
            if (bytes.StartsWith((ReadOnlySpan<byte>)[
                    0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
                    0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C])) return ".wmv";
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0xBA])) return ".mpg";
            if (bytes.Length >= 8 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8)) return ".mp4";
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])) return ".webm";
            if (bytes.StartsWith("RIFF"u8) && bytes.Length >= 12)
            {
                if (bytes.Slice(8).StartsWith("WEBP"u8)) return ".webp";
                if (bytes.Slice(8).StartsWith("WAVE"u8)) return ".wav";
            }
            if (bytes.StartsWith("TJS2100\0"u8)) return ".tjs";
            if (bytes.StartsWith("TJS/4s0\0"u8) || bytes.StartsWith("TJS/ns0\0"u8)) return ".pbd";
            if (bytes.StartsWith("PSB\0"u8)) return ".psb";
            if (bytes.StartsWith("BM"u8)) return ".bmp";
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFE]))
            {
                byte[]? decoded = TryDecodeKiriKiriText(bytes.ToArray());
                string text = decoded is not null
                    ? Encoding.Unicode.GetString(decoded, 2, decoded.Length - 2)
                    : Encoding.Latin1.GetString(bytes);
                return text.Contains("=>", StringComparison.Ordinal) ||
                       text.Contains("function", StringComparison.Ordinal) ||
                       text.Contains("var ", StringComparison.Ordinal)
                    ? ".tjs"
                    : ".txt";
            }
            if (LooksTextual(bytes))
            {
                string text = Encoding.UTF8.GetString(bytes);
                if (text.Contains("Sound Loop Information", StringComparison.Ordinal))
                    return ".sli";
                return ".txt";
            }
            return ".bin";
        }
    }
}
