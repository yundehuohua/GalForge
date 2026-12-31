// Format reference (MIT): GARbro-Mod ArcFormats/BlueGale/ArcSNN.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BlueGaleSnnArchive()
    : ClassicFormat("archive.bluegale.snn", "BlueGale SNN/INX", "BlueGale", ".snn"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        Extension(name) && s.Length > 0 && l.MaxProbeBytes > 0 &&
        !Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l);

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid BlueGale SNN archive.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "BlueGale SNN requires companion .inx index file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string inxName = Path.ChangeExtension(baseName, ".Inx");
            using IBinarySource? inx =
                await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, inxName, context)
                    .ConfigureAwait(false);
            if (inx is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion index file '{inxName}'.");

            Require(inx.Length >= 4 + 0x48, "Companion INX index is truncated.");
            int count = Size(inx.ReadInt32LE(0), context.Limits.MaxEntryCount);
            Require(count > 0, "Empty BlueGale INX index.");
            long indexBytes = checked((long)count * 0x48L);
            Size(indexBytes, context.Limits.MaxIndexBytes);
            Bounds(4, indexBytes, inx.Length);

            byte[] table = Bytes(inx, 4, indexBytes, context.Limits.MaxIndexBytes, context.CancellationToken);
            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = i * 0x48;
                string rawName = Name(table.AsSpan(p, 0x40));
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path), "Invalid INX entry name.");
                long offset = U32(table, p + 0x40);
                long size = U32(table, p + 0x44);
                Bounds(offset, size, source.Length);
                entries.Add(new Wave6Batch4Helper.SessionEntry(path, offset, size, size));
            }

            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}
