// Format references (MIT): GARbro-Mod ArcFormats/Eternity/ArcMiris.cs (morkt).
using System.Globalization;
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed partial class EternityMirisArchive()
    : ClassicFormat("archive.eternity.miris", "Studio Miris DAT", "Eternity", ".dat"), IArchiveFormat
{
    [GeneratedRegex(@"\G([^,]+),(\d+),(\d+)#")]
    private static partial Regex IndexEntryRegex();

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name)) return false;
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        if (stem.Length < 2 || !stem.EndsWith("l", StringComparison.OrdinalIgnoreCase))
            return false;
        return TryParseIndex(s, l, CancellationToken.None, out _);
    }

    private static bool TryParseIndex(
        IBinarySource indexSource, ResourceLimits limits, CancellationToken ct, out List<(string Name, long Offset, long Size)> parsed)
    {
        parsed = [];
        if (indexSource.Length < 8 || indexSource.Length > limits.MaxIndexBytes || limits.MaxProbeBytes < 2)
            return false;
        byte cmf = indexSource.ReadUInt8(0);
        byte flg = indexSource.ReadUInt8(1);
        if ((cmf & 0x0F) != 8 || (((cmf << 8) | flg) % 31) != 0)
            return false;
        try
        {
            byte[] packed = Bytes(indexSource, 0, indexSource.Length, limits.MaxIndexBytes, ct);
            byte[] raw = Wave7Batch4Helper.UnpackZlibBounded(packed, limits.MaxIndexBytes, ct);
            string text = Sjis.GetString(raw);
            if (string.IsNullOrEmpty(text)) return false;

            var list = new List<(string, long, long)>();
            var match = IndexEntryRegex().Match(text);
            int consumed = 0;
            while (match.Success)
            {
                ct.ThrowIfCancellationRequested();
                string rawName = match.Groups[1].Value;
                if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath)) return false;
                uint size = uint.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                uint offset = uint.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                list.Add((safePath, offset, size));
                if (list.Count > limits.MaxEntryCount) return false;
                consumed = match.Index + match.Length;
                match = match.NextMatch();
            }
            if (list.Count == 0) return false;
            if (!text.AsSpan(consumed).Trim().IsEmpty) return false;
            parsed = list;
            return true;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Studio Miris archive requires companion *l.dat / *.dat file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string stem = Path.GetFileNameWithoutExtension(baseName);
            bool openedIndex = stem.Length >= 2 && stem.EndsWith("l", StringComparison.OrdinalIgnoreCase) &&
                               TryParseIndex(source, context.Limits, context.CancellationToken, out _);

            IBinarySource indexSrc;
            IBinarySource dataSrc;
            if (openedIndex)
            {
                string dataName = stem[..^1] + Path.GetExtension(baseName);
                companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, dataName, context)
                    .ConfigureAwait(false);
                if (companion is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion data file '{dataName}'.");
                indexSrc = source;
                dataSrc = companion;
            }
            else
            {
                string indexName = stem + "l" + Path.GetExtension(baseName);
                companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, indexName, context)
                    .ConfigureAwait(false);
                if (companion is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion index file '{indexName}'.");
                indexSrc = companion;
                dataSrc = source;
            }

            Require(TryParseIndex(indexSrc, context.Limits, context.CancellationToken, out var parsed),
                "Invalid Studio Miris index.");

            var entries = new List<Wave6Batch4Helper.SessionEntry>(parsed.Count);
            foreach (var (entryName, offset, size) in parsed)
            {
                Bounds(offset, size, dataSrc.Length);
                entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
            }

            IBinarySource? ownedData = openedIndex ? companion : null;
            if (ownedData is null)
                await companion.DisposeAsync().ConfigureAwait(false);
            companion = null;
            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries, ownedData));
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
