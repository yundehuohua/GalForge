namespace GalForge.Engines.Classic;

public sealed partial class KrkrFgimageMetadataReader
{
    private static readonly string[] ResolutionSuffixes =
        ["_ll", "_xl", "_xs", "_ss", "_half", "_small", "_large", "_l", "_m", "_s", "_b", "_f"];

    private static string? StripKnownSuffix(string stem)
    {
        int split = stem.LastIndexOf('_');
        if (split < 1) return null;
        var suffix = stem.AsSpan(split);
        if (int.TryParse(suffix[1..], out _))
            return stem[..split];
        foreach (string known in ResolutionSuffixes)
        {
            if (suffix.Equals(known, StringComparison.OrdinalIgnoreCase))
                return stem[..split];
        }
        return null;
    }

    private static IEnumerable<string> BuildVariantCandidates(string stem, bool preferSinfo)
    {
        string[] exts = preferSinfo ? [".sinfo", "_info.txt"] : ["_info.txt", ".sinfo"];
        string[] prefixes = ["", "info/", "../info/"];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string current = stem;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            foreach (string ext in exts)
            {
                foreach (string prefix in prefixes)
                {
                    string candidate = prefix + current + ext;
                    if (seen.Add(candidate)) yield return candidate;
                }
            }
            string? next = StripKnownSuffix(current);
            if (next is null) break;
            current = next;
        }
    }

    private static async ValueTask<SpriteCompositionDefinition> ReadVariantTableAsync(
        SpriteCompositionDefinition sprite, OperationContext context, bool sinfo = false)
    {
        if (context.CompanionResolver is not { } resolver || sprite.Layers.Count < 1) return sprite;
        foreach (string filename in BuildVariantCandidates(sprite.Name, preferSinfo: sinfo))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                var opened = await resolver.TryOpenCompanionAsync(filename, context).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                await using var source = opened.Value;
                var text = Text(source, context.Limits.MaxMetadataBytes);
                bool isSinfo = filename.EndsWith(".sinfo", StringComparison.OrdinalIgnoreCase);
                if (ParseVariants(sprite, text, context, isSinfo) is { } result) return result;
            }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            {
                // A broken optional table must not make the original layer list unusable.
                context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.MalformedData,
                    "立绘组合表无法读取，已保留原始图层。", filename));
            }
        }
        return sprite;
    }

    private static bool HasVariantDirectives(string text)
    {
        using var lines = new StringReader(text);
        int checkedLines = 0;
        while (lines.ReadLine() is { } line && checkedLines++ < 256)
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("dress\t", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("face\t", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("fgname\t", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("facegroup\t", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("fgalias\t", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("addgroup\t", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int FgnamePriority(string? flag) => string.IsNullOrWhiteSpace(flag) ? 0 : flag.ToLowerInvariant() switch
    {
        "eye2" => 1,
        "lip0" => 2,
        "eye1" => 3,
        "lip1" => 4,
        "eye0" => 5,
        "lip2" => 6,
        _ => 10
    };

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
        var faceGroups = new List<string>();
        var fgNames = new Dictionary<string, List<(string Path, string? Flag)>>(StringComparer.Ordinal);
        var fgAliases = new List<(string Alias, string[] Refs)>();

        void Append<TKey>(Dictionary<TKey, List<string>> map, TKey key, string path) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var rows)) map[key] = rows = [];
            if (string.Equals(path, "dummy", StringComparison.OrdinalIgnoreCase)) return;
            path = path.Replace('\\', '/');
            rows.Add(path);
            referenced.Add(path);
        }

        using var lines = new StringReader(text);
        int count = 0;
        while (lines.ReadLine() is { } line)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            Size(++count, context.Limits.MaxEntryCount);
            string[] fields = line.TrimEnd('\t').Split('\t', 12);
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
                    if (!string.Equals(path, "dummy", StringComparison.OrdinalIgnoreCase)) Append(mouths, code[1..], path);
                    break;
                case ["add", var code, var path] when sinfo && code.Length > 1 && code[0] == 'h' && addGroup == "h":
                    if (string.Equals(path, "dummy", StringComparison.OrdinalIgnoreCase)) blushOff = code;
                    else Append(blushes, code, path);
                    break;
                case ["facegroup", var fgPrefix, ..] when fgPrefix.Length > 0:
                    if (!faceGroups.Contains(fgPrefix, StringComparer.Ordinal)) faceGroups.Add(fgPrefix);
                    break;
                case ["fgname", var fgKey, var fgPath, ..] when fgKey.Length > 0 && fgPath.Length > 0:
                    if (!string.Equals(fgPath, "dummy", StringComparison.OrdinalIgnoreCase))
                    {
                        string normalizedPath = fgPath.Replace('\\', '/');
                        string? flag = fields.Length >= 4 && fields[3].Length > 0 ? fields[3] : null;
                        if (!fgNames.TryGetValue(fgKey, out var list)) fgNames[fgKey] = list = [];
                        list.Add((normalizedPath, flag));
                        referenced.Add(normalizedPath);
                    }
                    break;
                case ["fgalias", var alias, ..] when alias.Length > 0 && fields.Length >= 3:
                    fgAliases.Add((alias, fields[2..].Where(r => r.Length > 0).ToArray()));
                    break;
            }
        }

        // Expand KAGEX fgname / fgalias syntax using only the resting frame per fgname
        // (e.g. eye2 / no flag), while keeping all animation frames marked as managed.
        var fgPrimaryPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (fgKey, candidates) in fgNames)
        {
            if (candidates.Count == 0) continue;
            var best = candidates.OrderBy(c => FgnamePriority(c.Flag)).First();
            fgPrimaryPath[fgKey] = best.Path;
        }
        if (fgAliases.Count > 0)
        {
            foreach (var (alias, refs) in fgAliases)
            {
                if (!faces.TryGetValue(alias, out var bundle)) faces[alias] = bundle = [];
                foreach (string r in refs)
                {
                    if (fgPrimaryPath.TryGetValue(r, out var path))
                        bundle.Add(path);
                }
            }
        }

        bool hasKagexOnlyGroups = fgAliases.Count == 0 && fgPrimaryPath.Count > 0 && faces.Count == 0;
        if (outfits.Count == 0 && bases.Count == 0 && faces.Count == 0 && !hasKagexOnlyGroups)
            return null;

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
        bool scoped = sinfo && faces.Count > 0 && faces.Keys.All(key => key.LastIndexOf('@') > 0);
        var dress = Resolve(outfits.Select(o => (o.Key.Pose.Length == 0 ? o.Key.Name : $"{o.Key.Name}_{o.Key.Pose}",
            scoped ? o.Key.Name : null, (bases.GetValueOrDefault(o.Key.Name) ?? []).Concat(o.Value))));
        // SINFO lists mouth patches separately (m01 for face 01). They are not
        // independent expressions, even when every mouth was visible in the PBD.
        foreach (var (code, patches) in mouths)
            if (faces.TryGetValue(code, out var bundle)) bundle.AddRange(patches);
        var faceChoices = Resolve(faces.Where(f => f.Value.Count > 0).Select(f =>
        {
            int split = scoped ? f.Key.LastIndexOf('@') : -1;
            return (split < 0 ? f.Key : f.Key[..split], split < 0 ? null : f.Key[(split + 1)..], f.Value.AsEnumerable());
        }));
        if (scoped && dress.Length > 0 && faceChoices.Length > 0)
        {
            var paired = dress.Select(c => c.Outfit).Intersect(faceChoices.Select(c => c.Outfit)).ToHashSet();
            dress = dress.Where(c => paired.Contains(c.Outfit)).ToArray();
            faceChoices = faceChoices.Where(c => paired.Contains(c.Outfit)).ToArray();
        }

        var axes = new List<SpriteVariantAxis>();
        if (dress.Length > 0) axes.Add(new("dress", "服装与姿势", dress));
        if (faceChoices.Length > 0) axes.Add(new("face", "表情", faceChoices));
        if (hasKagexOnlyGroups)
        {
            if (faceGroups.Count > 1)
            {
                for (int gi = 0; gi < faceGroups.Count; gi++)
                {
                    string prefix = faceGroups[gi];
                    var groupChoices = Resolve(fgPrimaryPath
                        .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(kv => (kv.Key[prefix.Length..], (string?)null, (IEnumerable<string>)[kv.Value])));
                    if (groupChoices.Length > 0)
                        axes.Add(new($"fg{gi + 1}", prefix.TrimEnd('_', '＿'), groupChoices));
                }
            }
            else
            {
                var fgChoices = Resolve(fgPrimaryPath.Select(kv => (kv.Key, (string?)null, (IEnumerable<string>)[kv.Value])));
                if (fgChoices.Length > 0) axes.Add(new("face", "表情", fgChoices));
            }
        }

        var blushChoices = Resolve(blushes.Select(b => (b.Key, (string?)null, b.Value.AsEnumerable())));
        if (blushChoices.Length > 0)
        {
            if (blushOff is not null) blushChoices = [new(blushOff, []), .. blushChoices];
            axes.Add(new("blush", "脸红", blushChoices));
        }

        if (unresolved > 0)
            context.Diagnostics.Report(DiagnosticMessage.Warn(DiagnosticCode.MissingCompanion,
                $"组合表中有 {unresolved} 项引用了缺失或重名的图层，已跳过这些搭配。", sprite.Name));
        if (axes.Count == 0 || (dress.Length == 0 && faceChoices.Length == 0 && !hasKagexOnlyGroups)) return null;

        var visible = sprite.Layers.Where(l => l.Visible).Select(l => l.LayerId).ToHashSet();
        SpriteVariantChoice Preferred(IEnumerable<SpriteVariantChoice> choices) => choices
            .OrderByDescending(c => c.LayerIds.Count(visible.Contains)).ThenBy(c => c.LayerIds.Count).First();

        var selected = new HashSet<string>(StringComparer.Ordinal);
        string? initialOutfit = null;
        if (dress.Length > 0)
        {
            var initialDress = Preferred(dress);
            initialOutfit = initialDress.Outfit;
            selected.UnionWith(initialDress.LayerIds);
        }
        foreach (var axis in axes)
        {
            if (axis.Id == "dress") continue;
            var matching = axis.Id == "face" && initialOutfit is not null
                ? axis.Choices.Where(c => c.Outfit == initialOutfit)
                : axis.Choices;
            if (matching.Any())
                selected.UnionWith(Preferred(matching).LayerIds);
        }

        // The first dress row supplies the body. Other dress rows are foreground
        // details (e.g. bangs, glasses) and must remain above the expression.
        var bodies = dress.Length > 0
            ? dress.Select(c => c.LayerIds[0]).ToHashSet()
            : sprite.Layers.Where(l => !managed.Contains(l.LayerId)).Select(l => l.LayerId).ToHashSet();
        var faceIds = axes.Where(a => a.Id != "dress").SelectMany(a => a.Choices).SelectMany(c => c.LayerIds).ToHashSet();
        int Depth(SpriteLayerDefinition l) => bodies.Contains(l.LayerId) ? 0 : faceIds.Contains(l.LayerId) ? 1 : 2;
        // Binary PBD depths are already normalized by Layers; text rows are front-to-back.
        var ordered = sprite.Layers.OrderBy(Depth);
        var layers = (sinfo ? ordered.ThenBy(l => l.ZIndex) : ordered.ThenByDescending(l => l.ZIndex))
            .Select((l, i) => l with { ZIndex = i, Visible = managed.Contains(l.LayerId) ? selected.Contains(l.LayerId) : l.Visible })
            .ToArray();
        return sprite with { Layers = layers, VariantAxes = axes };
    }

    private static async ValueTask<SpriteCompositionDefinition?> LoadCompanionCoordTableForSinfoAsync(
        string sinfoName, string sinfoText, OperationContext context)
    {
        if (context.CompanionResolver is not { } resolver) return null;
        string stem = Path.GetFileNameWithoutExtension(sinfoName);
        var stems = new List<string> { stem };
        if (stem.Length > 1 && (stem[^1] is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ'))
            stems.Add(stem[..^1]);

        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path)
        {
            if (seen.Add(path)) candidates.Add(path);
        }

        string[] suffixes = ["", "_0", "_l", "_ll", "_m", "_s"];
        string[] exts = [".pbd", ".txt", ".json"];
        foreach (string s in stems)
        {
            foreach (string suf in suffixes)
            {
                foreach (string ext in exts)
                {
                    Add($"{stem}{suf}{ext}");
                    Add($"../{stem}{suf}{ext}");
                    if (s != stem)
                    {
                        Add($"{s}/{stem}{suf}{ext}");
                        Add($"../{s}/{stem}{suf}{ext}");
                    }
                }
            }
        }

        var innerReader = new KrkrFgimageMetadataReader();
        foreach (string cand in candidates)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var opened = await resolver.TryOpenCompanionAsync(cand, context).ConfigureAwait(false);
            if (!opened.IsSuccess) continue;
            await using var src = opened.Value;
            var baseSprite = await innerReader.ParseCoordinatesOnlyAsync(cand, src, context).ConfigureAwait(false);
            if (baseSprite is null) continue;
            if (ParseVariants(baseSprite, sinfoText, context, sinfo: true) is { } merged)
                return QualifyLayerPaths(merged with { SourceFormatId = innerReader.FormatId }, cand);
        }
        return null;
    }

    internal static SpriteCompositionDefinition QualifyLayerPaths(SpriteCompositionDefinition def, string companionPath)
    {
        string normalized = companionPath.Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        if (slash <= 0) return def;
        string dir = normalized[..slash].Trim('/');
        if (dir.Length == 0 || dir.StartsWith("..", StringComparison.Ordinal)) return def;

        bool changed = false;
        var layers = new SpriteLayerDefinition[def.Layers.Count];
        for (int i = 0; i < def.Layers.Count; i++)
        {
            var layer = def.Layers[i];
            if (!string.IsNullOrEmpty(layer.SourceRef) &&
                !layer.SourceRef.StartsWith('#') &&
                !layer.SourceRef.Contains('/') &&
                !layer.SourceRef.Contains('\\'))
            {
                layers[i] = layer with { SourceRef = $"{dir}/{layer.SourceRef}" };
                changed = true;
            }
            else
            {
                layers[i] = layer;
            }
        }
        return changed ? def with { Layers = layers } : def;
    }

    internal async ValueTask<SpriteCompositionDefinition?> ParseCoordinatesOnlyAsync(
        string name, IBinarySource s, OperationContext c)
    {
        var limits = c.Limits;
        try
        {
            if (Magic(s, "KBAD100\0"u8))
                return Layers(name, Pbd.Read(s, limits), limits, false);
            if (IsBinaryPbd(s))
            {
                byte[] raw = Bytes(s, 0, s.Length, limits.MaxMetadataBytes);
                if (!PbdDecoder.TryDecode(raw, out byte[] plain)) return null;
                int nodeLimit = (int)Math.Min(1_000_000L, Math.Max(4096L, (long)limits.MaxEntryCount * 32));
                if (!PbdDecoder.TryReadJson(plain, nodeLimit, out var tree) || tree is null) return null;
                return Layers(name, tree, limits, pimg: false, reverseZOrder: true, opacityByteScale: true);
            }
            string text = Text(s, limits.MaxMetadataBytes).TrimStart(' ', '\r', '\n');
            if (text.StartsWith('{') || text.StartsWith('['))
                return Layers(name, System.Text.Json.Nodes.JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false }), limits, false);
            if (!text.Contains('\t') || HasVariantDirectives(text)) return null;
            return await ValueTask.FromResult(ParseTsvSprite(name, text, limits)).ConfigureAwait(false);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return null;
        }
    }
}

public sealed partial class KrkrStandMetadataReader()
    : ClassicFormat("metadata.krkr.stand", "Kirikiri stand", "Kirikiri", ".stand"), ISpriteMetadataReader
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name)) return false;
        string text = DecodeStandText(s, limits.MaxProbeBytes, probe: true);
        return text.Contains("=>", StringComparison.Ordinal) &&
               (text.Contains("filename", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("xoff", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("yoff", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("levels", StringComparison.OrdinalIgnoreCase));
    }

    public async ValueTask<Result<IReadOnlyList<SpriteCompositionDefinition>>> ReadAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Kirikiri stand file.");
            Require(context.CompanionResolver is not null, "Kirikiri .stand requires a companion resolver.");

            string text = DecodeStandText(source, context.Limits.MaxMetadataBytes, probe: false);
            var matches = System.Text.RegularExpressions.Regex.Matches(
                text,
                """["']?filename["']?\s*=>\s*(?:"(?<file>[^"]+)"|'(?<file>[^']+)')""",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.CultureInvariant |
                System.Text.RegularExpressions.RegexOptions.NonBacktracking);

            var stems = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                string f = Path.GetFileNameWithoutExtension(m.Groups["file"].Value.Replace('\\', '/'));
                if (!string.IsNullOrWhiteSpace(f) && seen.Add(f)) stems.Add(f);
            }
            Require(stems.Count > 0, "Kirikiri .stand contains no filename references.");

            string charFolder = Path.GetFileNameWithoutExtension(virtualName);
            var fgReader = new KrkrFgimageMetadataReader();
            var results = new List<SpriteCompositionDefinition>();
            string[] suffixes = ["", "_0", "_l", "_ll", "_m", "_s"];
            string[] exts = [".pbd", ".txt"];

            foreach (string stem in stems)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                SpriteCompositionDefinition? loaded = null;
                var candidatePaths = new List<string>();
                foreach (string suf in suffixes)
                {
                    foreach (string ext in exts)
                    {
                        candidatePaths.Add($"{stem}{suf}{ext}");
                        if (!string.IsNullOrWhiteSpace(charFolder))
                            candidatePaths.Add($"{charFolder}/{stem}{suf}{ext}");
                    }
                }
                foreach (string cand in candidatePaths)
                {
                    var opened = await context.CompanionResolver!.TryOpenCompanionAsync(cand, context).ConfigureAwait(false);
                    if (!opened.IsSuccess) continue;
                    await using var fileSrc = opened.Value;
                    var parsed = await fgReader.ReadAsync(cand, fileSrc, context).ConfigureAwait(false);
                    if (parsed.IsSuccess && parsed.Value.Count > 0)
                    {
                        var def = KrkrFgimageMetadataReader.QualifyLayerPaths(parsed.Value[0], cand);
                        var meta = def.Metadata is null
                            ? new Dictionary<string, string>(StringComparer.Ordinal)
                            : new Dictionary<string, string>(def.Metadata, StringComparer.Ordinal);
                        meta["stand.file"] = stem;
                        loaded = def with { Metadata = meta };
                        break;
                    }
                }
                if (loaded is not null) results.Add(loaded);
            }

            Require(results.Count > 0, "Kirikiri .stand references could not be resolved.");
            return Result<IReadOnlyList<SpriteCompositionDefinition>>.Ok(results);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IReadOnlyList<SpriteCompositionDefinition>>(e, virtualName);
        }
    }

    private static string DecodeStandText(IBinarySource s, long max, bool probe)
    {
        var bytes = Bytes(s, 0, probe ? Math.Min(s.Length, max) : s.Length, max);
        if (KirikiriTextWrapper.HasHeader(bytes))
        {
            long maxProbeRead = Math.Min(max * 16L, 2L * 1024 * 1024);
            if (probe && bytes[2] == 2 && bytes.Length < s.Length && s.Length <= maxProbeRead)
                bytes = Bytes(s, 0, s.Length, maxProbeRead);
            long maxDecoded = probe
                ? KirikiriTextWrapper.MaxUncompressedBytes
                : Math.Min(max, KirikiriTextWrapper.MaxUncompressedBytes);
            if (KirikiriTextWrapper.TryDecodeText(bytes, out string unwrapped, out _, maxDecoded, allowTruncatedStream: probe))
                return unwrapped;
        }
        if (bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble)) return Wide.GetString(bytes, 2, bytes.Length - 2);
        try { return Utf8.GetString(bytes).TrimStart('\ufeff'); }
        catch (DecoderFallbackException) { return Sjis.GetString(bytes); }
    }
}
