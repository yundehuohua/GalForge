// Format references (MIT): GARbro-Mod ArcFormats/Ucom/ArcDATA.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class UcomDataArchive()
    : ClassicFormat("archive.ucom.data", "For/Ucom DATA Archive", "Ucom", ""), IArchiveFormat
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 4 || l.MaxProbeBytes < 4) return false;
        string baseName = Wave7Batch1Helper.BaseFileName(name);
        if (baseName.Equals("data02", StringComparison.OrdinalIgnoreCase))
            return Magic(s, "PF"u8);
        if (baseName.Equals("data01", StringComparison.OrdinalIgnoreCase))
        {
            if (s.Length < 0x1C || !Magic(s, "IF"u8)) return false;
            int count = s.ReadInt16LE(2);
            if (count <= 0 || count > l.MaxEntryCount || 4L + count * 0x18L > s.Length) return false;
            if (l.MaxProbeBytes < 0x1C) return false;
            string first = NameLenient(s.ReadBytesAt(4, 0x10));
            return Wave6Batch4Helper.TryNormalizeRelativePath(first, out _);
        }
        return false;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Ucom DATA archive.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    "Ucom DATA archive requires companion 'data01' and 'data02' files.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            bool openedIndex = baseName.Equals("data01", StringComparison.OrdinalIgnoreCase);
            string compName = openedIndex ? "data02" : "data01";
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    $"Missing companion file '{compName}' for '{baseName}'.");

            IBinarySource idxSrc = openedIndex ? source : companion;
            IBinarySource dataSrc = openedIndex ? companion : source;

            Require(idxSrc.Length >= 4 && Magic(idxSrc, "IF"u8), "Invalid Ucom data01 index header.");
            Require(dataSrc.Length >= 2 && Magic(dataSrc, "PF"u8), "Invalid Ucom data02 archive header.");
            int count = idxSrc.ReadInt16LE(2);
            Require(count > 0 && count <= context.Limits.MaxEntryCount, "Invalid Ucom entry count.");
            long tableBytes = Size((long)count * 0x18L, context.Limits.MaxIndexBytes);
            Bounds(4, tableBytes, idxSrc.Length);
            byte[] table = Bytes(idxSrc, 4, tableBytes, context.Limits.MaxIndexBytes, context.CancellationToken);

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = i * 0x18;
                string rawName = NameLenient(table.AsSpan(p, 0x10));
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                    "Invalid Ucom entry name.");
                long off = U32(table, p + 0x10);
                long size = U32(table, p + 0x14);
                Bounds(off, size, dataSrc.Length);
                long capOff = off, capSize = size;
                entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, capOff, capSize, capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(dataSrc, capOff, capSize, max, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++)
                    {
                        if ((j % 5) != 0) data[j] ^= 0x45;
                    }
                    return data;
                }));
            }

            IBinarySource? ownedCompanion = openedIndex ? companion : null;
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
}
