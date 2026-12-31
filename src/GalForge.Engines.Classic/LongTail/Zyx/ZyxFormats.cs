// Format references (MIT): GARbro-Mod ArcFormats/Zyx/ArcBDF.cs, ImageMTL.cs, ImageSPL.cs, ImageXMG.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class ZyxBdfArchive()
    : ClassicArchive("archive.zyx.bdf", "Zyx BDF", "Zyx", ".bdf")
{
    private sealed record BdfFrame(int Number, long Offset, long Size, int Width, int Height, bool Incremental);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x20) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        return TryReadFrames(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadFrames(s, c.Limits, c.CancellationToken, out var frames), "Invalid Zyx BDF archive.");
        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        var baseFrame = frames[0];
        var items = new List<Item>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            int targetIdx = i;
            items.Add(new Item($"{stem}#{frame.Number:D2}.png", frame.Offset, frame.Size, Decode: ctx =>
            {
                Pixels(baseFrame.Width, baseFrame.Height, ctx.Limits);
                int bgrLen = Size(checked((long)baseFrame.Width * baseFrame.Height * 3), ctx.Limits.MaxMemoryCacheBytes);
                byte[] pixels = new byte[bgrLen];
                if (!frame.Incremental)
                {
                    byte[] packed = Bytes(s, frame.Offset, frame.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    DecodeFrame(packed, pixels, incremental: false, ctx.CancellationToken);
                }
                else
                {
                    byte[] basePacked = Bytes(s, baseFrame.Offset, baseFrame.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                    DecodeFrame(basePacked, pixels, incremental: false, ctx.CancellationToken);
                    for (int k = 1; k <= targetIdx; k++)
                    {
                        var step = frames[k];
                        byte[] stepPacked = Bytes(s, step.Offset, step.Size, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
                        DecodeFrame(stepPacked, pixels, step.Incremental, ctx.CancellationToken);
                    }
                }
                byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(pixels, baseFrame.Width, baseFrame.Height);
                return Wave6Batch4Helper.EncodeRgbaPng(rgba, baseFrame.Width, baseFrame.Height, ctx.CancellationToken);
            }));
        }
        return items;
    }

    private static bool TryReadFrames(IBinarySource s, ResourceLimits l, CancellationToken ct, out List<BdfFrame> frames)
    {
        frames = [];
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > 100 || count > l.MaxEntryCount) return false;
        if (s.ReadInt32LE(4) != 0) return false;
        long indexBytes = (long)count * 0x1CL;
        long baseOff = 4L + indexBytes;
        if (indexBytes > l.MaxIndexBytes || baseOff >= s.Length) return false;

        byte[] table = Bytes(s, 4, indexBytes, l.MaxIndexBytes, ct);
        var list = new List<BdfFrame>(count);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int p = i * 0x1C;
            long off = baseOff + U32(table, p);
            long size = U32(table, p + 4);
            bool inc = I32(table, p + 8) != 0;
            int w = I32(table, p + 0x14);
            int h = I32(table, p + 0x18);
            if (size == 0) continue;
            if (size < 4 || w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension)
                return false;
            if ((long)w * h * 4 > l.MaxDecodedImageBytes || off + size > s.Length)
                return false;
            if (list.Count > 0 && inc && (w != list[0].Width || h != list[0].Height))
                return false;
            list.Add(new BdfFrame(i, off, size, w, h, inc));
        }
        if (list.Count == 0 || list[0].Incremental) return false;
        frames = list;
        return true;
    }

    private static void DecodeFrame(ReadOnlySpan<byte> input, byte[] output, bool incremental, CancellationToken ct)
    {
        int v2 = incremental ? 6 : 4;
        int src = 0;
        int dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            int cmd = input[src++];
            switch (cmd)
            {
                case 0:
                {
                    Require(src < input.Length && dst >= 3, "Invalid BDF repeat command.");
                    int count = input[src++];
                    int back = dst - 3;
                    Require(dst + count * 3 <= output.Length, "BDF repeat overflow.");
                    for (int i = 0; i < count; i++)
                    {
                        output[dst++] = output[back];
                        output[dst++] = output[back + 1];
                        output[dst++] = output[back + 2];
                    }
                    break;
                }
                case 1:
                {
                    Require(src + 2 <= input.Length, "Truncated BDF short copy.");
                    int count = 3 * input[src++];
                    int offset = 3 * input[src++];
                    Require(offset > 0 && dst >= offset && dst + count <= output.Length, "Invalid BDF short copy.");
                    Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                    dst += count;
                    break;
                }
                case 2:
                {
                    Require(src + 3 <= input.Length, "Truncated BDF long copy.");
                    int count = 3 * input[src++];
                    int offset = 3 * U16(input, src);
                    src += 2;
                    Require(offset > 0 && dst >= offset && dst + count <= output.Length, "Invalid BDF long copy.");
                    Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                    dst += count;
                    break;
                }
                case 3:
                {
                    Require(src < input.Length, "Truncated BDF short pixel.");
                    int offset = 3 * input[src++];
                    Require(offset > 0 && dst >= offset && dst + 3 <= output.Length, "Invalid BDF short pixel.");
                    output[dst] = output[dst - offset];
                    output[dst + 1] = output[dst - offset + 1];
                    output[dst + 2] = output[dst - offset + 2];
                    dst += 3;
                    break;
                }
                case 4:
                {
                    Require(src + 2 <= input.Length, "Truncated BDF long pixel.");
                    int offset = 3 * U16(input, src);
                    src += 2;
                    Require(offset > 0 && dst >= offset && dst + 3 <= output.Length, "Invalid BDF long pixel.");
                    output[dst] = output[dst - offset];
                    output[dst + 1] = output[dst - offset + 1];
                    output[dst + 2] = output[dst - offset + 2];
                    dst += 3;
                    break;
                }
                default:
                    if (v2 < 5 || cmd > 6)
                    {
                        int count = (cmd - v2) * 3;
                        Require(count >= 0 && src + count <= input.Length && dst + count <= output.Length,
                            "Invalid BDF literal run.");
                        input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                        src += count;
                        dst += count;
                    }
                    else if (cmd == 5)
                    {
                        Require(src < input.Length, "Truncated BDF skip byte.");
                        int count = input[src++];
                        Require(dst + count * 3 <= output.Length, "BDF skip overflow.");
                        dst += count * 3;
                    }
                    else
                    {
                        Require(src + 2 <= input.Length, "Truncated BDF skip word.");
                        int count = U16(input, src);
                        src += 2;
                        Require(dst + count * 3 <= output.Length, "BDF skip overflow.");
                        dst += count * 3;
                    }
                    break;
            }
        }
    }
}

internal sealed class ZyxMtlImage()
    : ClassicImage("image.zyx.mtl", "Zyx MTL Image", "Zyx", ".mtl")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("METAL"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x2C || !Magic(s, "METAL"u8))
            return false;
        if (s.ReadInt32LE(0x10) != 0x28 || s.ReadUInt8(0x15) == 0)
            return false;
        uint w = s.ReadUInt32LE(0x20);
        uint h = s.ReadUInt32LE(0x24);
        int nameLen = s.ReadInt32LE(0x28);
        if (w == 0 || h == 0 || w > (uint)l.MaxImageDimension || h > (uint)l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        if (nameLen <= 0 || nameLen > 4096) return false;
        long metaPos = 0x2CL + nameLen;
        if (metaPos + 8 > s.Length) return false;
        if (s.ReadInt32LE(metaPos) != 0x0C) return false;
        int frameCount = s.ReadInt32LE(metaPos + 4);
        if (frameCount <= 0 || frameCount > l.MaxEntryCount) return false;
        long dataPos = metaPos + 8 + (long)frameCount * 0x18L;
        return dataPos < s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = Size(s.ReadUInt32LE(0x20), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x24), c.Limits.MaxImageDimension);
        int rgbaLen = Pixels(w, h, c.Limits);
        int nameLen = Size(s.ReadInt32LE(0x28), 4096);
        long metaPos = checked(0x2CL + nameLen);
        Bounds(metaPos, 8, s.Length);
        Require(s.ReadInt32LE(metaPos) == 0x0C, "Invalid MTL frame section tag.");
        int frameCount = Size(s.ReadInt32LE(metaPos + 4), c.Limits.MaxEntryCount);
        long dataPos = checked(metaPos + 8L + (long)frameCount * 0x18L);
        Bounds(dataPos, 1, s.Length);

        byte[] input = Bytes(s, dataPos, s.Length - dataPos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] output = new byte[rgbaLen];
        int stride = checked(w * 4);
        int[] offsets = [4, stride, stride + 4, stride - 4];

        int src = 0;
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated MTL image stream.");
            byte ctl = input[src++];
            int count;
            if ((ctl & 0x80) == 0)
            {
                count = (ctl & 0x7F) + 1;
                Require(dst + count * 4 <= output.Length && src + count * 3 <= input.Length,
                    "MTL literal run out of bounds.");
                for (int i = 0; i < count; i++)
                {
                    int dp = dst + i * 4;
                    output[dp] = input[src++];
                    output[dp + 1] = input[src++];
                    output[dp + 2] = input[src++];
                }
            }
            else if ((ctl & 0xC0) == 0x80)
            {
                count = (ctl & 0x3F) + 1;
                Require(dst + count * 4 <= output.Length, "MTL skip run out of bounds.");
            }
            else if ((ctl & 0xE0) == 0xC0)
            {
                count = (ctl & 0x1F) + 1;
                Require(src + 3 <= input.Length && dst + (count + 1) * 4 <= output.Length,
                    "MTL fill run out of bounds.");
                output[dst] = input[src++];
                output[dst + 1] = input[src++];
                output[dst + 2] = input[src++];
                Wave7Batch1Helper.CopyOverlapped(output, dst, dst + 4, count * 4);
                count++;
            }
            else if ((ctl & 0xF0) == 0xE0)
            {
                count = 1;
                int offset = offsets[ctl & 3];
                Require(dst >= offset && dst + 4 <= output.Length, "MTL back-pixel offset out of bounds.");
                Buffer.BlockCopy(output, dst - offset, output, dst, 4);
            }
            else
            {
                int offset;
                if ((ctl & 1) != 0)
                {
                    Require(src + 2 <= input.Length, "Truncated MTL back-ref offset.");
                    offset = U16(input, src);
                    src += 2;
                }
                else
                {
                    Require(src < input.Length, "Truncated MTL back-ref offset.");
                    offset = input[src++];
                }
                count = 0;
                if ((ctl & 8) != 0)
                {
                    if ((ctl & 2) != 0)
                    {
                        Require(src + 2 <= input.Length, "Truncated MTL back-ref count.");
                        count = U16(input, src);
                        src += 2;
                    }
                    else
                    {
                        Require(src < input.Length, "Truncated MTL back-ref count.");
                        count = input[src++];
                    }
                }
                offset++;
                count++;
                Require(dst >= offset * 4 && dst + count * 4 <= output.Length, "MTL back-ref out of bounds.");
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset * 4, dst, count * 4);
            }
            dst += count * 4;
        }

        for (int i = 0; i < output.Length; i += 4)
        {
            (output[i], output[i + 2]) = (output[i + 2], output[i]);
            output[i + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, output)]));
    }
}

internal sealed class ZyxSplImage()
    : ClassicImage("image.zyx.spl", "Zyx SPL Image", "Zyx", ".spl")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 6) ||
            Magic(s, "SFP\0"u8) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        return TryParseHeader(s, l, out _, out _, out _);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(TryParseHeader(s, c.Limits, out int w, out int h, out long dataPos), "Invalid Zyx SPL header.");
        int rgbaLen = Pixels(w, h, c.Limits);
        int bgrLen = Size(checked((long)w * h * 3), c.Limits.MaxMemoryCacheBytes);
        byte[] input = Bytes(s, dataPos, s.Length - dataPos, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] output = new byte[bgrLen];

        int src = 0;
        int dst = 0;
        while (dst < output.Length && src < input.Length)
        {
            if ((dst & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int b = input[src++];
            switch (b)
            {
                case 0:
                {
                    Require(src < input.Length && dst >= 3, "Invalid SPL repeat command.");
                    int count = input[src++];
                    Require(dst + count * 3 <= output.Length, "SPL repeat overflow.");
                    byte p0 = output[dst - 3], p1 = output[dst - 2], p2 = output[dst - 1];
                    for (int i = 0; i < count; i++)
                    {
                        output[dst++] = p0;
                        output[dst++] = p1;
                        output[dst++] = p2;
                    }
                    break;
                }
                case 1:
                {
                    Require(src + 2 <= input.Length, "Truncated SPL short copy.");
                    int count = 3 * input[src++];
                    int offset = 3 * input[src++];
                    Require(offset > 0 && dst >= offset && dst + count <= output.Length, "Invalid SPL short copy.");
                    Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                    dst += count;
                    break;
                }
                case 2:
                {
                    Require(src + 3 <= input.Length, "Truncated SPL long copy.");
                    int count = 3 * input[src++];
                    int offset = 3 * U16(input, src);
                    src += 2;
                    Require(offset > 0 && dst >= offset && dst + count <= output.Length, "Invalid SPL long copy.");
                    Wave7Batch1Helper.CopyOverlapped(output, dst - offset, dst, count);
                    dst += count;
                    break;
                }
                case 3:
                {
                    Require(src < input.Length, "Truncated SPL short pixel.");
                    int offset = 3 * input[src++];
                    Require(offset > 0 && dst >= offset && dst + 3 <= output.Length, "Invalid SPL short pixel.");
                    output[dst] = output[dst - offset];
                    output[dst + 1] = output[dst - offset + 1];
                    output[dst + 2] = output[dst - offset + 2];
                    dst += 3;
                    break;
                }
                case 4:
                {
                    Require(src + 2 <= input.Length, "Truncated SPL long pixel.");
                    int offset = 3 * U16(input, src);
                    src += 2;
                    Require(offset > 0 && dst >= offset && dst + 3 <= output.Length, "Invalid SPL long pixel.");
                    output[dst] = output[dst - offset];
                    output[dst + 1] = output[dst - offset + 1];
                    output[dst + 2] = output[dst - offset + 2];
                    dst += 3;
                    break;
                }
                default:
                {
                    int count = 3 * (b - 4);
                    Require(src + count <= input.Length && dst + count <= output.Length, "Invalid SPL literal run.");
                    input.AsSpan(src, count).CopyTo(output.AsSpan(dst, count));
                    src += count;
                    dst += count;
                    break;
                }
            }
        }
        Require(dst == output.Length && rgbaLen == w * h * 4, "Truncated SPL image output.");
        byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(output, w, h);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static bool TryParseHeader(IBinarySource s, ResourceLimits l, out int w, out int h, out long dataPos)
    {
        w = h = 0;
        dataPos = 0;
        if (s.Length < 6 || l.MaxProbeBytes < 6) return false;
        int count = s.ReadInt16LE(0);
        if (count < 0 || count > 0x100) return false;
        long headerLen = 2L + count * 8L + 4L;
        if (headerLen > l.MaxProbeBytes || headerLen >= s.Length) return false;

        byte[] hdr = s.ReadBytesAt(0, (int)headerLen);
        int dimPos = 2 + count * 8;
        w = (short)U16(hdr, dimPos);
        h = (short)U16(hdr, dimPos + 2);
        if (w <= 0 || h <= 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4 > l.MaxDecodedImageBytes) return false;
        for (int i = 0; i < count; i++)
        {
            int p = 2 + i * 8;
            int left = (short)U16(hdr, p);
            int top = (short)U16(hdr, p + 2);
            int right = (short)U16(hdr, p + 4);
            int bottom = (short)U16(hdr, p + 6);
            if (left < 0 || top < 0 || right <= left || bottom <= top || right > w || bottom > h)
                return false;
        }
        dataPos = headerLen;
        return dataPos < s.Length && s.ReadUInt8(dataPos) > 4;
    }
}

internal sealed class ZyxXmgImage()
    : ClassicImage("image.zyx.xmg", "Zyx XMG Image", "Zyx", ".xmg")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 12 + 0x300 + 1) ||
            Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        byte[] hdr = s.ReadBytesAt(0, 12);
        Decrypt(hdr, 0);
        if (hdr[2] != 0 || hdr[3] != 0) return false;
        int w = (short)U16(hdr, 4);
        int h = (short)U16(hdr, 6);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 12, 12);
        byte key = Decrypt(hdr, 0);
        Require(hdr[2] == 0 && hdr[3] == 0, "Invalid XMG header.");
        int w = (short)U16(hdr, 4);
        int h = (short)U16(hdr, 6);
        int rgbaLen = Pixels(w, h, c.Limits);

        byte[] palRaw = Bytes(s, 12, 0x300, 0x300);
        Decrypt(palRaw, key);
        byte[] stream = Bytes(s, 12 + 0x300, s.Length - (12 + 0x300), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] pixels = new byte[Size(checked((long)w * h), c.Limits.MaxMemoryCacheBytes)];

        int src = 0;
        int dst = 0;
        for (int y = 0; y < h; y++)
        {
            if ((y & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            int x = 0;
            while (x < w)
            {
                Require(src < stream.Length, "Truncated XMG pixel stream.");
                byte ctl = stream[src++];
                int count;
                if ((ctl & 0xC0) != 0)
                {
                    if ((ctl & 0x80) != 0)
                    {
                        Require(src < stream.Length, "Truncated XMG back-reference.");
                        int offset = -(((ctl << 8) | stream[src++]) & 0xFFF) - 1;
                        count = (ctl & 0x70) >> 4;
                        if (count != 0)
                        {
                            count += 2;
                        }
                        else
                        {
                            Require(src < stream.Length, "Truncated XMG back-ref length.");
                            count = stream[src++] + 10;
                        }
                        Require(x + count <= w && dst + offset >= 0 && dst + count <= pixels.Length,
                            "Invalid XMG back-reference.");
                        Wave7Batch1Helper.CopyOverlapped(pixels, dst + offset, dst, count);
                    }
                    else
                    {
                        count = ctl & 0x3F;
                        if (count == 0)
                        {
                            Require(src < stream.Length, "Truncated XMG repeat length.");
                            count = 64 + stream[src++];
                        }
                        count++;
                        Require(dst > 0 && x + count <= w && dst + count <= pixels.Length,
                            "Invalid XMG repeat run.");
                        byte p = pixels[dst - 1];
                        pixels.AsSpan(dst, count).Fill(p);
                    }
                }
                else
                {
                    count = ctl & 0x3F;
                    if (count == 0)
                    {
                        Require(src < stream.Length, "Truncated XMG literal length.");
                        count = 64 + stream[src++];
                    }
                    Require(x + count <= w && src + count <= stream.Length && dst + count <= pixels.Length,
                        "Invalid XMG literal run.");
                    stream.AsSpan(src, count).CopyTo(pixels.AsSpan(dst, count));
                    src += count;
                }
                x += count;
                dst += count;
            }
        }

        // XMG palette order is B, R, G.
        byte[] rgba = new byte[rgbaLen];
        for (int i = 0; i < pixels.Length; i++)
        {
            int p = pixels[i] * 3;
            int d = i * 4;
            rgba[d] = palRaw[p + 1];
            rgba[d + 1] = palRaw[p + 2];
            rgba[d + 2] = palRaw[p];
            rgba[d + 3] = 255;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static byte Decrypt(byte[] data, byte key)
    {
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((data[i] - key) ^ 0xF3);
            key = unchecked((byte)(key + 7));
        }
        return key;
    }
}
