// Format references (MIT): GARbro-Mod ArcFormats/Nonono/ArcNPF.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class NononoNpfArchive() : LongTailArchive("Nonono", "NPF", ".npf")
{
    private const int DefaultSeed = 0x46415420; // "FAT "

    private interface INpfRng
    {
        void Seed(int seed);
        int Next();
        INpfRng CloneFresh();
    }

    private sealed class Rng1 : INpfRng
    {
        private int _seed;
        public void Seed(int seed)
        {
            _seed = seed;
            for (int i = 0; i < 32; i++) Next();
        }
        public int Next()
        {
            _seed ^= 0x65AC9365;
            _seed ^= (((_seed >> 1) ^ _seed) >> 3) ^ (((_seed << 1) ^ _seed) << 3);
            return _seed;
        }
        public INpfRng CloneFresh() => new Rng1();
    }

    private sealed class Rng2 : INpfRng
    {
        private int _seed1;
        private int _seed2;
        public void Seed(int seed)
        {
            _seed1 = seed;
            _seed2 = unchecked(((seed >> 12) ^ (seed << 18)) - 0x579E2B8D);
        }
        public int Next()
        {
            int n = unchecked(_seed2 + ((_seed1 >> 10) ^ (_seed1 << 14)));
            _seed2 = unchecked(n - 0x15633649 + ((_seed2 >> 12) ^ (_seed2 << 18)));
            return _seed2;
        }
        public INpfRng CloneFresh() => new Rng2();
    }

    private static INpfRng[] CreateGenerators() => [new Rng1(), new Rng2()];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PACK"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x20 || l.MaxProbeBytes < 0x20 || !Magic(s, "PACK"u8)) return false;
        if (s.ReadInt32LE(4) != 4 || s.ReadInt32LE(8) != 1) return false;
        foreach (var rng in CreateGenerators())
        {
            if (TryReadIndex(s, rng, l, default, out _, out _))
                return true;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        foreach (var rng in CreateGenerators())
        {
            if (TryReadIndex(s, rng, c.Limits, c.CancellationToken, out var entries, out var matchedRng))
            {
                var proto = matchedRng;
                var list = new List<Item>(entries.Count);
                foreach (var e in entries)
                {
                    var cap = e;
                    list.Add(new Item(cap.Name, cap.Offset, cap.Size, cap.Size, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        byte[] data = Bytes(s, cap.Offset, cap.Size, max, ctx.CancellationToken);
                        var localRng = proto.CloneFresh();
                        localRng.Seed(cap.Seed);
                        Decrypt(data, localRng);
                        return data;
                    }));
                }
                return list;
            }
        }
        throw new InvalidDataException("Invalid Nonono NPF archive.");
    }

    private sealed record NpfRecord(string Name, long Offset, long Size, int Seed);

    private static bool TryReadIndex(
        IBinarySource s, INpfRng rng, ResourceLimits l, CancellationToken ct,
        out List<NpfRecord> entries, out INpfRng matchedRng)
    {
        entries = [];
        matchedRng = rng;
        rng.Seed(DefaultSeed);
        byte[] fatHeader = s.ReadBytesAt(12, 20);
        Decrypt(fatHeader, rng);
        if (!fatHeader.AsSpan(0, 4).SequenceEqual("FAT "u8)) return false;

        int count = I32(fatHeader, 8);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long indexSize = (long)count * 20L;
        if (indexSize > l.MaxIndexBytes || 0x20L + indexSize > s.Length) return false;

        rng.Seed(count);
        byte[] index = s.ReadBytesAt(0x20, (int)indexSize);
        Decrypt(index, rng);

        long namePos = 0x20L + indexSize;
        byte[] nameBuf = new byte[0x100];
        var list = new List<NpfRecord>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * 20;
            long off = U32(index, p + 4);
            int seed = I32(index, p + 8);
            int nameLen = I32(index, p + 12);
            long size = U32(index, p + 16);
            if (nameLen <= 0 || nameLen > nameBuf.Length || namePos + nameLen > s.Length)
                return false;
            if (off < 0 || size < 0 || off + size > s.Length)
                return false;

            s.ReadExactlyAt(namePos, nameBuf.AsSpan(0, nameLen));
            namePos += nameLen;
            rng.Seed(seed);
            Decrypt(nameBuf.AsSpan(0, nameLen), rng);

            string rawName;
            try { rawName = Sjis.GetString(nameBuf, 0, nameLen); }
            catch (DecoderFallbackException) { return false; }
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;
            list.Add(new NpfRecord(safeName, off, size, seed));
        }
        entries = list;
        return true;
    }

    private static void Decrypt(Span<byte> data, INpfRng rng)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] ^= (byte)rng.Next();
    }
}
