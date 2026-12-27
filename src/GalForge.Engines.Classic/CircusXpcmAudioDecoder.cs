using System.IO.Compression;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decoder for Circus "XPCM" audio containers (D.S. / Dal Segno / D.S.i.F. / てんぷれっ!! / Lacryma).
/// The 12-byte header declares a payload kind:
/// 0x0000 = raw PCM with a 28-byte header, 0x0303 = zlib-compressed PCM, 0x0505 = Ogg Vorbis at 0x10.
/// Raw and compressed PCM are wrapped as standard WAV; Ogg payloads are returned untouched.
/// </summary>
public sealed class CircusXpcmAudioDecoder : IAudioDecoder
{
    private const uint TagRawPcm = 0;
    private const uint TagZlibPcm = 0x0303;
    private const uint TagOgg = 0x0505;

    public string FormatId => "audio.circus.xpcm";
    public string DisplayName => "CircuS XPCM Audio";
    public string EngineFamily => "CircuS";
    public IReadOnlyList<string> KnownExtensions => [".pcm"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length < 36) return FormatProbeResult.NoMatch(FormatId);
            byte[] head = source.ReadBytesAt(0, 36);
            if (!head.AsSpan(0, 4).SequenceEqual("XPCM"u8)) return FormatProbeResult.NoMatch(FormatId);
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
            if (tag == TagOgg)
            {
                if (!head.AsSpan(16, 4).SequenceEqual("OggS"u8)) return FormatProbeResult.NoMatch(FormatId);
                return new FormatProbeResult(FormatId, 0.98,
                    ["CircuS XPCM container with Ogg Vorbis payload at 0x10"], VariantHint: "ogg");
            }
            if (tag == TagRawPcm && IsValidPcmHeader(head))
            {
                return new FormatProbeResult(FormatId, 0.98,
                    ["CircuS XPCM 16-bit PCM container"], VariantHint: "pcm");
            }
            if (tag == TagZlibPcm && IsValidPcmHeader(head) && head[32] == 0x78)
            {
                return new FormatProbeResult(FormatId, 0.98,
                    ["CircuS XPCM zlib-compressed PCM container"], VariantHint: "pcm.zlib");
            }
            return FormatProbeResult.NoMatch(FormatId);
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
            if (source.Length < 32) throw new InvalidDataException("CircuS XPCM audio is truncated.");
            byte[] head = source.ReadBytesAt(0, 32);
            if (!head.AsSpan(0, 4).SequenceEqual("XPCM"u8))
                throw new InvalidDataException("Invalid CircuS XPCM signature.");
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
            if (tag == TagOgg)
            {
                if (!head.AsSpan(16, 4).SequenceEqual("OggS"u8))
                    throw new InvalidDataException("CircuS XPCM Ogg payload is missing the OggS signature.");
                long available = source.Length - 16;
                long declared = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
                int length = Size(declared >= 4 && declared <= available ? declared : available,
                    context.Limits.MaxMemoryCacheBytes);
                byte[] data = source.ReadBytesAt(16, length);
                return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                    new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg")));
            }

            if (!IsValidPcmHeader(head))
                throw new InvalidDataException("Unsupported CircuS XPCM audio variant.");
            int channels = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(14));
            int sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16));
            int bits = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(26));
            byte[] pcm;
            if (tag == TagRawPcm)
            {
                long available = source.Length - 28;
                long declared = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
                pcm = source.ReadBytesAt(28, Size(declared > 0 && declared <= available ? declared : available,
                    context.Limits.MaxMemoryCacheBytes));
            }
            else if (tag == TagZlibPcm)
            {
                long available = source.Length - 32;
                long declared = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(28));
                if (declared < 2 || declared > available)
                    throw new InvalidDataException("CircuS XPCM zlib payload is truncated.");
                byte[] compressed = source.ReadBytesAt(32, Size(declared, context.Limits.MaxMemoryCacheBytes));
                pcm = DecompressZlib(compressed, context.Limits.MaxMemoryCacheBytes);
            }
            else
            {
                throw new InvalidDataException("Unsupported CircuS XPCM audio variant.");
            }
            byte[] wav = BuildWav(pcm, channels, sampleRate, bits);
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(wav, "wav", sampleRate, channels, bits, ".wav")));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException or InvalidDataException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private static bool IsValidPcmHeader(byte[] head)
    {
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(14));
        uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16));
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(26));
        return channels is >= 1 and <= 8 && sampleRate is >= 4000 and <= 384000 &&
               bits is 8 or 16 or 24 or 32;
    }

    private static byte[] DecompressZlib(byte[] compressed, long maxBytes)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxBytes)
                throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                    "CircuS XPCM decompressed audio exceeds the decode budget.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static byte[] BuildWav(byte[] pcm, int channels, int sampleRate, int bits)
    {
        int blockAlign = channels * ((bits + 7) / 8);
        int dataLength = pcm.Length - pcm.Length % blockAlign;
        using var ms = new MemoryStream(44 + dataLength);
        using var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8);
        w.Write(36 + dataLength);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * blockAlign);
        w.Write((short)blockAlign);
        w.Write((short)bits);
        w.Write("data"u8);
        w.Write(dataLength);
        w.Write(pcm, 0, dataLength);
        w.Flush();
        return ms.ToArray();
    }
}
