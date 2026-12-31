namespace GalForge.Engines.Classic;

internal sealed class ElfHiz(bool composite) : ClassicImage(composite ? "image.elf.hip" : "image.elf.hiz",
    composite ? "elf HIP" : "elf HIZ", "elf", composite ? ".hip" : ".hiz")
{
    private (long Start, long End, int Width, int Height) Header(IBinarySource s)
    {
        long p = 0, end = s.Length;
        if (composite)
        {
            int index = s.ReadUInt32LE(12) == 0 ? 16 : 12;
            p = s.ReadUInt32LE(index);
            uint next = s.ReadUInt32LE(index + 4);
            if (next != 0) end = next;
            Require(p >= 24 && end <= s.Length);
        }
        Require(p + 76 < end && Magic(s, "hiz\0"u8, p) && s.ReadInt32LE(p + 4) == 100 &&
            s.ReadUInt32LE(p + 16) != 0x375a8436);
        int w = checked((int)(s.ReadUInt32LE(p + 8) ^ 0xaa5a5a5a));
        int h = checked((int)(s.ReadUInt32LE(p + 12) ^ 0xac9326af));
        Require(w > 0 && h > 0 && checked(w * h * 4) == (s.ReadUInt32LE(p + 20) ^ 0x19739d6a));
        return (p + 76, end, w, h);
    }

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(composite ? "hip\0"u8 : "hiz\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 48 || s.Length < 77 || !Magic(s, composite ? "hip\0"u8 : "hiz\0"u8)) return false;
        _ = Header(s);
        return true;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var (p, end, w, h) = Header(s);
        int length = Pixels(w, h, c.Limits), plane = length / 4;
        long max = c.Limits.MaxMemoryCacheBytes;
        Size(end - p + length * 2L, max);
        var token = c.CancellationToken;
        byte[] raw = ClassicWave4Helper.UnpackLzss(Bytes(s, p, end - p, max, token), length, max, token);
        byte[] rgba = new byte[length];
        for (int i = 0; i < plane; i++)
        {
            if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
            rgba[4 * i] = raw[plane * 2 + i];
            rgba[4 * i + 1] = raw[plane + i];
            rgba[4 * i + 2] = raw[i];
            rgba[4 * i + 3] = raw[plane * 3 + i];
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
