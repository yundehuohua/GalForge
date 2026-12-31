namespace GalForge.Engines.Classic;

internal sealed class TanakaPcmBank(bool variable) : LongTailArchive("Tanaka", variable ? "WSM1" : "WSM0", ".wsm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(variable ? "WSM1"u8 : "WSM0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 12 || s.Length < 12 || !Magic(s, variable ? "WSM1"u8 : "WSM0"u8)) return false;
        long end = s.ReadUInt32LE(4);
        return end <= l.MaxIndexBytes && end < s.Length && Table(s, l, 16, s.ReadInt32LE(8), 4) <= end;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long data = s.ReadUInt32LE(4), end = Table(s, c.Limits, 16, s.ReadInt32LE(8), 4);
        for (long i = 16; i < end; i += 4)
        {
            long p = s.ReadUInt32LE(i);
            Require(p >= end && p < data);
            int n = s.ReadUInt8(p);
            Bounds(p, n + 16, data);
            string path = PathAt(s, p + 1, n - 1) + ".wav";
            p += n;
            int channels = variable ? s.ReadUInt8(p + 2) : 2;
            int bits = variable ? s.ReadUInt8(p + 3) : 16;
            uint rate = variable ? s.ReadUInt32LE(p + 4) : 44100;
            long offset = s.ReadUInt32LE(p + 8), size = s.ReadUInt32LE(p + 12);
            Require(channels is 1 or 2 && bits is 8 or 16 && rate is >= 4000 and <= 192000 &&
                size % (channels * bits / 8) == 0);
            yield return FileAt(path, offset, size, data, s.Length) with
            {
                Unpacked = size + 44,
                Decode = ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    Size(size + 44, max);
                    return ClassicWavHelper.CreatePcmWav(Bytes(s, offset, size, max, ctx.CancellationToken),
                        rate, channels, bits, max);
                }
            };
        }
    }
}

internal sealed class TanakaWsm(bool fourth) : LongTailArchive("Tanaka", fourth ? "WSM4" : "WSM2", ".wsm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WSM"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 24 || s.Length < 24 ||
            !(fourth ? Magic(s, "WSM4"u8) : Magic(s, "WSM2"u8) || Magic(s, "WSM3"u8))) return false;
        long origin = fourth ? 0 : 64;
        long end = origin + s.ReadUInt32LE(4);
        int names = s.ReadInt32LE(12), count = s.ReadInt32LE(20);
        long table = origin + s.ReadUInt32LE(16);
        return end < s.Length && end - origin <= l.MaxIndexBytes && table >= origin && names > 0 &&
            names <= count && Table(s, l, table, count, fourth ? 36 : 32) <= end &&
            (fourth ? 68 + (names - 1L) * 424 + 64 : origin + names * 4L) <= end;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int names = s.ReadInt32LE(12), count = s.ReadInt32LE(20);
        long origin = fourth ? 0 : 64, data = origin + s.ReadUInt32LE(4);
        long table = origin + s.ReadUInt32LE(16);
        bool third = s.ReadUInt8(3) == '3';
        var paths = new string?[count];
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (fourth)
            {
                paths[i] = PathAt(s, 68 + 424L * i, 64);
                continue;
            }
            long p = origin + s.ReadUInt32LE(origin + 4L * i);
            Bounds(p, 2, data);
            int n = s.ReadUInt8(p + 1);
            Bounds(p, n + 4, data);
            int index = s.ReadUInt8(p + n + 3);
            if (index == 0) index = i;
            Require(index < count && paths[index] is null);
            string path = PathAt(s, p + 2, n - 2) + ".wav";
            unique.Add(path);
            paths[index] = path;
        }
        for (int i = 0; i < count; i++)
        {
            long p = table + (long)i * (fourth ? 36 : 32);
            long offset = s.ReadUInt32LE(p), size = s.ReadUInt32LE(p + (fourth ? 4 : 8));
            string path = paths[i] ?? $"{i:D4}";
            if (!fourth)
            {
                offset -= 20;
                size += 20;
                if (third) size += s.ReadUInt32LE(p + 4);
                if (unique.Count != count) path = $"{i:D2}_{path}";
            }
            yield return FileAt(path, offset, size, data, s.Length);
        }
    }
}
