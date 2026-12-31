// Format references (MIT): GARbro-Mod ArcFormats/Aims/ArcPACK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class AimsPackArchive()
    : ClassicArchive("archive.aims.pack", "AIMS PACK Archive", "Aims", ".p", ".mus", ".pac")
{
    private const int EntrySize = 0x50;

    private static readonly byte[] DefaultKey =
    [
        0x7D, 0x73, 0xF6, 0xE4, 0xF5, 0x81, 0x5F, 0x7C, 0x78, 0x30, 0xC2, 0x36, 0xEA, 0x3E, 0x8A, 0x76,
        0xF7, 0xE0, 0x48, 0xB5, 0x85, 0xD7, 0x77, 0x49, 0x4C, 0x3D, 0xF5, 0x0C, 0xBB, 0xFB, 0x2E, 0x44,
        0xFE, 0x25, 0xB7, 0xEB, 0xC7, 0xD9, 0x33, 0xAB, 0xA8, 0x2C, 0x64, 0xE8, 0xF0, 0xBD, 0xEB, 0x8D,
        0x9D, 0x1D, 0xA2, 0xFC, 0x59, 0x09, 0xAA, 0xA4,
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 8 + EntrySize || l.MaxProbeBytes < 8 + EntrySize) return false;
        if (!Magic(s, "PACK"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * EntrySize;
        long indexEnd = 8L + indexBytes;
        if (indexBytes > l.MaxIndexBytes || indexEnd > s.Length) return false;

        byte[] first = s.ReadBytesAt(8, EntrySize);
        string firstName = Wave7Batch4Helper.ReadCString(first.AsSpan(0, 0x40));
        if (!Wave7Batch1Helper.IsStrictFileName(firstName)) return false;
        long off = U32(first, 0x48);
        long size = U32(first, 0x4C);
        return off >= indexEnd && off + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * EntrySize, c.Limits.MaxIndexBytes);
        long indexEnd = checked(8L + indexBytes);
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        string? keyOpt = Key(c, "aims_key");
        bool disableCipher = string.Equals(keyOpt, "none", StringComparison.OrdinalIgnoreCase);
        byte[] cipherKey = DefaultKey;
        if (!disableCipher && !string.IsNullOrWhiteSpace(keyOpt))
        {
            if (Wave6Batch4Helper.TryParseHexBytes(keyOpt, out byte[] hex))
                cipherKey = hex;
            else
                cipherKey = Encoding.ASCII.GetBytes(keyOpt.Trim());
        }

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * EntrySize;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x40));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName), "Invalid AIMS PACK entry name.");
            long offset = U32(table, p + 0x48);
            uint size = U32(table, p + 0x4C);
            Require(offset >= indexEnd, "Invalid AIMS PACK entry offset.");
            Bounds(offset, size, s.Length);

            bool hasLzss = size >= 8 && Magic(s, "LZSS"u8, offset);
            if (!hasLzss)
            {
                items.Add(new Item(safeName, offset, size, size));
                continue;
            }

            long unpacked = s.ReadUInt32LE(offset + 4);
            byte[] capturedKey = cipherKey;
            items.Add(new Item(safeName, offset, size, unpacked, ctx =>
            {
                int outLen = Size(unpacked, Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes));
                byte[] payload = Bytes(s, offset + 8, size - 8, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                if (disableCipher)
                    return Wave2.Lzss(payload, outLen, 0, 0xFF0, ctx.CancellationToken);

                var bf = new KifBlowfish(capturedKey);
                bf.Decrypt(payload);
                return outLen <= payload.Length ? payload[..outLen] : payload;
            }));
        }
        return items;
    }
}
