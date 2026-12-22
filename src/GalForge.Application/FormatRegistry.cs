using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Application;

public sealed class FormatRegistry
{
    private readonly List<IArchiveFormat> _archives = new();
    private readonly List<IImageDecoder> _images = new();
    private readonly List<IAudioDecoder> _audio = new();
    private readonly List<ISpriteMetadataReader> _spriteMetadata = new();

    public IReadOnlyList<IArchiveFormat> ArchiveFormats => _archives;
    public IReadOnlyList<IImageDecoder> ImageDecoders => _images;
    public IReadOnlyList<IAudioDecoder> AudioDecoders => _audio;
    public IReadOnlyList<ISpriteMetadataReader> SpriteMetadataReaders => _spriteMetadata;

    public FormatRegistry AddArchiveFormat(IArchiveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        _archives.Add(format);
        return this;
    }

    public FormatRegistry AddImageDecoder(IImageDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _images.Add(decoder);
        return this;
    }

    public FormatRegistry AddAudioDecoder(IAudioDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _audio.Add(decoder);
        return this;
    }

    public FormatRegistry AddSpriteMetadataReader(ISpriteMetadataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _spriteMetadata.Add(reader);
        return this;
    }

    public (IArchiveFormat Format, FormatProbeResult Probe)? MatchArchive(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(_archives, virtualName, source, limits);

    public (IImageDecoder Decoder, FormatProbeResult Probe)? MatchImage(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(_images, virtualName, source, limits);

    public (IAudioDecoder Decoder, FormatProbeResult Probe)? MatchAudio(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(_audio, virtualName, source, limits);

    public (ISpriteMetadataReader Reader, FormatProbeResult Probe)? MatchSpriteMetadata(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(_spriteMetadata, virtualName, source, limits);

    public IReadOnlyList<(IFormatProbe Probe, FormatProbeResult Result)> ProbeAll(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
    {
        var matches = new List<(IFormatProbe, FormatProbeResult)>();
        CollectMatches(_archives, virtualName, source, limits, matches);
        CollectMatches(_images, virtualName, source, limits, matches);
        CollectMatches(_audio, virtualName, source, limits, matches);
        CollectMatches(_spriteMetadata, virtualName, source, limits, matches);
        matches.Sort(static (a, b) => b.Item2.Confidence.CompareTo(a.Item2.Confidence));
        return matches;
    }

    private static (T Probe, FormatProbeResult Result)? MatchBest<T>(
        List<T> probes,
        string virtualName,
        IBinarySource source,
        ResourceLimits limits) where T : IFormatProbe
    {
        T? best = default;
        FormatProbeResult? bestResult = null;
        foreach (var probe in probes)
        {
            FormatProbeResult res;
            try
            {
                res = probe.Probe(virtualName, source, limits);
            }
            catch
            {
                continue;
            }

            if (res.IsMatch && (bestResult is null || res.Confidence > bestResult.Confidence))
            {
                best = probe;
                bestResult = res;
            }
        }

        return best is not null && bestResult is not null ? (best, bestResult) : null;
    }

    private static void CollectMatches<T>(
        List<T> probes,
        string virtualName,
        IBinarySource source,
        ResourceLimits limits,
        List<(IFormatProbe, FormatProbeResult)> results) where T : IFormatProbe
    {
        foreach (var probe in probes)
        {
            try
            {
                var res = probe.Probe(virtualName, source, limits);
                if (res.IsMatch)
                {
                    results.Add((probe, res));
                }
            }
            catch
            {
                // Keep probing other candidates when a single probe rejects malformed data.
            }
        }
    }
}
