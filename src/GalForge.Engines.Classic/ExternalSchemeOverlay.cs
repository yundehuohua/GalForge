using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GalForge.Infrastructure.Catalog;

namespace GalForge.Engines.Classic;

public static class ExternalSchemeOverlay
{
    private const int MaxMergeDepth = 32;

    private sealed class OverlaySnapshot(IReadOnlyDictionary<string, JsonElement> externalByTag)
    {
        public static readonly OverlaySnapshot Empty =
            new(new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase));

        public IReadOnlyDictionary<string, JsonElement> ExternalByTag { get; } = externalByTag;
        public ConcurrentDictionary<string, JsonElement> MergedCache { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class OwnerState
    {
        public long Generation = long.MinValue;
        public bool Detached;
        public OverlaySnapshot Snapshot = OverlaySnapshot.Empty;
    }

    private sealed record Publication(long Generation, OverlaySnapshot Snapshot);
    private static readonly object Gate = new();
    private static readonly object LegacyOwner = new();
    private static readonly ConditionalWeakTable<object, OwnerState> Owners = new();
    private static readonly List<OwnerState> ActiveOwners = [];
    private static volatile Publication _current = new(0, OverlaySnapshot.Empty);
    private static long _legacyGeneration;

    [ThreadStatic] private static bool _suppressed;

    internal static bool SuppressForCurrentThread => _suppressed;

    internal static IDisposable BeginSuppressOverlay()
    {
        var scope = new SuppressionScope(_suppressed);
        _suppressed = true;
        return scope;
    }

    private sealed class SuppressionScope(bool previous) : IDisposable
    {
        public void Dispose() => _suppressed = previous;
    }

    private static OverlaySnapshot CurrentSnapshot => _suppressed ? OverlaySnapshot.Empty : _current.Snapshot;

    public static long Generation => _current.Generation;
    public static int ActiveTagCount => CurrentSnapshot.ExternalByTag.Count;

    public static void ApplyPacks(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? packEngineSchemes)
    {
        if (packEngineSchemes is JsonSchemeCatalog.EngineSchemeSnapshot snapshot)
            ApplyPacks(snapshot.Owner, snapshot.Generation, snapshot);
        else
            ApplyPacks(LegacyOwner, Interlocked.Increment(ref _legacyGeneration), packEngineSchemes);
    }

    public static void ApplyPacks(object owner, long generation,
        IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? packEngineSchemes)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (Gate)
        {
            if (!Owners.TryGetValue(owner, out var state))
            {
                state = new OwnerState();
                Owners.Add(owner, state);
                if (owner is JsonSchemeCatalog catalog)
                {
                    catalog.Disposed += DetachOwner;
                    if (catalog.IsDisposed)
                    {
                        catalog.Disposed -= DetachOwner;
                        state.Detached = true;
                    }
                }
            }
            if (state.Detached || generation <= state.Generation) return;
            var snapshot = BuildSnapshot(packEngineSchemes);
            state.Generation = generation;
            state.Snapshot = snapshot;
            if (snapshot == OverlaySnapshot.Empty) ActiveOwners.Remove(state);
            else if (!ActiveOwners.Contains(state)) ActiveOwners.Add(state);
            PublishActive();
        }
    }

    public static void DetachOwner(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (Gate)
        {
            var state = Owners.GetOrCreateValue(owner);
            state.Detached = true;
            state.Snapshot = OverlaySnapshot.Empty;
            if (owner is JsonSchemeCatalog catalog) catalog.Disposed -= DetachOwner;
            if (ActiveOwners.Remove(state)) PublishActive();
        }
    }

    private static void PublishActive()
    {
        var snapshot = ActiveOwners.LastOrDefault()?.Snapshot ?? OverlaySnapshot.Empty;
        if (snapshot != _current.Snapshot) _current = new(_current.Generation + 1, snapshot);
    }

    public static void Clear()
    {
        lock (Gate)
        {
            foreach (var state in ActiveOwners) state.Snapshot = OverlaySnapshot.Empty;
            ActiveOwners.Clear();
            PublishActive();
        }
    }

    private static OverlaySnapshot BuildSnapshot(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? packs)
    {
        if (packs is not { Count: > 0 }) return OverlaySnapshot.Empty;
        var groups = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs)
        {
            if (pack is null) continue;
            foreach (var (name, value) in pack)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (name.Trim().Equals("Schemes", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var child in value.EnumerateObject()) Add(child.Name, child.Value);
                }
                else Add(name, value);
            }
        }

        return groups.Count == 0 ? OverlaySnapshot.Empty : new OverlaySnapshot(
            groups.ToDictionary(static p => p.Key, static p => Merge(p.Value), StringComparer.OrdinalIgnoreCase));

        void Add(string name, JsonElement value)
        {
            if (string.IsNullOrWhiteSpace(name) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
            string tag = name.Trim();
            if (!groups.TryGetValue(tag, out var list)) groups.Add(tag, list = []);
            list.Add(value);
        }
    }

    internal static bool TryGetOverlayScheme(string tag, out JsonElement element)
        => CurrentSnapshot.ExternalByTag.TryGetValue(tag, out element);

    internal static bool TryGetMergedScheme(string tag, JsonElement? builtIn, out JsonElement merged)
    {
        OverlaySnapshot snap = CurrentSnapshot;
        if (!snap.ExternalByTag.TryGetValue(tag, out JsonElement external))
        {
            if (builtIn.HasValue)
            {
                merged = builtIn.Value;
                return true;
            }

            merged = default;
            return false;
        }

        if (!builtIn.HasValue)
        {
            merged = external;
            return true;
        }

        merged = snap.MergedCache.GetOrAdd(tag, _ => Merge([builtIn.Value, external]));
        return true;
    }

    private static JsonElement Merge(List<JsonElement> values)
    {
        if (values.Count == 1) return values[0].Clone();
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteMerged(writer, values, null, 0);
        using var doc = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = MaxMergeDepth + 4 });
        return doc.RootElement.Clone();
    }

    // Resolve type changes in pack order, then write each surviving object or array just once.
    private static void WriteMerged(Utf8JsonWriter writer, List<JsonElement> values, string? name, int depth)
    {
        bool candidates = depth == 1 &&
            (string.Equals(name, "KnownSchemes", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(name, "KnownKeys", StringComparison.OrdinalIgnoreCase));
        int start = 0;
        bool? numeric = null;
        for (int i = 1; i < values.Count && depth <= MaxMergeDepth; i++)
        {
            JsonElement next = values[i];
            if (next.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            JsonElement first = values[start];
            if (first.ValueKind == JsonValueKind.Object) break;
            if (first.ValueKind == JsonValueKind.Array)
            {
                if (candidates) break;
                if (next.ValueKind == JsonValueKind.Array)
                {
                    if (next.GetArrayLength() == 0) continue;
                    numeric ??= ContainsNumber(first);
                    if (!numeric.Value && !ContainsNumber(next)) continue;
                }
                else if (!IsBase64Payload(next)) continue;
            }
            start = i;
            numeric = null;
        }

        var head = values[start];
        if (start == values.Count - 1 || depth > MaxMergeDepth)
        {
            head.WriteTo(writer);
            return;
        }
        if (head.ValueKind == JsonValueKind.Object)
        {
            var children = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
            for (int i = start; i < values.Count; i++)
            {
                if (values[i].ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in values[i].EnumerateObject())
                {
                    if (i != start && prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (!children.TryGetValue(prop.Name, out var list)) children.Add(prop.Name, list = []);
                    list.Add(prop.Value);
                }
            }
            writer.WriteStartObject();
            foreach (var (property, parts) in children)
            {
                writer.WritePropertyName(property);
                WriteMerged(writer, parts, property, depth + 1);
            }
            writer.WriteEndObject();
        }
        else if (head.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            for (int i = start; i < values.Count; i++)
            {
                if (values[i].ValueKind != JsonValueKind.Array) continue;
                foreach (var item in values[i].EnumerateArray()) item.WriteTo(writer);
            }
            writer.WriteEndArray();
        }
        else head.WriteTo(writer);
    }

    private static bool ContainsNumber(JsonElement array)
    {
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number)
                return true;
        }
        return false;
    }

    private static bool IsBase64Payload(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return true;
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty("$b64", out JsonElement b64) &&
               b64.ValueKind == JsonValueKind.String;
    }
}
