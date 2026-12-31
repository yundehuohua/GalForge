// Format references (MIT): GARbro-Mod ArcFormats/MokoPro/CompressedFile.cs (morkt).
namespace GalForge.Engines.Classic;

internal enum MokoKind
{
    None,
    Bmp,
    Ogg,
    Archive
}

internal static class MokoProCodec
{
    private static readonly byte[] DefaultKey = [0x01, 0x23];

    internal static bool TryInspect(
        IBinarySource s, ResourceLimits limits, out MokoKind kind, out int unpackedSize)
    {
        kind = MokoKind.None;
        unpackedSize = 0;
        if (s.Length < 10 || limits.MaxProbeBytes < 8 || !Magic(s, "NNNN"u8)) return false;
        int unp = s.ReadInt32LE(4);
        long packedLen = s.Length - 8;
        if (unp <= 0 || unp > limits.MaxMemoryCacheBytes || unp > limits.MaxExtractionBytes)
            return false;
        if (packedLen > limits.MaxMemoryCacheBytes) return false;
        try
        {
            byte[] cipher = Bytes(s, 8, packedLen, limits.MaxMemoryCacheBytes);
            Decrypt(cipher, DefaultKey);
            int prefixLen = Math.Min(unp, 64);
            byte[] prefix = new byte[prefixLen];
            int got = UnpackLzssPrefix(cipher, prefix);
            if (got <= 0) return false;

            unpackedSize = unp;
            if (got >= 30 && Wave7Batch1Helper.IsValidBmpHeader(prefix.AsSpan(0, got), unp, limits))
                kind = MokoKind.Bmp;
            else if (got >= 4 && prefix.AsSpan(0, 4).SequenceEqual("OggS"u8))
                kind = MokoKind.Ogg;
            else
                kind = MokoKind.Archive;
            return true;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
        {
            return false;
        }
    }

    internal static byte[] UnpackFull(IBinarySource s, OperationContext c)
    {
        Require(s.Length >= 10 && Magic(s, "NNNN"u8), "Invalid NNNN header.");
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        int unpackedSize = Size(s.ReadInt32LE(4), max);
        byte[] cipher = Bytes(s, 8, s.Length - 8, max, c.CancellationToken);
        Decrypt(cipher, DefaultKey);
        return Wave2.Lzss(cipher, unpackedSize, fill: 0x20, initPos: 0xFEE, c.CancellationToken);
    }

    internal static void Decrypt(byte[] input, byte[] key)
    {
        for (int i = input.Length - 2; i >= 0; i--)
        {
            input[i] ^= (byte)(key[1] ^ input[i + 1]);
            input[i + 1] ^= (byte)(key[0] ^ input[i]);
        }
    }

    private static int UnpackLzssPrefix(ReadOnlySpan<byte> input, byte[] output)
    {
        byte[] frame = new byte[4096];
        Array.Fill(frame, (byte)0x20);
        int framePos = 0xFEE;
        int src = 0, dst = 0;
        while (src < input.Length && dst < output.Length)
        {
            int ctl = input[src++];
            for (int bit = 1; bit != 0x100 && src < input.Length && dst < output.Length; bit <<= 1)
            {
                if ((ctl & bit) != 0)
                {
                    byte b = input[src++];
                    frame[framePos] = b;
                    framePos = (framePos + 1) & 0xFFF;
                    output[dst++] = b;
                }
                else
                {
                    if (src + 1 >= input.Length) return dst;
                    int lo = input[src++];
                    int hi = input[src++];
                    int off = ((hi & 0xF0) << 4) | lo;
                    int count = (hi & 0x0F) + 3;
                    for (int k = 0; k < count && dst < output.Length; k++)
                    {
                        byte v = frame[off];
                        off = (off + 1) & 0xFFF;
                        frame[framePos] = v;
                        framePos = (framePos + 1) & 0xFFF;
                        output[dst++] = v;
                    }
                }
            }
        }
        return dst;
    }
}

internal sealed class MokoProNnnnImage()
    : ClassicImage("image.mokopro.nnnn", "MokoPro NNNN Bitmap", "MokoPro", ".dat", ".bmp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        MokoProCodec.TryInspect(s, l, out MokoKind kind, out _) && kind == MokoKind.Bmp;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] bmp = MokoProCodec.UnpackFull(s, c);
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

internal sealed class MokoProNnnnAudio()
    : ClassicFormat("audio.mokopro.nnnn", "MokoPro NNNN Ogg Audio", "MokoPro", ".dat", ".ogg"), IAudioDecoder
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        MokoProCodec.TryInspect(s, l, out MokoKind kind, out _) && kind == MokoKind.Ogg;

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid NNNN OGG audio header.");
            byte[] ogg = MokoProCodec.UnpackFull(source, context);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg")));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }
}

internal sealed class MokoProNnnnArchive()
    : ClassicArchive("archive.mokopro.nnnn", "MokoPro NNNN Archive", "MokoPro", ".dat")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l) =>
        MokoProCodec.TryInspect(s, l, out MokoKind kind, out _) && kind == MokoKind.Archive;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(MokoProCodec.TryInspect(s, c.Limits, out MokoKind kind, out int unpackedSize) && kind == MokoKind.Archive,
            "Invalid NNNN archive header.");
        string entryName = Wave7Batch1Helper.BaseFileName(name);
        if (string.IsNullOrWhiteSpace(entryName)) entryName = "data.bin";
        return [new Item(entryName, 0, s.Length, unpackedSize, ctx => MokoProCodec.UnpackFull(s, ctx))];
    }
}
