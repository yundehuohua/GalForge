namespace GalForge.Engines.Classic;

/// <summary>
/// Archive reader for 9planets Adv.exe v1.0.0.1 DAT packages (SJCHSV1.1, CLOVER, KoiQ, Chokotto Vampire, etc.).
/// Each file stores a game-specific prefix before "ARCHIVE\0" at baseOffset; the entire stream from baseOffset
/// onward is XOR-encrypted with an 8-byte key recovered from the two zero DWORDs at baseOffset + 0x18..0x20.
/// </summary>
public sealed class NinePlanetsDatArchiveFormat()
    : ClassicArchive("archive.nineplanets.dat", "9planets DAT", "9planets", ".dat")
{
    private const int MinPrefixLength = 8;
    private const int HeaderSize = 0x24;
    private const int EntrySize = 0x114;
    private const int MaxBaseOffsetScan = 256;
    private const int NameFieldOffset = 1;
    private const int NameFieldLength = 0x103;
    private const int MinProbeNeeded = MinPrefixLength + HeaderSize;

    private static ReadOnlySpan<byte> ArchiveMagic => "ARCHIVE\0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        Extension(name) && TryFindHeader(source, limits, out _, out _, out _, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        var ct = context.CancellationToken;
        var limits = context.Limits;
        ct.ThrowIfCancellationRequested();

        Require(
            TryFindHeader(source, limits, out int baseOffset, out uint indexRelOffset, out uint entryCount, out byte[] key),
            "Invalid 9planets DAT header.");

        Size(entryCount, limits.MaxEntryCount);
        long dataStart = checked((long)baseOffset + HeaderSize);
        long idxPos = checked((long)baseOffset + indexRelOffset);
        long tableBytes = checked((long)entryCount * EntrySize);
        Size(tableBytes, limits.MaxIndexBytes);
        Size(EntrySize, limits.MaxMemoryCacheBytes);
        Require(idxPos >= dataStart && checked(idxPos + tableBytes) == source.Length, "Invalid 9planets DAT index bounds.");

        int batchEntries = (int)Math.Max(1, Math.Min(entryCount, Math.Min(limits.MaxMemoryCacheBytes, 65536) / EntrySize));
        byte[] batchBuf = new byte[batchEntries * EntrySize];
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Item>((int)entryCount);
        long totalMetadataBytes = 0;

        uint processed = 0;
        while (processed < entryCount)
        {
            ct.ThrowIfCancellationRequested();
            int countHere = (int)Math.Min(batchEntries, entryCount - processed);
            int bytesHere = countHere * EntrySize;
            long batchFilePos = checked(idxPos + (long)processed * EntrySize);
            source.ReadExactlyAt(batchFilePos, batchBuf.AsSpan(0, bytesHere));

            int keyPos = (int)((batchFilePos - baseOffset) & 7L);
            for (int j = 0; j < bytesHere; j++)
            {
                batchBuf[j] ^= key[keyPos];
                keyPos = (keyPos + 1) & 7;
            }

            for (int e = 0; e < countHere; e++)
            {
                ct.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> rec = batchBuf.AsSpan(e * EntrySize, EntrySize);
                Require(rec[0] == 0, "Invalid 9planets DAT entry prefix byte.");

                ReadOnlySpan<byte> nameField = rec.Slice(NameFieldOffset, NameFieldLength);
                int nul = nameField.IndexOf((byte)0);
                Require(nul > 0, "Missing or empty 9planets DAT entry filename.");
                string rawName = Sjis.GetString(nameField[..nul]);

                uint flags = U32(rec, 0x104);
                uint relOff = U32(rec, 0x108);
                uint size = U32(rec, 0x10C);
                uint reserved = U32(rec, 0x110);
                Require(flags == 0, "Unsupported 9planets DAT entry flags.");
                Require(reserved == 0, "Unsupported 9planets DAT entry reserved field.");

                long absOff = checked((long)baseOffset + relOff);
                Require(absOff >= dataStart, "9planets DAT entry offset overlaps header.");
                Bounds(absOff, size, idxPos);

                string safePath = XuseSupport.DeduplicatePath(XuseSupport.NormalizeSafePath(rawName), usedPaths, nextSuffix);
                totalMetadataBytes = checked(totalMetadataBytes + checked((long)safePath.Length * 2L));
                Size(totalMetadataBytes, limits.MaxMetadataBytes);

                long capturedOff = absOff;
                long capturedSize = size;
                long capturedKeyBase = absOff - baseOffset;
                items.Add(new Item(
                    safePath,
                    capturedOff,
                    capturedSize,
                    capturedSize,
                    OpenSource: _ => new OffsetXorBinarySource(source.Slice(capturedOff, capturedSize), key, capturedKeyBase)));
            }

            processed += (uint)countHere;
        }

        return items;
    }

    private static bool TryFindHeader(
        IBinarySource source,
        ResourceLimits limits,
        out int baseOffset,
        out uint indexRelOffset,
        out uint entryCount,
        out byte[] key)
    {
        baseOffset = 0;
        indexRelOffset = 0;
        entryCount = 0;
        key = [];

        long maxRead = Math.Min(source.Length, Math.Min(limits.MaxProbeBytes, MaxBaseOffsetScan));
        if (maxRead < MinProbeNeeded)
            return false;

        int probeLen = (int)maxRead;
        Span<byte> buffer = stackalloc byte[probeLen];
        source.ReadExactlyAt(0, buffer);

        int lastBase = probeLen - HeaderSize;
        for (int b = MinPrefixLength; b <= lastBase; b++)
        {
            ReadOnlySpan<byte> candidateKey = buffer.Slice(b + 0x18, 8);
            bool magicMatch = true;
            for (int j = 0; j < 8; j++)
            {
                if ((byte)(buffer[b + j] ^ candidateKey[j]) != ArchiveMagic[j])
                {
                    magicMatch = false;
                    break;
                }
            }
            if (!magicMatch)
                continue;

            if (ReadXorU32(buffer, b, candidateKey, 0x08) != 0) continue;
            if (ReadXorU32(buffer, b, candidateKey, 0x0C) != HeaderSize) continue;
            if (ReadXorU32(buffer, b, candidateKey, 0x14) != EntrySize) continue;

            uint idxRel = ReadXorU32(buffer, b, candidateKey, 0x10);
            uint count = ReadXorU32(buffer, b, candidateKey, 0x20);
            if (idxRel < HeaderSize || count == 0 || count > int.MaxValue)
                continue;

            long idxPos = (long)b + idxRel;
            if (idxPos > source.Length)
                continue;

            long remaining = source.Length - idxPos;
            if (remaining % EntrySize != 0 || remaining / EntrySize != count)
                continue;

            baseOffset = b;
            indexRelOffset = idxRel;
            entryCount = count;
            key = candidateKey.ToArray();
            return true;
        }

        return false;
    }

    private static uint ReadXorU32(ReadOnlySpan<byte> buffer, int baseOffset, ReadOnlySpan<byte> key, int relOffset)
    {
        int p = baseOffset + relOffset;
        return (uint)(buffer[p] ^ key[relOffset & 7]) |
               ((uint)(buffer[p + 1] ^ key[(relOffset + 1) & 7]) << 8) |
               ((uint)(buffer[p + 2] ^ key[(relOffset + 2) & 7]) << 16) |
               ((uint)(buffer[p + 3] ^ key[(relOffset + 3) & 7]) << 24);
    }
}
