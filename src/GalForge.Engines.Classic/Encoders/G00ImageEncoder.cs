namespace GalForge.Engines.Classic;

public sealed class G00ImageEncoder() : ImageEncoderBase(
    "image.g00",
    "G00",
    "SiglusEngine",
    ".g00",
    [".g00"],
    supportsCompression: true,
    supportsMultiFrame: true,
    ["type0", "type2"])
{
    protected override byte[] EncodeCore(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        string? variant,
        OperationContext context)
    {
        var ct = context.CancellationToken;
        if (variant == "type0" && frames.Count > 1)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "G00 type0 supports only a single frame.");

        bool useType0 = variant == "type0" || (
            variant is null &&
            frames.Count == 1 &&
            !HasTransparency(frames[0]) &&
            ResolveOffsetX(frames[0], options) == 0 &&
            ResolveOffsetY(frames[0], options) == 0);

        return useType0
            ? EncodeType0(frames[0], options.Compress, ct)
            : EncodeType2(frames, options, context.Limits, ct);
    }

    private static byte[] EncodeType0(DecodedImage frame, bool compress, CancellationToken ct)
    {
        int w = frame.Width, h = frame.Height;
        Require(w <= ushort.MaxValue && h <= ushort.MaxValue, $"G00 dimensions {w}x{h} exceed 65535.");

        int pixelCount = checked(w * h);
        var data = new byte[checked(pixelCount * 3)];
        var srcPixels = frame.Pixels;
        int srcStride = frame.Stride;

        for (int y = 0; y < h; y++)
        {
            if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            int srcRow = y * srcStride;
            int dstRow = y * w * 3;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + x * 3;
                data[di] = srcPixels[si + 2];
                data[di + 1] = srcPixels[si + 1];
                data[di + 2] = srcPixels[si];
            }
        }

        byte[] packed = CompressG00(data, unit: 3, compress, ct);
        byte[] output = new byte[checked(13 + packed.Length)];
        output[0] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(1), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(3), (ushort)h);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(5), (uint)(packed.Length + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(9), (uint)data.Length);
        packed.CopyTo(output.AsSpan(13));
        return output;
    }

    private static byte[] EncodeType2(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        ResourceLimits limits,
        CancellationToken ct)
    {
        var (canvasW, canvasH) = ResolveCanvasSize(frames, options, limits);
        Require(canvasW <= ushort.MaxValue && canvasH <= ushort.MaxValue,
            $"G00 canvas dimensions {canvasW}x{canvasH} exceed 65535.");

        int count = frames.Count;
        int tableHeader = checked(4 + 8 * count);
        long unpackedLen = tableHeader;
        var cutLengths = new int[count];
        for (int i = 0; i < count; i++)
        {
            var f = frames[i];
            Require(f.Width <= ushort.MaxValue && f.Height <= ushort.MaxValue,
                $"G00 cut dimensions {f.Width}x{f.Height} exceed 65535.");
            cutLengths[i] = checked(116 + 92 + checked(f.Width * f.Height * 4));
            unpackedLen = checked(unpackedLen + cutLengths[i]);
        }

        var unpacked = new byte[Size(unpackedLen, limits.MaxMemoryCacheBytes)];
        BinaryPrimitives.WriteInt32LittleEndian(unpacked, count);

        int cutPos = tableHeader;
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var f = frames[i];
            int w = f.Width, h = f.Height;
            int dirEntry = 4 + 8 * i;
            BinaryPrimitives.WriteInt32LittleEndian(unpacked.AsSpan(dirEntry), cutPos);
            BinaryPrimitives.WriteInt32LittleEndian(unpacked.AsSpan(dirEntry + 4), cutLengths[i]);

            // Cut header (116 bytes)
            unpacked[cutPos] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(unpacked.AsSpan(cutPos + 2), 1); // 1 chip
            BinaryPrimitives.WriteInt32LittleEndian(unpacked.AsSpan(cutPos + 28), w);
            BinaryPrimitives.WriteInt32LittleEndian(unpacked.AsSpan(cutPos + 32), h);

            // Chip header (92 bytes)
            int chip = cutPos + 116;
            BinaryPrimitives.WriteUInt16LittleEndian(unpacked.AsSpan(chip + 6), (ushort)w);
            BinaryPrimitives.WriteUInt16LittleEndian(unpacked.AsSpan(chip + 8), (ushort)h);

            // Top-down BGRA pixels
            int dst = chip + 92;
            var srcPixels = f.Pixels;
            int srcStride = f.Stride;
            for (int y = 0; y < h; y++)
            {
                if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                int srcRow = y * srcStride;
                for (int x = 0; x < w; x++)
                {
                    int si = srcRow + x * 4;
                    unpacked[dst++] = srcPixels[si + 2];
                    unpacked[dst++] = srcPixels[si + 1];
                    unpacked[dst++] = srcPixels[si];
                    unpacked[dst++] = srcPixels[si + 3];
                }
            }

            cutPos += cutLengths[i];
        }

        byte[] packed = CompressG00(unpacked, unit: 1, options.Compress, ct);
        int regionTableSize = checked(24 * count);
        int headerSize = checked(9 + regionTableSize);
        byte[] output = new byte[checked(headerSize + 8 + packed.Length)];
        output[0] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(1), (ushort)canvasW);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(3), (ushort)canvasH);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(5), (uint)count);

        for (int i = 0; i < count; i++)
        {
            var f = frames[i];
            int ox = ResolveOffsetX(f, options);
            int oy = ResolveOffsetY(f, options);
            int record = 9 + i * 24;
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(record), ox);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(record + 4), oy);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(record + 8), checked(ox + f.Width - 1));
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(record + 12), checked(oy + f.Height - 1));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(headerSize), (uint)(packed.Length + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(headerSize + 4), (uint)unpacked.Length);
        packed.CopyTo(output.AsSpan(headerSize + 8));
        return output;
    }

    private static byte[] CompressG00(byte[] data, int unit, bool compress, CancellationToken ct)
    {
        int totalUnits = data.Length / unit;
        int minRun = unit == 3 ? 1 : 2;
        int maxRun = minRun + 15;
        int minUseful = unit == 3 ? 1 : 3;

        var output = new MemoryStream(data.Length + totalUnits / 8 + 16);
        var group = new byte[1 + 8 * Math.Max(2, unit)];
        int pos = 0;

        if (!compress)
        {
            while (pos < totalUnits)
            {
                if ((pos & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                int flags = 0;
                int groupLen = 1;
                for (int bit = 0; bit < 8 && pos < totalUnits; bit++)
                {
                    flags |= 1 << bit;
                    Buffer.BlockCopy(data, pos * unit, group, groupLen, unit);
                    groupLen += unit;
                    pos++;
                }
                group[0] = (byte)flags;
                output.Write(group, 0, groupLen);
            }
            return output.ToArray();
        }

        var head = new int[4096];
        var prev = new int[4096];
        Array.Fill(head, -1);
        Array.Fill(prev, -1);

        while (pos < totalUnits)
        {
            if ((pos & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            int flags = 0;
            int groupLen = 1;

            for (int bit = 0; bit < 8 && pos < totalUnits; bit++)
            {
                int bestLen = 0;
                int bestBack = 0;
                int maxUnits = Math.Min(maxRun, totalUnits - pos);

                if (pos > 0 && maxUnits >= minUseful)
                {
                    // Check back=1 (RLE) and back=2 directly for overlapping runs.
                    int maxDirect = Math.Min(2, pos);
                    for (int back = 1; back <= maxDirect; back++)
                    {
                        int len = MatchUnits(data, pos, back, unit, maxUnits);
                        if (len >= minUseful && len > bestLen)
                        {
                            bestLen = len;
                            bestBack = back;
                        }
                    }

                    if (bestLen < maxUnits)
                    {
                        int h = HashUnit(data, pos, totalUnits, unit);
                        int cand = head[h];
                        int checks = 0;
                        while (cand >= 0 && pos - cand <= 4095 && checks++ < 64)
                        {
                            int back = pos - cand;
                            int len = MatchUnits(data, pos, back, unit, maxUnits);
                            if (len >= minUseful && len > bestLen)
                            {
                                bestLen = len;
                                bestBack = back;
                                if (bestLen == maxUnits) break;
                            }
                            cand = prev[cand & 4095];
                        }
                    }
                }

                if (bestLen >= minUseful)
                {
                    int word = (bestBack << 4) | (bestLen - minRun);
                    group[groupLen++] = (byte)word;
                    group[groupLen++] = (byte)(word >> 8);
                    for (int t = 0; t < bestLen; t++)
                    {
                        InsertUnit(data, pos + t, totalUnits, unit, head, prev);
                    }
                    pos += bestLen;
                }
                else
                {
                    flags |= 1 << bit;
                    Buffer.BlockCopy(data, pos * unit, group, groupLen, unit);
                    groupLen += unit;
                    InsertUnit(data, pos, totalUnits, unit, head, prev);
                    pos++;
                }
            }

            group[0] = (byte)flags;
            output.Write(group, 0, groupLen);
        }

        return output.ToArray();
    }

    private static int MatchUnits(byte[] data, int pos, int back, int unit, int maxUnits)
    {
        int dstBase = pos * unit;
        int srcBase = (pos - back) * unit;
        int maxBytes = maxUnits * unit;
        int matched = 0;
        while (matched < maxBytes && data[dstBase + matched] == data[srcBase + matched])
            matched++;
        return matched / unit;
    }

    private static void InsertUnit(byte[] data, int pos, int totalUnits, int unit, int[] head, int[] prev)
    {
        int h = HashUnit(data, pos, totalUnits, unit);
        int slot = pos & 4095;
        prev[slot] = head[h];
        head[h] = pos;
    }

    private static int HashUnit(byte[] data, int pos, int totalUnits, int unit)
    {
        int off = pos * unit;
        if (unit == 3)
            return ((data[off] << 5) ^ (data[off + 1] << 2) ^ data[off + 2] ^ (data[off + 1] >> 3)) & 4095;
        byte b0 = data[off];
        byte b1 = pos + 1 < totalUnits ? data[off + 1] : (byte)0;
        byte b2 = pos + 2 < totalUnits ? data[off + 2] : (byte)0;
        return ((b0 << 5) ^ (b1 << 2) ^ b2 ^ (b1 >> 3)) & 4095;
    }
}
