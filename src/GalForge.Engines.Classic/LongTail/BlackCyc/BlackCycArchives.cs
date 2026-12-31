// Format references (MIT): GARbro-Mod ArcFormats/BlackCyc/ArcGPK.cs & ArcVPK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class BlackCycGpkArchive()
    : ClassicFormat("archive.blackcyc.gpk", "Black Cyc GPK/GTB", "BlackCyc", ".gtb", ".gpk"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 16) return false;
        string ext = Path.GetExtension(name);
        if (ext.Equals(".gtb", StringComparison.OrdinalIgnoreCase))
            return TryValidateGtbPrefix(s, l);
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40) return false;
        if (s.Length >= 32 && Magic(s, "STKFile0PACKFILE"u8, s.Length - 16)) return false;
        return BlackCycHeader.TryRead(s, out _, out _, out _);
    }

    private static bool TryValidateGtbPrefix(IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || s.Length > l.MaxIndexBytes || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long nameBase = 4L + (long)count * 8L;
        if (nameBase >= s.Length) return false;
        long firstNameOff = nameBase + s.ReadInt32LE(4);
        if (firstNameOff < nameBase || firstNameOff >= s.Length) return false;
        int maxLen = (int)Math.Min(260, s.Length - firstNameOff);
        string firstName = Wave7Batch4Helper.ReadCString(s.ReadBytesAt(firstNameOff, maxLen));
        if (!Wave7Batch1Helper.IsStrictFileName(firstName)) return false;
        long prev = s.ReadUInt32LE(4L + (long)count * 4L);
        int check = Math.Min(count, 4);
        for (int i = 1; i < check; i++)
        {
            long offPos = 4L + (long)(count + i) * 4L;
            if (offPos + 4 > l.MaxProbeBytes) break;
            long next = s.ReadUInt32LE(offPos);
            if (next < prev) return false;
            prev = next;
        }
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Black Cyc GPK/GTB header.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Black Cyc GPK requires companion .gtb/.gpk file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            bool openedGtb = Path.GetExtension(baseName).Equals(".gtb", StringComparison.OrdinalIgnoreCase);
            string compName = Path.ChangeExtension(baseName, openedGtb ? ".gpk" : ".gtb");
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion file '{compName}'.");

            IBinarySource gtbSrc = openedGtb ? source : companion;
            IBinarySource gpkSrc = openedGtb ? companion : source;

            int gtbLen = Size(gtbSrc.Length, context.Limits.MaxIndexBytes);
            byte[] gtb = Bytes(gtbSrc, 0, gtbLen, context.Limits.MaxIndexBytes, context.CancellationToken);
            Require(gtb.Length >= 16, "Truncated GTB index.");
            int count = Size(I32(gtb, 0), context.Limits.MaxEntryCount);
            Require(count > 0, "Empty GTB index.");
            long nameBaseLong = checked(4L + (long)count * 8L);
            Require(nameBaseLong < gtb.Length, "Invalid GTB index length.");
            int nameBase = (int)nameBaseLong;
            int offsetsPos = 4 + count * 4;

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            uint nextOffset = U32(gtb, offsetsPos);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                offsetsPos += 4;
                long nameOffLong = (long)nameBase + I32(gtb, 4 + i * 4);
                Require(nameOffLong >= nameBase && nameOffLong < gtb.Length, "Invalid GTB name offset.");
                int nameOff = (int)nameOffLong;
                string rawName = Wave7Batch4Helper.ReadCString(gtb.AsSpan(nameOff));
                Require(Wave7Batch1Helper.IsStrictFileName(rawName), "Invalid GTB entry name.");
                string entryName = rawName + ".dwq";

                long offset = nextOffset;
                long endOffset = i + 1 == count ? gpkSrc.Length : U32(gtb, offsetsPos);
                Require(endOffset >= offset && endOffset <= gpkSrc.Length, "Invalid GPK entry range.");
                long size = endOffset - offset;
                entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
                nextOffset = (uint)endOffset;
            }

            IBinarySource? ownedData = openedGtb ? companion : null;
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

internal sealed class BlackCycVpkArchive()
    : ClassicFormat("archive.blackcyc.vpk", "Black Cyc VPK/VTB", "BlackCyc", ".vtb", ".vpk"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 12) return false;
        string ext = Path.GetExtension(name);
        if (ext.Equals(".vtb", StringComparison.OrdinalIgnoreCase))
            return TryValidateVtbPrefix(s, l);
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40) return false;
        if (Magic(s, "VPK0"u8) || Magic(s, "VPK1"u8)) return false;
        return BlackCycHeader.TryRead(s, out _, out _, out _);
    }

    private static bool TryValidateVtbPrefix(IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || s.Length % 12 != 0 || s.Length > l.MaxIndexBytes) return false;
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        int count = (int)(s.Length / 12) - 1;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] first = s.ReadBytesAt(0, 12);
        string firstName = Wave7Batch4Helper.ReadCString(first.AsSpan(0, 8));
        if (!Wave7Batch1Helper.IsStrictFileName(firstName)) return false;
        uint prev = U32(first, 8);
        int check = Math.Min(count + 1, 4);
        for (int i = 1; i < check; i++)
        {
            long pos = i * 12L;
            if (pos + 12 > l.MaxProbeBytes) break;
            uint next = s.ReadUInt32LE(pos + 8);
            if (next < prev) return false;
            prev = next;
        }
        return true;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? companion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Black Cyc VPK/VTB header.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Black Cyc VPK requires companion .vtb/.vpk file.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            bool openedVtb = Path.GetExtension(baseName).Equals(".vtb", StringComparison.OrdinalIgnoreCase);
            string compName = Path.ChangeExtension(baseName, openedVtb ? ".vpk" : ".vtb");
            companion = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, compName, context)
                .ConfigureAwait(false);
            if (companion is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion file '{compName}'.");

            IBinarySource vtbSrc = openedVtb ? source : companion;
            IBinarySource vpkSrc = openedVtb ? companion : source;

            int vtbLen = Size(vtbSrc.Length, context.Limits.MaxIndexBytes);
            Require(vtbLen >= 24 && vtbLen % 12 == 0, "Invalid VTB index length.");
            int count = Size(vtbLen / 12 - 1, context.Limits.MaxEntryCount);
            Require(count > 0, "Empty VTB index.");
            byte[] vtb = Bytes(vtbSrc, 0, vtbLen, context.Limits.MaxIndexBytes, context.CancellationToken);

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            uint nextOffset = U32(vtb, 8);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = i * 12;
                string rawName = Wave7Batch4Helper.ReadCString(vtb.AsSpan(p, 8));
                Require(Wave7Batch1Helper.IsStrictFileName(rawName), "Invalid VTB entry name.");
                string entryName = rawName + ".vaw";
                long offset = nextOffset;
                nextOffset = U32(vtb, p + 12 + 8);
                Require(nextOffset >= offset && nextOffset <= vpkSrc.Length, "Invalid VPK entry range.");
                long size = nextOffset - offset;
                entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
            }

            IBinarySource? ownedData = openedVtb ? companion : null;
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
