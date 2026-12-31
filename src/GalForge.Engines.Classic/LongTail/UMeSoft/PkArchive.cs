// Format references (MIT): GARbro-Mod ArcFormats/UMeSoft/ArcPK.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class UMeSoftPkArchive()
    : ClassicArchive("archive.umesoft.pk", "U-Me Soft PK", "UMeSoft",
        ".pk", ".gpk", ".tpk", ".wpk", ".mpk", ".pk0", ".pka", ".pkb", ".pkc", ".pkd", ".pke", ".pkf")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 20)) return false;
        if (s.Length >= 32 && Magic(s, "STKFile0PACKFILE"u8, s.Length - 16)) return false;
        if (BlackCycHeader.TryRead(s, out _, out _, out _)) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items), "Invalid U-Me Soft PK archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<Item> items)
    {
        items = [];
        long indexEnd = s.Length - 4;
        uint indexSize = s.ReadUInt32LE(indexEnd);
        if (indexSize < 16 || indexSize >= indexEnd || indexSize > l.MaxIndexBytes) return false;
        long indexStart = indexEnd - indexSize;
        byte[] index = Bytes(s, indexStart, indexSize, l.MaxIndexBytes, ct);

        var list = new List<Item>();
        int pos = 0;
        while (pos < index.Length)
        {
            if ((list.Count & 255) == 0) ct.ThrowIfCancellationRequested();
            int nameLen = index[pos++];
            if (nameLen == 0) break;
            if (nameLen + 14 > index.Length - pos) return false;
            string entryName;
            try { entryName = Sjis.GetString(index, pos, nameLen); }
            catch (DecoderFallbackException) { return false; }
            if (entryName.Length < nameLen / 2 + 1 || !Wave7Batch1Helper.IsStrictFileName(entryName))
                return false;
            pos += nameLen + 6;
            uint size = U32(index, pos);
            uint offset = U32(index, pos + 4);
            pos += 8;
            if ((long)offset + size > indexStart + pos - 8) return false;
            if (size == 0 || (long)offset + size > indexStart) return false;

            string ext = Path.GetExtension(entryName);
            bool maybePacked = (ext.Equals(".scr", StringComparison.OrdinalIgnoreCase) ||
                                ext.Equals(".tbl", StringComparison.OrdinalIgnoreCase)) && size > 4;
            if (maybePacked)
            {
                long capOff = offset;
                uint capSize = size;
                list.Add(new Item(entryName, capOff, capSize, null, ctx =>
                {
                    int outSize = s.ReadInt32LE(capOff);
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    if (outSize <= 0)
                        return Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    Size(outSize, max);
                    byte[] packed = Bytes(s, capOff + 4, capSize - 4, max, ctx.CancellationToken);
                    byte[] data = LzUnpack(packed, outSize, ctx.CancellationToken);
                    for (int i = 0; i < data.Length; i++)
                        data[i] ^= 0x42;
                    return data;
                }));
            }
            else
            {
                list.Add(new Item(entryName, offset, size, size));
            }
            if (list.Count > l.MaxEntryCount) return false;
        }
        if (list.Count == 0) return false;
        items = list;
        return true;
    }

    private static byte[] LzUnpack(byte[] input, int outputSize, CancellationToken ct)
    {
        byte[] output = new byte[outputSize];
        int src = 0;
        int dst = 0;
        int ctl = 0;
        int mask = 0;
        while (dst < outputSize)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                if (src >= input.Length) break;
                ctl = input[src++];
                mask = 0x80;
            }
            if ((ctl & mask) == 0)
            {
                if (src >= input.Length) break;
                output[dst++] = input[src++];
            }
            else
            {
                if (src + 1 >= input.Length) break;
                int lo = input[src++];
                int hi = input[src++];
                int offset = (hi << 4) | (lo >> 4);
                if (offset == 0) break;
                int count = Math.Min((lo & 0x0F) + 3, outputSize - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                dst += count;
            }
        }
        return output;
    }
}
