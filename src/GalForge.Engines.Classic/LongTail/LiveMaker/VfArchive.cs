// Format references (MIT): GARbro-Mod ArcFormats/LiveMaker/ArcVF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class LiveMakerTpRandom(uint seed)
{
    private uint _current;

    public uint GetRand32()
    {
        _current = unchecked(_current + (_current << 2));
        _current = unchecked(_current + seed);
        return _current;
    }

    public void Reset() => _current = 0;
}

internal sealed class LiveMakerTpScramble
{
    private readonly uint[] _state = new uint[5];

    public LiveMakerTpScramble(uint seed)
    {
        uint hash = seed != 0 ? seed : 0xFFFFFFFFu;
        for (int i = 0; i < 5; i++)
        {
            hash ^= hash << 13;
            hash ^= hash >> 17;
            hash ^= hash << 5;
            _state[i] = hash;
        }
        for (int i = 0; i < 19; i++)
            GetUInt32();
    }

    public int GetInt32(int first, int last)
    {
        double num = (double)GetUInt32() / 0x100000000L;
        return (int)(first + (long)(num * (last - first + 1)));
    }

    private uint GetUInt32()
    {
        ulong v = 2111111111UL * _state[3]
                + 1492UL * _state[2]
                + 1776UL * _state[1]
                + 5115UL * _state[0]
                + _state[4];
        _state[3] = _state[2];
        _state[2] = _state[1];
        _state[1] = _state[0];
        _state[4] = (uint)(v >> 32);
        return _state[0] = (uint)v;
    }
}

internal sealed class LiveMakerVfArchive()
    : ClassicFormat("archive.livemaker.vf", "LiveMaker VF/VFF", "LiveMaker", ".vf", ".dat", ".ext", ".exe"), IArchiveFormat
{
    private static ReadOnlySpan<byte> VffMagic => [0x76, 0x66, 0x66, 0x00]; // "vff\0"

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x12 || l.MaxProbeBytes < 10) return false;
        long baseOff = 0;
        if (Path.GetExtension(name).Equals(".exe", StringComparison.OrdinalIgnoreCase) && s.ReadUInt16LE(0) == 0x5A4D)
        {
            if (!Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out _) || baseOff + 0x0A >= s.Length)
                return false;
        }
        if (baseOff + 0x0A >= s.Length || !Magic(s, VffMagic, baseOff)) return false;
        int count = s.ReadInt32LE(baseOff + 6);
        return count > 0 && count <= l.MaxEntryCount;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        var extraParts = new List<IBinarySource>();
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid LiveMaker VF header.");

            long baseOff = 0;
            string baseName = Wave7Batch1Helper.BaseFileName(virtualName);
            string ext = Path.GetExtension(baseName);
            bool openedExt = ext.Equals(".ext", StringComparison.OrdinalIgnoreCase);

            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && source.ReadUInt16LE(0) == 0x5A4D)
                Require(Wave7Batch4Helper.TryReadPeInfo(source, out baseOff, out _), "Invalid PE executable.");

            IBinarySource mainData = source;
            if (openedExt)
            {
                if (context.CompanionResolver is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, "LiveMaker .ext index requires companion .dat archive.");
                string datName = Path.ChangeExtension(baseName, ".dat");
                var datSrc = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, datName, context)
                    .ConfigureAwait(false);
                if (datSrc is null)
                    throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion '{datName}'.");
                extraParts.Add(datSrc);
                mainData = datSrc;
            }

            if (context.CompanionResolver is not null)
            {
                for (int i = 1; i < 100; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    string partName = Path.ChangeExtension(baseName, $".{i:D3}");
                    var part = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, partName, context)
                        .ConfigureAwait(false);
                    if (part is null) break;
                    extraParts.Add(part);
                }
            }

            var volumes = new List<IBinarySource> { mainData };
            foreach (var p in extraParts)
            {
                if (!ReferenceEquals(p, mainData)) volumes.Add(p);
            }
            long totalLen = 0;
            foreach (var v in volumes) totalLen = checked(totalLen + v.Length);

            int count = Size(source.ReadInt32LE(baseOff + 6), context.Limits.MaxEntryCount);
            var entries = ReadIndex(source, baseOff, count, totalLen, context);
            Require(entries.Count > 0, "Empty LiveMaker VF archive.");

            var ownedExtras = extraParts.ToArray();
            extraParts.Clear();
            return Result<IArchiveSession>.Ok(new VfSession(this, virtualName, source, volumes, ownedExtras, entries));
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

    private sealed record VfEntry(string Path, long Offset, long Size, bool Packed, bool Scrambled);

    private static List<VfEntry> ReadIndex(
        IBinarySource indexSrc, long baseOff, int count, long totalLen, OperationContext c)
    {
        long pos = baseOff + 0x0A;
        var rnd = new LiveMakerTpRandom(0x75D6EE39u);
        var names = new List<string>(count);
        byte[] nameBuf = new byte[0x100];

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, indexSrc.Length);
            uint nameLen = indexSrc.ReadUInt32LE(pos);
            pos += 4;
            Require(nameLen > 0 && nameLen <= nameBuf.Length, "Invalid LiveMaker VF entry name length.");
            Bounds(pos, nameLen, indexSrc.Length);
            indexSrc.ReadExactlyAt(pos, nameBuf.AsSpan(0, (int)nameLen));
            pos += nameLen;
            for (int j = 0; j < nameLen; j++)
                nameBuf[j] ^= (byte)rnd.GetRand32();
            string rawName = Sjis.GetString(nameBuf, 0, (int)nameLen);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                "Invalid LiveMaker VF entry path.");
            names.Add(safeName);
        }

        rnd.Reset();
        Bounds(pos, checked((long)(count + 1) * 8L + count), indexSrc.Length);
        long offset = checked(baseOff + (indexSrc.ReadInt64LE(pos) ^ unchecked((int)rnd.GetRand32())));
        pos += 8;
        var offsets = new (long Off, long Size)[count];
        for (int i = 0; i < count; i++)
        {
            long nextOffset = checked(baseOff + (indexSrc.ReadInt64LE(pos) ^ unchecked((int)rnd.GetRand32())));
            pos += 8;
            Require(offset >= 0 && nextOffset >= offset && nextOffset <= totalLen,
                "Invalid LiveMaker VF entry placement.");
            offsets[i] = (offset, nextOffset - offset);
            offset = nextOffset;
        }

        var list = new List<VfEntry>(count);
        for (int i = 0; i < count; i++)
        {
            byte flags = indexSrc.ReadUInt8(pos++);
            bool packed = flags is 0 or 3;
            bool scrambled = flags is 2 or 3;
            list.Add(new VfEntry(names[i], offsets[i].Off, offsets[i].Size, packed, scrambled));
        }
        return list;
    }

    private static byte[] Reshuffle(byte[] input, CancellationToken ct)
    {
        if (input.Length <= 8) return [];
        int chunkSize = I32(input, 0);
        uint seed = U32(input, 4) ^ 0xF8EAu;
        Require(chunkSize > 0, "Invalid LiveMaker VF scramble chunk size.");
        int dataLen = input.Length - 8;
        int count = (dataLen - 1) / chunkSize + 1;
        var seq = BuildSequence(count, seed, ct);
        byte[] output = new byte[dataLen];
        int dst = 0;
        for (int k = 0; k < seq.Length; k++)
        {
            if ((k & 255) == 0) ct.ThrowIfCancellationRequested();
            int pos = seq[k] * chunkSize;
            int len = Math.Min(chunkSize, dataLen - pos);
            Buffer.BlockCopy(input, 8 + pos, output, dst, len);
            dst += len;
        }
        return output;
    }

    private static int[] BuildSequence(int count, uint seed, CancellationToken ct)
    {
        var tp = new LiveMakerTpScramble(seed);
        var order = new List<int>(count);
        for (int i = 0; i < count; i++) order.Add(i);
        int[] seq = new int[count];
        for (int i = 0; order.Count > 1; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int n = tp.GetInt32(0, order.Count - 2);
            seq[order[n]] = i;
            order.RemoveAt(n);
        }
        seq[order[0]] = count - 1;
        return seq;
    }

    private sealed class VfSession(
        ClassicFormat format,
        string sourceName,
        IBinarySource indexSource,
        List<IBinarySource> volumes,
        IBinarySource[] extraDisposables,
        List<VfEntry> entries) : IArchiveSession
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
                var e = entries[i];
                yield return new ArchiveEntry(new ArchiveEntryId(i), e.Path, e.Path,
                    e.Size, e.Size, ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Count);
                var e = entries[(int)entryId.Value];
                long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
                byte[] data = ReadFromVolumes(e.Offset, e.Size, max, context.CancellationToken);
                if (e.Scrambled)
                    data = Reshuffle(data, context.CancellationToken);
                if (e.Packed)
                    data = Wave7Batch4Helper.UnpackZlibBounded(data, max, context.CancellationToken);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(ex, sourceName));
            }
        }

        private byte[] ReadFromVolumes(long offset, long size, long max, CancellationToken ct)
        {
            int len = Size(size, max);
            byte[] buf = new byte[len];
            long remaining = len;
            int dst = 0;
            long cursor = offset;
            foreach (var vol in volumes)
            {
                if (remaining == 0) break;
                if (cursor >= vol.Length)
                {
                    cursor -= vol.Length;
                    continue;
                }
                int take = (int)Math.Min(remaining, vol.Length - cursor);
                ct.ThrowIfCancellationRequested();
                vol.ReadExactlyAt(cursor, buf.AsSpan(dst, take));
                dst += take;
                remaining -= take;
                cursor = 0;
            }
            Require(remaining == 0, "LiveMaker VF multi-part read truncated.");
            return buf;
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
            foreach (var extra in extraDisposables)
                await extra.DisposeAsync().ConfigureAwait(false);
            await indexSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}
