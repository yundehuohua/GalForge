using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;

[assembly: InternalsVisibleTo("GalForge.Engines.Tests")]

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
    private readonly List<ITextEncoder> _textEncoders = new();
    private readonly List<ISkeletonAnimationProvider> _animations = new();

    public IReadOnlyList<IArchiveFormat> ArchiveFormats => _archives;
    public IReadOnlyList<IArchiveWriter> ArchiveWriters => _writers;
    public IReadOnlyList<IImageDecoder> ImageDecoders => _images;
    public IReadOnlyList<IImageEncoder> ImageEncoders => _imageEncoders;
    public IReadOnlyList<IAudioDecoder> AudioDecoders => _audio;
    public IReadOnlyList<ISpriteMetadataReader> SpriteMetadataReaders => _spriteMetadata;
    public IReadOnlyList<ITextDecoder> TextDecoders => _texts;
    public IReadOnlyList<ITextEncoder> TextEncoders => _textEncoders;
    public IReadOnlyList<ISkeletonAnimationProvider> AnimationProviders => _animations;

    public FormatRegistry AddArchiveFormat(IArchiveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return Add(_archives, format);
    }

    public FormatRegistry AddArchiveWriter(IArchiveWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return Add(_writers, writer);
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
        return Add(_images, decoder);
    }

    public FormatRegistry AddImageEncoder(IImageEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        return Add(_imageEncoders, encoder);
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
        return Add(_audio, decoder);
    }

    public FormatRegistry AddSpriteMetadataReader(ISpriteMetadataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return Add(_spriteMetadata, reader);
    }

    public FormatRegistry AddTextDecoder(ITextDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        return Add(_texts, decoder);
    }

    public FormatRegistry AddTextEncoder(ITextEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        return Add(_textEncoders, encoder);
    }

    public ITextEncoder? FindTextEncoder(string formatIdOrExtension)
    {
        if (string.IsNullOrWhiteSpace(formatIdOrExtension)) return null;
        var byId = _textEncoders.FirstOrDefault(e => e.FormatId.Equals(formatIdOrExtension, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;
        var matches = TextEncodersForExtension(formatIdOrExtension).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public IEnumerable<ITextEncoder> TextEncodersForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return [];
        string key = "." + extension.Trim().TrimStart('.');
        return _textEncoders.Where(e => e.SupportedExtensions.Contains(key, StringComparer.OrdinalIgnoreCase));
    }

    public FormatRegistry AddAnimationProvider(ISkeletonAnimationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return Add(_animations, provider);
    }

    // A snapshot is one registration version. Readers retain it for an entire pass, including
    // all six categories in ProbeAll. Each category builds its index on first use.
    private readonly Lock _gate = new();
    private volatile Snapshot? _current;

    private FormatRegistry Add<T>(List<T> list, T item)
    {
        lock (_gate)
        {
            list.Add(item);
            _current = null;
        }
        return this;
    }

    private Snapshot Current
    {
        get
        {
            if (_current is { } snapshot) return snapshot;
            lock (_gate) return _current ??= new Snapshot(this);
        }
    }

    private sealed class Snapshot(FormatRegistry registry)
    {
        public ProbeList<IArchiveFormat> Archives { get; } = new(registry._archives.ToArray());
        public ProbeList<IImageDecoder> Images { get; } = new(registry._images.ToArray());
        public ProbeList<IAudioDecoder> Audio { get; } = new(registry._audio.ToArray());
        public ProbeList<ISpriteMetadataReader> SpriteMetadata { get; } = new(registry._spriteMetadata.ToArray());
        public ProbeList<ITextDecoder> Texts { get; } = new(registry._texts.ToArray());
        public ProbeList<ISkeletonAnimationProvider> Animations { get; } = new(registry._animations.ToArray());
    }

    private sealed class ProbeList<T>(T[] items) where T : class, IFormatProbe
    {
        public T[] Items { get; } = items;
        public Lazy<DispatchIndex> Index { get; } = new(() => new DispatchIndex(items));
    }

    public (IArchiveFormat Format, FormatProbeResult Probe)? MatchArchive(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(Current.Archives, virtualName, source, limits);

    public (IImageDecoder Decoder, FormatProbeResult Probe)? MatchImage(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(Current.Images, virtualName, source, limits);

    public (IAudioDecoder Decoder, FormatProbeResult Probe)? MatchAudio(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(Current.Audio, virtualName, source, limits);

    public (ISpriteMetadataReader Reader, FormatProbeResult Probe)? MatchSpriteMetadata(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(Current.SpriteMetadata, virtualName, source, limits);

    public (ITextDecoder Decoder, FormatProbeResult Probe)? MatchText(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(Current.Texts, virtualName, source, limits);

    public (ISkeletonAnimationProvider Provider, FormatProbeResult Probe)? MatchAnimation(
        string virtualName,
        IBinarySource source,
        ResourceLimits limits)
        => MatchBest(Current.Animations, virtualName, source, limits);

    // Test baseline uses the same registered instances and bypasses all hints and header reads.
    internal (IArchiveFormat Format, FormatProbeResult Probe)? MatchArchiveLinear(string name, IBinarySource source, ResourceLimits limits)
        => MatchBest(Current.Archives, name, source, limits, linear: true);

    internal (IImageDecoder Decoder, FormatProbeResult Probe)? MatchImageLinear(string name, IBinarySource source, ResourceLimits limits)
        => MatchBest(Current.Images, name, source, limits, linear: true);

    internal (IAudioDecoder Decoder, FormatProbeResult Probe)? MatchAudioLinear(string name, IBinarySource source, ResourceLimits limits)
        => MatchBest(Current.Audio, name, source, limits, linear: true);

    internal (ISpriteMetadataReader Reader, FormatProbeResult Probe)? MatchSpriteMetadataLinear(string name, IBinarySource source, ResourceLimits limits)
        => MatchBest(Current.SpriteMetadata, name, source, limits, linear: true);

    internal (ITextDecoder Decoder, FormatProbeResult Probe)? MatchTextLinear(string name, IBinarySource source, ResourceLimits limits)
        => MatchBest(Current.Texts, name, source, limits, linear: true);

    internal (ISkeletonAnimationProvider Provider, FormatProbeResult Probe)? MatchAnimationLinear(string name, IBinarySource source, ResourceLimits limits)
        => MatchBest(Current.Animations, name, source, limits, linear: true);

    public IReadOnlyList<(IFormatProbe Probe, FormatProbeResult Result)> ProbeAll(
        string virtualName, IBinarySource source, ResourceLimits limits)
        => ProbeAll(virtualName, source, limits, linear: false, out _);

    internal IReadOnlyList<(IFormatProbe Probe, FormatProbeResult Result)> ProbeAll(
        string virtualName, IBinarySource source, ResourceLimits limits, bool linear, out int calls)
    {
        var snapshot = Current;
        using var prefix = ProbeSource.Wrap(source, limits);
        source = prefix ?? source;
        var key = linear ? null : DispatchKey.Read(virtualName, source, limits);
        var matches = new List<(IFormatProbe, FormatProbeResult)>();
        int count = 0;
        Scan(snapshot.Archives, virtualName, source, limits, key, matches, ref count);
        Scan(snapshot.Images, virtualName, source, limits, key, matches, ref count);
        Scan(snapshot.Audio, virtualName, source, limits, key, matches, ref count);
        Scan(snapshot.SpriteMetadata, virtualName, source, limits, key, matches, ref count);
        Scan(snapshot.Texts, virtualName, source, limits, key, matches, ref count);
        Scan(snapshot.Animations, virtualName, source, limits, key, matches, ref count);
        calls = count;
        matches.Sort(static (a, b) => b.Item2.Confidence.CompareTo(a.Item2.Confidence));
        return matches;
    }

    private static (T Probe, FormatProbeResult Result)? MatchBest<T>(
        ProbeList<T> probes, string name, IBinarySource source, ResourceLimits limits, bool linear = false)
        where T : class, IFormatProbe
    {
        using var prefix = probes.Items.Length > 1 ? ProbeSource.Wrap(source, limits) : null;
        source = prefix ?? source;
        var key = linear || probes.Items.Length == 0 ? null : DispatchKey.Read(name, source, limits);
        int calls = 0;
        return Scan(probes, name, source, limits, key, null, ref calls);
    }

    private static (T Probe, FormatProbeResult Result)? Scan<T>(
        ProbeList<T> probes, string name, IBinarySource source, ResourceLimits limits, DispatchKey? key,
        List<(IFormatProbe, FormatProbeResult)>? matches, ref int calls) where T : class, IFormatProbe
    {
        T? best = null;
        FormatProbeResult? bestResult = null;
        if (key is null)
        {
            calls += probes.Items.Length;
            foreach (T probe in probes.Items) Visit(probe);
        }
        else
        {
            var index = probes.Index.Value;
            int size = index.Fallback.Length;
            Span<ulong> bits = size <= 128 ? stackalloc ulong[size] : new ulong[size];
            index.Select(key.Value, bits);
            // A bit per registration deduplicates overlapping buckets. Low bits come first
            // so equal confidences resolve exactly as in a linear scan.
            for (int i = 0; i < bits.Length; i++)
            {
                for (ulong word = bits[i]; word != 0; word &= word - 1)
                {
                    int slot = i * 64 + BitOperations.TrailingZeroCount(word);
                    if (key.Value.Length < index.MinLengths[slot]) continue;
                    calls++;
                    Visit(probes.Items[slot]);
                }
            }
        }
        return best is not null && bestResult is not null ? (best, bestResult) : null;

        void Visit(T probe)
        {
            FormatProbeResult res;
            try
            {
                res = probe.Probe(name, source, limits);
            }
            catch
            {
                // Keep probing other candidates when a single probe rejects malformed data.
                return;
            }

            if (!res.IsMatch) return;
            if (matches is not null) matches.Add((probe, res));
            else if (bestResult is null || res.Confidence > bestResult.Confidence)
            {
                best = probe;
                bestResult = res;
            }
        }
    }

    private readonly record struct DispatchKey(long Length, uint Header, string Extension)
    {
        public static DispatchKey? Read(string name, IBinarySource source, ResourceLimits limits)
        {
            try
            {
                long length = source.Length;
                int count = (int)Math.Min(4, length);
                if (count > limits.MaxProbeBytes) return null;
                Span<byte> header = stackalloc byte[4];
                header.Clear();
                if (count > 0) source.ReadExactlyAt(0, header[..count]);
                return new(length, BinaryPrimitives.ReadUInt32LittleEndian(header), Path.GetExtension(name).ToLowerInvariant());
            }
            catch
            {
                // An optional header read can fail even when a shorter or unrelated probe succeeds.
                return null;
            }
        }
    }

    private sealed class DispatchIndex
    {
        private readonly Dictionary<uint, List<int>> _dwords = new();
        private readonly Dictionary<ushort, List<int>> _words = new();
        private readonly Dictionary<string, List<int>> _extensions = new(StringComparer.OrdinalIgnoreCase);
        public ulong[] Fallback { get; }
        public long[] MinLengths { get; }

        public DispatchIndex(IFormatProbe[] probes)
        {
            Fallback = new ulong[(probes.Length + 63) / 64];
            MinLengths = new long[probes.Length];
            for (int i = 0; i < probes.Length; i++)
            {
                var hints = (probes[i] as IFormatProbeHints)?.ProbeHints ?? FormatProbeHints.None;
                MinLengths[i] = hints.MinLength;
                if (hints.MagicDwordsLE is { } dwords)
                    foreach (var magic in dwords) AddBucket(_dwords, magic, i);
                if (hints.MagicWordsLE is { } words)
                    foreach (var magic in words) AddBucket(_words, magic, i);

                if (hints.RequiresKnownExtension)
                {
                    var extensions = probes[i].KnownExtensions;
                    if (extensions.Count == 0) Mark(Fallback, i);
                    foreach (var extension in extensions)
                    {
                        string suffix = extension.TrimStart('.');
                        if (suffix.Length == 0) Mark(Fallback, i);
                        else AddBucket(_extensions, "." + suffix.ToLowerInvariant(), i);
                    }
                }
                else if (hints.MagicDwordsLE is not { Count: > 0 } && hints.MagicWordsLE is not { Count: > 0 })
                    Mark(Fallback, i);
            }
        }

        private static void AddBucket<TKey>(Dictionary<TKey, List<int>> buckets, TKey key, int slot) where TKey : notnull
        {
            if (!buckets.TryGetValue(key, out var bucket)) buckets[key] = bucket = [];
            bucket.Add(slot);
        }

        public void Select(DispatchKey key, Span<ulong> bits)
        {
            Fallback.CopyTo(bits);
            if (key.Length >= 4 && _dwords.TryGetValue(key.Header, out var dwords))
                foreach (int slot in dwords) Mark(bits, slot);
            if (key.Length >= 2 && _words.TryGetValue((ushort)key.Header, out var words))
                foreach (int slot in words) Mark(bits, slot);
            if (_extensions.TryGetValue(key.Extension, out var extensions))
                foreach (int slot in extensions) Mark(bits, slot);
        }

        private static void Mark(Span<ulong> bits, int slot) => bits[slot / 64] |= 1UL << (slot % 64);
    }
}
