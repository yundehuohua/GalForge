namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decoder for SiglusEngine .owp audio files (single-byte XOR-obfuscated Ogg Vorbis streams).
/// Automatically derives the XOR byte from the expected "OggS\0" page header magic.
/// </summary>
public sealed class SiglusOwpAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.siglus.owp";
    public string DisplayName => "SiglusEngine OWP Audio";
    public string EngineFamily => "SiglusEngine";
    public IReadOnlyList<string> KnownExtensions => [".owp"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (!Path.GetExtension(virtualName).Equals(".owp", StringComparison.OrdinalIgnoreCase) || source.Length < 28)
        {
            return FormatProbeResult.NoMatch(FormatId);
        }

        try
        {
            byte[] head = source.ReadBytesAt(0, 28);
            byte key = (byte)(head[0] ^ (byte)'O');
            if ((head[1] ^ key) == (byte)'g' &&
                (head[2] ^ key) == (byte)'g' &&
                (head[3] ^ key) == (byte)'S' &&
                (head[4] ^ key) == 0x00)
            {
                return new FormatProbeResult(
                    FormatId,
                    0.98,
                    [$"Siglus OWP XOR 0x{key:X2} Ogg Vorbis"],
                    VariantHint: $"xor:0x{key:X2}");
            }
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            // Fall through to NoMatch on unreadable headers.
        }

        return FormatProbeResult.NoMatch(FormatId);
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 28)
            {
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Siglus OWP audio is truncated.", virtualName);
            }

            byte[] bytes = await source.ReadAllBytesBoundedAsync(context.Limits.MaxMemoryCacheBytes, context.CancellationToken).ConfigureAwait(false);
            byte key = (byte)(bytes[0] ^ (byte)'O');
            if ((bytes[1] ^ key) != (byte)'g' ||
                (bytes[2] ^ key) != (byte)'g' ||
                (bytes[3] ^ key) != (byte)'S' ||
                (bytes[4] ^ key) != 0x00)
            {
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Siglus OWP Ogg header signature.", virtualName);
            }

            if (key != 0)
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    bytes[i] ^= key;
                }
            }

            return Result<DecodedAudio>.Ok(new DecodedAudio(bytes, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Failure<DecodedAudio>(ex, virtualName);
        }
    }
}
