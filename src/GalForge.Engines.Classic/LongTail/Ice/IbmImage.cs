// Format references (MIT): GARbro-Mod ArcFormats/Ice/ImageIBM.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class IceIbmImage()
    : ClassicImage("image.ice.ibm", "Ice Soft IBM / TPW Image", "Ice", ".ibm", ".tpw")
{
    private const uint TpwMagic = 0x01575054u; // "TPW\x01"

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [TpwMagic]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 16 || l.MaxProbeBytes < 16 || s.ReadUInt32LE(0) != TpwMagic) return false;
        int unpackedSize = s.ReadInt32LE(4);
        if (unpackedSize < 54 || unpackedSize > l.MaxMemoryCacheBytes) return false;
        try
        {
            int sampleLen = (int)Math.Min(s.Length, Math.Min(l.MaxProbeBytes, 4096));
            byte[] src = s.ReadBytesAt(0, sampleLen);
            byte[] bmpHead = new byte[56];
            int got = AnkhGrpArchive.UnpackTpw(src, bmpHead, CancellationToken.None);
            return got >= 30 && Wave7Batch1Helper.IsValidBmpHeader(bmpHead, unpackedSize, l);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 16 && s.ReadUInt32LE(0) == TpwMagic, "Invalid Ice Soft IBM header.");
        int unpackedSize = Size(s.ReadInt32LE(4), c.Limits.MaxMemoryCacheBytes);
        byte[] src = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = new byte[unpackedSize];
        AnkhGrpArchive.UnpackTpw(src, bmp, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
