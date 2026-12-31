// Format references (MIT): GARbro-Mod ArcFormats/VnEngine/ArcAXR.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class VnEngineAxrArchive()
    : ClassicArchive("archive.vnengine.axr", "GEM/vnengine AXR", "VnEngine", ".axr")
{
    private const uint AxrMagic = 0x65525841u; // "AXRe"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [AxrMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x18 || l.MaxProbeBytes < 0x10 || s.ReadUInt32LE(0) != AxrMagic) return false;
        return TryParseHeader(s, l, out _, out _);
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out uint key, out uint indexSize)
    {
        key = indexSize = 0;
        byte[] hdr = s.ReadBytesAt(0, 0x10);
        byte checksum = hdr[4];
        for (int i = 1; i < 8; i++)
            checksum ^= Wave2.RotR8(hdr[4 + i], i);

        uint t = MutateKey(MutateKey(U32(hdr, 8) ^ U32(hdr, 0)));
        key = U32(hdr, 4);
        indexSize = t ^ key;
        uint storedChecksum = U32(hdr, 12) ^ MutateKey(t);
        if (indexSize < 8 || checksum != storedChecksum) return false;
        return indexSize <= l.MaxIndexBytes && 0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out uint key, out uint indexSize), "Invalid AXR header.");
        int alignedLen = Size(((long)indexSize + 4L) & ~3L, c.Limits.MaxIndexBytes + 4);
        byte[] index = new byte[alignedLen];
        s.ReadExactlyAt(0x10, index.AsSpan(0, (int)indexSize));
        Decrypt(index, indexSize, index.Length);
        index[indexSize] = 0;

        byte[] keyTable = new byte[0x400];
        Decrypt(keyTable, key, keyTable.Length);

        var items = new List<Item>();
        int pos = 0;
        while (pos + 8 < (int)indexSize)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long offset = U32(index, pos);
            uint size = U32(index, pos + 4);
            pos += 8;
            int nameEnd = Array.IndexOf<byte>(index, 0, pos);
            if (nameEnd < 0) break;
            int nameLen = nameEnd - pos;
            if (nameLen == 0) break;
            string entryName = Sjis.GetString(index, pos, nameLen);
            Require(Wave7Batch1Helper.IsStrictFileName(entryName), "Invalid AXR entry name.");
            Bounds(offset, size, s.Length);
            items.Add(new Item(entryName, offset, size, size, ctx =>
            {
                byte[] data = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                for (int i = 0; i < data.Length; i++)
                {
                    if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[i] ^= keyTable[i & 0x3FF];
                }
                return data;
            }));
            Size(items.Count, c.Limits.MaxEntryCount);
            pos += (nameLen + 4) & -4;
        }
        Require(items.Count > 0, "Empty AXR archive.");
        return items;
    }

    private static uint MutateKey(uint key)
    {
        key ^= (key & 0xFFF) << 17;
        return ~(key ^ ((key << 18) | (key >> 15)));
    }

    private static void Decrypt(byte[] data, uint key, int byteCount)
    {
        int words = byteCount / 4;
        for (int i = 0; i < words; i++)
        {
            int p = i * 4;
            key = MutateKey(key);
            uint v = U32(data, p) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), v);
            key = unchecked(key + v);
        }
    }
}
