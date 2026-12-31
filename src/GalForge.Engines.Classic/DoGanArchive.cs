using SkiaSharp;

namespace GalForge.Engines.Classic;

/// <summary>
/// IKURA GDL animation resource ("GANM0100"): frame table at 0x2010, each frame is a 800x600
/// 24-bpp delta-coded image (key frame RLE or reference-frame delta). Frames are exposed as PNGs.
/// Reference: GARbro-Mod ArcFormats/Ikura/ArcGAN.cs (MIT).
/// </summary>
public sealed class DoGanArchiveFormat()
    : ClassicArchive("archive.ikura.gan", "IKURA GAN animation", "IKURA GDL / D.O.", ".gan")
{
    private const int IndexOffset = 0x2010;
    private const int FrameWidth = 800;
    private const int FrameHeight = 600;
    private const int FrameBytes = FrameWidth * FrameHeight * 3;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("GANM0100"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < IndexOffset + 16 || !Magic(s, "GANM0100"u8)) return false;
        uint count = s.ReadUInt32LE(12);
        return count > 0 && count <= limits.MaxEntryCount &&
               IndexOffset + (long)count * 16L <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadUInt32LE(12), c.Limits.MaxEntryCount);
        byte[] index = Bytes(s, IndexOffset, (long)count * 16L, c.Limits.MaxIndexBytes);
        var defs = new (uint Id, uint Ref, long Offset, long Size)[count];
        for (int i = 0; i < count; i++)
        {
            int p = i * 16;
            long offset = U32(index, p + 8), size = U32(index, p + 12);
            Bounds(offset, size, s.Length);
            defs[i] = (U32(index, p), U32(index, p + 4), offset, size);
        }

        var byId = new Dictionary<uint, int>();
        for (int i = 0; i < count; i++) byId.TryAdd(defs[i].Id, i);
        byte[]?[] cache = new byte[]?[count];
        object gate = new();
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "frame";

        for (int i = 0; i < count; i++)
        {
            int frameIndex = i;
            yield return new($"{baseName}_{i:D2}.png", defs[i].Offset, defs[i].Size, null, ctx =>
            {
                byte[] frame;
                lock (gate)
                {
                    frame = ResolveFrame(frameIndex, [], ctx, s, defs, byId, cache);
                }
                return EncodeFramePng(frame, ctx.CancellationToken);
            });
        }
    }

    private static byte[] ResolveFrame(
        int index,
        HashSet<int> visiting,
        OperationContext ctx,
        IBinarySource s,
        (uint Id, uint Ref, long Offset, long Size)[] defs,
        Dictionary<uint, int> byId,
        byte[]?[] cache)
    {
        if (cache[index] is { } cached) return cached;
        if (!visiting.Add(index)) throw new InvalidDataException("GAN frame reference cycle.");
        try
        {
            var def = defs[index];
            byte[]? referenceFrame = null;
            if (def.Ref != 0 && byId.TryGetValue(def.Ref, out int refIndex) && refIndex != index)
                referenceFrame = ResolveFrame(refIndex, visiting, ctx, s, defs, byId, cache);
            byte[] raw = Bytes(s, def.Offset, def.Size, ctx.Limits.MaxMemoryCacheBytes);
            byte[] pixels;
            if (referenceFrame is not null)
            {
                pixels = (byte[])referenceFrame.Clone();
                UnpackRefFrame(raw, pixels);
            }
            else
            {
                pixels = new byte[FrameBytes];
                UnpackKeyFrame(raw, pixels);
            }
            cache[index] = pixels;
            return pixels;
        }
        finally
        {
            visiting.Remove(index);
        }
    }

    private static void UnpackKeyFrame(byte[] input, byte[] output)
    {
        int ip = 0, dst = 0, last = -1;
        while (dst + 3 <= output.Length && ip + 3 <= input.Length)
        {
            output[dst] = input[ip];
            output[dst + 1] = input[ip + 1];
            output[dst + 2] = input[ip + 2];
            ip += 3;
            int color = output[dst] | output[dst + 1] << 8 | output[dst + 2] << 16;
            dst += 3;
            if (color == last)
            {
                int count = ReadInteger(input, ref ip, input.Length);
                if (count < 0) break;
                if (count > 2)
                {
                    int bytes = (int)Math.Min((long)(count - 2) * 3, output.Length - dst);
                    for (int k = 0; k < bytes; k++) output[dst + k] = output[dst - 3 + k];
                    dst += bytes;
                }
            }
            last = color;
        }
    }

    private static void UnpackRefFrame(byte[] input, byte[] output)
    {
        Require(input.Length >= 4, "Truncated GAN delta frame.");
        int headerSize = I32(input, 0);
        Require(headerSize >= 4 && headerSize <= input.Length, "Invalid GAN delta header.");
        int chunkPos = 4, chunkEnd = headerSize;
        int ip = headerSize, dst = 0, last = -1, count = 0;
        while (dst < output.Length)
        {
            int length = ReadInteger(input, ref chunkPos, chunkEnd);
            if (length < 0) break;
            while (length-- > 0)
            {
                if (count == 0)
                {
                    Require(ip + 3 <= input.Length, "Truncated GAN delta frame.");
                    output[dst] = input[ip];
                    output[dst + 1] = input[ip + 1];
                    output[dst + 2] = input[ip + 2];
                    ip += 3;
                    int color = output[dst] | output[dst + 1] << 8 | output[dst + 2] << 16;
                    dst += 3;
                    if (color == last)
                    {
                        count = ReadInteger(input, ref ip, input.Length);
                        if (count < 0) return;
                        count = count > 2 ? count - 2 : 0;
                    }
                    last = color;
                }
                else
                {
                    count--;
                    output[dst++] = (byte)last;
                    output[dst++] = (byte)(last >> 8);
                    output[dst++] = (byte)(last >> 16);
                }
            }
            length = ReadInteger(input, ref chunkPos, chunkEnd);
            if (length < 0) break;
            dst += (int)Math.Min((long)length * 3, output.Length - dst);
        }
    }

    private static int ReadInteger(byte[] input, ref int pos, int end)
    {
        if (pos >= end) return -1;
        int value = input[pos++];
        if (value > 0x7F)
        {
            if (pos >= end) return -1;
            value = (value & 0x7F) << 8 | input[pos++];
            if (value == 0x7FFF)
            {
                if (pos + 4 > end) return -1;
                value = I32(input, pos);
                pos += 4;
            }
        }
        return value;
    }

    private static byte[] EncodeFramePng(byte[] bgr, CancellationToken ct)
    {
        var info = new SKImageInfo(FrameWidth, FrameHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        var pixels = bitmap.GetPixelSpan();
        for (int y = 0; y < FrameHeight; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            int srcRow = y * FrameWidth * 3;
            int dstRow = y * bitmap.RowBytes;
            for (int x = 0; x < FrameWidth; x++)
            {
                int s = srcRow + x * 3;
                int d = dstRow + x * 4;
                pixels[d] = bgr[s + 2];
                pixels[d + 1] = bgr[s + 1];
                pixels[d + 2] = bgr[s];
                pixels[d + 3] = 255;
            }
        }
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(SKEncodedImageFormat.Png, 100);
        Require(data is not null, "Failed to encode GAN frame.");
        return data!.ToArray();
    }
}
