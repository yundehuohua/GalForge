// Format references (MIT): GARbro-Mod ArcFormats/MAI/ArcMAI.cs & ImageMAI.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class MaiRle
{
    internal static void Unpack(ReadOnlySpan<byte> input, byte[] output, int pixelSize, CancellationToken ct)
    {
        Require(pixelSize is 1 or 3 or 4, "Invalid MAI pixel size.");
        int src = 0;
        int dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            byte code = input[src++];
            Require(code != 0x80, "Invalid MAI RLE control code 0x80.");
            if (code < 0x80)
            {
                int count = Math.Min(code * pixelSize, output.Length - dst);
                Require(src + count <= input.Length, "Truncated MAI RLE literal run.");
                input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
            else
            {
                int run = code & 0x7F;
                int count = Math.Min(run * pixelSize, output.Length - dst);
                Require(src + pixelSize <= input.Length && count >= pixelSize, "Truncated MAI RLE repeat run.");
                ReadOnlySpan<byte> pixel = input.Slice(src, pixelSize);
                src += pixelSize;
                for (int written = 0; written + pixelSize <= count; written += pixelSize)
                    pixel.CopyTo(output.AsSpan(dst + written, pixelSize));
                dst += count;
            }
        }
        Require(dst == output.Length, "Truncated MAI RLE output.");
    }
}

internal sealed class MaiArcArchive()
    : ClassicArchive("archive.mai.mai", "MAI Archive", "MAI", ".arc")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MAI\n"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x28 || l.MaxProbeBytes < 0x10 || !Magic(s, "MAI\n"u8))
            return false;
        if (s.ReadUInt32LE(4) != s.Length) return false;
        int count = s.ReadInt32LE(8);
        if (count <= 0 || count > l.MaxEntryCount || count > 0xFFFFF) return false;
        int dirEntries = s.ReadUInt16LE(0x0E);
        long indexSize = (long)count * 0x18L + (long)dirEntries * 8L;
        return indexSize <= l.MaxIndexBytes && 0x10L + indexSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(8), Math.Min(c.Limits.MaxEntryCount, 0xFFFFF));
        int dirLevel = s.ReadUInt8(0x0D);
        int dirEntries = s.ReadUInt16LE(0x0E);
        long tableBytes = Size((long)count * 0x18L, c.Limits.MaxIndexBytes);
        long dirBytes = Size((long)dirEntries * 8L, c.Limits.MaxIndexBytes - tableBytes);
        Bounds(0x10, checked(tableBytes + dirBytes), s.Length);

        byte[] table = Bytes(s, 0x10, tableBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var folders = new List<(string Name, int Index)>();
        if (dirEntries > 0 && dirLevel == 2)
        {
            byte[] dirTable = Bytes(s, 0x10 + tableBytes, dirBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
            for (int i = 0; i < dirEntries; i++)
            {
                int dp = i * 8;
                string folderName = Wave7Batch4Helper.ReadCString(dirTable.AsSpan(dp, 4));
                int folderIdx = I32(dirTable, dp + 4);
                folders.Add((folderName, folderIdx));
            }
        }

        int folderPos = 0;
        int nextFolder = folders.Count == 0 ? count : folders[0].Index;
        string currentFolder = string.Empty;
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            while (i >= nextFolder && folderPos < folders.Count)
            {
                currentFolder = folders[folderPos++].Name;
                nextFolder = folderPos == folders.Count ? count : folders[folderPos].Index;
            }
            int p = i * 0x18;
            string entryName = Wave7Batch4Helper.ReadCString(table.AsSpan(p, 0x10));
            Require(!string.IsNullOrWhiteSpace(entryName), "Empty MAI entry name.");
            string combined = string.IsNullOrEmpty(currentFolder) ? entryName : $"{currentFolder}/{entryName}";
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(combined, out string safeName), "Invalid MAI entry path.");
            long offset = U32(table, p + 0x10);
            long size = U32(table, p + 0x14);
            Bounds(offset, size, s.Length);
            items.Add(new Item(safeName, offset, size, size));
        }
        return items;
    }
}

internal sealed class MaiCmImage()
    : ClassicImage("image.mai.cm", "MAI CM Image", "MAI", ".cmp")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("CM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20 || !Magic(s, "CM"u8))
            return false;
        if (s.ReadUInt8(0x0E) != 1) return false;
        uint size = s.ReadUInt32LE(2);
        if (size != s.Length) return false;
        int w = s.ReadUInt16LE(6);
        int h = s.ReadUInt16LE(8);
        int colors = s.ReadUInt16LE(0x0A);
        int bpp = s.ReadUInt8(0x0C);
        uint dataOff = s.ReadUInt32LE(0x10);
        uint dataLen = s.ReadUInt32LE(0x14);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (bpp is not (8 or 24 or 32) || colors > 256) return false;
        return dataOff >= 0x20 && dataOff + (long)dataLen <= size;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x20, 0x20);
        int w = U16(hdr, 6);
        int h = U16(hdr, 8);
        int colors = U16(hdr, 0x0A);
        int bpp = hdr[0x0C];
        int pixelSize = bpp / 8;
        bool isComp = hdr[0x0D] != 0;
        long dataOff = U32(hdr, 0x10);
        long dataLen = U32(hdr, 0x14);
        int rgbaLen = Pixels(w, h, c.Limits);

        byte[] palette = [];
        if (colors > 0)
            palette = Bytes(s, 0x20, checked(colors * 3L), 256 * 3);

        long stride = checked((long)w * pixelSize);
        int rawLen = Size(checked(stride * h), c.Limits.MaxMemoryCacheBytes);
        byte[] raw = Bytes(s, dataOff, dataLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] pixels;
        if (isComp)
        {
            pixels = new byte[rawLen];
            MaiRle.Unpack(raw, pixels, pixelSize, c.CancellationToken);
        }
        else
        {
            Require(raw.Length >= rawLen, "MAI CM pixel payload is truncated.");
            pixels = raw;
        }

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sr = (h - 1 - y) * (int)stride;
            int dr = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int dp = dr + x * 4;
                if (pixelSize == 1)
                {
                    int idx = pixels[sr + x] * 3;
                    Require(idx + 2 < palette.Length, "MAI CM palette index out of range.");
                    rgba[dp] = palette[idx + 2];
                    rgba[dp + 1] = palette[idx + 1];
                    rgba[dp + 2] = palette[idx];
                    rgba[dp + 3] = 255;
                }
                else
                {
                    int sp = sr + x * pixelSize;
                    rgba[dp] = pixels[sp + 2];
                    rgba[dp + 1] = pixels[sp + 1];
                    rgba[dp + 2] = pixels[sp];
                    rgba[dp + 3] = 255; // Bgr24 / Bgr32 are opaque
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class MaiAmImage()
    : ClassicImage("image.mai.am", "MAI AM Image", "MAI", ".amp", ".ami")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x30 || !Magic(s, "AM"u8))
            return false;
        uint size = s.ReadUInt32LE(2);
        if (size != s.Length) return false;
        int amType = s.ReadUInt8(0x16);
        if (amType is not (1 or 2) || s.ReadUInt8(0x18) != 1) return false;
        int w = s.ReadUInt16LE(6);
        int h = s.ReadUInt16LE(8);
        int mw = s.ReadUInt16LE(0x0A);
        int mh = s.ReadUInt16LE(0x0C);
        int colors = s.ReadUInt16LE(0x12);
        int bpp = s.ReadUInt8(0x14);
        long dataOff = s.ReadUInt32LE(0x1A);
        long dataLen = s.ReadUInt32LE(0x1E);
        long maskOff = s.ReadUInt32LE(0x22);
        long maskLen = s.ReadUInt32LE(0x26);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if (mw <= 0 || mh <= 0 || mw > l.MaxImageDimension || mh > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes || (long)mw * mh > l.MaxDecodedImageBytes) return false;
        if (bpp is not (8 or 24 or 32) || colors > 256) return false;
        return dataOff >= 0x30 && maskOff >= 0x30 &&
               dataOff + dataLen <= size && maskOff + maskLen <= size &&
               dataLen + maskLen <= size;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x30, 0x30);
        int w = U16(hdr, 6);
        int h = U16(hdr, 8);
        int mw = U16(hdr, 0x0A);
        int mh = U16(hdr, 0x0C);
        int colors = U16(hdr, 0x12);
        int pixelSize = hdr[0x14] / 8;
        bool isComp = hdr[0x15] != 0;
        long dataOff = U32(hdr, 0x1A);
        long dataLen = U32(hdr, 0x1E);
        long maskOff = U32(hdr, 0x22);
        long maskLen = U32(hdr, 0x26);
        bool isMaskComp = hdr[0x2A] != 0;
        int rgbaLen = Pixels(w, h, c.Limits);

        byte[] palette = colors > 0 ? Bytes(s, 0x30, checked(colors * 3L), 256 * 3) : [];
        int stride = checked(w * pixelSize);
        int colorLen = Size(checked((long)stride * h), c.Limits.MaxMemoryCacheBytes);
        byte[] colorRaw = Bytes(s, dataOff, dataLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] colorBuf;
        if (isComp)
        {
            colorBuf = new byte[colorLen];
            MaiRle.Unpack(colorRaw, colorBuf, pixelSize, c.CancellationToken);
        }
        else
        {
            Require(colorRaw.Length >= colorLen, "MAI AM color payload is truncated.");
            colorBuf = colorRaw;
        }

        int maskTarget = Size(checked((long)mw * mh), c.Limits.MaxMemoryCacheBytes);
        byte[] maskRaw = Bytes(s, maskOff, maskLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] alpha;
        if (isMaskComp)
        {
            alpha = new byte[maskTarget];
            MaiRle.Unpack(maskRaw, alpha, 1, c.CancellationToken);
        }
        else
        {
            alpha = maskRaw;
        }
        Require(alpha.Length >= checked(w * h), "MAI AM mask payload is too small.");

        byte[] rgba = new byte[rgbaLen];
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int sr = (h - 1 - y) * stride;
            int mr = y * w;
            int dr = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                byte a = alpha[mr + x];
                int dp = dr + x * 4;
                if (pixelSize == 1)
                {
                    int idx = colorBuf[sr + x] * 3;
                    Require(idx + 2 < palette.Length, "MAI AM palette index out of range.");
                    byte b = palette[idx];
                    byte g = palette[idx + 1];
                    byte r = palette[idx + 2];
                    if (r == 0 && g == 0xFE && b == 0)
                        a = 0;
                    else if (a == 0)
                        a = 0xFF;
                    else
                        a = unchecked((byte)(a * 0x11));
                    rgba[dp] = r;
                    rgba[dp + 1] = g;
                    rgba[dp + 2] = b;
                    rgba[dp + 3] = a;
                }
                else
                {
                    int sp = sr + x * pixelSize;
                    rgba[dp] = colorBuf[sp + 2];
                    rgba[dp + 1] = colorBuf[sp + 1];
                    rgba[dp + 2] = colorBuf[sp];
                    rgba[dp + 3] = a;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class MaiMaskImage()
    : ClassicImage("image.mai.msk", "MAI MSK Image", "MAI", ".msk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x410))
            return false;
        if (Magic(s, "msk\0"u8) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        uint size = s.ReadUInt32LE(0);
        if (size != s.Length) return false;
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        int comp = s.ReadInt32LE(12);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (comp == 0) return (long)w * h + 0x410L == size;
        if (comp == 1) return size > 0x410 && s.ReadUInt8(0x410) is not (0 or 0x80);
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        bool isComp = s.ReadInt32LE(12) == 1;
        int rgbaLen = Pixels(w, h, c.Limits);

        byte[] palette = Bytes(s, 0x10, 0x400, 0x400);
        int count = Size(checked((long)w * h), c.Limits.MaxMemoryCacheBytes);
        byte[] raw = Bytes(s, 0x410, s.Length - 0x410, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] indices;
        if (isComp)
        {
            indices = new byte[count];
            MaiRle.Unpack(raw, indices, 1, c.CancellationToken);
        }
        else
        {
            Require(raw.Length >= count, "MAI MSK pixel payload is truncated.");
            indices = raw;
        }

        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int p = indices[i] * 4;
            int d = i * 4;
            rgba[d] = palette[p + 2];
            rgba[d + 1] = palette[p + 1];
            rgba[d + 2] = palette[p];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
