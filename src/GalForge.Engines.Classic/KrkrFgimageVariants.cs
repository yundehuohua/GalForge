namespace GalForge.Engines.Classic;

public sealed partial class KrkrFgimageMetadataReader
{
    private static async ValueTask<SpriteCompositionDefinition> ReadVariantTableAsync(
        SpriteCompositionDefinition sprite, OperationContext context, bool sinfo = false)
    {
        if (context.CompanionResolver is not { } resolver || sprite.Layers.Count < 2) return sprite;
        var stem = sprite.Name;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var filename = stem + (sinfo ? ".sinfo" : "_info.txt");
            try
            {
                var opened = await resolver.TryOpenCompanionAsync(filename, context).ConfigureAwait(false);
                if (opened.IsSuccess)
                {
                    await using var source = opened.Value;
                    var text = Text(source, context.Limits.MaxMetadataBytes);
                    if (ParseVariants(sprite, text, context, sinfo) is { } result) return result;
                }
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                // A broken optional table must not make the original layer list unusable.
                context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.MalformedData,
                    "立绘组合表无法读取，已保留原始图层。", filename));
            }
            // Resolution suffixes share the source table (name_0.pbd → name.sinfo).
            int split = stem.LastIndexOf('_');
            if (split < 1 || !int.TryParse(stem.AsSpan(split + 1), out _)) return sprite;
            stem = stem[..split];
        }
        return sprite;
    }

    private static SpriteCompositionDefinition? ParseVariants(
        SpriteCompositionDefinition sprite, string text, OperationContext context, bool sinfo)
    {
        var mouths = new Dictionary<string, List<string>>();
        var blushes = new Dictionary<string, List<string>>();
        string? addGroup = null;
        string? blushOff = null;
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var outfits = new Dictionary<(string Name, string Pose), List<string>>();
        var faces = new Dictionary<string, List<string>>();
        var bases = new Dictionary<string, List<string>>();
        using var lines = new StringReader(text);
        int count = 0;
        while (lines.ReadLine() is { } line)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            Size(++count, context.Limits.MaxEntryCount);
            string[] fields = line.TrimEnd('\t').Split('\t', 6);
            switch (fields)
            {
                case ["dress", var outfit, "diff", var pose, var path]:
                    Append(outfits, (outfit, pose), path);
                    break;
                case ["dress", var outfit, "base", var path]:
                    Append(bases, outfit, path);
                    break;
                case ["face", var face, "base", var path]:
                    Append(faces, face, path);
                    break;
                case ["face", var face, var path] when sinfo:
                    Append(faces, face, path);
                    break;
                case ["addgroup", var group] when sinfo:
                    addGroup = group;
                    break;
                case ["add", var code, var path] when sinfo && code.Length > 1 && code[0] == 'm' && addGroup == "m":
                    if (path != "dummy") Append(mouths, code[1..], path);
                    break;
                case ["add", var code, var path] when sinfo && code.Length > 1 && code[0] == 'h' && addGroup == "h":
                    if (path == "dummy") blushOff = code;
                    else Append(blushes, code, path);
                    break;
            }
        }

        void Append<TKey>(Dictionary<TKey, List<string>> map, TKey key, string path) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var rows)) map[key] = rows = [];
            path = path.Replace('\\', '/');
            rows.Add(path);
            referenced.Add(path);
        }

        if ((outfits.Count == 0 && bases.Count == 0) || faces.Count == 0) return null;
        // Some tables append a copy suffix to the mouth name only. Accept the
        // unsuffixed layer only if its full name matches this exact face.
        if (mouths.Count > 0)
        {
            var names = sprite.Layers.Where(l => l.GroupId is null).Select(l => l.DisplayName).ToHashSet();
            foreach (var (code, patches) in mouths)
            {
                if (!faces.TryGetValue(code, out var face)) continue;
                for (int i = 0; i < patches.Count; i++)
                {
                    string patch = patches[i];
                    if (!patch.StartsWith("mouth_", StringComparison.Ordinal) || !patch.EndsWith('１') || names.Contains(patch)) continue;
                    string candidate = patch[..^1];
                    if (!names.Contains(candidate) || !face.Contains(candidate[6..])) continue;
                    patches[i] = candidate;
                    referenced.Add(candidate);
                }
            }
        }
        var groups = sprite.Groups.ToDictionary(g => g.GroupId);
        var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
        var managed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layer in sprite.Layers)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string path = layer.DisplayName;
            var parent = layer.GroupId;
            for (int depth = 0; parent != null && depth < 32 && groups.TryGetValue(parent, out var folder); depth++)
            {
                if (path.Length + folder.DisplayName.Length > 4096) return null;
                path = folder.DisplayName + "/" + path;
                parent = folder.ParentGroupId;
            }
            // Even skipped bundles own their layers. Otherwise a visible fragment
            // of an invalid face becomes a fixed overlay on every valid face.
            if (!referenced.Contains(path)) continue;
            managed.Add(layer.LayerId);
            if (!paths.TryAdd(path, layer.LayerId)) paths[path] = null; // ambiguous name
        }

        // Names (including full-width spaces) refer to complete layer paths.
        // An unresolved row invalidates its bundle, never emit a partial outfit/face.
        int remaining = context.Limits.MaxEntryCount;
        int unresolved = 0;
        SpriteVariantChoice[] Resolve(IEnumerable<(string Name, string? Outfit, IEnumerable<string> Paths)> options)
        {
            var choices = new List<SpriteVariantChoice>();
            var seen = new HashSet<(string? Outfit, string Layers)>();
            foreach (var (name, outfit, references) in options)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var ids = new List<string>();
                foreach (var path in references)
                {
                    if (--remaining < 0) throw new InvalidDataException("Too many layer references.");
                    if (!paths.TryGetValue(path, out var id) || id is null)
                    {
                        unresolved++;
                        ids.Clear();
                        break;
                    }
                    ids.Add(id);
                }
                if (ids.Count == 0) continue;
                var distinct = ids.Distinct().ToArray();
                if (seen.Add((outfit, string.Join('\0', distinct.Order(StringComparer.Ordinal)))))
                    choices.Add(new(name, distinct) { Outfit = outfit });
            }
            return choices.ToArray();
        }

        foreach (var name in bases.Keys.Except(outfits.Keys.Select(k => k.Name)).ToArray())
            outfits.Add((name, ""), []);
        // A face code such as 01@coat is restricted to that outfit, not all poses.
        bool scoped = sinfo && faces.Keys.All(key => key.LastIndexOf('@') > 0);
        var dress = Resolve(outfits.Select(o => (o.Key.Pose.Length == 0 ? o.Key.Name : $"{o.Key.Name}_{o.Key.Pose}",
            scoped ? o.Key.Name : null, (bases.GetValueOrDefault(o.Key.Name) ?? []).Concat(o.Value))));
        // SINFO lists mouth patches separately (m01 for face 01). They are not
        // independent expressions, even when every mouth was visible in the PBD.
        foreach (var (code, patches) in mouths)
            if (faces.TryGetValue(code, out var bundle)) bundle.AddRange(patches);
        var faceChoices = Resolve(faces.Select(f =>
        {
            int split = scoped ? f.Key.LastIndexOf('@') : -1;
            return (split < 0 ? f.Key : f.Key[..split], split < 0 ? null : f.Key[(split + 1)..], f.Value.AsEnumerable());
        }));
        if (scoped)
        {
            var paired = dress.Select(c => c.Outfit).Intersect(faceChoices.Select(c => c.Outfit)).ToHashSet();
            dress = dress.Where(c => paired.Contains(c.Outfit)).ToArray();
            faceChoices = faceChoices.Where(c => paired.Contains(c.Outfit)).ToArray();
        }
        var blushChoices = Resolve(blushes.Select(b => (b.Key, (string?)null, b.Value.AsEnumerable())));
        if (unresolved > 0)
            context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.MissingCompanion,
                $"组合表中有 {unresolved} 项引用了缺失或重名的图层，已跳过这些搭配。", sprite.Name));
        if (dress.Length == 0 || faceChoices.Length == 0) return null;

        List<SpriteVariantAxis> axes = [new("dress", "服装与姿势", dress), new("face", "表情", faceChoices)];
        if (blushChoices.Length > 0)
        {
            if (blushOff is not null) blushChoices = [new(blushOff, []), .. blushChoices];
            axes.Add(new("blush", "脸红", blushChoices));
        }
        var visible = sprite.Layers.Where(l => l.Visible).Select(l => l.LayerId).ToHashSet();
        SpriteVariantChoice Preferred(IEnumerable<SpriteVariantChoice> choices) => choices
            .OrderByDescending(c => c.LayerIds.Count(visible.Contains)).ThenBy(c => c.LayerIds.Count).First();
        var initialDress = Preferred(dress);
        var selected = initialDress.LayerIds.ToHashSet();
        selected.UnionWith(Preferred(faceChoices.Where(c => c.Outfit == initialDress.Outfit)).LayerIds);
        if (blushChoices.Length > 0) selected.UnionWith(Preferred(blushChoices).LayerIds);

        // The first dress row supplies the body. Other dress rows are foreground
        // details (e.g. bangs, glasses) and must remain above the expression.
        var bodies = dress.Select(c => c.LayerIds[0]).ToHashSet();
        var faceIds = faceChoices.SelectMany(c => c.LayerIds).ToHashSet();
        int Depth(SpriteLayerDefinition l) => bodies.Contains(l.LayerId) ? 0 : faceIds.Contains(l.LayerId) ? 1 : 2;
        // Binary PBD depths are already normalized by Layers; text rows are front-to-back.
        var ordered = sprite.Layers.OrderBy(Depth);
        var layers = (sinfo ? ordered.ThenBy(l => l.ZIndex) : ordered.ThenByDescending(l => l.ZIndex))
            .Select((l, i) => l with { ZIndex = i, Visible = managed.Contains(l.LayerId) ? selected.Contains(l.LayerId) : l.Visible })
            .ToArray();
        return sprite with { Layers = layers, VariantAxes = axes };
    }
}
