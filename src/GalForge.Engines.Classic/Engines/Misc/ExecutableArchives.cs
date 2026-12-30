// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// KiriKiri/ArcXPK.cs
using System.Globalization;

namespace GalForge.Engines.Classic;

// KiriKiri / KAG System XPK1 archive (including PE/MZ overlay SFX)
public sealed class KiriKiriXpkArchiveFormat()
    : ClassicArchive("archive.kirikiri.xpk", "KAG System XPK", "KiriKiri", ".xpk")
{
    private static ReadOnlySpan<byte> XpkMagic => "XPK1\x1A"u8;

    private static long FindBaseOffset(IBinarySource s, ResourceLimits l, bool forProbe)
    {
        long maxScan = forProbe ? Math.Min(s.Length, l.MaxProbeBytes) : s.Length;
        if (maxScan >= 15 && Magic(s, XpkMagic, 0))
            return 0;
        if (maxScan < 0x40 || s.ReadUInt16LE(0) != 0x5A4D)
            return -1;
        int peOff = s.ReadInt32LE(0x3C);
        if (peOff < 0x40 || peOff + 24L > maxScan || !Magic(s, "PE\0\0"u8, peOff))
            return -1;
        int numSections = s.ReadUInt16LE(peOff + 6);
        int optHeaderSize = s.ReadUInt16LE(peOff + 20);
        long sectionTable = checked((long)peOff + 24 + optHeaderSize);
        if (numSections <= 0 || numSections > 96 || sectionTable + numSections * 40L > maxScan)
            return -1;

        long overlayStart = 0;
        long rsrcOffset = -1;
        long rsrcSize = 0;
        for (int i = 0; i < numSections; i++)
        {
            long sp = sectionTable + i * 40L;
            uint rawSize = s.ReadUInt32LE(sp + 16);
            uint rawPtr = s.ReadUInt32LE(sp + 20);
            if (Magic(s, ".rsrc\0"u8, sp))
            {
                rsrcOffset = rawPtr;
                rsrcSize = rawSize;
            }
            long end = checked((long)rawPtr + rawSize);
            if (end > overlayStart) overlayStart = end;
        }

        if (rsrcOffset >= 0 && rsrcSize >= 15)
        {
            long found = ScanForMagic(s, rsrcOffset, Math.Min(s.Length, checked(rsrcOffset + rsrcSize)), maxScan, step: 1);
            if (found >= 0) return found;
        }
        if (overlayStart > 0 && overlayStart < maxScan)
        {
            long aligned = (overlayStart + 15L) & ~15L;
            long found = ScanForMagic(s, aligned, s.Length, maxScan, step: 16);
            if (found >= 0) return found;
        }
        return -1;
    }

    private static long ScanForMagic(IBinarySource s, long start, long end, long maxScan, int step)
    {
        long limit = Math.Min(end, maxScan);
        if (limit - start < 15) return -1;
        const int chunkSize = 64 * 1024;
        byte[] buf = new byte[Math.Min(chunkSize, (int)(limit - start))];
        long pos = start;
        while (pos + 15 <= limit)
        {
            int toRead = (int)Math.Min(buf.Length, limit - pos);
            int read = s.ReadAt(pos, buf.AsSpan(0, toRead));
            if (read < 15) break;
            for (int i = 0; i + 15 <= read; i += step)
            {
                if (buf[i] == (byte)'X' && buf.AsSpan(i, 5).SequenceEqual(XpkMagic))
                {
                    long candidate = pos + i;
                    if (s.ReadUInt32LE(candidate + 5) != 0 && s.ReadUInt8(candidate + 10) == 4)
                        return candidate;
                }
            }
            long advance = read - (read % step == 0 ? 16 : read % step);
            if (advance <= 0) break;
            pos += advance;
        }
        return -1;
    }

    private static uint ReadTaggedUInt(IBinarySource s, ref long pos)
    {
        Bounds(pos, 5, s.Length);
        Require(s.ReadUInt8(pos) == 4, "Invalid XPK1 integer tag.");
        uint value = s.ReadUInt32BE(pos + 1);
        pos += 5;
        return value;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        long baseOffset = FindBaseOffset(s, l, forProbe: true);
        if (baseOffset < 0 || baseOffset + 15 > s.Length || baseOffset + 15 > l.MaxProbeBytes) return false;
        if (s.ReadUInt8(baseOffset + 10) != 4) return false;
        uint count = s.ReadUInt32BE(baseOffset + 11);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOffset = FindBaseOffset(s, c.Limits, forProbe: false);
        Require(baseOffset >= 0, "XPK1 signature not found.");
        long pos = baseOffset + 10;
        int count = Size(ReadTaggedUInt(s, ref pos), c.Limits.MaxEntryCount);
        Require(count > 0, "XPK1 archive contains no entries.");

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long offset = checked(baseOffset + ReadTaggedUInt(s, ref pos));
            long size = ReadTaggedUInt(s, ref pos);
            long unpacked = ReadTaggedUInt(s, ref pos);
            Bounds(pos, 2, s.Length);
            pos += 2;
            byte[] nameBytes = Wave6Batch3Helper.ReadCStringBytes(s, ref pos, 512, c.CancellationToken);
            string entryName = NameLenient(nameBytes);
            Require(Wave2.IsCleanName(entryName), "Invalid XPK1 entry name.");
            if (!(offset == s.Length && size == 0))
                Bounds(offset, size, s.Length);

            if (size == unpacked)
            {
                yield return new Item(entryName, offset, size, unpacked);
            }
            else
            {
                long capOffset = offset;
                long capSize = size;
                long capUnpacked = unpacked;
                yield return new Item(entryName, capOffset, capSize, capUnpacked, ctx =>
                {
                    int outLen = Size(capUnpacked, ctx.Limits.MaxExtractionBytes);
                    Size(checked(capSize + outLen), ctx.Limits.MaxMemoryCacheBytes);
                    byte[] packed = Bytes(s, capOffset, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return ClassicWave4Helper.ReadZlibBounded(packed, 0, packed.Length, outLen,
                        ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                });
            }
        }
    }
}

// ClickTeam

// ClickTeam/ArcMF.cs::MfOpener (MFS, MAGIC / PE overlay)
public sealed class ClickTeamMfArchiveFormat()
    : ClassicArchive("archive.clickteam.mfs", "Multimedia Fusion Archive", "ClickTeam", ".exe", "")
{
    private static ReadOnlySpan<byte> MfsMagic => [(byte)'w', (byte)'w', (byte)'w', (byte)'w', 0x49, 0x87, 0x47, 0x12];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 8) return false;
        long baseOff = 0;
        if (s.ReadUInt16LE(0) == 0x5A4D)
        {
            if (!Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out _)) return false;
        }
        if (baseOff + 0x20 > s.Length || !Magic(s, MfsMagic, baseOff)) return false;
        int count = s.ReadInt32LE(baseOff + 0x1C);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOff = 0;
        if (s.ReadUInt16LE(0) == 0x5A4D)
            Require(Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out _), "Invalid PE executable.");
        Require(baseOff + 0x20 <= s.Length && Magic(s, MfsMagic, baseOff), "Invalid MFS header.");
        int count = Size(s.ReadInt32LE(baseOff + 0x1C), c.Limits.MaxEntryCount);
        long pos = baseOff + 0x20;
        Require(count * 12L <= s.Length - pos);
        byte[] nameBuf = new byte[520];
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 2, s.Length);
            int byteLen = s.ReadUInt16LE(pos) * 2;
            Require(byteLen > 0 && byteLen <= nameBuf.Length, "Invalid MFS entry name length.");
            pos += 2;
            Bounds(pos, byteLen + 8L, s.Length);
            s.ReadExactlyAt(pos, nameBuf.AsSpan(0, byteLen));
            string entryName = Wide.GetString(nameBuf.AsSpan(0, byteLen));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid MFS entry name.");
            pos += byteLen;
            uint size = s.ReadUInt32LE(pos + 4);
            long dataOff = pos + 8;
            Bounds(dataOff, size, s.Length);
            bool packed = !string.Equals(entryName, "mmfs2.dll", StringComparison.Ordinal);
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    byte[] raw = Bytes(s, dataOff, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave7Batch4Helper.UnpackZlibBounded(raw, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, dataOff, size, packed ? null : size, decode));
            pos = dataOff + size;
        }
        return items;
    }
}

// HSP

// HSP/ArcDPM.cs::DpmOpener (DPM, MAGIC / PE overlay, SCH: DPM)
public sealed class HspDpmArchiveFormat()
    : ClassicArchive("archive.hsp.dpm", "Hot Soup Processor DPMX Archive", "HSP", ".dpm", ".bin", ".dat", ".exe")
{
    private const uint DpmxMagic = 0x584D5044u; // "DPMX"
    private const uint DefaultExeKey = 0xAC52AE58u;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 4) return false;
        long baseOff = 0;
        if (s.ReadUInt16LE(0) == 0x5A4D)
        {
            if (!Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out _) || baseOff + 0x10 > s.Length)
                return false;
        }
        else if (l.MaxProbeBytes < 0x10)
        {
            return false;
        }
        if (baseOff + 0x10 > s.Length || s.ReadUInt32LE(baseOff) != DpmxMagic) return false;
        int count = s.ReadInt32LE(baseOff + 8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long dataBase = baseOff + s.ReadUInt32LE(baseOff + 4);
        long indexOff = baseOff + 0x10L + s.ReadUInt32LE(baseOff + 0xC);
        long indexBytes = (long)count * 32L;
        return indexBytes <= l.MaxIndexBytes &&
               indexOff >= baseOff + 0x10L &&
               indexOff + indexBytes <= s.Length &&
               dataBase >= baseOff + 0x10L &&
               dataBase <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOff = 0;
        bool isInsideExe = false;
        uint arcKey = 0;
        List<Wave7Batch4Helper.PeSection>? sections = null;
        if (s.ReadUInt16LE(0) == 0x5A4D)
        {
            Require(Wave7Batch4Helper.TryReadPeInfo(s, out baseOff, out sections), "Invalid PE executable.");
            isInsideExe = true;
            arcKey = ResolveExeKey(name, s, baseOff, sections, c);
        }
        Require(baseOff + 0x10 <= s.Length && s.ReadUInt32LE(baseOff) == DpmxMagic, "Invalid DPMX signature.");
        int count = Size(s.ReadInt32LE(baseOff + 8), c.Limits.MaxEntryCount);
        long indexOff = checked(baseOff + 0x10 + s.ReadUInt32LE(baseOff + 0xC));
        long indexBytes = Size((long)count * 32L, c.Limits.MaxIndexBytes);
        Bounds(indexOff, indexBytes, s.Length);
        uint dpmSize = unchecked((uint)(s.Length - (indexOff + indexBytes)));
        long dataBase = checked(baseOff + s.ReadUInt32LE(baseOff + 4));

        byte seed1, seed2;
        if (isInsideExe)
        {
            seed1 = (byte)((((arcKey >> 16) & 0xFF) * (arcKey & 0xFF) / 3) ^ dpmSize);
            seed2 = (byte)((((arcKey >> 8) & 0xFF) * ((arcKey >> 24) & 0xFF) / 5) ^ dpmSize ^ 0xAA);
        }
        else
        {
            seed1 = 0xAA;
            seed2 = 0x55;
        }

        byte[] table = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 32;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid DPMX entry name.");
            uint entryKey = U32(table, p + 0x14);
            long entryOff = checked(dataBase + U32(table, p + 0x18));
            uint entrySize = U32(table, p + 0x1C);
            Bounds(entryOff, entrySize, s.Length);
            Func<OperationContext, byte[]>? decode = entryKey != 0
                ? ctx =>
                {
                    byte[] data = Bytes(s, entryOff, entrySize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    byte s1 = (byte)(seed1 + ((entryKey >> 16) ^ (entryKey + 0x5A)));
                    byte s2 = (byte)(seed2 + ((entryKey >> 24) ^ ((entryKey >> 8) + 0xA5)));
                    byte val = 0;
                    for (int j = 0; j < data.Length; j++)
                    {
                        val += (byte)((s1 ^ data[j]) - s2);
                        data[j] = val;
                    }
                    return data;
                }
                : null;
            items.Add(new Item(entryName, entryOff, entrySize, entrySize, decode));
        }
        return items;
    }

    private uint ResolveExeKey(
        string name,
        IBinarySource s,
        long dpmOffset,
        List<Wave7Batch4Helper.PeSection> sections,
        OperationContext c)
    {
        if (Wave7Batch4Helper.TryParseOptionalUInt(Key(c, "dpm_key"), out uint explicitKey))
            return explicitKey;

        // Check Wave6Schemes "DPM" KnownKeys map if populated.
        if (Wave6Schemes.TryGetScheme("DPM", out var scheme) &&
            scheme.TryGetProperty("KnownKeys", out var known) &&
            known.ValueKind == JsonValueKind.Object)
        {
            string fileName = Path.GetFileName(name);
            foreach (var prop in known.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number &&
                    prop.Value.TryGetUInt32(out uint k) &&
                    string.Equals(prop.Name, fileName, StringComparison.OrdinalIgnoreCase))
                    return k;
            }
        }

        uint relOffset = unchecked((uint)(dpmOffset - 0x10000));
        byte[] needle = Encoding.ASCII.GetBytes(relOffset.ToString(CultureInfo.InvariantCulture) + '\0');
        foreach (string secName in new[] { ".rdata", ".data" })
        {
            var sec = sections.FirstOrDefault(x => string.Equals(x.Name, secName, StringComparison.Ordinal));
            if (sec is null || sec.RawSize > c.Limits.MaxMemoryCacheBytes) continue;
            byte[] secData = Bytes(s, sec.RawOffset, sec.RawSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            int idx = secData.AsSpan().IndexOf(needle);
            if (idx >= 0 && idx + 0x17 + 4 <= secData.Length)
                return U32(secData, idx + 0x17);
        }
        return DefaultExeKey;
    }
}
