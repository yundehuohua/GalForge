using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

namespace GalForge.Application;

public sealed class FormatRegistry
{
    private readonly List<IArchiveFormat> _archives = new();
    private readonly List<IArchiveWriter> _writers = new();
    private readonly List<IImageDecoder> _images = new();
    private readonly List<IImageEncoder> _imageEncoders = new();
    private readonly List<IAudioDecoder> _audio = new();
    private readonly List<ISpriteMetadataReader> _spriteMetadata = new();
    private readonly List<ITextDecoder> _texts = new();
    private readonly List<ISkeletonAnimationProvider> _animations = new();

    public IReadOnlyList<IArchiveFormat> ArchiveFormats => _archives;
    public IReadOnlyList<IArchiveWriter> ArchiveWriters => _writers;
    public IReadOnlyList<IImageDecoder> ImageDecoders => _images;
    public IReadOnlyList<IImageEncoder> ImageEncoders => _imageEncoders;
    public IReadOnlyList<IAudioDecoder> AudioDecoders => _audio;
    public IReadOnlyList<ISpriteMetadataReader> SpriteMetadataReaders => _spriteMetadata;
    public IReadOnlyList<ITextDecoder> TextDecoders => _texts;
    public IReadOnlyList<ISkeletonAnimationProvider> AnimationProviders => _animations;

    public FormatRegistry AddArchiveFormat(IArchiveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        _archives.Add(format);
        return this;
    }

    public FormatRegistry AddArchiveWriter(IArchiveWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writers.Add(writer);
        return this;
    }

    public IArchiveWriter? FindArchiveWriter(string formatIdOrExtension)
    {
        var byId = _writers.FirstOrDefault(w => w.FormatId.Equals(formatIdOrExtension, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;
        var matches = WritersForExtension(formatIdOrExtension).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal IEnumerable<IArchiveWriter> WritersForExtension(string extension)
    {
        string key = "." + extension.TrimStart('.');
        return _writers.Where(w => w.SupportedExtensions.Contains(key, StringComparer.OrdinalIgnoreCase));
    }

    public FormatRegistry AddImageDecoder(IImageDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _images.Add(decoder);
        return this;
    }

    public FormatRegistry AddImageEncoder(IImageEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        _imageEncoders.Add(encoder);
        return this;
    }

    public IImageEncoder? FindImageEncoder(string formatIdOrExtension)
    {
        if (string.IsNullOrWhiteSpace(formatIdOrExtension)) return null;
        var byId = _imageEncoders.FirstOrDefault(e => e.FormatId.Equals(formatIdOrExtension, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;
        var matches = EncodersForExtension(formatIdOrExtension).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public IEnumerable<IImageEncoder> EncodersForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return [];
        string key = "." + extension.Trim().TrimStart('.');
        return _imageEncoders.Where(e => e.SupportedExtensions.Contains(key, StringComparer.OrdinalIgnoreCase));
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

    public FormatRegistry AddTextDecoder(ITextDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _texts.Add(decoder);
        return this;
    }

    public FormatRegistry AddAnimationProvider(ISkeletonAnimationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _animations.Add(provider);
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

    public (ITextDecoder Decoder, FormatProbeResult Probe)? MatchText(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(_texts, virtualName, source, limits);

    public (ISkeletonAnimationProvider Provider, FormatProbeResult Probe)? MatchAnimation(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(_animations, virtualName, source, limits);

    public IReadOnlyList<(IFormatProbe Probe, FormatProbeResult Result)> ProbeAll(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
    {
        using var prefix = ProbeSource.Wrap(source, limits);
        source = prefix ?? source;
        var matches = new List<(IFormatProbe, FormatProbeResult)>();
        CollectMatches(_archives, virtualName, source, limits, matches);
        CollectMatches(_images, virtualName, source, limits, matches);
        CollectMatches(_audio, virtualName, source, limits, matches);
        CollectMatches(_spriteMetadata, virtualName, source, limits, matches);
        CollectMatches(_texts, virtualName, source, limits, matches);
        CollectMatches(_animations, virtualName, source, limits, matches);
        matches.Sort(static (a, b) => b.Item2.Confidence.CompareTo(a.Item2.Confidence));
        return matches;
    }

    private static (T Probe, FormatProbeResult Result)? MatchBest<T>(
        List<T> probes,
        string virtualName,
        IBinarySource source,
        ResourceLimits limits) where T : IFormatProbe
    {
        using var prefix = probes.Count > 1 ? ProbeSource.Wrap(source, limits) : null;
        source = prefix ?? source;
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
