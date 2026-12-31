// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// PVNS PBZ1 archive (MAGIC, scheme tag "PBZ")
public sealed class PvnsPbzArchiveFormat()
    : ClassicArchive("archive.cmvs.pbz", "PVNS PBZ1", "CMVS", ".pbz")
{
    private readonly record struct Scheme(byte[] ArcKey, byte[] ScriptKey);

    private static readonly Wave6Schemes.SchemeCache<Scheme[]> Schemes = Wave6Schemes.CreateCache(LoadSchemes);

    private static Scheme[] LoadSchemes()
    {
        if (!Wave6Schemes.TryGetScheme("PBZ", out var el) ||
            !el.TryGetProperty("KnownSchemes", out var map) ||
            map.ValueKind != JsonValueKind.Object)
            return [];
        var list = new List<Scheme>();
        foreach (var prop in map.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            byte[]? arcKey = prop.Value.TryGetProperty("ArcKey", out var ak) ? Wave6Schemes.DecodeBase64(ak) : null;
            byte[]? scrKey = prop.Value.TryGetProperty("ScriptKey", out var sk) ? Wave6Schemes.DecodeBase64(sk) : null;
            if (arcKey is { Length: > 0 } && scrKey is { Length: > 0 })
                list.Add(new(arcKey, scrKey));
        }
        return [.. list];
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PBZ1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x29 || l.MaxProbeBytes < 0x10 || !Magic(s, "PBZ1"u8)) return false;
        int count = s.ReadInt32LE(4);
        long indexSize = s.ReadUInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount &&
               indexSize >= (long)count * 0x19 && indexSize <= l.MaxIndexBytes &&
               0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int indexSize = Size(s.ReadUInt32LE(8), c.Limits.MaxIndexBytes);
        byte[] encIndex = Bytes(s, 0x10, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        long baseOffset = 0x10L + indexSize;

        var candidates = new List<Scheme>();
        string? customArcHex = Key(c, "pbz_arc_key");
        string? customScrHex = Key(c, "pbz_script_key");
        if (!string.IsNullOrWhiteSpace(customArcHex))
        {
            byte[] ak = Convert.FromHexString(customArcHex.Trim());
            byte[] sk = !string.IsNullOrWhiteSpace(customScrHex) ? Convert.FromHexString(customScrHex.Trim()) : [];
            if (ak.Length > 0) candidates.Add(new(ak, sk));
        }
        candidates.AddRange(Schemes.Value);
        if (candidates.Count == 0)
            throw Protected(true, "pbz_arc_key", "pbz_script_key");

        foreach (var scheme in candidates)
        {
            byte[] index = (byte[])encIndex.Clone();
            Decrypt(index, scheme.ArcKey);
            if (TryParseIndex(index, count, baseOffset, s.Length, out var entries))
            {
                var list = new List<Item>(entries.Count);
                foreach (var e in entries)
                {
                    string entryName = e.Name;
                    long capOff = e.Offset, capSize = e.Size;
                    bool isScript = entryName.EndsWith(".scr", StringComparison.OrdinalIgnoreCase);
                    byte[] arcKey = scheme.ArcKey, scrKey = scheme.ScriptKey;
                    list.Add(new(entryName, capOff, capSize, null, ctx =>
                    {
                        byte[] data = Bytes(s, capOff, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Decrypt(data, arcKey);
                        if (isScript && data.Length > 20 && data.AsSpan(0, 4).SequenceEqual("PSRA"u8))
                        {
                            Require(scrKey.Length > 0, "Missing PBZ script key.");
                            data = DecryptScript(data, scrKey, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        }
                        return data;
                    }));
                }
                return list;
            }
        }
        throw Protected(false, "pbz_arc_key", "pbz_script_key");
    }

    private static bool TryParseIndex(byte[] index, int count, long baseOffset, long fileLength,
        out List<(string Name, long Offset, long Size)> entries)
    {
        entries = new List<(string, long, long)>(count);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            if (p + 0x18 > index.Length) return false;
            int entrySize = I32(index, p);
            if (entrySize <= 0x18 || p + entrySize > index.Length) return false;
            string entryName = Wave6Batch1Helper.DecodeSjisOrLenient(index.AsSpan(p + 0x18, entrySize - 0x18));
            if (!Wave6Batch1Helper.IsCleanName(entryName)) return false;
            long size = U32(index, p + 4);
            long off = checked(baseOffset + U32(index, p + 8));
            if (off < 0 || size < 0 || off + size > fileLength) return false;
            entries.Add((entryName, off, size));
            p += entrySize;
        }
        return p == index.Length && entries.Count > 0;
    }

    private static void Decrypt(byte[] data, byte[] key)
    {
        if (key.Length == 0) return;
        for (int i = 0; i < data.Length; i++)
            data[i] = unchecked((byte)((data[i] ^ key[i % key.Length]) + 0x80));
    }

    private static byte[] DecryptScript(byte[] data, byte[] key, long maxBytes, CancellationToken ct)
    {
        for (int i = 4; i < 0x14; i++)
            data[i] = unchecked((byte)((data[i] ^ 0xF5) - 0x10));
        uint m = 0x817543u;
        for (int p = 0x14; p + 4 <= data.Length; p += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(p, 4), U32(data, p) ^ m);
            m = unchecked(m + 0x1352467u);
        }
        uint checksum = U32(data, 4);
        for (int i = 0x14; i < data.Length; i++)
            checksum = unchecked(checksum - data[i]);
        Require(checksum == 0, "PBZ script checksum mismatch.");
        for (int i = 0x14; i < data.Length; i++)
            data[i] = Wave2.RotR8(data[i], 3);
        for (int p = 0x14; p + 1 < data.Length; p += 2)
            (data[p], data[p + 1]) = (data[p + 1], data[p]);
        for (int i = 0x14, k = 0; i < data.Length; i++)
        {
            data[i] = unchecked((byte)((data[i] ^ key[k++]) + 0x35));
            if (k >= key.Length) k = 0;
        }
        int unpackedSize = Size(I32(data, 0x10), maxBytes);
        byte[] output = new byte[unpackedSize];
        int src = checked(0x14 + I32(data, 8));
        Require(src >= 0x14 && src <= data.Length, "Invalid PBZ script stream offset.");
        int dst = 0, bitMask = 0x80, bits = 0x14;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (bitMask == 0)
            {
                bitMask = 0x80;
                bits++;
                Require(bits < data.Length, "Truncated PBZ script bitmap.");
            }
            if ((bitMask & data[bits]) != 0)
            {
                Require(src + 2 <= data.Length, "Truncated PBZ script match.");
                int u = U16(data, src);
                src += 2;
                int offset = (u >> 5) + 1;
                int count = (u & 0x1F) + 3;
                if (dst + count > output.Length) count = output.Length - dst;
                Wave6Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
            else
            {
                Require(src < data.Length, "Truncated PBZ script literal.");
                output[dst++] = data[src++];
            }
            bitMask >>= 1;
        }
        for (int i = 0; i < output.Length; i++) output[i] ^= 0x7E;
        return output;
    }
}
