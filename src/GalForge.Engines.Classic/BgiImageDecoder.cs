namespace GalForge.Engines.Classic;

public sealed class BgiImageDecoder() : ClassicImage("image.bgi", "BGI bitmap", "BGI / Ethornell", ".bgi", ".bg", ".cbg")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (Magic(s, "CompressedBG___\0"u8)) return true;
        if (s.Length <= 16 || s.ReadInt64LE(8) != 0 || s.ReadUInt16LE(6) > 1) return false;
        long w = s.ReadUInt16LE(0), h = s.ReadUInt16LE(2);
        int depth = s.ReadUInt16LE(4);
        return depth is 8 or 24 or 32 && 16 + w * h * (depth / 8) == s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        bool compressed = Magic(s, "CompressedBG___\0"u8);
        int p = compressed ? 16 : 0;
        int w = s.ReadUInt16LE(p), h = s.ReadUInt16LE(p + 2), depth = s.ReadUInt16LE(p + 4);
        Require(depth is 8 or 24 or 32);
        int channels = depth / 8;
        int size = Pixels(w, h, c.Limits);
        byte[] raw;
        if (compressed)
        {
            ushort version = s.ReadUInt16LE(46);
            raw = version switch
            {
                0 or 1 => Compressed(s, w, h, channels, c),
                2 => BgiCbgV2Decoder.Decode(s, c, w, h, channels),
                _ => throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported CompressedBG version {version}.")
            };
        }
        else
        {
            raw = s.ReadBytesAt(16, w * h * channels);
        }
        if (!compressed && s.ReadUInt16LE(6) == 1)
        {
            var restored = new byte[raw.Length];
            int src = 0;
            for (int k = 0; k < channels; k++)
            {
                byte v = 0;
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    restored[(y * w + ((y & 1) == 0 ? x : w - x - 1)) * channels + k] = v += raw[src++];
            }
            raw = restored;
        }
        var pixels = new byte[size];
        for (int i = 0; i < w * h; i++)
        {
            if (channels == 1)
            {
                pixels.AsSpan(4 * i, 3).Fill(raw[i]);
                pixels[4 * i + 3] = 255;
            }
            else Bgra(raw.AsSpan(i * channels), pixels.AsSpan(4 * i), channels);
        }
        return ValueTask.FromResult(new DecodedImageSet([new(w, h, pixels)]));
    }

    private static int Variable(byte[] data, ref int p)
    {
        int n = 0;
        for (int shift = 0; shift <= 28; shift += 7)
        {
            int b = data[p++];
            Require(shift < 28 || b < 8);
            n |= (b & 127) << shift;
            if (b < 128) return n;
        }
        throw new InvalidDataException();
    }

    private static byte[] Compressed(IBinarySource s, int w, int h, int channels, OperationContext c)
    {
        uint state = s.ReadUInt32LE(36);
        var weights = Bytes(s, 48, s.ReadUInt32LE(40), c.Limits.MaxIndexBytes);
        byte sum = 0, xor = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            uint product = state * 0x015a4e35u;
            state = product + 1;
            weights[i] -= (byte)(product >> 16);
            sum += weights[i];
            xor ^= weights[i];
        }
        Require(sum == s.ReadUInt8(44) && xor == s.ReadUInt8(45), "Invalid BGI weight checksum.");
        var queue = new PriorityQueue<int, (long Weight, int Id)>();
        var children = new List<(int Left, int Right)>();
        int p = 0;
        for (int i = 0; i < 256; i++)
        {
            int weight = Variable(weights, ref p);
            if (weight != 0) queue.Enqueue(i, (weight, i));
        }
        Require(queue.Count > 0);
        while (queue.Count > 1)
        {
            queue.TryDequeue(out int left, out var a);
            queue.TryDequeue(out int right, out var b);
            int id = 256 + children.Count;
            children.Add((left, right));
            queue.Enqueue(id, (a.Weight + b.Weight, id));
        }
        int root = queue.Dequeue();
        var encoded = Bytes(s, 48L + weights.Length, s.Length - 48 - weights.Length, c.Limits.MaxMemoryCacheBytes);
        var runs = new byte[Size(s.ReadUInt32LE(32), Math.Min(c.Limits.MaxMemoryCacheBytes, 3L * w * h * channels + 16))];
        long bit = 0;
        for (int i = 0; i < runs.Length; i++)
        {
            int node = root;
            while (node >= 256)
            {
                var pair = children[node - 256];
                node = (encoded[bit / 8] & (128 >> (int)(bit % 8))) == 0 ? pair.Left : pair.Right;
                bit++;
            }
            runs[i] = (byte)node;
        }
        int stride = w * channels;
        var bytes = new byte[stride * h];
        int q = 0;
        p = 0;
        bool literal = true;
        while (q < bytes.Length)
        {
            int length = Variable(runs, ref p);
            Bounds(q, length, bytes.Length);
            if (literal)
            {
                runs.AsSpan(p, length).CopyTo(bytes.AsSpan(q));
                p += length;
            }
            literal = !literal;
            q += length;
        }
        for (int i = 0; i < bytes.Length; i++)
        {
            int left = i % stride >= channels ? bytes[i - channels] : 0;
            int up = i >= stride ? bytes[i - stride] : 0;
            bytes[i] += (byte)((left + up) >> (i >= stride && i % stride >= channels ? 1 : 0));
        }
        return bytes;
    }
}
