// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

public sealed class Gpk2ArchiveFormat() : ClassicArchive("archive.gpk2", "GPK2", "GPK2", ".gpk2")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GPK2"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 8 || !Magic(s, "GPK2"u8)) return false;
        long idxOff = s.ReadUInt32LE(4);
        if (idxOff < 8 || idxOff + 4 > s.Length) return false;
        int count = s.ReadInt32LE(idxOff);
        return count > 0 && count <= l.MaxEntryCount && idxOff + 4 + (long)count * 0x88L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long idxOff = s.ReadUInt32LE(4);
        int count = Size(s.ReadInt32LE(idxOff), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, idxOff + 4, (long)count * 0x88L, c.Limits.MaxIndexBytes);
        for (int i = 0; i < count; i++)
        {
            int p = i * 0x88;
            long off = U32(table, p);
            long size = U32(table, p + 4);
            string entryName = NameLenient(table.AsSpan(p + 8, 0x80));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid GPK2 entry name.");
            Bounds(off, size, s.Length);
            yield return new(entryName, off, size);
        }
    }
}

// GPK2 GFB
public sealed class Gpk2GfbImageDecoder() : ClassicImage("image.gpk2.gfb", "GPK2 GFB", "GPK2", ".gfb")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GFB "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x40 || l.MaxProbeBytes < 0x40 || !Magic(s, "GFB "u8)) return false;
        int w = s.ReadInt32LE(0x1C), h = s.ReadInt32LE(0x20);
        int bpp = s.ReadUInt16LE(0x26);
        int dataOff = s.ReadInt32LE(0x14);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               bpp is 8 or 16 or 24 or 32 && dataOff >= 0x40 && dataOff < s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int packedSize = s.ReadInt32LE(0x0C);
        int unpackedSize = Size(s.ReadInt32LE(0x10), c.Limits.MaxDecodedImageBytes);
        int dataOff = s.ReadInt32LE(0x14);
        int w = Size(s.ReadUInt32LE(0x1C), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x20), c.Limits.MaxImageDimension);
        int bpp = s.ReadUInt16LE(0x26);

        byte[]? palette = null;
        int palColorSize = 4;
        if (bpp == 8 && dataOff > 0x40)
        {
            int palLen = Math.Min(0x400, dataOff - 0x40);
            Bounds(0x40, palLen, s.Length);
            palette = Bytes(s, 0x40, palLen, 0x400);
            palColorSize = Math.Max(3, palLen / 256);
        }

        byte[] raw;
        if (packedSize != 0)
        {
            Bounds(dataOff, packedSize, s.Length);
            byte[] packed = Bytes(s, dataOff, packedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            raw = ClassicWave4Helper.UnpackLzss(packed, unpackedSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }
        else
        {
            Bounds(dataOff, unpackedSize, s.Length);
            raw = Bytes(s, dataOff, unpackedSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        }

        int stride = raw.Length / h;
        Require(stride >= checked(w * (bpp / 8)), "GFB unpacked stride smaller than image width.");
        bool hasAlpha = false;
        if (bpp == 32)
        {
            for (int p = 3; p < raw.Length; p += 4)
                if (raw[p] > 0) { hasAlpha = true; break; }
        }

        int rgbaLen = Pixels(w, h, c.Limits);
        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < h; y++)
        {
            int sy = (h - 1 - y) * stride;
            int dy = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int di = dy + x * 4;
                switch (bpp)
                {
                    case 32:
                        rgba[di] = raw[sy + x * 4 + 2];
                        rgba[di + 1] = raw[sy + x * 4 + 1];
                        rgba[di + 2] = raw[sy + x * 4];
                        rgba[di + 3] = hasAlpha ? raw[sy + x * 4 + 3] : (byte)255;
                        break;
                    case 24:
                        rgba[di] = raw[sy + x * 3 + 2];
                        rgba[di + 1] = raw[sy + x * 3 + 1];
                        rgba[di + 2] = raw[sy + x * 3];
                        rgba[di + 3] = 255;
                        break;
                    case 16:
                        ushort v = (ushort)U16(raw, sy + x * 2);
                        int r = (v >> 11) & 0x1F;
                        int g = (v >> 5) & 0x3F;
                        int b = v & 0x1F;
                        rgba[di] = (byte)((r << 3) | (r >> 2));
                        rgba[di + 1] = (byte)((g << 2) | (g >> 4));
                        rgba[di + 2] = (byte)((b << 3) | (b >> 2));
                        rgba[di + 3] = 255;
                        break;
                    case 8:
                        byte idx = raw[sy + x];
                        if (palette is not null && idx * palColorSize + 2 < palette.Length)
                        {
                            int pi = idx * palColorSize;
                            rgba[di] = palette[pi + 2];
                            rgba[di + 1] = palette[pi + 1];
                            rgba[di + 2] = palette[pi];
                        }
                        else
                        {
                            rgba[di] = rgba[di + 1] = rgba[di + 2] = idx;
                        }
                        rgba[di + 3] = 255;
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported GFB color depth {bpp}.");
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
