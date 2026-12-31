namespace GalForge.Engines.Classic;

internal sealed class ClassicRasterImage(string engine, string tag, params string[] extensions)
    : ClassicImage($"image.{engine.ToLowerInvariant()}.{tag.ToLowerInvariant()}", $"{engine} {tag}", engine, extensions)
{
    internal static void Register(Action<IImageDecoder> add)
    {
        add(new ClassicRasterImage("MicroVision", "GPC", ".gpc"));
        add(new ClassicRasterImage("Amaterasu", "GRP", ".grp"));
        add(new ClassicRasterImage("TanukiSoft", "AF", ".af"));
        add(new ClassicRasterImage("Seraphim", "CP3", ".cp3"));
        add(new ClassicRasterImage("Patisserie", "RAW", ".raw"));
        add(new ClassicRasterImage("Masys", "ALP", ".alp"));
        add(new ClassicRasterImage("Nags", "NGP", ".ngp"));
        add(new ClassicRasterImage("Hypatia", "LSG", ".lsg"));
        add(new ClassicRasterImage("FrontierWorks", "EXT", ".ext"));
        add(new ClassicRasterImage("elf", "RMT", ".rmt"));
        add(new ClassicRasterImage("Sviu", "KBP", ".kbp"));
        add(new ClassicRasterImage("Sviu", "JBP", ".jbp"));
        add(new ClassicRasterImage("Valkyria", "MAL", ".mal"));
        add(new ClassicRasterImage("Ankh", "GPD", ".gpd"));
        add(new ClassicRasterImage("Ankh", "MSK", ".msk"));
        add(new ClassicRasterImage("Emic", "MWP", ".mwp", ".bmp"));
        add(new ClassicRasterImage("GameSystem", "ALP", ".alp"));
        add(new ClassicRasterImage("GameSystem", "TEXB", ".texb"));
        add(new ClassicRasterImage("SoftwareHouseParsley", "PCG", ".pcg"));
        add(new ClassicRasterImage("Hypatia", "WBM", ".wbm"));
        add(new ClassicRasterImage("TamaSoft", "SUR", ".sur"));
        add(new ClassicRasterImage("TamaSoft", "BTN", ".btn"));
    }

    private readonly record struct Header(int Width, int Height, long Offset, int Channels, bool Flip = false);

    private Header ReadHeader(IBinarySource s, ResourceLimits limits)
    {
        int Int(long p) => s.ReadInt32LE(p);
        int Short(long p) => s.ReadUInt16LE(p);
        switch (tag)
        {
            case "ALP" when EngineFamily == "Masys": return new(Int(5), Int(9), 21, 1);
            case "GPC": return new(Short(80), Short(82), 144, 4);
            case "GRP": return new(Short(8), Short(10), 12, 4, true);
            case "AF": return new(Short(4), Short(6), 20, 1);
            case "CP3": return new(Int(52), Int(56), 60, 4, true);
            case "RAW": return new(Int(20), Int(24), 28, 4);
            case "LSG": return new(Int(12), Int(16), 20, Int(8) / 8);
            case "NGP": return new(Int(22), Int(26), 260, Short(30));
            case "EXT": return new(Int(12), Int(16), 256, 4);
            case "KBP":
                int w = Short(8), h = Short(12);
                long offset = Int(16);
                Require(offset >= 20);
                return new(w, h, offset, s.Length - offset == (long)w * h ? 1 : 4);
            case "JBP": return new(Short(16), Short(18), 0, 4);
            case "MAL": return new(Short(10), Short(12), 14, 1);
            case "MSK":
            case "GPD": return new(Int(4), Int(8), Int(12) == 0 ? 16 : 12, tag == "MSK" ? 1 : 3, true);
            case "MWP": return new(Int(4), Int(8), 12, 4);
            case "ALP":
            case "TEXB": return new(Int(0), Int(4), 8, tag == "ALP" ? 1 : 4, true);
            case "WBM": return new(Short(4), Short(6), 12, 1);
            case "BTN":
            case "SUR":
                long start = tag == "BTN" ? 48L + Size(Int(4), limits.MaxEntryCount) * 4L : 0;
                Require(start + 16 <= limits.MaxProbeBytes && Magic(s, "ESUR"u8, start));
                return new(Int(start + 8), Int(start + 12), start + 32, 4);
            default: return new(Int(12), Int(16), 20, 4, tag == "RMT");
        }
    }

    public override FormatProbeHints ProbeHints => tag switch
    {
        "ALP" when EngineFamily == "Masys" => FormatProbeHints.FromMagic("ALPd"u8),
        "GPC" => FormatProbeHints.FromMagic("GPC0"u8),
        "GRP" => FormatProbeHints.FromMagic("GRP\0"u8),
        "AF" => FormatProbeHints.FromMagic("AMAP"u8),
        "CP3" => FormatProbeHints.FromMagic("CP3X"u8),
        "RAW" => FormatProbeHints.FromMagic("RAW\u0004"u8),
        "EXT" => FormatProbeHints.FromMagic("EXT0"u8),
        "NGP" => FormatProbeHints.FromMagic("NGP "u8),
        "KBP" => new(MagicDwordsLE: [U32("KBP1"u8, 0), U32("KBP2"u8, 0)]),
        "JBP" => FormatProbeHints.FromMagic("JBP1"u8),
        "MAL" => FormatProbeHints.FromMagic("MICOMSK00"u8),
        "GPD" => FormatProbeHints.FromMagic("gpd\0"u8),
        "MSK" => FormatProbeHints.FromMagic("msk\0"u8),
        "MWP" => new(MagicDwordsLE: [U32("MWP\u0010"u8, 0), U32("TEYL"u8, 0)]),
        "PCG" => FormatProbeHints.FromMagic("PCG0"u8),
        "RMT" => FormatProbeHints.FromMagic("RMT "u8),
        "WBM" => FormatProbeHints.FromMagic("!WBM"u8),
        "BTN" => FormatProbeHints.FromMagic("EBTN"u8),
        "SUR" => FormatProbeHints.FromMagic("ESUR"u8),
        "LSG" or "ALP" or "TEXB" => FormatProbeHints.ByExtension,
        _ => FormatProbeHints.None
    };

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 9 || l.MaxProbeBytes < 20) return false;
        bool signature = tag switch
        {
            "ALP" when EngineFamily == "Masys" => l.MaxProbeBytes >= 21 && Magic(s, "ALPd\0"u8),
            "GPC" => l.MaxProbeBytes >= 86 && s.Length > 144 && Magic(s, "GPC0"u8) &&
                (s.ReadUInt16LE(12) & 0x3000) == 0x2000 && s.ReadUInt16LE(84) == 1,
            "GRP" => Magic(s, "GRP\0"u8),
            "AF" => Magic(s, "AMAP"u8) && s.Length > 20,
            "CP3" => l.MaxProbeBytes >= 60 && s.Length >= 64 && Magic(s, "CP3X"u8) && s.ReadInt32LE(8) == 1,
            "RAW" => l.MaxProbeBytes >= 28 && s.Length >= 32 && Magic(s, "RAW\u0004"u8) && s.ReadUInt32LE(4) == s.Length - 8,
            "LSG" => Extension(name) && Magic(s, "BM\0\0"u8) && s.ReadInt32LE(8) is 8 or 24 && s.ReadUInt32LE(4) + 20L == s.Length,
            "EXT" => l.MaxProbeBytes >= 37 && Magic(s, "EXT0"u8) && s.ReadUInt8(36) == 32,
            "NGP" => l.MaxProbeBytes >= 260 && Magic(s, "NGP "u8) && s.ReadUInt16LE(30) is 1 or 3 or 4 &&
                s.ReadInt32LE(18) > 0 && s.ReadUInt32LE(18) + 260L <= s.Length,
            "KBP" => Magic(s, "KBP1"u8) || Magic(s, "KBP2"u8),
            "JBP" => s.Length >= 32 && Magic(s, "JBP1"u8),
            "MAL" => Magic(s, "MICOMSK00"u8),
            "GPD" => Magic(s, "gpd\0"u8),
            "MSK" => Magic(s, "msk\0"u8),
            "MWP" => Magic(s, "MWP\u0010"u8) || Magic(s, "TEYL"u8),
            "PCG" => Magic(s, "PCG0"u8),
            "RMT" => Magic(s, "RMT "u8),
            "WBM" => Magic(s, "!WBM"u8),
            "BTN" => Magic(s, "EBTN"u8),
            "SUR" => Magic(s, "ESUR"u8),
            _ => Extension(name)
        };
        if (!signature) return false;
        var h = ReadHeader(s, l);
        int count = Pixels(h.Width, h.Height, l) / 4;
        if (EngineFamily == "Masys") return s.Length > 21 && s.ReadInt32LE(17) == count;
        if (tag == "AF") return s.ReadInt32LE(16) == count;
        if (tag == "NGP") return s.ReadInt32LE(256) == count * h.Channels;
        return tag is "GPC" or "GRP" or "CP3" or "RAW" or "EXT" or "LSG" or "KBP" or "MWP" or "PCG" or "ALP" or "TEXB" or "WBM"
            ? s.Length - h.Offset == (long)count * h.Channels : s.Length > h.Offset;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var h = ReadHeader(s, c.Limits);
        int rgbaLength = Pixels(h.Width, h.Height, c.Limits);
        int length = rgbaLength / 4 * h.Channels;
        byte[] input = Bytes(s, h.Offset, tag == "NGP" ? s.ReadUInt32LE(18) : s.Length - h.Offset, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var ct = c.CancellationToken;
        byte[] data = tag switch
        {
            "ALP" when EngineFamily == "Masys" => ReadAlp(input, length, ct),
            "NGP" => Inflate(input, length, c.Limits.MaxDecodedImageBytes),
            "AF" => UnpackAf(input, length, ct),
            "MAL" => ReadMask(input, length, ct),
            "GPD" or "MSK" or "RMT" => Wave2.Lzss(input, length, cancellationToken: ct),
            "BTN" or "SUR" => ReadSurface(input, length, ct),
            "JBP" => PurplePb3ImageDecoder.UnpackJbpAt(input, 0, 0, h.Width, h.Height, 24, rgbaLength, c.Limits, ct),
            _ => input
        };
        int stride = h.Width * h.Channels;
        if (tag == "RMT")
        {
            for (int i = 4; i < data.Length; i++)
            {
                if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
                data[i] += data[i < stride ? i - 4 : i - stride];
            }
        }
        byte[]? palette = null;
        if (tag is "WBM" or "LSG" && h.Channels == 1 && c.CompanionResolver is { } resolver)
        {
            string[] candidates = tag == "WBM" ? ["data.act"] : [Path.ChangeExtension(Path.GetFileName(name), ".pal"), "base.pal"];
            foreach (string candidate in candidates)
            {
                using var file = await Wave7Batch1Helper.TryOpenCompanionCaseAsync(resolver, candidate, c).ConfigureAwait(false);
                if (file == null) continue;
                palette = Bytes(file, 0, 768, c.Limits.MaxMetadataBytes, ct);
                break;
            }
        }
        byte[] rgba = new byte[rgbaLength];
        for (int y = 0; y < h.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int src = (h.Flip ? h.Height - 1 - y : y) * stride;
            int dst = y * h.Width * 4;
            for (int x = 0; x < h.Width; x++, src += h.Channels, dst += 4)
            {
                if (h.Channels == 1)
                {
                    if (palette == null) rgba[dst] = rgba[dst + 1] = rgba[dst + 2] = data[src];
                    else palette.AsSpan(data[src] * 3, 3).CopyTo(rgba.AsSpan(dst));
                }
                else
                {
                    rgba[dst] = data[src + 2];
                    rgba[dst + 1] = data[src + 1];
                    rgba[dst + 2] = data[src];
                }
                rgba[dst + 3] = h.Channels == 4 && tag is not ("KBP" or "JBP") ? data[src + 3] : (byte)255;
            }
        }
        return new DecodedImageSet([new DecodedImage(h.Width, h.Height, rgba)
        {
            OffsetX = tag switch { "GRP" => s.ReadInt16LE(4), "RAW" => s.ReadInt32LE(12), "RMT" => s.ReadInt32LE(4), _ => 0 },
            OffsetY = tag switch { "GRP" => s.ReadInt16LE(6), "RAW" => s.ReadInt32LE(16), "RMT" => s.ReadInt32LE(8), _ => 0 }
        }]);
    }

    private static byte[] UnpackAf(byte[] input, int length, CancellationToken ct)
    {
        // AMAP stores the complement of the standard LZSS length nibble.
        for (int p = 0, written = 0; written < length;)
        {
            ct.ThrowIfCancellationRequested();
            int flags = input[p++];
            for (int bit = 1; bit <= 128 && written < length; bit <<= 1)
            {
                if ((flags & bit) != 0) { p++; written++; }
                else
                {
                    p += 2;
                    input[p - 1] ^= 15;
                    written += 3 + (input[p - 1] & 15);
                }
                Require(p <= input.Length && written <= length);
            }
        }
        return Wave2.Lzss(input, length, cancellationToken: ct);
    }

    private static byte[] ReadAlp(byte[] input, int length, CancellationToken ct)
    {
        byte[] mask = new byte[length];
        for (int p = 0, dst = 0; dst < length;)
        {
            ct.ThrowIfCancellationRequested();
            int code = input[p++];
            int count = code < 128 ? 1 : U16(input, p);
            if (code >= 128) p += 2;
            Require(count > 0 && count <= length - dst && (code & 127) <= 64);
            mask.AsSpan(dst, count).Fill((byte)((code & 127) * 255 / 64));
            dst += count;
        }
        return mask;
    }

    private static byte[] ReadMask(byte[] input, int size, CancellationToken ct)
    {
        byte[] result = new byte[size];
        int p = 0, dst = 0;
        while (dst < size)
        {
            ct.ThrowIfCancellationRequested();
            int code = U16(input, p), count = code & 32767;
            p += 2;
            Require(count > 0 && count <= size - dst);
            if (code >= 32768)
            {
                input.AsSpan(p, count).CopyTo(result.AsSpan(dst));
                p += count;
            }
            else result.AsSpan(dst, count).Fill(input[p++]);
            dst += count;
        }
        return result;
    }

    // ESUR stores the high eight bits of the ring position before the low nibble.
    private static byte[] ReadSurface(byte[] input, int size, CancellationToken ct)
    {
        byte[] result = new byte[size], ring = new byte[4096];
        int p = 0, dst = 0, write = 0xfee;
        while (dst < size)
        {
            ct.ThrowIfCancellationRequested();
            int flags = input[p++];
            for (int bit = 1; bit <= 128 && dst < size; bit <<= 1)
            {
                if ((flags & bit) != 0) result[dst++] = ring[write++ & 4095] = input[p++];
                else
                {
                    int pair = input[p++] << 8 | input[p++];
                    int read = pair >> 4, n = 3 + (pair & 15);
                    for (int i = 0; i < n && dst < size; i++)
                        result[dst++] = ring[write++ & 4095] = ring[read++ & 4095];
                }
            }
        }
        return result;
    }
}

internal sealed class PackedBitmapImage(bool piz) : ClassicImage(
    piz ? "image.advrun.piz" : "image.nekopunch.pbm", piz ? "AdvRun PIZ" : "Nekopunch PBM",
    piz ? "AdvRun" : "Nekopunch", piz ? ".piz" : ".pbm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 8 || l.MaxProbeBytes < 8) return false;
        long length = s.ReadUInt32LE(0);
        return piz ? length == s.Length - 4 && s.ReadUInt8(4) == 0x78 && (0x7800 + s.ReadUInt8(5)) % 31 == 0
            : length >= 54 && length <= l.MaxMemoryCacheBytes && (s.ReadUInt8(4) & 7) == 7 && Magic(s, "BM"u8, 5);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] input = Bytes(s, 4, s.Length - 4, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = piz ? Wave7Batch4Helper.UnpackZlibBounded(input, c.Limits.MaxMemoryCacheBytes, c.CancellationToken)
            : Wave2.Lzss(input, Size(s.ReadUInt32LE(0), c.Limits.MaxMemoryCacheBytes), cancellationToken: c.CancellationToken);
        Require(bmp.AsSpan().StartsWith("BM"u8));
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class ElfRaster(string tag, params string[] extensions)
    : ClassicImage("image.elf." + tag.ToLowerInvariant(), "elf " + tag, "elf", extensions)
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || l.MaxProbeBytes < 8 || s.Length < 5) return false;
        if (tag == "MSK16")
        {
            int width = s.ReadInt16LE(0), height = s.ReadInt16LE(2);
            return width is > 0 and <= 4096 && height is > 0 and <= 4096 &&
                s.Length == 4 + Pixels(width, height, l) / 4 && s.ReadUInt8(4) <= 8;
        }
        if (s.Length <= (tag == "GP8" ? 1032 : 8)) return false;
        int maxOrigin = tag == "GP8" ? 768 : 2048;
        if (s.ReadUInt16LE(0) > maxOrigin || s.ReadUInt16LE(2) > maxOrigin) return false;
        int w = s.ReadUInt16LE(4), h = s.ReadUInt16LE(6);
        return w is > 0 and <= 4096 && h is > 0 and <= 4096 && Pixels(w, h, l) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int header = tag == "MSK16" ? 4 : 8;
        int w = s.ReadUInt16LE(header - 4), h = s.ReadUInt16LE(header - 2);
        int x = header == 4 ? 0 : s.ReadInt16LE(0), y = header == 4 ? 0 : s.ReadInt16LE(2);
        int channels = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".g16" => 2, ".g24" => 3, ".g32" => 4, _ => 1
        };
        int stride = channels == 1 ? w : (w * channels + 3) & ~3;
        int start = tag == "GP8" ? 1032 : header;
        byte[] data = Bytes(s, start, s.Length - start, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        if (header == 4)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if ((i & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                Require(data[i] <= 8);
                data[i] = (byte)(data[i] * 255 / 8);
            }
        }
        else data = Wave2.Lzss(data, Size((long)stride * h, c.Limits.MaxMemoryCacheBytes), cancellationToken: c.CancellationToken);
        byte[] rgba = channels switch
        {
            1 when tag == "GP8" => ClassicWave4Helper.Indexed8ToRgba(data, Bytes(s, 8, 1024, c.Limits.MaxMetadataBytes), w, h, w, true),
            1 => ClassicWave4Helper.Gray8ToRgba(data, w, h, w, header == 8),
            2 => Wave7Batch1Helper.Bgr555ToRgba(data, w, h, stride, true),
            _ => Wave7Batch4Helper.PixelsToRgba(data, w, h, channels * 8, stride, channels == 4, true)
        };
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba) { OffsetX = x, OffsetY = y }]));
    }
}

internal sealed class VnEngineZawImage() : ClassicImage("image.vnengine.zaw", "VnEngine ZAW", "VnEngine", ".zaw")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("ZAW\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 64 || s.Length < 70 || !Magic(s, "ZAW\0"u8)) return false;
        byte[] header = s.ReadBytesAt(0, 64);
        uint crc = U32(header, 4);
        header.AsSpan(4, 4).Clear();
        return header[12] <= 3 && Wave2.Crc32(header) == crc && Pixels(I32(header, 16), I32(header, 20), l) > 0;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadInt32LE(16), h = s.ReadInt32LE(20);
        int channels = s.ReadUInt8(12) switch { 1 => 3, 2 => 2, 3 => 4, _ => 1 };
        int length = Pixels(w, h, c.Limits);
        byte[] packed = Bytes(s, 64, s.Length - 64, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] raw = Inflate(packed, length / 4 * channels, c.Limits.MaxDecodedImageBytes);
        byte[] rgba = new byte[length];
        for (int p = 0, dst = 0; dst < length; p += channels, dst += 4)
        {
            if ((dst & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            rgba[dst] = raw[p];
            rgba[dst + 1] = raw[channels < 3 ? p : p + 1];
            rgba[dst + 2] = raw[channels < 3 ? p : p + 2];
            rgba[dst + 3] = channels is 2 or 4 ? (byte)Math.Min(255, raw[p + channels - 1] * 255 / 128) : (byte)255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)
            { OffsetX = s.ReadInt32LE(24), OffsetY = s.ReadInt32LE(28) }]));
    }
}
