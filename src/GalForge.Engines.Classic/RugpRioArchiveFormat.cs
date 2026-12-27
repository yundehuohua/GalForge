using System.Globalization;
using GalForge.Infrastructure.Security;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room reader for rUGP (âge) RIO object archives (.rio / .rio.ici + split .rio.002/.003 volumes).
/// Supports classic unencrypted RIO archives (signature 0x596E32CD) and encrypted ICI-indexed multi-volume
/// archives (CObjectArcMan + CrelicUnitedGameProject + CBoxOcean expansion).
/// </summary>
public sealed class RugpRioArchiveFormat()
    : ClassicFormat("archive.rugp.rio", "rUGP RIO", "rUGP", ".rio", ".ici"), IArchiveFormat
{
    internal const uint EncryptedSizeXor1 = 0xC92E568Bu;
    internal const uint EncryptedSizeXor2 = 0xC92E568Fu;
    internal const uint EncryptedKeyStep = 0xA3B376C9u;
    internal const uint RioKey = 0x7E6B8CE2u;
    internal const uint IciKey = 0xB29D5A0Cu;
    internal const uint ExtentOffsetBias = 0xA2FB6AD1u;
    internal const uint ExtentSizeBias = 0xE7B5D9F8u;

    internal const uint IciSignature = 0x673CE92Au;
    internal const uint EncryptedSignature = 0x1EDB927Cu;
    internal const uint RioSignature = 0x596E32CDu;
    internal const uint ObjectSignature = 0x29F6CBA4u;

    private const int MaxClassListDepth = 40;
    private const long MaxIciFileBytes = 32L * 1024 * 1024;
    private const long MaxTocWindowBytes = 64L * 1024 * 1024;

    private static readonly char[] CharMap1 =
        ['e', 'a', 'i', 't', 'r', 'o', 's', 'd', 'u', 'c', 'm', 'n', 'S', 'g', 'l', 'R'];

    private static readonly char[] CharMap2 =
        ['\x01', 'C', 'O', 'F', 'L', 'f', 'B', 'M', 'x', 'p', 'h', 'y', 'A', 'V', 'b', 'I'];

    private static readonly char[] CharMap3 =
    [
        'E', 'H', 'T', 'D', 'P', 'W', 'X', 'k', 'q', 'v', 'N', 'j', 'w', 'G', 'z', '0',
        '2', 'U', '_', 'K', '1', '5', 'J', 'Q', 'Z', '4', '6', '7', '8', '3', '9', '\0'
    ];

    private static readonly Dictionary<string, string> BasicTypeMap = new(StringComparer.Ordinal)
    {
        ["バイト"] = "byte",
        ["短正整数"] = "short",
        ["短整数"] = "ushort",
        ["正整数"] = "int",
        ["整数"] = "uint",
        ["色"] = "Color"
    };

    private static readonly HashSet<string> SupportedResourceClasses = new(StringComparer.Ordinal)
    {
        "CRip007", "CRip008", "CRip", "Cr6Ti", "CS5i", "CIcon", "CBg2d",
        "CRsa", "CVmFunc", "CWaveAudio", "CrelicHicompAudio"
    };

    internal static readonly HashSet<string> MediaResourceClasses = new(StringComparer.Ordinal)
    {
        "CRip007", "CRip008", "CRip", "Cr6Ti", "CS5i", "CIcon", "CBg2d",
        "CWaveAudio", "CrelicHicompAudio"
    };

    private readonly record struct ArcVolumeSpec(string RioName, long RioOffsetUnits, long RioSize);

    private sealed record IciMetadata(int TocOffsetUnits, int TocSize, string RioFileName, List<ArcVolumeSpec> Volumes);

    private sealed class OceanNode(string name)
    {
        public string Name { get; set; } = name;
        public string? ClassName { get; set; }
        public OceanNode? Parent { get; set; }
        public int Flags { get; set; }
        public uint Offset { get; set; }
        public uint Size { get; set; }
        public int Schema { get; set; } = -1;
        public bool Decoded { get; set; }
        public bool IsRoot { get; set; }

        public string GetLogicalPath()
        {
            var parts = new List<string>();
            var visited = new HashSet<OceanNode>(ReferenceEqualityComparer.Instance);
            for (var cur = this; cur is not null && !cur.IsRoot && visited.Add(cur); cur = cur.Parent)
            {
                if (!string.IsNullOrWhiteSpace(cur.ClassName) && !string.IsNullOrWhiteSpace(cur.Name))
                    parts.Add(cur.Name);
            }
            parts.Reverse();
            return string.Join('/', parts);
        }
    }

    private sealed record ResolvedEntry(
        string OriginalName,
        string NormalizedPath,
        string ClassName,
        string? VolumeName,
        long LocalOffset,
        long GlobalOffset,
        long Size,
        int Flags,
        int Schema,
        string? UnavailableReason,
        DiagnosticCode UnavailableCode);

    public new FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 8 || limits.MaxProbeBytes < 8)
                return FormatProbeResult.NoMatch(FormatId);

            if (virtualName.EndsWith(".ici", StringComparison.OrdinalIgnoreCase))
            {
                if (IsValidEncryptedIci(source, limits))
                    return new FormatProbeResult(FormatId, 0.97, ["rUGP encrypted ICI object-directory index"]);
                return FormatProbeResult.NoMatch(FormatId);
            }

            if (source.ReadUInt32LE(0) == RioSignature)
                return new FormatProbeResult(FormatId, 0.96, ["rUGP RIO archive signature 0x596E32CD"]);

            if (virtualName.EndsWith(".rio", StringComparison.OrdinalIgnoreCase) && source.Length >= 64)
            {
                int probeLen = (int)Math.Min(64, Math.Min(source.Length, limits.MaxProbeBytes));
                Span<byte> sample = stackalloc byte[probeLen];
                source.ReadExactlyAt(0, sample);
                Span<bool> seen = stackalloc bool[256];
                int distinct = 0;
                for (int i = 0; i < probeLen; i++)
                {
                    if (!seen[sample[i]])
                    {
                        seen[sample[i]] = true;
                        distinct++;
                    }
                }
                if (distinct >= 8)
                    return new FormatProbeResult(FormatId, 0.60, ["rUGP .rio container extension (requires .ici index)"]);
            }
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
        }

        return FormatProbeResult.NoMatch(FormatId);
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
        => Probe(virtualName, source, limits);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
        => Probe(name, source, limits).IsMatch;

    private static bool IsValidEncryptedIci(IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 10 || source.Length > MaxIciFileBytes || limits.MaxProbeBytes < 8)
            return false;

        Span<byte> hdr = stackalloc byte[8];
        source.ReadExactlyAt(0, hdr);
        if (!TryDecodeEncryptedHeader(hdr, out int plainSize) || plainSize <= 0)
            return false;

        long expectedLen = EncryptedStorageSize(plainSize);
        if (expectedLen != source.Length)
            return false;

        int firstChunk = Math.Min(0x20, plainSize);
        int verifyBytes = 8 + firstChunk + (firstChunk == 0x20 ? 2 : 0);
        if (limits.MaxProbeBytes < verifyBytes || source.Length < verifyBytes)
            return true;

        Span<byte> buf = stackalloc byte[42];
        source.ReadExactlyAt(0, buf[..verifyBytes]);
        uint key = IciKey;
        ushort checksum = 0;
        for (int i = 0; i < firstChunk; i++)
        {
            byte plain = (byte)(buf[8 + i] ^ (key & 0xFF));
            checksum = unchecked((ushort)(checksum + plain * (firstChunk - i)));
            key = AdvanceKey(key);
        }

        if (firstChunk == 0x20)
        {
            ushort stored = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(8 + 0x20, 2));
            return stored == checksum;
        }

        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        var ownedExtraSources = new List<IBinarySource>();
        bool ownershipTransferred = false;

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (!virtualName.EndsWith(".ici", StringComparison.OrdinalIgnoreCase) &&
                source.Length >= 8 && source.ReadUInt32LE(0) == RioSignature)
            {
                var session = OpenUnencryptedRio(virtualName, source, context);
                ownershipTransferred = true;
                return Result<IArchiveSession>.Ok(session);
            }

            IciMetadata ici;
            IBinarySource mainRioSource;
            string mainRioName;

            long indexBytesUsed = 0;
            if (virtualName.EndsWith(".ici", StringComparison.OrdinalIgnoreCase))
            {
                long iciBudget = Math.Min(MaxIciFileBytes, context.Limits.MaxIndexBytes);
                byte[] iciBytes = Bytes(source, 0, source.Length, iciBudget, context.CancellationToken);
                indexBytesUsed = checked(indexBytesUsed + iciBytes.Length);
                ici = ParseIci(iciBytes);

                if (context.CompanionResolver is null)
                {
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.MissingCompanion,
                        "打开 rUGP .ici 索引需要同目录的 .rio 主封包，但当前未提供 CompanionResolver。",
                        virtualName);
                }

                string candidateRio = ResolveMainRioName(virtualName, ici);
                var openedMain = await context.CompanionResolver.TryOpenCompanionAsync(candidateRio, context).ConfigureAwait(false);
                if (!openedMain.IsSuccess && !string.Equals(candidateRio, ici.RioFileName, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(ici.RioFileName))
                {
                    openedMain = await context.CompanionResolver.TryOpenCompanionAsync(ici.RioFileName, context).ConfigureAwait(false);
                    if (openedMain.IsSuccess) candidateRio = ici.RioFileName;
                }

                if (!openedMain.IsSuccess)
                {
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.MissingCompanion,
                        $"未能找到 rUGP 主封包 '{candidateRio}'。",
                        virtualName);
                }

                mainRioSource = openedMain.Value;
                ownedExtraSources.Add(mainRioSource);
                mainRioName = candidateRio;
            }
            else
            {
                if (context.CompanionResolver is null)
                {
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.MissingCompanion,
                        "打开加密 rUGP .rio 封包需要同目录的 .rio.ici 索引文件。",
                        virtualName);
                }

                string fileName = Path.GetFileName(virtualName);
                string iciCandidate1 = fileName + ".ici";
                string iciCandidate2 = Path.ChangeExtension(fileName, ".ici");

                var openedIci = await context.CompanionResolver.TryOpenCompanionAsync(iciCandidate1, context).ConfigureAwait(false);
                if (!openedIci.IsSuccess && !string.Equals(iciCandidate1, iciCandidate2, StringComparison.OrdinalIgnoreCase))
                    openedIci = await context.CompanionResolver.TryOpenCompanionAsync(iciCandidate2, context).ConfigureAwait(false);

                if (!openedIci.IsSuccess)
                {
                    return Result<IArchiveSession>.Fail(
                        DiagnosticCode.MissingCompanion,
                        $"未能找到 rUGP 索引文件 '{iciCandidate1}'。",
                        virtualName);
                }

                using var iciSrc = openedIci.Value;
                long iciBudget = Math.Min(MaxIciFileBytes, context.Limits.MaxIndexBytes);
                byte[] iciBytes = Bytes(iciSrc, 0, iciSrc.Length, iciBudget, context.CancellationToken);
                indexBytesUsed = checked(indexBytesUsed + iciBytes.Length);
                ici = ParseIci(iciBytes);
                mainRioSource = source;
                mainRioName = fileName;
            }

            var volumes = new Dictionary<string, IBinarySource>(StringComparer.OrdinalIgnoreCase);
            if (ici.Volumes.Count > 0)
                volumes[ici.Volumes[0].RioName] = mainRioSource;
            else
                volumes[mainRioName] = mainRioSource;

            if (context.CompanionResolver is not null)
            {
                for (int i = 1; i < ici.Volumes.Count; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    string volName = Path.GetFileName(ici.Volumes[i].RioName);
                    if (string.IsNullOrWhiteSpace(volName) || volumes.ContainsKey(ici.Volumes[i].RioName))
                        continue;

                    var volResult = await context.CompanionResolver.TryOpenCompanionAsync(volName, context).ConfigureAwait(false);
                    if (volResult.IsSuccess)
                    {
                        ownedExtraSources.Add(volResult.Value);
                        volumes[ici.Volumes[i].RioName] = volResult.Value;
                    }
                }
            }

            long remainingIndexBudget = context.Limits.MaxIndexBytes - indexBytesUsed;
            Require(remainingIndexBudget >= 16, "rUGP index budget exhausted after reading ICI.");
            var (tocData, tocPhysical, shift) = ReadEncryptedToc(mainRioSource, ici, remainingIndexBudget, context);
            indexBytesUsed = checked(indexBytesUsed + tocData.Length);
            var parser = new RioStreamParser(tocData, shift, encrypted: true, context.Limits, context.CancellationToken);
            string rootClass = parser.DeserializeRoot();

            // Expand CBoxOcean if root references contain no direct supported media/script classes.
            bool hasDirectSupported = parser.LoadArray.OfType<OceanNode>()
                .Any(static n => n.ClassName is not null && SupportedResourceClasses.Contains(n.ClassName));
            if (!hasDirectSupported)
            {
                var boxNode = parser.LoadArray.OfType<OceanNode>().FirstOrDefault(static n => n.ClassName == "CBoxOcean");
                if (boxNode is not null)
                {
                    var (boxGlobalOffset, boxExtent) = ResolveNodeExtent(boxNode, shift);
                    if (TryLocateVolume(ici.Volumes, shift, boxGlobalOffset, boxExtent, volumes, out _, out var boxVolSrc, out long boxLocalOffset, out _, out _) &&
                        boxVolSrc is not null && boxExtent > 0)
                    {
                        long boxBudget = Math.Min(MaxTocWindowBytes, Math.Max(0L, context.Limits.MaxIndexBytes - indexBytesUsed));
                        long readLen = Math.Min(Math.Max(boxExtent + 0x100L, 0x1000L), boxVolSrc.Length - boxLocalOffset);
                        if (readLen > 0 && readLen <= boxBudget)
                        {
                            byte[] boxBytes = Bytes(boxVolSrc, boxLocalOffset, readLen, boxBudget, context.CancellationToken);
                            parser.ExpandBoxOcean(boxNode, boxBytes);
                        }
                    }
                }
            }

            var resolvedEntries = BuildEntriesFromNodes(
                parser.CollectUniqueNodes(),
                ici.Volumes,
                shift,
                volumes,
                context.Limits,
                context.CancellationToken);

            // Several rUGP releases (Muv-Luv Win7 and similar) keep an ICI object graph that
            // only lists small runtime objects while the actual picture/audio records live in
            // the raw RIO stream. When the directory exposes no media class at all, scan the
            // loaded RIO volumes for serialized AGES image records (Cr6Ti / CRip008).
            int scannedAgesCount = 0;
            if (!resolvedEntries.Any(static e => MediaResourceClasses.Contains(e.ClassName)))
            {
                var scanned = ScanRawAgesImages(ici.Volumes, shift, volumes, context);
                scannedAgesCount = scanned.Count;
                if (scanned.Count > 0)
                {
                    var usedPaths = new HashSet<string>(resolvedEntries.Select(static e => e.NormalizedPath), StringComparer.OrdinalIgnoreCase);
                    foreach (var item in scanned)
                    {
                        if (usedPaths.Add(item.NormalizedPath))
                            resolvedEntries.Add(item);
                    }
                }
            }

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rugp.mode"] = "encrypted-ici",
                ["rugp.rootClass"] = rootClass,
                ["rugp.tocPhysicalOffset"] = tocPhysical.ToString(CultureInfo.InvariantCulture),
                ["rugp.allocationUnitBytes"] = (1 << shift).ToString(CultureInfo.InvariantCulture),
                ["rugp.declaredVolumes"] = ici.Volumes.Count.ToString(CultureInfo.InvariantCulture),
                ["rugp.loadedVolumes"] = volumes.Count.ToString(CultureInfo.InvariantCulture),
                ["entryCount"] = resolvedEntries.Count.ToString(CultureInfo.InvariantCulture),
                ["rugp.tocSize"] = ici.TocSize.ToString(CultureInfo.InvariantCulture),
                ["rugp.scannedMediaCount"] = scannedAgesCount.ToString(CultureInfo.InvariantCulture)
            };

            ownershipTransferred = true;
            return Result<IArchiveSession>.Ok(new RugpRioSession(
                this,
                virtualName,
                source,
                ownedExtraSources,
                volumes,
                resolvedEntries,
                metadata));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                foreach (var extra in ownedExtraSources)
                    await extra.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private RugpRioSession OpenUnencryptedRio(string virtualName, IBinarySource source, OperationContext context)
    {
        long tocBudget = Math.Min(Math.Min(source.Length, MaxTocWindowBytes), context.Limits.MaxIndexBytes);
        byte[] tocData = Bytes(source, 0, tocBudget, tocBudget, context.CancellationToken);

        var parser = new RioStreamParser(tocData, shift: 0, encrypted: false, context.Limits, context.CancellationToken);
        string rootClass = parser.DeserializeRoot();

        string volName = Path.GetFileName(virtualName);
        var volSpecs = new List<ArcVolumeSpec> { new(volName, 0, source.Length) };
        var volumes = new Dictionary<string, IBinarySource>(StringComparer.OrdinalIgnoreCase)
        {
            [volName] = source
        };

        var resolvedEntries = BuildEntriesFromNodes(
            parser.CollectUniqueNodes(),
            volSpecs,
            shift: 0,
            volumes,
            context.Limits,
            context.CancellationToken);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rugp.mode"] = "plain-rio",
            ["rugp.rootClass"] = rootClass,
            ["rugp.declaredVolumes"] = "1",
            ["rugp.loadedVolumes"] = "1",
            ["entryCount"] = resolvedEntries.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new RugpRioSession(this, virtualName, source, [], volumes, resolvedEntries, metadata);
    }

    private static string ResolveMainRioName(string iciVirtualName, IciMetadata ici)
    {
        string fileName = Path.GetFileName(iciVirtualName);
        if (fileName.EndsWith(".rio.ici", StringComparison.OrdinalIgnoreCase))
            return fileName[..^4];
        if (ici.Volumes.Count > 0 && !string.IsNullOrWhiteSpace(ici.Volumes[0].RioName))
            return Path.GetFileName(ici.Volumes[0].RioName);
        if (!string.IsNullOrWhiteSpace(ici.RioFileName))
            return Path.GetFileName(ici.RioFileName);
        return Path.ChangeExtension(fileName, ".rio");
    }

    private static (byte[] Data, long TocPhysical, int Shift) ReadEncryptedToc(
        IBinarySource mainRio,
        IciMetadata ici,
        long remainingIndexBudget,
        OperationContext context)
    {
        Require(ici.TocOffsetUnits >= 0 && ici.TocSize > 0, "Invalid rUGP ICI TOC offset or size.");

        long tocPhysical = -1;
        int shift = -1;
        Span<byte> sig = stackalloc byte[4];
        for (int candidateShift = 0; candidateShift <= 3; candidateShift++)
        {
            long candidate = (long)ici.TocOffsetUnits << candidateShift;
            if (candidate < 0 || candidate + 4 > mainRio.Length)
                continue;
            mainRio.ReadExactlyAt(candidate, sig);
            if (BinaryPrimitives.ReadUInt32LittleEndian(sig) == EncryptedSignature)
            {
                tocPhysical = candidate;
                shift = candidateShift;
                break;
            }
        }

        Require(tocPhysical >= 0 && shift >= 0, "Could not locate encrypted rUGP RIO TOC signature (0x1EDB927C).");
        long requested = Math.Max((long)ici.TocSize << shift, (long)ici.TocSize + 0x10000L);
        long budget = Math.Min(MaxTocWindowBytes, remainingIndexBudget);
        long readSize = Math.Min(mainRio.Length - tocPhysical, Math.Min(requested, budget));
        Require(readSize >= 16, "Truncated rUGP RIO TOC section.");

        byte[] data = Bytes(mainRio, tocPhysical, readSize, budget, context.CancellationToken);
        return (data, tocPhysical, shift);
    }

    private static List<ResolvedEntry> BuildEntriesFromNodes(
        List<OceanNode> nodes,
        List<ArcVolumeSpec> volumeSpecs,
        int shift,
        Dictionary<string, IBinarySource> volumes,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var entries = new List<ResolvedEntry>(Math.Min(nodes.Count, 4096));
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long metadataUsed = 0;

        for (int i = 0; i < nodes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var node = nodes[i];
            if (node.IsRoot || string.IsNullOrWhiteSpace(node.ClassName))
                continue;

            var (globalOffset, extent) = ResolveNodeExtent(node, shift);
            if (extent == 0 && (node.Flags & 8) == 0)
                continue;

            Size(entries.Count + 1, limits.MaxEntryCount);

            string className = node.ClassName;
            string ext = ClassToExtension(className);
            string logical = node.GetLogicalPath();
            string rawPath = BuildUniqueEntryPath(logical, node.Name, className, ext, i, usedPaths);
            var safe = SafePathValidator.NormalizeRelativePath(rawPath);
            string normalized = safe.IsSuccess ? safe.Value : $"objects/{SanitizeToken(className)}_{i:D5}{ext}";
            if (!usedPaths.Add(normalized))
            {
                string stem = normalized.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                    ? normalized[..^ext.Length]
                    : normalized;
                normalized = $"{stem}_{i:D5}{ext}";
                usedPaths.Add(normalized);
            }

            metadataUsed = checked(metadataUsed + (long)(rawPath.Length + normalized.Length + className.Length) * 2L + 64L);
            Size(metadataUsed, limits.MaxMetadataBytes);

            string? unavailableReason = null;
            DiagnosticCode unavailableCode = DiagnosticCode.MissingCompanion;
            string? volName = null;
            long localOffset = 0;

            if (extent <= 0)
            {
                unavailableReason = "RIO 对象记录未包含有效字节范围。";
                unavailableCode = DiagnosticCode.MalformedData;
            }
            else if (!TryLocateVolume(volumeSpecs, shift, globalOffset, extent, volumes, out volName, out var volSrc, out localOffset, out bool declaredFound, out bool exceededDeclaredVolume))
            {
                if (exceededDeclaredVolume)
                {
                    unavailableReason = $"对象数据范围（0x{globalOffset:X} + {extent}）超出分卷 '{volName}' 声明范围。";
                    unavailableCode = DiagnosticCode.MalformedData;
                }
                else if (declaredFound && volName is not null)
                {
                    unavailableReason = $"对象位于未加载的分卷 '{volName}'，请确保同目录存在该分卷文件。";
                    unavailableCode = DiagnosticCode.MissingCompanion;
                }
                else
                {
                    unavailableReason = $"对象全局偏移 0x{globalOffset:X} 超出已声明的 RIO 分卷范围。";
                    unavailableCode = DiagnosticCode.MalformedData;
                }
            }
            else if (volSrc is null || localOffset < 0 || localOffset > volSrc.Length || extent > volSrc.Length - localOffset)
            {
                unavailableReason = $"对象数据范围（0x{localOffset:X} + {extent}）超出分卷 '{volName}' 实际大小。";
                unavailableCode = DiagnosticCode.MalformedData;
            }

            entries.Add(new ResolvedEntry(
                rawPath,
                normalized,
                className,
                volName,
                localOffset,
                globalOffset,
                extent,
                node.Flags,
                node.Schema,
                unavailableReason,
                unavailableCode));
        }

        return entries;
    }

    private static (long GlobalOffset, long Extent) ResolveNodeExtent(OceanNode node, int shift)
    {
        uint offsetUnits = node.Offset;
        uint extent = node.Size;
        if ((node.Flags & 0x100) != 0 && !node.Decoded)
        {
            offsetUnits = DecodeExtentOffsetUnits(node.Offset);
            extent = DecodeExtentSize(node.Size);
        }

        return ((long)offsetUnits << shift, extent);
    }

    private static readonly byte[] RawAgesImageSignature = [0x45, 0x00, 0x00, 0x00];

    /// <summary>
    /// Scans raw rUGP RIO volumes for serialized old-style AGES image records whose
    /// header starts with the 0x45 dword (used by Muv-Luv Win7 and similar releases).
    /// Kind 2 records carry a Cr6Ti LSB bitstream, kind 3 records a CRip008 MSB
    /// bitstream; both are only listed when the structure and payload range are valid.
    /// </summary>
    private static List<ResolvedEntry> ScanRawAgesImages(
        List<ArcVolumeSpec> volumeSpecs,
        int shift,
        Dictionary<string, IBinarySource> volumes,
        OperationContext context)
    {
        const int ChunkBytes = 4 * 1024 * 1024;
        const int OverlapBytes = 64;
        const int HeaderProbeBytes = 48;
        var entries = new List<ResolvedEntry>();
        var buffer = new byte[ChunkBytes + OverlapBytes];
        var probe = new byte[HeaderProbeBytes];
        var seen = new HashSet<long>();
        int sequence = 0;

        foreach (var spec in volumeSpecs)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!volumes.TryGetValue(spec.RioName, out var volume) || volume.Length < HeaderProbeBytes)
                continue;

            long volumeStart = spec.RioOffsetUnits << shift;
            long length = volume.Length;
            long pos = 0;
            seen.Clear();
            while (pos < length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buffer.Length, length - pos);
                int got = ReadFully(volume, pos, buffer.AsSpan(0, want));
                if (got < HeaderProbeBytes) break;

                int coreEnd = Math.Min(got, ChunkBytes);
                ReadOnlySpan<byte> window = buffer.AsSpan(0, got);
                int searchFrom = 0;
                while (searchFrom < coreEnd)
                {
                    int hit = window[searchFrom..].IndexOf(RawAgesImageSignature);
                    if (hit < 0) break;
                    int at = searchFrom + hit;
                    searchFrom = at + 1;
                    long recordOffset = pos + at;
                    if (!seen.Add(recordOffset)) continue;

                    ReadOnlySpan<byte> header;
                    if (at + HeaderProbeBytes <= got)
                    {
                        header = window.Slice(at, HeaderProbeBytes);
                    }
                    else
                    {
                        if (recordOffset + HeaderProbeBytes > length) break;
                        if (ReadFully(volume, recordOffset, probe.AsSpan()) < HeaderProbeBytes) break;
                        header = probe;
                    }

                    if (!TryParseRawAgesImageHeader(
                            header, context.Limits,
                            out string className, out int headerBytes, out int payloadLength, out _, out _))
                        continue;

                    long recordSize = headerBytes + (long)payloadLength;
                    if (recordOffset + recordSize > length) continue;
                    if (recordSize > context.Limits.MaxExtractionBytes) continue;

                    string path = $"scanned/{className}_{sequence:D5}.rip";
                    entries.Add(new ResolvedEntry(
                        path,
                        path,
                        className,
                        spec.RioName,
                        recordOffset,
                        volumeStart + recordOffset,
                        recordSize,
                        Flags: 0,
                        Schema: -1,
                        UnavailableReason: null,
                        UnavailableCode: DiagnosticCode.MalformedData));
                    sequence++;
                }

                if (pos + coreEnd >= length) break;
                pos += coreEnd;
            }
        }

        return entries;
    }

    private static int ReadFully(IBinarySource source, long offset, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = source.ReadAt(offset + total, destination[total..]);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    internal static bool TryParseRawAgesImageHeader(
        ReadOnlySpan<byte> header,
        ResourceLimits limits,
        out string className,
        out int headerBytes,
        out int payloadLength,
        out int width,
        out int height)
    {
        className = string.Empty;
        headerBytes = 0;
        payloadLength = 0;
        width = 0;
        height = 0;
        if (header.Length < 48) return false;
        if (!RugpAgesImageDecoder.TryParseHeader(header, limits, out var parsed)) return false;
        if (parsed.HeaderBytes + (long)parsed.PayloadLength > limits.MaxExtractionBytes) return false;

        className = parsed.Kind == 2 ? "Cr6Ti" : "CRip008";
        headerBytes = parsed.HeaderBytes;
        payloadLength = parsed.PayloadLength;
        width = parsed.Width;
        height = parsed.Height;
        return true;
    }

    private static bool TryLocateVolume(
        List<ArcVolumeSpec> specs,
        int shift,
        long globalOffset,
        long extent,
        Dictionary<string, IBinarySource> volumes,
        out string? volumeName,
        out IBinarySource? volumeSource,
        out long localOffset,
        out bool declaredVolumeFound,
        out bool exceededDeclaredVolume)
    {
        foreach (var spec in specs)
        {
            long start = spec.RioOffsetUnits << shift;
            long end = checked(start + spec.RioSize);
            if (globalOffset >= start && globalOffset < end)
            {
                volumeName = spec.RioName;
                localOffset = globalOffset - start;
                declaredVolumeFound = true;
                if (extent > end - globalOffset)
                {
                    volumeSource = null;
                    exceededDeclaredVolume = true;
                    return false;
                }

                exceededDeclaredVolume = false;
                if (volumes.TryGetValue(spec.RioName, out volumeSource) &&
                    localOffset + extent <= volumeSource.Length)
                {
                    return true;
                }
                return false;
            }
        }

        volumeName = null;
        volumeSource = null;
        localOffset = 0;
        declaredVolumeFound = false;
        exceededDeclaredVolume = false;
        return false;
    }

    private static string BuildUniqueEntryPath(
        string logicalPath,
        string nodeName,
        string className,
        string ext,
        int index,
        HashSet<string> used)
    {
        var segments = logicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(static s => !string.Equals(s, "unrefix", StringComparison.OrdinalIgnoreCase))
            .Select(SanitizeToken)
            .Where(static s => s.Length > 0)
            .ToList();

        string safeClass = SanitizeToken(className);
        if (safeClass.Length == 0) safeClass = "Object";

        string leaf;
        if (!string.IsNullOrWhiteSpace(nodeName) &&
            !string.Equals(nodeName, "unrefix", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(nodeName, className, StringComparison.OrdinalIgnoreCase))
        {
            leaf = $"{SanitizeToken(nodeName)}_{safeClass}_{index:D4}{ext}";
            if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
        }
        else
        {
            leaf = $"{safeClass}_{index:D4}{ext}";
        }

        string dir = segments.Count > 0 ? string.Join('/', segments) : safeClass;
        string candidate = $"{dir}/{leaf}";
        if (used.Contains(candidate))
            candidate = $"{dir}/{safeClass}_{index:D5}{ext}";
        return candidate;
    }

    private static string SanitizeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append('_');
            else
                sb.Append(c);
        }
        return sb.ToString().Trim(' ', '.');
    }

    private static string ClassToExtension(string className) => className switch
    {
        "CRip" or "CRip007" or "CRip008" or "Cr6Ti" => ".rip",
        "CS5i" => ".s5i",
        "CrelicHicompAudio" => ".rha",
        "CWaveAudio" => ".wav",
        "CRsa" or "CVmFunc" => ".rsa",
        _ => ".rioobj"
    };

    // -------------------------------------------------------------------------
    // ICI decryption & encrypted block framing (public rUGP specification)
    // -------------------------------------------------------------------------

    internal static long EncryptedStorageSize(int plainSize)
    {
        Require(plainSize >= 0);
        return 8L + plainSize + 2L * (plainSize / 0x20);
    }

    internal static uint AdvanceKey(uint key)
    {
        uint bit = (key >> 15) & 1u;
        return ~(bit + unchecked(key * 2u) + EncryptedKeyStep);
    }

    internal static bool TryDecodeEncryptedHeader(ReadOnlySpan<byte> header, out int plainSize)
    {
        plainSize = 0;
        if (header.Length < 8) return false;
        uint stored1 = BinaryPrimitives.ReadUInt32LittleEndian(header);
        uint stored2 = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        uint size1 = ~(stored1 ^ EncryptedSizeXor1);
        uint size2 = (stored2 ^ EncryptedSizeXor2) >> 3;
        if (size1 != size2 || size1 > MaxTocWindowBytes)
            return false;
        plainSize = (int)size1;
        return true;
    }

    internal static byte[] DecodeEncryptedBlock(ReadOnlySpan<byte> data, uint key, int offset, out int consumedEnd)
    {
        Require(offset >= 0 && offset + 8 <= data.Length, "Truncated rUGP encrypted block header.");
        Require(TryDecodeEncryptedHeader(data.Slice(offset, 8), out int size), "Invalid rUGP encrypted block size header.");

        long needed = EncryptedStorageSize(size);
        Require(needed <= data.Length - offset, "Truncated rUGP encrypted block payload.");

        byte[] output = new byte[size];
        int src = offset + 8;
        int dst = 0;
        uint state = key;

        while (dst < size)
        {
            int portion = Math.Min(0x20, size - dst);
            ushort checksum = 0;
            for (int i = 0; i < portion; i++)
            {
                byte plain = (byte)(data[src + i] ^ (state & 0xFF));
                output[dst + i] = plain;
                checksum = unchecked((ushort)(checksum + plain * (portion - i)));
                state = AdvanceKey(state);
            }
            src += portion;
            dst += portion;

            if (portion == 0x20)
            {
                ushort stored = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(src, 2));
                Require(stored == checksum, "rUGP encrypted block checksum mismatch.");
                src += 2;
            }
        }

        consumedEnd = src;
        return output;
    }

    internal static byte[] DecryptIciPayload(ReadOnlySpan<byte> input)
    {
        byte[] stage1 = DeinterleaveColumns(input, 6);
        byte acc = 0;
        for (int i = 0; i < stage1.Length; i++)
        {
            byte val = unchecked((byte)(stage1[i] - acc));
            acc = unchecked((byte)(acc + val));
            stage1[i] = (byte)(val ^ 0xA5);
        }

        byte[] stage2 = DeinterleaveColumns(stage1, 5);
        acc = 0;
        for (int i = stage2.Length - 1; i >= 0; i--)
        {
            byte val = unchecked((byte)(stage2[i] - acc));
            acc = unchecked((byte)(acc + val));
            stage2[i] = val;
        }

        byte[] stage3 = DeinterleaveColumns(stage2, 3);
        int full = stage3.Length - stage3.Length % 3;
        for (int i = 0; i < full; i += 3)
        {
            stage3[i] ^= 0x18;
            stage3[i + 1] ^= 0x3F;
            stage3[i + 2] ^= 0xE2;
        }

        return stage3;
    }

    private static byte[] DeinterleaveColumns(ReadOnlySpan<byte> data, int lanes)
    {
        int count = Math.DivRem(data.Length, lanes, out int tail);
        byte[] output = new byte[data.Length];
        int dst = 0;
        for (int row = 0; row < count; row++)
        {
            for (int lane = 0; lane < lanes; lane++)
                output[dst++] = data[row + count * lane];
        }
        if (tail > 0)
            data[(data.Length - tail)..].CopyTo(output.AsSpan(dst, tail));
        return output;
    }

    internal static uint DecodeExtentOffsetUnits(uint rawOffset) => unchecked(rawOffset - ExtentOffsetBias);

    internal static uint DecodeExtentSize(uint rawSize)
    {
        uint a = unchecked(rawSize - ExtentSizeBias);
        uint low19 = a >> 13;
        return (unchecked(a - (low19 & 0xFFFu)) << 19) | low19;
    }

    internal static string DecodeScrambledClassName(ReadOnlySpan<byte> encoded)
    {
        int bitPos = 0;
        int totalBits = encoded.Length * 8;

        static int ReadBits(ReadOnlySpan<byte> src, ref int pos, int total, int count)
        {
            int val = 0;
            for (int i = 0; i < count; i++)
            {
                if (pos >= total) return -1;
                int b = (src[pos >> 3] >> (pos & 7)) & 1;
                val |= b << i;
                pos++;
            }
            return val;
        }

        var bytes = new List<byte>(32);
        if (ReadBits(encoded, ref bitPos, totalBits, 1) == 0)
            bytes.Add((byte)'C');

        while (true)
        {
            int b = ReadBits(encoded, ref bitPos, totalBits, 1);
            if (b < 0) break;

            int ch;
            if (b == 0)
            {
                int idx = ReadBits(encoded, ref bitPos, totalBits, 4);
                if (idx < 0) break;
                ch = CharMap1[idx];
            }
            else if (ReadBits(encoded, ref bitPos, totalBits, 1) != 0)
            {
                int idx = ReadBits(encoded, ref bitPos, totalBits, 5);
                if (idx < 0) break;
                ch = CharMap3[idx];
            }
            else
            {
                int idx = ReadBits(encoded, ref bitPos, totalBits, 4);
                if (idx < 0) break;
                if (idx != 0)
                    ch = CharMap2[idx];
                else
                {
                    ch = ReadBits(encoded, ref bitPos, totalBits, 8);
                    if (ch < 0) break;
                }
            }

            if (ch == 0) break;
            bytes.Add((byte)ch);
        }

        return NameLenient(bytes.ToArray());
    }

    private static IciMetadata ParseIci(byte[] rawIciBytes)
    {
        byte[] decryptedStream = DecodeEncryptedBlock(rawIciBytes, IciKey, 0, out _);
        byte[] plain = DecryptIciPayload(decryptedStream);

        var r = new RioByteReader(plain);
        uint sig = r.ReadU32();
        Require(sig == IciSignature, $"Unexpected rUGP ICI signature 0x{sig:X8}.");
        ushort version = r.ReadU16();
        if (version is >= 0x10 and <= 0x3FFF)
        {
            if (version >= 0x11) _ = r.ReadU16();
        }
        else
        {
            r.Seek(r.Position - 2);
        }

        ushort wordTag = r.ReadU16();
        Require(wordTag == 0xFFFF, "Unexpected rUGP ICI root class tag.");
        _ = r.ReadU16(); // schema
        int classLen = r.ReadU16();
        Require(classLen is > 0 and < 0x100, "Invalid rUGP ICI root class length.");
        string className = Encoding.ASCII.GetString(r.ReadBytes(classLen));
        Require(className == "CObjectArcMan", $"Unexpected rUGP ICI root class '{className}'.");
        Require(r.ReadCount() == 0, "Unexpected class list in rUGP ICI header.");

        int objectVersion = r.ReadI32();
        _ = r.ReadI32();
        _ = r.ReadU8();
        _ = r.ReadU8();
        if (objectVersion >= 10)
        {
            _ = r.ReadI32();
            _ = r.ReadI32();
        }
        _ = r.ReadI32();
        _ = r.ReadI32();
        _ = r.ReadI32();

        int tocOffset = 0;
        int tocSize = 0;
        if (objectVersion >= 6)
        {
            tocOffset = r.ReadI32();
            tocSize = r.ReadI32();
            _ = r.ReadI32();
        }
        if (objectVersion >= 8)
            _ = r.ReadI32();

        _ = r.ReadString(); // title
        _ = r.ReadI32();
        _ = r.ReadString();
        _ = r.ReadI32();
        _ = r.ReadString();
        _ = r.ReadString();
        _ = r.ReadString();
        _ = r.ReadI32();
        _ = r.ReadString();

        int strCount = r.ReadCount();
        for (int i = 0; i < strCount; i++)
            _ = r.ReadString();

        _ = r.ReadI32();
        string rioFileName = objectVersion >= 9 ? r.ReadString() : string.Empty;
        if (objectVersion >= 7)
            _ = r.ReadString();
        if (objectVersion >= 5)
            _ = r.ReadI32();

        int arcCount = r.ReadCount();
        Require(arcCount is >= 0 and <= 256, "Invalid rUGP volume count in ICI.");
        var volumes = new List<ArcVolumeSpec>(arcCount);
        for (int i = 0; i < arcCount; i++)
        {
            if (r.ReadU8() != 0)
                volumes.Add(ParseInstallSource(r));
        }

        return new IciMetadata(tocOffset, tocSize, rioFileName, volumes);
    }

    private static ArcVolumeSpec ParseInstallSource(RioByteReader r)
    {
        ushort version = r.ReadU16();
        if (version >= 7)
        {
            _ = r.ReadI32();
            _ = r.ReadI32();
            _ = r.ReadU8();
            _ = r.ReadString();
        }
        _ = r.ReadString();
        _ = r.ReadString();
        _ = r.ReadString();
        _ = r.ReadString();
        _ = r.ReadString();
        _ = r.ReadI64();
        _ = r.ReadI64();
        if (version < 6)
        {
            _ = r.ReadI32();
            _ = r.ReadI32();
        }
        else
        {
            _ = r.ReadI32();
        }

        string rioName = r.ReadString();
        long rioOffset = r.ReadI64();
        long rioSize = r.ReadI64();
        Require(rioOffset >= 0 && rioSize >= 0, "Negative RIO volume offset or size in ICI.");

        if (version < 6)
            _ = r.ReadI64();

        _ = r.ReadI32();
        _ = r.ReadString();
        for (int i = 0; i < 5; i++)
            _ = r.ReadI32();
        _ = r.ReadString();

        int count = r.ReadCount();
        r.Skip(checked((long)count * 4L));
        long blockCount = (rioSize + 0xFFFFL) >> 16;
        long bitmapLen = (blockCount + 7L) >> 3;
        r.Skip(bitmapLen);

        return new ArcVolumeSpec(rioName, rioOffset, rioSize);
    }

    // -------------------------------------------------------------------------
    // rUGP Object Stream Parser (TOC + CBoxOcean expansion)
    // -------------------------------------------------------------------------

    internal sealed class RioByteReader(byte[] data)
    {
        public byte[] Data => data;
        public int Position { get; private set; }
        public int Remaining => data.Length - Position;

        public void Seek(int pos)
        {
            Require(pos >= 0 && pos <= data.Length, "Seek outside rUGP buffer.");
            Position = pos;
        }

        public void Skip(long count)
        {
            Require(count >= 0 && count <= Remaining, "Truncated rUGP stream.");
            Position += (int)count;
        }

        public byte ReadU8()
        {
            Require(Remaining >= 1, "Unexpected EOF in rUGP stream.");
            return data[Position++];
        }

        public ushort ReadU16()
        {
            Require(Remaining >= 2, "Unexpected EOF in rUGP stream.");
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(Position, 2));
            Position += 2;
            return v;
        }

        public int ReadI32()
        {
            Require(Remaining >= 4, "Unexpected EOF in rUGP stream.");
            int v = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(Position, 4));
            Position += 4;
            return v;
        }

        public uint ReadU32()
        {
            Require(Remaining >= 4, "Unexpected EOF in rUGP stream.");
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(Position, 4));
            Position += 4;
            return v;
        }

        public long ReadI64()
        {
            Require(Remaining >= 8, "Unexpected EOF in rUGP stream.");
            long v = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(Position, 8));
            Position += 8;
            return v;
        }

        public ReadOnlySpan<byte> ReadBytes(int count)
        {
            Require(count >= 0 && count <= Remaining, "Unexpected EOF in rUGP stream.");
            var slice = data.AsSpan(Position, count);
            Position += count;
            return slice;
        }

        public int ReadCount()
        {
            int count = ReadU16();
            if (count == 0xFFFF) count = ReadI32();
            Require(count >= 0, "Negative rUGP collection count.");
            return count;
        }

        public int ReadShortCount()
        {
            int count = ReadU8();
            return count == 0xFF ? ReadU16() : count;
        }

        public string ReadString()
        {
            int len = ReadU8();
            if (len < 0xFF)
                return len == 0 ? string.Empty : NameLenient(ReadBytes(len));

            int len2 = ReadU16();
            if (len2 == 0xFFFE)
            {
                int charCount = ReadU8();
                if (charCount == 0xFF) charCount = ReadU16();
                return charCount == 0 ? string.Empty : Wide.GetString(ReadBytes(checked(charCount * 2)));
            }

            if (len2 < 0xFFFF)
                return len2 == 0 ? string.Empty : NameLenient(ReadBytes(len2));

            int len4 = ReadI32();
            Require(len4 >= 0 && len4 <= 0x100000, "Invalid rUGP string length.");
            return len4 == 0 ? string.Empty : NameLenient(ReadBytes(len4));
        }
    }

    private sealed class RioStreamParser(
        byte[] data,
        int shift,
        bool encrypted,
        ResourceLimits limits,
        CancellationToken ct)
    {
        private RioByteReader _r = new(data);
        private int _field4C = encrypted ? 4 : 0;
        private bool _field60;
        private int _objectSchema = -1;
        private int _depth;
        private readonly Dictionary<int, OceanNode> _oceanMap = new();
        private readonly Dictionary<string, OceanNode> _namedNodes = new(StringComparer.Ordinal);
        public readonly List<object?> LoadArray = [];
        public readonly List<OceanNode> Nodes = [];

        public bool IsEncrypted => (_field4C & 4) != 0;
        public int Shift => shift;
        public int Position => _r.Position;

        public string DeserializeRoot()
        {
            LoadArray.Clear();
            LoadArray.Add(null);
            LoadArray.Add(this);

            var (sig, classRef) = LoadTypeCore();
            var root = new OceanNode(string.Empty) { ClassName = classRef, IsRoot = true };
            if (sig == RioSignature) root.Flags |= 0x80;
            else if (sig == EncryptedSignature) root.Flags |= 0x180;

            LoadArray.Add(root);
            DeserializeClassList(root);

            if (classRef == "CrelicUnitedGameProject")
            {
                if (IsEncrypted)
                    DeserializeRelicEncrypted();
                else if (_r.Remaining >= 4)
                    TryDeserializeRelicPlain();
            }

            return classRef;
        }

        public List<OceanNode> CollectUniqueNodes()
        {
            var seen = new HashSet<OceanNode>(ReferenceEqualityComparer.Instance);
            var list = new List<OceanNode>(LoadArray.Count + Nodes.Count);
            foreach (var obj in LoadArray)
            {
                if (obj is OceanNode n && seen.Add(n))
                    list.Add(n);
            }
            foreach (var n in Nodes)
            {
                if (seen.Add(n))
                    list.Add(n);
            }
            return list;
        }

        public void ExpandBoxOcean(OceanNode node, byte[] boxBytes)
        {
            var savedReader = _r;
            var savedLoad = new List<object?>(LoadArray);
            bool savedField60 = _field60;
            int savedSchema = _objectSchema;

            try
            {
                _r = new RioByteReader(boxBytes);
                LoadArray.Clear();
                LoadArray.Add(null);
                LoadArray.Add(this);
                _field60 = true;

                int first = _r.ReadU8() & 3;
                int second = _r.ReadU8();
                _ = _r.ReadU8();
                if ((second >> 6) is 2 or 3)
                    _ = _r.ReadU8();

                _objectSchema = node.Schema;
                var clone = new OceanNode(node.Name)
                {
                    ClassName = node.ClassName,
                    Parent = node.Parent,
                    Flags = node.Flags,
                    Offset = node.Offset,
                    Size = node.Size,
                    Schema = node.Schema,
                    Decoded = node.Decoded
                };
                LoadArray.Add(clone);

                if (first == 2)
                {
                    int flags = _r.ReadU16();
                    _field4C = (_field4C & 0xFFFF) | (flags << 16);
                }
                else if (first == 3)
                {
                    _objectSchema = _r.ReadU16();
                    int flags = _r.ReadU16();
                    _field4C = (_field4C & 0xFFFF) | (flags << 16);
                }

                ReadRioReference("CFrameBuffer");
                int schema = _objectSchema;
                if (schema >= 17) _r.Skip(16);
                if (schema < 3)
                {
                    for (int i = 0; i < 32; i++) ReadRioReference("CBox");
                }
                if (schema >= 2)
                {
                    ReadRioReference("CSbm");
                    if (schema < 6)
                    {
                        ReadRioReference("CSbm");
                    }
                    else
                    {
                        int refCount = schema >= 7 ? 32 : 15;
                        int strCount = schema >= 7 ? 32 : 0;
                        for (int i = 0; i < refCount; i++) ReadRioReference("CSbm");
                        for (int i = 0; i < strCount; i++) _ = _r.ReadString();
                    }
                    ReadRioReference("CUnitedMenu");
                    if (schema >= 4)
                    {
                        ReadCuiList();
                        if (schema >= 5)
                        {
                            ReadRioReference("CUI");
                            ReadCuiList();
                        }
                    }
                }

                foreach (var obj in LoadArray)
                {
                    if (obj is OceanNode loaded && !Nodes.Contains(loaded))
                        Nodes.Add(loaded);
                }
            }
            catch (Exception ex) when (BadInput(ex))
            {
                // Best-effort expansion: a malformed CBoxOcean body must not fail the whole archive.
            }
            finally
            {
                _r = savedReader;
                LoadArray.Clear();
                LoadArray.AddRange(savedLoad);
                _field60 = savedField60;
                _objectSchema = savedSchema;
            }
        }

        private void ReadCuiList()
        {
            while (_r.Remaining > 0 && _r.ReadU8() != 0)
            {
                ct.ThrowIfCancellationRequested();
                ReadRioReference("CUI");
            }
        }

        private (uint Signature, string ClassName) LoadTypeCore()
        {
            uint sig = _r.ReadU32();
            Require(
                sig is IciSignature or EncryptedSignature or RioSignature or ObjectSignature,
                $"Invalid rUGP RIO signature 0x{sig:X8}.");

            ushort ver = _r.ReadU16();
            if (ver is >= 0x10 and <= 0x3FFF)
            {
                if (ver >= 0x11)
                {
                    int flags = _r.ReadU16();
                    _field4C = (_field4C & 0xFFFF) | (flags << 16);
                }
            }
            else
            {
                _r.Seek(_r.Position - 2);
            }

            if (sig == EncryptedSignature)
                _field4C |= 0x0C;

            return (sig, ReadClassRef());
        }

        private string ReadClassRef()
        {
            string? cls = ReadClass(out _);
            Require(cls is not null, "Expected rUGP class reference.");
            return cls!;
        }

        private string? ReadClass(out int obTag)
        {
            ushort wTag = _r.ReadU16();
            obTag = wTag == 0x7FFF
                ? _r.ReadI32()
                : ((wTag & 0x8000) << 16) | (wTag & ~0x8000);

            if ((obTag & unchecked((int)0x80000000)) == 0)
                return null;

            if (wTag == 0xFFFF)
            {
                ushort schema = _r.ReadU16();
                string cls;
                if ((_field4C & 8) != 0)
                {
                    int len = _r.ReadU8();
                    if (len == 0xFF) len = _r.ReadU16();
                    Require(len is >= 0 and < 0x100, "Invalid scrambled rUGP class length.");
                    cls = DecodeScrambledClassName(_r.ReadBytes(len));
                }
                else
                {
                    int len = _r.ReadU16();
                    Require(len is > 0 and < 0x100, "Invalid runtime rUGP class length.");
                    cls = Encoding.ASCII.GetString(_r.ReadBytes(len));
                }
                _objectSchema = schema;
                LoadArray.Add(cls);
                return cls;
            }

            int idx = obTag & 0x7FFFFFFF;
            if (idx <= 0 || idx >= LoadArray.Count)
                return null;
            return LoadArray[idx] as string;
        }

        private void DeserializeClassList(OceanNode root)
        {
            if (IsEncrypted && (root.Flags & 0x200) != 0)
                return;

            _depth++;
            try
            {
                Require(_depth <= MaxClassListDepth, "rUGP class-list recursion limit exceeded.");
                int count = _r.ReadCount();
                Size(Nodes.Count + count, limits.MaxEntryCount * 2L);

                for (int i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsEncrypted)
                    {
                        var node = new OceanNode("unrefix");
                        DeserializeNode(node, storeToMap: true);
                        node.Parent = root;
                        Nodes.Add(node);
                    }
                    else
                    {
                        string name = _r.ReadString();
                        if (!_namedNodes.TryGetValue(name, out var existing))
                        {
                            var node = new OceanNode(name);
                            _namedNodes[name] = node;
                            LoadArray.Add(node);
                            DeserializeNode(node, storeToMap: true);
                            node.Parent = root;
                            Nodes.Add(node);
                        }
                        else
                        {
                            LoadArray.Add(existing);
                            DeserializeNode(existing, storeToMap: false);
                        }
                    }
                }
            }
            finally
            {
                _depth--;
            }
        }

        private void DeserializeNode(OceanNode node, bool storeToMap)
        {
            ushort flags = _r.ReadU16();
            string classRef = (flags & 7) switch
            {
                0 => ReadNodeMode0Class(flags),
                1 => ReadNodeMode1Class(),
                _ => throw new InvalidDataException($"Unsupported rUGP node flags 0x{flags:X4}.")
            };

            node.ClassName = classRef;
            node.Schema = _objectSchema;
            if (storeToMap) node.Flags = flags;
            else if ((flags & 8) != 0) node.Flags |= 8;

            if ((flags & 8) != 0)
            {
                int id1 = _r.ReadI32();
                int id2 = _r.ReadI32();
                if (IsEncrypted && storeToMap)
                {
                    node.Flags |= 0x100;
                    _oceanMap.TryAdd(id1, node);
                }
                node.Offset = unchecked((uint)id1);
                node.Size = unchecked((uint)id2);
            }

            DeserializeClassList(node);
        }

        private string ReadNodeMode0Class(ushort flags)
        {
            if ((flags & 0x8000) != 0) _ = _r.ReadU8();
            else _ = _r.ReadU16();
            return ReadClassRef();
        }

        private string ReadNodeMode1Class()
        {
            _ = _r.ReadI32();
            ushort code = _r.ReadU16();
            if (code == 0x1E57) return ReadClassRef();
            if (code is 0x2D6B or 0x2F1A)
            {
                _ = _r.ReadU16();
                int len = _r.ReadU16();
                Require(len is > 0 and < 0x100, "Invalid rUGP basic type length.");
                string raw = NameLenient(_r.ReadBytes(len));
                return BasicTypeMap.GetValueOrDefault(raw, raw);
            }
            throw new InvalidDataException($"Unsupported rUGP ctype 0x{code:X4}.");
        }

        private void DeserializeRelicEncrypted()
        {
            byte[] plain = DecodeEncryptedBlock(_r.Data, RioKey, _r.Position, out _);
            var saved = _r;
            _r = new RioByteReader(plain);
            try
            {
                ReadRelicBody();
            }
            finally
            {
                _r = saved;
            }
        }

        private void TryDeserializeRelicPlain()
        {
            try
            {
                ReadRelicBody();
            }
            catch (Exception ex) when (BadInput(ex))
            {
                // Unencrypted RIO archives already expose all named nodes from DeserializeClassList.
            }
        }

        private void ReadRelicBody()
        {
            int version = _r.ReadI32();
            if (version >= 0x24)
            {
                ReadRioReference("CDatabaseBase");
                ReadRioReference("CDatabaseBase");
                ReadRioReference("CBoxOcean");
                ReadRioReference("CObjectOcean");
                ReadRioReference("CObjectOcean");
                ReadRioReference("CProcessOcean");
                if (version >= 0x25) ReadRioReference("CStdb");
                if (version >= 0x26) ReadRioReference("CRio");
                if (version >= 0x27) ReadRioReference("CRio");
                if (version >= 0x29) ReadRioReference("CRio");
                SkipUnknown1();
                if (version >= 0x28) ReadRioReference("CRio");
            }
            else if (version >= 0x20)
            {
                ReadRioReference("CProcessOcean");
                ReadRioReference("CBoxOcean");
                ReadRioReference("CObjectOcean");
                ReadRioReference("CObjectOcean");
                ReadRioReference("CSoundManEx");
                if (version >= 0x23) ReadRioReference("CDatabaseBase");
                if (version >= 0x22) ReadRioReference("CDatabaseBase");
                if (version >= 0x21) SkipUnknown1();
            }
        }

        private void SkipUnknown1()
        {
            int ver = _r.ReadI32();
            if (ver >= 0x1C)
            {
                _ = _r.ReadString();
                if (ver >= 0x1D)
                {
                    _ = _r.ReadString();
                    _ = _r.ReadString();
                }
                if (ver >= 0x1E)
                {
                    _ = _r.ReadI32();
                    _ = _r.ReadI32();
                }
                return;
            }

            if (ver >= 2) _ = _r.ReadString();
            _ = _r.ReadString();
            _ = _r.ReadString();
            _ = _r.ReadString();
            _ = _r.ReadString();
            _ = _r.ReadI32();
            if (ver == 0) return;
            if (ver >= 2)
            {
                _r.Skip(16);
                _ = _r.ReadI32();
            }
            _ = _r.ReadString();
            _ = _r.ReadString();
            if (ver >= 3) _ = _r.ReadString();
            if (ver >= 4)
            {
                _ = _r.ReadString();
                _ = _r.ReadI32();
            }
            if (ver >= 5) _ = _r.ReadI32();
            if (ver >= 6)
            {
                _ = _r.ReadString();
                _ = _r.ReadString();
                _ = _r.ReadString();
            }
        }

        private OceanNode? ReadRioReference(string baseRef)
        {
            if (!_field60)
            {
                _field60 = true;
                if (IsEncrypted)
                {
                    int skipCount = _r.ReadShortCount();
                    for (int i = 0; i < skipCount; i++)
                        LoadArray.Add(null);
                }
            }

            string? cls = ReadClass(out int tag);
            if (cls is null)
            {
                if (tag >= 0 && tag < LoadArray.Count)
                    return LoadArray[tag] as OceanNode;
                return null;
            }

            ushort flags = _r.ReadU16();
            if ((flags & 0x40) != 0)
            {
                var anon = new OceanNode(baseRef) { ClassName = cls };
                LoadArray.Add(anon);
                return anon;
            }

            int id1 = 0;
            int id2 = 0;
            if (IsEncrypted)
            {
                id1 = _r.ReadI32();
                id2 = _r.ReadI32();
            }
            else
            {
                _ = _r.ReadString();
            }

            _ = ReadRioReference("CRio");
            if ((flags & 7) != 0) _ = _r.ReadI32();
            else if ((flags & 0x8000) != 0) _ = _r.ReadU8();
            else _ = _r.ReadU16();

            OceanNode? node = null;
            if (IsEncrypted && _oceanMap.TryGetValue(id1, out node))
            {
                node.Offset = DecodeExtentOffsetUnits(unchecked((uint)id1));
                node.Size = DecodeExtentSize(unchecked((uint)id2));
                node.Decoded = true;
                node.Name = baseRef;
            }

            LoadArray.Add(node);
            return node;
        }
    }

    private sealed class RugpRioSession(
        RugpRioArchiveFormat format,
        string sourceName,
        IBinarySource primarySource,
        List<IBinarySource> ownedExtraSources,
        Dictionary<string, IBinarySource> volumes,
        List<ResolvedEntry> entries,
        IReadOnlyDictionary<string, string> metadata) : IArchiveSession
    {
        private int _disposed;

        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata => metadata;

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];

                var meta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["rugp.class"] = item.ClassName,
                    ["rugp.globalOffset"] = $"0x{item.GlobalOffset:X}",
                    ["rugp.flags"] = $"0x{item.Flags:X4}"
                };
                if (item.VolumeName is not null) meta["rugp.volume"] = item.VolumeName;
                if (item.Schema >= 0) meta["rugp.schema"] = item.Schema.ToString(CultureInfo.InvariantCulture);
                if (item.UnavailableReason is not null) meta["unavailableReason"] = item.UnavailableReason;

                var caps = item.UnavailableReason is null
                    ? ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess
                    : ArchiveEntryCapabilities.None;

                yield return new ArchiveEntry(
                    new ArchiveEntryId(i),
                    item.OriginalName,
                    item.NormalizedPath,
                    item.Size,
                    item.Size,
                    caps,
                    Metadata: meta);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();

            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, $"Entry {entryId} not found.");
                var item = entries[(int)entryId.Value];
                if (item.UnavailableReason is not null)
                    return ValueTask.FromResult(Result<IBinarySource>.Fail(item.UnavailableCode, item.UnavailableReason, item.NormalizedPath));

                if (item.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "rUGP entry exceeds extraction budget.");

                var volSource = volumes[item.VolumeName!];
                return ValueTask.FromResult(Result<IBinarySource>.Ok(volSource.SliceChecked(item.LocalOffset, item.Size)));
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var opened = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!opened.IsSuccess) return opened.MapFailure<Stream>();
            using var entry = opened.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await primarySource.DisposeAsync().ConfigureAwait(false);
            foreach (var extra in ownedExtraSources)
                await extra.DisposeAsync().ConfigureAwait(false);
        }
    }
}
