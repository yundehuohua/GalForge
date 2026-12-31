// Format references (MIT): GARbro-Mod ArcFormats/GScripter/ArcDATA.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class GScripterDataArchive()
    : ClassicFormat("archive.gscripter.data", "GScripter DATA/.info", "GScripter", ".info"), IArchiveFormat
{
    private const int EntrySize = 0x28;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < EntrySize || s.Length % EntrySize != 0 || s.Length > l.MaxIndexBytes) return false;
        if (l.MaxProbeBytes < EntrySize) return false;
        long count = s.Length / EntrySize;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int check = (int)Math.Min(count, 4);
        for (int i = 0; i < check; i++)
        {
            long pos = i * EntrySize;
            if (pos + EntrySize > l.MaxProbeBytes) break;
            byte[] rec = s.ReadBytesAt(pos, EntrySize);
            string entryName = Wave7Batch4Helper.ReadCString(rec.AsSpan(0, 0x20));
            if (!Wave7Batch1Helper.IsStrictFileName(entryName)) return false;
        }
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? dataSource = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid GScripter .info index.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "GScripter .info index requires its companion data archive.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string dataName = Path.GetFileNameWithoutExtension(baseName);
            Require(!string.IsNullOrEmpty(dataName), "Invalid GScripter data filename.");
            dataSource = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, dataName, context)
                .ConfigureAwait(false);
            if (dataSource is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing GScripter companion data file '{dataName}'.");

            int indexLen = Size(source.Length, context.Limits.MaxIndexBytes);
            int count = Size(indexLen / EntrySize, context.Limits.MaxEntryCount);
            byte[] table = Bytes(source, 0, indexLen, context.Limits.MaxIndexBytes, context.CancellationToken);

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = i * EntrySize;
                string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x20));
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                    "Invalid GScripter entry name.");
                long offset = U32(table, p + 0x20);
                long size = U32(table, p + 0x24);
                Bounds(offset, size, dataSource.Length);
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, offset, size, size));
            }

            var session = new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, dataSource);
            dataSource = null;
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            if (dataSource is not null) await dataSource.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            if (dataSource is not null) await dataSource.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}
