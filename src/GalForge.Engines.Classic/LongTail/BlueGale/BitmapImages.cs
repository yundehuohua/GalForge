namespace GalForge.Engines.Classic;

internal sealed class BlueGaleBitmap(bool packed) : ClassicImage(packed ? "image.bluegale.zbm" : "image.bluegale.bbm",
    packed ? "BlueGale ZBM" : "BlueGale BBM", "BlueGale", packed ? ".zbm" : ".bbm")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 18 || s.Length < 18) return false;
        if (!packed) return s.Length >= 100 && s.ReadUInt16LE(0) == 0xb2bd &&
            s.ReadUInt32LE(6) == uint.MaxValue && s.ReadInt32LE(14) == ~40;
        return Magic(s, "amp_"u8) && s.ReadUInt16LE(4) == 1 && s.ReadInt32LE(6) >= 54 &&
            s.ReadUInt32LE(10) is >= 14 and var p && p < s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        long max = c.Limits.MaxMemoryCacheBytes;
        byte[] data;
        if (packed)
        {
            long p = s.ReadUInt32LE(10);
            int n = s.ReadInt32LE(6);
            Size(s.Length - p + n, max);
            byte[] source = Bytes(s, p, s.Length - p, max, c.CancellationToken);
            data = new byte[n];
            long bit = 1;
            int Get(int count)
            {
                Require(bit + count <= source.LongLength * 8);
                int value = 0;
                for (int i = 0; i < count; i++, bit++)
                    value = value * 2 + ((source[bit >> 3] >> (7 - (int)(bit & 7))) & 1);
                return value;
            }
            for (int dst = 0; dst < n;)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                int code = Get(8), length = code & 127;
                Require(length > 0 && length <= n - dst);
                int distance = code < 128 ? 0 : Get(10);
                Require(code < 128 || distance > 0 && distance <= dst);
                for (int i = 0; i < length; i++, dst++)
                    data[dst] = distance == 0 ? (byte)Get(8) : data[dst - distance];
            }
        }
        else data = Bytes(s, 0, s.Length, max, c.CancellationToken);
        if (U16(data, 0) == 0xb2bd)
            for (int i = 0; i < Math.Min(100, data.Length); i++) data[i] ^= 255;
        Require(data.AsSpan().StartsWith("BM"u8));
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
