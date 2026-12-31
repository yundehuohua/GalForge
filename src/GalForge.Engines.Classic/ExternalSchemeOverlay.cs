using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;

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

    private static OverlaySnapshot _snapshot = OverlaySnapshot.Empty;

    public static int ActiveTagCount => Volatile.Read(ref _snapshot).ExternalByTag.Count;

    public static void ApplyPacks(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? packEngineSchemes)
    {
        if (packEngineSchemes is null || packEngineSchemes.Count == 0)
        {
            Clear();
            return;
        }

        var byTag = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (IReadOnlyDictionary<string, JsonElement> pack in packEngineSchemes)
        {
            if (pack is null) continue;
            foreach (var (rawKey, rawValue) in pack)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                if (rawValue.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;

                string key = rawKey.Trim();
                if (string.Equals(key, "Schemes", StringComparison.OrdinalIgnoreCase) &&
                    rawValue.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty inner in rawValue.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(inner.Name)) continue;
                        if (inner.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
                        AddOrMergeTag(byTag, inner.Name.Trim(), inner.Value);
                    }
                }
                else
                {
                    AddOrMergeTag(byTag, key, rawValue);
                }
            }
        }

        Volatile.Write(ref _snapshot, byTag.Count == 0 ? OverlaySnapshot.Empty : new OverlaySnapshot(byTag));
    }

    public static void Clear() => Volatile.Write(ref _snapshot, OverlaySnapshot.Empty);

    internal static bool TryGetOverlayScheme(string tag, out JsonElement element)
        => Volatile.Read(ref _snapshot).ExternalByTag.TryGetValue(tag, out element);

    internal static bool TryGetMergedScheme(string tag, JsonElement? builtIn, out JsonElement merged)
    {
        OverlaySnapshot snap = Volatile.Read(ref _snapshot);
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

        merged = snap.MergedCache.GetOrAdd(tag, _ => MergeToClonedElement(builtIn.Value, external));
        return true;
    }

    // Lookup helper for external Kirikiri XP3 extra scheme definitions provided by community packs.
    internal static IReadOnlyList<JsonElement> GetExternalXp3ExtraSchemeEntries()
    {
        OverlaySnapshot snap = Volatile.Read(ref _snapshot);
        var entries = new List<JsonElement>();
        foreach (string tag in new[] { "Xp3ExtraSchemes", "XP3/Extra" })
        {
            if (!snap.ExternalByTag.TryGetValue(tag, out JsonElement el)) continue;
            if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in el.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object) entries.Add(item);
            }
            else if (el.ValueKind == JsonValueKind.Object &&
                     TryGetPropertyIgnoreCase(el, "Schemes", out JsonElement arr) &&
                     arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object) entries.Add(item);
            }
        }
        return entries;
    }

    // Lookup helper for external Lucifen known LPK file keys provided by community packs.
    internal static IReadOnlyDictionary<string, IReadOnlyList<(uint Key1, uint Key2)>> GetExternalLucifenKnownKeys()
    {
        OverlaySnapshot snap = Volatile.Read(ref _snapshot);
        var map = new Dictionary<string, List<(uint Key1, uint Key2)>>(StringComparer.OrdinalIgnoreCase);
        foreach (string tag in new[] { "LucifenKnownKeys", "LPK/Lucifen" })
        {
            if (!snap.ExternalByTag.TryGetValue(tag, out JsonElement root) || root.ValueKind != JsonValueKind.Object)
                continue;

            JsonElement games = TryGetPropertyIgnoreCase(root, "games", out JsonElement nested) &&
                                nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            foreach (JsonProperty game in games.EnumerateObject())
            {
                if (game.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (JsonProperty file in game.Value.EnumerateObject())
                {
                    if (file.Value.ValueKind != JsonValueKind.Array || file.Value.GetArrayLength() < 2) continue;
                    if (!file.Value[0].TryGetUInt32(out uint key1) || !file.Value[1].TryGetUInt32(out uint key2))
                        continue;
                    if (!map.TryGetValue(file.Name, out var list))
                        map[file.Name] = list = [];
                    var pair = (key1, key2);
                    if (!list.Contains(pair)) list.Add(pair);
                }
            }
        }

        return map.ToDictionary(
            static kv => kv.Key,
            static kv => (IReadOnlyList<(uint Key1, uint Key2)>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private static void AddOrMergeTag(Dictionary<string, JsonElement> byTag, string tag, JsonElement value)
    {
        byTag[tag] = byTag.TryGetValue(tag, out JsonElement existing)
            ? MergeToClonedElement(existing, value)
            : value.Clone();
    }

    private static JsonElement MergeToClonedElement(JsonElement baseEl, JsonElement overlayEl)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteMerged(writer, baseEl, overlayEl, propertyName: null, depth: 0);
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = MaxMergeDepth + 4 });
        return doc.RootElement.Clone();
    }

    private static void WriteMerged(
        Utf8JsonWriter writer,
        JsonElement baseEl,
        JsonElement overlayEl,
        string? propertyName,
        int depth)
    {
        if (depth > MaxMergeDepth || overlayEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            baseEl.WriteTo(writer);
            return;
        }

        if (baseEl.ValueKind == JsonValueKind.Object && overlayEl.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var overlayProps = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in overlayEl.EnumerateObject())
            {
                overlayProps[prop.Name] = prop.Value;
            }

            foreach (JsonProperty prop in baseEl.EnumerateObject())
            {
                writer.WritePropertyName(prop.Name);
                if (overlayProps.TryGetValue(prop.Name, out JsonElement overlayChild))
                {
                    consumed.Add(prop.Name);
                    WriteMerged(writer, prop.Value, overlayChild, prop.Name, depth + 1);
                }
                else
                {
                    prop.Value.WriteTo(writer);
                }
            }

            foreach (JsonProperty prop in overlayEl.EnumerateObject())
            {
                if (consumed.Contains(prop.Name)) continue;
                if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
                writer.WritePropertyName(prop.Name);
                prop.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
            return;
        }

        if (baseEl.ValueKind == JsonValueKind.Array && overlayEl.ValueKind == JsonValueKind.Array)
        {
            bool isCandidateCollection =
                depth == 1 &&
                (string.Equals(propertyName, "KnownSchemes", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(propertyName, "KnownKeys", StringComparison.OrdinalIgnoreCase));
            bool hasNumbers = ContainsNumber(baseEl) || ContainsNumber(overlayEl);

            if (isCandidateCollection || !hasNumbers)
            {
                writer.WriteStartArray();
                foreach (JsonElement item in baseEl.EnumerateArray())
                    item.WriteTo(writer);
                foreach (JsonElement item in overlayEl.EnumerateArray())
                    item.WriteTo(writer);
                writer.WriteEndArray();
            }
            else if (overlayEl.GetArrayLength() > 0)
            {
                overlayEl.WriteTo(writer);
            }
            else
            {
                baseEl.WriteTo(writer);
            }

            return;
        }

        if (baseEl.ValueKind == JsonValueKind.Object)
        {
            baseEl.WriteTo(writer);
            return;
        }

        if (baseEl.ValueKind == JsonValueKind.Array)
        {
            bool isCandidateCollection =
                depth == 1 &&
                (string.Equals(propertyName, "KnownSchemes", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(propertyName, "KnownKeys", StringComparison.OrdinalIgnoreCase));
            if (!isCandidateCollection && IsBase64Payload(overlayEl))
            {
                overlayEl.WriteTo(writer);
            }
            else
            {
                baseEl.WriteTo(writer);
            }

            return;
        }

        overlayEl.WriteTo(writer);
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

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value))
            return true;
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
