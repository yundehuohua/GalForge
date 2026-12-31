// Format references (MIT): GARbro-Mod ArcFormats/EmonEngine/ArcEME.cs & ImageBMP.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class EmonEngineEmeArchive()
    : ClassicArchive("archive.emonengine.eme", "Emon Engine EME", "EmonEngine", ".eme", ".rre")
{
    private const int RecordSize = 0x60;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("RREDATA "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x90 || l.MaxProbeBytes < 8 || !Magic(s, "RREDATA "u8)) return false;
        int count = s.ReadInt32LE(s.Length - 4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexBytes = (long)count * RecordSize;
        if (indexBytes > l.MaxIndexBytes || s.Length - 4 - indexBytes < 48) return false;
        try
        {
            long indexOff = s.Length - 4 - indexBytes;
            byte[] key = Bytes(s, indexOff - 40, 40, 40);
            byte[] first = Bytes(s, indexOff, RecordSize, RecordSize);
            Decrypt(first, 0, RecordSize, key);
            string entryName = Wave7Batch4Helper.ReadCString(first.AsSpan(0, 0x40));
            return Wave7Batch1Helper.IsStrictFileName(entryName);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(s.Length - 4), c.Limits.MaxEntryCount);
        long indexBytes = Size((long)count * RecordSize, c.Limits.MaxIndexBytes);
        long indexOff = s.Length - 4 - indexBytes;
        Require(indexOff >= 48, "Invalid EME index offset.");

        byte[] key = Bytes(s, indexOff - 40, 40, 40);
        byte[] index = Bytes(s, indexOff, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);
        var items = new List<Item>(count);

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int pos = i * RecordSize;
            Decrypt(index, pos, RecordSize, key);
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(pos, 0x40));
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safePath),
                "Invalid EME entry path.");
            int frameSize = U16(index, pos + 0x40);
            int initPos = U16(index, pos + 0x42);
            if (frameSize != 0)
            {
                Require(frameSize >= 2 && frameSize <= 0x10000, "Invalid EME LZSS frame size.");
                initPos = (frameSize - initPos) % frameSize;
            }
            int subType = I32(index, pos + 0x48);
            long size = U32(index, pos + 0x4C);
            long unpacked = U32(index, pos + 0x50);
            long offset = U32(index, pos + 0x54);
            Bounds(offset, size, s.Length);

            long capOff = offset, capSize = size, capUnpacked = unpacked;
            int capFrame = frameSize, capInit = initPos;
            if (subType == 3)
            {
                items.Add(new Item(safePath, capOff, capSize, capUnpacked,
                    ctx => OpenScript(s, capOff, capSize, capUnpacked, capFrame, capInit, key, ctx)));
            }
            else if (subType == 4)
            {
                string pngPath = Path.ChangeExtension(safePath, ".png");
                items.Add(new Item(pngPath, capOff, capSize, null,
                    ctx => OpenImagePng(s, capOff, capSize, capFrame, capInit, key, ctx)));
            }
            else if (subType == 5 && size > 4)
            {
                items.Add(new Item(safePath, capOff, capSize, capSize, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] data = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    Decrypt(data, 0, 4, key);
                    return data;
                }));
            }
            else
            {
                items.Add(new Item(safePath, capOff, capSize, capSize));
            }
        }
        return items;
    }

    private static byte[] OpenScript(
        IBinarySource s, long offset, long size, long unpacked, int frameSize, int initPos, byte[] key, OperationContext ctx)
    {
        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
        Bounds(offset, 12, s.Length);
        byte[] hdr = Bytes(s, offset, 12, 12);
        Decrypt(hdr, 0, 12, key);
        if (frameSize == 0)
        {
            byte[] rest = Bytes(s, offset + 12, size, max, ctx.CancellationToken);
            byte[] combined = new byte[Size(12L + rest.Length, max)];
            Buffer.BlockCopy(hdr, 0, combined, 0, 12);
            Buffer.BlockCopy(rest, 0, combined, 12, rest.Length);
            return combined;
        }
        int totalLen = Size(unpacked, max);
        int part2Len = I32(hdr, 4);
        if (part2Len > 0 && part2Len < totalLen)
        {
            uint part1Packed = U32(hdr, 0);
            int part1Len = totalLen - part2Len;
            byte[] output = new byte[totalLen];
            long p1Off = checked(offset + 12 + part1Packed);
            Require(part1Packed <= size && p1Off <= s.Length, "Invalid EME split script offset.");
            byte[] p1Src = Bytes(s, p1Off, size - part1Packed, max, ctx.CancellationToken);
            UnpackCustomLzss(p1Src, output, 0, part1Len, frameSize, initPos, ctx.CancellationToken);
            byte[] p2Src = Bytes(s, offset + 12, part1Packed, max, ctx.CancellationToken);
            UnpackCustomLzss(p2Src, output, part1Len, part2Len, frameSize, initPos, ctx.CancellationToken);
            return output;
        }
        else
        {
            byte[] src = Bytes(s, offset + 12, size, max, ctx.CancellationToken);
            byte[] output = new byte[totalLen];
            UnpackCustomLzss(src, output, 0, totalLen, frameSize, initPos, ctx.CancellationToken);
            return output;
        }
    }

    private static byte[] OpenImagePng(
        IBinarySource s, long offset, long size, int frameSize, int initPos, byte[] key, OperationContext ctx)
    {
        const int headerSize = 32;
        Bounds(offset, headerSize, s.Length);
        byte[] hdr = Bytes(s, offset, headerSize, headerSize);
        Decrypt(hdr, 0, headerSize, key);
        int bpp = U16(hdr, 0) & 0xFF;
        int width = U16(hdr, 2);
        int height = U16(hdr, 4);
        int colors = U16(hdr, 6);
        int stride = I32(hdr, 8);
        Require(bpp is 7 or 8 or 24 or 32, $"Unsupported EME image bpp {bpp}.");
        Pixels(width, height, ctx.Limits);
        Require(stride > 0, "Invalid EME image stride.");

        long pos = offset + headerSize;
        byte[] paletteRgbx = [];
        if (colors != 0 && bpp != 7)
        {
            int palCount = Math.Max(colors, 3);
            long palBytes = checked((long)palCount * 4);
            paletteRgbx = Bytes(s, pos, palBytes, 1024);
            pos += palBytes;
        }

        int pixelBytes = Size(checked((long)stride * height), ctx.Limits.MaxMemoryCacheBytes);
        byte[] raw = Bytes(s, pos, size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        byte[] pixels;
        if (frameSize != 0)
        {
            pixels = new byte[pixelBytes];
            UnpackCustomLzss(raw, pixels, 0, pixelBytes, frameSize, initPos, ctx.CancellationToken);
        }
        else
        {
            Require(raw.Length >= pixelBytes, "Truncated EME raw image.");
            pixels = raw;
        }

        byte[] rgba = new byte[checked(width * height * 4)];
        if (bpp == 7)
        {
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                int sr = y * stride;
                int dr = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    byte g = pixels[sr + x];
                    rgba[dr++] = g;
                    rgba[dr++] = g;
                    rgba[dr++] = g;
                    rgba[dr++] = 255;
                }
            }
        }
        else if (bpp == 8)
        {
            int palEntries = paletteRgbx.Length / 4;
            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                int sr = (height - 1 - y) * stride;
                int dr = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int idx = pixels[sr + x];
                    if (idx < palEntries)
                    {
                        int p = idx * 4;
                        rgba[dr++] = paletteRgbx[p];
                        rgba[dr++] = paletteRgbx[p + 1];
                        rgba[dr++] = paletteRgbx[p + 2];
                    }
                    else
                    {
                        rgba[dr++] = 0;
                        rgba[dr++] = 0;
                        rgba[dr++] = 0;
                    }
                    rgba[dr++] = 255;
                }
            }
        }
        else
        {
            rgba = Wave7Batch4Helper.PixelsToRgba(pixels, width, height, bpp, stride, hasAlpha: false, flipped: true);
        }
        return Wave6Batch4Helper.EncodeRgbaPng(rgba, width, height, ctx.CancellationToken);
    }

    private static void UnpackCustomLzss(
        byte[] input, byte[] output, int dstStart, int count, int frameSize, int initPos, CancellationToken ct)
    {
        byte[] frame = new byte[frameSize];
        int framePos = initPos;
        int frameMask = frameSize - 1;
        bool isPow2 = (frameSize & frameMask) == 0;
        int src = 0;
        int dst = dstStart;
        int dstEnd = dstStart + count;

        while (dst < dstEnd && src < input.Length)
        {
            if (((dst - dstStart) & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && dst < dstEnd && src < input.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = isPow2 ? (framePos + 1) & frameMask : (framePos + 1) % frameSize;
                    output[dst++] = b;
                }
                else
                {
                    if (src + 1 >= input.Length) break;
                    int lo = input[src++];
                    int hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int len = Math.Min(3 + (hi & 0x0F), dstEnd - dst);
                    for (int k = 0; k < len; k++)
                    {
                        int idx = isPow2 ? off & frameMask : off % frameSize;
                        byte v = frame[idx];
                        off++;
                        frame[framePos] = v;
                        framePos = isPow2 ? (framePos + 1) & frameMask : (framePos + 1) % frameSize;
                        output[dst++] = v;
                    }
                }
            }
        }
        Require(dst == dstEnd, "Truncated EME LZSS stream.");
    }

    internal static void Decrypt(byte[] buffer, int offset, int length, byte[] routine)
    {
        int wordCount = length / 4;
        int keyIndex = routine.Length;
        for (int i = 7; i >= 0; i--)
        {
            keyIndex -= 4;
            uint key = U32(routine, keyIndex);
            switch (routine[i])
            {
                case 1:
                    for (int j = 0; j < wordCount; j++)
                    {
                        int p = offset + j * 4;
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(p, 4), U32(buffer, p) ^ key);
                    }
                    break;
                case 2:
                    for (int j = 0; j < wordCount; j++)
                    {
                        int p = offset + j * 4;
                        uint v = U32(buffer, p);
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(p, 4), v ^ key);
                        key = v;
                    }
                    break;
                case 4:
                    for (int j = 0; j < wordCount; j++)
                    {
                        int p = offset + j * 4;
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(p, 4), ShiftValue(U32(buffer, p), key));
                    }
                    break;
                case 8:
                    InitTable(buffer, offset, length, key);
                    break;
            }
        }
    }

    private static uint ShiftValue(uint val, uint key)
    {
        int shift = 0;
        uint result = 0;
        for (int i = 0; i < 32; i++)
        {
            shift = unchecked(shift + (int)key);
            result |= ((val >> i) & 1u) << (shift & 31);
        }
        return result;
    }

    private static void InitTable(byte[] buffer, int offset, int length, uint key)
    {
        if (length <= 0) return;
        byte[] table = new byte[length];
        long x = 0;
        for (int i = 0; i < length; i++)
        {
            x = (x + key) % length;
            table[x] = buffer[offset + i];
        }
        Buffer.BlockCopy(table, 0, buffer, offset, length);
    }
}
