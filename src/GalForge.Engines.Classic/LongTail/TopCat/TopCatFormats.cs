// Format references (MIT): GARbro-Mod ArcFormats/TopCat/ArcTCD1.cs, ArcTCD3.cs & ImageSPD.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class TopCatTcd1Archive()
    : LongTailArchive("TopCat", "TCD1", ".tcd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TCD1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || !Magic(s, "TCD1"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint indexOff = s.ReadUInt32LE(8);
        uint namesOff = s.ReadUInt32LE(12);
        long offBytes = ((long)count + 1L) * 4L;
        if (offBytes > l.MaxIndexBytes || indexOff < 16 || indexOff + offBytes > s.Length) return false;
        return namesOff >= 16 && namesOff < s.Length && s.Length - namesOff <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        uint indexOff = s.ReadUInt32LE(8);
        uint namesOff = s.ReadUInt32LE(12);
        long offBytes = Size(((long)count + 1L) * 4L, c.Limits.MaxIndexBytes);
        Bounds(indexOff, offBytes, s.Length);
        Require(namesOff >= 16 && namesOff < s.Length, "Invalid TCD1 names offset.");
        long namesLen = Size(s.Length - namesOff, c.Limits.MaxIndexBytes);

        byte[] rawOff = Bytes(s, indexOff, offBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        uint[] offsets = new uint[count + 1];
        for (int i = 0; i < count; i++)
            offsets[i] = unchecked(U32(rawOff, i * 4) - (indexOff << ((i & 7) + 8)));
        offsets[count] = U32(rawOff, count * 4);

        byte[] names = Bytes(s, namesOff, namesLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        int nameStart = 0;
        int entryNum = 0;
        for (int i = 0; i < names.Length && entryNum < count; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            if (names[i] != 0)
            {
                names[i] = unchecked((byte)(names[i] - 0x57));
                continue;
            }
            string entryName = Sjis.GetString(names, nameStart, i - nameStart);
            nameStart = i + 1;
            Require(!string.IsNullOrWhiteSpace(entryName) && !entryName.Any(char.IsControl), "Invalid TCD1 entry name.");
            long start = offsets[entryNum];
            long end = offsets[entryNum + 1];
            Require(end >= start, "Invalid TCD1 entry size.");
            long size = end - start;
            Bounds(start, size, s.Length);
            items.Add(new Item(entryName, start, size));
            entryNum++;
        }
        Require(entryNum == count, "TCD1 name count mismatch.");
        return items;
    }
}

internal sealed class TopCatTcd3Archive()
    : LongTailArchive("TopCat", "TCD3", ".tcd")
{
    private static readonly string[] SectionExtensions = [".TCT", ".TSF", ".SPD", ".OGG", ".WAV"];

    private sealed record SectionInfo(
        string Extension,
        uint IndexOffset,
        int DirCount,
        int DirNameLength,
        int FileCount,
        int FileNameLength,
        int DirNamesSize,
        int FileNamesSize);

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x32444354u, 0x33444354u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 4 * 0x20 || l.MaxProbeBytes < 8 + 4 * 0x20) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x32444354u or 0x33444354u)) return false;
        int version = sig == 0x32444354u ? 2 : 3;
        if (version == 3 && (s.Length < 8 + 5 * 0x20 || l.MaxProbeBytes < 8 + 5 * 0x20)) return false;
        int count = s.ReadInt32LE(4);
        return count > 0 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int version = s.ReadUInt8(3) - '0';
        int totalCount = Size(s.ReadInt32LE(4), c.Limits.MaxEntryCount);
        int sectionCount = version == 2 ? 4 : 5;
        var sections = new List<SectionInfo>(sectionCount);
        long cur = 8;
        for (int i = 0; i < sectionCount; i++, cur += 0x20)
        {
            Bounds(cur, 0x20, s.Length);
            byte[] secBuf = s.ReadBytesAt(cur, 0x20);
            if (version == 2)
            {
                uint dataSize = U32(secBuf, 0);
                if (dataSize == 0) continue;
                int fileCount = I32(secBuf, 4);
                int dirCount = I32(secBuf, 8);
                uint idxOff = U32(secBuf, 12);
                int dirNameLen = I32(secBuf, 16);
                int fileNameLen = I32(secBuf, 20);
                Require(fileCount > 0 && dirCount > 0 && dirNameLen > 0 && fileNameLen > 0, "Invalid TCD2 section.");
                sections.Add(new SectionInfo(SectionExtensions[i], idxOff, dirCount, dirNameLen, fileCount, fileNameLen, dirNameLen, fileNameLen));
            }
            else
            {
                uint idxOff = U32(secBuf, 4);
                if (idxOff == 0) continue;
                int dirCount = I32(secBuf, 8);
                int dirNameLen = I32(secBuf, 12);
                int fileCount = I32(secBuf, 16);
                int fileNameLen = I32(secBuf, 20);
                Require(fileCount > 0 && dirCount > 0 && dirNameLen > 0 && fileNameLen > 0, "Invalid TCD3 section.");
                int dirNamesSize = Size((long)dirNameLen * dirCount, c.Limits.MaxIndexBytes);
                int fileNamesSize = Size((long)fileNameLen * fileCount, c.Limits.MaxIndexBytes);
                sections.Add(new SectionInfo(SectionExtensions[i], idxOff, dirCount, dirNameLen, fileCount, fileNameLen, dirNamesSize, fileNamesSize));
            }
        }

        int? explicitKey = null;
        string? rawKey = Key(c, "tcd_key");
        if (rawKey is not null)
        {
            if (int.TryParse(rawKey.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
                explicitKey = parsed;
            else if (Wave7Batch4Helper.TryParseOptionalUInt(rawKey, out uint parsedU))
                explicitKey = unchecked((int)parsedU);
            else
                throw Protected(false, "tcd_key");
        }
        int[] knownKeys = LoadKnownKeys();
        var items = new List<Item>(totalCount);

        foreach (var sec in sections)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(sec.DirNamesSize, c.Limits.MaxIndexBytes);
            Size(sec.FileNamesSize, c.Limits.MaxIndexBytes);
            long pos = sec.IndexOffset;
            byte[] dirNames = Bytes(s, pos, sec.DirNamesSize, c.Limits.MaxIndexBytes, c.CancellationToken);
            pos += sec.DirNamesSize;
            Require(sec.DirNameLength - 1 < dirNames.Length, "Invalid TCD dirNameLength.");
            byte sectionKey = dirNames[sec.DirNameLength - 1];
            for (int i = 0; i < dirNames.Length; i++) dirNames[i] = unchecked((byte)(dirNames[i] - sectionKey));

            long dirsBytes = Size((long)sec.DirCount * 16L, c.Limits.MaxIndexBytes);
            byte[] dirsRaw = Bytes(s, pos, dirsBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
            pos += dirsBytes;

            byte[] fileNames = Bytes(s, pos, sec.FileNamesSize, c.Limits.MaxIndexBytes, c.CancellationToken);
            pos += sec.FileNamesSize;
            for (int i = 0; i < fileNames.Length; i++) fileNames[i] = unchecked((byte)(fileNames[i] - sectionKey));

            long offBytes = Size(((long)sec.FileCount + 1L) * 4L, c.Limits.MaxIndexBytes);
            byte[] offRaw = Bytes(s, pos, offBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
            uint[] offsets = new uint[sec.FileCount + 1];
            for (int i = 0; i < offsets.Length; i++) offsets[i] = U32(offRaw, i * 4);

            int dirNameOff = 0;
            for (int d = 0; d < sec.DirCount; d++)
            {
                int dp = d * 16;
                int fileCount = I32(dirsRaw, dp);
                int nameOff = I32(dirsRaw, dp + 4);
                int firstIdx = I32(dirsRaw, dp + 8);
                Require(fileCount >= 0 && firstIdx >= 0 && (long)firstIdx + fileCount <= sec.FileCount, "Invalid TCD dir entry.");
                string dirName = ReadSectionName(version, dirNames, sec.DirNameLength, ref dirNameOff);
                int curNameOff = nameOff;
                for (int f = 0; f < fileCount; f++)
                {
                    if ((f & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                    Size(items.Count + 1L, c.Limits.MaxEntryCount);
                    int entryIndex = firstIdx + f;
                    string baseFile = ReadSectionName(version, fileNames, sec.FileNameLength, ref curNameOff);
                    string combined = string.IsNullOrEmpty(dirName) ? baseFile : $"{dirName.Replace('\\', '/').Trim('/')}/{baseFile}";
                    string entryName = Path.ChangeExtension(combined, sec.Extension);
                    long offset = offsets[entryIndex];
                    long end = offsets[entryIndex + 1];
                    Require(end >= offset, "Invalid TCD entry size.");
                    long size = end - offset;
                    Bounds(offset, size, s.Length);

                    string ext = sec.Extension;
                    int capIdx = entryIndex;
                    items.Add(new Item(entryName, offset, size, Decode: ext switch
                    {
                        ".OGG" => ctx => RestoreOgg(s, offset, size, ctx),
                        ".TSF" or ".TCT" => ctx => OpenScript(s, offset, size, ctx),
                        ".SPD" => ctx => OpenSpd(s, offset, size, capIdx, explicitKey, knownKeys, ctx),
                        _ => null
                    }));
                }
            }
        }
        Require(items.Count > 0, "Empty TCD archive.");
        return items;
    }

    private static string ReadSectionName(int version, byte[] buf, int nameLen, ref int offset)
    {
        Require(offset >= 0 && offset <= buf.Length, "TCD name offset out of range.");
        if (version == 2)
        {
            int nul = Array.IndexOf(buf, (byte)0, offset);
            int end = nul < 0 ? buf.Length : nul;
            string s = Sjis.GetString(buf, offset, end - offset);
            offset = end + 1;
            return s;
        }
        Require(offset + nameLen <= buf.Length, "TCD3 name out of range.");
        string text = Name(buf.AsSpan(offset, nameLen));
        offset += nameLen;
        return text;
    }

    private static byte[] RestoreOgg(IBinarySource s, long offset, long size, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
        int src = 0;
        while (data.Length - src > 0x1B && data.AsSpan(src, 4).SequenceEqual("OggS"u8))
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            int segCount = data[src + 0x1A];
            int pageSize = 0x1B + segCount;
            if (data.Length - src < pageSize) break;
            for (int i = 0; i < segCount; i++)
                pageSize += data[src + 0x1B + i];
            if (pageSize > data.Length - src) break;
            data.AsSpan(src + 0x16, 4).Clear();
            uint crc = ClassicWavHelper.ComputeOggCrc32(data.AsSpan(src, pageSize));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(src + 0x16, 4), crc);
            src += pageSize;
        }
        return data;
    }

    private static byte[] OpenScript(IBinarySource s, long offset, long size, OperationContext ctx)
    {
        Require(size >= 4, "Truncated TCD script entry.");
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        int unpackedSize = Size(s.ReadInt32LE(offset), max);
        byte[] input = Bytes(s, offset + 4, size - 4, max, ctx.CancellationToken);
        byte[] output = new byte[unpackedSize];
        int src = 0, dst = 0, bits = 2;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            bits >>= 1;
            if (bits == 1)
            {
                if (src >= input.Length) break;
                bits = input[src++] | 0x100;
            }
            if ((bits & 1) == 0)
            {
                if (src + 1 >= input.Length) break;
                int count = input[src++];
                int backOff = (input[src++] << 4) | (count >> 4);
                int run = Math.Min((count & 0x0F) + 3, output.Length - dst);
                Require(backOff > 0 && dst - backOff >= 0, "Invalid TCD script back-reference.");
                Wave7Batch1Helper.CopyOverlapped(output, dst - backOff, dst, run);
                dst += run;
            }
            else
            {
                if (src >= input.Length) break;
                output[dst++] = input[src++];
            }
        }
        for (int i = 0; i < output.Length; i++)
            output[i] = Wave2.RotR8(output[i], 1);
        return output;
    }

    private byte[] OpenSpd(
        IBinarySource s, long offset, long size, int entryIndex, int? explicitKey, int[] knownKeys, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
        if (data.Length <= 0x14) return data;

        uint sig = U32(data, 0);
        if (sig is 0x43445053u or 0x38445053u or 0x37445053u) return data;

        byte headerKey = unchecked((byte)(data[0x12] + data[0x10]));
        byte[] trial = (byte[])data.AsSpan(0, 4).ToArray();
        for (int i = 0; i < 4; i++) trial[i] = unchecked((byte)(trial[i] - headerKey));
        if (trial.AsSpan(0, 3).SequenceEqual("SPD"u8) && trial[3] is (byte)'C' or (byte)'8' or (byte)'7')
        {
            trial.CopyTo(data, 0);
            return data;
        }

        int? matchedKey = null;
        if (explicitKey.HasValue)
        {
            if (unchecked(sig + (uint)(explicitKey.Value * (entryIndex + 3))) == 0x43445053u)
                matchedKey = explicitKey.Value;
            else
                throw Protected(false, "tcd_key");
        }
        else
        {
            foreach (int k in knownKeys)
            {
                if (unchecked(sig + (uint)(k * (entryIndex + 3))) == 0x43445053u)
                {
                    matchedKey = k;
                    break;
                }
            }
        }
        if (matchedKey.HasValue && matchedKey.Value != 0)
        {
            int k = matchedKey.Value;
            for (int i = 0; i < 5; i++)
            {
                int w = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i * 4, 4));
                w = unchecked(w + k * (entryIndex + 3 + i));
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4, 4), w);
            }
        }
        return data;
    }

    private static int[] LoadKnownKeys()
    {
        var list = new List<int>();
        if (!Wave6Schemes.TryGetScheme("TCD", out var scheme) ||
            !scheme.TryGetProperty("KnownKeys", out var known) ||
            known.ValueKind != JsonValueKind.Object)
            return [];
        foreach (var p in known.EnumerateObject())
        {
            if (p.Value.TryGetInt32(out int v)) list.Add(v);
        }
        return [.. list];
    }
}

internal sealed class TopCatSpdImage()
    : ClassicImage("image.topcat.spd", "TopCat SPD", "TopCat", ".spd")
{
    private const int MethodLzRle = 0;
    private const int MethodLz = 1;
    private const int MethodLzRleAlpha = 2;
    private const int MethodLzRle2 = 0x100;
    private const int MethodSpdc = 0x101;
    private const int MethodLzRleAlpha2 = 0x102;
    private const int MethodJpeg = 0x103;

    private static ReadOnlySpan<byte> DiffPrefixTable =>
    [
        0x4, 0x4, 0x4, 0x4, 0x4, 0x4, 0x4, 0x4,
        0x5, 0x5, 0x5, 0x5, 0x5, 0x5, 0x5, 0x5,
        0x6, 0x6, 0x6, 0x6, 0x7, 0x7, 0x7, 0x7,
        0xA, 0xB, 0xA, 0xB,
    ];

    private static ReadOnlySpan<byte> DiffLengthsTable =>
    [
        8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8,
        7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
        5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
        5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
    ];

    private static ReadOnlySpan<byte> DiffTable =>
    [
        0x10, 0x0F, 0x0E, 0x0D, 0x0C, 0x0B, 0x0A, 0x09, 0xF7, 0xF6, 0xF5, 0xF4, 0xF3, 0xF2, 0xF1, 0xF0,
        0x08, 0x08, 0x07, 0x07, 0x06, 0x06, 0x05, 0x05, 0xFB, 0xFB, 0xFA, 0xFA, 0xF9, 0xF9, 0xF8, 0xF8,
        0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03,
        0xFD, 0xFD, 0xFD, 0xFD, 0xFD, 0xFD, 0xFD, 0xFD, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
        0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE,
        0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE,
    ];

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out int w, out int h, out int bpp, out int method, out uint unpacked, out byte type)
    {
        w = h = bpp = method = 0;
        unpacked = 0;
        type = 0;
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x14) return false;
        uint dw0 = s.ReadUInt32LE(0);
        if (dw0 is not (0x43445053u or 0x38445053u or 0x37445053u)) return false;
        byte[] hdr = s.ReadBytesAt(0, 0x14);
        uint dw1 = U32(hdr, 4);
        uint dw2 = U32(hdr, 8);
        uint dw3 = U32(hdr, 12);
        uint dw4 = U32(hdr, 16);
        dw3 = unchecked(dw3 - ((dw4 >> 2) & 0xF731u));
        dw2 = unchecked(dw2 - ((dw4 << 2) & 0x137Fu));
        dw1 = unchecked(dw1 - ((dw4 << 4) & 0xFFFFu));
        if (dw2 == 0 || dw3 == 0 || dw2 > l.MaxImageDimension || dw3 > l.MaxImageDimension) return false;
        if ((long)dw2 * dw3 * 4 > l.MaxDecodedImageBytes) return false;
        bpp = (int)(dw1 >> 16);
        method = (int)(dw1 & 0xFFFFu);
        if (bpp is not (24 or 32)) return false;
        if (method is not (MethodLzRle or MethodLz or MethodLzRleAlpha or MethodLzRle2 or MethodSpdc or MethodLzRleAlpha2 or MethodJpeg))
            return false;
        if (method == MethodJpeg && s.Length < 0x18 + 0x3C) return false;
        if (method != MethodJpeg && (dw4 == 0 || dw4 > l.MaxMemoryCacheBytes)) return false;
        w = (int)dw2;
        h = (int)dw3;
        unpacked = dw4;
        type = hdr[3];
        return true;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        TryParseHeader(s, l, out _, out _, out _, out _, out _, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out int width, out int height, out int bpp, out int method, out uint unpacked, out byte spdType),
            "Invalid TopCat SPD header.");
        Pixels(width, height, c.Limits);

        if (method == MethodJpeg)
        {
            long jpegLen = s.Length - 0x18;
            Require(jpegLen >= 0x3C, "Truncated SPD JPEG payload.");
            byte[] jpeg = Bytes(s, 0x18, jpegLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int i = 0; i < 0x3C; i += 4)
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(jpeg.AsSpan(i, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(jpeg.AsSpan(i, 4), unchecked(v + 0xA8961EF1u));
            }
            var (jw, jh, jrgba) = SkiaImageRgba.Decode(jpeg, c.Limits, c.CancellationToken);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(jw, jh, jrgba)]));
        }

        int outLen = Size(unpacked, c.Limits.MaxMemoryCacheBytes);
        byte[] payload = Bytes(s, 0x14, s.Length - 0x14, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] data = new byte[outLen];
        if (method == MethodSpdc)
        {
            UnpackSpdc(payload, data, width, bpp, c.CancellationToken);
            byte[] rgba = bpp == 24 ? Wave6Batch4Helper.Bgr24ToRgba(data, width, height) : Wave6Batch4Helper.Bgra32ToRgba(data);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
        }

        UnpackLz(payload, data, c.CancellationToken);
        if (method == MethodLz)
        {
            int expected = checked(width * height * (bpp / 8));
            Require(data.Length >= expected, "Truncated SPD LZ pixel data.");
            byte[] rgba = bpp == 24 ? Wave6Batch4Helper.Bgr24ToRgba(data, width, height) : Wave6Batch4Helper.Bgra32ToRgba(data);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
        }

        byte[] bgra = new byte[checked(width * height * 4)];
        if (method is MethodLzRle or MethodLzRle2)
        {
            if (spdType == (byte)'7') UnpackRle(data, bgra, 4, 0, 8, c.CancellationToken);
            else UnpackRle(data, bgra, 0, 8, 12, c.CancellationToken);
        }
        else if (spdType == (byte)'8') UnpackSpdAlpha(data, bgra, 8, c.CancellationToken);
        else if (spdType == (byte)'7') UnpackSpdAlpha(data, bgra, 4, c.CancellationToken);
        else UnpackRleAlpha(data, bgra, c.CancellationToken);

        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, Wave6Batch4Helper.Bgra32ToRgba(bgra))]));
    }

    private static void UnpackLz(byte[] input, byte[] output, CancellationToken ct)
    {
        int src = 0, dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    if (src >= input.Length) return;
                    output[dst++] = input[src++];
                }
                else
                {
                    if (src + 1 >= input.Length) return;
                    int lo = input[src++];
                    int hi = input[src++];
                    int backOff = (lo >> 4) | (hi << 4);
                    int count = Math.Min(3 + (lo & 0x0F), output.Length - dst);
                    Require(backOff > 0 && dst - backOff >= 0, "Invalid SPD LZ back-reference.");
                    Wave7Batch1Helper.CopyOverlapped(output, dst - backOff, dst, count);
                    dst += count;
                }
            }
        }
    }

    private static void UnpackRle(byte[] src, byte[] bgra, int rgbPos, int skipPos, int ctlSrc, CancellationToken ct)
    {
        Require(rgbPos + 4 <= src.Length && skipPos + 4 <= src.Length, "Truncated SPD RLE header.");
        int rgbSrc = I32(src, rgbPos);
        bool skip = I32(src, skipPos) == 0;
        int dst = 0;
        while (dst < bgra.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(ctlSrc + 4 <= src.Length, "Truncated SPD RLE count.");
            int n = I32(src, ctlSrc);
            ctlSrc += 4;
            Require(n >= 0 && (long)dst + (long)n * 4L <= bgra.Length, "SPD RLE overflow.");
            if (skip)
            {
                dst += n * 4;
            }
            else
            {
                Require(rgbSrc >= 0 && (long)rgbSrc + (long)n * 3L <= src.Length, "SPD RLE pixel overflow.");
                for (int i = 0; i < n; i++)
                {
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = 0xFF;
                }
            }
            skip = !skip;
        }
    }

    private static void UnpackRleAlpha(byte[] src, byte[] bgra, CancellationToken ct)
    {
        Require(src.Length >= 8, "Truncated SPD RLE alpha header.");
        int rgbSrc = I32(src, 0);
        int ctlSrc = 8;
        int dst = 0;
        while (dst < bgra.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(ctlSrc + 2 <= src.Length, "Truncated SPD RLE alpha control.");
            int word = U16(src, ctlSrc);
            ctlSrc += 2;
            int control = word >> 14;
            int count = word & 0x3FFF;
            Require((long)dst + (long)count * 4L <= bgra.Length, "SPD RLE alpha overflow.");
            if (control == 0)
            {
                dst += count * 4;
            }
            else
            {
                Require(rgbSrc >= 0 && (long)rgbSrc + (long)count * 3L <= src.Length, "SPD RLE alpha pixel overflow.");
                if (control != 1) Require(ctlSrc + count <= src.Length, "SPD RLE alpha value overflow.");
                for (int i = 0; i < count; i++)
                {
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = control == 1 ? (byte)0xFF : src[ctlSrc++];
                }
            }
        }
    }

    private static void UnpackSpdAlpha(byte[] src, byte[] bgra, int ctlSrc, CancellationToken ct)
    {
        Require(src.Length >= 4, "Truncated SPD alpha header.");
        int rgbSrc = I32(src, 0);
        int dst = 0;
        while (dst < bgra.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(ctlSrc < src.Length, "Truncated SPD alpha control.");
            int control = src[ctlSrc++];
            if (control == 0)
            {
                Require(ctlSrc < src.Length, "Truncated SPD alpha skip count.");
                int count = src[ctlSrc++] + 1;
                Require((long)dst + count * 4L <= bgra.Length, "SPD alpha skip overflow.");
                dst += count * 4;
            }
            else if (control == 1)
            {
                Require(ctlSrc < src.Length, "Truncated SPD alpha opaque count.");
                int count = src[ctlSrc++] + 1;
                Require(rgbSrc >= 0 && (long)rgbSrc + count * 3L <= src.Length && (long)dst + count * 4L <= bgra.Length,
                    "SPD alpha opaque overflow.");
                for (int i = 0; i < count; i++)
                {
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = src[rgbSrc++];
                    bgra[dst++] = 0xFF;
                }
            }
            else
            {
                Require(rgbSrc >= 0 && rgbSrc + 3 <= src.Length && dst + 4 <= bgra.Length, "SPD alpha pixel overflow.");
                bgra[dst++] = src[rgbSrc++];
                bgra[dst++] = src[rgbSrc++];
                bgra[dst++] = src[rgbSrc++];
                bgra[dst++] = unchecked((byte)-control);
            }
        }
    }

    private static void UnpackSpdc(byte[] input, byte[] output, int width, int bpp, CancellationToken ct)
    {
        int pixelSize = bpp / 8;
        int stride = checked(width * pixelSize);
        Require(output.Length >= pixelSize && output.Length % pixelSize == 0, "Invalid SPDC output size.");

        Span<int> offsetTable = stackalloc int[28];
        int t = 0;
        while (t < 16) offsetTable[t++] = -pixelSize;
        while (t < 24) offsetTable[t++] = -stride;
        while (t < 26) offsetTable[t++] = -stride - pixelSize;
        while (t < 28) offsetTable[t++] = -stride + pixelSize;

        int srcPos = 0, bitBuf = 0, cachedBits = 0;
        int GetBits(int count, bool peek = false)
        {
            while (cachedBits < count)
            {
                int b = srcPos < input.Length ? input[srcPos++] : 0;
                bitBuf = (bitBuf << 8) | b;
                cachedBits += 8;
            }
            int mask = count == 32 ? -1 : (1 << count) - 1;
            int left = cachedBits - count;
            if (!peek) cachedBits = left;
            return (bitBuf >> left) & mask;
        }

        int dst = 0;
        for (int i = 0; i < pixelSize; i++) output[dst++] = (byte)GetBits(8);

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int x = GetBits(5, peek: true);
            if (x > 0x1B)
            {
                GetBits(3);
                output[dst + 2] = (byte)GetBits(8);
                output[dst + 1] = (byte)GetBits(8);
                output[dst] = (byte)GetBits(8);
            }
            else
            {
                int refPos = dst + offsetTable[x];
                Require(refPos >= 0 && refPos + 2 < output.Length, "Invalid SPDC reference offset.");
                output[dst] = output[refPos];
                output[dst + 1] = output[refPos + 1];
                output[dst + 2] = output[refPos + 2];

                int prefixInfo = DiffPrefixTable[x];
                GetBits(prefixInfo >> 1);
                if ((prefixInfo & 1) != 0)
                {
                    int i1 = GetBits(8, peek: true);
                    int l1 = DiffLengthsTable[i1];
                    int i2 = GetBits(8 + l1, peek: true) & 0xFF;
                    int l2 = DiffLengthsTable[i2];
                    int i3 = GetBits(8 + l1 + l2, peek: true) & 0xFF;
                    int l3 = DiffLengthsTable[i3];

                    byte d1 = DiffTable[i1];
                    output[dst] = unchecked((byte)(output[dst] + d1));
                    output[dst + 1] = unchecked((byte)(output[dst + 1] + d1 + DiffTable[i2]));
                    output[dst + 2] = unchecked((byte)(output[dst + 2] + d1 + DiffTable[i3]));
                    GetBits(l1 + l2 + l3);
                }
            }
            dst += pixelSize;
        }
    }
}
