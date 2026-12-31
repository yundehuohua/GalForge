// Format references (MIT): GARbro-Mod ArcFormats/Musica/ArcMIP.cs & ArcPAK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MusicaMipArchive()
    : ClassicFormat("archive.musica.mip", "Musica MIP", "Musica", ".mip"), IArchiveFormat
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string baseName = Wave7Batch1Helper.BaseFileName(name);
        bool isRes = baseName.Equals("res.mip", StringComparison.OrdinalIgnoreCase);
        bool isSc = baseName.Equals("sc.mip", StringComparison.OrdinalIgnoreCase);
        if (!isRes && !isSc) return false;
        return s.Length >= 4 && l.MaxProbeBytes >= 4;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Musica MIP archive.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    "Musica MIP archive requires companion BSF.exe.");

            using IBinarySource? exeSource = await Wave7Batch1Helper
                .TryOpenCompanionCaseAsync(context.CompanionResolver, "BSF.exe", context)
                .ConfigureAwait(false);
            if (exeSource is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion,
                    "Missing companion BSF.exe for Musica MIP archive.");

            bool isRes = Wave7Batch1Helper.BaseFileName(virtualName).Equals("res.mip", StringComparison.OrdinalIgnoreCase);
            uint tableVa = isRes ? 0x42E100u : 0x42F1D0u;
            long tableOff = ResolvePe32Va(exeSource, tableVa);
            Require(tableOff >= 0 && tableOff < exeSource.Length, "MIP size table not found in BSF.exe.");

            var entries = new List<Wave6Batch4Helper.SessionEntry>();
            long offset = 0;
            for (long pos = tableOff; pos + 8 <= exeSource.Length; pos += 8)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint size = exeSource.ReadUInt32LE(pos + 4);
                if (size == 0) break;
                Size(entries.Count + 1L, context.Limits.MaxEntryCount);
                Bounds(offset, size, source.Length);

                string entryName = isRes ? $"{entries.Count:D4}.png" : $"{entries.Count:D4}";
                long capOffset = offset;
                long capSize = size;
                long unpacked = isRes ? checked(capSize + 8L) : capSize;
                entries.Add(new Wave6Batch4Helper.SessionEntry(entryName, capOffset, capSize, unpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    int outLen = Size(unpacked, max);
                    byte[] raw = Bytes(source, capOffset, capSize, max, ctx.CancellationToken);
                    byte[] output = new byte[outLen];
                    int dst = 0;
                    if (isRes)
                    {
                        PngSignature.CopyTo(output);
                        dst = 8;
                    }
                    for (int i = 0; i < raw.Length; i++)
                    {
                        if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                        output[dst + i] = (byte)(raw[i] ^ 0xFF);
                    }
                    return output;
                }));
                offset += size;
            }
            Require(entries.Count > 0, "Empty Musica MIP archive.");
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

    private static long ResolvePe32Va(IBinarySource exe, uint va)
    {
        if (exe.Length < 0x40 || exe.ReadUInt16LE(0) != 0x5A4D) return -1;
        uint peOff = exe.ReadUInt32LE(0x3C);
        if (peOff < 0x40 || peOff + 0x58L > exe.Length) return -1;
        if (exe.ReadUInt32LE(peOff) != 0x00004550u) return -1;
        if (exe.ReadUInt16LE(peOff + 0x18) != 0x010B) return -1;
        uint imageBase = exe.ReadUInt32LE(peOff + 0x18 + 0x1C);
        if (va < imageBase) return -1;
        uint rva = va - imageBase;

        int numSections = exe.ReadUInt16LE(peOff + 6);
        int optSize = exe.ReadUInt16LE(peOff + 20);
        if (numSections <= 0 || numSections > 96 || optSize < 0x60) return -1;
        long secTable = peOff + 24L + optSize;
        if (secTable + numSections * 40L > exe.Length) return -1;

        for (int i = 0; i < numSections; i++)
        {
            long p = secTable + i * 40L;
            uint secVa = exe.ReadUInt32LE(p + 12);
            uint rawSize = exe.ReadUInt32LE(p + 16);
            uint rawPtr = exe.ReadUInt32LE(p + 20);
            if (rva >= secVa && rva < (long)secVa + rawSize)
            {
                long resolved = rawPtr + (rva - secVa);
                return resolved <= exe.Length ? resolved : -1;
            }
        }
        return -1;
    }
}

internal sealed class MusicaPakArchive()
    : LongTailArchive("Musica", "PAK", ".pak")
{
    private static uint ReadNegU32(IBinarySource s, long pos)
    {
        Span<byte> buf = stackalloc byte[4];
        s.ReadExactlyAt(pos, buf);
        for (int i = 0; i < 4; i++) buf[i] = unchecked((byte)-buf[i]);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 18)) return false;
        int count = unchecked((int)ReadNegU32(s, 0));
        if (count <= 0 || count > l.MaxEntryCount) return false;

        long pos = 4;
        long probeEnd = Math.Min(s.Length, l.MaxProbeBytes);
        long indexLimit = Math.Min(s.Length, checked(4L + l.MaxIndexBytes));
        var pending = new List<(uint RelOffset, uint Size)>();
        bool parsedAll = true;
        for (int i = 0; i < count; i++)
        {
            if (pos + 4 > probeEnd)
            {
                parsedAll = false;
                break;
            }
            if (pos + 4 > indexLimit) return false;
            uint indexLen = ReadNegU32(s, pos);
            pos += 4;
            if (indexLen < 10 || indexLen > 4096 || pos + indexLen > indexLimit) return false;
            if (pos + indexLen > probeEnd)
            {
                parsedAll = false;
                break;
            }
            byte[] rec = s.ReadBytesAt(pos, (int)indexLen);
            for (int j = 0; j < rec.Length; j++) rec[j] = unchecked((byte)-rec[j]);
            int nul = Array.IndexOf(rec, (byte)0);
            if (nul <= 0 || nul + 9 > rec.Length) return false;
            string entryName;
            try { entryName = Sjis.GetString(rec, 0, nul); }
            catch (DecoderFallbackException) { return false; }
            if (string.IsNullOrWhiteSpace(entryName) || entryName.Any(char.IsControl)) return false;
            uint size = U32(rec, nul + 1);
            uint relOff = U32(rec, nul + 5);
            if ((long)relOff + size > s.Length) return false;
            pending.Add((relOff, size));
            pos += indexLen;
        }
        if (pending.Count == 0) return false;
        if (parsedAll)
        {
            foreach (var (relOff, size) in pending)
            {
                if (pos + relOff + size > s.Length) return false;
            }
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(unchecked((int)ReadNegU32(s, 0)), c.Limits.MaxEntryCount);
        Require(count > 0, "Empty Musica PAK archive.");

        long pos = 4;
        long indexLimit = Math.Min(s.Length, checked(4L + c.Limits.MaxIndexBytes));
        var raw = new List<(string Name, uint RelOffset, uint Size)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 4, indexLimit);
            uint indexLen = ReadNegU32(s, pos);
            pos += 4;
            Require(indexLen is >= 10 and <= 4096, "Invalid Musica PAK record length.");
            Bounds(pos, indexLen, indexLimit);
            byte[] rec = Bytes(s, pos, indexLen, 4096, c.CancellationToken);
            for (int j = 0; j < rec.Length; j++) rec[j] = unchecked((byte)-rec[j]);
            int nul = Array.IndexOf(rec, (byte)0);
            Require(nul > 0 && nul + 9 <= rec.Length, "Invalid Musica PAK record layout.");
            string entryName = Sjis.GetString(rec, 0, nul);
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid Musica PAK entry name.");
            uint size = U32(rec, nul + 1);
            uint relOff = U32(rec, nul + 5);
            raw.Add((entryName, relOff, size));
            pos += indexLen;
        }

        long dataBase = pos;
        var items = new List<Item>(count);
        foreach (var (entryName, relOff, size) in raw)
        {
            long absOffset = checked(dataBase + relOff);
            Bounds(absOffset, size, s.Length);
            items.Add(new Item(entryName, absOffset, size, size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, absOffset, size, max, ctx.CancellationToken);
                for (int i = 0; i < data.Length; i++)
                {
                    if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[i] = unchecked((byte)-data[i]);
                }
                return data;
            }));
        }
        return items;
    }
}
