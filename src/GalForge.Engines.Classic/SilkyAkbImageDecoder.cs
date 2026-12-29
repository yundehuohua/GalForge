// Format reference: GARbro-Mod ArcFormats/Silky/ImageAKB.cs (MIT, morkt).
using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Silky's / AI6WIN <c>AKB </c> and incremental <c>AKB+</c> images
/// (24/32-bit LZSS + 2D byte-delta with optional companion base compositing).
/// </summary>
public sealed class SilkyAkbImageDecoder()
    : ClassicImage("image.silky.akb", "Silky AKB", "Silky's / AI6WIN", ".akb")
{
    private const int BaseHeaderSize = 0x20;
    private const int IncrementalHeaderSize = 0x40;
    private const int MaxBaseDepth = 8;

    private static ReadOnlySpan<byte> MagicFull => "AKB "u8;
    private static ReadOnlySpan<byte> MagicIncremental => "AKB+"u8;

    private readonly record struct AkbHeader(
        bool IsIncremental,
        int Width,
        int Height,
        uint Flags,
        int Bpp,
        bool HasAlpha,
        byte[] Background,
        int OffsetX,
        int OffsetY,
        int InnerWidth,
        int InnerHeight,
        string? BaseFileName,
        int DataOffset);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < BaseHeaderSize || s.Length < BaseHeaderSize)
            return false;

        bool isInc = Magic(s, MagicIncremental);
        if (!isInc && !Magic(s, MagicFull))
            return false;

        if (isInc && s.Length < IncrementalHeaderSize)
            return false;

        int width = s.ReadUInt16LE(4);
        int height = s.ReadUInt16LE(6);
        if (width <= 0 || height <= 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            return false;

        int ox = s.ReadInt32LE(16);
        int oy = s.ReadInt32LE(20);
        int right = s.ReadInt32LE(24);
        int bottom = s.ReadInt32LE(28);
        long innerW = (long)right - ox;
        long innerH = (long)bottom - oy;
        return ox >= 0 && oy >= 0 && innerW >= 0 && innerH >= 0
               && ox + innerW <= width && oy + innerH <= height;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        AkbHeader header = ParseHeader(s, c.Limits);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string selfName = Path.GetFileName(name);
        if (!string.IsNullOrEmpty(selfName))
            visited.Add(selfName);

        byte[] raw = await UnpackRawAsync(name, s, header, c, visited, depth: 0).ConfigureAwait(false);
        int pixelSize = header.Bpp / 8;
        int stride = checked(header.Width * pixelSize);
        int rgbaSize = Pixels(header.Width, header.Height, c.Limits);
        byte[] rgba = new byte[rgbaSize];

        for (int y = 0; y < header.Height; y++)
        {
            if ((y & 63) == 0 && y > 0)
                c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = checked(y * stride);
            int dstRow = checked(y * header.Width * 4);
            for (int x = 0; x < header.Width; x++)
            {
                Bgra(raw.AsSpan(srcRow + x * pixelSize, pixelSize),
                    rgba.AsSpan(dstRow + x * 4, 4),
                    header.HasAlpha ? 4 : 3);
            }
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["akb.bpp"] = header.Bpp.ToString(CultureInfo.InvariantCulture),
            ["akb.incremental"] = header.IsIncremental ? "true" : "false"
        };
        if (header.IsIncremental && !string.IsNullOrEmpty(header.BaseFileName))
            metadata["akb.base"] = header.BaseFileName;

        return new DecodedImageSet([new DecodedImage(header.Width, header.Height, rgba, metadata: metadata)]);
    }

    private static AkbHeader ParseHeader(IBinarySource s, ResourceLimits limits)
    {
        Require(s.Length >= BaseHeaderSize, "Truncated AKB header.");
        bool isInc = Magic(s, MagicIncremental);
        Require(isInc || Magic(s, MagicFull), "Invalid AKB signature.");
        int dataOffset = isInc ? IncrementalHeaderSize : BaseHeaderSize;
        Require(s.Length >= dataOffset, "Truncated AKB+ header.");

        int width = Size(s.ReadUInt16LE(4), limits.MaxImageDimension);
        int height = Size(s.ReadUInt16LE(6), limits.MaxImageDimension);
        Require(width > 0 && height > 0, "Invalid AKB dimensions.");

        uint flags = s.ReadUInt32LE(8);
        int bpp = (flags & 0x40000000u) == 0 ? 32 : 24;
        bool hasAlpha = bpp == 32 && (flags & 0x80000000u) != 0;

        byte[] bg = new byte[4];
        s.ReadExactlyAt(0x0C, bg);

        int ox = s.ReadInt32LE(16);
        int oy = s.ReadInt32LE(20);
        int right = s.ReadInt32LE(24);
        int bottom = s.ReadInt32LE(28);
        long innerW = (long)right - ox;
        long innerH = (long)bottom - oy;
        Require(ox >= 0 && oy >= 0 && innerW >= 0 && innerH >= 0
                && ox + innerW <= width && oy + innerH <= height,
            "Invalid AKB inner rectangle.");

        string? baseName = null;
        if (isInc)
        {
            Span<byte> nameBytes = stackalloc byte[0x20];
            s.ReadExactlyAt(BaseHeaderSize, nameBytes);
            string decoded = NameLenient(nameBytes).Trim();
            if (IsSafeFileName(decoded))
                baseName = decoded;
        }

        return new AkbHeader(isInc, width, height, flags, bpp, hasAlpha, bg,
            ox, oy, (int)innerW, (int)innerH, baseName, dataOffset);
    }

    private static async ValueTask<byte[]> UnpackRawAsync(
        string currentName,
        IBinarySource s,
        AkbHeader header,
        OperationContext c,
        HashSet<string> visited,
        int depth)
    {
        int pixelSize = header.Bpp / 8;
        int stride = checked(header.Width * pixelSize);
        int fullBytes = Size(checked((long)stride * header.Height), c.Limits.MaxDecodedImageBytes);

        byte[]? background = null;
        if (header.IsIncremental && !string.IsNullOrEmpty(header.BaseFileName)
            && c.CompanionResolver is not null && depth < MaxBaseDepth)
        {
            background = await TryLoadBaseAsync(currentName, header, c, visited, depth).ConfigureAwait(false);
        }

        if (header.InnerWidth == 0 || header.InnerHeight == 0)
            return background ?? CreateBackground(header.Width, header.Height, pixelSize, stride, fullBytes, header.Background);

        int innerStride = checked(header.InnerWidth * pixelSize);
        int innerBytes = Size(checked((long)innerStride * header.InnerHeight), c.Limits.MaxMemoryCacheBytes);
        long packedLen = checked(s.Length - header.DataOffset);
        Size(checked(packedLen + innerBytes), c.Limits.MaxMemoryCacheBytes);

        byte[] packed = Bytes(s, header.DataOffset, packedLen, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] decompressed = Wave2.Lzss(packed, innerBytes, fill: 0, initPos: 0xFEE, cancellationToken: c.CancellationToken);

        // AKB stores LZSS output bottom-up, then applies top-down byte delta after reversing rows.
        byte[] innerPixels = DecodeBottomUpDelta(decompressed, header.InnerHeight, innerStride, pixelSize, c.CancellationToken);

        if (background is null && header.InnerWidth == header.Width && header.InnerHeight == header.Height)
            return innerPixels;

        byte[] image = background ?? CreateBackground(header.Width, header.Height, pixelSize, stride, fullBytes, header.Background);
        int src = 0;
        int dst = checked(header.OffsetY * stride + header.OffsetX * pixelSize);
        if (background is null)
        {
            for (int y = 0; y < header.InnerHeight; y++)
            {
                innerPixels.AsSpan(src, innerStride).CopyTo(image.AsSpan(dst, innerStride));
                src += innerStride;
                dst += stride;
            }
        }
        else
        {
            for (int y = 0; y < header.InnerHeight; y++)
            {
                if ((y & 63) == 0 && y > 0)
                    c.CancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < innerStride; x += pixelSize)
                {
                    if (innerPixels[src + x] != 0x00 || innerPixels[src + x + 1] != 0xFF || innerPixels[src + x + 2] != 0x00)
                    {
                        for (int k = 0; k < pixelSize; k++)
                            image[dst + x + k] = innerPixels[src + x + k];
                    }
                }
                src += innerStride;
                dst += stride;
            }
        }

        return image;
    }

    private static async ValueTask<byte[]?> TryLoadBaseAsync(
        string currentName,
        AkbHeader overlay,
        OperationContext c,
        HashSet<string> visited,
        int depth)
    {
        var candidates = new List<string>();
        string baseFile = overlay.BaseFileName!;
        string stem = Path.GetFileNameWithoutExtension(baseFile);
        candidates.Add(baseFile);
        if (!string.Equals(Path.GetExtension(baseFile), ".akb", StringComparison.OrdinalIgnoreCase))
            candidates.Add(stem + ".akb");

        string selfName = Path.GetFileName(currentName);
        var siblings = await c.CompanionResolver!.ListSiblingsAsync(string.Empty, c.CancellationToken).ConfigureAwait(false);
        foreach (string sib in siblings)
        {
            if (string.Equals(sib, selfName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(Path.GetFileNameWithoutExtension(sib), stem, StringComparison.OrdinalIgnoreCase)
                && !candidates.Contains(sib, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(sib);
            }
        }

        foreach (string candidate in candidates)
        {
            if (!IsSafeFileName(candidate) || !visited.Add(candidate))
                continue;
            try
            {
                var opened = await c.CompanionResolver.TryOpenCompanionAsync(candidate, c).ConfigureAwait(false);
                if (!opened.IsSuccess)
                    continue;
                using IBinarySource baseSource = opened.Value;
                if (baseSource.Length < BaseHeaderSize || (!Magic(baseSource, MagicFull) && !Magic(baseSource, MagicIncremental)))
                    continue;

                AkbHeader baseHeader = ParseHeader(baseSource, c.Limits);
                if (baseHeader.Width != overlay.Width || baseHeader.Height != overlay.Height || baseHeader.Bpp != overlay.Bpp)
                    continue;

                return await UnpackRawAsync(candidate, baseSource, baseHeader, c, visited, depth + 1).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
            {
                // Fall back gracefully when companion is unreadable or mismatched.
            }
            finally
            {
                visited.Remove(candidate);
            }
        }

        return null;
    }

    private static byte[] CreateBackground(int width, int height, int pixelSize, int stride, int totalBytes, byte[] bg)
    {
        var image = new byte[totalBytes];
        if (I32(bg, 0) != 0)
        {
            for (int x = 0; x < width; x++)
                bg.AsSpan(0, pixelSize).CopyTo(image.AsSpan(x * pixelSize, pixelSize));
            for (int y = 1; y < height; y++)
                image.AsSpan(0, stride).CopyTo(image.AsSpan(y * stride, stride));
        }
        return image;
    }

    internal static byte[] DecodeTopDownRaw(byte[] packed, int innerW, int innerH, int pixelSize, CancellationToken ct)
    {
        int stride = checked(innerW * pixelSize);
        int total = checked(stride * innerH);
        byte[] pixels = Wave2.Lzss(packed, total, fill: 0, initPos: 0xFEE, cancellationToken: ct);
        for (int i = pixelSize; i < stride; i++)
            pixels[i] = unchecked((byte)(pixels[i] + pixels[i - pixelSize]));
        for (int i = stride; i < pixels.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            pixels[i] = unchecked((byte)(pixels[i] + pixels[i - stride]));
        }
        byte[] flipped = new byte[total];
        for (int r = 0; r < innerH; r++)
            pixels.AsSpan((innerH - 1 - r) * stride, stride).CopyTo(flipped.AsSpan(r * stride, stride));
        return flipped;
    }

    private static byte[] DecodeBottomUpDelta(byte[] decompressed, int innerH, int innerStride, int pixelSize, CancellationToken ct)
    {
        byte[] innerPixels = new byte[decompressed.Length];
        for (int r = 0; r < innerH; r++)
        {
            if ((r & 127) == 0 && r > 0) ct.ThrowIfCancellationRequested();
            decompressed.AsSpan(r * innerStride, innerStride).CopyTo(innerPixels.AsSpan((innerH - 1 - r) * innerStride, innerStride));
        }
        for (int i = pixelSize; i < innerStride; i++)
            innerPixels[i] = unchecked((byte)(innerPixels[i] + innerPixels[i - pixelSize]));
        for (int i = innerStride; i < innerPixels.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            innerPixels[i] = unchecked((byte)(innerPixels[i] + innerPixels[i - innerStride]));
        }
        return innerPixels;
    }

    private static bool IsSafeFileName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && name is not "." and not ".."
        && !Path.IsPathRooted(name)
        && name.IndexOfAny(['/', '\\', ':']) < 0
        && !name.Any(char.IsControl);
}
