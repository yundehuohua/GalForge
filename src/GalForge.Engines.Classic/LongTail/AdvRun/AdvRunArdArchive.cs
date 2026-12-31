// Format references (MIT): GARbro-Mod ArcFormats/AdvRun/ArcARD.cs (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed partial class AdvRunArdArchive()
    : ClassicFormat("archive.advrun.ard", "ADVRUN ARD", "AdvRun", ".ard"), IArchiveFormat
{
    [GeneratedRegex("^@gcode\\(\"(.*).\"\\)", RegexOptions.Multiline)]
    private static partial Regex GcodeRegex();

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x12D || l.MaxProbeBytes < 12 || !Magic(s, "ARD0"u8, 4)) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x2DL;
        if (indexBytes > l.MaxIndexBytes || 0x100L + indexBytes > s.Length) return false;
        if (l.MaxProbeBytes < 0x12D) return true;

        byte[] first = s.ReadBytesAt(0x100, 0x2D);
        uint off = U32(first, 0);
        uint size = Math.Min(U32(first, 4), U32(first, 8));
        string entryName = NameLenient(first.AsSpan(0x0C, 0x21));
        return !string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl) &&
               (long)off + size <= s.Length;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid ADVRUN ARD header.");

            byte[] keyBytes = await ResolveKeyBytesAsync(context).ConfigureAwait(false);
            int count = Size(source.ReadInt32LE(8), context.Limits.MaxEntryCount);
            long indexBytes = Size((long)count * 0x2DL, context.Limits.MaxIndexBytes);
            Bounds(0x100, indexBytes, source.Length);
            byte[] index = Bytes(source, 0x100, indexBytes, context.Limits.MaxIndexBytes, context.CancellationToken);

            var entries = new List<Wave6Batch4Helper.SessionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                int p = i * 0x2D;
                uint offset = U32(index, p);
                uint size = Math.Min(U32(index, p + 4), U32(index, p + 8));
                string entryName = Name(index.AsSpan(p + 0x0C, 0x21));
                Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid ADVRUN ARD entry name.");
                Bounds(offset, size, source.Length);

                if (entryName.EndsWith(".snf", StringComparison.OrdinalIgnoreCase))
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] data = Bytes(source, offset, size, max, ctx.CancellationToken);
                        Require(data.Length > 4, "Truncated ADVRUN SNF entry.");
                        XorInPlace(data, keyBytes);
                        return Wave7Batch4Helper.UnpackZlibBounded(data.AsSpan(4), max, ctx.CancellationToken);
                    }));
                }
                else
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, offset, size, size));
                }
            }
            return Result<IArchiveSession>.Ok(new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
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

    private async ValueTask<byte[]> ResolveKeyBytesAsync(OperationContext c)
    {
        string? explicitKey = Key(c, "ard_key");
        if (explicitKey is not null)
        {
            if (string.IsNullOrEmpty(explicitKey))
                throw Protected(false, "ard_key");
            return Sjis.GetBytes(explicitKey);
        }
        if (c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion,
                "ADVRUN ARD archive requires companion Game.Inf.");

        using IBinarySource? inf = await Wave7Batch1Helper
            .TryOpenCompanionCaseAsync(c.CompanionResolver, "Game.Inf", c)
            .ConfigureAwait(false);
        if (inf is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion,
                "Missing companion Game.Inf for ADVRUN ARD archive.");

        byte[] data = Bytes(inf, 0, inf.Length, c.Limits.MaxMetadataBytes, c.CancellationToken);
        Require(data.Length > 4, "Truncated Game.Inf.");
        XorInPlace(data, "1#jk@oih%6"u8);
        byte[] unpacked = Wave7Batch4Helper.UnpackZlibBounded(data.AsSpan(4), c.Limits.MaxMetadataBytes, c.CancellationToken);
        string conf = NameLenient(unpacked);
        var match = GcodeRegex().Match(conf);
        Require(match.Success && match.Groups[1].Value.Length > 0, "Could not locate @gcode key in Game.Inf.");
        return Sjis.GetBytes(match.Groups[1].Value);
    }

    private static void XorInPlace(byte[] buffer, ReadOnlySpan<byte> key)
    {
        for (int i = 0; i < buffer.Length; i++)
            buffer[i] ^= key[i % key.Length];
    }
}
