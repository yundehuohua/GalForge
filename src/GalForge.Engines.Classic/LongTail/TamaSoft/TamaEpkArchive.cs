// Format references (MIT): GARbro-Mod ArcFormats/TamaSoft/ArcEPK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TamaSoftEpkArchive()
    : ClassicFormat("archive.tamasoft.epk", "TamaSoft EPK Archive", "TamaSoft", ".epk"), IArchiveFormat
{
    private sealed record EpkEntry(string Name, long Offset, long Size);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("EPK "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x48 || l.MaxProbeBytes < 0x48 || !Magic(s, "EPK "u8)) return false;
        uint indexEnd = s.ReadUInt32LE(4);
        if (indexEnd < 0x48 || indexEnd > s.Length) return false;
        long indexSize = indexEnd - 0x20L;
        if (indexSize > l.MaxIndexBytes) return false;
        int count = s.ReadInt32LE(0x18);
        if (count <= 0 || count > l.MaxEntryCount || (long)count * 0x28L > indexSize) return false;

        uint nameOff = s.ReadUInt32LE(0x28);
        if (nameOff < 0x20 || nameOff + 4L > indexEnd) return false;
        int nameLen = s.ReadInt32LE(nameOff);
        if (nameLen <= 0 || nameLen >= indexSize || nameOff + 4L + nameLen > indexEnd) return false;
        byte[] raw = s.ReadBytesAt(nameOff + 4, nameLen);
        for (int i = 0; i < raw.Length; i++) raw[i] ^= 0xFF;
        try
        {
            string first = Sjis.GetString(raw);
            return Wave6Batch4Helper.TryNormalizeRelativePath(first, out _);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        var extraParts = new List<IBinarySource>();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid TamaSoft EPK header.");
            uint indexEnd = source.ReadUInt32LE(4);
            long indexSize = indexEnd - 0x20L;
            int count = Size(source.ReadInt32LE(0x18), context.Limits.MaxEntryCount);
            Bounds(0x20, Size((long)count * 0x28L, context.Limits.MaxIndexBytes), source.Length);

            var entries = new List<EpkEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                long pos = 0x20L + i * 0x28L;
                uint nameOff = source.ReadUInt32LE(pos + 8);
                Require(nameOff >= 0x20 && nameOff + 4L <= indexEnd, "Invalid EPK name offset.");
                int nameLen = source.ReadInt32LE(nameOff);
                Require(nameLen > 0 && nameLen < indexSize && nameOff + 4L + nameLen <= indexEnd, "Invalid EPK name length.");
                byte[] nameBytes = Bytes(source, nameOff + 4, nameLen, 4096, context.CancellationToken);
                for (int j = 0; j < nameBytes.Length; j++) nameBytes[j] ^= 0xFF;
                string rawName = Sjis.GetString(nameBytes);
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName), "Invalid EPK entry path.");
                long off = source.ReadInt64LE(pos + 0x10);
                long size = source.ReadUInt32LE(pos + 0x18);
                Require(off >= 0 && size >= 0, "Invalid EPK entry placement.");
                entries.Add(new EpkEntry(safeName, off, size));
            }

            var volumes = new List<IBinarySource> { source };
            long totalLen = source.Length;
            if (context.CompanionResolver is not null)
            {
                string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
                for (int i = 1; i < 10; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    string partName = Path.ChangeExtension(baseName, $".e{i:D2}");
                    var part = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, partName, context)
                        .ConfigureAwait(false);
                    if (part is null) break;
                    extraParts.Add(part);
                    volumes.Add(part);
                    totalLen = checked(totalLen + part.Length);
                }
            }

            foreach (var e in entries)
            {
                if (e.Offset + e.Size > totalLen)
                {
                    if (extraParts.Count == 0 && e.Offset + e.Size > source.Length)
                        throw new FormatFailure(DiagnosticCode.MissingCompanion,
                            $"EPK entry '{e.Name}' extends past single file bounds; companion .e01 part is missing.");
                    throw new InvalidDataException($"EPK entry '{e.Name}' exceeds archive bounds.");
                }
            }

            var sessionEntries = new List<Wave6Batch4Helper.SessionEntry>(entries.Count);
            var volArr = volumes.ToArray();
            foreach (var e in entries)
            {
                var cap = e;
                sessionEntries.Add(new Wave6Batch4Helper.SessionEntry(cap.Name, cap.Offset, cap.Size, cap.Size, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int len = Size(cap.Size, max);
                    byte[] buf = new byte[len];
                    long cursor = cap.Offset;
                    int dst = 0;
                    int rem = len;
                    foreach (var vol in volArr)
                    {
                        if (rem == 0) break;
                        if (cursor >= vol.Length) { cursor -= vol.Length; continue; }
                        int take = (int)Math.Min(rem, vol.Length - cursor);
                        ctx.CancellationToken.ThrowIfCancellationRequested();
                        vol.ReadExactlyAt(cursor, buf.AsSpan(dst, take));
                        dst += take;
                        rem -= take;
                        cursor = 0;
                    }
                    Require(rem == 0, "Truncated EPK multi-part entry read.");
                    return buf;
                }));
            }

            var extras = extraParts.ToArray();
            extraParts.Clear();
            return Result<IArchiveSession>.Ok(new EpkSession(this, virtualName, source, extras, sessionEntries));
        }
        catch (OperationCanceledException)
        {
            foreach (var p in extraParts) await p.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            foreach (var p in extraParts) await p.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private sealed class EpkSession(
        ClassicFormat format,
        string sourceName,
        IBinarySource source,
        IBinarySource[] extraParts,
        List<Wave6Batch4Helper.SessionEntry> entries) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Count; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new ArchiveEntry(new ArchiveEntryId(i), item.Path, item.Path,
                    item.Size, item.UnpackedSize, ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var item = entries[(int)entryId.Value];
                if (item.UnpackedSize > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(item.Decode!(context))));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var s = res.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(s));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var p in extraParts) await p.DisposeAsync().ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }
}
