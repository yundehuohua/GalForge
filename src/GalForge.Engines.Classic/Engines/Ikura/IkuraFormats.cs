// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Ikura/ArcTAN.cs, ImageGGS.cs, ImageTAN.cs, ImageVRS.cs, ImageYGP.cs
namespace GalForge.Engines.Classic;

// IKURA GDL / D.O. SM2MPX10 (ref ArcFormats/Ikura/ArcDRS.cs)
public sealed class DoSm2ArchiveFormat()
    : ClassicArchive("archive.ikura.sm2mpx10", "IKURA SM2MPX10", "IKURA GDL / D.O.", "")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SM2MPX10"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 0x34 && Magic(s, "SM2MPX10"u8) &&
        s.ReadUInt32LE(8) is > 0 and var count && count <= limits.MaxEntryCount &&
        checked(0x20L + count * 0x14L) <= s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(8), c.Limits.MaxEntryCount);
        byte[] table = Bytes(s, 0x20, count * 0x14L, c.Limits.MaxIndexBytes);
        byte[]? isfSecret = null;
        for (int i = 0, p = 0; i < count; i++, p += 0x14)
        {
            string probeName = Name(table.AsSpan(p, 12));
            bool scriptEntry = probeName.EndsWith(".isf", StringComparison.OrdinalIgnoreCase) ||
                               probeName.EndsWith(".snr", StringComparison.OrdinalIgnoreCase);
            long probeOff = U32(table, p + 12), probeSize = U32(table, p + 16);
            if (!scriptEntry || probeSize <= 0x10 || probeOff < 0 || probeOff + probeSize > s.Length)
                continue;
            if (!Magic(s, IkuraIsfCodec.FilterMagic, probeOff + probeSize - 0x10)) continue;
            isfSecret = IkuraIsfCodec.TryRecoverSecretAsync(s, probeOff, probeSize, c).GetAwaiter().GetResult();
            break;
        }
        for (int i = 0, p = 0; i < count; i++, p += 0x14)
        {
            string entryName = Name(table.AsSpan(p, 12)).ToLowerInvariant();
            long off = U32(table, p + 12), size = U32(table, p + 16);
            Bounds(off, size, s.Length);
            bool script = entryName.EndsWith(".isf", StringComparison.Ordinal) || entryName.EndsWith(".snr", StringComparison.Ordinal);
            if (!script || size <= 0x10)
            {
                yield return new(entryName, off, size);
                continue;
            }
            if (Magic(s, IkuraIsfCodec.FilterMagic, off + size - 0x10))
            {
                if (isfSecret is null)
                {
                    yield return new(entryName, off, size,
                        UnavailableReason: "SECRETFILTER100a-encrypted ISF script: no matching ISF secret table was found in a companion executable.");
                    continue;
                }
                byte[] secret = isfSecret;
                yield return new(entryName, off, size, size - 0x10, ctx =>
                {
                    byte[] data = Bytes(s, off, size - 0x10, ctx.Limits.MaxMemoryCacheBytes);
                    IkuraIsfCodec.Decode(secret, data);
                    IkuraIsfCodec.ApplyTransform(data);
                    return data;
                });
                continue;
            }
            int sig = s.ReadUInt16LE(off + 4);
            if (sig is 0x9795 or 0xD197 or 0xCE89)
            {
                yield return new(entryName, off, size, size, ctx =>
                {
                    byte[] data = Bytes(s, off, size, ctx.Limits.MaxMemoryCacheBytes);
                    IkuraIsfCodec.ApplyTransform(data);
                    return data;
                });
            }
            else
            {
                yield return new(entryName, off, size);
            }
        }
    }
}

// IKURA / D.O. images & animation
public sealed class IkuraTanImageDecoder()
    : ClassicImage("image.ikura.tan", "D.O. TAN Animation", "IKURA GDL / D.O.", ".tan")
{
    private const int MaxTanFrames = 4096;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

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
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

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
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x00004F44u]);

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
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x00504759u]);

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
