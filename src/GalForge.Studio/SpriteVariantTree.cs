using GalForge.Core.Studio;
using static GalForge.Studio.SpritePartNames;

namespace GalForge.Studio;

/// <summary>
/// Independent slots multiply. Alternatives within a slot add, so a pose's children
/// are evaluated only when that pose is selected. No intermediate products are stored.
/// </summary>
internal sealed class SpriteVariantTree
{
    private sealed record Branch(string Name, string? LayerId = null, Scope? Children = null)
    {
        public int Count => Children?.Count ?? 1;
    }

    private sealed record Slot(string Key, string Token, string Label, Branch[] Options, bool Optional, int Count)
    {
        private readonly bool _uniform = Options.Length > 0 && Options.All(o => o.Count == 1);

        public (Branch Branch, int Index) Resolve(int index)
        {
            if (_uniform) return (Options[index], 0);
            foreach (var branch in Options)
            {
                if (index < branch.Count) return (branch, index);
                index -= branch.Count;
            }
            throw new ArgumentOutOfRangeException(nameof(index));
        }
    }

    private sealed class Scope
    {
        public List<string> Fixed { get; } = [];
        public List<Slot> Slots { get; } = [];
        public int Count { get; private set; } = 1;

        public void Add(Slot slot)
        {
            Slots.Add(slot);
            Count = slot.Count == 0 || Count == 0
                ? 0
                : (int)Math.Min(int.MaxValue, (long)Count * slot.Count);
        }

        public void Select(int index, List<string>? active, Dictionary<string, string> tokens)
        {
            if (Count == 0) return;
            active?.AddRange(Fixed);
            for (int i = Slots.Count - 1; i >= 0; i--)
            {
                var slot = Slots[i];
                int local = index % slot.Count - (slot.Optional ? 1 : 0);
                index /= slot.Count;
                if (local < 0) continue;
                var (branch, childIndex) = slot.Resolve(local);
                tokens[slot.Key] = tokens[slot.Token] = branch.Name;
                if (branch.LayerId is { } id) active?.Add(id);
                branch.Children?.Select(childIndex, active, tokens);
            }
        }
    }

    private readonly Scope _root = new();
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _labels = [];
    private readonly Dictionary<string, IReadOnlySet<string>>? _filter;
    private readonly long _largestFrameArea;
    private int _slotCount;
    private readonly List<SpriteVariantAxisInfo>? _explicitAxes;
    private readonly HashSet<string>? _explicitManaged;
    public int Count => _root.Count;
    public string Description => string.Join("、", _labels);

    public void Select(int index, List<string>? active, Dictionary<string, string> tokens)
    {
        tokens.Clear();
        _root.Select(index, active, tokens);
    }

    public string ResolveToken(Dictionary<string, string> tokens, string key, string fallback) =>
        tokens.GetValueOrDefault(key, _keys.Contains(key) ? "" : fallback);

    private IReadOnlySet<string>? GetAllowed(string key, string? token = null)
    {
        if (_filter is null) return null;
        if (_filter.TryGetValue(key, out var set)) return set;
        if (token is not null && _filter.TryGetValue(token, out set)) return set;
        return null;
    }

    private void AddSlot(Scope scope, string key, string label, Branch[] options, bool optional,
        bool applyFilter = true, string? fixedToken = null)
    {
        string token = fixedToken ?? $"group{++_slotCount}";
        _keys.Add(key);
        _keys.Add(token);
        if (applyFilter)
        {
            if (GetAllowed(key, token) is { } allowed)
            {
                options = options.Where(b => allowed.Contains(b.Name)).ToArray();
                optional = optional && allowed.Contains(string.Empty);
            }
        }

        int count = (int)Math.Min(int.MaxValue, options.Sum(b => (long)b.Count) + (optional ? 1 : 0));
        scope.Add(new(key, token, label, options, optional, count));
        if (options.Length + (optional ? 1 : 0) > 1 && _labels.Count < 6)
            _labels.Add($"{label} × {options.Length + (optional ? 1 : 0)}");
    }

    public SpriteVariantTree(SpriteCompositionDefinition definition, bool infer,
        SpriteVariantFilter? filter = null, bool collectAxes = false)
    {
        _filter = filter?.AllowedChoicesByAxisId is { Count: > 0 } raw
            ? new Dictionary<string, IReadOnlySet<string>>(raw, StringComparer.OrdinalIgnoreCase)
            : null;
        if (collectAxes)
        {
            _explicitAxes = [];
            _explicitManaged = new HashSet<string>(StringComparer.Ordinal);
        }

        if (infer && definition.VariantAxes is { Count: > 0 } axes)
        {
            var available = definition.Layers.Select(l => l.LayerId).ToHashSet();
            var managed = axes.SelectMany(a => a.Choices).SelectMany(c => c.LayerIds).ToHashSet();
            bool Present(SpriteVariantChoice choice) => choice.LayerIds.All(available.Contains);
            static Branch Bundle(SpriteVariantChoice choice, Slot? child = null)
            {
                var bundle = new Scope();
                bundle.Fixed.AddRange(choice.LayerIds);
                if (child is not null) bundle.Add(child);
                return new(choice.Name, Children: bundle);
            }

            int start = 0;
            if (axes is [{ Id: "dress" } dresses, { Id: "face" } faces, ..] && faces.Choices.Any(c => c.Outfit != null))
            {
                // Reuse one expression slot across all poses of an outfit. Do not
                // multiply the whole face list by every outfit or emit bare poses.
                var allowedDress = GetAllowed(dresses.Id, "group1");
                var allowedFace = GetAllowed(faces.Id, "group2");
                var faceByOutfit = faces.Choices
                    .Where(c => c.Outfit != null && Present(c) && (allowedFace is null || allowedFace.Contains(c.Name)))
                    .GroupBy(c => c.Outfit!)
                    .ToDictionary(g => g.Key, g => g.ToArray());
                var slots = faceByOutfit.ToDictionary(
                    kv => kv.Key,
                    kv => new Slot("face", "group2", faces.DisplayName, kv.Value.Select(c => Bundle(c)).ToArray(), false, kv.Value.Length));
                var validDresses = dresses.Choices
                    .Where(c => c.Outfit != null && slots.ContainsKey(c.Outfit) && Present(c) &&
                                (allowedDress is null || allowedDress.Contains(c.Name)))
                    .ToArray();
                var poses = validDresses.Select(c => Bundle(c, slots[c.Outfit!])).ToArray();
                AddSlot(_root, dresses.Id, dresses.DisplayName, poses, false, applyFilter: false, fixedToken: "group1");
                _keys.Add("face");
                _keys.Add("group2");
                _slotCount = Math.Max(_slotCount, 2);
                _labels.Add("按服装匹配表情");
                if (_explicitAxes is not null)
                {
                    var pairedOutfits = validDresses.Select(c => c.Outfit!).ToHashSet();
                    _explicitAxes.Add(new(dresses.Id, "group1", dresses.DisplayName, false, false,
                        validDresses.Select(c => new SpriteVariantOptionInfo(c.Name, c.Name, c.LayerIds, c.Outfit, c.LayerIds.Count == 0)).ToArray()));
                    _explicitAxes.Add(new(faces.Id, "group2", faces.DisplayName, false, true,
                        faces.Choices.Where(c => c.Outfit != null && Present(c) && pairedOutfits.Contains(c.Outfit))
                            .Select(c => new SpriteVariantOptionInfo(c.Name, c.Name, c.LayerIds, c.Outfit, c.LayerIds.Count == 0)).ToArray()));
                    foreach (var id in managed) _explicitManaged!.Add(id);
                }
                start = 2;
            }
            foreach (var axis in axes.Skip(start))
            {
                var allowed = GetAllowed(axis.Id);
                var choices = axis.Choices
                    .Where(c => Present(c) && (allowed is null || allowed.Contains(c.Name)))
                    .ToArray();
                string token = $"group{++_slotCount}";
                AddSlot(_root, axis.Id, axis.DisplayName, choices.Select(c => Bundle(c)).ToArray(), false,
                    applyFilter: false, fixedToken: token);
                if (_explicitAxes is not null)
                {
                    _explicitAxes.Add(new(axis.Id, token, axis.DisplayName, false, false,
                        choices.Select(c => new SpriteVariantOptionInfo(c.Name, c.Name, c.LayerIds, c.Outfit, c.LayerIds.Count == 0)).ToArray()));
                    foreach (var id in managed) _explicitManaged!.Add(id);
                }
            }
            _root.Fixed.AddRange(definition.Layers.Where(l => l.Visible && !managed.Contains(l.LayerId))
                .Select(l => l.LayerId));
            return;
        }
        var groups = definition.Groups.OrderBy(g => g.SortOrder).ToArray();
        if (infer && definition.Layers.Any(l => l.Metadata?.ContainsKey("diff_id") == true))
        {
            AddLinkedVariants(definition);
            return;
        }
        var byId = groups.ToDictionary(g => g.GroupId);
        var layers = definition.Layers.ToLookup(l =>
            l.GroupId is { } id && byId.ContainsKey(id) ? id : null);
        if (!infer)
        {
            _root.Fixed.AddRange(definition.Layers.Where(l => l.Visible &&
                (l.GroupId is null || !byId.TryGetValue(l.GroupId, out var g) || !g.MutuallyExclusive)).Select(l => l.LayerId));
            foreach (var group in groups.Where(g => g.MutuallyExclusive))
                AddSlot(_root, group.GroupId, group.DisplayName, layers[group.GroupId].Select(Leaf).ToArray(), !group.Required);
            return;
        }

        foreach (var frame in definition.Layers)
        {
            if (frame.SubImageIndex.HasValue &&
                int.TryParse(frame.Metadata?.GetValueOrDefault("width"), out int width) &&
                int.TryParse(frame.Metadata?.GetValueOrDefault("height"), out int height))
                _largestFrameArea = Math.Max(_largestFrameArea, (long)width * height);
        }

        // Imported tables can contain orphaned folders, cycles or unbounded parent chains.
        // Flatten such references rather than dropping their layers or following them recursively.
        string? Parent(SpriteGroupDefinition group)
        {
            string? parent = group.ParentGroupId;
            for (int depth = 0; parent is not null; depth++)
            {
                if (depth >= 32 || !byId.TryGetValue(parent, out var ancestor)) return null;
                parent = ancestor.ParentGroupId;
            }
            return group.ParentGroupId;
        }

        var children = groups.ToLookup(Parent);
        void Visit(Scope scope, SpriteGroupDefinition? group)
        {
            string? id = group?.GroupId;
            var direct = layers[id].ToArray();
            var folders = children[id].ToArray();
            string? kind = Classify(group?.DisplayName);
            if (group?.MutuallyExclusive == true)
            {
                AddSlot(scope, group.GroupId, group.DisplayName,
                    direct.Select(Leaf).Concat(folders.Select(Subtree)).ToArray(), !group.Required);
                return;
            }

            InferLayers(scope, group, kind, direct);
            // Subfolders of an expression folder may themselves be complete bundles.
            // Eyes and mouths inside "face", however, are independent parts.
            if (folders.Length > 1 && kind is not null &&
                folders.All(f => Classify(f.DisplayName) is not { } part || part == kind))
            {
                AddSlot(scope, id!, group!.DisplayName, folders.Select(Subtree).ToArray(), Optional(kind));
                return;
            }

            foreach (var siblings in folders.GroupBy(f => Classify(f.DisplayName) ??
                         (layers[f.GroupId].Any(l => Classify(l.DisplayName) == "身体") ? "姿势" : null)))
            {
                var same = siblings.ToArray();
                if (siblings.Key is { } part && same.Length > 1)
                    AddSlot(scope, $"{id}_{part}", part, same.Select(Subtree).ToArray(), Optional(part));
                else
                    foreach (var folder in same) Visit(scope, folder);
            }
        }

        Branch Subtree(SpriteGroupDefinition folder)
        {
            var scope = new Scope();
            Visit(scope, folder);
            return new(folder.DisplayName, Children: scope);
        }
        Visit(_root, null);
    }

    private static Branch Leaf(SpriteLayerDefinition layer) => new(layer.DisplayName, layer.LayerId);

    private void AddLinkedVariants(SpriteCompositionDefinition definition)
    {
        var byBase = definition.Layers.ToLookup(l => l.Metadata?.GetValueOrDefault("diff_id"));
        var variants = new List<Branch>();
        foreach (var basis in byBase[null])
        {
            if (basis.Visible) variants.Add(Leaf(basis));
            foreach (var diff in byBase[basis.LayerId])
            {
                var pair = new Scope();
                pair.Fixed.Add(basis.LayerId);
                pair.Fixed.Add(diff.LayerId);
                variants.Add(new(diff.DisplayName, Children: pair));
            }
        }
        AddSlot(_root, "diff", "底图与差分", variants.ToArray(), false);
    }

    private void InferLayers(Scope scope, SpriteGroupDefinition? group, string? kind, SpriteLayerDefinition[] layers)
    {
        if (layers.Length == 0) return;
        // Some tables flatten the pose directory into every name (poseA_body, poseA_eye1…).
        // Only split on explicit pose tokens. Unqualified parts are shared across poses.
        var poses = layers.GroupBy(l => PosePrefix(l.DisplayName)).ToArray();
        var named = poses.Where(g => g.Key is not null).ToArray();
        if (named.Length > 1)
        {
            var alternatives = named.Select(pose =>
            {
                var branch = new Scope();
                InferParts(branch, null, null, pose.ToArray());
                return new Branch(pose.Key!, Children: branch);
            }).ToArray();
            AddSlot(scope, $"{group?.GroupId}_pose", "姿势", alternatives, false);
            layers = poses.FirstOrDefault(g => g.Key is null)?.ToArray() ?? [];
        }
        InferParts(scope, group, kind, layers);
    }

    private void InferParts(Scope scope, SpriteGroupDefinition? group, string? kind, SpriteLayerDefinition[] layers)
    {
        var parts = layers.GroupBy(l => Classify(l.DisplayName)).ToArray();
        if (group is not null && layers.Length > 1 &&
            ((kind is not null && kind != "姿势" && parts.All(p => p.Key is null || p.Key == kind)) ||
             (parts.All(p => p.Key is null) && layers.Count(l => l.Visible) <= 1)))
        {
            AddSlot(scope, group.GroupId, group.DisplayName, layers.Select(Leaf).ToArray(), Optional(kind));
            return;
        }

        foreach (var part in parts)
        {
            if (part.Key is { } role)
            {
                var options = part.ToArray();
                if (options.Length > 1 || Optional(role))
                {
                    string key = parts.Length == 1 && group is not null ? group.GroupId : $"{group?.GroupId}_{role}";
                    AddSlot(scope, key, role, options.Select(Leaf).ToArray(), Optional(role));
                }
                else if (options[0].Visible || role is "身体" or "姿势") scope.Fixed.Add(options[0].LayerId);
                continue;
            }

            // For anonymous frames, matching subrectangles over a larger base are
            // a useful signal. Never split a stack of visible full-canvas layers.
            foreach (var region in part.GroupBy(l => (l.OffsetX, l.OffsetY,
                         Width: l.Metadata?.GetValueOrDefault("width"), Height: l.Metadata?.GetValueOrDefault("height"))))
            {
                var candidates = region.ToArray();
                if (candidates.Length > 1 &&
                    int.TryParse(region.Key.Width, out int w) && w > 1 &&
                    int.TryParse(region.Key.Height, out int h) && h > 1 &&
                    (candidates.Count(l => l.Visible) == 1 ||
                     (candidates.All(l => l.SubImageIndex.HasValue) && (long)w * h < _largestFrameArea)))
                    AddSlot(scope, $"region{_slotCount + 1}", "同位置差分", candidates.Select(Leaf).ToArray(), false);
                else
                    scope.Fixed.AddRange(candidates.Where(l => l.Visible).Select(l => l.LayerId));
            }
        }
    }

    private static bool Optional(string? kind) => kind is "配饰" or "脸红" or "眼镜" or "帽子";

    public SpriteVariantInspection BuildInspection()
    {
        var managed = new HashSet<string>(StringComparer.Ordinal);
        List<SpriteVariantAxisInfo> axes;
        if (_explicitAxes is { Count: > 0 })
        {
            axes = _explicitAxes;
            if (_explicitManaged is not null) managed.UnionWith(_explicitManaged);
        }
        else
        {
            axes = [];
            var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string UniqueId(string desired)
            {
                if (usedIds.Add(desired)) return desired;
                for (int n = 2; ; n++)
                {
                    string candidate = $"{desired}_{n}";
                    if (usedIds.Add(candidate)) return candidate;
                }
            }

            static void CollectAllLayerIds(Branch branch, HashSet<string> target)
            {
                if (branch.LayerId is { } id) target.Add(id);
                if (branch.Children is not { } scope) return;
                foreach (var f in scope.Fixed) target.Add(f);
                foreach (var s in scope.Slots)
                    foreach (var o in s.Options)
                        CollectAllLayerIds(o, target);
            }

            static string[] CollectFixedIds(Branch branch)
            {
                if (branch.LayerId is { } id) return [id];
                if (branch.Children is not { } scope) return [];
                var list = new List<string>(scope.Fixed);
                foreach (var s in scope.Slots.Where(sl => sl.Options.Length == 1 && !sl.Optional))
                    list.AddRange(CollectFixedIds(s.Options[0]));
                return list.Distinct(StringComparer.Ordinal).ToArray();
            }

            foreach (var slot in _root.Slots)
            {
                foreach (var opt in slot.Options) CollectAllLayerIds(opt, managed);
                bool hasChildSlots = slot.Options.Any(b => b.Children is { Slots.Count: > 0 });
                if (!hasChildSlots)
                {
                    var options = new List<SpriteVariantOptionInfo>(slot.Options.Length + (slot.Optional ? 1 : 0));
                    if (slot.Optional)
                        options.Add(new(string.Empty, "（无）", [], IsEmpty: true));
                    foreach (var opt in slot.Options)
                    {
                        var ids = CollectFixedIds(opt);
                        options.Add(new(opt.Name, opt.Name, ids, IsEmpty: ids.Length == 0));
                    }
                    if (options.Count > 1)
                        axes.Add(new(UniqueId(slot.Key), slot.Token, slot.Label, slot.Optional, false, options));
                }
                else
                {
                    string parentId = UniqueId(slot.Key);
                    var parentOptions = new List<SpriteVariantOptionInfo>(slot.Options.Length + (slot.Optional ? 1 : 0));
                    if (slot.Optional)
                        parentOptions.Add(new(string.Empty, "（无）", [], Outfit: string.Empty, IsEmpty: true));
                    var childGroups = new Dictionary<(string Key, string Label), (bool Optional, string Token, List<SpriteVariantOptionInfo> Options)>();
                    foreach (var branch in slot.Options)
                    {
                        var parentIds = branch.Children?.Fixed.ToArray() ?? (branch.LayerId is { } bid ? [bid] : []);
                        parentOptions.Add(new(branch.Name, branch.Name, parentIds, Outfit: branch.Name, IsEmpty: parentIds.Length == 0));
                        if (branch.Children is not { } scope) continue;
                        foreach (var child in scope.Slots)
                        {
                            var groupKey = (child.Key, child.Label);
                            if (!childGroups.TryGetValue(groupKey, out var entry))
                            {
                                entry = (child.Optional, child.Token, []);
                                childGroups[groupKey] = entry;
                            }
                            if (child.Optional)
                                entry.Options.Add(new(string.Empty, "（无）", [], Outfit: branch.Name, IsEmpty: true));
                            foreach (var opt in child.Options)
                            {
                                var optIds = CollectFixedIds(opt);
                                entry.Options.Add(new(opt.Name, opt.Name, optIds, Outfit: branch.Name, IsEmpty: optIds.Length == 0));
                            }
                        }
                    }
                    if (parentOptions.Count > 0)
                        axes.Add(new(parentId, slot.Token, slot.Label, slot.Optional, false, parentOptions));
                    foreach (var ((childKey, childLabel), (opt, tok, childOptions)) in childGroups)
                    {
                        if (childOptions.Select(o => o.Key).Distinct(StringComparer.Ordinal).Count() > 1 ||
                            childOptions.Any(o => !o.IsEmpty))
                        {
                            axes.Add(new(UniqueId(childKey), tok, childLabel, opt, true, childOptions));
                        }
                    }
                }
            }
        }

        var tokens = new List<string> { "name", "index:D4" };
        var seenTokens = new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);
        foreach (var axis in axes)
        {
            if (seenTokens.Add(axis.Id)) tokens.Add(axis.Id);
        }
        return new(axes, _root.Fixed.ToArray(), managed, tokens);
    }
}
