using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>
/// Exposes the variant axes, outfit-scoped choices, and template tokens modeled by
/// <see cref="SpriteVariantTree"/> so UI pickers and batch filters stay in sync with exports.
/// </summary>
public static class SpriteVariantInspector
{
    public static SpriteVariantInspection Inspect(SpriteCompositionDefinition definition, bool inferGroups) =>
        new SpriteVariantTree(definition, inferGroups, filter: null, collectAxes: true).BuildInspection();

    public static IReadOnlySet<string> ResolveActiveManagedLayers(
        SpriteVariantInspection inspection,
        IReadOnlyDictionary<string, string> selectedKeyByAxisId,
        string? activeOutfit = null)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        string? resolvedOutfit = activeOutfit;
        if (resolvedOutfit is null)
        {
            var outfitAxis = inspection.Axes.FirstOrDefault(a => !a.ScopedByOutfit && a.Options.Any(o => o.Outfit is not null));
            if (outfitAxis is not null && selectedKeyByAxisId.TryGetValue(outfitAxis.Id, out var outfitKey))
            {
                resolvedOutfit = outfitAxis.Options.FirstOrDefault(o => string.Equals(o.Key, outfitKey, StringComparison.Ordinal))?.Outfit;
            }
        }

        foreach (var axis in inspection.Axes)
        {
            selectedKeyByAxisId.TryGetValue(axis.Id, out var key);
            var pool = axis.ScopedByOutfit && resolvedOutfit is not null
                ? axis.Options.Where(o => string.Equals(o.Outfit, resolvedOutfit, StringComparison.Ordinal)).ToArray()
                : axis.Options;
            if (pool.Count == 0) pool = axis.Options;
            var chosen = pool.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.Ordinal))
                         ?? pool.FirstOrDefault();
            if (chosen is null) continue;
            foreach (var id in chosen.LayerIds) active.Add(id);
        }
        return active;
    }

    public static IReadOnlyDictionary<string, string> InferSelectionFromLayers(
        SpriteVariantInspection inspection,
        IReadOnlyList<SpriteLayerDefinition> layers)
    {
        var visible = layers.Where(l => l.Visible).Select(l => l.LayerId).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static SpriteVariantOptionInfo? BestOption(IReadOnlyList<SpriteVariantOptionInfo> options, HashSet<string> visibleIds)
        {
            if (options.Count == 0) return null;
            return options
                .Select((opt, index) =>
                {
                    int hits = opt.LayerIds.Count(visibleIds.Contains);
                    int missing = opt.LayerIds.Count - hits;
                    // Prefer options with full overlap; among full matches prefer more layers, then earlier entry.
                    return (Option: opt, Hits: hits, Missing: missing, Index: index);
                })
                .OrderBy(x => x.Hits == 0 && !x.Option.IsEmpty ? 1 : 0)
                .ThenBy(x => x.Missing)
                .ThenByDescending(x => x.Hits)
                .ThenBy(x => x.Index)
                .First().Option;
        }

        string? activeOutfit = null;
        foreach (var axis in inspection.Axes.Where(a => !a.ScopedByOutfit))
        {
            var chosen = BestOption(axis.Options, visible);
            if (chosen is null) continue;
            result[axis.Id] = chosen.Key;
            if (activeOutfit is null && chosen.Outfit is not null)
                activeOutfit = chosen.Outfit;
        }

        foreach (var axis in inspection.Axes.Where(a => a.ScopedByOutfit))
        {
            var pool = activeOutfit is not null
                ? axis.Options.Where(o => string.Equals(o.Outfit, activeOutfit, StringComparison.Ordinal)).ToArray()
                : axis.Options;
            var chosen = BestOption(pool.Count > 0 ? pool : axis.Options, visible);
            if (chosen is not null)
                result[axis.Id] = chosen.Key;
        }
        return result;
    }
}
