// Format references (MIT): GARbro-Mod ArcFormats/ComicPlayer/ArcCP3.cs & ArcCPF.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class ComicPlayerShared
{
    internal static IEnumerable<long> CandidateBaseOffsets(IBinarySource s)
    {
        if (s.Length >= 0x40 && s.ReadUInt16LE(0) == 0x5A4D)
        {
            if (!Wave7Batch4Helper.TryReadPeInfo(s, out long overlay, out _))
                yield break;
            long rawBase = overlay + 0x100L;
            if (rawBase < s.Length) yield return rawBase;
            long aligned = ((overlay + 0xFL) & ~0xFL) + 0x100L;
            if (aligned != rawBase && aligned < s.Length) yield return aligned;
            yield break;
        }
        yield return 0;
    }

    internal static string ReadFixedAscii(IBinarySource s, long offset, int length)
    {
        if (offset < 0 || offset + length > s.Length) return string.Empty;
        byte[] buf = s.ReadBytesAt(offset, length);
        int nul = Array.IndexOf(buf, (byte)0);
        if (nul >= 0) buf = buf[..nul];
        if (buf.Length == 0) return string.Empty;
        foreach (byte b in buf)
            if (b < 0x20 || b >= 0x7F) return string.Empty;
        return Encoding.ASCII.GetString(buf);
    }
}

internal sealed class ComicPlayerCp3Archive()
    : LongTailArchive("ComicPlayer", "CP3", ".cp3", ".exe")
{
    private static bool TryFindBase(IBinarySource s, ResourceLimits l, out long baseOffset)
    {
        baseOffset = -1;
        if (s.Length < 0x220 || l.MaxProbeBytes < 8) return false;
        foreach (long candidate in ComicPlayerShared.CandidateBaseOffsets(s))
        {
            if (candidate + 0x21A > s.Length) continue;
            string magic = ComicPlayerShared.ReadFixedAscii(s, candidate, 8);
            if (magic != "CM3PKG") continue;
            long first = candidate + 0x218L;
            ushort tag = s.ReadUInt16LE(first);
            if (tag == 0x5045)
            {
                baseOffset = candidate;
                return true;
            }
            if (tag != 0x494C || first + 7 > s.Length) continue;
            byte nameLen = s.ReadUInt8(first + 6);
            if (nameLen == 0 || first + 7 + nameLen + 21 > s.Length) continue;
            string entryName = NameLenient(s.ReadBytesAt(first + 7, nameLen));
            if (string.IsNullOrWhiteSpace(entryName) || entryName.Any(char.IsControl)) continue;
            long flagsPos = first + 7 + nameLen;
            long sizePos = first + 15 + nameLen;
            uint size = Wave7Batch4Helper.ReadUInt32BE(s, sizePos);
            long dataOff = sizePos + 12;
            if (dataOff + size > s.Length) continue;
            _ = flagsPos;
            baseOffset = candidate;
            return true;
        }
        return false;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryFindBase(s, l, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryFindBase(s, c.Limits, out long baseOffset), "Invalid ComicPlayer CP3 header.");
        byte[]? encKey = null;
        long offset = baseOffset + 0x218L;
        var items = new List<Item>();

        while (offset + 2 <= s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            ushort tag = s.ReadUInt16LE(offset);
            if (tag == 0x5045) break; // "EP"
            Require(tag == 0x494C, "Invalid ComicPlayer CP3 record tag."); // "LI"
            offset += 6;
            Bounds(offset, 1, s.Length);
            int nameLen = s.ReadUInt8(offset);
            Require(nameLen > 0, "Empty ComicPlayer CP3 entry name.");
            Bounds(offset + 1, nameLen, s.Length);
            string entryName = NameLenient(s.ReadBytesAt(offset + 1, nameLen));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid ComicPlayer CP3 entry name.");
            offset += nameLen + 9;
            Bounds(offset, 12, s.Length);

            uint flags = Wave7Batch4Helper.ReadUInt32BE(s, offset - 8);
            bool isPacked = (flags & 0x80000000u) != 0;
            bool isEncrypted = (flags & 0x80000u) != 0;
            long dataOff = offset + 12;
            uint size = Wave7Batch4Helper.ReadUInt32BE(s, offset);
            Bounds(dataOff, size, s.Length);
            Size(items.Count + 1L, c.Limits.MaxEntryCount);

            if (isEncrypted && encKey is null)
            {
                long keyOff = baseOffset + 0x118L;
                Bounds(keyOff, 0x100, s.Length);
                encKey = Bytes(s, keyOff, 0x100, 0x100);
            }
            byte[]? capKey = isEncrypted ? encKey : null;
            if (isPacked || isEncrypted)
            {
                items.Add(new Item(entryName, dataOff, size, Decode: ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, dataOff, size, max, ctx.CancellationToken);
                    if (capKey is not null)
                    {
                        for (int i = 0; i < data.Length; i++)
                        {
                            if ((i & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                            data[i] ^= capKey[i & 0xFF];
                        }
                    }
                    if (isPacked)
                        data = Wave7Batch4Helper.UnpackZlibBounded(data, max, ctx.CancellationToken);
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(entryName, dataOff, size));
            }
            offset = dataOff + size;
        }
        return items;
    }
}

internal sealed class ComicPlayerCpfArchive()
    : LongTailArchive("ComicPlayer", "CPF", ".cpf", ".ci", ".cml", ".exe")
{
    private static bool TryFindBase(IBinarySource s, ResourceLimits l, out long baseOffset)
    {
        baseOffset = -1;
        if (s.Length < 0x10C + 0x110 || l.MaxProbeBytes < 8) return false;
        foreach (long candidate in ComicPlayerShared.CandidateBaseOffsets(s))
        {
            if (candidate + 0x10C + 0x110 > s.Length) continue;
            string magic = ComicPlayerShared.ReadFixedAscii(s, candidate, 8);
            if (magic is not ("ICM95" or "CMINST" or "CM3PKG" or "CM3LIB")) continue;
            int count = s.ReadInt32LE(candidate + 0x108L);
            if (count <= 0 || count > l.MaxEntryCount) continue;
            long indexBytes = (long)count * 0x110L;
            if (indexBytes > l.MaxIndexBytes) continue;
            long indexOff = candidate + 0x10CL;
            long dataOff = indexOff + indexBytes;
            if (dataOff > s.Length) continue;

            byte[] first = s.ReadBytesAt(indexOff, 0x110);
            string firstName = NameLenient(first.AsSpan(0, 0x100));
            if (string.IsNullOrWhiteSpace(firstName) || firstName.Any(char.IsControl)) continue;
            long relOff = U32(first, 0x108);
            uint size = U32(first, 0x10C);
            if (dataOff + relOff + size > s.Length) continue;

            baseOffset = candidate;
            return true;
        }
        return false;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryFindBase(s, l, out _);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryFindBase(s, c.Limits, out long baseOffset), "Invalid ComicPlayer CPF header.");
        int count = Size(s.ReadInt32LE(baseOffset + 0x108L), c.Limits.MaxEntryCount);
        long indexOff = baseOffset + 0x10CL;
        long dataOff = Table(s, c.Limits, indexOff, count, 0x110);
        byte[] index = Bytes(s, indexOff, (long)count * 0x110L, c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * 0x110;
            string entryName = Name(index.AsSpan(p, 0x100));
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid ComicPlayer CPF entry name.");
            uint flags = U32(index, p + 0x100);
            bool isPacked = (flags & 0x80000000u) != 0;
            long offset = checked(dataOff + U32(index, p + 0x108));
            uint size = U32(index, p + 0x10C);
            Bounds(offset, size, s.Length);

            if (isPacked)
            {
                items.Add(new Item(entryName, offset, size, Decode: ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] packed = Bytes(s, offset, size, max, ctx.CancellationToken);
                    return Wave7Batch4Helper.UnpackZlibBounded(packed, max, ctx.CancellationToken);
                }));
            }
            else
            {
                items.Add(new Item(entryName, offset, size));
            }
        }
        return items;
    }
}
