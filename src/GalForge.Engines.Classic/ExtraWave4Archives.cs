using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Malie System LIB\0 hierarchical archive reader (distinct from LIBP).
/// Header: "LIB\0", uint32 LE version (0x00010000), uint32 LE entry count, uint32 LE reserved.
/// Entry (48 bytes): char[36] Shift-JIS name, uint32 LE size, uint32 LE relative offset, uint32 LE reserved (0).
/// Subdirectories are nested LIB\0 blocks traversed via an explicit stack.
/// Reference: MIT GARbro-Mod (ArcFormats/Malie/ArcLIB.cs).
/// </summary>
public sealed class MalieLib0ArchiveFormat()
    : ClassicArchive("archive.malie.lib0", "Malie LIB", "Malie", ".lib")
{
    private const uint SupportedVersion = 0x00010000u;
    private const int HeaderSize = 16;
    private const int EntrySize = 48;
    private const int NameFieldLength = 36;
    private const int MaxDirectoryDepth = 32;

    private static ReadOnlySpan<byte> Lib0Magic => [0x4C, 0x49, 0x42, 0x00];

    private sealed record DirFrame(long BaseOffset, long Limit, string Prefix, int Depth);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < HeaderSize || source.Length < HeaderSize)
            return false;
        Span<byte> hdr = stackalloc byte[HeaderSize];
        source.ReadExactlyAt(0, hdr);
        if (!hdr[..4].SequenceEqual(Lib0Magic))
            return false;
        if (U32(hdr, 4) != SupportedVersion)
            return false;
        uint count = U32(hdr, 8);
        if (count == 0 || count > limits.MaxEntryCount)
            return false;
        long tableBytes = checked((long)count * EntrySize);
        return tableBytes <= limits.MaxIndexBytes && checked(HeaderSize + tableBytes) <= source.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        var ct = context.CancellationToken;
        var limits = context.Limits;
        int maxDepth = limits.MaxNestingDepth > 0 ? Math.Min(MaxDirectoryDepth, limits.MaxNestingDepth) : MaxDirectoryDepth;
        var stack = new Stack<DirFrame>();
        var visited = new HashSet<long>();
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Item>();
        long totalIndexBytes = 0;
        long totalMetadataBytes = 0;

        stack.Push(new DirFrame(0, source.Length, string.Empty, 0));
        visited.Add(0);

        byte[] header = new byte[HeaderSize];
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var frame = stack.Pop();
            Require(frame.Depth <= maxDepth, "Malie LIB directory nesting exceeds safety limit.");
            Require(frame.Limit >= HeaderSize, "Truncated Malie LIB directory header.");
            Bounds(frame.BaseOffset, HeaderSize, source.Length);

            source.ReadExactlyAt(frame.BaseOffset, header);
            Require(header.AsSpan(0, 4).SequenceEqual(Lib0Magic), "Invalid Malie LIB directory magic.");
            Require(U32(header, 4) == SupportedVersion, "Unsupported Malie LIB directory version.");
            uint count = U32(header, 8);
            long tableBytes = checked((long)count * EntrySize);
            totalIndexBytes = checked(totalIndexBytes + HeaderSize + tableBytes);
            Size(totalIndexBytes, limits.MaxIndexBytes);
            Size(tableBytes, limits.MaxMemoryCacheBytes);
            long dirDataStart = checked(HeaderSize + tableBytes);
            Require(dirDataStart <= frame.Limit, "Malie LIB entry table exceeds containing block.");

            if (count == 0)
                continue;

            byte[] table = Bytes(source, checked(frame.BaseOffset + HeaderSize), tableBytes, limits.MaxMemoryCacheBytes, ct);
            var subDirs = new List<DirFrame>();
            for (int i = 0; i < (int)count; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> rec = table.AsSpan(i * EntrySize, EntrySize);
                ReadOnlySpan<byte> nameSpan = rec[..NameFieldLength];
                int nul = nameSpan.IndexOf((byte)0);
                Require(nul != 0, "Empty Malie LIB entry name.");
                string rawSeg = Sjis.GetString(nul < 0 ? nameSpan : nameSpan[..nul]);
                Require(rawSeg.IndexOf('/') < 0 && rawSeg.IndexOf('\\') < 0, "Unexpected separator in Malie LIB entry name.");

                string combined = frame.Prefix.Length == 0 ? rawSeg : $"{frame.Prefix}/{rawSeg}";
                string safePath = XuseSupport.NormalizeSafePath(combined);

                uint entrySize = U32(rec, 36);
                uint entryOffset = U32(rec, 40);
                uint reserved = U32(rec, 44);
                Require(reserved == 0, "Unsupported Malie LIB entry reserved field.");
                Require(entryOffset >= dirDataStart, "Malie LIB entry overlaps directory table.");
                Bounds(entryOffset, entrySize, frame.Limit);

                long absOffset = checked(frame.BaseOffset + entryOffset);
                if (entrySize >= HeaderSize && IsLib0Directory(source, absOffset, entrySize))
                {
                    Require(visited.Add(absOffset), "Cycle detected in Malie LIB directory table.");
                    Require(frame.Depth + 1 <= maxDepth, "Malie LIB directory nesting exceeds safety limit.");
                    subDirs.Add(new DirFrame(absOffset, entrySize, safePath, frame.Depth + 1));
                }
                else
                {
                    Size(items.Count + 1L, limits.MaxEntryCount);
                    string uniquePath = XuseSupport.DeduplicatePath(safePath, usedPaths, nextSuffix);
                    totalMetadataBytes = checked(totalMetadataBytes + checked((long)uniquePath.Length * 2L));
                    Size(totalMetadataBytes, limits.MaxMetadataBytes);
                    items.Add(new Item(uniquePath, absOffset, entrySize, entrySize));
                }
            }

            // Push subdirectories in reverse order to preserve natural directory listing order.
            for (int i = subDirs.Count - 1; i >= 0; i--)
                stack.Push(subDirs[i]);
        }

        return items;
    }

    private static bool IsLib0Directory(IBinarySource source, long offset, long limit)
    {
        if (limit < HeaderSize || checked(offset + HeaderSize) > source.Length)
            return false;
        Span<byte> hdr = stackalloc byte[12];
        source.ReadExactlyAt(offset, hdr);
        if (!hdr[..4].SequenceEqual(Lib0Magic) || U32(hdr, 4) != SupportedVersion)
            return false;
        uint count = U32(hdr, 8);
        return checked(HeaderSize + (long)count * EntrySize) <= limit;
    }
}

/// <summary>
/// AliceSoft System 3.x sector-table DAT archive reader (ACG.dat, ADISK.dat, AMUS.DAT, BCG.dat, CCG.dat).
/// Header stores 16-bit LE 1-based 256-byte sector offsets; 0 marks an empty slot; final non-zero pointer is EOF.
/// Reference: MIT kichikuou/system3-sdl2 and GARbro-Mod.
/// </summary>
public sealed class AliceSoftOldDatArchiveFormat()
    : ClassicArchive("archive.alicesoft.olddat", "AliceSoft System3 DAT", "AliceSoft", ".dat")
{
    private const int SectorSize = 256;
    private const int MinHeaderSector = 2;
    private const int MaxHeaderSector = 64;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < SectorSize)
            return false;
        if (source.Length < SectorSize * 2L || (source.Length & (SectorSize - 1)) != 0)
            return false;

        int firstSector = source.ReadUInt16LE(0);
        if (firstSector < MinHeaderSector || firstSector > MaxHeaderSector)
            return false;

        long headerBytes = (long)(firstSector - 1) * SectorSize;
        if (headerBytes > limits.MaxProbeBytes || headerBytes > limits.MaxIndexBytes || headerBytes >= source.Length)
            return false;

        byte[] header = new byte[(int)headerBytes];
        source.ReadExactlyAt(0, header);

        int wordCount = header.Length / 2;
        int prevSector = 0;
        int nonZeroCount = 0;
        long lastEndOffset = 0;
        for (int i = 0; i < wordCount; i++)
        {
            int sector = U16(header, i * 2);
            if (sector == 0) continue;
            if (sector < prevSector) return false;
            long endOffset = (long)(sector - 1) * SectorSize;
            if (endOffset > source.Length) return false;
            prevSector = sector;
            lastEndOffset = endOffset;
            nonZeroCount++;
        }

        // Require at least 2 entries + sentinel EOF pointer, and exact sector EOF alignment.
        return nonZeroCount >= 3 && (nonZeroCount - 1) <= limits.MaxEntryCount && lastEndOffset == source.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        var ct = context.CancellationToken;
        var limits = context.Limits;
        ct.ThrowIfCancellationRequested();

        Require(source.Length >= SectorSize * 2L && (source.Length & (SectorSize - 1)) == 0,
            "Invalid AliceSoft System3 DAT size alignment.");
        int firstSector = source.ReadUInt16LE(0);
        Require(firstSector >= MinHeaderSector && firstSector <= MaxHeaderSector,
            "Invalid AliceSoft System3 DAT header sector count.");
        int headerBytes = Size((long)(firstSector - 1) * SectorSize, Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes));
        Require(headerBytes < source.Length, "AliceSoft System3 DAT header exceeds file size.");

        byte[] header = Bytes(source, 0, headerBytes, limits.MaxMemoryCacheBytes, ct);
        int wordCount = header.Length / 2;
        var pointers = new List<(int Slot, long Offset)>();
        int prevSector = 0;
        for (int i = 0; i < wordCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            int sector = U16(header, i * 2);
            if (sector == 0) continue;
            Require(sector >= prevSector, "AliceSoft System3 DAT sector pointers are not monotonic.");
            long offset = (long)(sector - 1) * SectorSize;
            Require(offset <= source.Length, "AliceSoft System3 DAT sector pointer exceeds file size.");
            prevSector = sector;
            pointers.Add((i, offset));
        }

        Require(pointers.Count >= 3 && pointers[^1].Offset == source.Length,
            "Invalid AliceSoft System3 DAT EOF sentinel.");

        var items = new List<Item>(pointers.Count - 1);
        long metadataBytes = 0;
        for (int k = 0; k < pointers.Count - 1; k++)
        {
            ct.ThrowIfCancellationRequested();
            long start = pointers[k].Offset;
            long length = pointers[k + 1].Offset - start;
            if (length <= 0) continue;
            Size(items.Count + 1L, limits.MaxEntryCount);
            string extension = AliceVspImageDecoder.DetectLegacyCgExtension(source, start, length) ?? ".bin";
            string entryPath = FormattableString.Invariant($"{pointers[k].Slot:D4}{extension}");
            metadataBytes = checked(metadataBytes + checked((long)entryPath.Length * 2L));
            Size(metadataBytes, limits.MaxMetadataBytes);
            items.Add(new Item(entryPath, start, length, length));
        }
        return items;
    }
}

/// <summary>
/// LittlePrincess ARC archive reader (raw v0 and 8-bit LSB-first Okumura LZSS v1).
/// Header: uint32 LE count, uint32 LE version (0 or 1).
/// 44-byte records decoded by subtracting 0xB2 (even byte) / 0xB0 (odd byte) mod 256:
/// char[32] Shift-JIS name, uint32 LE unpacked, uint32 LE packed, uint32 LE offset.
/// </summary>
public sealed class LittlePrincessArcArchiveFormat()
    : ClassicArchive("archive.littleprincess.arc", "LittlePrincess ARC", "LittlePrincess", ".arc")
{
    private const int HeaderSize = 8;
    private const int RecordSize = 44;
    private const int NameFieldLength = 32;
    private const int MaxProbeEntries = 4;
    private const int RingSize = 4096;
    private const int RingMask = RingSize - 1;
    private const int InitialRingPos = 0xFEE;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < HeaderSize + RecordSize || source.Length < HeaderSize + RecordSize)
            return false;

        Span<byte> hdr = stackalloc byte[HeaderSize];
        source.ReadExactlyAt(0, hdr);
        uint count = U32(hdr, 0);
        uint version = U32(hdr, 4);
        if (version > 1 || count == 0 || count > limits.MaxEntryCount)
            return false;

        long tableBytes = checked((long)count * RecordSize);
        long dataStart = checked(HeaderSize + tableBytes);
        if (tableBytes > limits.MaxIndexBytes || dataStart > source.Length)
            return false;

        long probeCount = Math.Min(count, Math.Min(MaxProbeEntries, (limits.MaxProbeBytes - HeaderSize) / RecordSize));
        if (probeCount <= 0)
            return false;

        byte[] raw = new byte[(int)(probeCount * RecordSize)];
        source.ReadExactlyAt(HeaderSize, raw);
        Span<byte> rec = stackalloc byte[RecordSize];
        for (int i = 0; i < probeCount; i++)
        {
            DecodeRecord(raw.AsSpan(i * RecordSize, RecordSize), rec);
            int nul = rec[..NameFieldLength].IndexOf((byte)0);
            if (nul <= 0)
                return false;
            if (!TryDecodeSafeRecordName(rec[..nul], out _))
                return false;

            uint unpacked = U32(rec, 32);
            uint packed = U32(rec, 36);
            uint offset = U32(rec, 40);
            if (i == 0 && offset != dataStart)
                return false;
            if (offset < dataStart || checked((long)offset + packed) > source.Length)
                return false;
            if (version == 0 && packed != unpacked)
                return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        var ct = context.CancellationToken;
        var limits = context.Limits;
        ct.ThrowIfCancellationRequested();

        Require(source.Length >= HeaderSize + RecordSize, "Truncated LittlePrincess ARC header.");
        uint count = source.ReadUInt32LE(0);
        uint version = source.ReadUInt32LE(4);
        Require(version <= 1, "Unsupported LittlePrincess ARC version.");
        int entryCount = Size(count, limits.MaxEntryCount);
        long tableBytes = Size(entryCount * (long)RecordSize, limits.MaxIndexBytes);
        Size(tableBytes, limits.MaxMemoryCacheBytes);
        long dataStart = checked(HeaderSize + tableBytes);
        Require(dataStart <= source.Length, "LittlePrincess ARC directory exceeds file size.");

        byte[] table = Bytes(source, HeaderSize, tableBytes, limits.MaxMemoryCacheBytes, ct);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Item>(entryCount);
        long metadataBytes = 0;
        byte[] rec = new byte[RecordSize];

        for (int i = 0; i < entryCount; i++)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            DecodeRecord(table.AsSpan(i * RecordSize, RecordSize), rec);
            int nul = rec.AsSpan(0, NameFieldLength).IndexOf((byte)0);
            Require(nul > 0, "Empty LittlePrincess ARC entry filename.");
            string rawName = Sjis.GetString(rec.AsSpan(0, nul));
            string safePath = XuseSupport.DeduplicatePath(XuseSupport.NormalizeSafePath(rawName), usedPaths, nextSuffix);
            metadataBytes = checked(metadataBytes + checked((long)safePath.Length * 2L));
            Size(metadataBytes, limits.MaxMetadataBytes);

            uint unpacked = U32(rec, 32);
            uint packed = U32(rec, 36);
            uint offset = U32(rec, 40);
            Require(offset >= dataStart, "LittlePrincess ARC entry overlaps directory.");
            Bounds(offset, packed, source.Length);

            if (version == 0)
            {
                Require(packed == unpacked, "LittlePrincess ARC v0 packed/unpacked size mismatch.");
                items.Add(new Item(safePath, offset, packed, unpacked));
            }
            else
            {
                long capOff = offset;
                long capPacked = packed;
                long capUnpacked = unpacked;
                items.Add(new Item(safePath, capOff, capPacked, capUnpacked, ctx =>
                {
                    if (capUnpacked > ctx.Limits.MaxExtractionBytes)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                    // Note: LittlePrincess LZSS can have packed > unpacked (e.g. gra2.arc PNG entries).
                    Size(checked(capPacked + capUnpacked), ctx.Limits.MaxMemoryCacheBytes);
                    byte[] compressed = Bytes(source, capOff, capPacked, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return DecompressLzss(compressed, (int)capUnpacked, ctx.CancellationToken);
                }));
            }
        }
        return items;
    }

    private static void DecodeRecord(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int j = 0; j < RecordSize; j++)
            dst[j] = unchecked((byte)(src[j] - ((j & 1) == 0 ? 0xB2 : 0xB0)));
    }

    private static bool TryDecodeSafeRecordName(ReadOnlySpan<byte> bytes, out string normalized)
    {
        normalized = string.Empty;
        try
        {
            string raw = Sjis.GetString(bytes);
            if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl))
                return false;
            normalized = XuseSupport.NormalizeSafePath(raw);
            return true;
        }
        catch (Exception e) when (BadInput(e))
        {
            return false;
        }
    }

    internal static byte[] DecompressLzss(byte[] src, int unpackedLength, CancellationToken ct)
    {
        Require(unpackedLength >= 0, "Invalid negative unpacked size.");
        byte[] output = new byte[unpackedLength];
        if (unpackedLength == 0)
        {
            Require(src.Length == 0, "Unexpected trailing bytes in empty LittlePrincess LZSS stream.");
            return output;
        }

        byte[] ring = new byte[RingSize];
        int ringPos = InitialRingPos;
        int si = 0;
        int di = 0;
        int flags = 0;
        int bits = 0;
        int iterations = 0;

        while (di < unpackedLength)
        {
            if ((iterations++ & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            if (bits == 0)
            {
                Require(si < src.Length, "Truncated LittlePrincess LZSS flag byte.");
                flags = src[si++];
                bits = 8;
            }
            if ((flags & 1) != 0)
            {
                Require(si < src.Length, "Truncated LittlePrincess LZSS literal byte.");
                byte b = src[si++];
                output[di++] = b;
                ring[ringPos] = b;
                ringPos = (ringPos + 1) & RingMask;
            }
            else
            {
                Require(si + 2 <= src.Length, "Truncated LittlePrincess LZSS back-reference.");
                byte lo = src[si++];
                byte hi = src[si++];
                int refPos = lo | ((hi & 0xF0) << 4);
                int length = (hi & 0x0F) + 3;
                for (int k = 0; k < length && di < unpackedLength; k++)
                {
                    byte b = ring[refPos];
                    refPos = (refPos + 1) & RingMask;
                    output[di++] = b;
                    ring[ringPos] = b;
                    ringPos = (ringPos + 1) & RingMask;
                }
            }
            flags >>= 1;
            bits--;
        }

        Require(di == unpackedLength, "Truncated LittlePrincess LZSS output.");
        Require(si == src.Length, "Trailing bytes in LittlePrincess LZSS stream.");
        return output;
    }
}

/// <summary>
/// Marron Lump.cpn / Lump.dat archive reader (entire index and payload XORed with 0x61).
/// Index syntax after XOR 0x61: "\0@&lt;datName&gt;#&lt;path&gt;$&lt;offset&gt;*&lt;size&gt;+#...".
/// Verified against 秋桜の空に (2,370 entries, 0 errors).
/// </summary>
public sealed class MarronLumpArchiveFormat()
    : ClassicFormat("archive.marron.lump", "Marron Lump", "Marron", ".cpn", ".dat"), IArchiveFormat
{
    private const byte XorKey = 0x61;
    private static readonly byte[] XorKeyArray = [XorKey];
    private static ReadOnlySpan<byte> LumpDatSignature => [0x0D, 0x0A, 0x0D, 0x0A, 0x2F, 0x2F, 0x81, 0x40];

    private sealed record LumpEntry(string Path, long Offset, long Size);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        string ext = Path.GetExtension(name);
        if (string.Equals(ext, ".cpn", StringComparison.OrdinalIgnoreCase))
        {
            if (limits.MaxProbeBytes < 16 || source.Length < 16)
                return false;
            int probeLen = (int)Math.Min(source.Length, Math.Min(limits.MaxProbeBytes, 128));
            byte[] buf = new byte[probeLen];
            source.ReadExactlyAt(0, buf);
            for (int i = 0; i < buf.Length; i++) buf[i] ^= XorKey;
            if (buf[0] != 0 || buf[1] != (byte)'@')
                return false;
            int hashPos = Array.IndexOf(buf, (byte)'#', 2);
            return hashPos > 2;
        }

        if (string.Equals(ext, ".dat", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(name), "Lump.dat", StringComparison.OrdinalIgnoreCase))
        {
            if (limits.MaxProbeBytes < LumpDatSignature.Length || source.Length < LumpDatSignature.Length)
                return false;
            Span<byte> buf = stackalloc byte[LumpDatSignature.Length];
            source.ReadExactlyAt(0, buf);
            for (int i = 0; i < buf.Length; i++) buf[i] ^= XorKey;
            return buf.SequenceEqual(LumpDatSignature);
        }

        return false;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        IBinarySource? ownedCompanion = null;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Marron Lump header or index.");

            bool openedFromCpn = string.Equals(Path.GetExtension(virtualName), ".cpn", StringComparison.OrdinalIgnoreCase);
            IBinarySource cpnSource;
            IBinarySource datSource;
            if (openedFromCpn)
            {
                cpnSource = source;
                string targetDat = PeekTargetArchiveName(cpnSource, context.Limits);
                if (context.CompanionResolver is null)
                {
                    throw new FormatFailure(DiagnosticCode.IoError,
                        $"打开 Marron .cpn 索引需要同目录封包 {targetDat}，但当前未提供 CompanionResolver。");
                }
                var opened = await context.CompanionResolver.TryOpenCompanionAsync(targetDat, context).ConfigureAwait(false);
                if (!opened.IsSuccess)
                    return opened.MapFailure<IArchiveSession>();
                ownedCompanion = opened.Value;
                datSource = ownedCompanion;
            }
            else
            {
                datSource = source;
                if (context.CompanionResolver is null)
                {
                    throw new FormatFailure(DiagnosticCode.IoError,
                        "打开 Marron Lump.dat 需要同目录索引文件 Lump.cpn，但当前未提供 CompanionResolver。");
                }
                var opened = await context.CompanionResolver.TryOpenCompanionAsync("Lump.cpn", context).ConfigureAwait(false);
                if (!opened.IsSuccess)
                    return opened.MapFailure<IArchiveSession>();
                ownedCompanion = opened.Value;
                cpnSource = ownedCompanion;
            }

            var entries = ParseIndex(cpnSource, datSource.Length, context.Limits, context.CancellationToken);
            Require(entries.Count > 0, "Empty Marron Lump archive.");

            var session = new LumpSession(this, virtualName, source, ownedCompanion, datSource, entries);
            ownedCompanion = null; // Ownership transferred to session.
            return Result<IArchiveSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            if (ownedCompanion is not null) await ownedCompanion.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            if (ownedCompanion is not null) await ownedCompanion.DisposeAsync().ConfigureAwait(false);
            return Failure<IArchiveSession>(e, virtualName);
        }
    }

    private static string PeekTargetArchiveName(IBinarySource cpnSource, ResourceLimits limits)
    {
        int len = (int)Math.Min(cpnSource.Length, Math.Min(limits.MaxIndexBytes, 512));
        Require(len >= 4, "Truncated Marron Lump.cpn header.");
        byte[] buf = new byte[len];
        cpnSource.ReadExactlyAt(0, buf);
        for (int i = 0; i < buf.Length; i++) buf[i] ^= XorKey;
        Require(buf[0] == 0 && buf[1] == (byte)'@', "Invalid Marron Lump.cpn header.");
        int hashPos = Array.IndexOf(buf, (byte)'#', 2);
        Require(hashPos > 2, "Missing archive delimiter in Marron Lump.cpn.");
        string rawName = Sjis.GetString(buf, 2, hashPos - 2);
        Require(rawName.IndexOf('/') < 0 && rawName.IndexOf('\\') < 0, "Invalid companion path in Marron Lump.cpn.");
        return XuseSupport.NormalizeSafePath(rawName);
    }

    private static List<LumpEntry> ParseIndex(
        IBinarySource cpnSource,
        long datLength,
        ResourceLimits limits,
        CancellationToken ct)
    {
        int cpnLen = Size(cpnSource.Length, Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes));
        byte[] data = Bytes(cpnSource, 0, cpnLen, limits.MaxMemoryCacheBytes, ct);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            data[i] ^= XorKey;
        }

        Require(data.Length >= 4 && data[0] == 0 && data[1] == (byte)'@', "Invalid Marron Lump.cpn header.");
        string text = Sjis.GetString(data);
        ReadOnlySpan<char> remaining = text.AsSpan();
        int firstHash = remaining.IndexOf('#');
        Require(firstHash >= 0, "Missing entries in Marron Lump.cpn.");
        ReadOnlySpan<char> headerSpan = remaining[..firstHash];
        Require(headerSpan.Length >= 2, "Invalid Marron Lump.cpn header.");
        ReadOnlySpan<char> targetHeader = headerSpan[2..];
        Require(targetHeader.IndexOf('/') < 0 && targetHeader.IndexOf('\\') < 0, "Invalid target name in Marron Lump.cpn.");
        _ = XuseSupport.NormalizeSafePath(targetHeader.ToString());
        remaining = remaining[(firstHash + 1)..];

        var entries = new List<LumpEntry>();
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long metadataBytes = 0;
        int recordIndex = 0;
        while (!remaining.IsEmpty)
        {
            if ((recordIndex++ & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            int nextHash = remaining.IndexOf('#');
            ReadOnlySpan<char> part;
            if (nextHash < 0)
            {
                part = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }
            else
            {
                part = remaining[..nextHash];
                remaining = remaining[(nextHash + 1)..];
            }

            ReadOnlySpan<char> rec = part.TrimEnd("+\0\r\n");
            if (rec.IsEmpty) continue;

            int dollar = rec.LastIndexOf('$');
            int star = rec.LastIndexOf('*');
            Require(dollar > 0 && star > dollar + 1 && star + 1 < rec.Length, "Malformed Marron Lump.cpn record.");

            Size(entries.Count + 1L, limits.MaxEntryCount);

            ReadOnlySpan<char> rawPathSpan = rec[..dollar];
            if (rawPathSpan.StartsWith("./") || rawPathSpan.StartsWith(".\\"))
                rawPathSpan = rawPathSpan[2..];
            Size(checked(metadataBytes + checked((long)rawPathSpan.Length * 2L)), limits.MaxMetadataBytes);

            string rawPath = rawPathSpan.ToString().Replace('\\', '/');
            string safePath = XuseSupport.DeduplicatePath(XuseSupport.NormalizeSafePath(rawPath), usedPaths, nextSuffix);
            bool okOffset = long.TryParse(rec.Slice(dollar + 1, star - dollar - 1), NumberStyles.None, CultureInfo.InvariantCulture, out long offset);
            bool okSize = long.TryParse(rec[(star + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out long size);
            Require(okOffset && okSize, "Invalid offset or size in Marron Lump.cpn record.");
            Bounds(offset, size, datLength);

            metadataBytes = checked(metadataBytes + checked((long)safePath.Length * 2L));
            Size(metadataBytes, limits.MaxMetadataBytes);
            entries.Add(new LumpEntry(safePath, offset, size));
        }
        return entries;
    }

    private sealed class LumpSession(
        MarronLumpArchiveFormat format,
        string sourceName,
        IBinarySource primarySource,
        IBinarySource? companionSource,
        IBinarySource datSource,
        List<LumpEntry> entries) : IArchiveSession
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
                    new ArchiveEntryId(i),
                    item.Path,
                    item.Path,
                    item.Size,
                    item.Size,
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
                if (item.Size > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "Entry exceeds extraction budget.");
                IBinarySource slice = new OffsetXorBinarySource(datSource.Slice(item.Offset, item.Size), XorKeyArray, 0);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(slice));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                return ValueTask.FromResult(Failure<IBinarySource>(e, sourceName));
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
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (companionSource is not null)
                await companionSource.DisposeAsync().ConfigureAwait(false);
            await primarySource.DisposeAsync().ConfigureAwait(false);
        }
    }
}
