using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>Resolve ambiguous source-table order once, before the user starts editing.</summary>
public static class SpriteLayerOrder
{
    private enum Part { Unknown, Body, Clothing, Face, Detail }

    private readonly record struct Bounds(int X, int Y, int Width, int Height)
    {
        public long Area => (long)Width * Height;

        public bool ContainsPatch(Bounds patch) =>
            patch.Area > 0 && patch.Area <= Area / 4 &&
            patch.X >= X && patch.Y >= Y &&
            (long)patch.X + patch.Width <= (long)X + Width &&
            (long)patch.Y + patch.Height <= (long)Y + Height;
    }

    public static SpriteCompositionDefinition ArrangeImport(SpriteCompositionDefinition source)
    {
        if (source.Layers.Count < 2 || source.VariantAxes is { Count: > 0 } || source.Metadata?.ContainsKey("explicit_z") == true ||
            source.Layers.Any(l => l.Metadata?.ContainsKey("diff_id") == true))
            return source;

        var layers = source.Layers.OrderBy(l => l.ZIndex).ToArray();
        var groups = source.Groups.ToDictionary(g => g.GroupId);
        var parts = layers.Select(l => Identify(l, groups)).ToArray();
        if (source.SourceFormatId is not null)
            InferFromBounds(layers, parts);
        if (!ArrangeParts(layers, parts)) return source;
        for (int i = 0; i < layers.Length; i++) layers[i] = layers[i] with { ZIndex = i };
        return source with { Layers = layers };
    }

    public static void ArrangeLooseLayers<T>(IList<T> layers, Func<T, string> name)
    {
        if (layers.Count < 2) return;
        ArrangeParts(layers, layers.Select(l => ToPart(SpritePartNames.Classify(name(l)))).ToArray());
    }

    private static bool ArrangeParts<T>(IList<T> layers, Part[] parts)
    {
        // Only exchange slots belonging to identified parts. Preserve source order
        // among variants and leave unrelated backgrounds, effects and masks in place.
        Part previous = Part.Unknown;
        bool inverted = false;
        foreach (var part in parts)
        {
            if (part == Part.Unknown) continue;
            if (part < previous) { inverted = true; break; }
            previous = part;
        }
        if (!inverted) return false;
        var slots = Enumerable.Range(0, layers.Count).Where(i => parts[i] != Part.Unknown).ToArray();
        var ordered = slots.OrderBy(i => parts[i]).Select(i => layers[i]).ToArray();
        for (int i = 0; i < slots.Length; i++) layers[slots[i]] = ordered[i];
        return true;
    }

    private static Part Identify(SpriteLayerDefinition layer, Dictionary<string, SpriteGroupDefinition> groups)
    {
        string? role = SpritePartNames.Classify(layer.DisplayName);
        string? parent = layer.GroupId;
        for (int depth = 0; role is null && depth < 32 && parent is not null &&
             groups.TryGetValue(parent, out var group); depth++)
        {
            role = SpritePartNames.Classify(group.DisplayName);
            if (role == "姿势") return Part.Unknown; // A pose folder can contain every part.
            parent = group.ParentGroupId;
        }
        return ToPart(role);
    }

    private static Part ToPart(string? role) => role switch
    {
        "身体" or "姿势" => Part.Body,
        "服装" => Part.Clothing,
        "表情" => Part.Face,
        "眼睛" or "嘴型" or "眉毛" or "脸红" or "眼镜" or "配饰" or "帽子" => Part.Detail,
        _ => Part.Unknown
    };

    private static void InferFromBounds(SpriteLayerDefinition[] layers, Part[] parts)
    {
        // Numeric IDs are common in sprite tables. Look for a large containing
        // image plus named or repeated small patches, never sort by size alone.
        var bounds = new Bounds[layers.Length];
        var seen = new HashSet<Bounds>();
        var repeated = new HashSet<Bounds>();
        int largest = -1;
        for (int i = 0; i < layers.Length; i++)
        {
            var layer = layers[i];
            if (!int.TryParse(layer.Metadata?.GetValueOrDefault("width"), out int w) || w <= 0 ||
                !int.TryParse(layer.Metadata?.GetValueOrDefault("height"), out int h) || h <= 0)
                continue;
            bounds[i] = new(layer.OffsetX, layer.OffsetY, w, h);
            if (!seen.Add(bounds[i])) repeated.Add(bounds[i]);
            if ((parts[i] is Part.Unknown or Part.Body or Part.Clothing) &&
                (largest < 0 || bounds[i].Area > bounds[largest].Area))
                largest = i;
        }
        if (largest < 0) return;
        var basis = bounds[largest];
        bool foundPatch = false;
        for (int i = 0; i < bounds.Length; i++)
        {
            if (!basis.ContainsPatch(bounds[i])) continue;
            if (parts[i] == Part.Unknown && (repeated.Contains(bounds[i]) || parts[largest] == Part.Body))
                parts[i] = Part.Face;
            if (parts[i] is Part.Face or Part.Detail) foundPatch = true;
        }
        if (!foundPatch) return;
        for (int i = 0; i < bounds.Length; i++)
            if (parts[i] == Part.Unknown && bounds[i] == basis)
                parts[i] = Part.Body;
    }
}
