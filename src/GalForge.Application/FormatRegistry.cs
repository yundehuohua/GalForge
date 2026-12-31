using System.Buffers.Binary;
using System.Collections.ObjectModel;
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
    private readonly List<(IArchiveFormat Probe, int Ordinal)> _archives = new();
    private readonly List<IArchiveWriter> _writers = new();
    private readonly List<(IImageDecoder Probe, int Ordinal)> _images = new();
    private readonly List<IImageEncoder> _imageEncoders = new();
    private readonly List<(IAudioDecoder Probe, int Ordinal)> _audio = new();
    private readonly List<(ISpriteMetadataReader Probe, int Ordinal)> _spriteMetadata = new();
    private readonly List<(ITextDecoder Probe, int Ordinal)> _texts = new();
    private readonly List<ITextEncoder> _textEncoders = new();
    private readonly List<(ISkeletonAnimationProvider Probe, int Ordinal)> _animations = new();

    private readonly Lock _gate = new();
    private int _nextOrdinal;
    private volatile Snapshot? _current;

    public IReadOnlyList<IArchiveFormat> ArchiveFormats => Current.Archives.ReadOnlyItems;
    public IReadOnlyList<IArchiveWriter> ArchiveWriters => Current.ReadOnlyWriters;
    public IReadOnlyList<IImageDecoder> ImageDecoders => Current.Images.ReadOnlyItems;
    public IReadOnlyList<IImageEncoder> ImageEncoders => Current.ReadOnlyImageEncoders;
    public IReadOnlyList<IAudioDecoder> AudioDecoders => Current.Audio.ReadOnlyItems;
    public IReadOnlyList<ISpriteMetadataReader> SpriteMetadataReaders => Current.SpriteMetadata.ReadOnlyItems;
    public IReadOnlyList<ITextDecoder> TextDecoders => Current.Texts.ReadOnlyItems;
    public IReadOnlyList<ITextEncoder> TextEncoders => Current.ReadOnlyTextEncoders;
    public IReadOnlyList<ISkeletonAnimationProvider> AnimationProviders => Current.Animations.ReadOnlyItems;

    public FormatRegistry AddArchiveFormat(IArchiveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return AddProbe(_archives, format);
    }

    public FormatRegistry AddArchiveWriter(IArchiveWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return Add(_writers, writer);
    }

    public IArchiveWriter? FindArchiveWriter(string formatIdOrExtension)
    {
        if (string.IsNullOrWhiteSpace(formatIdOrExtension)) return null;
        var writers = Current.Writers;
        foreach (var writer in writers)
        {
            if (writer.FormatId.Equals(formatIdOrExtension, StringComparison.OrdinalIgnoreCase))
                return writer;
        }
        return FindSingleByExtension(writers, formatIdOrExtension, static w => w.SupportedExtensions);
    }

    internal IEnumerable<IArchiveWriter> WritersForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return [];
        return FilterByExtension(Current.Writers, extension, static w => w.SupportedExtensions);
    }

    public FormatRegistry AddImageDecoder(IImageDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        return AddProbe(_images, decoder);
    }

    public FormatRegistry AddImageEncoder(IImageEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        return Add(_imageEncoders, encoder);
    }

    public IImageEncoder? FindImageEncoder(string formatIdOrExtension)
    {
        if (string.IsNullOrWhiteSpace(formatIdOrExtension)) return null;
        var encoders = Current.ImageEncoders;
        foreach (var encoder in encoders)
        {
            if (encoder.FormatId.Equals(formatIdOrExtension, StringComparison.OrdinalIgnoreCase))
                return encoder;
        }
        return FindSingleByExtension(encoders, formatIdOrExtension, static e => e.SupportedExtensions);
    }

    public IEnumerable<IImageEncoder> EncodersForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return [];
        return FilterByExtension(Current.ImageEncoders, extension, static e => e.SupportedExtensions);
    }

    public FormatRegistry AddAudioDecoder(IAudioDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        return AddProbe(_audio, decoder);
    }

    public FormatRegistry AddSpriteMetadataReader(ISpriteMetadataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return AddProbe(_spriteMetadata, reader);
    }

    public FormatRegistry AddTextDecoder(ITextDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        return AddProbe(_texts, decoder);
    }

    public FormatRegistry AddTextEncoder(ITextEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        return Add(_textEncoders, encoder);
    }

    public ITextEncoder? FindTextEncoder(string formatIdOrExtension)
    {
        if (string.IsNullOrWhiteSpace(formatIdOrExtension)) return null;
        var encoders = Current.TextEncoders;
        foreach (var encoder in encoders)
        {
            if (encoder.FormatId.Equals(formatIdOrExtension, StringComparison.OrdinalIgnoreCase))
                return encoder;
        }
        return FindSingleByExtension(encoders, formatIdOrExtension, static e => e.SupportedExtensions);
    }

    public IEnumerable<ITextEncoder> TextEncodersForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return [];
        return FilterByExtension(Current.TextEncoders, extension, static e => e.SupportedExtensions);
    }

    public FormatRegistry AddAnimationProvider(ISkeletonAnimationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return AddProbe(_animations, provider);
    }

    private FormatRegistry Add<T>(List<T> list, T item)
    {
        lock (_gate)
        {
            list.Add(item);
            _current = null;
        }
        return this;
    }

    private FormatRegistry AddProbe<T>(List<(T Probe, int Ordinal)> list, T item) where T : class, IFormatProbe
    {
        lock (_gate)
        {
            list.Add((item, _nextOrdinal++));
            _current = null;
        }
        return this;
    }

    private static T? FindSingleByExtension<T>(
        T[] items,
        string extension,
        Func<T, IReadOnlyList<string>> getExtensions) where T : class
    {
        string key = NormalizeExtensionKey(extension);
        T? found = null;
        foreach (var item in items)
        {
            if (!ContainsExtension(getExtensions(item), key)) continue;
            if (found is not null) return null;
            found = item;
        }
        return found;
    }

    private static IEnumerable<T> FilterByExtension<T>(
        T[] items,
        string extension,
        Func<T, IReadOnlyList<string>> getExtensions) where T : class
    {
        string key = NormalizeExtensionKey(extension);
        return items.Where(item => ContainsExtension(getExtensions(item), key));
    }

    private static string NormalizeExtensionKey(string extension) => "." + extension.Trim().TrimStart('.');

    private static bool ContainsExtension(IReadOnlyList<string> extensions, string key)
    {
        for (int i = 0; i < extensions.Count; i++)
        {
            if (extensions[i].Equals(key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // A snapshot is one registration version. Readers retain it for an entire pass, including
    // all categories in ProbeAll and all public list properties.
    private Snapshot Current
    {
        get
        {
            if (_current is { } snapshot) return snapshot;
            lock (_gate) return _current ??= new Snapshot(this);
        }
    }

    private sealed class Snapshot
    {
        public ProbeList<IArchiveFormat> Archives { get; }
        public ProbeList<IImageDecoder> Images { get; }
        public ProbeList<IAudioDecoder> Audio { get; }
        public ProbeList<ISpriteMetadataReader> SpriteMetadata { get; }
        public ProbeList<ITextDecoder> Texts { get; }
        public ProbeList<ISkeletonAnimationProvider> Animations { get; }

        public IArchiveWriter[] Writers { get; }
        public ReadOnlyCollection<IArchiveWriter> ReadOnlyWriters { get; }
        public IImageEncoder[] ImageEncoders { get; }
        public ReadOnlyCollection<IImageEncoder> ReadOnlyImageEncoders { get; }
        public ITextEncoder[] TextEncoders { get; }
        public ReadOnlyCollection<ITextEncoder> ReadOnlyTextEncoders { get; }

        public Snapshot(FormatRegistry registry)
        {
            Archives = new(registry._archives);
            Images = new(registry._images);
            Audio = new(registry._audio);
            SpriteMetadata = new(registry._spriteMetadata);
            Texts = new(registry._texts);
            Animations = new(registry._animations);

            Writers = registry._writers.ToArray();
            ReadOnlyWriters = Array.AsReadOnly(Writers);
            ImageEncoders = registry._imageEncoders.ToArray();
            ReadOnlyImageEncoders = Array.AsReadOnly(ImageEncoders);
            TextEncoders = registry._textEncoders.ToArray();
            ReadOnlyTextEncoders = Array.AsReadOnly(TextEncoders);
        }
    }

    private sealed class ProbeList<T> where T : class, IFormatProbe
    {
        public T[] Items { get; }
        public int[] Ordinals { get; }
        public ReadOnlyCollection<T> ReadOnlyItems { get; }
        public Lazy<DispatchIndex> Index { get; }

        public ProbeList(List<(T Probe, int Ordinal)> entries)
        {
            int count = entries.Count;
            Items = new T[count];
            Ordinals = new int[count];
            for (int i = 0; i < count; i++)
            {
                Items[i] = entries[i].Probe;
                Ordinals[i] = entries[i].Ordinal;
            }
            ReadOnlyItems = Array.AsReadOnly(Items);
            Index = new(() => new DispatchIndex(Items));
        }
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
        DispatchKey key = default;
        bool hasKey = !linear && DispatchKey.TryRead(virtualName, source, limits, out key);
        var collector = new MatchCollector();
        int count = 0;
        ScanAll(snapshot.Archives, virtualName, source, limits, hasKey, key, ref collector, ref count);
        ScanAll(snapshot.Images, virtualName, source, limits, hasKey, key, ref collector, ref count);
        ScanAll(snapshot.Audio, virtualName, source, limits, hasKey, key, ref collector, ref count);
        ScanAll(snapshot.SpriteMetadata, virtualName, source, limits, hasKey, key, ref collector, ref count);
        ScanAll(snapshot.Texts, virtualName, source, limits, hasKey, key, ref collector, ref count);
        ScanAll(snapshot.Animations, virtualName, source, limits, hasKey, key, ref collector, ref count);
        calls = count;
        return collector.ToSortedArray();
    }

    private static (T Probe, FormatProbeResult Result)? MatchBest<T>(
        ProbeList<T> probes, string name, IBinarySource source, ResourceLimits limits, bool linear = false)
        where T : class, IFormatProbe
    {
        using var prefix = probes.Items.Length > 1 ? ProbeSource.Wrap(source, limits) : null;
        source = prefix ?? source;
        DispatchKey key = default;
        bool hasKey = !linear && probes.Items.Length > 0 && DispatchKey.TryRead(name, source, limits, out key);
        return ScanBest(probes, name, source, limits, hasKey, key);
    }

    private static (T Probe, FormatProbeResult Result)? ScanBest<T>(
        ProbeList<T> probes, string name, IBinarySource source, ResourceLimits limits, bool hasKey, DispatchKey key)
        where T : class, IFormatProbe
    {
        T? best = null;
        FormatProbeResult? bestResult = null;
        var items = probes.Items;

        if (!hasKey)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (TryProbe(items[i], name, source, limits, out var res) &&
                    (bestResult is null || res.Confidence > bestResult.Confidence))
                {
                    best = items[i];
                    bestResult = res;
                }
            }
        }
        else
        {
            var index = probes.Index.Value;
            int size = index.Fallback.Length;
            Span<ulong> bits = size <= 128 ? stackalloc ulong[size] : new ulong[size];
            index.Select(key, bits);
            // A bit per registration deduplicates overlapping buckets. Low bits come first
            // so equal confidences resolve exactly as in a linear scan.
            for (int i = 0; i < bits.Length; i++)
            {
                for (ulong word = bits[i]; word != 0; word &= word - 1)
                {
                    int slot = i * 64 + BitOperations.TrailingZeroCount(word);
                    if (key.Length < index.MinLengths[slot]) continue;
                    if (TryProbe(items[slot], name, source, limits, out var res) &&
                        (bestResult is null || res.Confidence > bestResult.Confidence))
                    {
                        best = items[slot];
                        bestResult = res;
                    }
                }
            }
        }

        return best is not null && bestResult is not null ? (best, bestResult) : null;
    }

    private static void ScanAll<T>(
        ProbeList<T> probes,
        string name,
        IBinarySource source,
        ResourceLimits limits,
        bool hasKey,
        DispatchKey key,
        ref MatchCollector collector,
        ref int calls) where T : class, IFormatProbe
    {
        var items = probes.Items;
        var ordinals = probes.Ordinals;

        if (!hasKey)
        {
            calls += items.Length;
            for (int i = 0; i < items.Length; i++)
            {
                if (TryProbe(items[i], name, source, limits, out var res))
                    collector.Add(items[i], res, ordinals[i]);
            }
        }
        else
        {
            var index = probes.Index.Value;
            int size = index.Fallback.Length;
            Span<ulong> bits = size <= 128 ? stackalloc ulong[size] : new ulong[size];
            index.Select(key, bits);
            for (int i = 0; i < bits.Length; i++)
            {
                for (ulong word = bits[i]; word != 0; word &= word - 1)
                {
                    int slot = i * 64 + BitOperations.TrailingZeroCount(word);
                    if (key.Length < index.MinLengths[slot]) continue;
                    calls++;
                    if (TryProbe(items[slot], name, source, limits, out var res))
                        collector.Add(items[slot], res, ordinals[slot]);
                }
            }
        }
    }

    private static bool TryProbe<T>(
        T probe,
        string name,
        IBinarySource source,
        ResourceLimits limits,
        out FormatProbeResult result) where T : class, IFormatProbe
    {
        try
        {
            result = probe.Probe(name, source, limits);
            return result.IsMatch;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Keep probing other candidates when a single probe rejects malformed data.
            result = null!;
            return false;
        }
    }

    private struct MatchCollector
    {
        private int _count;
        private (IFormatProbe Probe, FormatProbeResult Result, int Ordinal) _first;
        private (IFormatProbe Probe, FormatProbeResult Result, int Ordinal) _second;
        private List<(IFormatProbe Probe, FormatProbeResult Result, int Ordinal)>? _list;

        public void Add(IFormatProbe probe, FormatProbeResult result, int ordinal)
        {
            var entry = (probe, result, ordinal);
            if (_count == 0)
            {
                _first = entry;
            }
            else if (_count == 1)
            {
                _second = entry;
            }
            else
            {
                if (_list is null)
                {
                    _list = new(8) { _first, _second };
                }
                _list.Add(entry);
            }
            _count++;
        }

        public readonly (IFormatProbe Probe, FormatProbeResult Result)[] ToSortedArray()
        {
            if (_count == 0)
                return [];
            if (_count == 1)
                return [(_first.Probe, _first.Result)];
            if (_count == 2)
            {
                return CompareMatches(_first, _second) <= 0
                    ? [(_first.Probe, _first.Result), (_second.Probe, _second.Result)]
                    : [(_second.Probe, _second.Result), (_first.Probe, _first.Result)];
            }

            var list = _list!;
            list.Sort(static (a, b) => CompareMatches(a, b));
            var result = new (IFormatProbe Probe, FormatProbeResult Result)[list.Count];
            for (int i = 0; i < list.Count; i++)
                result[i] = (list[i].Probe, list[i].Result);
            return result;
        }

        private static int CompareMatches(
            (IFormatProbe Probe, FormatProbeResult Result, int Ordinal) a,
            (IFormatProbe Probe, FormatProbeResult Result, int Ordinal) b)
        {
            int cmp = b.Result.Confidence.CompareTo(a.Result.Confidence);
            return cmp != 0 ? cmp : a.Ordinal.CompareTo(b.Ordinal);
        }
    }

    private readonly ref struct DispatchKey(long length, uint header, ReadOnlySpan<char> extension)
    {
        public readonly long Length = length;
        public readonly uint Header = header;
        public readonly ReadOnlySpan<char> Extension = extension;

        public static bool TryRead(string name, IBinarySource source, ResourceLimits limits, out DispatchKey key)
        {
            try
            {
                long length = source.Length;
                int count = (int)Math.Min(4, length);
                if (count > limits.MaxProbeBytes)
                {
                    key = default;
                    return false;
                }
                Span<byte> header = stackalloc byte[4];
                header.Clear();
                if (count > 0) source.ReadExactlyAt(0, header[..count]);
                key = new DispatchKey(
                    length,
                    BinaryPrimitives.ReadUInt32LittleEndian(header),
                    Path.GetExtension(name.AsSpan()));
                return true;
            }
            catch
            {
                // An optional header read can fail even when a shorter or unrelated probe succeeds.
                key = default;
                return false;
            }
        }
    }

    private sealed class DispatchIndex
    {
        private readonly Dictionary<uint, int[]> _dwords;
        private readonly Dictionary<ushort, int[]> _words;
        private readonly Dictionary<string, int[]> _extensions;
        public ulong[] Fallback { get; }
        public long[] MinLengths { get; }

        public DispatchIndex(IFormatProbe[] probes)
        {
            var dwords = new Dictionary<uint, List<int>>();
            var words = new Dictionary<ushort, List<int>>();
            var extensions = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            Fallback = new ulong[(probes.Length + 63) / 64];
            MinLengths = new long[probes.Length];
            for (int i = 0; i < probes.Length; i++)
            {
                var hints = (probes[i] as IFormatProbeHints)?.ProbeHints ?? FormatProbeHints.None;
                MinLengths[i] = hints.MinLength;
                if (hints.MagicDwordsLE is { } magicDwords)
                    foreach (var magic in magicDwords) AddBucket(dwords, magic, i);
                if (hints.MagicWordsLE is { } magicWords)
                    foreach (var magic in magicWords) AddBucket(words, magic, i);

                if (hints.RequiresKnownExtension)
                {
                    var knownExtensions = probes[i].KnownExtensions;
                    if (knownExtensions.Count == 0) Mark(Fallback, i);
                    foreach (var extension in knownExtensions)
                    {
                        string suffix = extension.TrimStart('.');
                        if (suffix.Length == 0) Mark(Fallback, i);
                        else AddBucket(extensions, "." + suffix, i);
                    }
                }
                else if (hints.MagicDwordsLE is not { Count: > 0 } && hints.MagicWordsLE is not { Count: > 0 })
                    Mark(Fallback, i);
            }

            _dwords = Freeze(dwords);
            _words = Freeze(words);
            _extensions = Freeze(extensions, StringComparer.OrdinalIgnoreCase);
        }

        private static void AddBucket<TKey>(Dictionary<TKey, List<int>> buckets, TKey key, int slot) where TKey : notnull
        {
            if (!buckets.TryGetValue(key, out var bucket)) buckets[key] = bucket = [];
            if (bucket.Count == 0 || bucket[^1] != slot)
                bucket.Add(slot);
        }

        private static Dictionary<TKey, int[]> Freeze<TKey>(
            Dictionary<TKey, List<int>> source,
            IEqualityComparer<TKey>? comparer = null) where TKey : notnull
        {
            var frozen = new Dictionary<TKey, int[]>(source.Count, comparer);
            foreach (var (key, list) in source)
                frozen[key] = [.. list];
            return frozen;
        }

        public void Select(DispatchKey key, Span<ulong> bits)
        {
            Fallback.CopyTo(bits);
            if (key.Length >= 4 && _dwords.Count > 0 && _dwords.TryGetValue(key.Header, out var dwords))
                foreach (int slot in dwords) Mark(bits, slot);
            if (key.Length >= 2 && _words.Count > 0 && _words.TryGetValue((ushort)key.Header, out var words))
                foreach (int slot in words) Mark(bits, slot);
            if (!key.Extension.IsEmpty && _extensions.Count > 0 &&
                _extensions.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key.Extension, out var extensions))
                foreach (int slot in extensions) Mark(bits, slot);
        }

        private static void Mark(Span<ulong> bits, int slot) => bits[slot / 64] |= 1UL << (slot % 64);
    }
}
