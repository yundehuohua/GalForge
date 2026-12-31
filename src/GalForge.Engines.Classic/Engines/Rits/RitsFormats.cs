// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Rit's SAF (v5/v6)
public sealed class RitsSafArchiveFormat() : ClassicArchive("archive.rits.saf", "Rit's SAF", "Rits", ".saf")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 36 || l.MaxProbeBytes < 8) return false;
        int id = s.ReadInt16LE(0);
        int count = s.ReadInt16LE(2);
        if ((id & 0xFF00) is not (0x500 or 0x600) || (id & 0xFF) > 3) return false;
        if (count <= 0 || count > l.MaxEntryCount) return false;
        if ((id & 0xFF00) == 0x500)
            return 4L + (long)count * 32L <= s.Length && 4L + (long)count * 32L <= l.MaxIndexBytes;
        int namesLen = s.ReadInt32LE(4);
        return namesLen > 0 && 8L + (long)count * 16L + namesLen <= s.Length &&
               8L + (long)count * 16L + namesLen <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int id = s.ReadInt16LE(0);
        int count = Size(s.ReadInt16LE(2), c.Limits.MaxEntryCount);
        bool isV6 = (id & 0xFF00) == 0x600;
        bool encrypted = (id & 1) != 0;
        bool lzss = (id & 2) != 0;

        byte[] index;
        byte[]? namesBuf = null;
        if (!isV6)
        {
            index = Bytes(s, 4, (long)count * 32L, c.Limits.MaxIndexBytes);
            if (encrypted) DecryptIndex(index, count, 0x20, 0xDF);
        }
        else
        {
            int namesLen = Size(s.ReadInt32LE(4), c.Limits.MaxIndexBytes);
            index = Bytes(s, 8, (long)count * 16L, c.Limits.MaxIndexBytes);
            namesBuf = Bytes(s, 8L + (long)count * 16L, namesLen, c.Limits.MaxIndexBytes);
            if (encrypted)
            {
                DecryptIndex(index, count, 0x10, 0xEF);
                byte key = 0xFF;
                for (int i = 0; i < namesBuf.Length; i++) namesBuf[i] ^= key--;
            }
        }

        int entrySize = isV6 ? 16 : 32;
        int offPos = isV6 ? 4 : 0x14;
        int sizePos = isV6 ? 8 : 0x18;
        int unpackedPos = isV6 ? 12 : 0x1C;
        int dirIdxPos = isV6 ? 4 : 0x14;
        int dirCntPos = isV6 ? 12 : 0x1C;

        bool IsDir(int pos) => isV6 ? index[pos + 3] > 0x7F : index[pos] > 0x7F;
        string ReadEntryName(int pos)
        {
            if (isV6)
            {
                int nameOff = I32(index, pos) & 0x7FFFFFFF;
                Require(namesBuf is not null && nameOff >= 0 && nameOff < namesBuf.Length, "Invalid SAF v6 name offset.");
                int len = Wave5Shared.ReadCStringLength(namesBuf!, nameOff, namesBuf!.Length - nameOff);
                return NameLenient(namesBuf!.AsSpan(nameOff, len));
            }
            index[pos] &= 0x7F;
            return NameLenient(index.AsSpan(pos, 0x14)).TrimEnd();
        }

        var items = new List<Item>(count);
        bool ignoreDirs = !IsDir(0);
        void ReadDir(string dirName, int startIdx, int entryCount, int depth)
        {
            Require(depth <= 32, "SAF directory nesting exceeds limit.");
            Require(startIdx >= 0 && entryCount >= 0 && startIdx + entryCount <= count, "SAF directory bounds out of range.");
            for (int i = 0; i < entryCount; i++)
            {
                int pos = (startIdx + i) * entrySize;
                if (IsDir(pos))
                {
                    if (ignoreDirs) continue;
                    int subIdx = I32(index, pos + dirIdxPos);
                    if (subIdx < startIdx + entryCount) continue;
                    string subName = ReadEntryName(pos);
                    int subCount = I32(index, pos + dirCntPos);
                    ReadDir(string.IsNullOrEmpty(dirName) ? subName : $"{dirName}/{subName}", subIdx, subCount, depth + 1);
                }
                else
                {
                    string entryName = ReadEntryName(pos);
                    string full = string.IsNullOrEmpty(dirName) ? entryName : $"{dirName}/{entryName}";
                    Require(Wave5Shared.IsCleanRelativeName(full), "Invalid SAF entry name.");
                    long off = (long)U32(index, pos + offPos) << 11;
                    long size = U32(index, pos + sizePos);
                    long unpacked = U32(index, pos + unpackedPos);
                    Bounds(off, size, s.Length);
                    if (unpacked != 0)
                    {
                        items.Add(new(full, off, size, unpacked, ctx =>
                        {
                            byte[] raw = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                            return lzss
                                ? ClassicWave4Helper.UnpackLzss(raw, Size(unpacked, ctx.Limits.MaxMemoryCacheBytes),
                                    ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken)
                                : Inflate(raw, unpacked, ctx.Limits.MaxMemoryCacheBytes, allowTrailingPadding: true);
                        }));
                    }
                    else
                    {
                        items.Add(new(full, off, size));
                    }
                }
            }
        }

        if (ignoreDirs)
            ReadDir(string.Empty, 0, count, 0);
        else
        {
            string root = ReadEntryName(0);
            if (root == "root") root = string.Empty;
            ReadDir(root, I32(index, dirIdxPos), I32(index, dirCntPos), 0);
        }
        Require(items.Count > 0, "Empty SAF archive.");
        return items;
    }

    private static void DecryptIndex(byte[] index, int count, int stride, byte startKey)
    {
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            byte key = startKey;
            for (int j = 0; j < stride; j++) index[offset++] ^= key++;
        }
    }
}

// Rit's HBM 16-bit BGR555 image decoder (ref ArcFormats/Rits/ImageHBM.cs)
public sealed class RitsHbmImageDecoder()
    : ClassicImage("image.rits.hbm", "Rit's HBM", "Rits", ".hbm")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x004D4248u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x10) return false;
        if (s.ReadUInt32LE(0) != 0x004D4248u) return false; // "HBM\0"
        uint w = s.ReadUInt32LE(4), h = s.ReadUInt32LE(8);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        bool compressed = (s.ReadUInt8(12) & 0x10) != 0;
        if (compressed)
        {
            if (s.Length < 0x16 || l.MaxProbeBytes < 0x16) return false;
            int cmf = s.ReadUInt8(0x14), flg = s.ReadUInt8(0x15);
            return (cmf & 0x0F) == 8 && ((cmf << 8) | flg) % 31 == 0;
        }
        long stride = (2L * w + 3L) & ~3L;
        return 0x10L + stride * h <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        byte flags = s.ReadUInt8(12);
        bool isCompressed = (flags & 0x10) != 0;
        bool isFlipped = (flags & 0x20) != 0;
        int rgbaSize = Pixels(w, h, c.Limits);
        int stride = checked((2 * w + 3) & ~3);
        int rawSize = Size(checked((long)stride * h), c.Limits.MaxDecodedImageBytes);

        byte[] raw;
        if (isCompressed)
        {
            byte[] packed = Bytes(s, 0x14, s.Length - 0x14, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = Wave6Batch5Helper.ReadZlibExact(packed, 0, packed.Length, rawSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }
        else
        {
            raw = Bytes(s, 0x10, rawSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        byte[] rgba = new byte[rgbaSize];
        for (int r = 0; r < h; r++)
        {
            if ((r & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int y = isFlipped ? h - 1 - r : r;
            int srcRow = r * stride;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int v = U16(raw, srcRow + x * 2);
                int rv = (v >> 10) & 0x1F;
                int gv = (v >> 5) & 0x1F;
                int bv = v & 0x1F;
                int dp = dstRow + x * 4;
                rgba[dp] = (byte)((rv << 3) | (rv >> 2));
                rgba[dp + 1] = (byte)((gv << 3) | (gv >> 2));
                rgba[dp + 2] = (byte)((bv << 3) | (bv >> 2));
                rgba[dp + 3] = 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
