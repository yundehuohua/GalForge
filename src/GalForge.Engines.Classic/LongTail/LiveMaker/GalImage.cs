// Format references (MIT): GARbro-Mod ArcFormats/LiveMaker/ImageGAL.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class LiveMakerGalImage()
    : ClassicImage("image.livemaker.gal", "LiveMaker GAL Image", "LiveMaker", ".gal")
{
    private const uint GaleMagic = 0x656C6147u; // "Gale"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [GaleMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x30 || l.MaxProbeBytes < 0x10 || s.ReadUInt32LE(0) != GaleMagic) return false;
        return TryParseHeader(s, l, out _, out _, out _, out _, out _, out _, out _, out _, out _);
    }

    private static bool TryParseHeader(
        IBinarySource s,
        ResourceLimits l,
        out int width,
        out int height,
        out int bpp,
        out int version,
        out bool shuffled,
        out int compression,
        out int blockW,
        out int blockH,
        out int dataOff)
    {
        width = height = bpp = version = compression = blockW = blockH = dataOff = 0;
        shuffled = false;
        byte[] hdr = s.ReadBytesAt(0, 11);
        version = hdr[4] * 100 + hdr[5] * 10 + hdr[6] - 5328;
        if (version is < 100 or > 107) return false;

        if (version > 102)
        {
            int headerSize = I32(hdr, 7);
            if (headerSize is < 0x28 or > 0x100 || 11L + headerSize > s.Length) return false;
            byte[] ext = s.ReadBytesAt(11, headerSize);
            if (I32(ext, 0) != version) return false;
            width = I32(ext, 4);
            height = I32(ext, 8);
            bpp = I32(ext, 0x0C);
            shuffled = ext[0x15] != 0;
            compression = ext[0x16];
            blockW = I32(ext, 0x1C);
            blockH = I32(ext, 0x20);
            dataOff = 11 + headerSize;
        }
        else
        {
            if (s.Length < 0x28) return false;
            long pos = 0x10;
            uint nameLen = s.ReadUInt32LE(pos);
            pos = checked(pos + 4 + nameLen + 17);
            if (pos + 12 > s.Length) return false;
            width = s.ReadInt32LE(pos);
            height = s.ReadInt32LE(pos + 4);
            bpp = s.ReadInt32LE(pos + 8);
            dataOff = 0x10;
        }

        if (compression is < 0 or > 2) return false;
        if (bpp is not (4 or 8 or 16 or 24 or 32)) return false;
        if (width <= 0 || height <= 0 || width > l.MaxImageDimension || height > l.MaxImageDimension)
            return false;
        return (long)width * height * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out _, out _, out _, out int version, out bool shuffled,
            out int compression, out int blockW, out int blockH, out int dataOff), "Invalid LiveMaker GAL header.");

        var candidateKeys = new List<uint>();
        if (shuffled)
        {
            string? explicitKey = Key(c, "gal_key");
            if (!string.IsNullOrWhiteSpace(explicitKey))
            {
                if (explicitKey.Length == 4) candidateKeys.Add(KeyFromString(explicitKey));
                else if (Wave7Batch4Helper.TryParseOptionalUInt(explicitKey, out uint parsed)) candidateKeys.Add(parsed);
            }
            if (Wave6Schemes.TryGetScheme("GAL", out var scheme) &&
                scheme.TryGetProperty("KnownKeys", out var known) &&
                known.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in known.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        uint k = KeyFromString(prop.Value.GetString() ?? "");
                        if (k != 0 && !candidateKeys.Contains(k)) candidateKeys.Add(k);
                    }
                }
            }
            if (!candidateKeys.Contains(0u)) candidateKeys.Add(0u);
        }
        else
        {
            candidateKeys.Add(0u);
        }

        Exception? lastError = null;
        foreach (uint key in candidateKeys)
        {
            try
            {
                var decoded = DecodeFrame(s, version, shuffled, compression, blockW, blockH, dataOff, key, c);
                return ValueTask.FromResult(decoded);
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new InvalidDataException("Failed to decode LiveMaker GAL image.");
    }

    private static uint KeyFromString(string key) =>
        key.Length < 4 ? 0u : (uint)(key[0] | (key[1] << 8) | (key[2] << 16) | (key[3] << 24));

    private static DecodedImageSet DecodeFrame(
        IBinarySource s, int version, bool shuffled, int compression, int blockW, int blockH, int dataOff, uint key, OperationContext c)
    {
        long pos = dataOff;
        Bounds(pos, 4, s.Length);
        uint nameLen = s.ReadUInt32LE(pos);
        pos = checked(pos + 4 + nameLen + 4 + 9);
        Bounds(pos, 16, s.Length);
        int layerCount = s.ReadInt32LE(pos);
        int w = s.ReadInt32LE(pos + 4);
        int h = s.ReadInt32LE(pos + 8);
        int bpp = s.ReadInt32LE(pos + 12);
        pos += 16;
        Require(layerCount >= 1 && bpp is 4 or 8 or 16 or 24 or 32, "Invalid GAL frame parameters.");
        Pixels(w, h, c.Limits);

        byte[] paletteBgrx = [];
        if (bpp <= 8)
        {
            int colors = 1 << bpp;
            paletteBgrx = Bytes(s, pos, colors * 4L, 1024);
            pos += colors * 4L;
        }

        int stride = (w * bpp + 7) / 8;
        if (bpp >= 8) stride = (stride + 3) & ~3;
        int alphaStride = (w + 3) & ~3;

        // Decode layer 0 (flattened single frame).
        Bounds(pos, 18, s.Length);
        pos += 18; // left(4) + top(4) + visibility(1) + transColor(4) + alpha(4) + alphaOn(1)
        uint layerNameLen = s.ReadUInt32LE(pos);
        pos = checked(pos + 4 + layerNameLen);
        if (version >= 107) pos++;
        Bounds(pos, 4, s.Length);
        int layerSize = s.ReadInt32LE(pos);
        pos += 4;
        Bounds(pos, layerSize, s.Length);
        byte[] layerBytes = Bytes(s, pos, layerSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        pos += layerSize;

        byte[]? alphaBytes = null;
        if (pos + 4 <= s.Length)
        {
            int alphaSize = s.ReadInt32LE(pos);
            pos += 4;
            if (alphaSize > 0)
            {
                Bounds(pos, alphaSize, s.Length);
                alphaBytes = Bytes(s, pos, alphaSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            }
        }

        byte[] pixels;
        int actualBpp = bpp;
        int actualStride = stride;
        if (version < 103)
        {
            pixels = layerBytes;
        }
        else if (compression == 2)
        {
            var (jw, jh, jpegRgba) = SkiaImageRgba.Decode(layerBytes, c.Limits, c.CancellationToken);
            Require(jw == w && jh == h, "GAL JPEG layer dimensions mismatch.");
            if (alphaBytes is not null)
            {
                byte[] alpha = ReadBlocks(
                    Wave7Batch4Helper.UnpackZlibBounded(alphaBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken),
                    w, h, 8, alphaStride, blockW, blockH, shuffled, key, c.CancellationToken);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        jpegRgba[(y * w + x) * 4 + 3] = alpha[y * alphaStride + x];
            }
            return new DecodedImageSet([new DecodedImage(w, h, jpegRgba)]);
        }
        else
        {
            byte[] unpacked = compression == 0
                ? Wave7Batch4Helper.UnpackZlibBounded(layerBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
                : layerBytes;
            pixels = ReadBlocks(unpacked, w, h, bpp, stride, blockW, blockH, shuffled, key, c.CancellationToken);
        }

        byte[]? alphaPlane = null;
        if (alphaBytes is not null)
        {
            byte[] unpackedAlpha = version >= 103 && compression is 0 or 2
                ? Wave7Batch4Helper.UnpackZlibBounded(alphaBytes, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
                : alphaBytes;
            alphaPlane = version < 103
                ? unpackedAlpha
                : ReadBlocks(unpackedAlpha, w, h, 8, alphaStride, blockW, blockH, shuffled, key, c.CancellationToken);
        }

        byte[] rgba = ToRgba(pixels, alphaPlane, paletteBgrx, w, h, actualBpp, actualStride, alphaStride);
        return new DecodedImageSet([new DecodedImage(w, h, rgba)]);
    }

    private static byte[] ReadBlocks(
        byte[] src, int w, int h, int bpp, int stride, int blockW, int blockH, bool shuffled, uint key, CancellationToken ct)
    {
        int totalBytes = checked(h * stride);
        byte[] pixels = new byte[totalBytes];
        if (blockW <= 0 || blockH <= 0)
        {
            if (shuffled)
            {
                int pos = 0;
                foreach (int dstRow in RandomSequence(h, key, ct))
                {
                    Bounds(pos, stride, src.Length);
                    Buffer.BlockCopy(src, pos, pixels, dstRow * stride, stride);
                    pos += stride;
                }
            }
            else
            {
                Bounds(0, totalBytes, src.Length);
                Buffer.BlockCopy(src, 0, pixels, 0, totalBytes);
            }
            return pixels;
        }

        int blocksW = (w + blockW - 1) / blockW;
        int blocksH = (h + blockH - 1) / blockH;
        int blockCount = checked(blocksW * blocksH);
        int tableBytes = checked(blockCount * 8);
        Bounds(0, tableBytes, src.Length);
        int[] refs = new int[blockCount * 2];
        Buffer.BlockCopy(src, 0, refs, 0, tableBytes);
        if (shuffled)
        {
            int[] copy = (int[])refs.Clone();
            int s = 0;
            foreach (int idx in RandomSequence(blockCount, key, ct))
            {
                refs[idx * 2] = copy[s++];
                refs[idx * 2 + 1] = copy[s++];
            }
        }

        int srcPos = tableBytes;
        int i = 0;
        for (int y = 0; y < h; y += blockH)
        {
            ct.ThrowIfCancellationRequested();
            int bh = Math.Min(blockH, h - y);
            for (int x = 0; x < w; x += blockW)
            {
                int dst = y * stride + (x * bpp + 7) / 8;
                int bw = Math.Min(blockW, w - x);
                int chunkSize = (bw * bpp + 7) / 8;
                int refType = refs[i];
                if (refType == -1)
                {
                    for (int j = 0; j < bh; j++)
                    {
                        Bounds(srcPos, chunkSize, src.Length);
                        Buffer.BlockCopy(src, srcPos, pixels, dst, chunkSize);
                        srcPos += chunkSize;
                        dst += stride;
                    }
                }
                else if (refType == -2)
                {
                    int refIdx = refs[i + 1];
                    Require(refIdx >= 0 && refIdx < blockCount, "Invalid GAL block back-reference.");
                    int sx = blockW * (refIdx % blocksW);
                    int sy = blockH * (refIdx / blocksW);
                    int sOff = sy * stride + (sx * bpp + 7) / 8;
                    for (int j = 0; j < bh; j++)
                    {
                        Bounds(sOff, chunkSize, pixels.Length);
                        Bounds(dst, chunkSize, pixels.Length);
                        Buffer.BlockCopy(pixels, sOff, pixels, dst, chunkSize);
                        sOff += stride;
                        dst += stride;
                    }
                }
                else
                {
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Cross-frame GAL block references are unsupported.");
                }
                i += 2;
            }
        }
        return pixels;
    }

    private static IEnumerable<int> RandomSequence(int count, uint seed, CancellationToken ct)
    {
        var tp = new LiveMakerTpRandom(seed);
        var order = new List<int>(count);
        for (int i = 0; i < count; i++) order.Add(i);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int n = (int)(tp.GetRand32() % (uint)order.Count);
            yield return order[n];
            order.RemoveAt(n);
        }
    }

    private static byte[] ToRgba(
        byte[] pixels, byte[]? alpha, byte[] paletteBgrx, int w, int h, int bpp, int stride, int alphaStride)
    {
        byte[] rgba = new byte[checked(w * h * 4)];
        int dst = 0;
        for (int y = 0; y < h; y++)
        {
            int sr = y * stride;
            int ar = y * alphaStride;
            for (int x = 0; x < w; x++)
            {
                byte a = alpha is not null && ar + x < alpha.Length ? alpha[ar + x] : (byte)255;
                switch (bpp)
                {
                    case 4:
                    {
                        byte p = pixels[sr + (x >> 1)];
                        int idx = (x & 1) == 0 ? p & 0x0F : p >> 4;
                        int po = idx * 4;
                        rgba[dst++] = paletteBgrx[po + 2];
                        rgba[dst++] = paletteBgrx[po + 1];
                        rgba[dst++] = paletteBgrx[po];
                        rgba[dst++] = a;
                        break;
                    }
                    case 8:
                    {
                        int po = pixels[sr + x] * 4;
                        rgba[dst++] = paletteBgrx[po + 2];
                        rgba[dst++] = paletteBgrx[po + 1];
                        rgba[dst++] = paletteBgrx[po];
                        rgba[dst++] = a;
                        break;
                    }
                    case 16:
                    {
                        int v = U16(pixels, sr + x * 2);
                        rgba[dst++] = (byte)(((v >> 11) & 0x1F) * 255 / 31);
                        rgba[dst++] = (byte)(((v >> 5) & 0x3F) * 255 / 63);
                        rgba[dst++] = (byte)((v & 0x1F) * 255 / 31);
                        rgba[dst++] = a;
                        break;
                    }
                    case 24:
                    {
                        int sp = sr + x * 3;
                        rgba[dst++] = pixels[sp + 2];
                        rgba[dst++] = pixels[sp + 1];
                        rgba[dst++] = pixels[sp];
                        rgba[dst++] = a;
                        break;
                    }
                    default:
                    {
                        int sp = sr + x * 4;
                        rgba[dst++] = pixels[sp + 2];
                        rgba[dst++] = pixels[sp + 1];
                        rgba[dst++] = pixels[sp];
                        rgba[dst++] = a;
                        break;
                    }
                }
            }
        }
        return rgba;
    }
}
