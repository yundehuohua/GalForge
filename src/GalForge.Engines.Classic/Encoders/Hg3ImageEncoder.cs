namespace GalForge.Engines.Classic;

public sealed class Hg3ImageEncoder() : ImageEncoderBase(
    "image.catsystem2.hg3",
    "HG-3",
    "CatSystem2",
    ".hg3",
    [".hg3"],
    supportsCompression: true,
    supportsMultiFrame: true,
    ["std", "png"])
{
    protected override byte[] EncodeCore(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        string? variant,
        OperationContext context)
    {
        var ct = context.CancellationToken;
        bool usePng = variant == "png";
        var (defaultCw, defaultCh) = ResolveCanvasSize(frames, options, context.Limits);

        using var output = new MemoryStream();
        output.Write("HG-3"u8);
        WriteU32(output, 12);
        WriteU32(output, 0x300);

        for (int fIdx = 0; fIdx < frames.Count; fIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var frame = frames[fIdx];
            int w = frame.Width, h = frame.Height;
            int offsetX = ResolveOffsetX(frame, options);
            int offsetY = ResolveOffsetY(frame, options);
            int cw = options.CanvasWidth ?? frame.CanvasWidth ?? defaultCw;
            int ch = options.CanvasHeight ?? frame.CanvasHeight ?? defaultCh;
            Pixels(cw, ch, context.Limits);
            int channels = HasTransparency(frame) ? 4 : 3;
            int depth = channels * 8;

            byte[] imgTag = usePng
                ? BuildPngTag(frame, ct)
                : BuildSliceTag(frame, channels, options.Compress, ct);

            const uint stdTagTotal = 16 + 40;
            uint frameSize = checked(8u + stdTagTotal + (uint)imgTag.Length);
            uint next = fIdx < frames.Count - 1 ? frameSize : 0u;

            // Frame header
            WriteU32(output, next);
            WriteU32(output, (uint)fIdx);

            // stdinfo\0 tag (16B header + 40B payload)
            output.Write("stdinfo\0"u8);
            WriteU32(output, stdTagTotal);
            WriteU32(output, 40);
            WriteI32(output, w);
            WriteI32(output, h);
            WriteI32(output, depth);
            WriteI32(output, offsetX);
            WriteI32(output, offsetY);
            WriteI32(output, cw);
            WriteI32(output, ch);
            WriteI32(output, 0);
            WriteI32(output, 0);
            WriteI32(output, 0);

            output.Write(imgTag);
        }

        return output.ToArray();
    }

    private static byte[] BuildPngTag(DecodedImage frame, CancellationToken ct)
    {
        byte[] png = EncodePng(frame, premultiply: false, ct);
        byte[] tag = new byte[checked(16 + png.Length)];
        "img_png\0"u8.CopyTo(tag);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.AsSpan(12), (uint)png.Length);
        png.CopyTo(tag.AsSpan(16));
        return tag;
    }

    private static byte[] BuildSliceTag(DecodedImage frame, int channels, bool compress, CancellationToken ct)
    {
        int w = frame.Width, h = frame.Height;
        int stride = checked((w * channels + 3) & ~3);
        int size = checked(stride * h);
        int planeSize = size / 4;
        var srcPixels = frame.Pixels;
        int srcStride = frame.Stride;

        // Bottom-up 4-byte-aligned BGR/BGRA buffer.
        var raw = new byte[size];
        for (int y = 0; y < h; y++)
        {
            if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            int srcRow = (h - 1 - y) * srcStride;
            int dstRow = y * stride;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + x * channels;
                raw[di] = srcPixels[si + 2];
                raw[di + 1] = srcPixels[si + 1];
                raw[di + 2] = srcPixels[si];
                if (channels == 4)
                    raw[di + 3] = srcPixels[si + 3];
            }
        }

        // Residual -> 8-bit zigzag -> 4 planes of 2-bit slices (exact inverse of Hg3ImageDecoder.Slice).
        var planes = new byte[size];
        for (int i = 0; i < size; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            int prev = i >= stride ? raw[i - stride] : i >= channels ? raw[i - channels] : 0;
            int d = unchecked((sbyte)(raw[i] - prev));
            int v = (d << 1) ^ (d >> 31);
            int planeIdx = i >> 2;
            int shift = 2 * (i & 3);
            for (int k = 0; k < 4; k++)
            {
                planes[k * planeSize + planeIdx] |= (byte)(((v >> (6 - 2 * k)) & 3) << shift);
            }
        }

        var literals = new MemoryStream(size / 2);
        var bitWriter = new LsbBitWriter();
        bool copy = planes[0] != 0;
        bitWriter.WriteBit(copy ? 1 : 0);
        bitWriter.WriteGammaHighFirst(size);

        int q = 0;
        while (q < size)
        {
            if ((q & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            int run = 0;
            if (copy)
            {
                while (q + run < size && planes[q + run] != 0)
                    run++;
                literals.Write(planes, q, run);
            }
            else
            {
                while (q + run < size && planes[q + run] == 0)
                    run++;
            }
            bitWriter.WriteGammaHighFirst(run);
            q += run;
            copy = !copy;
        }

        byte[] literalBytes = literals.ToArray();
        byte[] controlBytes = bitWriter.ToArray();
        byte[] packedLiterals = CompressZlib(literalBytes, compress);
        byte[] packedControl = CompressZlib(controlBytes, compress);

        int bodyLen = checked(24 + packedLiterals.Length + packedControl.Length);
        byte[] tag = new byte[checked(16 + bodyLen)];
        "img0000\0"u8.CopyTo(tag);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.AsSpan(12), (uint)bodyLen);

        var body = tag.AsSpan(16);
        BinaryPrimitives.WriteInt32LittleEndian(body, 0);
        BinaryPrimitives.WriteInt32LittleEndian(body[4..], h);
        BinaryPrimitives.WriteUInt32LittleEndian(body[8..], (uint)packedLiterals.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body[12..], (uint)literalBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body[16..], (uint)packedControl.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body[20..], (uint)controlBytes.Length);
        packedLiterals.CopyTo(body[24..]);
        packedControl.CopyTo(body[(24 + packedLiterals.Length)..]);
        return tag;
    }

    private static void WriteU32(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteI32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private sealed class LsbBitWriter
    {
        private readonly MemoryStream _bytes = new();
        private byte _current;
        private int _bitCount;

        public void WriteBit(int bit)
        {
            if ((bit & 1) != 0)
                _current |= (byte)(1 << _bitCount);
            if (++_bitCount == 8)
            {
                _bytes.WriteByte(_current);
                _current = 0;
                _bitCount = 0;
            }
        }

        public void WriteGammaHighFirst(int value)
        {
            Require(value >= 1, "Elias-Gamma value must be >= 1.");
            int bits = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)value);
            for (int i = 0; i < bits; i++)
                WriteBit(0);
            WriteBit(1);
            for (int i = bits - 1; i >= 0; i--)
                WriteBit((value >> i) & 1);
        }

        public byte[] ToArray()
        {
            if (_bitCount > 0)
            {
                _bytes.WriteByte(_current);
                _current = 0;
                _bitCount = 0;
            }
            return _bytes.ToArray();
        }
    }
}
