namespace GalForge.Engines.Classic;

/// <summary>
/// Content-sniffed passthrough for plain standard audio containers stored under extensionless or
/// non-standard names (e.g. Minori PAZ voice entries such as "inr-A01-0003" holding Ogg Vorbis).
/// Returning the original bytes with a canonical extension lets the VFS classify, preview and export them.
/// </summary>
public sealed class StandardMagicAudioDecoder : IAudioDecoder, IFormatProbeHints
{
    public string FormatId => "audio.standard.magic";
    public string DisplayName => "Standard audio (content-detected)";
    public string EngineFamily => "Standard";
    public FormatProbeHints ProbeHints => new(
        MagicDwordsLE: [U32("OggS"u8, 0), U32("RIFF"u8, 0), U32("fLaC"u8, 0)],
        MagicWordsLE: [0x4449], MinLength: 12);
    public IReadOnlyList<string> KnownExtensions => [];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 12) return FormatProbeResult.NoMatch(FormatId);
            byte[] head = source.ReadBytesAt(0, (int)Math.Min(64, source.Length));
            if (Detect(head) is not { } extension) return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(
                FormatId,
                0.90,
                [$"Plain {extension[1..].ToUpperInvariant()} audio stream"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (source.Length < 12) throw new InvalidDataException("Standard audio is truncated.");
            byte[] head = source.ReadBytesAt(0, (int)Math.Min(64, source.Length));
            string extension = Detect(head) ?? throw new InvalidDataException("Not a recognized standard audio stream.");
            int length = Size(source.Length, context.Limits.MaxMemoryCacheBytes);
            byte[] data = source.ReadBytesAt(0, length);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(data, extension[1..], SuggestedExtension: extension)));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static string? Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[..4].SequenceEqual("OggS"u8) &&
            head.IndexOf("vorbis"u8) >= 0)
            return ".ogg";
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) &&
            head.Slice(8, 4).SequenceEqual("WAVE"u8))
            return ".wav";
        if (head.Length >= 4 && head[..4].SequenceEqual("fLaC"u8))
            return ".flac";
        if (head.Length >= 3 && head[..3].SequenceEqual("ID3"u8))
            return ".mp3";
        return null;
    }
}
