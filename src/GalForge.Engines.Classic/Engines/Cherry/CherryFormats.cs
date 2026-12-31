// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// Cherry/ArcCherry.cs::PakOpener (PAK/CHERRY, STRUCTURAL)
public sealed class CherryPakArchiveFormat()
    : ClassicArchive("archive.cherry.pak", "Cherry Soft PACK v1", "Cherry", ".pak")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 8 + 0x18 || l.MaxProbeBytes < 8 + 0x18) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long baseOffset = s.ReadUInt32LE(4);
        long expectedBase = 8L + (long)count * 0x18L;
        if (baseOffset != expectedBase || baseOffset >= s.Length || expectedBase - 8 > l.MaxIndexBytes)
            return false;

        byte[] table = Bytes(s, 8, expectedBase - 8, l.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            if (!Wave7Batch4Helper.IsCleanName(entryName)) return false;
            long off = baseOffset + U32(table, p + 0x10);
            long size = U32(table, p + 0x14);
            if (off < baseOffset || off + size > s.Length) return false;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long baseOffset = s.ReadUInt32LE(4);
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        return ReadCherryIndex(name, s, table, count, baseOffset, encryptedEntries: false);
    }

    internal static IEnumerable<Item> ReadCherryIndex(
        string arcName,
        IBinarySource s,
        byte[] table,
        int count,
        long baseOffset,
        bool encryptedEntries)
    {
        string stem = Path.GetFileNameWithoutExtension(arcName);
        bool isGrp = stem.EndsWith("GRP", StringComparison.OrdinalIgnoreCase);
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            string rawName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(Wave7Batch4Helper.IsCleanName(rawName), "Invalid Cherry PACK entry name.");
            string entryName = isGrp ? Path.ChangeExtension(rawName, "grp") : rawName;
            long off = checked(baseOffset + U32(table, p + 0x10));
            uint size = U32(table, p + 0x14);
            Bounds(off, size, s.Length);
            bool hasGsWinSig = !encryptedEntries && size >= 0x68 && Magic(s, "GsWIN SC File"u8, off);
            Func<OperationContext, byte[]>? decode = encryptedEntries && size >= 0x18
                ? ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), U32(data, 0) ^ 0xA53CC35Au);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), U32(data, 4) ^ 0x35421005u);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), U32(data, 16) ^ 0xCF42355Du);
                    Wave7Batch4Helper.CherryDecrypt(data, 0x18, data.Length - 0x18);
                    return data;
                }
                : hasGsWinSig
                    ? ctx =>
                    {
                        byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        Wave7Batch4Helper.CherryDecryptGsWinScript(data);
                        return data;
                    }
                    : null;
            items.Add(new Item(entryName, off, size, size, decode));
        }
        return items;
    }
}

// Cherry/ArcCherry.cs::Pak2Opener (PAK/CHERRY2, MAGIC)
public sealed class CherryPak2ArchiveFormat()
    : ClassicArchive("archive.cherry.pak2", "Cherry Soft PACK v2/v3", "Cherry", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CHER"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x1C || l.MaxProbeBytes < 0x1C) return false;
        if (!Magic(s, "CHERRY PACK 2.0\0"u8) && !Magic(s, "CHERRY PACK 3.0\0"u8)) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _);
    }

    private static bool TryParseHeader(
        IBinarySource s,
        ResourceLimits l,
        out bool isCompressed,
        out bool isEncrypted,
        out int count,
        out long baseOffset)
    {
        int version = s.ReadUInt8(0xC) - '0';
        isCompressed = s.ReadInt32LE(0x10) != 0;
        count = s.ReadInt32LE(0x14);
        baseOffset = s.ReadUInt32LE(0x18);
        isEncrypted = false;
        while (count <= 0 || count > l.MaxEntryCount || (long)count * 0x18L > l.MaxIndexBytes ||
               baseOffset < 0x1C || baseOffset >= s.Length ||
               (!isCompressed ? 0x1CL + (long)count * 0x18L > baseOffset : baseOffset <= 0x1C) ||
               (version == 2 && !isCompressed && baseOffset != 0x1CL + (long)count * 0x18L))
        {
            if (isEncrypted) return false;
            count ^= unchecked((int)0xBC138744);
            baseOffset ^= 0x64E0BA23;
            isEncrypted = true;
        }
        return true;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out bool isCompressed, out bool isEncrypted, out int count, out long baseOffset),
            "Invalid Cherry PACK v2/v3 header.");
        long indexBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        byte[] table;
        if (isCompressed)
        {
            byte[] packed = Bytes(s, 0x1C, baseOffset - 0x1C, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            Wave7Batch4Helper.CherryDecrypt(packed, 0, packed.Length);
            table = Wave2.Lzss(packed, (int)indexBytes, 0, 0xFEE, c.CancellationToken);
        }
        else
        {
            table = Bytes(s, 0x1C, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        }
        return CherryPakArchiveFormat.ReadCherryIndex(name, s, table, count, baseOffset, isEncrypted && isCompressed);
    }
}

// Cherry/ArcMyk.cs::DatOpener (DAT/CHERRY, MAGIC)
public sealed class CherryDatMykArchiveFormat()
    : ClassicArchive("archive.cherry.dat", "Cherry Soft MYK/CHE Archive", "Cherry", ".dat")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x304B594Du, 0x30454843u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x10) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig is not (0x304B594Du or 0x30454843u)) return false; // "MYK0", "CHE0"
        if (s.ReadUInt16LE(4) != 0x1A30) return false;
        int count = s.ReadUInt16LE(8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexOff = s.ReadUInt32LE(0xA);
        long indexBytes = (long)count * 0x10L;
        return indexOff >= 0x10 && indexBytes <= l.MaxIndexBytes && indexOff + indexBytes <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(8), c.Limits.MaxEntryCount);
        long indexOff = s.ReadUInt32LE(0xA);
        long indexBytes = Size((long)count * 0x10L, c.Limits.MaxIndexBytes);
        byte[] table = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        long dataOff = 0x10;
        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x10;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0xC));
            Require(Wave7Batch4Helper.IsCleanName(entryName), "Invalid MYK entry name.");
            uint size = U32(table, p + 0xC);
            Bounds(dataOff, size, s.Length);
            items.Add(new Item(entryName, dataOff, size));
            dataOff += size;
        }
        return items;
    }
}

// Cherry/ImageGRP.cs::GrpFormat (GRP/CHERRY, IMAGE)
public sealed class CherryGrpImageDecoder()
    : ClassicImage("image.cherry.grp", "Cherry Soft GRP Image", "Cherry", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 0x19 || l.MaxProbeBytes < 0x18) return false;
        byte[] hdr = s.ReadBytesAt(0, 0x18);
        if (!Wave7Batch4Helper.TryParseGrpHeader(hdr, l, out int w, out int h, out int bpp, out int packed, out int unpacked, out int off))
            return false;
        long expectedPixels = (long)w * h * (bpp / 8);
        if (off == 0x0F0F0F0F && 0x18L + (packed != 0 ? packed : unpacked) == s.Length) return true;
        if (bpp == 8 && off == 0x418 && 0x418L + packed == s.Length && unpacked == expectedPixels) return true;
        if (bpp == 24 && off == 0x018 && 0x018L + packed == s.Length && unpacked == expectedPixels) return true;
        return Extension(name) && packed > 0 && 0x18L + packed <= s.Length && unpacked >= expectedPixels;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x18, 0x18);
        Require(Wave7Batch4Helper.TryParseGrpHeader(hdr, c.Limits, out int w, out int h, out int bpp, out int packed, out int unpacked, out int off),
            "Invalid Cherry GRP header.");
        return ValueTask.FromResult(Wave7Batch4Helper.DecodeGrp(s, c, 0x18, w, h, bpp, packed, unpacked, off, hasAlpha: false, isEncrypted: false));
    }
}

// Cherry/ImageGRP.cs::Grp3Format (GRP/CHERRY3, IMAGE)
public sealed class CherryGrp3ImageDecoder()
    : ClassicImage("image.cherry.grp3", "Cherry Soft GRP3 Image", "Cherry", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 0x29 || l.MaxProbeBytes < 0x28) return false;
        byte[] hdr = s.ReadBytesAt(0, 0x28);
        if (I32(hdr, 8) != 0xFFFF) return false;
        int packed = I32(hdr, 0);
        int unpacked = I32(hdr, 4);
        uint w = U32(hdr, 0x10);
        uint h = U32(hdr, 0x14);
        int bpp = I32(hdr, 0x18);
        uint maxDim = (uint)Math.Min(0x7FFF, l.MaxImageDimension);
        if (w == 0 || h == 0 || w > maxDim || h > maxDim) return false;
        if (bpp is not (8 or 24 or 32)) return false;
        if (unpacked <= 0 || packed < 0) return false;
        long pixelBytes = (long)w * h * (bpp / 8);
        if (pixelBytes > l.MaxDecodedImageBytes || (long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (packed > 0 && 0x28L + packed > s.Length) return false;
        return Extension(name) || (packed > 0 && 0x28L + packed == s.Length && unpacked >= pixelBytes);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x28, 0x28);
        Require(I32(hdr, 8) == 0xFFFF, "Invalid Cherry GRP3 header.");
        int packed = I32(hdr, 0);
        int unpacked = I32(hdr, 4);
        int w = (int)U32(hdr, 0x10);
        int h = (int)U32(hdr, 0x14);
        int bpp = I32(hdr, 0x18);
        bool hasAlpha = I32(hdr, 0x24) != 0;
        return ValueTask.FromResult(Wave7Batch4Helper.DecodeGrp(s, c, 0x28, w, h, bpp, packed, unpacked, 0xFFFF, hasAlpha, isEncrypted: false));
    }
}

// Cherry/ImageGRP.cs::GrpEncFormat (GRP/ENC, IMAGE)
public sealed class CherryGrpEncImageDecoder()
    : ClassicImage("image.cherry.grpenc", "Cherry Soft Encrypted GRP Image", "Cherry", ".grp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l)) return false;
        if (s.Length < 0x19 || l.MaxProbeBytes < 0x18) return false;
        byte[]? hdr = DecryptHeader(s.ReadBytesAt(0, 0x18));
        return hdr is not null &&
               Wave7Batch4Helper.TryParseGrpHeader(hdr, l, out _, out _, out _, out int packed, out int unpacked, out _) &&
               (packed == 0 || 0x18L + packed <= s.Length) &&
               unpacked <= l.MaxMemoryCacheBytes;
    }

    private static byte[]? DecryptHeader(byte[] hdr)
    {
        if (hdr.Length < 0x18 || hdr[3] != 0xA5 || hdr[7] != 0x35) return null;
        hdr[0] ^= 0x5A; hdr[1] ^= 0xC3; hdr[2] ^= 0x3C; hdr[3] ^= 0xA5;
        hdr[4] ^= 0x05; hdr[5] ^= 0x10; hdr[6] ^= 0x42; hdr[7] ^= 0x35;
        hdr[0x10] ^= 0x5D; hdr[0x11] ^= 0x35; hdr[0x12] ^= 0x42; hdr[0x13] ^= 0xCF;
        return hdr;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[]? hdr = DecryptHeader(Bytes(s, 0, 0x18, 0x18));
        Require(hdr is not null);
        Require(Wave7Batch4Helper.TryParseGrpHeader(hdr, c.Limits, out int w, out int h, out int bpp, out int packed, out int unpacked, out int off),
            "Invalid Cherry encrypted GRP header.");
        return ValueTask.FromResult(Wave7Batch4Helper.DecodeGrp(s, c, 0x18, w, h, bpp, packed, unpacked, off, hasAlpha: false, isEncrypted: true));
    }
}
