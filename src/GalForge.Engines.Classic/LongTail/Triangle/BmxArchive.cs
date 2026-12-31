namespace GalForge.Engines.Classic;

internal sealed class TriangleBmx() : LongTailArchive("Triangle", "BMX", ".bmx", ".wax", ".fx", ".gx")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 12)) return false;
        long end = Table(s, l, 8, s.ReadInt32LE(0), 4);
        return end < s.Length && end == s.ReadUInt32LE(4) && s.ReadUInt32LE(end - 4) == s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        int count = s.ReadInt32LE(0);
        for (int i = 0; i < count; i++)
        {
            long offset = s.ReadUInt32LE(4 + 4L * i);
            long size = s.ReadUInt32LE(8 + 4L * i) - offset;
            var item = FileAt($"{stem}#{i:D4}", offset, size, 8 + 4L * count, s.Length);
            if (size >= 4 && Magic(s, "fACE"u8, offset))
            {
                Require(size > 8);
                long unpacked = s.ReadUInt32LE(offset + 4) ^ 0x65641538;
                Require(unpacked > 0);
                item = item with { Unpacked = unpacked, Decode = ctx =>
                    TriangleTri.Unpack(s, offset + 8, size - 8, unpacked, ctx, ctx.Limits.MaxExtractionBytes) };
            }
            yield return item;
        }
    }
}

internal sealed class TriangleTri() : ClassicImage("image.triangle.tri", "Triangle TRI", "Triangle", ".tri")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("TRIz"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        l.MaxProbeBytes >= 8 && s.Length > 12 && Magic(s, "TRIz"u8) &&
        (s.ReadUInt32LE(4) ^ 0x65641538) is >= 54 and var length && length <= l.MaxMemoryCacheBytes;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] bmp = Unpack(s, 8, s.Length - 8, s.ReadUInt32LE(4) ^ 0x65641538, c, c.Limits.MaxMemoryCacheBytes);
        Require(bmp.AsSpan().StartsWith("BM"u8));
        var (w, h, pixels) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, pixels)]));
    }

    internal static byte[] Unpack(IBinarySource s, long start, long length, long raw, OperationContext c, long limit)
    {
        Size(length + raw, c.Limits.MaxMemoryCacheBytes);
        byte[] input = Bytes(s, start, length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var output = new byte[Size(raw, limit)];
        int src = 0, dst = 0;
        uint control = 0;
        byte current = 0x7f, previous = 0;
        while (dst < output.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            uint flag = control >> 31;
            control <<= 1;
            if (control == 0)
            {
                control = U32(input, src);
                src += 4;
                flag = control >> 31;
                control <<= 1;
            }
            if (flag == 0)
            {
                previous = current;
                current ^= input[src++];
                output[dst++] = current;
                continue;
            }
            int code = unchecked(U16(input, src) + (int)control);
            src += 2;
            int count = (code >> 12) & 15;
            if (count == 0)
            {
                count = (previous + input[src++]) & 255;
                Require(count != 0);
                count += 15;
            }
            int from = dst - 1 - (code & 4095);
            Require(from >= 0 && count + 2 <= output.Length - dst);
            for (int i = 0; i < count + 2; i++) output[dst++] = output[from++];
        }
        return output;
    }
}
