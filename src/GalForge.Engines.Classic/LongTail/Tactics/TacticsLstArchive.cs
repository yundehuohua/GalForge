// Format references (MIT): GARbro-Mod ArcFormats/Tactics/ArcLST.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TacticsLstArchive()
    : ClassicFormat("archive.tactics.lst", "Nexton / Tactics LST", "Tactics", ".lst"), IArchiveFormat
{
    private static readonly string[] TypeExt = ["LST", "SNX", "BMP", "PNG", "WAV", "OGG"];

    private sealed record LstEntry(string Name, long Offset, long Size, byte XorKey);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 4 + 0x2C)) return false;
        return TryParseMoon(s, long.MaxValue, l, default, out _)
               || TryParseNexton(s, long.MaxValue, l, default, out _);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? dataSource = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName) && LongTailProbe.Possible(source, context.Limits, 4 + 0x2C),
                "Invalid Tactics/Nexton LST index.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    "Tactics/Nexton LST index requires its companion data archive.");

            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string dataName = Path.GetFileNameWithoutExtension(baseName);
            dataSource = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, dataName, context)
                             .ConfigureAwait(false)
                         ?? await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, dataName + ".dat", context)
                             .ConfigureAwait(false);
            if (dataSource is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    $"Missing companion data file '{dataName}' for '{baseName}'.");

            if (!TryParseMoon(source, dataSource.Length, context.Limits, context.CancellationToken, out var entries) &&
                !TryParseNexton(source, dataSource.Length, context.Limits, context.CancellationToken, out entries))
            {
                throw new InvalidDataException("Invalid Tactics/Nexton LST directory entries.");
            }

            var sessionEntries = new List<Wave6Batch4Helper.SessionEntry>(entries.Count);
            var capData = dataSource;
            foreach (var e in entries)
            {
                var cap = e;
                if (cap.XorKey == 0)
                {
                    sessionEntries.Add(new Wave6Batch4Helper.SessionEntry(cap.Name, cap.Offset, cap.Size, cap.Size));
                }
                else
                {
                    sessionEntries.Add(new Wave6Batch4Helper.SessionEntry(cap.Name, cap.Offset, cap.Size, cap.Size, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] buf = Bytes(capData, cap.Offset, cap.Size, max, ctx.CancellationToken);
                        for (int i = 0; i < buf.Length; i++) buf[i] ^= cap.XorKey;
                        return buf;
                    }));
                }
            }
            var session = new Wave6Batch4Helper.Batch4Session(this, virtualName, source, sessionEntries, dataSource);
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

    private static bool TryParseMoon(
        IBinarySource lst, long dataLen, ResourceLimits l, CancellationToken ct, out List<LstEntry> entries)
    {
        entries = [];
        int count = unchecked((int)(lst.ReadUInt32LE(0) ^ 0xCCCCCCCCu));
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableBytes = (long)count * 0x2CL;
        if (tableBytes > l.MaxIndexBytes || 4L + tableBytes > lst.Length) return false;
        byte[] table = lst.ReadBytesAt(4, (int)tableBytes);
        var list = new List<LstEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 0x2C;
            long off = U32(table, p) ^ 0xCCCCCCCCu;
            long size = U32(table, p + 4) ^ 0xCCCCCCCCu;
            if (off < 0 || size < 0 || off + size > dataLen) return false;
            if (!TryDecodeName(table.AsSpan(p + 8, 0x24), 0xCC, out string name)) return false;
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(name, out string safeName)) return false;
            list.Add(new LstEntry(safeName, off, size, 0));
        }
        entries = list;
        return true;
    }

    private static bool TryParseNexton(
        IBinarySource lst, long dataLen, ResourceLimits l, CancellationToken ct, out List<LstEntry> entries)
    {
        entries = [];
        byte keyByte = lst.ReadUInt8(3);
        if (keyByte == 0) return false;
        uint key = (uint)(keyByte | (keyByte << 8) | (keyByte << 16) | (keyByte << 24));
        int count = unchecked((int)(lst.ReadUInt32LE(0) ^ key));
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableBytes = (long)count * 0x4CL;
        if (tableBytes > l.MaxIndexBytes || 4L + tableBytes > lst.Length) return false;
        byte[] table = lst.ReadBytesAt(4, (int)tableBytes);
        var list = new List<LstEntry>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 0x4C;
            long off = U32(table, p) ^ key;
            long size = U32(table, p + 4) ^ key;
            if (off < 0 || size < 0 || off + size > dataLen) return false;
            if (!TryDecodeName(table.AsSpan(p + 8, 0x40), keyByte, out string name)) return false;
            int type = I32(table, p + 0x48);
            if (type is < 0 or > 15) return false;
            byte xorKey = 0;
            if (type < TypeExt.Length)
            {
                name = Path.ChangeExtension(name, "." + TypeExt[type]);
                if (type == 1) xorKey = unchecked((byte)(keyByte + 1));
            }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(name, out string safeName)) return false;
            list.Add(new LstEntry(safeName, off, size, xorKey));
        }
        entries = list;
        return true;
    }

    // Upstream quirk: stops at raw 0x00 and skips XOR when byte == key.
    private static bool TryDecodeName(ReadOnlySpan<byte> raw, byte key, out string name)
    {
        name = string.Empty;
        byte[] buf = new byte[raw.Length];
        int n = 0;
        for (; n < raw.Length; n++)
        {
            byte b = raw[n];
            if (b == 0) break;
            if (b != key) b ^= key;
            buf[n] = b;
        }
        if (n == 0) return false;
        try
        {
            name = Sjis.GetString(buf, 0, n);
            return Wave7Batch1Helper.IsStrictFileName(name);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
