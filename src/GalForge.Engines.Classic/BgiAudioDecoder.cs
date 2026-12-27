namespace GalForge.Engines.Classic;

/// <summary>
/// Decoder for BGI/Ethornell "bw  " audio containers: a small header whose first
/// dword is the payload offset (normally 0x40), followed by an Ogg Vorbis stream.
/// Behavior cross-checked against GARbro's MIT-licensed AudioBGI reader.
/// </summary>
public sealed class BgiAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.bgi.bw";
    public string DisplayName => "BGI/Ethornell BW Audio";
    public string EngineFamily => "BGI / Ethornell";
    public IReadOnlyList<string> KnownExtensions => [".bw", "._bw"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 0x18) return FormatProbeResult.NoMatch(FormatId);
            byte[] head = source.ReadBytesAt(0, 0x18);
            if (!head.AsSpan(4, 4).SequenceEqual("bw  "u8))
                return FormatProbeResult.NoMatch(FormatId);
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(head);
            if (offset < 8 || offset + 4 > source.Length)
                return FormatProbeResult.NoMatch(FormatId);
            byte[] magic = source.ReadBytesAt(offset, 4);
            if (!magic.AsSpan().SequenceEqual("OggS"u8))
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(
                FormatId,
                0.98,
                [$"BGI BW audio wrapper (payload at 0x{offset:X}, Ogg Vorbis)"],
                VariantHint: $"offset:0x{offset:X}");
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
            if (source.Length < 0x18)
                throw new InvalidDataException("BGI BW audio is truncated.");
            byte[] head = source.ReadBytesAt(0, 0x18);
            if (!head.AsSpan(4, 4).SequenceEqual("bw  "u8))
                throw new InvalidDataException("Invalid BGI BW audio signature.");
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(head);
            if (offset < 8 || offset >= source.Length)
                throw new InvalidDataException("Invalid BGI BW audio payload offset.");
            long length = source.Length - offset;
            if (length > context.Limits.MaxMemoryCacheBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "BGI BW audio exceeds the decode budget.");
            byte[] data = source.ReadBytesAt(offset, (int)length);
            if (data.Length < 4 || !data.AsSpan(0, 4).SequenceEqual("OggS"u8))
                throw new InvalidDataException("BGI BW audio does not contain an Ogg stream.");
            int sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x10));
            int channels = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x14));
            int? validRate = sampleRate is >= 8000 and <= 192000 ? sampleRate : null;
            int? validChannels = channels is >= 1 and <= 8 ? channels : null;
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(
                    data,
                    "ogg",
                    SampleRate: validRate,
                    Channels: validChannels,
                    SuggestedExtension: ".ogg")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }
}
