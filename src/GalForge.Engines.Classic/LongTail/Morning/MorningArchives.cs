// Format references (MIT): GARbro-Mod ArcFormats/Morning/ArcPAK.cs & ArcTTD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class MorningPakArchive()
    : LongTailArchive("Morning", "PAK", ".pak")
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> PngIhdr => [0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x58668F8Bu]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x208 || l.MaxProbeBytes < 8) return false;
        if (s.ReadUInt32LE(0) != 0x58668F8Bu) return false;
        uint blockCount = s.ReadUInt32LE(4);
        if (blockCount == 0) return false;
        long indexBytes = (long)blockCount * 0x200L;
        return indexBytes <= l.MaxIndexBytes && 8L + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint blockCount = s.ReadUInt32LE(4);
        long indexBytes = Size((long)blockCount * 0x200L, c.Limits.MaxIndexBytes);
        Bounds(8, indexBytes, s.Length);

        byte[] key = ResolveKey(c, out bool explicitKey);
        byte[] index = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < index.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            index[i] ^= key[i % key.Length];
        }

        long dataFloor = 8L + indexBytes;
        var items = new List<Item>();
        for (uint b = 0; b < blockCount; b++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int blockOffset = (int)(b * 0x200u);
            int count = I32(index, blockOffset);
            if (count < 0 || 4L + (long)count * 12L > 0x200)
                throw explicitKey ? Protected(false, "morning_key") : new InvalidDataException("Invalid Morning PAK block count.");

            int cur = blockOffset + 4;
            for (int j = 0; j < count; j++)
            {
                Size(items.Count + 1L, c.Limits.MaxEntryCount);
                int nameOff = I32(index, cur);
                if (nameOff < 4 + count * 12 || nameOff >= 0x200)
                    throw explicitKey ? Protected(false, "morning_key") : new InvalidDataException("Invalid Morning PAK name offset.");
                string entryName = Name(index.AsSpan(blockOffset + nameOff, 0x200 - nameOff));
                if (string.IsNullOrWhiteSpace(entryName) || entryName.Any(char.IsControl))
                    throw explicitKey ? Protected(false, "morning_key") : new InvalidDataException("Invalid Morning PAK entry name.");

                uint offset = U32(index, cur + 4);
                uint size = U32(index, cur + 8);
                if (offset < dataFloor || (long)offset + size > s.Length)
                    throw explicitKey ? Protected(false, "morning_key") : new InvalidDataException("Morning PAK entry outside container.");

                if (size > 8 && Magic(s, PngIhdr, offset))
                {
                    long capOffset = offset;
                    long capSize = size;
                    items.Add(new Item(entryName, capOffset, capSize, capSize + 8, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        int total = Size(capSize + 8, max);
                        byte[] buf = new byte[total];
                        PngSignature.CopyTo(buf);
                        byte[] body = Bytes(s, capOffset, capSize, max, ctx.CancellationToken);
                        Buffer.BlockCopy(body, 0, buf, 8, body.Length);
                        return buf;
                    }));
                }
                else
                {
                    items.Add(new Item(entryName, offset, size));
                }
                cur += 12;
            }
        }
        return items;
    }

    private byte[] ResolveKey(OperationContext c, out bool explicitKey)
    {
        string? raw = Key(c, "morning_key");
        if (raw is not null)
        {
            explicitKey = true;
            if (Wave6Batch4Helper.TryParseHexBytes(raw, out byte[] hexKey))
                return hexKey;
            try
            {
                byte[] b64 = Convert.FromBase64String(raw.Trim());
                if (b64.Length > 0) return b64;
            }
            catch (FormatException)
            {
                // Fall through to protected error.
            }
            throw Protected(false, "morning_key");
        }
        explicitKey = false;
        byte[]? defaultKey = Wave6Schemes.GetBytesProperty("PAK/MORNING", "DefaultKey");
        if (defaultKey is null || defaultKey.Length == 0)
            throw Protected(true, "morning_key");
        return defaultKey;
    }
}

internal sealed class MorningTtdArchive()
    : LongTailArchive("Morning", "TTD", ".ttd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(".FRC"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 + 0x2C || l.MaxProbeBytes < 0x14) return false;
        if (!Magic(s, ".FRC"u8)) return false;
        int count = s.ReadInt32LE(0x0C);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * 0x2CL;
        if (indexBytes > l.MaxIndexBytes || 0x14L + indexBytes > s.Length) return false;
        if (l.MaxProbeBytes < 0x40) return true;

        uint key = s.ReadUInt32LE(4);
        byte[] first = s.ReadBytesAt(0x14, 0x2C);
        DecryptWords(first, key);
        uint size = U32(first, 0);
        uint offset = U32(first, 4);
        string entryName = Name(first.AsSpan(12, 0x20));
        return !string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl) &&
               offset >= 0x14L + indexBytes && (long)offset + size <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = s.ReadInt32LE(0x0C);
        uint key = s.ReadUInt32LE(4);
        long dataFloor = Table(s, c.Limits, 0x14, count, 0x2C);
        byte[] index = Bytes(s, 0x14, (long)count * 0x2C, c.Limits.MaxIndexBytes, c.CancellationToken);
        DecryptWords(index, key);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x2C;
            uint size = U32(index, p);
            uint offset = U32(index, p + 4);
            string entryName = Name(index.AsSpan(p + 12, 0x20));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid Morning TTD entry name.");
            Require(offset >= dataFloor, "Morning TTD entry overlaps index.");
            Bounds(offset, size, s.Length);

            if (size > 8 && Magic(s, "DSFF"u8, offset))
            {
                long capOffset = offset + 8;
                long capSize = size - 8;
                items.Add(new Item(entryName, offset, size, Decode: ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, capOffset, capSize, max, ctx.CancellationToken);
                    return Wave7Batch1Helper.UnpackLzssToEnd(packed, max, ctx.CancellationToken, frameFill: 0, initPos: 0xFF0);
                }));
            }
            else
            {
                items.Add(new Item(entryName, offset, size));
            }
        }
        return items;
    }

    private static void DecryptWords(byte[] data, uint key)
    {
        for (int i = 0; i + 4 <= data.Length; i += 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4)) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i, 4), v);
        }
    }
}
