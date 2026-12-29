namespace GalForge.Engines.Classic;

internal abstract class LongTailAudio(string engine, string tag, params string[] extensions)
    : ClassicFormat($"audio.{engine.ToLowerInvariant()}.{tag.ToLowerInvariant()}", $"{engine} {tag}",
        engine, extensions), IAudioDecoder
{
    protected abstract DecodedAudio Decode(IBinarySource source, OperationContext context);

    protected static DecodedAudio Pcm(byte[] data, uint rate, int channels, int bits, OperationContext c)
    {
        Require(data.Length > 0 && data.Length % (channels * bits / 8) == 0);
        c.CancellationToken.ThrowIfCancellationRequested();
        long max = c.Limits.MaxMemoryCacheBytes;
        Size(data.LongLength * 2 + 44, max);
        return new(ClassicWavHelper.CreatePcmWav(data, rate, channels, bits, max),
            "wav", (int)rate, channels, bits, ".wav");
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid audio header.");
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(Decode(source, context)));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }
}
