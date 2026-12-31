// Format references (MIT): GARbro-Mod ArcFormats/TanukiSoft/ArcTAC.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TanukiSoftTacArchive()
    : ClassicArchive("archive.tanukisoft.tac", "TanukiSoft TAC", "TanukiSoft", ".tac", ".stx")
{
    private static readonly byte[] IndexKey = "TLibArchiveData"u8.ToArray();

    private static bool TryGetVersion(IBinarySource s, out int version, out long indexOffset)
    {
        version = 0;
        indexOffset = 0;
        if (s.Length < 0x30 || !Magic(s, "TArc"u8)) return false;
        if (Magic(s, "1.00"u8, 4)) { version = 100; indexOffset = 0x24; return true; }
        if (Magic(s, "1.10"u8, 4)) { version = 110; indexOffset = 0x2C; return true; }
        if (Magic(s, "1.20"u8, 4))
        {
            version = 120;
            indexOffset = 0x30L + s.ReadUInt32LE(0x2C);
            return indexOffset < s.Length;
        }
        return false;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x30) return false;
        if (!TryGetVersion(s, out _, out long indexOff)) return false;
        int count = s.ReadInt32LE(0x14);
        int bucketCount = s.ReadInt32LE(0x18);
        uint indexSize = s.ReadUInt32LE(0x1C);
        return count > 0 && count <= l.MaxEntryCount &&
               bucketCount >= 0 && bucketCount <= l.MaxEntryCount &&
               indexSize >= 8 && indexSize <= l.MaxIndexBytes &&
               indexOff + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryGetVersion(s, out _, out long indexOff), "Invalid TAC header.");
        int count = Size(s.ReadInt32LE(0x14), c.Limits.MaxEntryCount);
        int bucketCount = Size(s.ReadInt32LE(0x18), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(0x1C), c.Limits.MaxIndexBytes);
        uint arcSeed = s.ReadUInt32LE(0x20);
        long baseOffset = checked(indexOff + indexSize);
        Bounds(indexOff, indexSize, s.Length);

        byte[] packedIndex = Bytes(s, indexOff, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        var bf = MinoriPazArchiveFormat.CreateLittleEndianBlowfish(IndexKey, forEncryption: false);
        int alignedIdx = packedIndex.Length & ~7;
        if (alignedIdx > 0)
        {
            byte[] block = packedIndex.AsSpan(0, alignedIdx).ToArray();
            MinoriPazArchiveFormat.DecryptBlowfishLe(bf, block);
            Buffer.BlockCopy(block, 0, packedIndex, 0, alignedIdx);
        }
        byte[] index = Wave7Batch4Helper.UnpackZlibBounded(packedIndex, c.Limits.MaxIndexBytes, c.CancellationToken);
        long needed = checked((long)bucketCount * 8 + (long)count * 24);
        Require(index.Length >= needed, "Truncated TAC index.");

        var buckets = new (ushort Hash, ushort Count, int Index)[bucketCount];
        int p = 0;
        for (int i = 0; i < bucketCount; i++)
        {
            buckets[i] = ((ushort)U16(index, p), (ushort)U16(index, p + 2), I32(index, p + 4));
            p += 8;
        }

        var hashes = new ulong[count];
        var isPacked = new bool[count];
        var unpacked = new uint[count];
        var offsets = new long[count];
        var sizes = new uint[count];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            hashes[i] = BinaryPrimitives.ReadUInt64LittleEndian(index.AsSpan(p, 8));
            isPacked[i] = I32(index, p + 8) != 0;
            unpacked[i] = U32(index, p + 12);
            offsets[i] = checked(baseOffset + U32(index, p + 16));
            sizes[i] = U32(index, p + 20);
            Bounds(offsets[i], sizes[i], s.Length);
            p += 24;
        }

        var nameMap = BuildFileNameMap(Key(c, "tanuki_names"), arcSeed);
        var items = new Item[count];
        byte[] probe8 = new byte[8];

        foreach (var (bHash, bCount, bIdx) in buckets)
        {
            for (int i = 0; i < bCount; i++)
            {
                int idx = bIdx + i;
                Require(idx >= 0 && idx < count, "TAC bucket index out of range.");
                ulong fullHash = (hashes[idx] << 16) | bHash;
                hashes[idx] = fullHash;

                bool known = nameMap.TryGetValue(fullHash, out string? resolved) &&
                             Wave6Batch4Helper.TryNormalizeRelativePath(resolved, out _);
                string entryName = known ? resolved!.Replace('\\', '/') : $"{fullHash:X16}";
                bool packed = isPacked[idx];
                long off = offsets[idx];
                uint size = sizes[idx];
                uint unp = unpacked[idx];

                if (packed)
                {
                    items[idx] = new Item(entryName, off, size, unp, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] raw = Bytes(s, off, size, max, ctx.CancellationToken);
                        return Wave7Batch4Helper.UnpackZlibBounded(raw, max, ctx.CancellationToken);
                    });
                    continue;
                }

                byte[] entryKey = Encoding.ASCII.GetBytes($"{fullHash}_tlib_secure_");
                string ext = Path.GetExtension(entryName);
                bool isImage = false;
                if (!known && size >= 8)
                {
                    s.ReadExactlyAt(off, probe8);
                    var entryBf = MinoriPazArchiveFormat.CreateLittleEndianBlowfish(entryKey, forEncryption: false);
                    MinoriPazArchiveFormat.DecryptBlowfishLe(entryBf, probe8);
                    string detected = Wave2.DetectExt(probe8);
                    if (detected != ".bin")
                    {
                        entryName += detected;
                        ext = detected;
                        isImage = detected is ".png" or ".jpg" or ".bmp" or ".gif" or ".dds" or ".webp" or ".mng";
                    }
                }
                else
                {
                    isImage = ext.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".dds" or ".webp" or ".tga";
                }
                uint encSize = isImage && !ext.Equals(".af", StringComparison.OrdinalIgnoreCase)
                    ? Math.Min(10240u, size)
                    : size;

                items[idx] = new Item(entryName, off, size, unp, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, off, size, max, ctx.CancellationToken);
                    int decLen = (int)(encSize & ~7u);
                    if (decLen > 0)
                    {
                        byte[] chunk = data.AsSpan(0, decLen).ToArray();
                        var entryBf = MinoriPazArchiveFormat.CreateLittleEndianBlowfish(entryKey, forEncryption: false);
                        MinoriPazArchiveFormat.DecryptBlowfishLe(entryBf, chunk);
                        Buffer.BlockCopy(chunk, 0, data, 0, decLen);
                    }
                    return data;
                });
            }
        }

        // Handle any entries not referenced by a bucket.
        for (int i = 0; i < count; i++)
        {
            items[i] ??= new Item($"{hashes[i]:X16}", offsets[i], sizes[i], unpacked[i]);
        }
        return items;
    }

    internal static ulong HashFromAsciiString(string s, uint seed)
    {
        ulong hash = 0;
        for (int i = 0; i < s.Length; i++)
            hash = unchecked((uint)char.ToUpperInvariant(s[i]) + 0x19919u * hash + seed);
        return hash;
    }

    private static Dictionary<ulong, string> BuildFileNameMap(string? rawList, uint seed)
    {
        var map = new Dictionary<ulong, string>();
        if (string.IsNullOrWhiteSpace(rawList)) return map;
        foreach (string line in rawList.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            map[HashFromAsciiString(line, seed)] = line;
        return map;
    }
}
