// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Palette/ImagePGA.cs
using System.Globalization;

namespace GalForge.Engines.Classic;

// Palette PACK2 (ref ArcFormats/Palette/ArcPAK2.cs)
public sealed class PalettePak2ArchiveFormat()
    : ClassicArchive("archive.palette.pack2", "Palette PACK2", "Palette", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("\x05PACK2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 20 && Magic(s, "\x05PACK2"u8) &&
        s.ReadUInt32LE(6) is > 0 and var count && count <= limits.MaxEntryCount;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(6), c.Limits.MaxEntryCount);
        long pos = 10, used = 0;
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(pos + 1 <= s.Length);
            int nameLen = s.ReadUInt8(pos++);
            Require(nameLen > 0 && pos + nameLen + 8 <= s.Length);
            Size(used += nameLen + 9L, c.Limits.MaxIndexBytes);
            byte[] nb = s.ReadBytesAt(pos, nameLen);
            for (int j = 0; j < nb.Length; j++) nb[j] ^= 0xFF;
            pos += nameLen;
            string entryName = Sjis.GetString(nb);
            long off = s.ReadUInt32LE(pos), size = s.ReadUInt32LE(pos + 4);
            pos += 8;
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// Palette FilePack
public sealed class PaletteFilePackArchiveFormat() : ClassicArchive("archive.palette.filepack", "Palette FilePack", "Palette", ".pak")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FilePack"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x34 || l.MaxProbeBytes < 12 || !Magic(s, "FilePack"u8)) return false;
        int count = s.ReadInt32LE(8);
        return count > 0 && count <= l.MaxEntryCount && 0xCL + (long)count * 0x28L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0xC, (long)count * 0x28, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x28;
            byte[] nameBuf = table.AsSpan(p, 0x20).ToArray();
            for (int j = 0; j < nameBuf.Length; j++) nameBuf[j] ^= 0xFF;
            string entryName = NameLenient(nameBuf);
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid FilePack entry name.");
            long size = U32(table, p + 0x20), off = U32(table, p + 0x24);
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// Palette CHR multi-frame PNG archive (ref ArcFormats/Palette/ArcCHR.cs)
public sealed class PaletteChrArchiveFormat()
    : ClassicArchive("archive.palette.chr", "Palette CHR", "Palette", ".chr")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("char"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 21 || l.MaxProbeBytes < 16 || !Magic(s, "char"u8)) return false;
        uint indexOff = s.ReadUInt32LE(4);
        if (indexOff < 21 || indexOff + 4L > s.Length) return false;
        byte[] ihdrTag = new byte[4];
        s.ReadExactlyAt(12, ihdrTag);
        if (!ihdrTag.AsSpan().SequenceEqual("IHDR"u8)) return false;
        long count = (long)s.ReadInt32LE(indexOff) + 1;
        return count >= 1 && count <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        uint indexOff = s.ReadUInt32LE(4);
        Require(indexOff >= 21 && indexOff + 4L <= s.Length, "Invalid CHR index offset.");
        int count = Size((long)s.ReadInt32LE(indexOff) + 1, c.Limits.MaxEntryCount);
        string baseName = Wave6Batch5Helper.StemOrDefault(name, "chr");
        var items = new List<Item>(count * 2);

        long baseBodyOff = 8;
        long baseBodySize = indexOff - 8;
        Bounds(baseBodyOff, baseBodySize, s.Length);
        items.Add(new($"{baseName}#0.png", baseBodyOff, baseBodySize,
            checked(baseBodySize + Wave6Batch5Helper.PngHeader.Length + Wave6Batch5Helper.PngFooter.Length),
            ctx => BuildPng(s, baseBodyOff, baseBodySize, 0, 0, injectOffsets: false, ctx)));

        long pos = indexOff + 4L;
        byte[] lenBuf = new byte[4];
        for (int i = 1; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(pos, 1, s.Length);
            int nameLen = s.ReadUInt8(pos++);
            Bounds(pos, nameLen + 4L, s.Length);
            string partName = Wave6Batch5Helper.SanitizeName(
                NameLenient(Bytes(s, pos, nameLen, c.Limits.MaxMetadataBytes, c.CancellationToken)),
                i.ToString(CultureInfo.InvariantCulture));
            pos += nameLen;
            s.ReadExactlyAt(pos, lenBuf);
            uint size = U32(lenBuf, 0);
            pos += 4;
            if (size > 8)
            {
                Bounds(pos, size, s.Length);
                short ox = (short)s.ReadUInt16LE(pos);
                short oy = (short)s.ReadUInt16LE(pos + 2);
                long bodyOff = pos + 8;
                long bodySize = size - 8;
                bool hasOffset = ox != 0 || oy != 0;
                long extra = hasOffset ? 21L : 0L;
                items.Add(new($"{baseName}#{partName}.png", bodyOff, bodySize,
                    checked(bodySize + Wave6Batch5Helper.PngHeader.Length + Wave6Batch5Helper.PngFooter.Length + extra),
                    ctx => BuildPng(s, bodyOff, bodySize, ox, oy, hasOffset, ctx)));

                items.Add(new($"{baseName}#blend#{partName}.png", bodyOff, bodySize, null,
                    ctx => BlendPng(s, baseBodyOff, baseBodySize, bodyOff, bodySize, ox, oy, ctx)));
            }
            pos = checked(pos + size);
        }
        return items;
    }

    private static byte[] BuildPng(IBinarySource s, long bodyOff, long bodySize, int ox, int oy, bool injectOffsets, OperationContext ctx)
    {
        byte[] body = Bytes(s, bodyOff, bodySize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        using var ms = new MemoryStream(checked(body.Length + 40));
        ms.Write(Wave6Batch5Helper.PngHeader);
        if (injectOffsets && body.Length >= 12)
        {
            int ihdrLen = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(0, 4));
            int chunkTotal = checked(ihdrLen + 12);
            if (ihdrLen >= 0 && chunkTotal <= body.Length)
            {
                ms.Write(body, 0, chunkTotal);
                byte[] offsChunk = new byte[21];
                BinaryPrimitives.WriteInt32BigEndian(offsChunk.AsSpan(0, 4), 9);
                "oFFs"u8.CopyTo(offsChunk.AsSpan(4, 4));
                BinaryPrimitives.WriteInt32BigEndian(offsChunk.AsSpan(8, 4), ox);
                BinaryPrimitives.WriteInt32BigEndian(offsChunk.AsSpan(12, 4), oy);
                offsChunk[16] = 0;
                uint crc = Wave2.Crc32(offsChunk.AsSpan(4, 13));
                BinaryPrimitives.WriteUInt32BigEndian(offsChunk.AsSpan(17, 4), crc);
                ms.Write(offsChunk);
                ms.Write(body, chunkTotal, body.Length - chunkTotal);
            }
            else
            {
                ms.Write(body);
            }
        }
        else
        {
            ms.Write(body);
        }
        ms.Write(Wave6Batch5Helper.PngFooter);
        return ms.ToArray();
    }

    private static byte[] BlendPng(
        IBinarySource s, long baseOff, long baseSize, long overOff, long overSize, int ox, int oy, OperationContext ctx)
    {
        byte[] basePng = BuildPng(s, baseOff, baseSize, 0, 0, false, ctx);
        byte[] overPng = BuildPng(s, overOff, overSize, 0, 0, false, ctx);
        var (bw, bh, baseRgba) = SkiaImageRgba.Decode(basePng, ctx.Limits, ctx.CancellationToken);
        var (ow, oh, overRgba) = SkiaImageRgba.Decode(overPng, ctx.Limits, ctx.CancellationToken);
        for (int y = 0; y < oh; y++)
        {
            int dy = oy + y;
            if (dy < 0 || dy >= bh) continue;
            if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < ow; x++)
            {
                int dx = ox + x;
                if (dx < 0 || dx >= bw) continue;
                int sp = (y * ow + x) * 4;
                int dp = (dy * bw + dx) * 4;
                int sa = overRgba[sp + 3];
                if (sa == 0) continue;
                if (sa == 255)
                {
                    overRgba.AsSpan(sp, 4).CopyTo(baseRgba.AsSpan(dp, 4));
                }
                else
                {
                    int da = baseRgba[dp + 3];
                    int outA = sa + (da * (255 - sa) + 127) / 255;
                    if (outA > 0)
                    {
                        baseRgba[dp] = (byte)Math.Clamp((overRgba[sp] * sa + baseRgba[dp] * da * (255 - sa) / 255 + outA / 2) / outA, 0, 255);
                        baseRgba[dp + 1] = (byte)Math.Clamp((overRgba[sp + 1] * sa + baseRgba[dp + 1] * da * (255 - sa) / 255 + outA / 2) / outA, 0, 255);
                        baseRgba[dp + 2] = (byte)Math.Clamp((overRgba[sp + 2] * sa + baseRgba[dp + 2] * da * (255 - sa) / 255 + outA / 2) / outA, 0, 255);
                        baseRgba[dp + 3] = (byte)outA;
                    }
                }
            }
        }
        return Wave6Batch5Helper.EncodeRgbaPng(bw, bh, baseRgba, ctx.CancellationToken);
    }
}

/// <summary>Palette <c>PGAP</c> obfuscated PNG image decoder.</summary>
public sealed class PalettePgaImageDecoder() : ClassicImage("image.palette.pga", "Palette PGA", "Palette", ".pga")
{
    private static ReadOnlySpan<byte> PgaMagic => "PGAP"u8;
    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> HeaderKey => "PGAECODE"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(PgaMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 11 || s.Length < 24 || !Magic(s, PgaMagic))
            return false;
        Span<byte> tag = stackalloc byte[4];
        s.ReadExactlyAt(7, tag);
        return (tag[0] ^ HeaderKey[4]) == (byte)'I'
               && (tag[1] ^ HeaderKey[5]) == (byte)'H'
               && (tag[2] ^ HeaderKey[6]) == (byte)'D'
               && (tag[3] ^ HeaderKey[7]) == (byte)'R';
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 24 && Magic(s, PgaMagic), "Invalid PGA header.");
        int bodyLen = Size(checked(s.Length - 3), c.Limits.MaxMemoryCacheBytes - 8);
        byte[] png = new byte[checked(8 + bodyLen)];
        PngMagic.CopyTo(png);
        byte[] body = Bytes(s, 3, bodyLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        body.CopyTo(png.AsSpan(8));
        for (int i = 0; i < HeaderKey.Length; i++)
            png[8 + i] ^= HeaderKey[i];
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
