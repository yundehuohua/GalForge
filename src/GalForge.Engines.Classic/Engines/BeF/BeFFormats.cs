// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
namespace GalForge.Engines.Classic;

// BeF ALO obfuscated BMP image (STRUCTURAL)
public sealed class BeFAloImageDecoder()
    : ClassicImage("image.bef.alo", "BeF ALO Bitmap", "BeF", ".alo")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 54 || l.MaxProbeBytes < 54) return false;
        byte[] head = s.ReadBytesAt(0, 54);
        if (head[0] != 0 || head[1] != 0) return false;
        head[0] = (byte)'B';
        head[1] = (byte)'M';
        return Wave7Batch1Helper.IsValidBmpHeader(head, s.Length, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] bmp = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

// BeF VZY obfuscated WAVE audio (STRUCTURAL)
public sealed class BeFVzyAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.bef.vzy";
    public string DisplayName => "BeF VZY Audio";
    public string EngineFamily => "BeF";
    public IReadOnlyList<string> KnownExtensions => [".vzy"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x2C || limits.MaxProbeBytes < 0x14)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] h = source.ReadBytesAt(0, 0x14);
            if (h[0] != 0 || h[1] != 0 || h[2] != 0 || h[3] != 0)
                return FormatProbeResult.NoMatch(FormatId);
            int riffLen = I32(h, 4);
            if (riffLen < 0x20 || source.Length != riffLen + 8L)
                return FormatProbeResult.NoMatch(FormatId);
            for (int i = 8; i < 16; i++)
                if (h[i] != 0) return FormatProbeResult.NoMatch(FormatId);
            int fmtLen = I32(h, 0x10);
            if (fmtLen < 0x10 || fmtLen > riffLen)
                return FormatProbeResult.NoMatch(FormatId);
            long dataTagPos = 0x14L + fmtLen;
            if (dataTagPos + 4 > source.Length || dataTagPos + 4 > limits.MaxProbeBytes)
                return FormatProbeResult.NoMatch(FormatId);
            if (!Magic(source, "data"u8, dataTagPos))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.95, ["BeF VZY obfuscated WAVE"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Probe(virtualName, source, context.Limits).IsMatch)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid VZY header.", virtualName);
            int total = Size(source.Length, context.Limits.MaxMemoryCacheBytes);
            byte[] wav = new byte[total];
            await source.ReadExactlyAtAsync(0, wav, context.CancellationToken).ConfigureAwait(false);
            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
            return Result<DecodedAudio>.Ok(new DecodedAudio(wav, "wav", SuggestedExtension: ".wav"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }
}
