namespace GalForge.Engines.Classic;

internal sealed class NipponNmt() : ClassicImage("image.nipponichi.nmt", "Nippon Ichi NMT", "NipponIchi", ".nmt")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("nismultitexform"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (l.MaxProbeBytes < 48 || s.Length < 48 || !Magic(s, "nismultitexform"u8)) return false;
        int w = s.ReadUInt16LE(38), h = s.ReadUInt16LE(40);
        return w > 0 && h > 0 && 48 + 4L * w * h <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int w = s.ReadUInt16LE(38), h = s.ReadUInt16LE(40);
        byte[] pixels = Bytes(s, 48, Pixels(w, h, c.Limits), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, pixels)]));
    }
}
