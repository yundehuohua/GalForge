// Format references (MIT): GARbro-Mod ArcFormats/elf/ArcHED.cs (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed partial class ElfHedArchive()
    : ClassicFormat("archive.elf.hed", "elf AV King HED", "elf", ".hed", ".pak"), IArchiveFormat
{
    [GeneratedRegex(@"^//([A-Z]+) FILES = (\d+)\s*$")]
    private static partial Regex FilesTypeRegex();

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("hed\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 8 || !Magic(s, "hed\0"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long bytes8 = (long)count * 8L;
        long bytes24 = (long)count * 0x18L;
        return (bytes8 <= l.MaxIndexBytes && s.Length == 8L + bytes8) ||
               (bytes24 <= l.MaxIndexBytes && s.Length == 8L + bytes24);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? dataSource = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid elf HED header.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    "elf HED archive requires a companion .bin/.dat data file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string stem = Path.GetFileNameWithoutExtension(baseName);
            dataSource = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                             context.CompanionResolver, Path.ChangeExtension(baseName, ".bin"), context).ConfigureAwait(false)
                         ?? await Wave7Batch1Helper.TryOpenCompanionCaseAsync(
                             context.CompanionResolver, Path.ChangeExtension(baseName, ".dat"), context).ConfigureAwait(false);
            if (dataSource is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    $"Missing companion .bin/.dat file for '{baseName}'.");

            int count = Size(source.ReadInt32LE(4), context.Limits.MaxEntryCount);
            int stride = source.Length == 8L + (long)count * 8L ? 8 : 0x18;
            long indexBytes = Size((long)count * stride, context.Limits.MaxIndexBytes);
            Require(source.Length == 8L + indexBytes, "Invalid elf HED index length.");
            byte[] table = Bytes(source, 8, indexBytes, context.Limits.MaxIndexBytes, context.CancellationToken);

            List<string>? mapNames = await TryReadMapAsync(context.CompanionResolver, stem, count, context).ConfigureAwait(false);
            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            byte[] head = new byte[16];
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = i * stride;
                long offset = U32(table, p);
                long size = U32(table, p + 4);
                Bounds(offset, size, dataSource.Length);

                string entryName;
                if (mapNames is not null && Wave6Batch4Helper.TryNormalizeRelativePath(mapNames[i], out string mapped))
                {
                    entryName = mapped;
                }
                else
                {
                    int probeLen = (int)Math.Min(head.Length, size);
                    string ext = ".bin";
                    if (probeLen > 0)
                    {
                        dataSource.ReadExactlyAt(offset, head.AsSpan(0, probeLen));
                        ext = Wave2.DetectExt(head.AsSpan(0, probeLen));
                    }
                    entryName = $"{stem}#{i:D4}{ext}";
                }
                entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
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

    private static async ValueTask<List<string>?> TryReadMapAsync(
        ICompanionResolver resolver, string stem, int expectedCount, OperationContext context)
    {
        if (!stem.Equals("cg", StringComparison.OrdinalIgnoreCase) &&
            !stem.Equals("voice", StringComparison.OrdinalIgnoreCase))
            return null;

        using var mapSource = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(resolver, "avking.map", context)
            .ConfigureAwait(false);
        if (mapSource is null || mapSource.Length <= 0 || mapSource.Length > context.Limits.MaxMetadataBytes)
            return null;

        try
        {
            byte[] mapBytes = Bytes(mapSource, 0, mapSource.Length, context.Limits.MaxMetadataBytes, context.CancellationToken);
            using var reader = new StreamReader(new MemoryStream(mapBytes, false), Encoding.ASCII);
            var cg = new List<string>();
            var voice = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var m = FilesTypeRegex().Match(line);
                if (!m.Success) return null;
                string type = m.Groups[1].Value;
                List<string>? target = type is "BG" or "CHR" ? cg : type == "VOICE" ? voice : null;
                int count = ushort.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                for (int i = 0; i < count; i++)
                {
                    line = reader.ReadLine();
                    if (line is null) break;
                    target?.Add(line.TrimEnd('\0'));
                }
            }
            var chosen = stem.Equals("cg", StringComparison.OrdinalIgnoreCase) ? cg : voice;
            return chosen.Count == expectedCount ? chosen : null;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return null;
        }
    }
}
