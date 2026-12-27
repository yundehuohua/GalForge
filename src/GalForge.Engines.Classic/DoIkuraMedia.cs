using SkiaSharp;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes ordinary image payloads (PNG/JPEG/BMP/GIF/WebP) through Skia into straight-alpha RGBA.
/// </summary>
internal static class SkiaImageRgba
{
    internal static (int Width, int Height, byte[] Rgba) Decode(
        byte[] payload, ResourceLimits limits, CancellationToken ct)
    {
        using var stream = new MemoryStream(payload, writable: false);
        using var codec = SKCodec.Create(stream);
        Require(codec is not null, "Unrecognized image stream.");
        var info = codec!.Info;
        int width = info.Width, height = info.Height;
        Require(width > 0 && height > 0, "Invalid image dimensions.");
        int length = Pixels(width, height, limits);
        var pixels = new byte[length];
        ct.ThrowIfCancellationRequested();
        SKAlphaType alpha = info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul;
        var result = codec.GetPixels(new SKImageInfo(width, height, SKColorType.Rgba8888, alpha), pixels);
        if (result == SKCodecResult.InvalidConversion && alpha == SKAlphaType.Unpremul)
        {
            result = codec.GetPixels(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), pixels);
            if (result == SKCodecResult.Success) Unpremultiply(pixels, ct);
        }
        ct.ThrowIfCancellationRequested();
        Require(result == SKCodecResult.Success, $"Failed to decode image ({result}).");
        return (width, height, pixels);
    }

    private static void Unpremultiply(byte[] rgba, CancellationToken ct)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            byte a = rgba[i + 3];
            if (a == 0)
            {
                rgba[i] = 0;
                rgba[i + 1] = 0;
                rgba[i + 2] = 0;
            }
            else if (a < 255)
            {
                rgba[i] = (byte)Math.Min(255, (rgba[i] * 255 + a / 2) / a);
                rgba[i + 1] = (byte)Math.Min(255, (rgba[i + 1] * 255 + a / 2) / a);
                rgba[i + 2] = (byte)Math.Min(255, (rgba[i + 2] * 255 + a / 2) / a);
            }
        }
    }
}

/// <summary>
/// IKURA GDL / D.O. "GGPF" container: XOR-encrypted PNG payload ("GGPFAIKE" header,
/// payload offset/length at 0x14/0x18, 8-byte repeating key = header[i] ^ header[i+0xC]).
/// Reference: GARbro-Mod ArcFormats/Ikura/ImageGGP.cs (MIT).
/// </summary>
public sealed class DoGgpImageDecoder()
    : ClassicImage("image.ikura.ggp", "IKURA GGP", "IKURA GDL / D.O.", ".ggp", ".gg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x24 && Magic(s, "GGPFAIKE"u8);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = s.ReadBytesAt(0, 0x24);
        long offset = U32(header, 0x14), length = U32(header, 0x18);
        Require(length >= 8, "Invalid GGP payload length.");
        Bounds(offset, length, s.Length);
        Require(length <= c.Limits.MaxMemoryCacheBytes, "GGP payload exceeds memory budget.");
        byte[] data = s.ReadBytesAt(offset, (int)length);
        Span<byte> key = stackalloc byte[8];
        for (int i = 0; i < 8; i++) key[i] = (byte)(header[i] ^ header[i + 0xC]);
        for (int i = 0; i < data.Length; i++) data[i] ^= key[i & 7];
        var (width, height, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet(
            [new DecodedImage(width, height, rgba) { Name = name }]));
    }
}

/// <summary>
/// IKURA GDL "GGA0" / ".gg2" 32-bit delta image. Reference: GARbro-Mod ImageDRG.cs (Gga0Format, MIT).
/// </summary>
public sealed class DoGga0ImageDecoder()
    : ClassicImage("image.ikura.gga0", "IKURA GGA0 (GG2)", "IKURA GDL / D.O.", ".gg0", ".gg1", ".gg2", ".gg3")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 24 || !Magic(s, "GGA00000"u8)) return false;
        int width = s.ReadUInt16LE(8), height = s.ReadUInt16LE(10);
        long headerSize = s.ReadUInt32LE(16), compSize = s.ReadUInt32LE(20);
        return width > 0 && height > 0 &&
               (long)width <= limits.MaxImageDimension && (long)height <= limits.MaxImageDimension &&
               headerSize >= 24 && compSize > 0 && checked(headerSize + compSize) <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = s.ReadBytesAt(0, 24);
        int width = U16(header, 8), height = U16(header, 10);
        bool hasAlpha = (header[15] & 1) != 0;
        long headerSize = U32(header, 16), compSize = U32(header, 20);
        Bounds(headerSize, compSize, s.Length);
        int total = Pixels(width, height, c.Limits);
        byte[] input = Bytes(s, headerSize, compSize, c.Limits.MaxMemoryCacheBytes);
        byte[] pixels = new byte[total];
        int ip = 0, dst = 0;

        int NextByte()
        {
            Require(ip < input.Length, "Truncated GGA0 stream.");
            return input[ip++];
        }

        int NextU16()
        {
            Require(ip + 2 <= input.Length, "Truncated GGA0 stream.");
            int value = input[ip] | input[ip + 1] << 8;
            ip += 2;
            return value;
        }

        void CopyOverlap(int src, int count)
        {
            Require(count >= 0 && src >= 0 && src < dst && (long)dst + count <= total, "Invalid GGA0 back-reference.");
            for (int k = 0; k < count; k++) pixels[dst + k] = pixels[src + k];
            dst += count;
        }

        void CopyPixel(int src)
        {
            Require(src >= 0 && src < dst && dst + 4 <= total, "Invalid GGA0 back-reference.");
            pixels[dst] = pixels[src];
            pixels[dst + 1] = pixels[src + 1];
            pixels[dst + 2] = pixels[src + 2];
            pixels[dst + 3] = pixels[src + 3];
            dst += 4;
        }

        while (ip < input.Length && dst < total)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int code = NextByte();
            switch (code)
            {
                case 0: CopyOverlap(dst - 4, NextByte() * 4); break;
                case 1: CopyOverlap(dst - 4, NextU16() * 4); break;
                case 2: CopyPixel(dst - (NextByte() << 2)); break;
                case 3: CopyPixel(dst - (NextU16() << 2)); break;
                case 4: { int l = NextByte(); CopyOverlap(dst - (l << 2), NextByte() * 4); break; }
                case 5: { int l = NextByte(); CopyOverlap(dst - (l << 2), NextU16() * 4); break; }
                case 6: { int l = NextU16(); CopyOverlap(dst - (l << 2), NextByte() * 4); break; }
                case 7: { int l = NextU16(); CopyOverlap(dst - (l << 2), NextU16() * 4); break; }
                case 8: CopyPixel(dst - 4); break;
                case 9: CopyPixel(dst - width * 4); break;
                case 10: CopyPixel(dst - (width * 4 + 4)); break;
                case 11: CopyPixel(dst - (width * 4 - 4)); break;
                default:
                    {
                        int count = (code - 11) * 4;
                        Require(ip + count <= input.Length && dst + count <= total, "Truncated GGA0 stream.");
                        Array.Copy(input, ip, pixels, dst, count);
                        ip += count;
                        dst += count;
                        break;
                    }
            }
        }
        Require(dst == total, "Truncated GGA0 stream.");
        for (int i = 0; i < total; i += 4)
        {
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            if (!hasAlpha) pixels[i + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet(
            [new DecodedImage(width, height, pixels) { Name = name }]));
    }
}

/// <summary>
/// IKURA / Digital Romance "256G" indexed image (".ggd"), Okumura LZSS + 256-entry BGRA palette.
/// Reference: GARbro-Mod ImageDRG.cs (DrgIndexedFormat, MIT).
/// </summary>
public sealed class DoGgdIndexedImageDecoder()
    : ClassicImage("image.ikura.ggd", "IKURA GGD (256G)", "IKURA GDL / D.O.", ".ggd")
{
    private const uint Signature = unchecked(~0x47363532u);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 32 || s.ReadUInt32LE(0) != Signature) return false;
        long headerSize = s.ReadUInt32LE(4), width = s.ReadUInt32LE(8);
        long height = s.ReadInt32LE(12);
        long bitmapSize = s.ReadUInt32LE(24);
        if (width == 0 || width > limits.MaxImageDimension || height == 0) return false;
        long absHeight = Math.Abs(height);
        if (absHeight > limits.MaxImageDimension) return false;
        long stride = (width + 3) & ~3L;
        return bitmapSize == stride * absHeight &&
               headerSize >= 32 && headerSize + 4 + 0x400 + 4 <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = s.ReadBytesAt(0, 32);
        long headerSize = U32(header, 4);
        int width = Size(U32(header, 8), c.Limits.MaxImageDimension);
        long height = I32(header, 12);
        bool flipped = height < 0;
        int absHeight = Size(Math.Abs(height), c.Limits.MaxImageDimension);
        int stride = (width + 3) & ~3;
        int bitmapSize = Size(U32(header, 24), c.Limits.MaxMemoryCacheBytes);
        Require(bitmapSize == stride * absHeight, "Invalid GGD bitmap size.");
        Bounds(headerSize, 4 + 0x400 + 4, s.Length);
        byte[] palette = s.ReadBytesAt(headerSize + 4, 0x400);
        long dataOffset = headerSize + 4 + 0x400 + 4;
        byte[] compressed = Bytes(s, dataOffset, s.Length - dataOffset, c.Limits.MaxMemoryCacheBytes);
        byte[] indices = Wave2.Lzss(compressed, bitmapSize, 0, 0xFEE);
        Require(indices.Length == bitmapSize, "Invalid GGD pixel data.");
        int rgbaSize = Pixels(width, absHeight, c.Limits);
        byte[] rgba = new byte[rgbaSize];
        for (int y = 0; y < absHeight; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = y * stride;
            int dstRow = (flipped ? absHeight - 1 - y : y) * width * 4;
            for (int x = 0; x < width; x++)
            {
                int p = indices[srcRow + x] * 4;
                int d = dstRow + x * 4;
                rgba[d] = palette[p + 2];
                rgba[d + 1] = palette[p + 1];
                rgba[d + 2] = palette[p];
                rgba[d + 3] = 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet(
            [new DecodedImage(width, absHeight, rgba) { Name = name }]));
    }
}

/// <summary>
/// IKURA / Digital Romance "FULL"/"TURE"/"HIGH" RLE image (".drg", ".ggd", ".dgd").
/// Reference: GARbro-Mod ImageDRG.cs (DrgFormat, MIT).
/// </summary>
public sealed class DoDrgImageDecoder()
    : ClassicImage("image.ikura.drg", "IKURA DRG", "IKURA GDL / D.O.", ".drg", ".ggd", ".dgd")
{
    private const uint Full = unchecked(~0x4c4c5546u);
    private const uint Ture = unchecked(~0x45555254u);
    private const uint High = unchecked(~0x48474948u);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 8) return false;
        uint sig = s.ReadUInt32LE(0);
        if (sig != Full && sig != Ture && sig != High) return false;
        int width = s.ReadUInt16LE(4), height = s.ReadUInt16LE(6);
        return width > 0 && height > 0 &&
               width <= limits.MaxImageDimension && height <= limits.MaxImageDimension;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] header = s.ReadBytesAt(0, 8);
        uint sig = U32(header, 0);
        int width = U16(header, 4), height = U16(header, 6);
        int bits = sig == High ? 16 : 24;
        int stride = (width * bits / 8 + 3) & ~3;
        int rawSize = Size((long)stride * height, c.Limits.MaxMemoryCacheBytes);
        byte[] input = Bytes(s, 8, s.Length - 8, c.Limits.MaxMemoryCacheBytes);
        byte[] raw = new byte[rawSize];
        int ip = 0, lower = 0;
        while (lower < rawSize)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Require(ip < input.Length, "Truncated DRG stream.");
            int opcode = input[ip++];
            int remaining = rawSize - lower;
            int count, src;
            switch (opcode)
            {
                case 0:
                    Require(ip < input.Length, "Truncated DRG stream.");
                    count = Math.Min(3 * input[ip++], remaining);
                    src = lower - 3;
                    Require(src >= 0 && count >= 0, "Invalid DRG back-reference.");
                    CopyOverlap(raw, src, lower, count);
                    break;
                case 1:
                    Require(ip < input.Length, "Truncated DRG stream.");
                    count = Math.Min(3 * input[ip++], remaining);
                    src = lower - 3 * NextByte();
                    Require(src >= 0 && src < lower, "Invalid DRG back-reference.");
                    CopyOverlap(raw, src, lower, count);
                    break;
                case 2:
                    count = Math.Min(3 * NextByte(), remaining);
                    src = lower - 3 * (NextByte() | NextByte() << 8);
                    Require(src >= 0 && src < lower, "Invalid DRG back-reference.");
                    CopyOverlap(raw, src, lower, count);
                    break;
                case 3:
                    count = Math.Min(3, remaining);
                    src = lower - 3 * NextByte();
                    Require(src >= 0 && src < lower, "Invalid DRG back-reference.");
                    raw.AsSpan(src, count).CopyTo(raw.AsSpan(lower));
                    break;
                case 4:
                    count = Math.Min(3, remaining);
                    src = lower - 3 * (NextByte() | NextByte() << 8);
                    Require(src >= 0 && src < lower, "Invalid DRG back-reference.");
                    raw.AsSpan(src, count).CopyTo(raw.AsSpan(lower));
                    break;
                default:
                    count = Math.Min(3 * (opcode - 4), remaining);
                    Require(ip + count <= input.Length, "Truncated DRG stream.");
                    Array.Copy(input, ip, raw, lower, count);
                    ip += count;
                    break;
            }
            lower += count;

            int NextByte()
            {
                Require(ip < input.Length, "Truncated DRG stream.");
                return input[ip++];
            }
        }
        int rgbaSize = Pixels(width, height, c.Limits);
        byte[] rgba = new byte[rgbaSize];
        for (int y = 0; y < height; y++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int srcRow = y * stride;
            for (int x = 0; x < width; x++)
            {
                int d = (y * width + x) * 4;
                if (bits == 24)
                {
                    int p = srcRow + x * 3;
                    rgba[d] = raw[p + 2];
                    rgba[d + 1] = raw[p + 1];
                    rgba[d + 2] = raw[p];
                }
                else
                {
                    int v = raw[srcRow + x * 2] | raw[srcRow + x * 2 + 1] << 8;
                    rgba[d] = (byte)((v & 0xF800) >> 8);
                    rgba[d + 1] = (byte)((v & 0x07E0) >> 3);
                    rgba[d + 2] = (byte)((v & 0x001F) << 3);
                }
                rgba[d + 3] = 255;
            }
        }
        return ValueTask.FromResult(new DecodedImageSet(
            [new DecodedImage(width, height, rgba) { Name = name }]));
    }

    private static void CopyOverlap(byte[] buffer, int src, int dst, int count)
    {
        for (int k = 0; k < count; k++) buffer[dst + k] = buffer[src + k];
    }
}

/// <summary>
/// Content-sniffed standard image decoder: previews/converts PNG/JPEG/BMP/GIF/WebP data that is stored
/// under a non-standard extension (e.g. IKURA ".bin" BMP effect sheets). Standard extensions keep the
/// existing raw-copy + native-preview path.
/// </summary>
public sealed class StandardMagicImageDecoder()
    : ClassicImage("image.standard.magic", "Standard image (content-detected)", "Standard")
{
    private static readonly string[] StandardExtensions =
        [".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (StandardExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            return false;
        if (s.Length < 12) return false;
        byte[] head = s.ReadBytesAt(0, (int)Math.Min(64, s.Length));
        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (head.Length >= 8 && head.AsSpan(0, 8).SequenceEqual(pngSignature))
            return true;
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return true;
        if (head.Length >= 6 && head[0] == 'G' && head[1] == 'I' && head[2] == 'F' && head[3] == '8' &&
            (head[4] == '7' || head[4] == '9') && head[5] == 'a')
            return true;
        if (head.Length >= 12 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F' &&
            head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
            return true;
        if (head.Length >= 18 && head[0] == 'B' && head[1] == 'M')
        {
            uint dib = U32(head, 14);
            return dib is 12 or 40 or 52 or 56 or 64 or 108 or 124;
        }
        return false;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int length = Size(s.Length, c.Limits.MaxMemoryCacheBytes);
        byte[] payload = s.ReadBytesAt(0, length);
        var (width, height, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet(
            [new DecodedImage(width, height, rgba) { Name = name }]));
    }
}

/// <summary>
/// IKURA GDL "SECRETFILTER100a" script cipher. The key table is a long alphanumeric string that
/// the engine embeds in every game executable (e.g. KANAOKA.EXE, 2048 chars at 0x969E8).
/// Reference: GARbro-Mod ArcFormats/Ikura/ArcDRS.cs (IsfDecoder, MIT).
/// </summary>
internal static class IkuraIsfCodec
{
    internal const string Filter = "SECRETFILTER100a";
    internal static ReadOnlySpan<byte> FilterMagic => "SECRETFILTER100a"u8;
    private const int MinSecretLength = 0x520;
    private const int MaxExecutableBytes = 64 * 1024 * 1024;
    private const int MaxCompanionExecutables = 16;

    private static readonly byte[] HexEncodeMap = "G5FXIL094MPRKWCJ3OEBVA7HQ2SU8Y6TZ1ND"u8.ToArray();
    private static readonly byte[] HexTable =
    [
        0x06, 0x21, 0x19, 0x10, 0x08, 0x01, 0x1E, 0x16, 0x1C, 0x07, 0x15, 0x13, 0x0E, 0x23, 0x12, 0x02,
        0x00, 0x17, 0x04, 0x0F, 0x0C, 0x05, 0x09, 0x22, 0x11, 0x0A, 0x18, 0x0B, 0x1A, 0x1F, 0x1B, 0x14,
        0x0D, 0x03, 0x1D, 0x20
    ];

    internal static async ValueTask<byte[]?> TryRecoverSecretAsync(
        IBinarySource archive, long scriptOffset, long scriptSize, OperationContext context)
    {
        var resolver = context.CompanionResolver;
        if (resolver is null || scriptSize < 0x18) return null;
        int prefixLength = (int)Math.Min(0x100, scriptSize - 0x10);
        byte[] prefix = Bytes(archive, scriptOffset, prefixLength, 0x100);

        var candidates = new List<(string Prefix, string Name)>();
        try
        {
            var siblings = await resolver.ListSiblingsAsync("", context.CancellationToken).ConfigureAwait(false);
            AddExecutables(candidates, "", siblings);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (resolver is IHostCompanionDirectory { HostDirectory: { } hostDirectory })
        {
            try
            {
                string? parent = Path.GetDirectoryName(hostDirectory);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    var names = Directory.EnumerateFiles(parent, "*.exe")
                        .Select(Path.GetFileName)
                        .Where(static n => !string.IsNullOrEmpty(n));
                    AddExecutables(candidates, "../", names!);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        foreach (var (prefixDir, name) in candidates)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            IBinarySource? exe = null;
            try
            {
                var opened = await resolver.TryOpenCompanionAsync(prefixDir + name, context).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                exe = opened.Value;
                if (exe.Length < MinSecretLength || exe.Length > MaxExecutableBytes) continue;
                byte[] bytes = Bytes(exe, 0, exe.Length, MaxExecutableBytes);
                byte[]? found = FindSecret(bytes, prefix);
                if (found is not null) return found;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or FormatFailure
                                           or ArgumentException or OverflowException or NotSupportedException)
            {
            }
            finally
            {
                if (exe is not null) await exe.DisposeAsync().ConfigureAwait(false);
            }
        }
        return null;
    }

    private static void AddExecutables(
        List<(string Prefix, string Name)> candidates, string prefix, IEnumerable<string> names)
    {
        int added = 0;
        foreach (string name in names)
        {
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (candidates.Any(c => string.Equals(c.Prefix + c.Name, prefix + name, StringComparison.OrdinalIgnoreCase)))
                continue;
            candidates.Add((prefix, name));
            if (++added >= MaxCompanionExecutables) break;
        }
    }

    internal static byte[]? FindSecret(ReadOnlySpan<byte> executable, ReadOnlySpan<byte> cipherPrefix)
    {
        int runStart = -1;
        for (int i = 0; i <= executable.Length; i++)
        {
            bool alnum = i < executable.Length && IsAsciiAlnum(executable[i]);
            if (alnum)
            {
                if (runStart < 0) runStart = i;
            }
            else if (runStart >= 0)
            {
                int runLength = i - runStart;
                for (int start = 0; start <= runLength - MinSecretLength; start++)
                {
                    // The key table can be adjacent to other alphanumeric bytes (e.g. "MZ" + table);
                    // try the whole run first, then progressively trim leading characters.
                    var candidate = executable.Slice(runStart + start, runLength - start);
                    if (TryValidate(candidate, cipherPrefix)) return candidate.ToArray();
                }
                runStart = -1;
            }
        }
        return null;
    }

    internal static bool TryValidate(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> cipherPrefix)
    {
        if (secret.Length < MinSecretLength || cipherPrefix.Length < 8) return false;
        int keyLength = DeriveKeyLength(secret);
        if (keyLength <= 0 || 0x510 + keyLength > secret.Length) return false;
        byte[] key = DeriveKey(secret, keyLength);
        Span<byte> head = stackalloc byte[8];
        int n = 0, pos = 0;
        while (pos < head.Length)
        {
            int p = (n++ & 0x3F) * 16;
            for (int i = 0; i < keyLength; i++)
                key[i] = EncodeHex((byte)(Chr2HexCode(key[i]) + Chr2HexCode(secret[p + i])));
            for (int j = 0; j < keyLength && pos < head.Length; j++)
                head[pos] = (byte)(cipherPrefix[pos++] ^ key[j]);
        }
        int sig = head[4] | head[5] << 8;
        return sig is 0x9795 or 0xD197 or 0xCE89;
    }

    internal static void Decode(ReadOnlySpan<byte> secret, Span<byte> data)
    {
        int keyLength = DeriveKeyLength(secret);
        Require(keyLength > 0 && 0x510 + keyLength <= secret.Length, "Invalid ISF key table.");
        byte[] key = DeriveKey(secret, keyLength);
        int n = 0, pos = 0;
        while (pos < data.Length)
        {
            int p = (n++ & 0x3F) * 16;
            for (int i = 0; i < keyLength; i++)
                key[i] = EncodeHex((byte)(Chr2HexCode(key[i]) + Chr2HexCode(secret[p + i])));
            for (int j = 0; j < keyLength && pos < data.Length; j++)
                data[pos] = (byte)(data[pos++] ^ key[j]);
        }
    }

    internal static void ApplyTransform(Span<byte> data)
    {
        if (data.Length < 8) return;
        int sig = data[4] | data[5] << 8;
        if (sig == 0x9795)
        {
            for (int j = 8; j < data.Length; j++) data[j] = Wave2.RotR8(data[j], 2);
        }
        else if (sig == 0xD197)
        {
            for (int j = 8; j < data.Length; j++) data[j] = (byte)~data[j];
        }
        else if (sig == 0xCE89 && data[6] != 0)
        {
            byte key = data[6];
            for (int j = 8; j < data.Length; j++) data[j] ^= key;
        }
    }

    private static int DeriveKeyLength(ReadOnlySpan<byte> secret) =>
        (Chr2Hex(EncodeHex((byte)(Chr2HexCode(secret[0x500]) - Chr2HexCode(secret[0x100])))) << 4) |
        Chr2Hex(EncodeHex((byte)(Chr2HexCode(secret[0x501]) - Chr2HexCode(secret[0x101]))));

    private static byte[] DeriveKey(ReadOnlySpan<byte> secret, int keyLength)
    {
        byte[] key = new byte[keyLength];
        for (int i = 0; i < keyLength; i++)
            key[i] = EncodeHex((byte)(Chr2HexCode(secret[0x510 + i]) - Chr2HexCode(secret[0x110 + i])));
        return key;
    }

    private static byte EncodeHex(byte symbol)
    {
        if (symbol < 0x80) return HexEncodeMap[symbol % 36];
        int negated = (byte)(-(sbyte)symbol % 36);
        return negated == 0 ? HexEncodeMap[0] : HexEncodeMap[36 - negated];
    }

    private static byte Chr2HexCode(byte chr) => HexTable[Chr2Hex(chr)];

    private static byte Chr2Hex(byte chr)
    {
        if (chr >= '0' && chr <= '9') return (byte)(chr - '0');
        if (chr >= 'a' && chr <= 'z') return (byte)(chr - 'a' + 10);
        if (chr >= 'A' && chr <= 'Z') return (byte)(chr - 'A' + 10);
        return 0;
    }

    private static bool IsAsciiAlnum(byte value) =>
        (uint)(value - '0') <= 9 || (uint)((value | 0x20) - 'a') <= 25;
}
