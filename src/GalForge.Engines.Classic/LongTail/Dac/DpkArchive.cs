// Format references (MIT): GARbro-Mod ArcFormats/Dac/ArcDPK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class DacDpkArchive()
    : ClassicArchive("archive.dac.dpk", "DAC DPK Archive", "DAC", ".dpk")
{
    private const uint DpkMagic = 0x004B5044u; // "DPK\0"
    private static readonly (uint Key1, uint Key2) DefaultKeys = (65432u, 1139247708u);

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [DpkMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 16 || s.ReadUInt32LE(0) != DpkMagic) return false;
        byte[] hdr = s.ReadBytesAt(8, 8);
        byte last = hdr[7];
        for (int i = 0; i < 8; i++) hdr[i] ^= unchecked((byte)(i - 8));
        int dataOffset = I32(hdr, 0);
        if (dataOffset <= 16 || dataOffset >= s.Length) return false;
        int indexLen = dataOffset - 16;
        if (indexLen < 4 || indexLen > l.MaxIndexBytes) return false;
        byte[] firstWord = s.ReadBytesAt(16, 4);
        DecryptIndex(firstWord, 16, 4, last);
        int count = I32(firstWord, 0);
        return count > 0 && count <= l.MaxEntryCount && 4L + (long)count * 4L <= indexLen;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 8, 8, 8);
        byte last = hdr[7];
        for (int i = 0; i < 8; i++) hdr[i] ^= unchecked((byte)(i - 8));
        int dataOffset = I32(hdr, 0);
        Require(dataOffset > 16 && dataOffset < s.Length, "Invalid DPK data offset.");
        int indexLen = Size(dataOffset - 16, c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, 16, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        DecryptIndex(index, 16, index.Length, last);

        int count = Size(I32(index, 0), c.Limits.MaxEntryCount);
        int baseOffset = checked(4 + count * 4);
        Require(baseOffset <= index.Length, "Truncated DPK offset table.");

        var rawEntries = new List<(string Path, long Offset, uint Size, byte[] NameBytes)>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long entryOffL = (long)baseOffset + I32(index, 4 + i * 4);
            Require(entryOffL >= baseOffset && entryOffL + 0x0C <= index.Length, "Invalid DPK entry offset.");
            int entryOff = (int)entryOffL;
            int nameBegin = entryOff + 0x0C;
            int nameEnd = Array.IndexOf(index, (byte)0, nameBegin);
            if (nameEnd < 0) nameEnd = index.Length;
            if (nameEnd == nameBegin) continue;
            if (index[nameEnd - 1] == (byte)'z') nameEnd--;
            if (nameEnd <= nameBegin) continue;

            string entryName = Sjis.GetString(index, nameBegin, nameEnd - nameBegin);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid DPK entry name.");
            string fileNameOnly = Path.GetFileName(entryName);
            byte[] fileNameBytes = Sjis.GetBytes(fileNameOnly);
            long offset = checked((long)dataOffset + U32(index, entryOff));
            uint size = U32(index, entryOff + 4);
            Bounds(offset, size, s.Length);
            rawEntries.Add((safeName, offset, size, fileNameBytes));
        }
        Require(rawEntries.Count > 0, "Empty DPK archive.");

        var (key1, key2) = SelectKeys(s, rawEntries[0], c);
        var items = new List<Item>(rawEntries.Count);
        foreach (var e in rawEntries)
        {
            uint hash = ComputeNameHash(e.NameBytes, key1, key2, e.Size);
            long capOff = e.Offset;
            uint capSize = e.Size;
            items.Add(new Item(e.Path, capOff, capSize, capSize, ctx =>
            {
                byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                DecryptEntry(data, key1, key2, hash, ctx.CancellationToken);
                return data;
            }));
        }
        return items;
    }

    private (uint Key1, uint Key2) SelectKeys(
        IBinarySource s, (string Path, long Offset, uint Size, byte[] NameBytes) sample, OperationContext c)
    {
        if (Wave7Batch4Helper.TryParseOptionalUInt(Key(c, "dpk_key1"), out uint ek1) &&
            Wave7Batch4Helper.TryParseOptionalUInt(Key(c, "dpk_key2"), out uint ek2))
            return (ek1, ek2);

        var candidates = LoadKnownKeys();
        int probeLen = (int)Math.Min(16, sample.Size);
        if (probeLen >= 4)
        {
            byte[] prefix = Bytes(s, sample.Offset, probeLen, 16);
            foreach (var (k1, k2) in candidates)
            {
                byte[] test = (byte[])prefix.Clone();
                uint hash = ComputeNameHash(sample.NameBytes, k1, k2, sample.Size);
                DecryptEntry(test, k1, k2, hash, c.CancellationToken);
                if (LooksKnownMagic(test))
                    return (k1, k2);
            }
        }
        return candidates.Count > 0 ? candidates[0] : DefaultKeys;
    }

    private static bool LooksKnownMagic(ReadOnlySpan<byte> b) =>
        (b.Length >= 4 && (b[..4].SequenceEqual("DGC\0"u8) || b[..4].SequenceEqual("RIFF"u8) ||
                           b[..4].SequenceEqual("OggS"u8) || b[..4].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]))) ||
        (b.Length >= 2 && b[0] == (byte)'B' && b[1] == (byte)'M');

    private static List<(uint Key1, uint Key2)> LoadKnownKeys()
    {
        var list = new List<(uint, uint)>();
        if (Wave6Schemes.TryGetScheme("DPK", out var scheme) &&
            scheme.TryGetProperty("KnownSchemes", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (TryReadUInt(item, "<Key1>k__BackingField", out uint k1) &&
                    TryReadUInt(item, "<Key2>k__BackingField", out uint k2))
                    list.Add((k1, k2));
            }
        }
        if (list.Count == 0) list.Add(DefaultKeys);
        return list;
    }

    private static bool TryReadUInt(JsonElement obj, string propName, out uint val)
    {
        val = 0;
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Number)
            return false;
        if (el.TryGetUInt32(out val)) return true;
        if (el.TryGetInt64(out long v))
        {
            val = unchecked((uint)v);
            return true;
        }
        return false;
    }

    private static void DecryptIndex(byte[] buf, int baseOffset, int length, byte last)
    {
        for (int i = 0; i < length; i++)
        {
            int key = baseOffset + i + last;
            last = buf[i];
            buf[i] ^= (byte)key;
        }
    }

    private static uint ComputeNameHash(byte[] name, uint key1, uint key2, uint entrySize)
    {
        uint hash = 0;
        for (int i = name.Length - 1; i >= 0; i--)
            hash = unchecked(hash + key1 + key2 * (entrySize + name[i]));
        return hash;
    }

    private static void DecryptEntry(byte[] data, uint key1, uint key2, uint hash, CancellationToken ct)
    {
        uint k = key1;
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte b = (byte)(data[i] ^ (byte)(k + (k >> 8)));
            data[i] = unchecked((byte)(b - (byte)hash));
            k = unchecked(k + key2);
        }
    }
}
