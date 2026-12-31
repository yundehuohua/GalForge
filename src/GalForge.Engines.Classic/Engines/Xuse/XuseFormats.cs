// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Xuse/ImageP.cs
using System.Numerics;

namespace GalForge.Engines.Classic;

// Xuse BIN audio/resource archive (ref ArcFormats/Xuse/ArcBIN.cs)
public sealed class XuseBinArchiveFormat()
    : ClassicArchive("archive.xuse.bin", "Xuse BIN", "Xuse / ETERNAL", ".bin")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string ext = Path.GetExtension(name);
        if (ext.Length != 0 && !ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x14) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        if (s.ReadUInt32LE(0) != 1u) return false;

        uint firstOff = s.ReadUInt32LE(8);
        if (firstOff <= 0x14 || firstOff >= s.Length || firstOff > int.MaxValue) return false;
        int indexSize = (int)(firstOff - 4);
        if ((indexSize & 0x0F) != 0) return false;
        int count = indexSize / 0x10;
        if (count <= 0 || count > l.MaxEntryCount) return false;

        uint firstSize = s.ReadUInt32LE(4);
        if (firstSize < 4 || (long)firstOff + firstSize > s.Length) return false;
        if (firstOff + 4L > l.MaxProbeBytes) return false;
        byte[] head = new byte[(int)Math.Min(12, Math.Min(firstSize, (uint)(l.MaxProbeBytes - firstOff)))];
        s.ReadExactlyAt(firstOff, head);
        if (Wave6Batch5Helper.DetectExtWithId3(head) == ".bin") return false;

        long checkLimit = Math.Min(count, 16);
        uint lastOff = 0;
        for (int i = 0; i < checkLimit; i++)
        {
            long pos = 4L + i * 0x10L;
            if (pos + 8 > l.MaxProbeBytes && i > 0) break;
            uint off = s.ReadUInt32LE(pos + 4);
            if (off == 0) break;
            if (off <= lastOff || off >= s.Length) return false;
            uint size = s.ReadUInt32LE(pos);
            if ((long)off + size > s.Length) return false;
            lastOff = off;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint firstOff = s.ReadUInt32LE(8);
        Require(firstOff > 0x14 && firstOff < s.Length && (firstOff - 4) % 0x10 == 0, "Invalid Xuse BIN header.");
        int count = Size((firstOff - 4L) / 0x10L, c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "xuse");
        var items = new List<Item>(count);
        long indexOff = 4;
        uint lastOff = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint size = s.ReadUInt32LE(indexOff);
            uint off = s.ReadUInt32LE(indexOff + 4);
            if (off == 0) break;
            Require(off > lastOff, "Non-monotonic Xuse BIN offset.");
            Bounds(off, size, s.Length);
            byte[] head = s.ReadBytesAt(off, (int)Math.Min(16, size));
            string ext = Wave6Batch5Helper.DetectExtWithId3(head);
            items.Add(new($"{baseName}#{i:D4}{ext}", off, size));
            lastOff = off;
            indexOff += 0x10;
        }
        return items;
    }
}

// Xuse GD archive with companion DLL offset table (ref ArcFormats/Xuse/ArcGD.cs)
public sealed class XuseGdArchiveFormat()
    : ClassicFormat("archive.xuse.gd", "Xuse GD", "Xuse / ETERNAL", ".gd"), IArchiveFormat
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 16 || l.MaxProbeBytes < 16) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        int count = s.ReadInt32LE(0);
        return count > 0 && count <= l.MaxEntryCount && (count & 0xFFFF) != 0x5A4D;
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Xuse GD header.");
            string dllName = Path.GetFileName(Path.ChangeExtension(virtualName, ".dll"));
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Xuse GD requires companion '{dllName}'.");

            var opened = await context.CompanionResolver.TryOpenCompanionAsync(dllName, context).ConfigureAwait(false);
            if (!opened.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing Xuse GD companion '{dllName}'.");

            byte[] idx;
            using (var idxSrc = opened.Value)
            {
                Require(idxSrc.Length >= 12, "Truncated Xuse GD companion index.");
                idx = Bytes(idxSrc, 0, idxSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);
            }

            string baseName = Wave6Batch5Helper.StemOrDefault(virtualName, "gd");
            var items = new List<Wave6Batch5Helper.SessionItem>();
            int pos = 4;
            uint lastOff = 3;
            int n = 0;
            while (pos + 8 <= idx.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                uint off = U32(idx, pos);
                uint size = U32(idx, pos + 4);
                Require(off > lastOff, "Non-monotonic Xuse GD offset.");
                Bounds(off, size, source.Length);
                Size(items.Count + 1L, context.Limits.MaxEntryCount);
                byte[] head = source.ReadBytesAt(off, (int)Math.Min(16, size));
                string ext = Wave6Batch5Helper.DetectExtWithId3(head);
                long capturedOff = off, capturedSize = size;
                items.Add(new($"{baseName}#{n++:D5}{ext}", capturedOff, capturedSize, capturedSize,
                    _ => source.Slice(capturedOff, capturedSize)));
                lastOff = off;
                pos += 8;
            }
            Require(items.Count > 0, "Empty Xuse GD archive.");
            return Result<IArchiveSession>.Ok(new Wave6Batch5Helper.CustomSession(this, virtualName, source, items));
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(e, virtualName);
        }
    }
}

// Xuse extensionless BG bitmap archive (ref ArcFormats/Xuse/ArcNT.cs)
public sealed class XuseBgArchiveFormat()
    : ClassicArchive("archive.xuse.bg", "Xuse BG Bitmap Archive", "Xuse / ETERNAL")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Path.GetExtension(name).Length != 0) return false;
        string file = Path.GetFileName(name);
        if (!file.StartsWith("bg00", StringComparison.OrdinalIgnoreCase) &&
            !file.StartsWith("sbg", StringComparison.OrdinalIgnoreCase))
            return false;
        long entrySize = file.StartsWith("sbg", StringComparison.OrdinalIgnoreCase) ? 0x96400L : 0x4B400L;
        if (s.Length < entrySize || s.Length % entrySize != 0) return false;
        long count = s.Length / entrySize;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] head = new byte[(int)Math.Min(16, l.MaxProbeBytes)];
        if (head.Length == 0) return false;
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;
        if (entrySize <= l.MaxProbeBytes)
        {
            byte[] pal = new byte[0x400];
            s.ReadExactlyAt(entrySize - 0x400, pal);
            foreach (byte b in pal) { if (b != 0) return true; }
            return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string file = Path.GetFileName(name);
        bool isTall = file.StartsWith("sbg", StringComparison.OrdinalIgnoreCase);
        long entrySize = isTall ? 0x96400L : 0x4B400L;
        int height = isTall ? 960 : 480;
        int count = Size(s.Length / entrySize, c.Limits.MaxEntryCount);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = i * entrySize;
            items.Add(new($"{file}#{i:D4}.bmp", off, entrySize, checked(54L + entrySize), ctx =>
            {
                byte[] raw = Bytes(s, off, entrySize, ctx.Limits.MaxDecodedImageBytes, ctx.CancellationToken);
                return BuildIndexed8Bmp(640, height, raw);
            }));
        }
        return items;
    }

    private static byte[] BuildIndexed8Bmp(int width, int height, byte[] raw)
    {
        int pixelBytes = checked(width * height);
        int headerSize = 54 + 0x400;
        byte[] bmp = new byte[headerSize + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 8);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytes);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(46, 4), 256);
        Buffer.BlockCopy(raw, pixelBytes, bmp, 54, 0x400);
        Buffer.BlockCopy(raw, 0, bmp, headerSize, pixelBytes);
        return bmp;
    }
}

// Xuse extensionless H bitmap archive with 1-bit alpha mask (ref ArcFormats/Xuse/ArcNT.cs)
public sealed class XuseHArchiveFormat()
    : ClassicArchive("archive.xuse.h", "Xuse H Bitmap Archive", "Xuse / ETERNAL")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Path.GetExtension(name).Length != 0) return false;
        string file = Path.GetFileName(name);
        if (!file.StartsWith("H", StringComparison.OrdinalIgnoreCase)) return false;
        long entrySize = file.EndsWith("W", StringComparison.Ordinal) ? 0x2A700L : 0x25480L;
        if (s.Length < entrySize || s.Length % entrySize != 0) return false;
        long count = s.Length / entrySize;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        byte[] head = new byte[(int)Math.Min(16, l.MaxProbeBytes)];
        if (head.Length == 0) return false;
        s.ReadExactlyAt(0, head);
        if (Wave6Batch5Helper.StartsWithStandardMagic(head)) return false;
        if (entrySize <= l.MaxProbeBytes)
        {
            byte[] pal = new byte[0x400];
            s.ReadExactlyAt(entrySize - 0x400, pal);
            foreach (byte b in pal) { if (b != 0) return true; }
            return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string file = Path.GetFileName(name);
        bool isWide = file.EndsWith("W", StringComparison.Ordinal);
        long entrySize = isWide ? 0x2A700L : 0x25480L;
        int width = isWide ? 320 : 280;
        const int height = 480;
        int count = Size(s.Length / entrySize, c.Limits.MaxEntryCount);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            long off = i * entrySize;
            items.Add(new($"{file}#{i:D4}.png", off, entrySize, null, ctx =>
            {
                byte[] raw = Bytes(s, off, entrySize, ctx.Limits.MaxDecodedImageBytes, ctx.CancellationToken);
                return DecodeToPng(raw, width, height, ctx.CancellationToken);
            }));
        }
        return items;
    }

    private static byte[] DecodeToPng(byte[] raw, int width, int height, CancellationToken ct)
    {
        int alphaStride = (width / 8 + 1) & -2;
        int pixelLen = width * height;
        int alphaBase = pixelLen;
        int palBase = raw.Length - 0x400;
        byte[] rgba = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int sy = height - 1 - y;
            int srcRow = sy * width;
            int aRow = alphaBase + sy * alphaStride;
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int cp = palBase + raw[srcRow + x] * 4;
                int dp = dstRow + x * 4;
                rgba[dp] = raw[cp + 2];
                rgba[dp + 1] = raw[cp + 1];
                rgba[dp + 2] = raw[cp];
                int aBit = (raw[aRow + (x >> 3)] << (x & 7)) & 0x80;
                rgba[dp + 3] = (byte)(aBit == 0 ? 0xFF : 0);
            }
        }
        return Wave6Batch5Helper.EncodeRgbaPng(width, height, rgba, ct);
    }
}

// Xuse WAG / GAF4 v2 resource archive (ref ArcFormats/Xuse/ArcWAG.cs)
public sealed class XuseWagArchiveFormat()
    : ClassicArchive("archive.xuse.wag", "Xuse WAG", "Xuse / ETERNAL", ".wag", ".4ag", ".004")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("WAG@"u8, 0), U32("GAF4"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x4E || l.MaxProbeBytes < 0x4A) return false;
        bool isWag = Magic(s, "WAG@"u8);
        bool isGaf4 = Magic(s, "GAF4"u8);
        if (!isWag && !isGaf4) return false;
        ushort version = s.ReadUInt16LE(4);
        if (isWag ? version is not (0x0200 or 0x0300) : version != 0x0200)
            return false;
        uint count = s.ReadUInt32LE(0x46);
        if (count == 0 || count > (uint)l.MaxEntryCount) return false;
        return 0x4AL + (long)count * 4L <= s.Length && s.ReadUInt8(6) != 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        ushort version = s.ReadUInt16LE(4);
        int count = Size(s.ReadUInt32LE(0x46), c.Limits.MaxEntryCount);
        byte[] title = Bytes(s, 6, 0x40, 0x40, c.CancellationToken);
        int titleLen = title.AsSpan().IndexOf((byte)0);
        if (titleLen < 0) titleLen = title.Length;

        string? overrideKey = Key(c, "xuse_wag_key");
        string arcName = string.IsNullOrEmpty(overrideKey) ? Path.GetFileName(name) : overrideKey;
        if (version != 0x0200) arcName = arcName.ToLowerInvariant();
        string baseName = Wave6Batch5Helper.StemOrDefault(arcName, "wag");

        byte[] arcNameBytes = Sjis.GetBytes(arcName);
        byte[] nameKey = GenerateKey(arcNameBytes, arcNameBytes.Length);
        uint indexOff = 0x200;
        for (int i = 0; i < nameKey.Length; i++) indexOff = unchecked(indexOff + nameKey[i]);
        for (int i = 0; i < nameKey.Length; i++) indexOff = BitOperations.RotateRight(indexOff ^ nameKey[i], 1);
        for (int i = 0; i < nameKey.Length; i++) indexOff = BitOperations.RotateRight(indexOff ^ nameKey[i], 1);
        indexOff = (indexOff % 0x401u) + 0x4Au;

        int indexLen = Size(checked((long)count * 4L), c.Limits.MaxIndexBytes);
        byte[] index = Bytes(s, indexOff, indexLen, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] indexKey = new byte[index.Length];
        for (int i = 0; i < indexKey.Length; i++)
        {
            int v = nameKey[(i + 1) % nameKey.Length] ^ unchecked(nameKey[i % nameKey.Length] + i);
            indexKey[i] = unchecked((byte)(count + v));
        }
        Decrypt(indexOff, indexKey, index);

        byte[] dataKey = GenerateKey(title, titleLen);
        var items = new List<Item>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        uint nextOff = U32(index, 0);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint entryOff = nextOff;
            Require(entryOff < s.Length, "WAG entry offset out of range.");
            nextOff = i + 1 == count ? (uint)s.Length : U32(index, (i + 1) * 4);
            Require(nextOff >= entryOff, "Non-monotonic WAG entry offsets.");
            uint entrySize = nextOff - entryOff;

            var (rawName, dataOff, dataSize) = version == 0x0200
                ? ParseV2(s, dataKey, entryOff, entrySize, c.CancellationToken)
                : ParseV3(s, dataKey, entryOff, entrySize, c.CancellationToken);

            Bounds(dataOff, dataSize, s.Length);
            string fallback = $"{baseName}#{i:D4}";
            string entryName = Wave6Batch5Helper.Deduplicate(
                Wave6Batch5Helper.SanitizeName(rawName ?? fallback, fallback), used, nextSuffix);
            long capturedOff = dataOff, capturedSize = dataSize;
            items.Add(new(entryName, capturedOff, capturedSize, capturedSize, ctx =>
            {
                byte[] payload = Bytes(s, capturedOff, capturedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                Decrypt((uint)capturedOff, dataKey, payload);
                return payload;
            }));
        }
        return items;
    }

    private static (string? Name, long DataOff, long DataSize) ParseV2(
        IBinarySource s, byte[] dataKey, uint entryOff, uint entrySize, CancellationToken ct)
    {
        byte[] hdr = Bytes(s, entryOff, 8, 8, ct);
        Decrypt(entryOff, dataKey, hdr);
        uint dataSize = U32(hdr, 0);
        int nameLen = I32(hdr, 4);
        Require(dataSize < entrySize && nameLen >= 0 && nameLen <= 4096, "Invalid WAG v2 entry header.");
        long payloadOff = entryOff + 0x10L;
        string? name = null;
        if (nameLen > 0)
        {
            byte[] nbuf = Bytes(s, checked(payloadOff + dataSize), nameLen, 4096, ct);
            Decrypt((uint)(payloadOff + dataSize), dataKey, nbuf);
            if (nbuf[^1] == (byte)'|') nameLen--;
            name = NameLenient(nbuf.AsSpan(0, nameLen));
        }
        return (name, payloadOff, dataSize);
    }

    private static (string? Name, long DataOff, long DataSize) ParseV3(
        IBinarySource s, byte[] dataKey, uint entryOff, uint entrySize, CancellationToken ct)
    {
        byte[] hdr = Bytes(s, entryOff, 8, 8, ct);
        Decrypt(entryOff, dataKey, hdr);
        Require(hdr.AsSpan(0, 4).SequenceEqual("DSET"u8), "Invalid WAG v3 DSET tag.");
        int chunkCount = I32(hdr, 4);
        Require(chunkCount is > 0 and <= 1024, "Invalid WAG v3 chunk count.");
        long chunkOff = entryOff + 10L;
        long outOff = entryOff, outSize = entrySize;
        bool hasPict = false;
        string? filename = null;
        for (int ch = 0; ch < chunkCount; ch++)
        {
            ct.ThrowIfCancellationRequested();
            byte[] chdr = Bytes(s, chunkOff, 8, 8, ct);
            Decrypt((uint)chunkOff, dataKey, chdr);
            int chunkSize = I32(chdr, 4);
            Require(chunkSize > 0, "Invalid WAG v3 chunk size.");
            if (chdr.AsSpan(0, 4).SequenceEqual("PICT"u8))
            {
                if (!hasPict)
                {
                    Require(chunkSize >= 6, "Invalid WAG v3 PICT chunk.");
                    hasPict = true;
                    outOff = chunkOff + 0x10L;
                    outSize = chunkSize - 6L;
                }
            }
            else if (filename is null && chdr.AsSpan(0, 4).SequenceEqual("FTAG"u8))
            {
                Require(chunkSize >= 2, "Invalid WAG v3 FTAG chunk.");
                byte[] nbuf = Bytes(s, chunkOff + 10L, chunkSize - 2, 4096, ct);
                Decrypt((uint)(chunkOff + 10L), dataKey, nbuf);
                filename = StripDrivePrefix(NameLenient(nbuf));
            }
            chunkOff = checked(chunkOff + 10L + chunkSize);
        }
        return (filename, outOff, outSize);
    }

    private static string StripDrivePrefix(string path)
    {
        int colon = path.IndexOf(':');
        if (colon >= 0) path = path[(colon + 1)..];
        while (path.StartsWith("..\\", StringComparison.Ordinal) || path.StartsWith("../", StringComparison.Ordinal))
            path = path[3..];
        return path.TrimStart('\\', '/');
    }

    private static byte[] GenerateKey(byte[] keyword, int length)
    {
        Require(length > 0 && length <= keyword.Length, "Invalid WAG key seed.");
        int hash = 0;
        for (int i = 0; i < length; i++)
            hash = unchecked((((sbyte)keyword[i] + i) ^ hash) + length);
        int keyLen = (hash & 0xFF) + 0x40;
        for (int i = 0; i < length; i++)
            hash = unchecked(hash + (sbyte)keyword[i]);
        byte[] key = new byte[keyLen--];
        key[1] = (byte)(hash >> 8);
        hash &= 0x0F;
        key[0] = (byte)hash;
        key[2] = 0x46;
        key[3] = 0x88;
        for (int i = 4; i < keyLen; i++)
        {
            hash = unchecked(hash + ((((sbyte)keyword[i % length] ^ hash) + i) & 0xFF));
            key[i] = (byte)hash;
        }
        return key;
    }

    private static void Decrypt(uint offset, byte[] key, byte[] data)
    {
        uint keyLast = (uint)(key.Length - 1);
        Require(keyLast > 0, "Invalid WAG key length.");
        for (uint i = 0; i < data.Length; i++)
            data[i] ^= key[(offset + i) % keyLast];
    }
}

// Xuse WVB audio resource archive (ref ArcFormats/Xuse/ArcWVB.cs)
public sealed class XuseWvbArchiveFormat()
    : ClassicArchive("archive.xuse.wvb", "Xuse WVB", "Xuse / ETERNAL", ".wvb")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x18) return false;
        if (Wave6Batch5Helper.IsAllZeroOrStandard(s, l)) return false;
        long firstOff = (long)s.ReadInt32LE(4) - 1;
        if (firstOff < 8 || firstOff >= s.Length || (firstOff & 7) != 0) return false;
        long count = firstOff / 8;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        uint rawSize = s.ReadUInt32LE(0);
        if (rawSize < 24 || (long)rawSize - 8 > s.Length - firstOff) return false;
        if (firstOff + 4L > l.MaxProbeBytes) return false;
        uint fmtSize = s.ReadUInt32LE(firstOff);
        if (fmtSize is < 16 or > 64) return false;
        long dataTagOff = firstOff + 4L + fmtSize;
        return dataTagOff + 4 <= s.Length && dataTagOff + 4 <= l.MaxProbeBytes && Magic(s, "data"u8, dataTagOff);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long firstOff = (long)s.ReadInt32LE(4) - 1;
        Require(firstOff >= 8 && firstOff < s.Length && (firstOff & 7) == 0, "Invalid WVB header.");
        int count = Size(firstOff / 8, c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "wvb");
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long pos = i * 8L;
            uint rawSize = s.ReadUInt32LE(pos);
            uint off = s.ReadUInt32LE(pos + 4);
            if (off == 0) break;
            Require(rawSize >= 8 && off >= 1, "Invalid WVB entry.");
            long dataOff = off - 1L;
            long dataSize = rawSize - 8L;
            Bounds(dataOff, dataSize, s.Length);
            items.Add(new($"{baseName}#{i:D2}.wav", dataOff, dataSize, checked(dataSize + 16L), ctx =>
            {
                byte[] wav = new byte[checked(16 + Size(dataSize, ctx.Limits.MaxMemoryCacheBytes - 16))];
                "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), checked((uint)(dataSize + 8)));
                "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
                s.ReadExactlyAt(dataOff, wav.AsSpan(16, (int)dataSize));
                return wav;
            }));
        }
        return items;
    }
}

// Xuse MIKO / XARC v1001 archive (ref ArcFormats/Xuse/ArcXuse.cs)
public sealed class XuseMikoArchiveFormat()
    : ClassicArchive("archive.xuse.miko", "Xuse MIKO / XARC v2", "Xuse / ETERNAL", ".arc", ".xarc")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("MIKO"u8, 0), U32("XARC"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x28) return false;
        if (!Magic(s, "MIKO"u8) && !Magic(s, "XARC"u8)) return false;
        if (s.ReadUInt16LE(0x0A) != 0x1001) return false;
        uint count = s.ReadUInt32LE(0x10);
        if (count == 0 || count > (uint)l.MaxEntryCount) return false;
        return Magic(s, "DFNM"u8, 0x16) && Magic(s, "NDIX"u8, 0x24);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(s.ReadUInt16LE(0x0A) == 0x1001, "Unsupported Xuse archive version.");
        int mode = s.ReadInt32LE(0x0C);
        if ((mode & 0x0F) != 0)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported Xuse archive mode.");
        int count = Size(s.ReadInt32LE(0x10), c.Limits.MaxEntryCount);
        Require(Magic(s, "DFNM"u8, 0x16), "Missing Xuse DFNM tag.");
        long cadrOff = Wave2.I64At(s, 0x1A);
        long ndixOff = 0x24;
        Require(Magic(s, "NDIX"u8, ndixOff), "Missing Xuse NDIX tag.");
        long filenamesOff = checked(ndixOff + 8L + 16L * count);
        Require(Magic(s, "CTIF"u8, filenamesOff), "Missing Xuse CTIF tag.");
        long cadrSize = checked(6L + 12L * count);
        Bounds(cadrOff, cadrSize, s.Length);
        Require(Magic(s, "CADR"u8, cadrOff), "Missing Xuse CADR tag.");

        var items = new List<Item>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long curNdix = ndixOff + 6;
        long curCadr = cadrOff + 6;

        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint nameRecOff = s.ReadUInt32LE(curNdix);
            Bounds(nameRecOff, 10, s.Length);
            Require(s.ReadUInt16LE(nameRecOff) == 0x1001, "Invalid Xuse name entry version.");
            int nameLen = s.ReadUInt16LE(nameRecOff + 6);
            Bounds(nameRecOff + 0x0A, nameLen, s.Length);
            byte[] nbuf = Bytes(s, nameRecOff + 0x0A, nameLen, c.Limits.MaxMetadataBytes, c.CancellationToken);
            for (int n = 0; n < nbuf.Length; n++) nbuf[n] ^= 0x56;
            string entryName = Wave6Batch5Helper.Deduplicate(
                Wave6Batch5Helper.SanitizeName(NameLenient(nbuf), $"entry_{i:D4}"), used, nextSuffix);

            long dataChunkOff = Wave2.I64At(s, curCadr);
            Bounds(dataChunkOff, 0x1E, s.Length);
            Require(Magic(s, "DATA"u8, dataChunkOff), "Missing Xuse DATA chunk tag.");
            uint dataSize = s.ReadUInt32LE(dataChunkOff + 0x18);
            long payloadOff = dataChunkOff + 0x1E;
            Bounds(payloadOff, dataSize, s.Length);
            items.Add(new(entryName, payloadOff, dataSize));
            curNdix += 8;
            curCadr += 12;
        }
        return items;
    }
}

// Xuse KOTORI encrypted audio archive (ref ArcFormats/Xuse/ArcXuse.cs)
public sealed class XuseKotoriArchiveFormat()
    : ClassicArchive("archive.xuse.kotori", "Xuse KOTORI", "Xuse / ETERNAL", ".bin")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("KOTORI"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1E || l.MaxProbeBytes < 0x18) return false;
        if (!Magic(s, "KOTORI"u8)) return false;
        if (s.ReadInt32LE(6) != 0x001A1A00 || s.ReadInt32LE(0x10) != 0x0100A618) return false;
        int count = s.ReadUInt16LE(0x14);
        return count > 0 && count <= l.MaxEntryCount && 0x18L + (count - 1L) * 6L + 4L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(0x14), c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "kotori");
        var items = new List<Item>(count);
        long curOffPos = 0x18;
        long nextOff = s.ReadUInt32LE(curOffPos);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            long entryOff = nextOff;
            if (i + 1 < count)
            {
                curOffPos += 6;
                nextOff = s.ReadUInt32LE(curOffPos);
            }
            else
            {
                nextOff = s.Length;
            }
            Require(nextOff >= entryOff, "Non-monotonic KOTORI entry offsets.");
            long size = nextOff - entryOff;
            Bounds(entryOff, size, s.Length);
            bool enc = size >= 0x32 && Magic(s, "KOTORi"u8, entryOff) &&
                       s.ReadInt32LE(entryOff + 6) == 0x001A1A00 &&
                       s.ReadInt32LE(entryOff + 0x10) == 0x0100A618;
            long capturedOff = entryOff, capturedSize = size;
            if (enc)
            {
                items.Add(new($"{baseName}#{i:D4}.ogg", capturedOff, capturedSize, capturedSize - 0x32, ctx =>
                {
                    byte[] key = Bytes(s, capturedOff + 0x20, 0x10, 0x10, ctx.CancellationToken);
                    byte[] data = Bytes(s, capturedOff + 0x32, capturedSize - 0x32, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    for (int k = 0; k < data.Length; k++) data[k] ^= key[k & 0x0F];
                    return data;
                }));
            }
            else
            {
                items.Add(new($"{baseName}#{i:D4}.ogg", capturedOff, capturedSize));
            }
        }
        return items;
    }
}

public sealed class XuseP4agImageDecoder() : ClassicImage("image.xuse.p4ag", "Xuse P4AG", "Xuse", ".p")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("NG\r\n\x1A\n"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 6 && s.Length >= 6 && Magic(s, "NG\r\n\x1A\n"u8);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] rest = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] png = new byte[rest.Length + 2];
        png[0] = 0x89; png[1] = 0x50;
        Buffer.BlockCopy(rest, 0, png, 2, rest.Length);
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
