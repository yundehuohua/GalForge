// Format references (MIT): GARbro-Mod ArcFormats/Hypatia/ArcKogado.cs (morkt).
// NOTE: CompressionType 2 (Cocotte) is intentionally excluded because upstream KogadoCocotte.cs is GPLv2.
namespace GalForge.Engines.Classic;

internal sealed class HypatiaHyPackArchive() : LongTailArchive("Hypatia", "HyPack", ".pak", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("HyPack"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0x10 || !Magic(s, "HyPack"u8)) return false;
        int version = s.ReadUInt16LE(6);
        int entrySize = version switch
        {
            0x100 => 32,
            0x200 => 40,
            0x300 or 0x301 => 48,
            _ => 0,
        };
        if (entrySize == 0) return false;
        long indexOff = 0x10L + s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(12);
        if (count <= 0 || count > l.MaxEntryCount || count > 0xFFFFF) return false;
        long indexSize = (long)count * entrySize;
        return indexSize <= l.MaxIndexBytes && indexOff >= 0x10 && indexOff + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt16LE(6);
        int entrySize = version switch
        {
            0x100 => 32,
            0x200 => 40,
            0x300 or 0x301 => 48,
            _ => throw new InvalidDataException($"Unsupported HyPack version 0x{version:X}.")
        };
        long indexOff = 0x10L + s.ReadUInt32LE(8);
        int count = s.ReadInt32LE(12);
        Table(s, c.Limits, indexOff, count, entrySize);
        const long dataOff = 0x10;
        byte[] table = Bytes(s, indexOff, (long)count * entrySize, c.Limits.MaxIndexBytes, c.CancellationToken);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * entrySize;
            string stem = NameLenient(table.AsSpan(p, 0x15));
            string ext = NameLenient(table.AsSpan(p + 0x15, 3));
            if (stem.Length == 0) stem = i.ToString("D5");
            string entryName = ext.Length > 0 ? $"{stem}.{ext}" : stem;
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entryName, out string safeName), "Invalid HyPack entry name.");

            long offset = checked(dataOff + U32(table, p + 0x18));
            long size, unpacked;
            byte compType = 0;
            if (version >= 0x200)
            {
                unpacked = U32(table, p + 0x1C);
                size = U32(table, p + 0x20);
                compType = table[p + 0x24];
            }
            else
            {
                size = U32(table, p + 0x1C);
                unpacked = size;
            }
            Bounds(offset, size, s.Length);

            if (compType == 0)
            {
                yield return new Item(safeName, offset, size, size);
            }
            else if (compType == 3)
            {
                long capOff = offset, capSize = size;
                yield return new Item(safeName, capOff, capSize, capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    for (int j = 0; j < data.Length; j++) data[j] ^= 0xFF;
                    return data;
                });
            }
            else if (compType == 1)
            {
                long capOff = offset, capSize = size, capUnpacked = unpacked;
                yield return new Item(safeName, capOff, capSize, capUnpacked, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    int outLen = Size(capUnpacked, max);
                    byte[] output = new byte[outLen];
                    UnpackMariel(packed, output, ctx.CancellationToken);
                    return output;
                });
            }
            else if (compType == 2)
            {
                yield return new Item(safeName, offset, size, unpacked,
                    UnavailableReason: "Hypatia HyPack Cocotte (type 2) compression is excluded due to GPLv2 upstream reference.");
            }
            else
            {
                yield return new Item(safeName, offset, size, unpacked,
                    UnavailableReason: $"Unsupported HyPack compression type {compType}.");
            }
        }
    }

    // MIT Mariel decompression ported from ArcFormats/Hypatia/ArcKogado.cs.
    private static void UnpackMariel(byte[] input, byte[] dest, CancellationToken ct)
    {
        int inPos = 0, outPos = 0;
        int remaining = dest.Length;
        uint bits = 0;
        while (remaining > 0)
        {
            if ((outPos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            bool carry = (bits & 0x80000000u) != 0;
            bits <<= 1;
            if (bits == 0)
            {
                if (inPos + 4 > input.Length) break;
                bits = U32(input, inPos);
                inPos += 4;
                carry = (bits & 0x80000000u) != 0;
                bits = (bits << 1) | 1u;
            }
            if (inPos >= input.Length) break;
            int b = input[inPos++];
            if (!carry)
            {
                dest[outPos++] = (byte)b;
                remaining--;
                continue;
            }

            int offset = (b & 0x0F) + 1;
            int count = ((b >> 4) & 0x0F) + 1;
            if (count == 0x0F)
            {
                if (inPos >= input.Length) break;
                count = input[inPos++];
            }
            else if (count > 0x0F)
            {
                if (inPos + 2 > input.Length) break;
                count = U16(input, inPos);
                inPos += 2;
            }
            if (offset >= 0x0B)
            {
                if (inPos >= input.Length) break;
                offset = ((offset - 0x0B) << 8) | input[inPos++];
            }
            if (count > remaining) count = remaining;
            int src = outPos - offset;
            if (src < 0 || src >= outPos) break;
            Wave7Batch1Helper.CopyOverlapped(dest, src, outPos, count);
            outPos += count;
            remaining -= count;
        }
    }
}
