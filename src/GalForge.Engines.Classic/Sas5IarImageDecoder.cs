// Format references: GARbro-Mod ArcFormats/Sas5/ArcIAR.cs and ImageIAR.cs (MIT, morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for SAS5 IAR image entries (raw <c>.iarbin</c> payloads with LZSS,
/// diff overlays, and layer composition) as well as GARbro intermediate <c>IAR\0SAS5</c> images.
/// </summary>
public sealed class Sas5IarImageDecoder()
    : ClassicImage("image.sas5.iar", "SAS5 IAR Image", "SAS5", ".iarbin")
{
    private const int MaxCompositeDepth = 8;
    private static ReadOnlySpan<byte> IntermediateMagic => "IAR\0SAS5"u8;

    private readonly record struct RawHeader(
        int HeaderSize,
        int Flags,
        bool Compressed,
        int Bpp,
        int UnpackedSize,
        int PaletteSize,
        int PackedSize,
        int OffsetX,
        int OffsetY,
        int Width,
        int Height,
        int Stride);

    private sealed class IarBitmap(
        int width, int height, int bpp, int stride, int offsetX, int offsetY, byte[] data, byte[]? palette)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int Bpp { get; set; } = bpp;
        public int Stride { get; set; } = stride;
        public int OffsetX { get; set; } = offsetX;
        public int OffsetY { get; set; } = offsetY;
        public byte[] Data { get; } = data;
        public byte[]? Palette { get; } = palette;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes >= 0x28 && s.Length >= 0x28 && Magic(s, IntermediateMagic))
        {
            uint w = s.ReadUInt32LE(0x08);
            uint h = s.ReadUInt32LE(0x0C);
            int bpp = s.ReadInt32LE(0x18);
            int stride = s.ReadInt32LE(0x1C);
            int palSize = s.ReadInt32LE(0x20);
            int imgSize = s.ReadInt32LE(0x24);
            return w > 0 && h > 0 && w <= limits.MaxImageDimension && h <= limits.MaxImageDimension
                   && bpp is 8 or 24 or 32 && stride > 0 && palSize >= 0 && palSize <= 0x1000
                   && imgSize >= 0 && 0x28L + palSize + imgSize <= s.Length;
        }

        return TryParseRawHeader(s, limits, out _);
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        IarBitmap bmp;
        if (s.Length >= 0x28 && Magic(s, IntermediateMagic))
        {
            bmp = DecodeIntermediate(s, c.Limits, c.CancellationToken);
        }
        else
        {
            string? prefix = TryGetPrefix(name, out int selfIndex);
            var visited = new HashSet<int>();
            if (selfIndex >= 0)
                visited.Add(selfIndex);
            bmp = await DecodeRawAsync(s, prefix, c, visited, depth: 0).ConfigureAwait(false);
        }

        int rgbaSize = Pixels(bmp.Width, bmp.Height, c.Limits);
        byte[] rgba = new byte[rgbaSize];
        ConvertToRgba(bmp, rgba, c.CancellationToken);

        return new DecodedImageSet([
            new DecodedImage(bmp.Width, bmp.Height, rgba, metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["iar.bpp"] = bmp.Bpp.ToString(CultureInfo.InvariantCulture)
            })
            {
                OffsetX = -bmp.OffsetX,
                OffsetY = -bmp.OffsetY
            }
        ]);
    }

    private static bool TryParseRawHeader(IBinarySource s, ResourceLimits limits, out RawHeader header)
    {
        header = default;
        if (limits.MaxProbeBytes < 0x2C || s.Length < 0x30)
            return false;

        int flags = s.ReadUInt16LE(0);
        int bpp = (flags & 0x3E) switch
        {
            0x02 => 8,
            0x1C => 24,
            0x3C => 32,
            _ => 0
        };
        if (bpp == 0)
            return false;

        bool compressed = s.ReadUInt8(3) != 0;
        int unpackedSize = s.ReadInt32LE(8);
        uint palSize = s.ReadUInt32LE(0x0C);
        int packedSize = s.ReadInt32LE(0x10);
        int ox = s.ReadInt32LE(0x18);
        int oy = s.ReadInt32LE(0x1C);
        uint w = s.ReadUInt32LE(0x20);
        uint h = s.ReadUInt32LE(0x24);
        int stride = s.ReadInt32LE(0x28);

        if (w == 0 || h == 0 || w > (uint)limits.MaxImageDimension || h > (uint)limits.MaxImageDimension)
            return false;
        if (unpackedSize <= 0 || stride < 0 || palSize > 0x1000)
            return false;

        long payloadLen = compressed ? packedSize : unpackedSize;
        if (payloadLen < 0)
            return false;

        long headerSize = s.Length - palSize - payloadLen;
        if (headerSize is not (0x30 or 0x40 or 0x48))
            return false;

        if ((flags & 0x1800) == 0)
        {
            if (stride < (long)w * (bpp / 8) || (long)h * stride > unpackedSize)
                return false;
        }

        header = new RawHeader((int)headerSize, flags, compressed, bpp, unpackedSize, (int)palSize, packedSize,
            ox, oy, (int)w, (int)h, stride);
        return true;
    }

    private static IarBitmap DecodeIntermediate(IBinarySource s, ResourceLimits limits, CancellationToken ct)
    {
        int width = Size(s.ReadUInt32LE(0x08), limits.MaxImageDimension);
        int height = Size(s.ReadUInt32LE(0x0C), limits.MaxImageDimension);
        int ox = s.ReadInt32LE(0x10);
        int oy = s.ReadInt32LE(0x14);
        int bpp = s.ReadInt32LE(0x18);
        int stride = s.ReadInt32LE(0x1C);
        int palSize = s.ReadInt32LE(0x20);
        int imgSize = s.ReadInt32LE(0x24);

        Require(bpp is 8 or 24 or 32 && stride >= checked(width * (bpp / 8)) && palSize >= 0 && palSize <= 0x1000);
        Require(imgSize >= checked(stride * height), "IAR intermediate image buffer too small.");
        byte[]? palette = palSize > 0 ? Bytes(s, 0x28, palSize, 0x1000, ct) : null;
        byte[] pixels = Bytes(s, checked(0x28L + palSize), imgSize, limits.MaxDecodedImageBytes, ct);
        return new IarBitmap(width, height, bpp, stride, ox, oy, pixels, palette);
    }

    private static async ValueTask<IarBitmap> DecodeRawAsync(
        IBinarySource s,
        string? prefix,
        OperationContext c,
        HashSet<int> visited,
        int depth)
    {
        Require(TryParseRawHeader(s, c.Limits, out RawHeader header), "Invalid SAS5 IAR entry header.");
        long offset = header.HeaderSize;
        byte[]? palette = null;
        if (header.PaletteSize > 0)
        {
            palette = Bytes(s, offset, header.PaletteSize, 0x1000, c.CancellationToken);
            offset += header.PaletteSize;
        }

        int unpackedLen = Size(header.UnpackedSize, c.Limits.MaxMemoryCacheBytes);
        byte[] data;
        if (header.Compressed)
        {
            byte[] packed = Bytes(s, offset, header.PackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            Size(checked((long)packed.Length + unpackedLen), c.Limits.MaxMemoryCacheBytes);
            data = Decompress(packed, unpackedLen, c.CancellationToken);
        }
        else
        {
            data = Bytes(s, offset, unpackedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        }

        var image = new IarBitmap(header.Width, header.Height, header.Bpp, header.Stride,
            header.OffsetX, header.OffsetY, data, palette);

        if ((header.Flags & 0x1000) != 0)
            return await CombineLayersAsync(image, prefix, c, visited, depth).ConfigureAwait(false);
        if ((header.Flags & 0x800) != 0)
            return await CombineDiffAsync(image, prefix, c, visited, depth).ConfigureAwait(false);
        return image;
    }

    private static async ValueTask<IarBitmap> LoadEntryByIndexAsync(
        string? prefix,
        int index,
        OperationContext c,
        HashSet<int> visited,
        int depth)
    {
        if (depth >= MaxCompositeDepth)
            throw new FormatFailure(DiagnosticCode.MalformedData, "SAS5 IAR composite recursion limit exceeded.");
        if (index < 0 || prefix is null || c.CompanionResolver is null)
            throw new FormatFailure(DiagnosticCode.MissingCompanion, $"SAS5 IAR composite image requires companion entry #{index:D5}.");
        if (!visited.Add(index))
            throw new FormatFailure(DiagnosticCode.MalformedData, $"SAS5 IAR composite cycle detected at entry #{index:D5}.");

        try
        {
            string companionName = $"{prefix}#{index:D5}.iarbin";
            var opened = await c.CompanionResolver.TryOpenCompanionAsync(companionName, c).ConfigureAwait(false);
            if (!opened.IsSuccess)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing SAS5 IAR companion '{companionName}'.");
            using IBinarySource compSource = opened.Value;
            return await DecodeRawAsync(compSource, prefix, c, visited, depth + 1).ConfigureAwait(false);
        }
        finally
        {
            visited.Remove(index);
        }
    }

    private static async ValueTask<IarBitmap> CombineDiffAsync(
        IarBitmap overlay,
        string? prefix,
        OperationContext c,
        HashSet<int> visited,
        int depth)
    {
        byte[] stream = overlay.Data;
        Bounds(0, 12, stream.Length);
        int baseIndex = I32(stream, 0);
        int diffY = I32(stream, 4);
        int diffCount = I32(stream, 8);
        Require(diffY >= 0 && diffCount >= 0 && diffY <= overlay.Height && diffCount <= overlay.Height - diffY,
            "Invalid SAS5 IAR diff bounds.");

        int pixelSize = overlay.Bpp / 8;
        Require(overlay.Stride >= checked(overlay.Width * pixelSize), "Invalid SAS5 IAR overlay stride.");
        IarBitmap baseImg = await LoadEntryByIndexAsync(prefix, baseIndex, c, visited, depth).ConfigureAwait(false);

        byte[] output;
        int fullBytes = Size(checked((long)overlay.Height * overlay.Stride), c.Limits.MaxDecodedImageBytes);
        if (overlay.Height != baseImg.Height || overlay.Stride != baseImg.Stride)
        {
            output = new byte[fullBytes];
            int srcHeight = Math.Min(overlay.Height, baseImg.Height);
            int srcStride = Math.Min(overlay.Stride, baseImg.Stride);
            int dstY = baseImg.OffsetY < overlay.OffsetY ? overlay.OffsetY - baseImg.OffsetY : 0;
            int dstX = baseImg.OffsetX < overlay.OffsetX ? (overlay.OffsetX - baseImg.OffsetX) * pixelSize : 0;
            int dstPos = checked(dstY * overlay.Stride + dstX);
            int srcPos = 0;
            for (int y = 0; y < srcHeight; y++)
            {
                if (dstPos >= 0 && dstPos + srcStride <= output.Length && srcPos + srcStride <= baseImg.Data.Length)
                    baseImg.Data.AsSpan(srcPos, srcStride).CopyTo(output.AsSpan(dstPos, srcStride));
                srcPos = checked(srcPos + baseImg.Stride);
                dstPos = checked(dstPos + overlay.Stride);
            }
        }
        else
        {
            Require(baseImg.Data.Length >= fullBytes, "SAS5 IAR base image buffer too small.");
            output = (byte[])baseImg.Data.Clone();
        }

        int src = 12;
        int dstRow = checked(diffY * overlay.Stride);
        for (int i = 0; i < diffCount; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Bounds(src, 2, stream.Length);
            int chunkCount = U16(stream, src);
            src += 2;
            int x = 0;
            for (int j = 0; j < chunkCount; j++)
            {
                Bounds(src, 4, stream.Length);
                int skip = checked(pixelSize * U16(stream, src));
                int copy = checked(pixelSize * U16(stream, src + 2));
                src += 4;
                x = checked(x + skip);
                Bounds(src, copy, stream.Length);
                Bounds(dstRow + x, copy, output.Length);
                stream.AsSpan(src, copy).CopyTo(output.AsSpan(dstRow + x, copy));
                src += copy;
                x = checked(x + copy);
            }
            dstRow += overlay.Stride;
        }

        return new IarBitmap(overlay.Width, overlay.Height, overlay.Bpp, overlay.Stride,
            overlay.OffsetX, overlay.OffsetY, output, overlay.Palette);
    }

    private static async ValueTask<IarBitmap> CombineLayersAsync(
        IarBitmap layers,
        string? prefix,
        OperationContext c,
        HashSet<int> visited,
        int depth)
    {
        int stride = checked(layers.Width * 4);
        int size = Pixels(layers.Width, layers.Height, c.Limits);
        var canvas = new IarBitmap(layers.Width, layers.Height, 32, stride, layers.OffsetX, layers.OffsetY, new byte[size], null);
        byte[] cmd = layers.Data;
        int src = 0;
        int ox = 0, oy = 0;

        while (src < cmd.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte op = cmd[src++];
            switch (op)
            {
                case 0x21:
                    Bounds(src, 4, cmd.Length);
                    ox += BinaryPrimitives.ReadInt16LittleEndian(cmd.AsSpan(src, 2));
                    oy += BinaryPrimitives.ReadInt16LittleEndian(cmd.AsSpan(src + 2, 2));
                    src += 4;
                    break;

                case 0x00:
                case 0x20:
                {
                    Bounds(src, 4, cmd.Length);
                    int index = I32(cmd, src);
                    src += 4;
                    IarBitmap layer = await LoadEntryByIndexAsync(prefix, index, c, visited, depth).ConfigureAwait(false);
                    layer.OffsetX -= ox;
                    layer.OffsetY -= oy;
                    if (op == 0x20)
                        ApplyMask(canvas, layer);
                    else
                        BlendLayer(canvas, layer);
                    break;
                }

                default:
                    throw new InvalidDataException($"Unknown SAS5 IAR layer opcode 0x{op:X2}.");
            }
        }

        return canvas;
    }

    private static void BlendLayer(IarBitmap dst, IarBitmap src)
    {
        if (src.Bpp != 32)
            return;
        if (!Intersect(dst, src, out int dx, out int dy, out int sx, out int sy, out int w, out int h))
            return;
        for (int row = 0; row < h; row++)
        {
            int dstOff = (dy + row) * dst.Stride + dx * 4;
            int srcOff = (sy + row) * src.Stride + sx * 4;
            for (int col = 0; col < w; col++)
            {
                int sp = srcOff + col * 4;
                int dp = dstOff + col * 4;
                if (sp + 4 > src.Data.Length || dp + 4 > dst.Data.Length)
                    continue;
                int sa = src.Data[sp + 3];
                if (sa == 0)
                    continue;
                if (sa == 255 || dst.Data[dp + 3] == 0)
                {
                    src.Data.AsSpan(sp, 4).CopyTo(dst.Data.AsSpan(dp, 4));
                }
                else
                {
                    int inv = 255 - sa;
                    dst.Data[dp + 0] = (byte)((src.Data[sp + 0] * sa + dst.Data[dp + 0] * inv) / 255);
                    dst.Data[dp + 1] = (byte)((src.Data[sp + 1] * sa + dst.Data[dp + 1] * inv) / 255);
                    dst.Data[dp + 2] = (byte)((src.Data[sp + 2] * sa + dst.Data[dp + 2] * inv) / 255);
                    dst.Data[dp + 3] = (byte)Math.Max(sa, dst.Data[dp + 3]);
                }
            }
        }
    }

    private static void ApplyMask(IarBitmap dst, IarBitmap mask)
    {
        if (mask.Bpp != 8)
            return;
        if (!Intersect(dst, mask, out int dx, out int dy, out int sx, out int sy, out int w, out int h))
            return;
        for (int row = 0; row < h; row++)
        {
            int dstOff = (dy + row) * dst.Stride + dx * 4 + 3;
            int srcOff = (sy + row) * mask.Stride + sx;
            for (int col = 0; col < w; col++)
            {
                int sp = srcOff + col;
                int dp = dstOff + col * 4;
                if (sp < mask.Data.Length && dp < dst.Data.Length)
                    dst.Data[dp] = mask.Data[sp];
            }
        }
    }

    private static bool Intersect(
        IarBitmap dst, IarBitmap src,
        out int dx, out int dy, out int sx, out int sy, out int w, out int h)
    {
        int dl = -dst.OffsetX, dt = -dst.OffsetY;
        int dr = dl + dst.Width, db = dt + dst.Height;
        int sl = -src.OffsetX, st = -src.OffsetY;
        int sr = sl + src.Width, sb = st + src.Height;

        int il = Math.Max(dl, sl), it = Math.Max(dt, st);
        int ir = Math.Min(dr, sr), ib = Math.Min(db, sb);
        if (ir <= il || ib <= it)
        {
            dx = dy = sx = sy = w = h = 0;
            return false;
        }
        dx = il - dl;
        dy = it - dt;
        sx = il - sl;
        sy = it - st;
        w = ir - il;
        h = ib - it;
        return true;
    }

    private static byte[] Decompress(byte[] input, int unpackedLength, CancellationToken ct)
    {
        byte[] output = new byte[unpackedLength];
        int src = 0, dst = 0, bits = 1, iter = 0;

        int GetBit()
        {
            if (bits == 1)
            {
                Bounds(src, 2, input.Length);
                bits = U16(input, src) | 0x10000;
                src += 2;
            }
            int b = bits & 1;
            bits >>= 1;
            return b;
        }

        while (dst < unpackedLength)
        {
            if ((++iter & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();

            if (GetBit() == 1)
            {
                Require(src < input.Length, "Truncated IAR literal stream.");
                output[dst++] = input[src++];
                continue;
            }

            int offset, count;
            if (GetBit() == 1)
            {
                int tmp = GetBit();
                if (GetBit() == 1) offset = 1;
                else if (GetBit() == 1) offset = 0x201;
                else
                {
                    tmp = (tmp << 1) | GetBit();
                    if (GetBit() == 1) offset = 0x401;
                    else
                    {
                        tmp = (tmp << 1) | GetBit();
                        if (GetBit() == 1) offset = 0x801;
                        else
                        {
                            offset = 0x1001;
                            tmp = (tmp << 1) | GetBit();
                        }
                    }
                }
                Require(src < input.Length, "Truncated IAR match offset.");
                offset += (tmp << 8) | input[src++];

                if (GetBit() == 1) count = 3;
                else if (GetBit() == 1) count = 4;
                else if (GetBit() == 1) count = 5;
                else if (GetBit() == 1) count = 6;
                else if (GetBit() == 1) count = 7 + GetBit();
                else if (GetBit() == 1)
                {
                    Require(src < input.Length, "Truncated IAR match count.");
                    count = 17 + input[src++];
                }
                else
                {
                    count = (GetBit() << 2) | (GetBit() << 1) | GetBit();
                    count += 9;
                }
            }
            else
            {
                count = 2;
                if (GetBit() == 1)
                {
                    int hi = (GetBit() << 10) | (GetBit() << 9) | (GetBit() << 8);
                    Require(src < input.Length, "Truncated IAR short match offset.");
                    offset = (hi | input[src++]) + 0x100;
                }
                else
                {
                    Require(src < input.Length, "Truncated IAR short match offset.");
                    offset = 1 + input[src++];
                    if (offset == 0x100)
                        break;
                }
            }

            Require(offset > 0 && offset <= dst && count <= unpackedLength - dst, "Invalid IAR LZ back-reference.");
            for (int i = 0; i < count; i++, dst++)
                output[dst] = output[dst - offset];
        }

        return output;
    }

    private static void ConvertToRgba(IarBitmap bmp, byte[] rgba, CancellationToken ct)
    {
        if (bmp.Bpp == 8)
        {
            if (bmp.Palette is { Length: > 0 } pal)
            {
                int colorCount = Math.Min(0x400, pal.Length);
                int entrySize = Math.Max(3, colorCount / 0x100);
                for (int y = 0; y < bmp.Height; y++)
                {
                    if ((y & 63) == 0 && y > 0) ct.ThrowIfCancellationRequested();
                    int srcRow = y * bmp.Stride;
                    int dstRow = y * bmp.Width * 4;
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        int idx = bmp.Data[srcRow + x];
                        int cp = idx * entrySize;
                        int dp = dstRow + x * 4;
                        if (cp + 2 < pal.Length)
                        {
                            rgba[dp] = pal[cp + 2];
                            rgba[dp + 1] = pal[cp + 1];
                            rgba[dp + 2] = pal[cp];
                            rgba[dp + 3] = 255;
                        }
                    }
                }
            }
            else
            {
                for (int y = 0; y < bmp.Height; y++)
                {
                    if ((y & 63) == 0 && y > 0) ct.ThrowIfCancellationRequested();
                    int srcRow = y * bmp.Stride;
                    int dstRow = y * bmp.Width * 4;
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        byte v = bmp.Data[srcRow + x];
                        int dp = dstRow + x * 4;
                        rgba[dp] = v;
                        rgba[dp + 1] = v;
                        rgba[dp + 2] = v;
                        rgba[dp + 3] = 255;
                    }
                }
            }
            return;
        }

        int channels = bmp.Bpp / 8;
        for (int y = 0; y < bmp.Height; y++)
        {
            if ((y & 63) == 0 && y > 0) ct.ThrowIfCancellationRequested();
            int srcRow = y * bmp.Stride;
            int dstRow = y * bmp.Width * 4;
            for (int x = 0; x < bmp.Width; x++)
                Bgra(bmp.Data.AsSpan(srcRow + x * channels, channels), rgba.AsSpan(dstRow + x * 4, 4), channels);
        }
    }

    private static string? TryGetPrefix(string name, out int index)
    {
        index = -1;
        string file = Path.GetFileName(name);
        if (!file.EndsWith(".iarbin", StringComparison.OrdinalIgnoreCase))
            return null;
        string stem = file[..^".iarbin".Length];
        int hash = stem.LastIndexOf('#');
        if (hash <= 0 || hash + 1 >= stem.Length)
            return null;
        if (!int.TryParse(stem.AsSpan(hash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out index))
            return null;
        return stem[..hash];
    }
}
