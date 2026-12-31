// Format references (MIT): GARbro-Mod ArcFormats/Tactics/ArcYU.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TacticsYuArchive()
    : ClassicFormat("archive.tactics.yu", "Tactics YU Archive", "Tactics", ".dll"), IArchiveFormat
{
    private const byte DefaultKey = 0x55;
    private const int RecordSize = 0x46; // 0x41 name + 4 offset + 1 type
    private static readonly string[] KnownTypes = [".bmp", ".jpg"];

    private sealed record YuRecord(string Name, long Offset, byte Type);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, RecordSize)) return false;
        return TryParseIndex(s, l, default, out _);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? dataSource = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Tactics YU index.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    "Tactics YU index requires its companion archive file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string dataName = Path.GetFileNameWithoutExtension(baseName);
            dataSource = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, dataName, context)
                .ConfigureAwait(false);
            if (dataSource is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    $"Missing companion data file '{dataName}' for '{baseName}'.");

            Require(TryParseIndex(source, context.Limits, context.CancellationToken, out var records),
                "Invalid Tactics YU directory.");
            var entries = new List<Wave6Batch4Helper.SessionEntry>(records.Count);
            var capData = dataSource;
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                long nextOff = i + 1 == records.Count ? dataSource.Length : records[i + 1].Offset;
                Require(r.Offset >= 0 && r.Offset <= nextOff && nextOff <= dataSource.Length,
                    "Tactics YU entry outside companion bounds.");
                long size = nextOff - r.Offset;
                if (r.Type == 3)
                {
                    long capOff = r.Offset, capSize = size;
                    entries.Add(new Wave6Batch4Helper.SessionEntry(r.Name, capOff, capSize, capSize, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] buf = Bytes(capData, capOff, capSize, max, ctx.CancellationToken);
                        for (int j = 0; j < buf.Length; j++) buf[j] ^= DefaultKey;
                        return buf;
                    }));
                }
                else
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(r.Name, r.Offset, size, size));
                }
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

    private static bool TryParseIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<YuRecord> records)
    {
        records = [];
        if (s.Length < RecordSize || s.Length % RecordSize != 0 || s.Length > l.MaxIndexBytes)
            return false;
        int count = (int)(s.Length / RecordSize);
        if (count <= 0 || count > l.MaxEntryCount) return false;

        byte[] raw = s.ReadBytesAt(0, (int)s.Length);
        var list = new List<YuRecord>(count);
        long prevOff = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            int n = 0;
            byte[] nameBuf = new byte[0x41];
            for (; n < 0x41; n++)
            {
                byte b = raw[p + n];
                if (b == 0) break;
                nameBuf[n] = (byte)(b ^ DefaultKey);
            }
            if (n == 0) return false;
            string name;
            try { name = Sjis.GetString(nameBuf, 0, n); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave7Batch1Helper.IsStrictFileName(name)) return false;

            long off = U32(raw, p + 0x41);
            byte type = raw[p + 0x45];
            if (off < prevOff || type > 10) return false;
            prevOff = off;

            if (type < KnownTypes.Length)
                name = Path.ChangeExtension(name, KnownTypes[type]);
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(name, out string safeName)) return false;
            list.Add(new YuRecord(safeName, off, type));
        }
        records = list;
        return true;
    }
}
