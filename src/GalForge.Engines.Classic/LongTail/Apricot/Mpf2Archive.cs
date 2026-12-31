// Format reference (MIT): GARbro-Mod ArcFormats/Apricot/ArcDAT.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ApricotMpf2Archive()
    : ClassicFormat("archive.apricot.mpf2", "Apricot MPF2", "Apricot", ".dat", ".mpf"), IArchiveFormat
{
    private const int HeaderSize = 0x20;
    private const int FixedEntryHeader = 528;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MPF2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < HeaderSize + 6 || l.MaxProbeBytes < HeaderSize + 1 || !Magic(s, "MPF2"u8))
            return false;
        long indexLen = s.ReadUInt32LE(8);
        long dataOffset = s.ReadUInt32LE(0x10);
        if (indexLen < 6 || indexLen > l.MaxIndexBytes || HeaderSize + indexLen > s.Length)
            return false;
        if (dataOffset < HeaderSize + indexLen)
            return false;
        return s.ReadUInt8(HeaderSize) == 0x78;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        var extraParts = new List<IBinarySource>();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Apricot MPF2 header.");

            long totalLength = source.Length;
            if (context.CompanionResolver is not null)
            {
                string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
                for (int i = 1; i < 100; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    string partName = Path.ChangeExtension(baseName, $".a{i:D2}");
                    IBinarySource? part =
                        await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, partName, context)
                            .ConfigureAwait(false);
                    if (part is null) break;
                    extraParts.Add(part);
                    totalLength = checked(totalLength + part.Length);
                }
            }

            long indexLen = source.ReadUInt32LE(8);
            long dataOffset = source.ReadUInt32LE(0x10);
            byte[] zIndex = Bytes(source, HeaderSize, indexLen, context.Limits.MaxIndexBytes, context.CancellationToken);
            byte[] index = Wave7Batch4Helper.UnpackZlibBounded(zIndex, context.Limits.MaxIndexBytes, context.CancellationToken);

            var volumes = new List<IBinarySource>(1 + extraParts.Count) { source };
            volumes.AddRange(extraParts);

            var entries = new List<Mpf2Entry>();
            int pos = 0;
            while (pos < index.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Bounds(pos, 4, index.Length);
                int entryLen = I32(index, pos);
                Require(entryLen > FixedEntryHeader && pos <= index.Length - entryLen, "Invalid MPF2 entry length.");
                bool isDeleted = U32(index, pos + 4) != 0;
                long relOff = Wave2.I64(index, pos + 8);
                long size = U32(index, pos + 20);
                long unpacked = U32(index, pos + 24);
                int nameLen = entryLen - FixedEntryHeader;
                int namePos = pos + FixedEntryHeader;
                pos += entryLen;

                if (isDeleted || relOff < 0) continue;
                long absOff = checked(dataOffset + relOff);
                if (absOff > totalLength - size) continue;
                string rawName = Wide.GetString(index.AsSpan(namePos, nameLen));
                int nul = rawName.IndexOf('\0');
                if (nul >= 0) rawName = rawName[..nul];
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path), "Invalid MPF2 entry name.");
                Size(entries.Count + 1L, context.Limits.MaxEntryCount);
                entries.Add(new Mpf2Entry(path, absOff, size, unpacked, size != unpacked));
            }
            Require(entries.Count > 0, "Empty MPF2 archive.");

            extraParts.Clear();
            return Result<IArchiveSession>.Ok(new Mpf2Session(this, virtualName, volumes, entries));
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

    private sealed record Mpf2Entry(string Path, long Offset, long Size, long UnpackedSize, bool IsPacked);

    private static byte[] ReadAcrossVolumes(
        IReadOnlyList<IBinarySource> volumes, long absOffset, long length, long maxBytes, CancellationToken ct)
    {
        int total = Size(length, maxBytes);
        byte[] output = new byte[total];
        long cursor = absOffset;
        int written = 0;
        long volStart = 0;

        for (int i = 0; i < volumes.Count && written < total; i++)
        {
            IBinarySource vol = volumes[i];
            long volEnd = volStart + vol.Length;
            if (cursor < volEnd)
            {
                long localOff = cursor - volStart;
                int take = (int)Math.Min(total - written, volEnd - cursor);
                int got = 0;
                while (got < take)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = vol.ReadAt(localOff + got, output.AsSpan(written + got, Math.Min(65536, take - got)));
                    Require(read > 0, "Unexpected end of MPF2 volume.");
                    got += read;
                }
                written += take;
                cursor += take;
            }
            volStart = volEnd;
        }
        Require(written == total, "MPF2 entry extends beyond available volumes.");
        return output;
    }

    private sealed class Mpf2Session(
        ClassicFormat format, string sourceName, List<IBinarySource> volumes, List<Mpf2Entry> entries) : IArchiveSession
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
                yield return new ArchiveEntry(
                    new ArchiveEntryId(i), item.Path, item.Path, item.Size, item.UnpackedSize,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count, "Invalid entry ID.");
                var item = entries[(int)entryId.Value];
                long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
                if (item.UnpackedSize > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                byte[] data = ReadAcrossVolumes(volumes, item.Offset, item.Size, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
                if (item.IsPacked)
                    data = Wave7Batch4Helper.UnpackZlibBounded(data, max, context.CancellationToken);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var vol in volumes)
                await vol.DisposeAsync().ConfigureAwait(false);
        }
    }
}
