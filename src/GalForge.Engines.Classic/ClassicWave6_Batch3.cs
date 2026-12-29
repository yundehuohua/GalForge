// Format references (MIT, morkt): GARbro-Mod ArcFormats/
//   GsPack/ArcGsPack.cs (DatOpener, GswSysOpener),
//   HuneX/ArcMZP.cs + Decoder.cs (MrgOpener, MzxDecoder),
//   Ikura/ArcTAN.cs, ImageGGS.cs, ImageTAN.cs, ImageVRS.cs, ImageYGP.cs,
//   Interheart/ImageBMP.cs, ImageCandy.cs, ImageHMP.cs, ImageKG.cs,
//   Ivory/ArcPX.cs, ImageMMD.cs, ImageMOE.cs,
//   Kaguya/ArcPL00.cs, ArcPL10.cs, ArcPLT.cs, ImageAPS.cs,
//   Kid/ArcDATRAW.cs, ArcP2T.cs,
//   KiriKiri/ArcXPK.cs.
using System.Globalization;

namespace GalForge.Engines.Classic;

internal static class Wave6Batch3Helper
{
    internal static bool HasStandardMediaOrArchiveMagic(IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 4 || l.MaxProbeBytes < 4) return false;
        int probeLen = (int)Math.Min(16, Math.Min(s.Length, l.MaxProbeBytes));
        byte[] h = s.ReadBytesAt(0, probeLen);
        if (h.Length >= 8 && h.AsSpan(0, 8).SequenceEqual("\x89PNG\r\n\x1A\n"u8)) return true;
        if (h.Length >= 6 && (h.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || h.AsSpan(0, 6).SequenceEqual("GIF89a"u8))) return true;
        if (h.Length >= 4 && h.AsSpan(0, 4).SequenceEqual("OggS"u8)) return true;
        if (h.Length >= 4 && h.AsSpan(0, 4).SequenceEqual("RIFF"u8)) return true;
        if (h.Length >= 4 && (h.AsSpan(0, 4).SequenceEqual("PK\x03\x04"u8) || h.AsSpan(0, 4).SequenceEqual("PK\x05\x06"u8))) return true;
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return true;
        if (h.Length >= 3 && h.AsSpan(0, 3).SequenceEqual("ID3"u8)) return true;
        if (h.Length >= 2 && h[0] == (byte)'B' && h[1] == (byte)'M') return true;
        if (h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0) return true;
        if (h.Length >= 8 && h.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return true;
        return false;
    }

    internal static void CopyOverlapped(byte[] buffer, int src, int dst, int count)
    {
        Require(count >= 0 && src >= 0 && src < dst && dst <= buffer.Length && count <= buffer.Length - dst,
            "Invalid back-reference range.");
        for (int i = 0; i < count; i++)
            buffer[dst + i] = buffer[src + i];
    }

    internal static byte[] ReadCStringBytes(IBinarySource s, ref long pos, int maxLen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int available = (int)Math.Min(maxLen, s.Length - pos);
        Require(available > 0, "Unexpected end of stream reading entry name.");
        byte[] buf = new byte[available];
        int read = s.ReadAt(pos, buf);
        int zero = Array.IndexOf(buf, (byte)0, 0, read);
        Require(zero > 0, "Unterminated or empty entry name.");
        pos += zero + 1;
        return buf.AsSpan(0, zero).ToArray();
    }

    internal static byte[] DecodeKaguyaPlanes(byte[] raw, int width, int height, int channels) => channels switch
    {
        1 => ClassicWave4Helper.Gray8ToRgba(raw, width, height, width, flipVertical: true),
        3 => ClassicWave4Helper.Bgr24ToRgba(raw, width, height, width * 3, flipVertical: true),
        _ => ClassicWave4Helper.BgraToRgba(raw, width, height, width * 4, flipVertical: true)
    };
}

// ---------------------------------------------------------------------------
// GsPack / GsWin archives
// ---------------------------------------------------------------------------

public sealed class GsWinSymbolDatArchiveFormat()
    : ClassicArchive("archive.gswin.gsdata", "GsPack GsSYMBOL5", "GsWin / GsPack", ".dat")
{
    private const int HeaderMinSize = 0xD0;
    private const int EntryStride = 0x18;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < HeaderMinSize || s.Length < HeaderMinSize) return false;
        if (!Magic(s, "GsSYMBOL5BINDATA"u8)) return false;
        uint headerSize = s.ReadUInt32LE(0xA4);
        if (headerSize < HeaderMinSize) return false;
        int count = s.ReadInt32LE(0xA8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexOffset = s.ReadUInt32LE(0xB8);
        long indexSize = s.ReadUInt32LE(0xBC);
        long unpackedIndexSize = s.ReadUInt32LE(0xC4);
        long dataOffset = s.ReadUInt32LE(0xC8);
        if (checked((long)count * EntryStride) != unpackedIndexSize) return false;
        if (indexSize <= 0 || indexSize > l.MaxIndexBytes || unpackedIndexSize > l.MaxIndexBytes) return false;
        return indexOffset >= HeaderMinSize && checked(indexOffset + indexSize) <= s.Length && dataOffset <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0xA8), c.Limits.MaxEntryCount);
        long indexOffset = s.ReadUInt32LE(0xB8);
        long indexSize = s.ReadUInt32LE(0xBC);
        uint cryptKey = s.ReadUInt32LE(0xC0);
        int unpackedIndexSize = Size(s.ReadUInt32LE(0xC4), c.Limits.MaxIndexBytes);
        long dataOffset = s.ReadUInt32LE(0xC8);
        Require(checked((long)count * EntryStride) == unpackedIndexSize, "Invalid GsSYMBOL5 index size.");

        byte[] packedIndex = Bytes(s, indexOffset, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        if (cryptKey != 0)
        {
            for (int i = 0; i < packedIndex.Length; i++)
                packedIndex[i] ^= (byte)(i & cryptKey);
        }

        byte[] index = Wave2.Lzss(packedIndex, unpackedIndexSize, cancellationToken: c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * EntryStride;
            long off = checked(dataOffset + U32(index, p));
            long size = U32(index, p + 4);
            long unpacked = U32(index, p + 8);
            Bounds(off, size, s.Length);

            string entryName = i.ToString("D5", CultureInfo.InvariantCulture);
            if (size == 0)
            {
                yield return new Item(entryName, off, 0, 0, static _ => []);
            }
            else
            {
                long capOffset = off;
                long capSize = size;
                long capUnpacked = unpacked;
                yield return new Item(entryName, capOffset, capSize, capUnpacked, ctx =>
                {
                    int outLen = Size(capUnpacked, ctx.Limits.MaxExtractionBytes);
                    Size(checked(capSize + outLen), ctx.Limits.MaxMemoryCacheBytes);
                    byte[] raw = Bytes(s, capOffset, capSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    return Wave2.Lzss(raw, outLen, cancellationToken: ctx.CancellationToken);
                });
            }
        }
    }
}

public sealed class GswSysArchiveFormat()
    : ClassicArchive("archive.gswin.gswsys", "GswSys PACK 2.0", "GsWin / GsPack", ".pak")
{
    private const int HeaderSize = 0x1C;
    private const int EntryStride = 0x28;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < HeaderSize || s.Length < HeaderSize) return false;
        if (!Magic(s, "GswSys PACK 2.0"u8)) return false;
        int indexSize = s.ReadInt32LE(0x10);
        int count = s.ReadInt32LE(0x14);
        long dataOffset = s.ReadUInt32LE(0x18);
        if (count <= 0 || count > l.MaxEntryCount || indexSize <= 0 || indexSize > l.MaxIndexBytes) return false;
        if (checked((long)count * EntryStride) > l.MaxIndexBytes) return false;
        return checked((long)HeaderSize + indexSize) <= s.Length && dataOffset <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int indexSize = Size(s.ReadInt32LE(0x10), c.Limits.MaxIndexBytes);
        int count = Size(s.ReadInt32LE(0x14), c.Limits.MaxEntryCount);
        long dataOffset = s.ReadUInt32LE(0x18);
        int unpackedIndexSize = Size(checked((long)count * EntryStride), c.Limits.MaxIndexBytes);

        byte[] packedIndex = Bytes(s, HeaderSize, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < packedIndex.Length; i++)
            packedIndex[i] ^= (byte)i;

        byte[] index = Wave2.Lzss(packedIndex, unpackedIndexSize, cancellationToken: c.CancellationToken);
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * EntryStride;
            string entryName = NameLenient(index.AsSpan(p, 0x20));
            Require(Wave2.IsCleanName(entryName), "Invalid GswSys entry name.");
            long off = checked(dataOffset + U32(index, p + 0x20));
            long size = U32(index, p + 0x24);
            Bounds(off, size, s.Length);
            yield return new Item(entryName, off, size);
        }
    }
}

// ---------------------------------------------------------------------------
// HuneX MZP / MZX0 multi-frame image container
// ---------------------------------------------------------------------------

public sealed class HuneXMzpImageDecoder()
    : ClassicImage("image.hunex.mzp", "HuneX MZP", "HuneX", ".mzp")
{
    private readonly record struct MzpSlice(long Offset, long Size);

    private sealed class MzpHeader(
        int width,
        int height,
        int tileWidth,
        int tileHeight,
        int tileXCount,
        int tileYCount,
        int characteristics,
        int depth,
        int bpp,
        byte[]? paletteRgba,
        List<MzpSlice> tiles)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int TileWidth { get; } = tileWidth;
        public int TileHeight { get; } = tileHeight;
        public int TileXCount { get; } = tileXCount;
        public int TileYCount { get; } = tileYCount;
        public int Characteristics { get; } = characteristics;
        public int Depth { get; } = depth;
        public int Bpp { get; } = bpp;
        public byte[]? PaletteRgba { get; } = paletteRgba;
        public List<MzpSlice> Tiles { get; } = tiles;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || s.Length < 24) return false;
        if (!Magic(s, "mrgd00"u8)) return false;
        int count = s.ReadInt16LE(6);
        if (count < 2 || count > l.MaxEntryCount) return false;
        long tableEnd = checked(8L * (count + 1));
        if (tableEnd > s.Length || tableEnd > l.MaxIndexBytes) return false;
        if (!TryReadSlice(s, 8, tableEnd, s.Length, out var infoSlice)) return false;
        if (infoSlice.Size < 16 || infoSlice.Offset + 16 > l.MaxProbeBytes) return false;
        int w = s.ReadUInt16LE(infoSlice.Offset);
        int h = s.ReadUInt16LE(infoSlice.Offset + 2);
        int tw = s.ReadUInt16LE(infoSlice.Offset + 4);
        int th = s.ReadUInt16LE(infoSlice.Offset + 6);
        int characteristics = s.ReadUInt16LE(infoSlice.Offset + 12);
        int depth = s.ReadUInt8(infoSlice.Offset + 14);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (characteristics != 0x0C && (tw == 0 || th == 0 || tw > l.MaxImageDimension || th > l.MaxImageDimension))
            return false;
        return ResolveBpp(characteristics, depth) > 0;
    }

    private static bool TryReadSlice(IBinarySource s, long entryPos, long dataBase, long fileLength, out MzpSlice slice)
    {
        slice = default;
        if (entryPos + 8 > fileLength) return false;
        uint sectionOffset = s.ReadUInt16LE(entryPos);
        uint fileOffset = s.ReadUInt16LE(entryPos + 2);
        uint sizeBoundary = s.ReadUInt16LE(entryPos + 4);
        uint sizeLow = s.ReadUInt16LE(entryPos + 6);
        if (sizeBoundary == 0) return false;
        long off = checked(dataBase + (long)sectionOffset * 0x800L + fileOffset);
        long size = checked(((long)sizeBoundary - 1L) / 0x20L * 0x10000L + sizeLow);
        if (off < 0 || size < 0 || checked(off + size) > fileLength) return false;
        slice = new MzpSlice(off, size);
        return true;
    }

    private static int ResolveBpp(int characteristics, int depth)
    {
        if (characteristics == 1 && (depth & 0x0F) == 0) return 4;
        if (characteristics == 1 && (depth & 0x0F) == 1) return 8;
        if (characteristics == 8 && depth == 0x14) return 24;
        if ((characteristics == 0x0B && depth == 0x14) || (characteristics == 0x0C && depth == 0x11)) return 32;
        return 0;
    }

    private static MzpHeader ParseHeader(IBinarySource s, ResourceLimits l, CancellationToken ct)
    {
        int count = Size(s.ReadInt16LE(6), l.MaxEntryCount);
        Require(count >= 2, "MZP archive must contain metadata and at least one frame.");
        long tableEnd = checked(8L * (count + 1));
        Bounds(0, tableEnd, s.Length);
        Size(tableEnd, l.MaxIndexBytes);

        Require(TryReadSlice(s, 8, tableEnd, s.Length, out var infoSlice) && infoSlice.Size >= 16,
            "Invalid MZP metadata entry.");
        int width = s.ReadUInt16LE(infoSlice.Offset);
        int height = s.ReadUInt16LE(infoSlice.Offset + 2);
        int tileWidth = s.ReadUInt16LE(infoSlice.Offset + 4);
        int tileHeight = s.ReadUInt16LE(infoSlice.Offset + 6);
        int tileXCount = s.ReadUInt16LE(infoSlice.Offset + 8);
        int tileYCount = s.ReadUInt16LE(infoSlice.Offset + 10);
        int characteristics = s.ReadUInt16LE(infoSlice.Offset + 12);
        int depth = s.ReadUInt8(infoSlice.Offset + 14);
        int bpp = ResolveBpp(characteristics, depth);
        Require(bpp > 0, "Unsupported MZP pixel format.");
        Require(width > 0 && height > 0 && width <= l.MaxImageDimension && height <= l.MaxImageDimension,
            "Invalid MZP dimensions.");
        if (characteristics != 0x0C)
            Require(tileWidth > 0 && tileHeight > 0 && tileWidth <= l.MaxImageDimension && tileHeight <= l.MaxImageDimension,
                "Invalid MZP tile dimensions.");

        byte[]? paletteRgba = null;
        if (characteristics == 1)
        {
            int paletteEntries = (depth & 0x0F) == 1 ? 256 : 16;
            int paletteBytes = paletteEntries * 4;
            Require(16 + paletteBytes <= infoSlice.Size, "Truncated MZP palette.");
            byte[] rawPalette = new byte[0x400];
            byte[] readPal = Bytes(s, infoSlice.Offset + 16, paletteBytes, 0x400, ct);
            Buffer.BlockCopy(readPal, 0, rawPalette, 0, paletteBytes);
            if (depth is 0x11 or 0x91)
            {
                byte[] block = new byte[32];
                for (int i = 0; i < paletteEntries; i += 32)
                {
                    Buffer.BlockCopy(rawPalette, (i + 8) * 4, block, 0, 32);
                    Buffer.BlockCopy(rawPalette, (i + 16) * 4, rawPalette, (i + 8) * 4, 32);
                    Buffer.BlockCopy(block, 0, rawPalette, (i + 16) * 4, 32);
                }
            }
            for (int i = paletteEntries; i < 256; i++)
                rawPalette[i * 4 + 3] = 0xFF;
            paletteRgba = ConvertPaletteRgba(rawPalette);
        }

        var tiles = new List<MzpSlice>(count - 1);
        for (int i = 1; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Require(TryReadSlice(s, 8L * (i + 1), tableEnd, s.Length, out var tile),
                "MZP tile range outside container.");
            tiles.Add(tile);
        }

        return new MzpHeader(width, height, tileWidth, tileHeight, tileXCount, tileYCount,
            characteristics, depth, bpp, paletteRgba, tiles);
    }

    private static byte[] ConvertPaletteRgba(byte[] rawPalette)
    {
        byte[] rgba = new byte[rawPalette.Length];
        for (int i = 0; i < rawPalette.Length; i += 4)
        {
            rgba[i] = rawPalette[i];
            rgba[i + 1] = rawPalette[i + 1];
            rgba[i + 2] = rawPalette[i + 2];
            byte a = rawPalette[i + 3];
            rgba[i + 3] = (a & 0x80) == 0 ? (byte)(((a << 1) | (a >> 6)) & 0xFF) : (byte)0xFF;
        }
        return rgba;
    }

    private static byte[] UnpackMzx0(byte[] input, long maxBytes, CancellationToken ct)
    {
        Require(input.Length >= 4, "Truncated MZX0 header.");
        int outLen = Size(U32(input, 0), maxBytes);
        byte[] output = new byte[outLen];
        byte[] ring = new byte[128];
        int ringHead = 0;
        int src = 4;
        int dst = 0;
        int counter = 0;

        while (dst < outLen)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (counter <= 0) counter = 0x1000;
            Require(src < input.Length, "Truncated MZX0 stream.");
            byte flag = input[src++];
            int len = flag >> 2;
            switch (flag & 3)
            {
                case 0:
                {
                    byte b0 = 0, b1 = 0;
                    if (counter != 0x1000)
                    {
                        Require(dst >= 2, "Invalid MZX0 RLE state.");
                        b0 = output[dst - 2];
                        b1 = output[dst - 1];
                    }
                    int pairs = len + 1;
                    for (int i = 0; i < pairs && dst < outLen; i++)
                    {
                        output[dst++] = b0;
                        if (dst < outLen) output[dst++] = b1;
                    }
                    break;
                }
                case 1:
                {
                    Require(src < input.Length, "Truncated MZX0 backref.");
                    int dist = input[src++] * 2 + 2;
                    int byteLen = len * 2 + 2;
                    int refPos = dst - dist;
                    Require(refPos >= 0, "Invalid MZX0 backref offset.");
                    int copyLen = Math.Min(byteLen, outLen - dst);
                    for (int i = 0; i < copyLen; i++)
                        output[dst + i] = output[refPos + i];
                    dst += copyLen;
                    break;
                }
                case 2:
                {
                    int ringIdx = len * 2;
                    byte b0 = ring[ringIdx];
                    byte b1 = ring[ringIdx + 1];
                    output[dst++] = b0;
                    if (dst < outLen) output[dst++] = b1;
                    counter += len;
                    break;
                }
                default:
                {
                    int byteLen = len * 2 + 2;
                    Require(src + byteLen <= input.Length, "Truncated MZX0 literal.");
                    int copyLen = Math.Min(byteLen, outLen - dst);
                    Buffer.BlockCopy(input, src, output, dst, copyLen);
                    dst += copyLen;
                    for (int i = 0; i < byteLen; i++)
                    {
                        ring[ringHead] = input[src + i];
                        ringHead = (ringHead + 1) & 127;
                    }
                    src += byteLen;
                    break;
                }
            }
            counter -= len + 1;
        }
        return output;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var header = ParseHeader(s, c.Limits, c.CancellationToken);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "mzp";

        var images = new List<DecodedImage>(header.Tiles.Count);
        long usedBytes = 0;
        try
        {
            for (int i = 0; i < header.Tiles.Count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                var tile = header.Tiles[i];
                byte[] buffer;
                if (tile.Size >= 4 && Magic(s, "MZX0"u8, tile.Offset))
                {
                    byte[] packed = Bytes(s, tile.Offset + 4, tile.Size - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                    buffer = UnpackMzx0(packed, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                }
                else
                {
                    buffer = Bytes(s, tile.Offset, tile.Size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                }

                int w, h;
                byte[] rgba;
                if (header.Characteristics == 0x0C)
                {
                    Require(buffer.Length >= 0x20 + 0x400 && buffer.AsSpan(0, 4).SequenceEqual("HEP\0"u8),
                        "Invalid MZP HEP tile.");
                    w = Size(U32(buffer, 0x14), c.Limits.MaxImageDimension);
                    h = Size(U32(buffer, 0x18), c.Limits.MaxImageDimension);
                    int rgbaBytes = Pixels(w, h, c.Limits, usedBytes);
                    int indexBytes = checked(w * h);
                    Require(buffer.Length >= 0x20 + indexBytes + 0x400, "Truncated MZP HEP payload.");
                    byte[] rawPal = new byte[0x400];
                    Buffer.BlockCopy(buffer, 0x20 + indexBytes, rawPal, 0, 0x400);
                    byte[] pal = ConvertPaletteRgba(rawPal);
                    rgba = new byte[rgbaBytes];
                    for (int p = 0; p < indexBytes; p++)
                    {
                        int po = buffer[0x20 + p] * 4;
                        int d = p * 4;
                        rgba[d] = pal[po];
                        rgba[d + 1] = pal[po + 1];
                        rgba[d + 2] = pal[po + 2];
                        rgba[d + 3] = pal[po + 3];
                    }
                    usedBytes = checked(usedBytes + rgbaBytes);
                }
                else
                {
                    w = header.TileWidth;
                    h = header.TileHeight;
                    int rgbaBytes = Pixels(w, h, c.Limits, usedBytes);
                    int tilePixels = checked(w * h);
                    rgba = new byte[rgbaBytes];
                    switch (header.Bpp)
                    {
                        case 4:
                        {
                            int srcLen = (tilePixels + 1) / 2;
                            Require(buffer.Length >= srcLen, "Truncated 4bpp MZP tile.");
                            byte[] pal = header.PaletteRgba!;
                            int px = 0;
                            for (int k = 0; k < srcLen && px < tilePixels; k++)
                            {
                                byte v = buffer[k];
                                int po0 = (v & 0x0F) * 4;
                                int d0 = px++ * 4;
                                rgba[d0] = pal[po0];
                                rgba[d0 + 1] = pal[po0 + 1];
                                rgba[d0 + 2] = pal[po0 + 2];
                                rgba[d0 + 3] = pal[po0 + 3];
                                if (px < tilePixels)
                                {
                                    int po1 = (v >> 4) * 4;
                                    int d1 = px++ * 4;
                                    rgba[d1] = pal[po1];
                                    rgba[d1 + 1] = pal[po1 + 1];
                                    rgba[d1 + 2] = pal[po1 + 2];
                                    rgba[d1 + 3] = pal[po1 + 3];
                                }
                            }
                            break;
                        }
                        case 8:
                        {
                            Require(buffer.Length >= tilePixels, "Truncated 8bpp MZP tile.");
                            byte[] pal = header.PaletteRgba!;
                            for (int p = 0; p < tilePixels; p++)
                            {
                                int po = buffer[p] * 4;
                                int d = p * 4;
                                rgba[d] = pal[po];
                                rgba[d + 1] = pal[po + 1];
                                rgba[d + 2] = pal[po + 2];
                                rgba[d + 3] = pal[po + 3];
                            }
                            break;
                        }
                        case 24:
                        case 32:
                        {
                            int offStart = checked(tilePixels * 2);
                            int alphaStart = checked(tilePixels * 3);
                            int need = header.Bpp == 32 ? checked(tilePixels * 4) : alphaStart;
                            Require(buffer.Length >= need, "Truncated truecolor MZP tile.");
                            for (int p = 0; p < tilePixels; p++)
                            {
                                int pq = U16(buffer, p * 2);
                                byte offByte = buffer[offStart + p];
                                int d = p * 4;
                                rgba[d] = (byte)(((pq & 0xF800) >> 8) | ((offByte >> 5) & 7));
                                rgba[d + 1] = (byte)(((pq & 0x07E0) >> 3) | ((offByte >> 3) & 3));
                                rgba[d + 2] = (byte)(((pq & 0x001F) << 3) | (offByte & 7));
                                rgba[d + 3] = header.Bpp == 32 ? buffer[alphaStart + p] : (byte)255;
                            }
                            break;
                        }
                    }
                    usedBytes = checked(usedBytes + rgbaBytes);
                }

                int ox = 0, oy = 0;
                if (header.Characteristics != 0x0C && header.TileXCount > 0 && header.TileYCount > 0)
                {
                    ox = (i % header.TileXCount) * header.TileWidth;
                    oy = (i / header.TileXCount) * header.TileHeight;
                }
                images.Add(new DecodedImage(w, h, rgba)
                {
                    Name = $"{stem}#{i + 1:D3}",
                    OffsetX = ox,
                    OffsetY = oy,
                    CanvasWidth = header.Width,
                    CanvasHeight = header.Height
                });
            }
        }
        catch
        {
            foreach (var img in images) img.Dispose();
            throw;
        }

        return ValueTask.FromResult(new DecodedImageSet(images)
        {
            CanvasWidth = header.Width,
            CanvasHeight = header.Height
        });
    }
}

// ---------------------------------------------------------------------------
// IKURA / D.O. images & animation
// ---------------------------------------------------------------------------

public sealed class IkuraTanImageDecoder()
    : ClassicImage("image.ikura.tan", "D.O. TAN Animation", "IKURA GDL / D.O.", ".tan")
{
    private const int MaxTanFrames = 4096;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 16 || s.Length < 2 + 4 + 4 + 0x400 + 2 + 4) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        int headerCount = s.ReadUInt16LE(0);
        if (headerCount <= 0 || headerCount > MaxTanFrames || headerCount > l.MaxEntryCount) return false;
        long indexPos = 2L + (long)headerCount * 4L;
        if (indexPos + 0x406 > s.Length || indexPos + 0x406 > l.MaxProbeBytes) return false;
        int w = s.ReadUInt16LE(indexPos);
        int h = s.ReadUInt16LE(indexPos + 2);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        int frameCount = s.ReadUInt16LE(indexPos + 0x404);
        if (frameCount <= 0 || frameCount > MaxTanFrames || frameCount > l.MaxEntryCount) return false;
        long tablePos = indexPos + 0x406;
        long baseOffset = tablePos + (long)frameCount * 4L;
        if (baseOffset >= s.Length) return false;
        if (tablePos + 4 <= l.MaxProbeBytes)
        {
            long firstRel = s.ReadUInt32LE(tablePos);
            if (baseOffset + firstRel >= s.Length) return false;
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int headerCount = Size(s.ReadUInt16LE(0), MaxTanFrames);
        long indexPos = checked(2L + (long)headerCount * 4L);
        Bounds(indexPos, 0x406, s.Length);
        int w = s.ReadUInt16LE(indexPos);
        int h = s.ReadUInt16LE(indexPos + 2);
        int frameBytes = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);
        byte[] paletteBgrx = Bytes(s, indexPos + 4, 0x400, 0x400, c.CancellationToken);
        int frameCount = Size(s.ReadUInt16LE(indexPos + 0x404), Math.Min(MaxTanFrames, c.Limits.MaxEntryCount));
        Require(frameCount > 0, "TAN animation contains no frames.");
        Size(checked((long)frameBytes * frameCount), c.Limits.MaxDecodedImageBytes);

        long tablePos = indexPos + 0x406;
        long baseOffset = checked(tablePos + (long)frameCount * 4L);
        Bounds(tablePos, (long)frameCount * 4L, s.Length);
        byte[] tableBytes = Bytes(s, tablePos, (long)frameCount * 4L, c.Limits.MaxIndexBytes, c.CancellationToken);
        var frameOffsets = new long[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            frameOffsets[i] = checked(baseOffset + U32(tableBytes, i * 4));
            Require(frameOffsets[i] < s.Length, "TAN frame offset outside container.");
        }

        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "tan";
        byte[] canvas = new byte[pixelCount];
        var frames = new List<DecodedImage>(frameCount);
        try
        {
            for (int f = 0; f < frameCount; f++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                long start = frameOffsets[f];
                long end = (f + 1 < frameCount && frameOffsets[f + 1] >= start) ? frameOffsets[f + 1] : s.Length;
                byte[] chunk = Bytes(s, start, end - start, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                ApplyTanFrame8(chunk, canvas, c.CancellationToken);
                byte[] rgba = ClassicWave4Helper.Indexed8ToRgba(canvas, paletteBgrx, w, h, w);
                frames.Add(new DecodedImage(w, h, rgba)
                {
                    Name = frameCount == 1 ? null : $"{stem}#{f:D2}",
                    CanvasWidth = w,
                    CanvasHeight = h
                });
            }
        }
        catch
        {
            foreach (var img in frames) img.Dispose();
            throw;
        }

        return ValueTask.FromResult(new DecodedImageSet(frames) { CanvasWidth = w, CanvasHeight = h });
    }

    private static void ApplyTanFrame8(byte[] chunk, byte[] output, CancellationToken ct)
    {
        int src = 0;
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < chunk.Length, "Truncated TAN frame stream.");
            int ctl = chunk[src++];
            switch (ctl)
            {
                case 0:
                {
                    Require(src + 2 <= chunk.Length, "Truncated TAN RLE opcode.");
                    int count = chunk[src++];
                    byte v = chunk[src++];
                    Require(dst + count <= output.Length, "TAN RLE exceeds frame bounds.");
                    for (int i = 0; i < count; i++) output[dst++] = v;
                    break;
                }
                case 1:
                {
                    Require(src + 2 <= chunk.Length, "Truncated TAN short backref.");
                    int count = chunk[src++];
                    int off = chunk[src++];
                    Wave6Batch3Helper.CopyOverlapped(output, dst - off, dst, count);
                    dst += count;
                    break;
                }
                case 2:
                {
                    Require(src + 3 <= chunk.Length, "Truncated TAN long backref.");
                    int count = chunk[src++];
                    int off = U16(chunk, src);
                    src += 2;
                    Wave6Batch3Helper.CopyOverlapped(output, dst - off, dst, count);
                    dst += count;
                    break;
                }
                case 3:
                {
                    Require(src < chunk.Length, "Truncated TAN short skip.");
                    dst += chunk[src++];
                    Require(dst <= output.Length, "TAN skip exceeds frame bounds.");
                    break;
                }
                case 4:
                {
                    Require(src + 2 <= chunk.Length, "Truncated TAN long skip.");
                    dst += U16(chunk, src);
                    src += 2;
                    Require(dst <= output.Length, "TAN skip exceeds frame bounds.");
                    break;
                }
                default:
                {
                    int count = ctl - 4;
                    Require(src + count <= chunk.Length && dst + count <= output.Length, "Truncated TAN literal.");
                    Buffer.BlockCopy(chunk, src, output, dst, count);
                    src += count;
                    dst += count;
                    break;
                }
            }
        }
    }
}

public sealed class IkuraGgsImageDecoder()
    : ClassicImage("image.ikura.ggs", "D.O. GGS", "IKURA GDL / D.O.", ".ggs")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 8 || s.Length < 11) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        int x = s.ReadInt16LE(0);
        int y = s.ReadInt16LE(2);
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int maxDim = Math.Min(0x4000, l.MaxImageDimension);
        if (x < 0 || y < 0 || w == 0 || h == 0 || w > maxDim || h > maxDim) return false;
        long outLen = checked((long)w * h * 3);
        if (checked((long)w * h * 4) > l.MaxDecodedImageBytes) return false;
        if (s.Length <= l.MaxProbeBytes)
        {
            byte[] stream = s.ReadBytesAt(8, (int)(s.Length - 8));
            return ValidateStream(stream, outLen);
        }
        return true;
    }

    private static bool ValidateStream(byte[] data, long outputLen)
    {
        int src = 0;
        for (int ch = 0; ch < 3; ch++)
        {
            long dst = ch;
            while (dst < outputLen)
            {
                if (src >= data.Length) return false;
                int ctl = data[src++];
                switch (ctl)
                {
                    case 0:
                        if (src + 2 > data.Length) return false;
                        dst += (long)data[src] * 3;
                        src += 2;
                        break;
                    case 1:
                        if (src + 2 > data.Length) return false;
                        if (data[src + 1] == 0 || dst - data[src + 1] < 0) return false;
                        dst += (long)data[src] * 3;
                        src += 2;
                        break;
                    case 2:
                    {
                        if (src + 3 > data.Length) return false;
                        int off = U16(data, src + 1);
                        if (off == 0 || dst - off < 0) return false;
                        dst += (long)data[src] * 3;
                        src += 3;
                        break;
                    }
                    case 3:
                        if (src >= data.Length) return false;
                        dst += data[src++];
                        break;
                    case 4:
                        if (src + 2 > data.Length) return false;
                        dst += U16(data, src);
                        src += 2;
                        break;
                    default:
                    {
                        int count = ctl - 4;
                        if (src + count > data.Length) return false;
                        src += count;
                        dst += (long)count * 3;
                        break;
                    }
                }
                if (dst > outputLen + 2) return false;
            }
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int ox = s.ReadInt16LE(0);
        int oy = s.ReadInt16LE(2);
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int maxDim = Math.Min(0x4000, c.Limits.MaxImageDimension);
        Require(ox >= 0 && oy >= 0 && w > 0 && h > 0 && w <= maxDim && h <= maxDim, "Invalid GGS header.");
        int rgbaSize = Pixels(w, h, c.Limits);
        int bgrSize = checked(w * h * 3);
        byte[] data = Bytes(s, 8, s.Length - 8, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bgr = new byte[bgrSize];

        int src = 0;
        for (int ch = 0; ch < 3; ch++)
        {
            int dst = ch;
            while (dst < bgr.Length)
            {
                if ((dst & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                Require(src < data.Length, "Truncated GGS stream.");
                int ctl = data[src++];
                switch (ctl)
                {
                    case 0:
                    {
                        Require(src + 2 <= data.Length, "Truncated GGS RLE opcode.");
                        int count = data[src++];
                        byte v = data[src++];
                        for (int i = 0; i < count; i++)
                        {
                            Require(dst < bgr.Length, "GGS RLE exceeds image bounds.");
                            bgr[dst] = v;
                            dst += 3;
                        }
                        break;
                    }
                    case 1:
                    {
                        Require(src + 2 <= data.Length, "Truncated GGS short backref.");
                        int count = data[src++];
                        int off = data[src++];
                        Require(off > 0, "Invalid GGS short backref offset.");
                        for (int i = 0; i < count; i++)
                        {
                            Require(dst < bgr.Length && dst - off >= 0, "GGS short backref out of range.");
                            bgr[dst] = bgr[dst - off];
                            dst += 3;
                        }
                        break;
                    }
                    case 2:
                    {
                        Require(src + 3 <= data.Length, "Truncated GGS long backref.");
                        int count = data[src++];
                        int off = U16(data, src);
                        src += 2;
                        Require(off > 0, "Invalid GGS long backref offset.");
                        for (int i = 0; i < count; i++)
                        {
                            Require(dst < bgr.Length && dst - off >= 0, "GGS long backref out of range.");
                            bgr[dst] = bgr[dst - off];
                            dst += 3;
                        }
                        break;
                    }
                    case 3:
                        Require(src < data.Length, "Truncated GGS short skip.");
                        dst += data[src++];
                        break;
                    case 4:
                        Require(src + 2 <= data.Length, "Truncated GGS long skip.");
                        dst += U16(data, src);
                        src += 2;
                        break;
                    default:
                    {
                        int count = ctl - 4;
                        Require(src + count <= data.Length, "Truncated GGS literal.");
                        for (int i = 0; i < count; i++)
                        {
                            Require(dst < bgr.Length, "GGS literal exceeds image bounds.");
                            bgr[dst] = data[src++];
                            dst += 3;
                        }
                        break;
                    }
                }
            }
        }

        byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(bgr, w, h, w * 3);
        Require(rgba.Length == rgbaSize);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = ox, OffsetY = oy }]));
    }
}

public sealed class IkuraVrsDoImageDecoder()
    : ClassicImage("image.ikura.vrs", "D.O. VRS (DO)", "IKURA GDL / D.O.", ".vrs", ".do")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 12 || s.Length < 12 + 0x300 + 1) return false;
        if (s.ReadUInt32LE(0) != 0x00004F44u) return false; // "DO\0\0"
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               checked((long)w * h * 4) <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);

        byte[] pal = Bytes(s, 12, 0x300, 0x300, c.CancellationToken);
        byte[] data = Bytes(s, 12 + 0x300, s.Length - (12 + 0x300), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] indices = new byte[pixelCount];

        int src = 0;
        int dst = 0;
        while (dst < indices.Length)
        {
            if ((dst & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(src < data.Length, "Truncated VRS stream.");
            int ctl = data[src++];
            if ((ctl & 0xC0) == 0)
            {
                int count = ctl & 0x3F;
                if (count == 0)
                {
                    Require(src < data.Length, "Truncated VRS literal count.");
                    count = data[src++] + 0x40;
                }
                Require(src + count <= data.Length && dst + count <= indices.Length, "Truncated VRS literal.");
                Buffer.BlockCopy(data, src, indices, dst, count);
                src += count;
                dst += count;
            }
            else if ((ctl & 0x80) == 0)
            {
                int count = ctl & 0x3F;
                if (count == 0)
                {
                    Require(src < data.Length, "Truncated VRS RLE count.");
                    count = data[src++] + 0x40;
                }
                count++;
                Wave6Batch3Helper.CopyOverlapped(indices, dst - 1, dst, count);
                dst += count;
            }
            else
            {
                Require(src < data.Length, "Truncated VRS backref.");
                int off = (data[src++] | ((ctl & 0x0F) << 8)) + 1;
                int count = (ctl >> 4) & 7;
                if (count == 0)
                {
                    Require(src < data.Length, "Truncated VRS backref count.");
                    count = data[src++] + 8;
                }
                count += 2;
                Wave6Batch3Helper.CopyOverlapped(indices, dst - off, dst, count);
                dst += count;
            }
        }

        // VRS palette stores entries in (B, R, G) order.
        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < pixelCount; i++)
        {
            int p = indices[i] * 3;
            int d = i * 4;
            rgba[d] = pal[p + 1];
            rgba[d + 1] = pal[p + 2];
            rgba[d + 2] = pal[p];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class IkuraYgpImageDecoder()
    : ClassicImage("image.ikura.ygp", "IKURA GDL YGP", "IKURA GDL / D.O.", ".ygp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 12 || s.Length < 20) return false;
        if (s.ReadUInt32LE(0) != 0x00504759u) return false; // "YGP\0"
        byte type = s.ReadUInt8(6);
        if (type is not (1 or 2)) return false;
        byte flags = s.ReadUInt8(7);
        int headerSize = s.ReadInt32LE(8);
        int minHeader = (flags & 4) != 0 ? 0x18 : 12;
        if (headerSize < minHeader || headerSize + 8L > s.Length) return false;
        if (headerSize + 8L <= l.MaxProbeBytes)
        {
            int dataSize = s.ReadInt32LE(headerSize);
            int w = s.ReadUInt16LE(headerSize + 4);
            int h = s.ReadUInt16LE(headerSize + 6);
            if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
            if ((flags & 1) != 0)
            {
                if (dataSize <= 0 || headerSize + 8L + dataSize > s.Length) return false;
            }
            else if (headerSize + 8L + checked((long)w * h * 4) > s.Length)
            {
                return false;
            }
        }
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte flags = s.ReadUInt8(7);
        int headerSize = s.ReadInt32LE(8);
        Require(headerSize >= ((flags & 4) != 0 ? 0x18 : 12), "Invalid YGP header size.");
        Bounds(headerSize, 8, s.Length);
        int dataSize = s.ReadInt32LE(headerSize);
        int w = s.ReadUInt16LE(headerSize + 4);
        int h = s.ReadUInt16LE(headerSize + 6);
        int ox = (flags & 4) != 0 ? s.ReadInt16LE(0x14) : 0;
        int oy = (flags & 4) != 0 ? s.ReadInt16LE(0x16) : 0;
        int rgbaSize = Pixels(w, h, c.Limits);
        long dataOffset = headerSize + 8L;

        byte[] bgra;
        if ((flags & 1) != 0)
        {
            byte[] input = Bytes(s, dataOffset, dataSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            bgra = new byte[rgbaSize];
            UnpackYgp(input, bgra, c.CancellationToken);
        }
        else
        {
            bgra = Bytes(s, dataOffset, rgbaSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        ClassicWave4Helper.BgraToRgbaInPlace(bgra);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, bgra) { OffsetX = ox, OffsetY = oy }]));
    }

    private static void UnpackYgp(byte[] input, byte[] output, CancellationToken ct)
    {
        int src = 0;
        int dst = 0;
        int remaining = input.Length;
        while (remaining > 0)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            remaining--;
            if ((ctl & 0xC0) == 0)
            {
                int count = ((ctl & 0x3F) + 1) * 4;
                Require(remaining >= count && dst + count <= output.Length, "YGP literal out of bounds.");
                Buffer.BlockCopy(input, src, output, dst, count);
                src += count;
                remaining -= count;
                dst += count;
            }
            else if ((ctl & 0xC0) == 0x40)
            {
                int count = ((ctl & 0x3F) + 1) * 4;
                Wave6Batch3Helper.CopyOverlapped(output, dst - 4, dst, count);
                dst += count;
            }
            else if ((ctl & 0xE0) == 0x80)
            {
                Require(remaining >= 1, "Truncated YGP short backref.");
                int count = ((ctl & 0x1F) + 1) * 4;
                int off = input[src++] * 4;
                remaining--;
                Wave6Batch3Helper.CopyOverlapped(output, dst - off, dst, count);
                dst += count;
            }
            else if ((ctl & 0xE0) == 0xA0)
            {
                Require(remaining >= 2, "Truncated YGP long backref.");
                int count = ((ctl & 0x1F) + 1) * 4;
                int off = U16(input, src) * 4;
                src += 2;
                remaining -= 2;
                Wave6Batch3Helper.CopyOverlapped(output, dst - off, dst, count);
                dst += count;
            }
        }
        Require(dst == output.Length, "Truncated YGP decoded image.");
    }
}

// ---------------------------------------------------------------------------
// Interheart / Candy Soft images
// ---------------------------------------------------------------------------

public sealed class InterheartBmpRleImageDecoder()
    : ClassicImage("image.interheart.bmprle", "BMP RLE", "Interheart / Candy Soft", ".bmp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 0x26 || s.Length < 0x26) return false;
        if (!Magic(s, "BMP24RLE"u8)) return false;
        if (s.ReadUInt16LE(8) != 0x4D42) return false; // embedded "BM"
        int unpackedSize = s.ReadInt32LE(0x0A);
        int headerSize = s.ReadInt32LE(0x12);
        uint w = s.ReadUInt32LE(0x1A);
        uint h = s.ReadUInt32LE(0x1E);
        int bpp = s.ReadUInt16LE(0x24);
        if (bpp != 24 || headerSize < 54 || unpackedSize <= headerSize) return false;
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        return unpackedSize <= l.MaxMemoryCacheBytes && 8L + headerSize <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpackedSize = Size(s.ReadInt32LE(0x0A), c.Limits.MaxMemoryCacheBytes);
        int headerSize = Size(s.ReadInt32LE(0x12), unpackedSize);
        int w = Size(s.ReadUInt32LE(0x1A), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x1E), c.Limits.MaxImageDimension);
        Pixels(w, h, c.Limits);

        byte[] output = new byte[unpackedSize];
        byte[] hdr = Bytes(s, 8, headerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        Buffer.BlockCopy(hdr, 0, output, 0, headerSize);

        byte[] compressed = Bytes(s, 8L + headerSize, s.Length - (8L + headerSize), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        int src = 0;
        int dst = headerSize;
        if (dst + 3 <= output.Length)
        {
            Require(src + 3 <= compressed.Length, "Truncated BMP24RLE pixel stream.");
            byte r = compressed[src++], g = compressed[src++], b = compressed[src++];
            while (dst + 3 <= output.Length)
            {
                if ((dst & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                output[dst++] = b;
                output[dst++] = g;
                output[dst++] = r;
                if (src + 3 > compressed.Length) break;
                byte nr = compressed[src++], ng = compressed[src++], nb = compressed[src++];
                if (nr == r && ng == g && nb == b)
                {
                    if (dst + 3 > output.Length) break;
                    output[dst++] = b;
                    output[dst++] = g;
                    output[dst++] = r;
                    Require(src + 2 <= compressed.Length, "Truncated BMP24RLE run count.");
                    int count = U16(compressed, src);
                    src += 2;
                    for (int i = 0; i < count && dst + 3 <= output.Length; i++)
                    {
                        output[dst++] = b;
                        output[dst++] = g;
                        output[dst++] = r;
                    }
                    if (src + 3 > compressed.Length) break;
                    nr = compressed[src++];
                    ng = compressed[src++];
                    nb = compressed[src++];
                }
                r = nr;
                g = ng;
                b = nb;
            }
        }

        var (dw, dh, rgba) = SkiaImageRgba.Decode(output, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(dw, dh, rgba)]));
    }
}

public sealed class InterheartEpfImageDecoder()
    : ClassicImage("image.interheart.epf", "Candy Soft EPF", "Interheart / Candy Soft", ".epf")
{
    private readonly record struct EpfHeader(int HeaderSize, int OffsetX, int OffsetY, int Width, int Height, int Bpp, int Version, int Colors);

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out EpfHeader hdr)
    {
        hdr = default;
        if (l.MaxProbeBytes < 14 || s.Length < 14) return false;
        int headerSize = s.ReadUInt16BE(0);
        if (headerSize == 14)
        {
            hdr = new EpfHeader(
                14,
                unchecked((short)s.ReadUInt16BE(2)),
                unchecked((short)s.ReadUInt16BE(4)),
                s.ReadUInt16BE(6),
                s.ReadUInt16BE(8),
                s.ReadUInt8(0x0A),
                s.ReadUInt8(0x0B),
                s.ReadUInt16BE(0x0C));
        }
        else if (headerSize == 10)
        {
            hdr = new EpfHeader(
                10,
                0,
                0,
                s.ReadUInt16BE(2),
                s.ReadUInt16BE(4),
                s.ReadUInt8(6),
                s.ReadUInt8(7),
                s.ReadUInt16BE(8));
        }
        else
        {
            return false;
        }
        if (hdr.Version is not (1 or 2)) return false;
        if (hdr.Bpp is not (1 or 8 or 24 or 32)) return false;
        int maxDim = Math.Min(0x4000, l.MaxImageDimension);
        if (hdr.Width == 0 || hdr.Height == 0 || hdr.Width > maxDim || hdr.Height > maxDim) return false;
        if (hdr.Colors > 256 || (hdr.Bpp >= 24 && hdr.Colors != 0)) return false;
        return hdr.HeaderSize + (long)hdr.Colors * 4 + 1 <= s.Length;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name)) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        return TryParseHeader(s, l, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out var hdr), "Invalid EPF header.");
        int rgbaSize = Pixels(hdr.Width, hdr.Height, c.Limits);

        byte[]? palette = null;
        long pos = hdr.HeaderSize;
        if (hdr.Colors > 0)
        {
            palette = Bytes(s, pos, hdr.Colors * 4L, 1024, c.CancellationToken);
            pos += palette.Length;
        }

        int pixelSize;
        int stride;
        if (hdr.Bpp == 24 || (hdr.Bpp == 32 && hdr.Version == 1))
        {
            pixelSize = 3;
            stride = checked(hdr.Width * 3);
        }
        else if (hdr.Bpp == 32)
        {
            pixelSize = 4;
            stride = checked(hdr.Width * 4);
        }
        else if (hdr.Bpp == 1)
        {
            pixelSize = 1;
            stride = (hdr.Width + 7) / 8;
        }
        else
        {
            pixelSize = 1;
            stride = hdr.Width;
        }

        int unpackedLen = Size(checked((long)stride * hdr.Height), c.Limits.MaxMemoryCacheBytes);
        byte[] compressed = Bytes(s, pos, s.Length - pos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] unpacked = UnpackEpfLz(compressed, unpackedLen, c.CancellationToken);

        byte[] rgba = new byte[rgbaSize];
        if (hdr.Bpp == 1)
        {
            for (int y = 0; y < hdr.Height; y++)
            {
                if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < hdr.Width; x++)
                {
                    int bit = (unpacked[y * stride + (x >> 3)] >> (7 - (x & 7))) & 1;
                    int d = (y * hdr.Width + x) * 4;
                    if (palette is not null && bit < hdr.Colors)
                    {
                        rgba[d] = palette[bit * 4 + 1];
                        rgba[d + 1] = palette[bit * 4 + 2];
                        rgba[d + 2] = palette[bit * 4 + 3];
                    }
                    else
                    {
                        byte v = bit != 0 ? (byte)255 : (byte)0;
                        rgba[d] = v;
                        rgba[d + 1] = v;
                        rgba[d + 2] = v;
                    }
                    rgba[d + 3] = 255;
                }
            }
        }
        else
        {
            int dstStride = checked(hdr.Width * 4);
            int src = 0;
            int blockSize = hdr.Bpp == 8 ? 144 : 80;
            for (int by = 0; by < hdr.Height; by += blockSize)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int bh = Math.Min(blockSize, hdr.Height - by);
                for (int bx = 0; bx < hdr.Width; bx += blockSize)
                {
                    int bw = Math.Min(blockSize, hdr.Width - bx);
                    int dstCol = by * dstStride + bx * 4;
                    for (int x = 0; x < bw; x++)
                    {
                        int dst = dstCol;
                        for (int y = 0; y < bh; y++)
                        {
                            if (pixelSize == 4)
                            {
                                rgba[dst + 3] = unpacked[src];
                                rgba[dst] = unpacked[src + 1];
                                rgba[dst + 1] = unpacked[src + 2];
                                rgba[dst + 2] = unpacked[src + 3];
                            }
                            else if (pixelSize == 3)
                            {
                                rgba[dst] = unpacked[src];
                                rgba[dst + 1] = unpacked[src + 1];
                                rgba[dst + 2] = unpacked[src + 2];
                                rgba[dst + 3] = 255;
                            }
                            else
                            {
                                byte idx = unpacked[src];
                                if (palette is not null)
                                {
                                    Require(idx < hdr.Colors, "EPF palette index out of range.");
                                    rgba[dst] = palette[idx * 4 + 1];
                                    rgba[dst + 1] = palette[idx * 4 + 2];
                                    rgba[dst + 2] = palette[idx * 4 + 3];
                                }
                                else
                                {
                                    rgba[dst] = idx;
                                    rgba[dst + 1] = idx;
                                    rgba[dst + 2] = idx;
                                }
                                rgba[dst + 3] = 255;
                            }
                            dst += dstStride;
                            src += pixelSize;
                        }
                        dstCol += 4;
                    }
                }
            }
        }

        return ValueTask.FromResult(new DecodedImageSet([
            new DecodedImage(hdr.Width, hdr.Height, rgba) { OffsetX = hdr.OffsetX, OffsetY = hdr.OffsetY }
        ]));
    }

    private static byte[] UnpackEpfLz(byte[] input, int outLen, CancellationToken ct)
    {
        byte[] output = new byte[outLen];
        byte[] frame = new byte[0x1000];
        byte[] bits = new byte[16];
        int framePos = 0;
        int src = 0;
        int dst = 0;

        while (dst < outLen)
        {
            if ((dst & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            if (src >= input.Length) break;
            int ctl = input[src++];
            bits[0] = (byte)(ctl & 1);
            bits[1] = 1;
            int runs = 0;
            for (int i = 1; i < 8; i++)
            {
                ctl >>= 1;
                if (bits[runs * 2] == (ctl & 1))
                    bits[runs * 2 + 1]++;
                else
                {
                    runs++;
                    bits[runs * 2] = (byte)(ctl & 1);
                    bits[runs * 2 + 1] = 1;
                }
            }
            for (int i = 0; i <= runs && dst < outLen; i++)
            {
                byte isLiteral = bits[i * 2];
                int runLen = bits[i * 2 + 1];
                if (isLiteral != 0)
                {
                    for (int j = 0; j < runLen && dst < outLen; j++)
                    {
                        Require(src < input.Length, "Truncated EPF literal.");
                        byte b = input[src++];
                        output[dst++] = b;
                        frame[framePos++ & 0xFFF] = b;
                    }
                }
                else
                {
                    for (int j = 0; j < runLen && dst < outLen; j++)
                    {
                        Require(src + 2 <= input.Length, "Truncated EPF backref.");
                        int word = U16(input, src);
                        src += 2;
                        int zcount = Math.Min((word & 0x0F) + 3, outLen - dst);
                        int off = word >> 4;
                        for (int k = 0; k < zcount; k++)
                        {
                            byte b = frame[off++ & 0xFFF];
                            output[dst++] = b;
                            frame[framePos++ & 0xFFF] = b;
                        }
                    }
                }
            }
        }
        Require(dst == outLen, "Truncated EPF image stream.");
        return output;
    }
}

public sealed class InterheartHmpImageDecoder()
    : ClassicImage("image.interheart.hmp", "Interheart HMP", "Interheart / Candy Soft", ".hmp")
{
    private static readonly byte[] DefaultPaletteRgb = BuildDefaultPalette();

    private static byte[] BuildDefaultPalette()
    {
        byte[] rgb = new byte[256 * 3];
        for (int i = 0; i < 256; i++)
        {
            rgb[i * 3] = (byte)i;
            rgb[i * 3 + 1] = (byte)i;
            rgb[i * 3 + 2] = (byte)i;
        }
        ReadOnlySpan<(int Index, byte R, byte G, byte B)> overrides =
        [
            (0, 0x00, 0x00, 0x00),
            (1, 0x00, 0x00, 0x7F),
            (2, 0x00, 0x7F, 0x00),
            (3, 0x00, 0x7F, 0x7F),
            (4, 0x7F, 0x00, 0x00),
            (5, 0x7F, 0x00, 0x7F),
            (6, 0x7F, 0x7F, 0x00),
            (7, 0x7F, 0x7F, 0x7F),
            (8, 0x00, 0x00, 0xFF),
            (9, 0x00, 0xFF, 0x00),
            (10, 0x00, 0xFF, 0xFF),
            (11, 0xFF, 0x00, 0x00),
            (12, 0xFF, 0x00, 0xFF),
            (13, 0xFF, 0xFF, 0x00),
            (14, 0xFF, 0xFF, 0xFF),
            (15, 0xFF, 0x00, 0x7F),
            (16, 0xFF, 0x7F, 0x7F),
            (17, 0x7F, 0x00, 0xFF),
            (18, 0xFF, 0xFF, 0x7F)
        ];
        foreach (var (idx, r, g, b) in overrides)
        {
            rgb[idx * 3] = r;
            rgb[idx * 3 + 1] = g;
            rgb[idx * 3 + 2] = b;
        }
        return rgb;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 8 || s.Length < 9) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        uint w = s.ReadUInt32LE(0);
        uint h = s.ReadUInt32LE(4);
        uint maxDim = (uint)Math.Min(0x7FFF, l.MaxImageDimension);
        if (w == 0 || w > maxDim || h == 0 || h > maxDim) return false;
        return s.Length == 8L + (long)w * h;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(0), Math.Min(0x7FFF, c.Limits.MaxImageDimension));
        int h = Size(s.ReadUInt32LE(4), Math.Min(0x7FFF, c.Limits.MaxImageDimension));
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);
        byte[] indices = Bytes(s, 8, pixelCount, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = indices[i] * 3;
            int d = i * 4;
            rgba[d] = DefaultPaletteRgb[p];
            rgba[d + 1] = DefaultPaletteRgb[p + 1];
            rgba[d + 2] = DefaultPaletteRgb[p + 2];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class InterheartKgImageDecoder()
    : ClassicImage("image.interheart.kg", "Interheart KG", "Interheart / Candy Soft", ".kg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 12 || s.Length < 16) return false;
        if (!Magic(s, "GCGK"u8)) return false;
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int packedSize = s.ReadInt32LE(8);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension || packedSize <= 0) return false;
        return checked(12L + (long)h * 4L + packedSize) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int packedSize = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
        int rgbaSize = Pixels(w, h, c.Limits);
        long tableBytes = checked((long)h * 4L);
        byte[] table = Bytes(s, 12, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        byte[] data = Bytes(s, 12L + tableBytes, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] rgba = new byte[rgbaSize];

        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = Size(U32(table, y * 4), data.Length);
            int dst = y * w * 4;
            for (int x = 0; x < w;)
            {
                Require(p + 2 <= data.Length, "Truncated KG row run.");
                byte alpha = data[p++];
                int count = data[p++];
                if (count == 0) count = 0x100;
                Require(x + count <= w, "KG row run exceeds width.");
                if (alpha == 0)
                {
                    dst += count * 4;
                }
                else
                {
                    Require(p + count * 3 <= data.Length, "Truncated KG pixel run.");
                    for (int n = 0; n < count; n++)
                    {
                        rgba[dst] = data[p++];
                        rgba[dst + 1] = data[p++];
                        rgba[dst + 2] = data[p++];
                        rgba[dst + 3] = alpha;
                        dst += 4;
                    }
                }
                x += count;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// ---------------------------------------------------------------------------
// Ivory archive & images
// ---------------------------------------------------------------------------

public sealed class IvoryPxArchiveFormat()
    : ClassicArchive("archive.ivory.px", "Ivory fPX", "Ivory", ".px")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 16 || s.Length < 20) return false;
        if (!Magic(s, "fPX "u8)) return false;
        if (s.ReadUInt32LE(4) != s.Length) return false;
        if (!Magic(s, "cTRK"u8, 8)) return false;
        uint firstSize = s.ReadUInt32LE(12);
        return firstSize >= 12 && checked(8L + firstSize) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "track";
        long offset = 8;
        while (offset < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (offset + 12 > s.Length || !Magic(s, "cTRK"u8, offset)) break;
            uint size = s.ReadUInt32LE(offset + 4);
            Require(size >= 12, "Invalid cTRK chunk size.");
            Bounds(offset, size, s.Length);
            int num = s.ReadInt32LE(offset + 8);
            yield return new Item($"{baseName}#{num:D4}.trk", offset, size);
            offset = checked(offset + size);
        }
    }
}

public sealed class IvoryMmdImageDecoder()
    : ClassicImage("image.ivory.mmd", "Ivory MMD", "Ivory", ".mmd")
{
    private static readonly byte[] ShiftTable =
    [
        0, 0, 0, 0, 1, 1, 2, 2, 2, 4, 4, 4, 8, 8, 8, 16,
        0, 2, 4, 8, 0, 2, 0, 2, 4, 0, 2, 4, 0, 2, 4, 0
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 0x18 || s.Length < 0x18) return false;
        if (!Magic(s, "MMD\x1A"u8)) return false;
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int size1 = s.ReadInt32LE(8);
        int size2 = s.ReadInt32LE(0x0C);
        int size3 = s.ReadInt32LE(0x10);
        int colors = s.ReadInt32LE(0x14);
        if (w == 0 || (w & 3) != 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (size1 <= 0 || size2 <= size1 || size3 <= 0 || colors <= 0 || colors > 0x100) return false;
        return checked(0x18L + size2 + size3 + (long)colors * 3L) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(4);
        int h = s.ReadUInt16LE(6);
        int size1 = Size(s.ReadInt32LE(8), c.Limits.MaxMemoryCacheBytes);
        int size2 = Size(s.ReadInt32LE(0x0C), c.Limits.MaxMemoryCacheBytes);
        int size3 = Size(s.ReadInt32LE(0x10), c.Limits.MaxMemoryCacheBytes);
        int colors = s.ReadInt32LE(0x14);
        Require(size2 > size1 && colors is > 0 and <= 0x100, "Invalid MMD header fields.");
        int rgbaSize = Pixels(w, h, c.Limits);
        int pixelCount = checked(w * h);

        byte[] buf1 = Bytes(s, 0x18, size1, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] buf2 = Bytes(s, 0x18L + size1, size2 - size1, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] lit = Bytes(s, 0x18L + size2, size3, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] pal = new byte[0x300];
        byte[] rawPal = Bytes(s, 0x18L + size2 + size3, colors * 3L, 0x300, c.CancellationToken);
        Buffer.BlockCopy(rawPal, 0, pal, 0, rawPal.Length);

        byte[] pixels = new byte[pixelCount];
        int cols = w / 4;
        byte[] line = new byte[cols];
        int mask = 0x80;
        int b1 = 0, b2 = 0, litPos = 0, dst = 0;

        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < cols; x++)
            {
                Require(b1 < buf1.Length, "Truncated MMD mask stream.");
                if ((mask & buf1[b1]) != 0)
                {
                    Require(b2 < buf2.Length, "Truncated MMD diff stream.");
                    line[x] ^= buf2[b2++];
                }
                mask >>= 1;
                if (mask == 0)
                {
                    mask = 0x80;
                    b1++;
                }
                byte p = line[x];
                int q = p >> 4;
                for (int j = 0; j < 2; j++)
                {
                    if (q != 0)
                    {
                        int off = ShiftTable[q + 16] + w * ShiftTable[q];
                        int src = dst - off;
                        Require(src >= 0 && dst + 2 <= pixels.Length, "Invalid MMD backref.");
                        pixels[dst++] = pixels[src];
                        pixels[dst++] = pixels[src + 1];
                    }
                    else
                    {
                        Require(litPos + 2 <= lit.Length && dst + 2 <= pixels.Length, "Truncated MMD literals.");
                        pixels[dst++] = lit[litPos++];
                        pixels[dst++] = lit[litPos++];
                    }
                    q = p & 0x0F;
                }
            }
        }

        byte[] rgba = new byte[rgbaSize];
        for (int i = 0; i < pixelCount; i++)
        {
            int po = pixels[i] * 3;
            int d = i * 4;
            rgba[d] = pal[po];
            rgba[d + 1] = pal[po + 1];
            rgba[d + 2] = pal[po + 2];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class IvoryMoeImageDecoder()
    : ClassicImage("image.ivory.moe", "Ivory MOE/SHW", "Ivory", ".moe", ".shw")
{
    private static bool IsShw(string name) =>
        Path.GetExtension(name).Equals(".shw", StringComparison.OrdinalIgnoreCase);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 4 || s.Length < 6) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        int w = s.ReadUInt16LE(0);
        int h = s.ReadUInt16LE(2);
        if (w == 0 || w > 800 || h == 0 || h > 600 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        int pixelSize = IsShw(name) ? 1 : 3;
        long total = (long)w * h;
        if (total * pixelSize < (s.Length - 4) / 10) return false;
        if (s.Length <= l.MaxProbeBytes)
        {
            byte[] data = s.ReadBytesAt(4, (int)(s.Length - 4));
            return ValidateRle(data, total, pixelSize);
        }
        return true;
    }

    private static bool ValidateRle(byte[] data, long totalPixels, int pixelSize)
    {
        int pos = 0;
        long dst = 0;
        while (dst < totalPixels)
        {
            if (pos >= data.Length) return false;
            int count = data[pos++];
            if ((count & 0x7F) == 0) return false;
            if ((count & 0x80) != 0)
            {
                int n = (int)Math.Min(count & 0x7F, totalPixels - dst);
                pos += n * pixelSize;
                if (pos > data.Length) return false;
                dst += n;
            }
            else
            {
                pos += pixelSize;
                if (pos > data.Length) return false;
                dst += count;
            }
            if (dst > totalPixels) return false;
        }
        return pos == data.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(0);
        int h = s.ReadUInt16LE(2);
        Require(w is > 0 and <= 800 && h is > 0 and <= 600, "Invalid MOE/SHW dimensions.");
        bool isShw = IsShw(name);
        int pixelSize = isShw ? 1 : 3;
        int rgbaSize = Pixels(w, h, c.Limits);
        int totalBytes = checked(w * h * pixelSize);
        byte[] data = Bytes(s, 4, s.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] pixels = new byte[totalBytes];

        int src = 0;
        int dst = 0;
        while (dst < pixels.Length)
        {
            if ((dst & 0x3FFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(src < data.Length, "Truncated MOE/SHW stream.");
            int count = data[src++];
            Require((count & 0x7F) != 0, "Invalid zero-length MOE/SHW run.");
            if ((count & 0x80) != 0)
            {
                int n = Math.Min(pixelSize * (count & 0x7F), pixels.Length - dst);
                Require(src + n <= data.Length, "Truncated MOE/SHW literal run.");
                Buffer.BlockCopy(data, src, pixels, dst, n);
                src += n;
                dst += n;
            }
            else
            {
                int n = count * pixelSize;
                Require(src + pixelSize <= data.Length && dst + n <= pixels.Length, "Invalid MOE/SHW repeat run.");
                Buffer.BlockCopy(data, src, pixels, dst, pixelSize);
                src += pixelSize;
                if (n > pixelSize)
                    Wave6Batch3Helper.CopyOverlapped(pixels, dst, dst + pixelSize, n - pixelSize);
                dst += n;
            }
        }

        if (!isShw)
        {
            byte[] rgba = ClassicWave4Helper.Bgr24ToRgba(pixels, w, h, w * 3);
            Require(rgba.Length == rgbaSize);
            return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
        }

        byte[] maskRgba = new byte[rgbaSize];
        for (int i = 0; i < pixels.Length; i++)
        {
            byte idx = pixels[i];
            Require(idx <= 16, "SHW alpha index out of range.");
            byte g = (byte)(idx * 255 / 16);
            int d = i * 4;
            maskRgba[d] = g;
            maskRgba[d + 1] = g;
            maskRgba[d + 2] = g;
            maskRgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, maskRgba)]));
    }
}

// ---------------------------------------------------------------------------
// KaGuYa PL00 / PL10 / APS3 / APS
// ---------------------------------------------------------------------------

public sealed class KaguyaPl00ImageDecoder()
    : ClassicImage("image.kaguya.pl00", "KaGuYa PL00", "KaGuYa", ".plt")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 42 || s.Length < 42) return false;
        if (!Magic(s, "PL00"u8)) return false;
        int count = s.ReadUInt16LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int bw = s.ReadInt32LE(14);
        int bh = s.ReadInt32LE(18);
        int fw = s.ReadInt32LE(30);
        int fh = s.ReadInt32LE(34);
        int ch = s.ReadInt32LE(38);
        if (bw <= 0 || bh <= 0 || bw > l.MaxImageDimension || bh > l.MaxImageDimension) return false;
        if (fw <= 0 || fh <= 0 || fw > l.MaxImageDimension || fh > l.MaxImageDimension) return false;
        return ch is 1 or 3 or 4 && checked(42L + (long)fw * fh * ch) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(4), c.Limits.MaxEntryCount);
        Require(count > 0, "PL00 contains no frames.");
        int baseX = s.ReadInt32LE(6);
        int baseY = s.ReadInt32LE(10);
        int baseW = s.ReadInt32LE(14);
        int baseH = s.ReadInt32LE(18);
        Pixels(baseW, baseH, c.Limits);

        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "pl00";
        long pos = 22;
        long usedBytes = 0;
        var frames = new List<DecodedImage>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                Bounds(pos, 20, s.Length);
                int ox = checked(baseX + s.ReadInt32LE(pos));
                int oy = checked(baseY + s.ReadInt32LE(pos + 4));
                int fw = s.ReadInt32LE(pos + 8);
                int fh = s.ReadInt32LE(pos + 12);
                int ch = s.ReadInt32LE(pos + 16);
                Require(ch is 1 or 3 or 4, "Unsupported PL00 channel count.");
                int rgbaBytes = Pixels(fw, fh, c.Limits, usedBytes);
                usedBytes = checked(usedBytes + rgbaBytes);
                pos += 20;
                byte[] raw = Bytes(s, pos, (long)fw * fh * ch, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                pos += raw.Length;
                frames.Add(new DecodedImage(fw, fh, Wave6Batch3Helper.DecodeKaguyaPlanes(raw, fw, fh, ch))
                {
                    Name = count == 1 ? null : $"{stem}#{i:D2}",
                    OffsetX = ox,
                    OffsetY = oy,
                    CanvasWidth = baseW,
                    CanvasHeight = baseH
                });
            }
        }
        catch
        {
            foreach (var img in frames) img.Dispose();
            throw;
        }
        return ValueTask.FromResult(new DecodedImageSet(frames) { CanvasWidth = baseW, CanvasHeight = baseH });
    }
}

public sealed class KaguyaPl10ImageDecoder()
    : ClassicImage("image.kaguya.pl10", "KaGuYa PL10", "KaGuYa", ".plt")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 42 || s.Length < 42) return false;
        if (!Magic(s, "PL10"u8)) return false;
        int count = s.ReadUInt16LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        int bw = s.ReadInt32LE(14);
        int bh = s.ReadInt32LE(18);
        int fw = s.ReadInt32LE(30);
        int fh = s.ReadInt32LE(34);
        int ch = s.ReadInt32LE(38);
        if (bw <= 0 || bh <= 0 || bw > l.MaxImageDimension || bh > l.MaxImageDimension) return false;
        if (fw <= 0 || fh <= 0 || fw > l.MaxImageDimension || fh > l.MaxImageDimension) return false;
        return ch is 1 or 3 or 4 && checked(42L + (long)fw * fh * ch) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt16LE(4), c.Limits.MaxEntryCount);
        Require(count > 0, "PL10 contains no frames.");
        int baseW = s.ReadInt32LE(14);
        int baseH = s.ReadInt32LE(18);
        Pixels(baseW, baseH, c.Limits);

        int fx = s.ReadInt32LE(22);
        int fy = s.ReadInt32LE(26);
        int fw = s.ReadInt32LE(30);
        int fh = s.ReadInt32LE(34);
        int ch = s.ReadInt32LE(38);
        Require(ch is 1 or 3 or 4, "Unsupported PL10 channel count.");
        int frameRgba = Pixels(fw, fh, c.Limits);
        Size(checked((long)frameRgba * count), c.Limits.MaxDecodedImageBytes);
        int rawLen = checked(fw * fh * ch);

        long pos = 42;
        byte[] raw = Bytes(s, pos, rawLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        pos += rawLen;

        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "pl10";
        var frames = new List<DecodedImage>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                if (i > 0)
                {
                    Bounds(pos, 5, s.Length);
                    int step = s.ReadUInt8(pos);
                    Require(step > 0, "Invalid PL10 RLE step.");
                    int packedLen = Size(s.ReadUInt32LE(pos + 1), c.Limits.MaxMemoryCacheBytes - 2L * rawLen);
                    pos += 5;
                    byte[] packed = Bytes(s, pos, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                    pos += packedLen;
                    byte[] delta = Wave2.ExpandKaguyaRuns(packed, rawLen, step, c.CancellationToken);
                    for (int b = 0; b < raw.Length; b++)
                    {
                        if ((b & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                        raw[b] = unchecked((byte)(raw[b] + delta[b]));
                    }
                }
                frames.Add(new DecodedImage(fw, fh, Wave6Batch3Helper.DecodeKaguyaPlanes(raw, fw, fh, ch))
                {
                    Name = count == 1 ? null : $"{stem}#{i:D2}",
                    OffsetX = fx,
                    OffsetY = fy,
                    CanvasWidth = baseW,
                    CanvasHeight = baseH
                });
            }
        }
        catch
        {
            foreach (var img in frames) img.Dispose();
            throw;
        }
        return ValueTask.FromResult(new DecodedImageSet(frames) { CanvasWidth = baseW, CanvasHeight = baseH });
    }
}

public sealed class KaguyaAps3ImageDecoder()
    : ClassicImage("image.kaguya.aps3", "KaGuYa APS3", "KaGuYa", ".aps", ".parts", ".ap3")
{
    private static readonly KaguyaApImageDecoder ApDecoder = new();

    private static ReadOnlySpan<byte> Aps3Magic => [0x04, (byte)'A', (byte)'P', (byte)'S', (byte)'3'];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 9 || s.Length < 19) return false;
        if (!Magic(s, Aps3Magic)) return false;
        return TryLocatePayload(s, l, forProbe: true, out _, out _, out _, out _);
    }

    internal static bool TryReadCompression(
        IBinarySource s,
        long pos,
        ResourceLimits l,
        bool forProbe,
        out bool isPacked,
        out long packedSize,
        out long unpackedSize,
        out long dataOffset)
    {
        isPacked = false;
        packedSize = 0;
        unpackedSize = 0;
        dataOffset = 0;
        long maxRead = forProbe ? Math.Min(s.Length, l.MaxProbeBytes) : s.Length;
        if (pos + 6 > maxRead) return false;
        int compression = s.ReadInt16LE(pos);
        if (compression == 0)
        {
            unpackedSize = s.ReadUInt32LE(pos + 2);
            dataOffset = pos + 6;
            if (unpackedSize < 12 || unpackedSize > l.MaxMemoryCacheBytes || dataOffset + unpackedSize > s.Length)
                return false;
            return true;
        }
        if (compression == 1)
        {
            if (pos + 10 > maxRead) return false;
            isPacked = true;
            packedSize = s.ReadUInt32LE(pos + 2);
            unpackedSize = s.ReadUInt32LE(pos + 6);
            dataOffset = pos + 10;
            if (packedSize <= 0 || unpackedSize < 12 || unpackedSize > l.MaxMemoryCacheBytes) return false;
            return packedSize <= l.MaxMemoryCacheBytes && dataOffset + packedSize <= s.Length;
        }
        return false;
    }

    private static bool TryLocatePayload(
        IBinarySource s,
        ResourceLimits l,
        bool forProbe,
        out bool isPacked,
        out long packedSize,
        out long unpackedSize,
        out long dataOffset)
    {
        isPacked = false;
        packedSize = 0;
        unpackedSize = 0;
        dataOffset = 0;
        long maxRead = forProbe ? Math.Min(s.Length, l.MaxProbeBytes) : s.Length;
        if (9 > maxRead) return false;
        int count = s.ReadInt32LE(5);
        if (count < 0 || count > l.MaxEntryCount) return false;
        long pos = 9;
        for (int i = 0; i < count; i++)
        {
            if (pos + 5 > maxRead) return false;
            int nameLen = s.ReadUInt8(pos + 4);
            pos = checked(pos + 5 + nameLen + 16 + 12);
            if (pos > maxRead) return false;
        }
        if (pos + 4 > maxRead) return false;
        long dataSize = s.ReadUInt32LE(pos);
        pos += 4;
        if (dataSize > s.Length - pos) return false;
        return TryReadCompression(s, pos, l, forProbe, out isPacked, out packedSize, out unpackedSize, out dataOffset);
    }

    internal static async ValueTask<DecodedImageSet> DecodeEmbeddedApAsync(
        string name,
        IBinarySource s,
        bool isPacked,
        long packedSize,
        long unpackedSize,
        long dataOffset,
        OperationContext c)
    {
        byte[] apBytes;
        if (isPacked)
        {
            Size(checked(packedSize + unpackedSize), c.Limits.MaxMemoryCacheBytes);
            byte[] packed = Bytes(s, dataOffset, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            apBytes = Wave2.KaguyaLz(packed, (int)unpackedSize, c.CancellationToken);
        }
        else
        {
            apBytes = Bytes(s, dataOffset, unpackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }
        using var apSource = new MemoryBinarySource(apBytes);
        var result = await ApDecoder.DecodeAsync(name, apSource, c).ConfigureAwait(false);
        if (!result.IsSuccess)
            throw new FormatFailure(result.Error!.Code, result.Error.Message);
        return result.Value;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryLocatePayload(s, c.Limits, forProbe: false, out bool isPacked, out long packedSize, out long unpackedSize, out long dataOffset),
            "Invalid APS3 header.");
        return DecodeEmbeddedApAsync(name, s, isPacked, packedSize, unpackedSize, dataOffset, c);
    }
}

public sealed class KaguyaApsImageDecoder()
    : ClassicImage("image.kaguya.aps", "KaGuYa APS", "KaGuYa", ".aps", ".parts")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 16 || s.Length < 20) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        if (!TryLocatePayload(s, l, forProbe: true, out bool isPacked, out _, out _, out long dataOffset))
            return false;
        if (!isPacked && dataOffset + 2 <= l.MaxProbeBytes && dataOffset + 2 <= s.Length && !Magic(s, "AP"u8, dataOffset))
            return false;
        return true;
    }

    private static bool TryLocatePayload(
        IBinarySource s,
        ResourceLimits l,
        bool forProbe,
        out bool isPacked,
        out long packedSize,
        out long unpackedSize,
        out long dataOffset)
    {
        isPacked = false;
        packedSize = 0;
        unpackedSize = 0;
        dataOffset = 0;
        long maxRead = forProbe ? Math.Min(s.Length, l.MaxProbeBytes) : s.Length;
        if (2 > maxRead) return false;
        int nameCount = s.ReadInt16LE(0);
        if (nameCount is <= 0 or > 1000) return false;
        long pos = 2;
        for (int i = 0; i < nameCount; i++)
        {
            if (pos + 4 > maxRead) return false;
            int nameLen = s.ReadInt32LE(pos);
            if (nameLen is <= 0 or > 260) return false;
            pos = checked(pos + 4 + nameLen);
            if (pos > maxRead) return false;
        }
        if (pos + 2 > maxRead) return false;
        int tileCount = s.ReadInt16LE(pos);
        pos += 2;
        if (tileCount is <= 0 or > 1000) return false;
        for (int i = 0; i < tileCount; i++)
        {
            if (pos + 4 > maxRead) return false;
            int nameLen = s.ReadInt32LE(pos);
            if (nameLen is <= 0 or > 260) return false;
            pos = checked(pos + 4 + nameLen + 0x0C + 16 + 0x28);
            if (pos > maxRead) return false;
        }
        return KaguyaAps3ImageDecoder.TryReadCompression(s, pos, l, forProbe, out isPacked, out packedSize, out unpackedSize, out dataOffset);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryLocatePayload(s, c.Limits, forProbe: false, out bool isPacked, out long packedSize, out long unpackedSize, out long dataOffset),
            "Invalid APS header.");
        return KaguyaAps3ImageDecoder.DecodeEmbeddedApAsync(name, s, isPacked, packedSize, unpackedSize, dataOffset, c);
    }
}

// ---------------------------------------------------------------------------
// KID structural archives (DAT RAW & P2T)
// ---------------------------------------------------------------------------

public sealed class KidDatRawArchiveFormat()
    : ClassicArchive("archive.kid.datraw", "KID DAT RAW", "KID", ".dat")
{
    private const int EntryCount = 4096;
    private const int TableSize = EntryCount * 8; // 0x8000

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < TableSize || TableSize > l.MaxIndexBytes || s.Length < TableSize + 1024L)
            return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;

        byte[] table = s.ReadBytesAt(0, TableSize);
        int nonZero = 0;
        for (int i = 0; i < EntryCount; i++)
        {
            uint offSectors = U32(table, i * 8);
            uint sizeKb = U32(table, i * 8 + 4);
            long off = (long)offSectors * 2048L + TableSize;
            long size = (long)sizeKb * 1024L;
            if (off > s.Length || size > s.Length || off + size > s.Length)
                return false;
            if (size > 0) nonZero++;
        }
        return nonZero > 0 && nonZero <= l.MaxEntryCount;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(stem)) stem = "dat";
        byte[] table = Bytes(s, 0, TableSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < EntryCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint offSectors = U32(table, i * 8);
            uint sizeKb = U32(table, i * 8 + 4);
            long off = (long)offSectors * 2048L + TableSize;
            long size = (long)sizeKb * 1024L;
            Bounds(off, size, s.Length);
            if (size == 0) continue;
            yield return new Item($"{stem}{i:D5}", off, size);
        }
    }
}

public sealed class KidP2tArchiveFormat()
    : ClassicArchive("archive.kid.p2t", "KID P2T", "KID", ".p2t")
{
    private const int EntryStride = 64;
    private static readonly byte[] Tim2Header =
    [
        0x54, 0x49, 0x4D, 0x32, 0x04, 0x00, 0x01, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    ];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 0x20 || s.Length < 0x20) return false;
        if (Wave6Batch3Helper.HasStandardMediaOrArchiveMagic(s, l)) return false;
        long headerEnd = s.ReadUInt32LE(0x08);
        uint numFiles = s.ReadUInt32LE(0x0C);
        long dataStartBase = s.ReadUInt32LE(0x10);
        if (numFiles == 0 || numFiles > 0xFFFF || numFiles > l.MaxEntryCount) return false;
        long tableEnd = checked(headerEnd + (long)numFiles * EntryStride);
        if (headerEnd < 0x14 || tableEnd > s.Length || tableEnd > l.MaxIndexBytes || dataStartBase > s.Length)
            return false;
        if (headerEnd + EntryStride > l.MaxProbeBytes) return false;
        if (s.ReadUInt32LE(headerEnd + 48) != 0xFFFFFFFFu) return false;
        long rawOffset = s.ReadUInt32LE(headerEnd + 52);
        long compLen = s.ReadUInt32LE(headerEnd + 60);
        long sizeInfoOff = checked(dataStartBase + rawOffset);
        return compLen > 0 && checked(sizeInfoOff + 4 + compLen) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long headerEnd = s.ReadUInt32LE(0x08);
        int numFiles = Size(s.ReadUInt32LE(0x0C), Math.Min(0xFFFF, c.Limits.MaxEntryCount));
        long dataStartBase = s.ReadUInt32LE(0x10);
        byte[] table = Bytes(s, headerEnd, (long)numFiles * EntryStride, c.Limits.MaxIndexBytes, c.CancellationToken);

        for (int i = 0; i < numFiles; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = i * EntryStride;
            Require(U32(table, p + 48) == 0xFFFFFFFFu, "Invalid P2T table marker.");
            long rawOffset = U32(table, p + 52);
            long compLen = U32(table, p + 60);
            long sizeInfoOff = checked(dataStartBase + rawOffset);
            Bounds(sizeInfoOff, checked(4L + compLen), s.Length);
            int realUnpacked = Size(s.ReadUInt32LE(sizeInfoOff), c.Limits.MaxExtractionBytes - 64);
            byte[] timChunk = table.AsSpan(p, 48).ToArray();
            long dataOff = sizeInfoOff + 4;
            long finalSize = checked(Tim2Header.Length + timChunk.Length + realUnpacked);

            yield return new Item($"{i:D4}.tm2", dataOff, compLen, finalSize, ctx =>
            {
                Size(checked(compLen + realUnpacked + 64), ctx.Limits.MaxMemoryCacheBytes);
                byte[] compressed = Bytes(s, dataOff, compLen, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                byte[] body = Wave2.Lzss(compressed, realUnpacked, cancellationToken: ctx.CancellationToken);
                byte[] output = new byte[finalSize];
                Buffer.BlockCopy(Tim2Header, 0, output, 0, Tim2Header.Length);
                Buffer.BlockCopy(timChunk, 0, output, Tim2Header.Length, timChunk.Length);
                Buffer.BlockCopy(body, 0, output, Tim2Header.Length + timChunk.Length, body.Length);
                return output;
            });
        }
    }
}

// ---------------------------------------------------------------------------
// KiriKiri / KAG System XPK1 archive (including PE/MZ overlay SFX)
// ---------------------------------------------------------------------------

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
