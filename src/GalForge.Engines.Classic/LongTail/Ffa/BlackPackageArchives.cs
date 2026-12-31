// Format references (MIT): GARbro-Mod ArcFormats/Ffa/ArcBlackPackage.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class FfaBlackPackageArchive()
    : ClassicFormat("archive.ffa.blackpackage", "FFA BlackPackage DAT+LST", "Ffa", ".lst", ".dat"), IArchiveFormat
{
    private const int EntrySize = 0x16;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        // Only match .lst during probing so random .dat files are never hijacked.
        if (!Path.GetExtension(name).Equals(".lst", StringComparison.OrdinalIgnoreCase))
            return false;
        return TryParseLst(s, long.MaxValue, l, default, out _);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string ext = Path.GetExtension(baseName).ToLowerInvariant();
            Require(ext is ".lst" or ".dat", "Invalid FFA BlackPackage extension.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    "FFA BlackPackage archive requires companion .lst and .dat files.");

            bool openedLst = ext == ".lst";
            string compName = Path.ChangeExtension(baseName, openedLst ? ".dat" : ".lst");
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    $"Missing companion file '{compName}' for '{baseName}'.");

            IBinarySource lstSrc = openedLst ? source : companion;
            IBinarySource datSrc = openedLst ? companion : source;
            Require(TryParseLst(lstSrc, datSrc.Length, context.Limits, context.CancellationToken, out var records),
                "Invalid FFA BlackPackage LST directory.");

            var entries = BuildEntries(datSrc, records);
            IBinarySource? ownedCompanion = openedLst ? companion : null;
            if (ownedCompanion is null)
            {
                await companion.DisposeAsync().ConfigureAwait(false);
            }
            companion = null;
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, ownedCompanion));
        }
        catch (OperationCanceledException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            if (companion is not null) await companion.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    internal sealed record FfaRecord(string Name, long Offset, long Size);

    private static bool TryParseLst(
        IBinarySource lst, long dataLen, ResourceLimits l, CancellationToken ct, out List<FfaRecord> records)
    {
        records = [];
        if (lst.Length < EntrySize || lst.Length % EntrySize != 0 || lst.Length > l.MaxIndexBytes)
            return false;
        int count = (int)(lst.Length / EntrySize);
        if (count <= 0 || count > 0xFFFF || count > l.MaxEntryCount)
            return false;

        byte[] raw = lst.ReadBytesAt(0, (int)lst.Length);
        var list = new List<FfaRecord>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * EntrySize;
            string name = NameLenient(raw.AsSpan(p, 14));
            if (!Wave7Batch1Helper.IsStrictFileName(name)) return false;
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(name, out string safeName)) return false;
            uint off = U32(raw, p + 14);
            uint size = U32(raw, p + 18);
            long end = (long)off + size;
            if (end > uint.MaxValue || end > dataLen) return false;
            list.Add(new FfaRecord(safeName, off, size));
        }
        records = list;
        return true;
    }

    internal static List<Wave6Batch4Helper.SessionEntry> BuildEntries(IBinarySource dataSource, List<FfaRecord> records)
    {
        var entries = new List<Wave6Batch4Helper.SessionEntry>(records.Count);
        foreach (var r in records)
        {
            var cap = r;
            bool isScript = cap.Name.EndsWith(".so4", StringComparison.OrdinalIgnoreCase)
                            || cap.Name.EndsWith(".so5", StringComparison.OrdinalIgnoreCase);
            if (isScript && cap.Size > 8)
            {
                int packed = dataSource.ReadInt32LE(cap.Offset);
                int unpacked = dataSource.ReadInt32LE(cap.Offset + 4);
                if (packed > 0 && unpacked > 0 && packed + 8L == cap.Size)
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(cap.Name, cap.Offset, cap.Size, unpacked, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] src = Bytes(dataSource, cap.Offset + 8, packed, max, ctx.CancellationToken);
                        return Wave2.Lzss(src, Size(unpacked, max), 0, 0xFEE, ctx.CancellationToken);
                    }));
                    continue;
                }
            }
            entries.Add(new Wave6Batch4Helper.SessionEntry(cap.Name, cap.Offset, cap.Size, cap.Size));
        }
        return entries;
    }

    internal static List<Wave6Batch4Helper.SessionEntry> BuildEntries(IBinarySource dataSource, List<(string Name, long Offset, long Size)> records)
    {
        var list = new List<FfaRecord>(records.Count);
        foreach (var (name, offset, size) in records) list.Add(new FfaRecord(name, offset, size));
        return BuildEntries(dataSource, list);
    }
}

internal sealed class FfaJDatArchive()
    : ClassicFormat("archive.ffa.jdat", "FFA System JDAT", "Ffa", ".dat"), IArchiveFormat
{
    private const int EntrySize = 0x34;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 4 + EntrySize)) return false;
        return TryParse(s, l, default, out _);
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(TryParse(source, context.Limits, context.CancellationToken, out var records),
                "Invalid FFA JDAT archive.");
            var entries = FfaBlackPackageArchive.BuildEntries(source, records);
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }

    private static bool TryParse(
        IBinarySource s, ResourceLimits l, CancellationToken ct, out List<(string Name, long Offset, long Size)> records)
    {
        records = [];
        long indexOff = s.ReadUInt32LE(0);
        if (indexOff < 4 || indexOff >= s.Length) return false;
        long indexSize = s.Length - indexOff;
        if (indexSize < EntrySize || indexSize % EntrySize != 0 || indexSize > l.MaxIndexBytes) return false;
        int count = (int)(indexSize / EntrySize);
        if (count <= 0 || count > l.MaxEntryCount) return false;

        byte[] raw = s.ReadBytesAt(indexOff, (int)indexSize);
        var list = new List<(string, long, long)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * EntrySize;
            string name = NameLenient(raw.AsSpan(p, 0x20));
            if (!Wave7Batch1Helper.IsStrictFileName(name)) return false;
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(name, out string safeName)) return false;
            long off = 4L + U32(raw, p + 0x20);
            long size = U32(raw, p + 0x24);
            if (off < 4 || size < 0 || off + size > indexOff) return false;
            list.Add((safeName, off, size));
        }
        records = list;
        return true;
    }
}
