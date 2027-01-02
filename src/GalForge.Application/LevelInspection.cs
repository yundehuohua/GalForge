using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using Caps = GalForge.Core.Archives.ArchiveEntryCapabilities;

namespace GalForge.Application;

public sealed record LevelReport(int Inspected, int Skipped, IReadOnlyList<EngineInspectionItem> Formats);

/// <summary>One listing, one pass per readable file. Never opens a child archive session.</summary>
internal sealed class LevelInspection(FormatRegistry registry, OperationContext context)
{
    private const Caps Media = Caps.PreviewImage | Caps.PreviewAudio | Caps.PreviewVideo | Caps.PreviewText;
    private readonly Dictionary<(string Family, string Format), MatchGroup> _formats = [];
    private int _inspected;
    private int _skipped;

    public void Skip() => _skipped++;

    public void Known() => _inspected++;

    public LevelReport Finish() => new(_inspected, _skipped, _formats.Values
        .Select(group => group.ToItem())
        .OrderByDescending(item => item.Confidence)
        .ThenBy(item => item.EngineFamily, StringComparer.OrdinalIgnoreCase)
        .ToArray());

    internal readonly record struct FileType(Caps Capabilities, string? FormatId = null, string? Family = null);

    public FileType Probe(string name, string path, IBinarySource input, Caps hints, bool allowArchive = true)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var limits = context.Limits;
        using var prefix = ProbeSource.Wrap(input, limits);
        var source = prefix ?? input;
        Span<byte> head = stackalloc byte[4096];
        int size = (int)Math.Clamp(Math.Min(source.Length, limits.MaxProbeBytes), 0, head.Length);
        int length = source.ReadExactlyAt(0, head[..size]);
        var video = VideoFormatSniffer.Detect(name, head[..length]);
        var matches = registry.ProbeAll(name, source, limits);
        context.CancellationToken.ThrowIfCancellationRequested();
        _inspected++;

        // Container suffixes are only hints. An ordinary file can be named .arc or .pak.
        var caps = hints & ~(Caps.NestedArchive | Caps.CompanionGroup);
        if (video is { SignatureMatched: true })
        {
            Record("Video", video.FormatId, path, new(video.FormatId, 1, [video.DisplayName]));
            return new((caps & ~Media) | Caps.PreviewVideo, video.FormatId, "Video");
        }

        // A model can also have an animation provider. Keep its virtual folder accessible.
        if (allowArchive && matches.FirstOrDefault(m => m.Probe is IArchiveFormat) is
            { Probe: IArchiveFormat archive, Result: { } archiveResult })
        {
            caps |= Caps.NestedArchive;
            if (archive is ICompanionGroupFormat) caps |= Caps.CompanionGroup;
            if (archiveResult.IsProtected) caps |= Caps.Protected;
            if (!archiveResult.IsProtected && matches.Any(m => m.Probe is ISpriteMetadataReader))
                caps |= Caps.SpriteMetadata;
            Record(archive.EngineFamily, archive.FormatId, path, archiveResult);
            return new(caps, archive.FormatId, archive.EngineFamily);
        }

        // A layered image can have both a decoder and a metadata reader. Preserve both
        // roles, while preferring the strongest content match over a misleading suffix.
        if (matches.Any(m => m.Probe is ISpriteMetadataReader)) caps |= Caps.SpriteMetadata;
        foreach (var (probe, result) in matches)
        {
            var media = probe switch
            {
                IImageDecoder or ISkeletonAnimationProvider => Caps.PreviewImage,
                IAudioDecoder => Caps.PreviewAudio,
                ITextDecoder => Caps.PreviewText,
                _ => Caps.None
            };
            if (media == Caps.None) continue;
            Record(probe.EngineFamily, probe.FormatId, path, result);
            return new((caps & ~Media) | media, probe.FormatId, probe.EngineFamily);
        }
        if (matches.FirstOrDefault(m => m.Probe is ISpriteMetadataReader) is
            { Probe: ISpriteMetadataReader reader, Result: { } metadata })
        {
            Record(reader.EngineFamily, reader.FormatId, path, metadata);
            return new(caps, reader.FormatId, reader.EngineFamily);
        }

        // Native previews deliberately bypass the conversion registry for standard extensions.
        if (StandardImageSniffer.Detect(head[..length]) is { } image)
        {
            Record("Standard", image, path, new(image, 1, ["Image signature"]));
            return new((caps & ~Media) | Caps.PreviewImage, image, "Standard");
        }
        return new(caps);
    }

    public async ValueTask<FileType> ProbeEntryAsync(IArchiveSession session, ArchiveEntry entry, Caps hints,
        bool allowArchive)
    {
        try
        {
            var opened = session is IArchiveEntryProbeSession probeSession
                ? await probeSession.OpenEntryProbeSourceAsync(entry.Id, context).ConfigureAwait(false)
                : await session.OpenEntrySourceAsync(entry.Id, context).ConfigureAwait(false);
            if (opened.IsSuccess)
            {
                await using var source = opened.Value;
                return Probe(entry.NormalizedPath, entry.NormalizedPath, source, hints, allowArchive);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A corrupt or unsupported entry must not prevent the rest of the listing.
        }
        Skip();
        return new(hints);
    }

    private void Record(string family, string format, string path, FormatProbeResult result)
    {
        var key = (family, format);
        if (!_formats.TryGetValue(key, out var group))
            _formats[key] = group = new(family, format);
        group.Add(path, result);
    }

    private sealed class MatchGroup(string family, string format)
    {
        private readonly List<string> _samples = [];
        private readonly HashSet<string> _evidence = [];
        private double _confidence;
        private bool _protected, _unsupported, _supported;

        public void Add(string path, FormatProbeResult result)
        {
            if (_samples.Count < 5) _samples.Add(path);
            _confidence = Math.Max(_confidence, result.Confidence);
            _protected |= result.IsProtected;
            _unsupported |= result.IsUnsupportedVariant;
            _supported |= !result.IsUnsupportedVariant;
            foreach (var evidence in result.Evidence)
            {
                if (_evidence.Count >= 8) break;
                _evidence.Add(evidence);
            }
        }

        public EngineInspectionItem ToItem() => new(family, format,
            _unsupported ? (_supported ? EngineSupportStatus.PartiallySupported : EngineSupportStatus.UnsupportedVariant)
                : _protected ? EngineSupportStatus.ProtectedResource : EngineSupportStatus.Supported,
            _confidence, _samples, _evidence.ToArray());
    }
}
