// Format references (MIT): GARbro-Mod ArcFormats/Abogado/ArcDSK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AbogadoDskArchive()
    : ClassicFormat("archive.abogado.dsk", "AbogadoPowers DSK/PFT", "Abogado", ".pft", ".dsk"), IArchiveFormat
{
    private static readonly Dictionary<string, string> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BACK"] = ".kg", ["BUST"] = ".kg", ["EVENT"] = ".kg", ["SYSTEM"] = ".kg",
        ["VISUAL"] = ".kg", ["SETTEI"] = ".kg", ["THUMB"] = ".kg", ["SCENE"] = ".scf",
        ["SOUND"] = ".adp", ["PCM1"] = ".adp", ["PCM2"] = ".adp", ["PCM"] = ".adp",
        ["ADPCM"] = ".adp", ["GRAPHIC"] = ".kg", ["GRPFILE"] = ".kg",
        ["EFCFILE"] = ".adp", ["PCMFILE"] = ".adp", ["SCENARIO"] = ".scf",
    };

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        string ext = Path.GetExtension(name);
        if (ext.Equals(".pft", StringComparison.OrdinalIgnoreCase))
            return TryValidatePft(s, l);
        return LongTailProbe.Possible(s, l, 16);
    }

    private static bool TryValidatePft(IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || s.Length > l.MaxIndexBytes || l.MaxProbeBytes < 8) return false;
        int headerSize = s.ReadUInt16LE(0);
        int clusterSize = s.ReadUInt16LE(2);
        int count = s.ReadInt32LE(4);
        if (headerSize < 8 || clusterSize == 0 || count <= 0 || count > l.MaxEntryCount) return false;
        if (headerSize + (long)count * 16L > s.Length) return false;
        if (l.MaxProbeBytes < headerSize + 16) return false;
        byte[] first = s.ReadBytesAt(headerSize, 16);
        string firstName = Wave7Batch4Helper.ReadCString(first.AsSpan(0, 8));
        return firstName.Length == 0 || Wave7Batch1Helper.IsStrictFileName(firstName);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Abogado DSK/PFT header.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Abogado DSK requires companion .pft/.dsk file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            bool openedPft = Path.GetExtension(baseName).Equals(".pft", StringComparison.OrdinalIgnoreCase);
            string compName = Path.ChangeExtension(baseName, openedPft ? ".dsk" : ".pft");
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion file '{compName}'.");

            IBinarySource pftSrc = openedPft ? source : companion;
            IBinarySource dskSrc = openedPft ? companion : source;

            int pftLen = Size(pftSrc.Length, context.Limits.MaxIndexBytes);
            byte[] pft = Bytes(pftSrc, 0, pftLen, context.Limits.MaxIndexBytes, context.CancellationToken);
            Require(pft.Length >= 8, "Truncated PFT index.");
            int headerSize = U16(pft, 0);
            int clusterSize = U16(pft, 2);
            int count = Size(I32(pft, 4), context.Limits.MaxEntryCount);
            Require(headerSize >= 8 && clusterSize > 0 && count > 0, "Invalid PFT header.");
            Require(headerSize + (long)count * 16L <= pft.Length, "Truncated PFT entries.");

            string stem = Path.GetFileNameWithoutExtension(baseName);
            ExtensionMap.TryGetValue(stem, out string? defaultExt);
            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = headerSize + i * 16;
                string rawName = Wave7Batch4Helper.ReadCString(pft.AsSpan(p, 8));
                if (rawName.Length == 0) continue;
                Require(Wave7Batch1Helper.IsStrictFileName(rawName), "Invalid PFT entry name.");
                string entryName = string.IsNullOrEmpty(defaultExt) ? rawName : Path.ChangeExtension(rawName, defaultExt);
                long offset = checked((long)clusterSize * U32(pft, p + 8));
                long size = U32(pft, p + 12);
                Bounds(offset, size, dskSrc.Length);
                entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
            }
            Require(entries.Count > 0, "Empty PFT archive.");

            IBinarySource? ownedData = openedPft ? companion : null;
            if (ownedData is null)
            {
                await companion.DisposeAsync().ConfigureAwait(false);
            }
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
