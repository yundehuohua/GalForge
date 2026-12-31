// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Artemis/ImageIPG.cs, ImageNekoPNG.cs
namespace GalForge.Engines.Classic;

// Artemis MJA0 animation container (MAGIC)
public sealed class ArtemisMjaArchiveFormat()
    : ClassicArchive("archive.artemis.mja", "Artemis MJA", "Artemis", ".mja")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MJA0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12 || !Magic(s, "MJA0"u8)) return false;
        int count = s.ReadInt32LE(4);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return 12L + s.ReadUInt32LE(8) <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        string baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrEmpty(baseName)) baseName = "frame";
        long offset = 8;
        int i = 0;
        while (offset < s.Length)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(i + 1L, c.Limits.MaxEntryCount);
            Bounds(offset, 4, s.Length);
            long size = s.ReadUInt32LE(offset);
            offset += 4;
            Bounds(offset, size, s.Length);
            string ext = size >= 2 ? Wave2.DetectExt(s.ReadBytesAt(offset, (int)Math.Min(12, size))) : ".bin";
            yield return new($"{baseName}#{i++:D4}{ext}", offset, size);
            offset += size;
        }
    }
}

/// <summary>Artemis / SALA ONE <c>IPG0</c> raw RGBA8888 image decoder.</summary>
public sealed class ArtemisIpgImageDecoder() : ClassicImage("image.artemis.ipg", "Artemis IPG0", "Artemis", ".ipg")
{
    private static ReadOnlySpan<byte> IpgMagic => "IPG0"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic(IpgMagic);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 12 || s.Length < 12 || !Magic(s, IpgMagic))
            return false;
        uint w = s.ReadUInt32LE(4);
        uint h = s.ReadUInt32LE(8);
        return w > 0 && h > 0
               && w <= (uint)limits.MaxImageDimension
               && h <= (uint)limits.MaxImageDimension
               && s.Length >= 12L + (long)w * h * 4;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 12 && Magic(s, IpgMagic), "Invalid IPG0 header.");
        int w = Size(s.ReadUInt32LE(4), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(8), c.Limits.MaxImageDimension);
        int rgbaSize = Pixels(w, h, c.Limits);
        byte[] rgba = Bytes(s, 12, rgbaSize, c.Limits.MaxDecodedImageBytes, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class ArtemisNekoPngImageDecoder() : ClassicImage("image.artemis.nekopng", "Artemis NekoPNG", "Artemis", ".png")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x40]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x60 || s.Length <= 0x60 || s.ReadUInt32LE(0) != 0x40)
            return false;
        Span<byte> hdr = stackalloc byte[0x40];
        s.ReadExactlyAt(0, hdr);
        int firstOff = 0;
        for (int i = 0; i < 8; i++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(i * 4, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(32 + i * 4, 4));
            if (off < 0x40 || len < 32 || (long)off + len > s.Length) return false;
            if (i == 0) firstOff = off;
        }
        if (firstOff + 16 > limits.MaxProbeBytes) return false;
        Span<byte> first = stackalloc byte[16];
        s.ReadExactlyAt(firstOff, first);
        for (int j = 0; j < 16; j++) first[j] -= (byte)(0x77 * j);
        return first[..4].SequenceEqual("RIFF"u8) && first.Slice(8, 4).SequenceEqual("WEBP"u8);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 0, 0x40, c.Limits.MaxMetadataBytes, c.CancellationToken);
        var slices = new (int W, int H, byte[] Rgba)[8];
        int totalW = 0, totalH = 0;
        for (int i = 0; i < 8; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int off = I32(hdr, i * 4);
            int len = I32(hdr, 32 + i * 4);
            Require(off >= 0x40 && len >= 32);
            byte[] webp = Bytes(s, off, len, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            for (int j = 0; j < 16; j++) webp[j] -= (byte)(0x77 * j);
            var dec = SkiaImageRgba.Decode(webp, c.Limits, c.CancellationToken);
            slices[i] = dec;
            totalW = Math.Max(totalW, dec.Width);
            totalH = checked(totalH + dec.Height);
            Pixels(totalW, totalH, c.Limits);
        }
        byte[] canvas = new byte[Pixels(totalW, totalH, c.Limits)];
        int yPos = 0;
        foreach (var (sw, sh, rgba) in slices)
        {
            int copyRow = Math.Min(sw, totalW) * 4;
            for (int y = 0; y < sh; y++)
                Buffer.BlockCopy(rgba, y * sw * 4, canvas, (yPos + y) * totalW * 4, copyRow);
            yPos += sh;
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(totalW, totalH, canvas)]));
    }
}
