namespace GalForge.Engines.Classic;

public sealed class BgiCbgImageEncoder() : ImageEncoderBase(
    "image.bgi",
    "BGI / CompressedBG",
    "BGI / Ethornell",
    ".cbg",
    [".cbg", ".bgi"],
    supportsCompression: true,
    supportsMultiFrame: false,
    ["cbg1", "raw", "raw-delta"])
{
    private const uint DefaultSeed = 0x12345678u;

    protected override byte[] EncodeCore(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        string? variant,
        OperationContext context)
    {
        var frame = frames[0];
        var ct = context.CancellationToken;
        int w = frame.Width, h = frame.Height;
        Require(w <= ushort.MaxValue && h <= ushort.MaxValue,
            $"BGI dimensions {w}x{h} exceed 65535.");

        int channels = HasTransparency(frame) ? 4 : 3;
        int stride = checked(w * channels);
        var raw = new byte[checked(stride * h)];
        var srcPixels = frame.Pixels;
        int srcStride = frame.Stride;

        for (int y = 0; y < h; y++)
        {
            if ((y & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            int srcRow = y * srcStride;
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

        if (variant == "raw-delta")
            return EncodeRaw(w, h, channels, raw, delta: true, ct);

        if (variant == "raw" || (variant is null && !options.Compress))
            return EncodeRaw(w, h, channels, raw, delta: false, ct);

        return EncodeCbgV1(w, h, channels, stride, raw, ct);
    }

    private static byte[] EncodeRaw(int w, int h, int channels, byte[] raw, bool delta, CancellationToken ct)
    {
        byte[] output = new byte[checked(16 + raw.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(2), (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4), (ushort)(channels * 8));
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), delta ? (ushort)1 : (ushort)0);
        // Bytes 8..15 stay 0.

        if (!delta)
        {
            raw.CopyTo(output.AsSpan(16));
            return output;
        }

        int dst = 16;
        for (int k = 0; k < channels; k++)
        {
            ct.ThrowIfCancellationRequested();
            byte prev = 0;
            for (int y = 0; y < h; y++)
            {
                bool even = (y & 1) == 0;
                int rowBase = y * w;
                for (int x = 0; x < w; x++)
                {
                    int col = even ? x : w - x - 1;
                    byte cur = raw[(rowBase + col) * channels + k];
                    output[dst++] = unchecked((byte)(cur - prev));
                    prev = cur;
                }
            }
        }

        return output;
    }

    private static byte[] EncodeCbgV1(int w, int h, int channels, int stride, byte[] raw, CancellationToken ct)
    {
        var residual = new byte[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            bool hasLeft = i % stride >= channels;
            bool hasUp = i >= stride;
            int left = hasLeft ? raw[i - channels] : 0;
            int up = hasUp ? raw[i - stride] : 0;
            int pred = (left + up) >> (hasUp && hasLeft ? 1 : 0);
            residual[i] = unchecked((byte)(raw[i] - pred));
        }

        // Alternating literal / zero-run LEB128 (always starts in literal mode).
        var runs = new MemoryStream(raw.Length + 16);
        int pos = 0;
        bool literal = true;
        while (pos < residual.Length)
        {
            if ((pos & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            if (literal)
            {
                int start = pos;
                while (pos < residual.Length && residual[pos] != 0)
                    pos++;
                int len = pos - start;
                WriteVarInt(runs, len);
                if (len > 0)
                    runs.Write(residual, start, len);
            }
            else
            {
                int start = pos;
                while (pos < residual.Length && residual[pos] == 0)
                    pos++;
                WriteVarInt(runs, pos - start);
            }
            literal = !literal;
        }

        byte[] runBytes = runs.ToArray();
        var freq = new int[256];
        for (int i = 0; i < runBytes.Length; i++)
            freq[runBytes[i]]++;

        int distinct = 0;
        int soleByte = 0;
        for (int i = 0; i < 256; i++)
        {
            if (freq[i] != 0)
            {
                distinct++;
                soleByte = i;
            }
        }
        // Single-symbol guard: guarantee at least 2 leaves so every symbol has a >= 1-bit code.
        if (distinct == 1)
            freq[soleByte ^ 1] = 1;

        var queue = new PriorityQueue<int, (long Weight, int Id)>();
        var children = new List<(int Left, int Right)>(256);
        for (int i = 0; i < 256; i++)
        {
            if (freq[i] != 0)
                queue.Enqueue(i, (freq[i], i));
        }

        while (queue.Count > 1)
        {
            queue.TryDequeue(out int left, out var a);
            queue.TryDequeue(out int right, out var b);
            int id = 256 + children.Count;
            children.Add((left, right));
            queue.Enqueue(id, (a.Weight + b.Weight, id));
        }
        int root = queue.Dequeue();

        var codes = new byte[256][];
        var path = new List<byte>(32);
        BuildCodes(root, children, path, codes);

        long totalBits = 0;
        for (int i = 0; i < 256; i++)
        {
            if (codes[i] is { } code)
                totalBits += (long)freq[i] * code.Length;
        }
        // Subtract the dummy leaf bit when the single-symbol guard triggered.
        if (distinct == 1)
            totalBits -= codes[soleByte ^ 1]!.Length;

        int encodedLen = checked((int)((totalBits + 7) / 8));
        var encoded = new byte[encodedLen];
        long bitPos = 0;
        for (int i = 0; i < runBytes.Length; i++)
        {
            if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
            byte[] code = codes[runBytes[i]]!;
            for (int j = 0; j < code.Length; j++)
            {
                if (code[j] != 0)
                    encoded[bitPos >> 3] |= (byte)(128 >> (int)(bitPos & 7));
                bitPos++;
            }
        }

        var weightStream = new MemoryStream(512);
        for (int i = 0; i < 256; i++)
            WriteVarInt(weightStream, freq[i]);
        byte[] weights = weightStream.ToArray();

        byte sum = 0, xor = 0;
        uint state = DefaultSeed;
        for (int i = 0; i < weights.Length; i++)
        {
            byte plain = weights[i];
            sum += plain;
            xor ^= plain;
            uint product = state * 0x015a4e35u;
            state = product + 1;
            weights[i] = (byte)(plain + (byte)(product >> 16));
        }

        byte[] output = new byte[checked(48 + weights.Length + encoded.Length)];
        "CompressedBG___\0"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(16), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(18), (ushort)h);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(20), (uint)(channels * 8));
        // Bytes 24..31 stay 0.
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(32), (uint)runBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(36), DefaultSeed);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40), (uint)weights.Length);
        output[44] = sum;
        output[45] = xor;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(46), 1);
        weights.CopyTo(output.AsSpan(48));
        encoded.CopyTo(output.AsSpan(48 + weights.Length));
        return output;
    }

    private static void BuildCodes(int node, List<(int Left, int Right)> children, List<byte> path, byte[][] codes)
    {
        if (node < 256)
        {
            codes[node] = path.ToArray();
            return;
        }

        var (left, right) = children[node - 256];
        path.Add(0);
        BuildCodes(left, children, path, codes);
        path[^1] = 1;
        BuildCodes(right, children, path, codes);
        path.RemoveAt(path.Count - 1);
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        uint v = (uint)value;
        while (v >= 0x80u)
        {
            stream.WriteByte((byte)((v & 0x7Fu) | 0x80u));
            v >>= 7;
        }
        stream.WriteByte((byte)v);
    }
}
