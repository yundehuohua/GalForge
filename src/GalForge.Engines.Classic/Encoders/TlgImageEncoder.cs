using System.Globalization;

namespace GalForge.Engines.Classic;

public sealed class TlgImageEncoder() : ImageEncoderBase(
    "image.tlg",
    "TLG",
    "Kirikiri",
    ".tlg",
    [".tlg"],
    supportsCompression: true,
    supportsMultiFrame: false,
    ["tlg5", "tlg0"])
{
    private const int BlockHeight = 4;

    protected override byte[] EncodeCore(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        string? variant,
        OperationContext context)
    {
        var frame = frames[0];
        var ct = context.CancellationToken;
        int w = frame.Width, h = frame.Height;
        int channels = HasTransparency(frame) ? 4 : 3;
        int blockCount = 1 + (h - 1) / BlockHeight;
        var blockSizes = new int[blockCount];
        var srcPixels = frame.Pixels;
        int srcStride = frame.Stride;

        byte[] window = new byte[4096];
        byte[] snapshotWindow = new byte[4096];
        int[] head = new int[4096];
        int[] prev = new int[4096];
        int[] snapshotHead = new int[4096];
        int[] snapshotPrev = new int[4096];
        Array.Fill(head, -1);
        Array.Fill(prev, -1);
        int cursor = 0;
        int seq = 0;

        using var blockStream = new MemoryStream();
        var planes = new byte[channels][];
        Span<byte> planeHeader = stackalloc byte[5];

        for (int b = 0, y = 0; y < h; b++, y += BlockHeight)
        {
            ct.ThrowIfCancellationRequested();
            int rows = Math.Min(BlockHeight, h - y);
            int count = checked(rows * w);
            for (int k = 0; k < channels; k++)
                planes[k] = new byte[count];

            // Invert TlgImageDecoder.Decode5: vertical delta -> horizontal delta -> green-correlated transform.
            for (int r = 0; r < rows; r++)
            {
                int py = y + r;
                int rowOffset = py * srcStride;
                int prevRowOffset = (py - 1) * srcStride;
                int prevVb = 0, prevVg = 0, prevVr = 0, prevVa = 0;
                int planeBase = r * w;

                for (int x = 0; x < w; x++)
                {
                    int pi = rowOffset + x * 4;
                    int pPrev = prevRowOffset + x * 4;
                    int vb = py > 0 ? (byte)(srcPixels[pi + 2] - srcPixels[pPrev + 2]) : srcPixels[pi + 2];
                    int vg = py > 0 ? (byte)(srcPixels[pi + 1] - srcPixels[pPrev + 1]) : srcPixels[pi + 1];
                    int vr = py > 0 ? (byte)(srcPixels[pi] - srcPixels[pPrev]) : srcPixels[pi];

                    int mb = (byte)(vb - prevVb);
                    int mg = (byte)(vg - prevVg);
                    int mr = (byte)(vr - prevVr);
                    prevVb = vb;
                    prevVg = vg;
                    prevVr = vr;

                    int idx = planeBase + x;
                    planes[1][idx] = (byte)mg;
                    planes[0][idx] = (byte)(mb - mg);
                    planes[2][idx] = (byte)(mr - mg);

                    if (channels == 4)
                    {
                        int va = py > 0 ? (byte)(srcPixels[pi + 3] - srcPixels[pPrev + 3]) : srcPixels[pi + 3];
                        int ma = (byte)(va - prevVa);
                        prevVa = va;
                        planes[3][idx] = (byte)ma;
                    }
                }
            }

            long blockStart = blockStream.Position;
            for (int k = 0; k < channels; k++)
            {
                ct.ThrowIfCancellationRequested();
                byte[] plane = planes[k];
                if (!options.Compress)
                {
                    planeHeader[0] = 1;
                    BinaryPrimitives.WriteUInt32LittleEndian(planeHeader[1..], (uint)plane.Length);
                    blockStream.Write(planeHeader);
                    blockStream.Write(plane);
                    continue;
                }

                // TlgImageDecoder.Decode5 does not advance window/cursor on mode=1 (raw),
                // so snapshot before compressing and roll back on fallback.
                Buffer.BlockCopy(window, 0, snapshotWindow, 0, 4096);
                Buffer.BlockCopy(head, 0, snapshotHead, 0, 4096 * sizeof(int));
                Buffer.BlockCopy(prev, 0, snapshotPrev, 0, 4096 * sizeof(int));
                int snapshotCursor = cursor;
                int snapshotSeq = seq;

                byte[] compressed = CompressSlide(plane, window, ref cursor, head, prev, ref seq, ct);
                if (compressed.Length < plane.Length)
                {
                    planeHeader[0] = 0;
                    BinaryPrimitives.WriteUInt32LittleEndian(planeHeader[1..], (uint)compressed.Length);
                    blockStream.Write(planeHeader);
                    blockStream.Write(compressed);
                }
                else
                {
                    Buffer.BlockCopy(snapshotWindow, 0, window, 0, 4096);
                    Buffer.BlockCopy(snapshotHead, 0, head, 0, 4096 * sizeof(int));
                    Buffer.BlockCopy(snapshotPrev, 0, prev, 0, 4096 * sizeof(int));
                    cursor = snapshotCursor;
                    seq = snapshotSeq;

                    planeHeader[0] = 1;
                    BinaryPrimitives.WriteUInt32LittleEndian(planeHeader[1..], (uint)plane.Length);
                    blockStream.Write(planeHeader);
                    blockStream.Write(plane);
                }
            }

            blockSizes[b] = checked((int)(blockStream.Position - blockStart));
        }

        byte[] raw5;
        using (var rawStream = new MemoryStream(checked(24 + blockCount * 4 + (int)blockStream.Length)))
        {
            rawStream.Write("TLG5.0\0raw\x1a"u8);
            rawStream.WriteByte((byte)channels);
            Span<byte> hdr = stackalloc byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(hdr, w);
            BinaryPrimitives.WriteInt32LittleEndian(hdr[4..], h);
            BinaryPrimitives.WriteInt32LittleEndian(hdr[8..], BlockHeight);
            rawStream.Write(hdr);
            Span<byte> sizeBuf = stackalloc byte[4];
            for (int b = 0; b < blockCount; b++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(sizeBuf, blockSizes[b]);
                rawStream.Write(sizeBuf);
            }
            blockStream.Position = 0;
            blockStream.CopyTo(rawStream);
            raw5 = rawStream.ToArray();
        }

        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in frame.Metadata)
        {
            if (!string.IsNullOrEmpty(key) && value is not null)
                tags[key] = value;
        }

        int offsetX = ResolveOffsetX(frame, options);
        int offsetY = ResolveOffsetY(frame, options);
        if (offsetX != 0 || options.OffsetX.HasValue)
        {
            tags["left"] = offsetX.ToString(CultureInfo.InvariantCulture);
            tags.Remove("offsetx");
        }
        if (offsetY != 0 || options.OffsetY.HasValue)
        {
            tags["top"] = offsetY.ToString(CultureInfo.InvariantCulture);
            tags.Remove("offsety");
        }

        byte[] output;
        if (variant == "tlg0" || offsetX != 0 || offsetY != 0 || tags.Count > 0)
        {
            byte[] tagBytes = EncodeTags(tags);
            int totalLen = checked(15 + raw5.Length + (tagBytes.Length > 0 ? 8 + tagBytes.Length : 0));
            output = new byte[totalLen];
            "TLG0.0\0sds\x1a"u8.CopyTo(output);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(11), (uint)raw5.Length);
            raw5.CopyTo(output.AsSpan(15));
            if (tagBytes.Length > 0)
            {
                int tagOffset = 15 + raw5.Length;
                "tags"u8.CopyTo(output.AsSpan(tagOffset));
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(tagOffset + 4), (uint)tagBytes.Length);
                tagBytes.CopyTo(output.AsSpan(tagOffset + 8));
            }
        }
        else
        {
            output = raw5;
        }

        if (TryGetXorKey(options.ExtraOptions, out byte xorKey))
        {
            for (int i = 0; i < output.Length; i++)
                output[i] ^= xorKey;
        }

        return output;
    }

    private static byte[] EncodeTags(Dictionary<string, string> tags)
    {
        if (tags.Count == 0) return [];
        using var ms = new MemoryStream();
        foreach (var key in tags.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            byte[] kb = Utf8.GetBytes(key);
            byte[] vb = Utf8.GetBytes(tags[key]);
            ms.Write(Encoding.ASCII.GetBytes(kb.Length.ToString(CultureInfo.InvariantCulture)));
            ms.WriteByte((byte)':');
            ms.Write(kb);
            ms.WriteByte((byte)'=');
            ms.Write(Encoding.ASCII.GetBytes(vb.Length.ToString(CultureInfo.InvariantCulture)));
            ms.WriteByte((byte)':');
            ms.Write(vb);
            ms.WriteByte((byte)',');
        }
        return ms.ToArray();
    }

    private static bool TryGetXorKey(IReadOnlyDictionary<string, string>? extra, out byte key)
    {
        key = 0;
        if (extra is null) return false;
        string? raw = null;
        foreach (var (k, v) in extra)
        {
            if (string.Equals(k, "tlg_xor_key", StringComparison.OrdinalIgnoreCase))
            {
                raw = v;
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        if (!byte.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out key))
            throw new InvalidDataException($"Invalid tlg_xor_key hex byte: '{raw}'.");
        return true;
    }

    private static byte[] CompressSlide(
        byte[] src,
        byte[] window,
        ref int cursor,
        int[] head,
        int[] prev,
        ref int seq,
        CancellationToken ct)
    {
        var output = new MemoryStream(src.Length);
        var group = new byte[8 * 3 + 1];
        int pos = 0;

        while (pos < src.Length)
        {
            if ((pos & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            int flags = 0;
            int groupLen = 1;

            for (int bit = 0; bit < 8 && pos < src.Length; bit++)
            {
                int bestLen = 2;
                int bestIndex = 0;
                int maxLen = Math.Min(273, src.Length - pos);

                if (maxLen >= 3)
                {
                    // Check d=0 (oldest ring slot), d=1 (RLE), and d=2 (2-byte repeat) directly.
                    for (int d = 0; d <= 2; d++)
                    {
                        int candIdx = (cursor - d) & 4095;
                        int len = MatchLength(window, cursor, candIdx, d, src, pos, maxLen);
                        if (len > bestLen)
                        {
                            bestLen = len;
                            bestIndex = candIdx;
                        }
                    }

                    if (bestLen < maxLen)
                    {
                        int h = Hash3(src[pos], src[pos + 1], src[pos + 2]);
                        int candStep = head[h];
                        int checks = 0;
                        while (candStep >= 0 && seq - candStep < 4096 && checks++ < 64)
                        {
                            int candIdx = candStep & 4095;
                            int d = (cursor - candIdx) & 4095;
                            int len = MatchLength(window, cursor, candIdx, d, src, pos, maxLen);
                            if (len > bestLen)
                            {
                                bestLen = len;
                                bestIndex = candIdx;
                                if (bestLen == maxLen) break;
                            }
                            candStep = prev[candIdx];
                        }
                    }
                }

                if (bestLen >= 3)
                {
                    flags |= 1 << bit;
                    int tokenLen = Math.Min(bestLen, 18);
                    int token = (bestIndex & 4095) | ((tokenLen - 3) << 12);
                    group[groupLen++] = (byte)token;
                    group[groupLen++] = (byte)(token >> 8);
                    if (bestLen >= 18)
                        group[groupLen++] = (byte)(bestLen - 18);

                    for (int t = 0; t < bestLen; t++)
                        PushByte(src[pos + t], window, ref cursor, head, prev, ref seq);
                    pos += bestLen;
                }
                else
                {
                    byte b = src[pos++];
                    group[groupLen++] = b;
                    PushByte(b, window, ref cursor, head, prev, ref seq);
                }
            }

            group[0] = (byte)flags;
            output.Write(group, 0, groupLen);
        }

        return output.ToArray();
    }

    private static int MatchLength(byte[] window, int cursor, int candIdx, int d, byte[] src, int pos, int maxLen)
    {
        int len = 0;
        while (len < maxLen)
        {
            byte expected = (d == 0 || len < d)
                ? window[(candIdx + len) & 4095]
                : src[pos + len - d];
            if (expected != src[pos + len]) break;
            len++;
        }
        return len;
    }

    private static void PushByte(byte b, byte[] window, ref int cursor, int[] head, int[] prev, ref int seq)
    {
        int slot = cursor & 4095;
        window[slot] = b;
        cursor = (cursor + 1) & 4095;
        seq++;

        // Insert position (seq - 3) once all 3 of its bytes are finalized in window.
        if (seq >= 3)
        {
            int ins = seq - 3;
            int i0 = ins & 4095;
            int h = Hash3(window[i0], window[(i0 + 1) & 4095], window[(i0 + 2) & 4095]);
            prev[i0] = head[h];
            head[h] = ins;
        }
    }

    private static int Hash3(byte b0, byte b1, byte b2) =>
        ((b0 << 5) ^ (b1 << 2) ^ b2 ^ (b1 >> 3)) & 4095;
}
