// Format reference (MIT): GARbro-Mod ArcFormats/YaneSDK/ArcHibiki.cs (morkt).
// Clean-room implementation without BinaryFormatter.
namespace GalForge.Engines.Classic;

internal sealed class YaneSdkHibikiArchive()
    : ClassicFormat("archive.yanesdk.hibiki", "YaneSDK Hibiki DAT", "YaneSDK", ".dat"), IArchiveFormat
{
    private const int RecordSize = 0x10A;
    private const string KeyParamName = "hibiki_key";

    private static bool TryParseDirectory(
        IBinarySource indexSource, long dataLength, ResourceLimits l, CancellationToken ct,
        out List<(string Path, long Offset, long Size)> entries)
    {
        entries = [];
        if (indexSource.Length < 2 + RecordSize) return false;
        int count = unchecked((short)(indexSource.ReadUInt16LE(0) ^ 0x8080));
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * RecordSize;
        if (indexBytes > l.MaxIndexBytes) return false;
        long dataOffset = 2L + indexBytes;
        if (dataOffset > indexSource.Length) return false;

        byte[] index = indexSource.ReadBytesAt(2, (int)indexBytes);
        for (int i = 0; i < index.Length; i++)
            index[i] ^= 0x80;

        var list = new List<(string, long, long)>(count);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            string rawName;
            try { rawName = Name(index.AsSpan(p, 0x100)); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path))
                return false;
            long size = U32(index, p + 0x102);
            long offset = U32(index, p + 0x106);
            if (offset < dataOffset || offset > dataLength - size)
                return false;
            list.Add((path, offset, size));
        }
        entries = list;
        return entries.Count > 0;
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 2 + RecordSize))
            return false;
        return TryParseDirectory(s, s.Length, l, CancellationToken.None, out _);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Extension(virtualName), "Invalid Hibiki DAT extension.");

            List<(string Path, long Offset, long Size)>? entries = null;
            if (context.CompanionResolver is not null)
            {
                string lstName = Path.ChangeExtension(Wave7Batch1Helper.BaseFileName(virtualName), ".lst");
                using IBinarySource? lst =
                    await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, lstName, context)
                        .ConfigureAwait(false);
                if (lst is not null &&
                    TryParseDirectory(lst, source.Length, context.Limits, context.CancellationToken, out var lstEntries))
                {
                    entries = lstEntries;
                }
            }

            if (entries is null)
            {
                Require(Matches(virtualName, source, context.Limits) &&
                        TryParseDirectory(source, source.Length, context.Limits, context.CancellationToken, out entries),
                    "Invalid YaneSDK Hibiki DAT directory.");
            }
            if (entries is null)
                throw new InvalidDataException("Invalid YaneSDK Hibiki DAT directory.");

            byte[]? contentKey = ParseKey(Key(context, KeyParamName));
            var sessionEntries = new List<Wave6Batch4Helper.SessionEntry>(entries.Count);
            foreach (var (path, offset, size) in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (contentKey is not { Length: > 0 } || size == 0)
                {
                    sessionEntries.Add(new Wave6Batch4Helper.SessionEntry(path, offset, size, size));
                }
                else
                {
                    byte[] keyCopy = contentKey;
                    sessionEntries.Add(new Wave6Batch4Helper.SessionEntry(path, offset, size, size, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] data = Bytes(source, offset, size, max, ctx.CancellationToken);
                        int xorLen = Math.Min(keyCopy.Length, data.Length);
                        for (int i = 0; i < xorLen; i++)
                            data[i] ^= keyCopy[i];
                        return data;
                    }));
                }
            }

            return Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, sessionEntries));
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

    private static byte[]? ParseKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (Wave6Batch4Helper.TryParseHexBytes(text, out byte[] hex))
            return hex;
        try { return Sjis.GetBytes(text); }
        catch (EncoderFallbackException) { return Utf8.GetBytes(text); }
    }
}
