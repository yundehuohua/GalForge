// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// NEJII CDT archive (STRUCTURAL: footer 'RK1\0')
public sealed class NejiiCdtArchiveFormat()
    : ClassicArchive("archive.nejii.cdt", "NEJII CDT", "NEJII", ".cdt", ".pdt", ".vdt", ".ovd")
{
    private const int EntrySize = 0x20;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 12 || l.MaxProbeBytes < 12) return false;
        if (!Magic(s, "RK1\0"u8, s.Length - 12)) return false;
        int count = s.ReadInt32LE(s.Length - 8);
        uint indexOffset = s.ReadUInt32LE(s.Length - 4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return indexOffset < s.Length - 12 && (long)indexOffset + (long)count * EntrySize <= s.Length - 12;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(s.Length - 8), c.Limits.MaxEntryCount);
        long indexOffset = s.ReadUInt32LE(s.Length - 4);
        long indexSize = checked((long)count * EntrySize);
        Bounds(indexOffset, indexSize, s.Length - 12);
        byte[] table = Bytes(s, indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * EntrySize;
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(table.AsSpan(pos, 0x10));
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid CDT entry name.");
            uint size = U32(table, pos + 0x10);
            uint unpackedSize = U32(table, pos + 0x14);
            bool isPacked = I32(table, pos + 0x18) != 0;
            uint offset = U32(table, pos + 0x1C);
            Bounds(offset, size, s.Length);
            items.Add(isPacked
                ? new Item(entryName, offset, size, unpackedSize, ctx =>
                {
                    byte[] packed = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.UnpackLzss(packed, Size(unpackedSize, ctx.Limits.MaxMemoryCacheBytes),
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken, frameFill: 0, initPos: 0xFEE);
                })
                : new Item(entryName, offset, size, unpackedSize));
        }
        return items;
    }
}

// NEJII PCD audio archive (STRUCTURAL)
public sealed class NejiiPcdArchiveFormat()
    : ClassicArchive("archive.nejii.pcd", "NEJII PCD Audio", "NEJII", ".pcd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x30 || l.MaxProbeBytes < 0x24) return false;
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        byte[] h = s.ReadBytesAt(0, 0x24);
        string firstName = Wave7Batch1Helper.DecodeSjisOrLenient(h.AsSpan(0, 0x10));
        if (!Wave7Batch1Helper.IsCleanName(firstName)) return false;
        int channels = U16(h, 0x12);
        if (channels is not (1 or 2)) return false;
        uint rate = U32(h, 0x14);
        uint avgBps = U32(h, 0x18);
        uint blockAlign = (uint)U16(h, 0x1C);
        int bitsPerSample = U16(h, 0x1E);
        if (rate is 0 or > 384000) return false;
        if (bitsPerSample is not (8 or 16)) return false;
        if (blockAlign == 0 || blockAlign != (uint)(channels * (bitsPerSample / 8))) return false;
        if ((ulong)blockAlign * rate != avgBps) return false;
        uint dataLen = U32(h, 0x20);
        return 0x24L + dataLen <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        var items = new List<Item>();
        long offset = 0;
        while (offset < s.Length)
        {
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(offset + 0x24 <= s.Length, "Truncated PCD entry header.");
            byte[] entryHdr = s.ReadBytesAt(offset, 0x20);
            string entryName = Wave7Batch1Helper.DecodeSjisOrLenient(entryHdr.AsSpan(0, 0x10));
            Require(Wave7Batch1Helper.IsCleanName(entryName), "Invalid PCD entry name.");
            byte[] waveFmt = entryHdr.AsSpan(0x10, 0x10).ToArray();
            long dataOffset = offset + 0x20;
            uint rawLen = s.ReadUInt32LE(dataOffset);
            long entrySize = checked((long)rawLen + 4);
            Bounds(dataOffset, entrySize, s.Length);
            long unpackedSize = checked(40L + entrySize);
            items.Add(new Item(entryName, dataOffset, entrySize, unpackedSize, ctx =>
            {
                int total = Size(unpackedSize, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
                byte[] wav = new byte[total];
                "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(entrySize + 0x20)));
                "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 0x10);
                waveFmt.CopyTo(wav.AsSpan(20, 0x10));
                "data"u8.CopyTo(wav.AsSpan(36, 4));
                byte[] pcm = Bytes(s, dataOffset, entrySize, ctx.Limits.MaxExtractionBytes, ctx.CancellationToken);
                pcm.CopyTo(wav.AsSpan(40));
                return wav;
            }));
            offset = dataOffset + entrySize;
        }
        return items;
    }
}
