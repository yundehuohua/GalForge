namespace GalForge.Engines.Classic;

public sealed class WipImageEncoder() : ImageEncoderBase(
    "image.advhd.wip",
    "WIP",
    "AdvHD / WillPlus",
    ".wip",
    [".wip"],
    supportsCompression: true,
    supportsMultiFrame: true,
    [])
{
    protected override byte[] EncodeCore(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        string? variant,
        OperationContext context)
    {
        var ct = context.CancellationToken;
        Require(frames.Count <= ushort.MaxValue, $"WIP frame count {frames.Count} exceeds 65535.");

        var compressed = new byte[frames.Count][];
        long payloadBytes = 0;

        for (int i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var frame = frames[i];
            int w = frame.Width, h = frame.Height;
            int plane = checked(w * h);
            var data = new byte[checked(plane * 3)];
            var srcPixels = frame.Pixels;
            int srcStride = frame.Stride;

            // Planar B, G, R matching WipImageDecoder.Frames.
            for (int y = 0; y < h; y++)
            {
                if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                int srcRow = y * srcStride;
                int rowBase = y * w;
                for (int x = 0; x < w; x++)
                {
                    int si = srcRow + x * 4;
                    int j = rowBase + x;
                    data[j] = srcPixels[si + 2];
                    data[plane + j] = srcPixels[si + 1];
                    data[2 * plane + j] = srcPixels[si];
                }
            }

            compressed[i] = CompressWip(data, options.Compress, ct);
            payloadBytes = checked(payloadBytes + compressed[i].LongLength);
        }

        long totalSize = checked(8L + 24L * frames.Count + payloadBytes);
        byte[] output = new byte[checked((int)totalSize)];
        "WIPF"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4), (ushort)frames.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), 24);

        int dataOffset = checked(8 + 24 * frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            int header = 8 + i * 24;
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(header), frame.Width);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(header + 4), frame.Height);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(header + 8), ResolveOffsetX(frame, options));
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(header + 12), ResolveOffsetY(frame, options));
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(header + 16), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(header + 20), (uint)compressed[i].Length);

            compressed[i].CopyTo(output.AsSpan(dataOffset));
            dataOffset += compressed[i].Length;
        }

        return output;
    }

    private static byte[] CompressWip(byte[] data, bool compress, CancellationToken ct)
    {
        var output = new MemoryStream(data.Length + data.Length / 8 + 16);
        var group = new byte[8 * 2 + 1];
        int pos = 0;

        if (!compress)
        {
            while (pos < data.Length)
            {
                if ((pos & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                int flags = 0;
                int groupLen = 1;
                for (int bit = 0; bit < 8 && pos < data.Length; bit++)
                {
                    flags |= 1 << bit;
                    group[groupLen++] = data[pos++];
                }
                group[0] = (byte)flags;
                output.Write(group, 0, groupLen);
            }
            return output.ToArray();
        }

        var window = new byte[4096];
        var head = new int[4096];
        var prev = new int[4096];
        Array.Fill(head, -1);
        Array.Fill(prev, -1);
        // WipImageDecoder writes byte dst into window[(dst + 1) & 4095].
        int wPos = 1;

        while (pos < data.Length)
        {
            if ((pos & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            int flags = 0;
            int groupLen = 1;

            for (int bit = 0; bit < 8 && pos < data.Length; bit++)
            {
                int bestLen = 1;
                int bestAddress = 0;
                int maxLen = Math.Min(17, data.Length - pos);

                if (maxLen >= 2)
                {
                    // Check distances 0 (oldest ring slot), 1 (RLE), and 2 (2-byte repeat).
                    for (int d = 0; d <= 2; d++)
                    {
                        int candAddr = (wPos - d) & 4095;
                        int len = MatchLength(window, candAddr, d, data, pos, maxLen);
                        if (len > bestLen && (len >= 3 || (len == 2 && bestLen < 2)))
                        {
                            bestLen = len;
                            bestAddress = candAddr;
                        }
                    }

                    if (maxLen >= 3 && bestLen < maxLen)
                    {
                        int h = Hash3(data[pos], data[pos + 1], data[pos + 2]);
                        int candStep = head[h];
                        int checks = 0;
                        while (candStep >= 1 && wPos - candStep < 4096 && checks++ < 64)
                        {
                            int candAddr = candStep & 4095;
                            int d = (wPos - candAddr) & 4095;
                            int len = MatchLength(window, candAddr, d, data, pos, maxLen);
                            if (len > bestLen)
                            {
                                bestLen = len;
                                bestAddress = candAddr;
                                if (bestLen == maxLen) break;
                            }
                            candStep = prev[candAddr];
                        }
                    }
                }

                if (bestLen >= 3)
                {
                    int token = ((bestAddress & 4095) << 4) | (bestLen - 2);
                    group[groupLen++] = (byte)(token >> 8);
                    group[groupLen++] = (byte)token;

                    for (int t = 0; t < bestLen; t++)
                        PushByte(data[pos + t], window, head, prev, ref wPos);
                    pos += bestLen;
                }
                else
                {
                    flags |= 1 << bit;
                    byte b = data[pos++];
                    group[groupLen++] = b;
                    PushByte(b, window, head, prev, ref wPos);
                }
            }

            group[0] = (byte)flags;
            output.Write(group, 0, groupLen);
        }

        return output.ToArray();
    }

    private static int MatchLength(byte[] window, int candAddr, int d, byte[] data, int pos, int maxLen)
    {
        int len = 0;
        while (len < maxLen)
        {
            byte expected = (d == 0 || len < d)
                ? window[(candAddr + len) & 4095]
                : data[pos + len - d];
            if (expected != data[pos + len]) break;
            len++;
        }
        return len;
    }

    private static void PushByte(byte b, byte[] window, int[] head, int[] prev, ref int wPos)
    {
        window[wPos & 4095] = b;
        wPos++;

        // Insert position (wPos - 3) once all 3 of its bytes are finalized in window (first byte lives at step 1).
        if (wPos >= 4)
        {
            int ins = wPos - 3;
            int i0 = ins & 4095;
            int h = Hash3(window[i0], window[(i0 + 1) & 4095], window[(i0 + 2) & 4095]);
            prev[i0] = head[h];
            head[h] = ins;
        }
    }

    private static int Hash3(byte b0, byte b1, byte b2) =>
        ((b0 << 5) ^ (b1 << 2) ^ b2 ^ (b1 >> 3)) & 4095;
}
