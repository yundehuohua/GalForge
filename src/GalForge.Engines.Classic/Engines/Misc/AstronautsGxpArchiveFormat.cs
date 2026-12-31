// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Astronauts GXP
public sealed class AstronautsGxpArchiveFormat() : ClassicArchive("archive.astronauts.gxp", "Astronauts GXP", "Astronauts", ".gxp")
{
    private static readonly byte[] KnownKey =
    [
        0x40, 0x21, 0x28, 0x38, 0xA6, 0x6E, 0x43, 0xA5, 0x40, 0x21, 0x28, 0x38, 0xA6, 0x43, 0xA5, 0x64,
        0x3E, 0x65, 0x24, 0x20, 0x46, 0x6E, 0x74
    ];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GXP\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x20 || !Magic(s, "GXP\0"u8)) return false;
        int count = s.ReadInt32LE(0x18);
        return count > 0 && count <= l.MaxEntryCount;
    }

    private static void Decrypt(byte[] data, byte[]? arcNameKey)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte k = unchecked((byte)(i ^ KnownKey[i % KnownKey.Length]));
            if (arcNameKey is { Length: > 0 })
                k ^= arcNameKey[i % arcNameKey.Length];
            data[i] ^= k;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        if (TryReadIndex(s, c, null, out var items)) return items;
        byte[] nameKey = Encoding.ASCII.GetBytes(Path.GetFileName(name));
        Require(nameKey.Length > 0 && TryReadIndex(s, c, nameKey, out items), "Invalid GXP index or key.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, OperationContext c, byte[]? arcNameKey, out List<Item> items)
    {
        items = [];
        try
        {
            int count = Size(s.ReadInt32LE(0x18), c.Limits.MaxEntryCount);
            long baseOff = Wave2.I64At(s, 0x28);
            if (baseOff < 0x30 || baseOff > s.Length) return false;
            uint entryKey = KnownKey[0] | ((uint)(1 ^ KnownKey[1]) << 8) | ((uint)(2 ^ KnownKey[2]) << 16) | ((uint)(3 ^ KnownKey[3]) << 24);
            if (arcNameKey is { Length: > 0 })
            {
                uint nameWord = (uint)(arcNameKey[0]
                    | (arcNameKey[1 % arcNameKey.Length] << 8)
                    | (arcNameKey[2 % arcNameKey.Length] << 16)
                    | (arcNameKey[3 % arcNameKey.Length] << 24));
                entryKey ^= nameWord;
            }
            long pos = 0x30;
            for (int i = 0; i < count; i++)
            {
                if (pos + 4 > s.Length) return false;
                uint entryLen = s.ReadUInt32LE(pos) ^ entryKey;
                if (entryLen < 0x20 || entryLen > 0x1000 || pos + entryLen > s.Length) return false;
                byte[] buf = Bytes(s, pos, entryLen, 0x1000);
                Decrypt(buf, arcNameKey);
                int nameByteLen = checked(I32(buf, 0xC) * 2);
                if (nameByteLen <= 0 || 0x20 + nameByteLen > buf.Length) return false;
                string entryName = Wide.GetString(buf, 0x20, nameByteLen);
                if (!Wave5Shared.IsCleanRelativeName(entryName)) return false;
                long off = checked(baseOff + Wave2.I64(buf, 0x18));
                long size = U32(buf, 4);
                if (off < 0 || size < 0 || off + size > s.Length) return false;
                byte[]? capturedKey = arcNameKey;
                items.Add(new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    Decrypt(data, capturedKey);
                    return data;
                }));
                pos += entryLen;
            }
            return items.Count > 0;
        }
        catch (Exception ex) when (BadInput(ex))
        {
            return false;
        }
    }
}
