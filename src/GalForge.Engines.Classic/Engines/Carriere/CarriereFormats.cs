// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Carriere/ArcARC.cs::ArcOpener (ARC/CARRIERE, MAGIC)
public sealed class CarriereArcArchiveFormat()
    : ClassicArchive("archive.carriere.arc", "Carriere Archive", "Carriere", ".arc")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x8F949B87u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 + 0x110 || l.MaxProbeBytes < 12) return false;
        if (s.ReadUInt32LE(0) != 0x8F949B87u || s.ReadUInt32LE(4) != 0x869E919Au) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && 12L + (long)count * 0x110L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * 0x110L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 12, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x110;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x104));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid Carriere ARC entry name.");
            long offset = U32(table, p + 0x104);
            uint unpacked = U32(table, p + 0x108);
            uint size = U32(table, p + 0x10C);
            Bounds(offset, size, s.Length);
            bool packed = unpacked != size;
            Func<OperationContext, byte[]>? decode = packed
                ? ctx =>
                {
                    int outLen = Size(unpacked, ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, offset, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave2.Lzss(raw, outLen, 0, 0xFEE, ctx.CancellationToken);
                }
                : null;
            items.Add(new Item(entryName, offset, size, unpacked, decode));
        }
        return items;
    }
}

// Carriere/ArcARC.cs::ScenarioArcOpener (ARC/~ARCHIVE, MAGIC)
public sealed class CarriereScenarioArcArchiveFormat()
    : ClassicArchive("archive.carriere.scenario", "Carriere Scenario Archive", "Carriere", ".arc")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0xB7BCADBEu]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 20 || l.MaxProbeBytes < 20) return false;
        if (s.ReadUInt32LE(0) != 0xB7BCADBEu || s.ReadUInt32LE(4) != 0xFFBAA9B6u) return false;
        uint indexLen = s.ReadUInt32LE(8);
        int unpacked = s.ReadInt32LE(16);
        return indexLen >= 12 && 8L + indexLen <= s.Length && unpacked >= 4 && unpacked <= l.MaxMemoryCacheBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexLen = s.ReadUInt32LE(8);
        long dataOffset = checked(8L + indexLen);
        byte[] indexData = DecodeChunk(s, 8, c);
        Require(indexData.Length >= 4, "Truncated Carriere scenario index.");
        int count = Size(I32(indexData, 0), c.Limits.MaxEntryCount);
        Require(4L + (long)count * 0x10CL <= indexData.Length, "Truncated Carriere scenario index entries.");

        var items = new List<Item>(count);
        int pos = 4;
        for (int i = 0; i < count; i++, pos += 0x10C)
        {
            string entryName = Wave7Batch4Helper.ReadCString(indexData.AsSpan(pos, 0x104));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid Carriere scenario entry name.");
            long offset = checked(dataOffset + U32(indexData, pos + 0x104));
            uint size = U32(indexData, pos + 0x108);
            Bounds(offset, size, s.Length);
            long? unpacked = null;
            if (size >= 12)
            {
                uint chunkUnpacked = s.ReadUInt32LE(offset + 8);
                if (chunkUnpacked <= c.Limits.MaxMemoryCacheBytes) unpacked = chunkUnpacked;
            }
            items.Add(new Item(entryName, offset, size, unpacked, ctx => DecodeChunk(s, offset, ctx)));
        }
        return items;
    }

    private static byte[] DecodeChunk(IBinarySource s, long offset, OperationContext c)
    {
        Bounds(offset, 12, s.Length);
        uint packedSize = s.ReadUInt32LE(offset);
        int flags = s.ReadInt32LE(offset + 4);
        int unpackedSize = Size(s.ReadInt32LE(offset + 8), c.Limits.MaxMemoryCacheBytes);
        Require(packedSize >= 12, "Invalid Carriere chunk size.");
        Bounds(offset, packedSize, s.Length);
        byte[] data = Bytes(s, offset + 12, packedSize - 12, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        if ((flags & 1) != 0)
        {
            for (int i = 0; i < data.Length; i++)
                data[i] ^= 0xFF;
        }
        if ((flags & 2) != 0)
            data = Wave2.Lzss(data, unpackedSize, 0, 0xFEE, c.CancellationToken);
        return data;
    }
}

// Carriere/ImageCGD.cs::CgdFormat (CGD/CARRIERE, IMAGE)
public sealed class CarriereCgdImageDecoder()
    : ClassicImage("image.carriere.cgd", "Carriere CGD Image", "Carriere", ".cgd")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x00646763u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x14 || l.MaxProbeBytes < 0x14) return false;
        if (s.ReadUInt32LE(0) != 0x00646763u) return false; // "cgd\0"
        uint w = s.ReadUInt32LE(12);
        uint h = s.ReadUInt32LE(16);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        long need = 0x14L + (long)w * h * 4L;
        return (long)w * h * 4L <= l.MaxDecodedImageBytes && need <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(12), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(16), c.Limits.MaxImageDimension);
        int len = Pixels(w, h, c.Limits);
        byte[] raw = Bytes(s, 0x14, len, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = Wave7Batch4Helper.PixelsToRgba(raw, w, h, 32, checked(w * 4), hasAlpha: true, flipped: false);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
