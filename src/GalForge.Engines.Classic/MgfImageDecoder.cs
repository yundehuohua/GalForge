namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for Malie System MGF images: an 8-byte "MalieGF\0" header followed by a PNG
/// stream with its 8-byte signature stripped. Outputs straight-alpha RGBA8888.
/// </summary>
public sealed class MgfImageDecoder()
    : ClassicImage("image.malie.mgf", "Malie Engine MGF Image", "Malie", ".mgf")
{
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MalieGF\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 8 + 33 || !Magic(s, "MalieGF\0"u8) || s.ReadUInt32BE(8) != 13 || !Magic(s, "IHDR"u8, 12))
            return false;
        uint width = s.ReadUInt32BE(16), height = s.ReadUInt32BE(20);
        return width > 0 && height > 0 && width <= limits.MaxImageDimension && height <= limits.MaxImageDimension &&
               (ulong)width * height * 4UL <= (ulong)limits.MaxDecodedImageBytes;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] file = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] png = new byte[file.Length];
        PngSignature.CopyTo(png);
        file.AsSpan(8).CopyTo(png.AsSpan(8));
        var (width, height, rgba) = PngImageReader.Decode(png, unpremultiply: false, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(width, height, rgba)]));
    }
}
