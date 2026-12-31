// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Cyberworks/AudioTINK.cs, ImageTB1.cs
using System.Globalization;
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

// Cyberworks APPENDIX (.appendix) — note Wave6Schemes "APP/Csystem" holds image-level AImageSchemes.
public sealed class CyberworksAppArchiveFormat()
    : ClassicArchive("archive.cyberworks.app", "Cyberworks APPENDIX", "Cyberworks", ".appendix")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 24 || limits.MaxProbeBytes < 20) return false;
        long indexOff = 4L + s.ReadInt32LE(0) * 2L;
        if (indexOff <= 4 || indexOff + 16 >= s.Length) return false;
        try
        {
            byte[] toc = Wave6Batch2.DecodeCyberworksToc(s, indexOff, 8, false, limits, CancellationToken.None, out uint packedSize);
            long dataOff = checked(indexOff + 16 + packedSize);
            return CyberworksIndexParser.TryParseAppendix(toc, s.Length, dataOff, limits, out var dir) && dir.Count > 0;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return false;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long indexOff = 4L + s.ReadInt32LE(0) * 2L;
        byte[] toc = Wave6Batch2.DecodeCyberworksToc(s, indexOff, 8, false, c.Limits, c.CancellationToken, out uint packedSize);
        long dataOff = checked(indexOff + 16 + packedSize);
        Require(CyberworksIndexParser.TryParseAppendix(toc, s.Length, dataOff, c.Limits, out var dir) && dir.Count > 0,
            "Invalid Cyberworks APPENDIX index.");
        return dir.ConvertAll(e => CyberworksIndexParser.ToItem(s, e));
    }
}

internal static class CyberworksIndexParser
{
    internal sealed record EntryInfo(string Name, long Offset, long Size, long Unpacked, bool IsPacked);

    internal static bool TryParseAppendix(byte[] toc, long fileLength, long dataOffset, ResourceLimits limits, out List<EntryInfo> dir)
        => TryParseBinary(toc, fileLength, limits, reversedOrder: false, singleByteType: false, filterArc: null, dataOffset, out dir);

    internal static bool TryParseArc(byte[] toc, long fileLength, int arcIdx, bool reversedOrder, ResourceLimits limits, out List<EntryInfo> dir)
        => TryParseBinary(toc, fileLength, limits, reversedOrder, singleByteType: false, filterArc: arcIdx, dataOffset: 0, out dir);

    internal static bool TryParseOld2(byte[] toc, long fileLength, ResourceLimits limits, out List<EntryInfo> dir)
        => TryParseBinary(toc, fileLength, limits, reversedOrder: false, singleByteType: true, filterArc: null, dataOffset: 0, out dir);

    private static bool TryParseBinary(
        byte[] toc,
        long fileLength,
        ResourceLimits limits,
        bool reversedOrder,
        bool singleByteType,
        int? filterArc,
        long dataOffset,
        out List<EntryInfo> dir)
    {
        dir = [];
        if (toc.Length < 21) return false;
        long pos = 0;
        uint faultId = 100000;
        while (pos < toc.Length)
        {
            if (pos + 4 > toc.Length) return false;
            int entrySize = I32(toc, (int)pos);
            if (entrySize < 0x11 || pos + 4L + entrySize > toc.Length) return false;
            if (singleByteType && entrySize > 0x11) return false;
            int p = (int)pos + 4;
            uint id = U32(toc, p);
            if (id > faultId) id = faultId++;
            uint unpacked = U32(toc, p + 4);
            uint size, relOff;
            if (reversedOrder)
            {
                relOff = U32(toc, p + 8);
                size = U32(toc, p + 12);
            }
            else
            {
                size = U32(toc, p + 8);
                relOff = U32(toc, p + 12);
            }
            byte t0 = toc[p + 16];
            byte t1 = !singleByteType && entrySize >= 18 ? toc[p + 17] : (byte)0;
            int entryArc = 0;
            if (filterArc.HasValue && entrySize >= 0x17)
                entryArc = toc[p + 22];
            pos += 4L + entrySize;

            if (filterArc.HasValue && entryArc != filterArc.Value) continue;
            long fullOff = checked(dataOffset + relOff);
            if (fullOff < 0 || checked(fullOff + size) > fileLength) continue;
            string entryName = id.ToString("D6", CultureInfo.InvariantCulture);
            if (t0 is >= 0x21 and <= 0x7E)
            {
                string ext = !singleByteType && t1 is >= 0x21 and <= 0x7E
                    ? $"{(char)t0}{(char)t1}"
                    : $"{(char)t0}";
                entryName = $"{entryName}.{ext}";
            }
            bool isPacked = unpacked != size && unpacked != 0;
            if (dir.Count + 1 > limits.MaxEntryCount) return false;
            dir.Add(new EntryInfo(entryName, fullOff, size, unpacked, isPacked));
        }
        return dir.Count > 0;
    }

    internal static bool TryParseCsv(byte[] toc, long fileLength, ResourceLimits limits, out List<EntryInfo> dir)
    {
        dir = [];
        string text;
        try { text = Sjis.GetString(toc); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(toc); }
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            string[] fields = line.Split(',');
            if (fields.Length != 5) return false;
            if (!uint.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint unpacked) ||
                !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint size) ||
                !uint.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out uint offset))
                return false;
            if (checked((long)offset + size) > fileLength) return false;
            string ext = fields[4];
            string entryName = string.IsNullOrEmpty(ext) ? fields[0] : Path.ChangeExtension(fields[0], ext);
            if (!Wave2.IsCleanName(entryName)) return false;
            bool isPacked = unpacked != size && unpacked != 0;
            if (dir.Count + 1 > limits.MaxEntryCount) return false;
            dir.Add(new EntryInfo(entryName, offset, size, unpacked, isPacked));
        }
        return dir.Count > 0;
    }

    internal static ClassicArchive.Item ToItem(IBinarySource s, EntryInfo e) =>
        e.IsPacked
            ? new(e.Name, e.Offset, e.Size, e.Unpacked, ctx =>
            {
                byte[] packed = Bytes(s, e.Offset, e.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                return Wave2.Lzss(packed, Size(e.Unpacked, ctx.Limits.MaxExtractionBytes), cancellationToken: ctx.CancellationToken);
            })
            : new(e.Name, e.Offset, e.Size);

    internal static Wave6Batch2.SimpleEntry ToSimpleEntry(IBinarySource s, EntryInfo e) =>
        e.IsPacked
            ? new(e.Name, e.Offset, e.Size, e.Unpacked, ctx =>
            {
                byte[] packed = Bytes(s, e.Offset, e.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                return Wave2.Lzss(packed, Size(e.Unpacked, ctx.Limits.MaxExtractionBytes), cancellationToken: ctx.CancellationToken);
            })
            : new(e.Name, e.Offset, e.Size);
}

// Cyberworks DAT / DAT2024 (companion TOC archive)
public abstract class CyberworksDatArchiveBase(string id, string display, bool reversed2024)
    : ClassicFormat(id, display, "Cyberworks", ".dat", ".04", ".05", ".06", ".app"), IArchiveFormat, IFormatProbe
{
    private static readonly Regex ArcRe = new(@"^.+0?(?<num>[4568])(?<idx>[a-z])?(?:\..*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DatRe = new(@"^(?<name>d[a-z]+?)(?<idx>[ah])?\.dat$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PatchRe = new(@"^patch0(?<num>[2468])\.dat$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static readonly Regex OldArcRe = new(@"^Arc0(?<num>[235])\..*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool TryParseModernName(string fileName, out string tocName, out int arcIdx)
    {
        arcIdx = 0;
        Match m = ArcRe.Match(fileName);
        if (m.Success)
        {
            char num = m.Groups["num"].Value[0];
            int idxNum = num switch { '4' => 1, '5' => 2, '6' => 3, '8' => 7, _ => -1 };
            if (idxNum >= 0)
            {
                if (m.Groups["idx"].Success)
                    arcIdx = char.ToUpperInvariant(m.Groups["idx"].Value[0]) - '@';
                int start = m.Groups["num"].Index;
                int len = m.Groups["num"].Length + (m.Groups["idx"].Success ? m.Groups["idx"].Length : 0);
                tocName = string.Concat(fileName.AsSpan(0, start), idxNum.ToString(CultureInfo.InvariantCulture), fileName.AsSpan(start + len));
                return true;
            }
        }
        m = DatRe.Match(fileName);
        if (m.Success)
        {
            string stem = m.Groups["name"].Value;
            if (m.Groups["idx"].Success && char.ToLowerInvariant(m.Groups["idx"].Value[0]) == 'a')
                arcIdx = 1;
            tocName = $"{stem}h.dat";
            return !string.Equals(tocName, fileName, StringComparison.OrdinalIgnoreCase);
        }
        m = PatchRe.Match(fileName);
        if (m.Success)
        {
            int idxNum = m.Groups["num"].Value[0] - '0' - 1;
            int start = m.Groups["num"].Index;
            tocName = string.Concat(fileName.AsSpan(0, start), idxNum.ToString(CultureInfo.InvariantCulture), fileName.AsSpan(start + 1));
            return true;
        }
        tocName = string.Empty;
        return false;
    }

    internal static bool TryParseOldName(string fileName, out string tocName)
    {
        Match m = OldArcRe.Match(fileName);
        if (m.Success)
        {
            int idxNum = m.Groups["num"].Value[0] switch { '2' => 0, '3' => 1, '5' => 4, _ => -1 };
            if (idxNum >= 0)
            {
                int start = m.Groups["num"].Index;
                tocName = string.Concat(fileName.AsSpan(0, start), idxNum.ToString(CultureInfo.InvariantCulture), fileName.AsSpan(start + 1));
                return true;
            }
        }
        tocName = string.Empty;
        return false;
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            string fileName = Wave6Batch2.BaseFileName(virtualName);
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits) &&
                (TryParseModernName(fileName, out _, out _) || TryParseOldName(fileName, out _)))
                return new FormatProbeResult(FormatId, 0.35, [$"{DisplayName} companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Cyberworks archive requires a companion TOC file via CompanionResolver.", virtualName);

            string fileName = Wave6Batch2.BaseFileName(virtualName);
            string? tocName = null;
            int arcIdx = 0;

            bool hasArc06 = !string.Equals(fileName, "Arc06.dat", StringComparison.OrdinalIgnoreCase);
            if (hasArc06)
            {
                using IBinarySource? meta = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, "Arc06.dat", context).ConfigureAwait(false);
                if (meta is { Length: > 0 and <= 0x1000 } && TryParseOldName(fileName, out string oldToc))
                    tocName = oldToc;
            }
            if (tocName is null && !TryParseModernName(fileName, out tocName, out arcIdx))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Archive filename does not match Cyberworks pattern.", virtualName);

            using IBinarySource? tocSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, tocName, context).ConfigureAwait(false);
            if (tocSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    $"Required Cyberworks companion TOC '{tocName}' not found.", virtualName);

            byte[] toc = Wave6Batch2.DecodeCyberworksToc(tocSrc, 0, 8, reversed2024, context.Limits, context.CancellationToken, out _);
            Require(CyberworksIndexParser.TryParseArc(toc, source.Length, arcIdx, reversed2024, context.Limits, out var dir),
                "Invalid Cyberworks TOC index.");
            var entries = dir.ConvertAll(e => CyberworksIndexParser.ToSimpleEntry(source, e));
            return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}

public sealed class CyberworksDatArchiveFormat()
    : CyberworksDatArchiveBase("archive.cyberworks.dat", "Cyberworks DAT", reversed2024: false);

public sealed class CyberworksDat2024ArchiveFormat()
    : CyberworksDatArchiveBase("archive.cyberworks.dat2024", "Cyberworks DAT (2024)", reversed2024: true);

// Cyberworks Old DAT (CSV / binary 0x11-byte records)
public abstract class CyberworksOldDatArchiveBase(string id, string display, bool binaryIndex)
    : ClassicFormat(id, display, "Cyberworks", ".dat"), IArchiveFormat, IFormatProbe
{
    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            string fileName = Wave6Batch2.BaseFileName(virtualName);
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits) &&
                CyberworksDatArchiveBase.TryParseOldName(fileName, out _))
                return new FormatProbeResult(FormatId, 0.35, [$"{DisplayName} companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Cyberworks legacy archive requires a companion TOC file via CompanionResolver.", virtualName);
            string fileName = Wave6Batch2.BaseFileName(virtualName);
            if (!CyberworksDatArchiveBase.TryParseOldName(fileName, out string tocName))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Archive filename does not match legacy Cyberworks pattern.", virtualName);
            using IBinarySource? tocSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, tocName, context).ConfigureAwait(false);
            if (tocSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    $"Required Cyberworks companion TOC '{tocName}' not found.", virtualName);
            byte[] toc = Wave6Batch2.DecodeCyberworksToc(tocSrc, 0, 4, false, context.Limits, context.CancellationToken, out _);
            bool ok = binaryIndex
                ? CyberworksIndexParser.TryParseOld2(toc, source.Length, context.Limits, out var dir)
                : CyberworksIndexParser.TryParseCsv(toc, source.Length, context.Limits, out dir);
            Require(ok, "Invalid legacy Cyberworks TOC index.");
            var entries = dir.ConvertAll(e => CyberworksIndexParser.ToSimpleEntry(source, e));
            return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}

public sealed class CyberworksOldDatArchiveFormat()
    : CyberworksOldDatArchiveBase("archive.cyberworks.olddat", "Cyberworks Old DAT", binaryIndex: false);

public sealed class CyberworksOldDat2ArchiveFormat()
    : CyberworksOldDatArchiveBase("archive.cyberworks.olddat2", "Cyberworks Old DAT v2", binaryIndex: true);

// Cyberworks DATA (DataXX.dat + companion Data00.dat, Wave6Schemes "DATA/Csystem")
public sealed class CyberworksDataArchiveFormat()
    : ClassicFormat("archive.cyberworks.data", "Cyberworks DATA", "Cyberworks", ".dat"), IArchiveFormat, IFormatProbe
{
    private static readonly Regex DataNameRe = new(@"^Data(?<idx>\d+)\.dat$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Wave6Schemes.SchemeCache<int[]> ExtraHeaderSizes = Wave6Schemes.CreateCache(LoadExtraHeaderSizes);

    private static int[] LoadExtraHeaderSizes()
    {
        var sizes = new List<int>();
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("DATA/Csystem", "KnownSchemes"))
        {
            if (el.TryGetProperty("ExtraHeaderSize", out JsonElement prop) && prop.TryGetInt32(out int v) && v >= 0 && !sizes.Contains(v))
                sizes.Add(v);
        }
        if (sizes.Count == 0) { sizes.Add(0); sizes.Add(4); }
        return [.. sizes];
    }

    private static bool TryParseIndex(string fileName, out int arcIndex)
    {
        arcIndex = 0;
        Match m = DataNameRe.Match(fileName);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups["idx"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out arcIndex))
            return false;
        return arcIndex > 0;
    }

    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits) &&
                TryParseIndex(Wave6Batch2.BaseFileName(virtualName), out _))
                return new FormatProbeResult(FormatId, 0.35, ["Cyberworks DATA companion archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Cyberworks DATA archive requires companion Data00.dat via CompanionResolver.", virtualName);
            if (!TryParseIndex(Wave6Batch2.BaseFileName(virtualName), out int arcIndex))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Archive filename does not match DataXX.dat pattern.", virtualName);
            using IBinarySource? tocSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, "Data00.dat", context).ConfigureAwait(false);
            if (tocSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion, "Required companion 'Data00.dat' not found.", virtualName);
            byte[] toc = Bytes(tocSrc, 0, tocSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);

            foreach (int extraSize in ExtraHeaderSizes.Value)
            {
                if (TryScan(toc, arcIndex, extraSize, source.Length, context.Limits, out var dir) && dir.Count > 0)
                {
                    var entries = dir.ConvertAll(e => CyberworksIndexParser.ToSimpleEntry(source, e));
                    return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
                }
            }
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Failed to parse Cyberworks Data00.dat index.", virtualName);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static bool TryScan(byte[] toc, int arcIndex, int extraHeaderSize, long fileLength, ResourceLimits limits, out List<CyberworksIndexParser.EntryInfo> dir)
    {
        dir = [];
        long pos = 0;
        if (pos + 4 > toc.Length) return false;
        int fileCount = I32(toc, 0);
        pos += 4;
        if (fileCount <= 0 || arcIndex >= fileCount || fileCount > 4096) return false;
        long recordStride = 0x0CL + extraHeaderSize;
        for (int i = 0; i < fileCount; i++)
        {
            if (pos + 4 > toc.Length) return false;
            int entryCount = I32(toc, (int)pos);
            pos += 4;
            if (entryCount < 0 || entryCount > limits.MaxEntryCount) return false;
            if (pos + entryCount * recordStride > toc.Length) return false;
            for (int j = 0; j < entryCount; j++)
            {
                if (i == arcIndex)
                {
                    uint unpacked = U32(toc, (int)pos);
                    uint size = U32(toc, (int)pos + 4);
                    uint offset = U32(toc, (int)pos + 8);
                    if (checked((long)offset + size) > fileLength) return false;
                    dir.Add(new CyberworksIndexParser.EntryInfo(j.ToString("D4", CultureInfo.InvariantCulture), offset, size, unpacked, unpacked != 0));
                }
                pos += recordStride;
            }
            if (pos + 4 > toc.Length) return false;
            int chunkACount = I32(toc, (int)pos);
            pos += 4;
            if (chunkACount < 0 || chunkACount > 0x100000) return false;
            for (int j = 0; j < chunkACount; j++)
            {
                pos += 0x0C;
                if (pos + 4 > toc.Length) return false;
                int extraCount = I32(toc, (int)pos);
                pos += 4;
                if (extraCount < 0 || extraCount > 0x100000) return false;
                long skip = (extraCount - 1L) * 4L + extraCount * 0x0CL;
                if (skip < 0 || pos + skip > toc.Length) return false;
                pos += skip;
            }
            if (pos + 4 > toc.Length) return false;
            int chunkBCount = I32(toc, (int)pos);
            pos += 4;
            if (chunkBCount != 0)
            {
                pos += 4;
                if (pos + 4 > toc.Length) return false;
                int extraB = I32(toc, (int)pos);
                pos += 4;
                if (extraB < 0 || extraB > 0x100000) return false;
                long skip = extraB * 8L;
                if (pos + skip > toc.Length) return false;
                pos += skip;
            }
        }
        return pos == toc.Length;
    }
}

// Cyberworks P8 PAK (structural .pak)
public sealed class CyberworksP8ArchiveFormat()
    : ClassicArchive("archive.cyberworks.p8", "Cyberworks P8 PAK", "Cyberworks", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 4 + 0x1C || limits.MaxProbeBytes < 4 + 0x1C) return false;
        int count = s.ReadInt32LE(0);
        long indexBytes = count * 0x1CL;
        if (count <= 0 || count > limits.MaxEntryCount || indexBytes > limits.MaxIndexBytes) return false;
        long indexEnd = 4L + indexBytes;
        if (indexEnd > s.Length) return false;
        int samples = (int)Math.Min(count, Math.Max(1, Math.Min(16, (limits.MaxProbeBytes - 4) / 0x1C)));
        byte[] buf = s.ReadBytesAt(4, samples * 0x1C);
        int nonEmpty = 0;
        for (int i = 0; i < samples; i++)
        {
            int p = i * 0x1C;
            if (buf[p] == 0)
            {
                for (int k = 0; k < 0x10; k++)
                    if (buf[p + k] != 0) return false;
                continue;
            }
            if (!Wave6Batch2.IsCleanCString(buf.AsSpan(p, 0x10), true, out _)) return false;
            long size = U32(buf, p + 0x10);
            long off = U32(buf, p + 0x18);
            if (off < indexEnd || checked(off + size) > s.Length) return false;
            nonEmpty++;
        }
        return nonEmpty > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        int indexBytes = Size(count * 0x1CL, c.Limits.MaxIndexBytes);
        long indexEnd = 4L + indexBytes;
        byte[] index = Bytes(s, 4, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0, p = 0; i < count; i++, p += 0x1C)
        {
            if (index[p] == 0) continue;
            Require(Wave6Batch2.IsCleanCString(index.AsSpan(p, 0x10), false, out string entryName), "Invalid P8 entry name.");
            long size = U32(index, p + 0x10);
            long off = U32(index, p + 0x18);
            Require(off >= indexEnd, "P8 entry overlaps index.");
            Bounds(off, size, s.Length);
            items.Add(new Item(entryName, off, size));
        }
        Require(items.Count > 0, "Empty P8 archive.");
        return items;
    }
}

public sealed class CyberworksTb1ImageDecoder() : ClassicImage("image.cyberworks.tb1", "Cyberworks TB1", "Cyberworks", ".tb1")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LEAF64K"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 0x14 && s.Length >= 0x18 && Magic(s, "LEAF64K"u8)
        && s.ReadUInt16LE(0x10) == 24 && s.ReadUInt16LE(0x0C) > 0 && s.ReadUInt16LE(0x0E) > 0;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0x0C), h = s.ReadUInt16LE(0x0E);
        Pixels(w, h, c.Limits);
        int stride = checked(w * 3);
        byte[] outBuf = LeafLzs.Read(s, 0x18, checked(stride * h), c);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, ClassicWave4Helper.Bgr24ToRgba(outBuf, w, h, stride, flipVertical: true))]));
    }
}

public sealed class CyberworksTinkAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.cyberworks.tink";
    public string DisplayName => "Cyberworks TINK Audio";
    public string EngineFamily => "Cyberworks";
    public IReadOnlyList<string> KnownExtensions => [".tink", ".j0", ".k0", ".u0"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 16 || source.Length < 16)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            uint s0 = source.ReadUInt32LE(0);
            uint sC = source.ReadUInt32LE(0xC);
            if (s0 is 0x6B6E6954 or 0x676E6F53 || sC is 0x6B6E6954 or 0x676E6F53) // "Tink" / "Song"
                return new FormatProbeResult(FormatId, 0.94, ["Cyberworks TINK Ogg"], IsProtected: true);
            return FormatProbeResult.NoMatch(FormatId);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 16)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "TINK stream too short.", virtualName);
            uint s0 = source.ReadUInt32LE(0);
            uint sC = source.ReadUInt32LE(0xC);
            bool hasLeadingMagic = s0 is 0x6B6E6954 or 0x676E6F53;
            if (!hasLeadingMagic && sC is not (0x6B6E6954 or 0x676E6F53))
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid TINK header.", virtualName);

            string? rawKey = null;
            context.Keys?.TryGetValue("cyberworks", "tink_key", out rawKey);
            byte[]? key = TryGetHexKey(rawKey);
            if (key is null || key.Length < 2)
                return Result<DecodedAudio>.Fail(DiagnosticCode.KeyRequired, "Cyberworks TINK audio requires 'tink_key' hex key material.", virtualName);

            long payloadOffset = hasLeadingMagic ? 0x10 : 0x04;
            int outLen = Size(source.Length - payloadOffset + 4, context.Limits.MaxMemoryCacheBytes);
            byte[] data = new byte[outLen];
            data[0] = (byte)'O'; data[1] = (byte)'g'; data[2] = (byte)'g'; data[3] = (byte)'S';
            if (hasLeadingMagic)
            {
                await source.ReadExactlyAtAsync(0x10, data.AsMemory(4), context.CancellationToken).ConfigureAwait(false);
            }
            else
            {
                await source.ReadExactlyAtAsync(0x04, data.AsMemory(4, 0x0C), context.CancellationToken).ConfigureAwait(false);
                if (data.Length > 0x10)
                    await source.ReadExactlyAtAsync(0x10, data.AsMemory(0x10), context.CancellationToken).ConfigureAwait(false);
            }

            int cryptEnd = Math.Min(0xE1F, data.Length);
            int k = 0;
            for (int i = 4; i < cryptEnd; i++)
            {
                data[i] ^= key[k++];
                if (k >= key.Length) k = 1;
            }
            return Result<DecodedAudio>.Ok(new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }

    private static byte[]? TryGetHexKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string cleaned = raw.Replace(" ", "").Replace("-", "").Replace(":", "");
        if (cleaned.Length < 4 || (cleaned.Length & 1) != 0) return null;
        try { return Convert.FromHexString(cleaned); }
        catch (FormatException) { return null; }
    }
}
