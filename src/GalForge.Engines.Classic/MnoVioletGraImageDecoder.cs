namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for M no Violet LZSS-compressed bitmaps:
/// classic "gra\0"/"mas\0" (20-byte header), type 1 full bottom-up DIBs (24-byte header,
/// 8/24/32-bit), and type 2 sparse diff overlays (44-byte header, rendered onto a
/// transparent RGBA canvas).
/// Reference: GARbro ArcFormats/MnoViolet/ImageGRA.cs (MIT).
/// </summary>
public sealed class MnoVioletGraImageDecoder()
    : ClassicImage("image.mnoviolet.gra", "M no Violet GRA", "M no Violet", ".gra")
{
    private const uint MagicGra = 0x00617267u; // "gra\0"
    private const uint MagicMas = 0x0073616Du; // "mas\0"
    private const int MaxDimension = 0x8000;

    private enum GraKind
    {
        GraMagic,
        Type1,
        Type2Diff
    }

    private readonly record struct GraHeader(
        GraKind Kind,
        string Variant,
        int Width,
        int Height,
        int Bpp,
        int Stride,
        int DataOffset,
        int PackedSize,
        int UnpackedSize,
        int PackedIndex,
        int UnpackedIndex,
        int PackedDiff,
        int UnpackedDiff,
        int DiffCount);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        TryParseHeader(s, limits, out _);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out GraHeader h), "Invalid M no Violet image header.");
        int rgbaBytes = Pixels(h.Width, h.Height, c.Limits);

        byte[] rgba = h.Kind == GraKind.Type2Diff
            ? DecodeType2Diff(s, h, rgbaBytes, c)
            : DecodeFull(s, h, rgbaBytes, c);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mnoviolet.variant"] = h.Variant,
            ["mnoviolet.bpp"] = h.Bpp.ToString()
        };
        var image = new DecodedImage(h.Width, h.Height, rgba, metadata: metadata) { Name = name };
        return ValueTask.FromResult(new DecodedImageSet([image]));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits limits, out GraHeader header)
    {
        header = default;
        if (limits.MaxProbeBytes < 24 || s.Length < 20)
            return false;

        int headLen = (int)Math.Min(44, Math.Min(s.Length, limits.MaxProbeBytes));
        Span<byte> head = stackalloc byte[44];
        s.ReadExactlyAt(0, head[..headLen]);
        uint sign = U32(head, 0);

        if (sign is MagicGra or MagicMas)
        {
            int width = I32(head, 4);
            int height = I32(head, 8);
            int bpp = sign == MagicGra ? 24 : 8;
            int packed = I32(head, 12);
            int unpacked = I32(head, 16);
            if (!ValidDimensions(width, height, limits))
                return false;

            long stride = ((long)width * (bpp / 8) + 3) & ~3;
            long expectedUnpacked = stride * height;
            if (packed <= 0 || unpacked != expectedUnpacked || 20L + packed > s.Length)
                return false;

            header = new GraHeader(
                GraKind.GraMagic,
                sign == MagicGra ? "gra" : "mas",
                width,
                height,
                bpp,
                (int)stride,
                20,
                packed,
                unpacked,
                0,
                0,
                0,
                0,
                0);
            return true;
        }

        if (sign == 1)
        {
            if (headLen < 24 || s.Length < 24)
                return false;

            int width = I32(head, 4);
            int height = I32(head, 8);
            int bpp = I32(head, 12);
            int packed = I32(head, 16);
            int unpacked = I32(head, 20);
            if (!ValidDimensions(width, height, limits) || bpp is not (8 or 24 or 32))
                return false;

            long stride = ((long)width * (bpp / 8) + 3) & ~3;
            long expectedUnpacked = stride * height;
            // Exact length match avoids false positives on the weak integer tag 1.
            if (packed <= 0 || unpacked != expectedUnpacked || 24L + packed != s.Length)
                return false;

            header = new GraHeader(
                GraKind.Type1,
                "type1",
                width,
                height,
                bpp,
                (int)stride,
                24,
                packed,
                unpacked,
                0,
                0,
                0,
                0,
                0);
            return true;
        }

        if (sign == 2)
        {
            if (headLen < 44 || s.Length < 44)
                return false;

            int width = I32(head, 4);
            int height = I32(head, 8);
            int bpp = I32(head, 12);
            int totalPacked = I32(head, 16);
            int totalUnpacked = I32(head, 20);
            int packedDiff = I32(head, 24);
            int unpackedDiff = I32(head, 28);
            int packedIndex = I32(head, 32);
            int unpackedIndex = I32(head, 36);
            int diffCount = I32(head, 40);
            if (!ValidDimensions(width, height, limits) || bpp is not (8 or 24 or 32))
                return false;
            if (totalPacked < 0 || totalUnpacked < 0 || packedDiff < 0 || unpackedDiff < 0 ||
                packedIndex < 0 || unpackedIndex < 0 || diffCount < 0)
                return false;
            if ((long)packedDiff + packedIndex != totalPacked ||
                (long)unpackedDiff + unpackedIndex != totalUnpacked ||
                (long)diffCount * 8 != unpackedIndex ||
                44L + totalPacked != s.Length)
                return false;
            if (diffCount == 0)
            {
                if (totalPacked != 0 || totalUnpacked != 0)
                    return false;
            }
            else if (packedIndex <= 0 || packedDiff <= 0 || unpackedDiff <= 0)
            {
                return false;
            }

            long stride = ((long)width * (bpp / 8) + 3) & ~3;
            header = new GraHeader(
                GraKind.Type2Diff,
                "type2_diff",
                width,
                height,
                bpp,
                (int)stride,
                44,
                totalPacked,
                totalUnpacked,
                packedIndex,
                unpackedIndex,
                packedDiff,
                unpackedDiff,
                diffCount);
            return true;
        }

        return false;
    }

    private static bool ValidDimensions(int width, int height, ResourceLimits limits) =>
        width > 0 && height > 0 &&
        width <= MaxDimension && height <= MaxDimension &&
        width <= limits.MaxImageDimension && height <= limits.MaxImageDimension;

    private static byte[] DecodeFull(IBinarySource s, GraHeader h, int rgbaBytes, OperationContext c)
    {
        int unpackedBytes = Size(h.UnpackedSize, c.Limits.MaxDecodedImageBytes);
        byte[] packed = Bytes(s, h.DataOffset, h.PackedSize, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] raw = Wave2.Lzss(packed, unpackedBytes, fill: 0, initPos: 0xFEE, cancellationToken: c.CancellationToken);

        var rgba = new byte[rgbaBytes];
        int channels = h.Bpp / 8;
        int dst = 0;
        for (int y = 0; y < h.Height; y++)
        {
            if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = (h.Height - 1 - y) * h.Stride;
            for (int x = 0; x < h.Width; x++)
            {
                int p = srcRow + x * channels;
                if (channels == 1)
                {
                    byte gray = raw[p];
                    rgba[dst++] = gray;
                    rgba[dst++] = gray;
                    rgba[dst++] = gray;
                    rgba[dst++] = 255;
                }
                else
                {
                    rgba[dst++] = raw[p + 2];
                    rgba[dst++] = raw[p + 1];
                    rgba[dst++] = raw[p];
                    rgba[dst++] = channels == 4 ? raw[p + 3] : (byte)255;
                }
            }
        }

        return rgba;
    }

    private static byte[] DecodeType2Diff(IBinarySource s, GraHeader h, int rgbaBytes, OperationContext c)
    {
        var rgba = new byte[rgbaBytes];
        if (h.DiffCount == 0)
            return rgba;

        int imgBytes = Size(checked((long)h.Stride * h.Height), c.Limits.MaxDecodedImageBytes);
        Size(h.UnpackedIndex, c.Limits.MaxMemoryCacheBytes);
        Size(h.UnpackedDiff, c.Limits.MaxDecodedImageBytes);

        // Stream order is compressed index first, compressed diff payload second.
        byte[] packedIndex = Bytes(s, 44, h.PackedIndex, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] packedDiff = Bytes(s, 44L + h.PackedIndex, h.PackedDiff, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] indexBytes = Wave2.Lzss(packedIndex, h.UnpackedIndex, fill: 0, initPos: 0xFEE, cancellationToken: c.CancellationToken);
        byte[] diffBytes = Wave2.Lzss(packedDiff, h.UnpackedDiff, fill: 0, initPos: 0xFEE, cancellationToken: c.CancellationToken);

        var raw = new byte[imgBytes];
        var touched = new byte[checked(h.Width * h.Height)];
        int channels = h.Bpp / 8;
        int rowDataBytes = h.Width * channels;
        int diffPos = 0;

        for (int i = 0; i < h.DiffCount; i++)
        {
            if ((i & 0xFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int off = I32(indexBytes, i * 8);
            int len = I32(indexBytes, i * 8 + 4);
            Require(off >= 0 && len >= 0 &&
                    checked((long)off + len) <= imgBytes &&
                    checked((long)diffPos + len) <= diffBytes.Length,
                "M no Violet diff span is out of range.");

            diffBytes.AsSpan(diffPos, len).CopyTo(raw.AsSpan(off, len));
            if (len > 0)
            {
                int row0 = off / h.Stride;
                int row1 = (off + len - 1) / h.Stride;
                int col0 = off % h.Stride;
                if (row0 == row1 && col0 % channels == 0 && len % channels == 0 && col0 + len <= rowDataBytes)
                {
                    touched.AsSpan(row0 * h.Width + col0 / channels, len / channels).Fill(1);
                }
                else
                {
                    for (int k = 0; k < len; k++)
                    {
                        int bytePos = off + k;
                        int row = bytePos / h.Stride;
                        int colByte = bytePos % h.Stride;
                        if (colByte < rowDataBytes)
                            touched[row * h.Width + colByte / channels] = 1;
                    }
                }
            }

            diffPos += len;
        }

        Require(diffPos == diffBytes.Length, "M no Violet diff data size mismatch.");

        int dst = 0;
        for (int y = 0; y < h.Height; y++)
        {
            if ((y & 0x3F) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = h.Height - 1 - y;
            int srcRowOffset = srcRow * h.Stride;
            int touchedRowOffset = srcRow * h.Width;
            for (int x = 0; x < h.Width; x++)
            {
                if (touched[touchedRowOffset + x] == 0)
                {
                    dst += 4;
                    continue;
                }

                int p = srcRowOffset + x * channels;
                if (channels == 1)
                {
                    byte gray = raw[p];
                    rgba[dst++] = gray;
                    rgba[dst++] = gray;
                    rgba[dst++] = gray;
                    rgba[dst++] = 255;
                }
                else
                {
                    rgba[dst++] = raw[p + 2];
                    rgba[dst++] = raw[p + 1];
                    rgba[dst++] = raw[p];
                    rgba[dst++] = channels == 4 ? raw[p + 3] : (byte)255;
                }
            }
        }

        return rgba;
    }
}
