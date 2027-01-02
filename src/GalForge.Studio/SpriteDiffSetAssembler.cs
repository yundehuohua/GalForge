using System.Globalization;
using System.Text.RegularExpressions;
using GalForge.Core.Studio;

namespace GalForge.Studio;

public sealed record SpriteDiffLayerInput(
    string Key,
    string DisplayName,
    int Width,
    int Height,
    int OffsetX = 0,
    int OffsetY = 0,
    int CanvasWidth = 0,
    int CanvasHeight = 0,
    bool HasOffset = false,
    SpriteSourceRect? SourceRect = null);

/// <summary>
/// Automatically assembles Event CG differential sets and loose offset-aligned sprite sets
/// into editable, mutually-exclusive layered compositions.
/// </summary>
public static partial class SpriteDiffSetAssembler
{
    private const int MaxSiblingMatches = 256;

    [GeneratedRegex(@"^(?<stem>.+?)(?:[_\-](?<suf>base|body|diff\d*|on|off|\d{1,4}[a-z]{0,2}|[a-z]\d{0,3})|(?<suf>[a-z]))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiffSuffixRegex();

    [GeneratedRegex(@"^(?:ev|cg|bg|st|ch|fg|sd|cin|scene|event)[_\-\d]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CgOrSpritePrefixRegex();

    [GeneratedRegex(@"(\d+|\D+)", RegexOptions.CultureInvariant)]
    private static partial Regex NaturalTokenRegex();

    private readonly record struct NormItem(
        SpriteDiffLayerInput Input,
        int X,
        int Y,
        int W,
        int H,
        string? Role)
    {
        public long Area => (long)W * H;
        public long Right => (long)X + W;
        public long Bottom => (long)Y + H;
    }

    public static bool TryAssembleSelection(
        string name,
        IReadOnlyList<SpriteDiffLayerInput> inputs,
        bool requireStrongSignal,
        out SpriteCompositionDefinition? composition)
    {
        composition = null;
        if (inputs.Count < 2) return false;
        if (inputs.Any(i => i.Width <= 0 || i.Height <= 0)) return false;

        int EffectiveW(SpriteDiffLayerInput i) => i.SourceRect?.Width ?? i.Width;
        int EffectiveH(SpriteDiffLayerInput i) => i.SourceRect?.Height ?? i.Height;

        var areas = inputs.Select(i => (long)EffectiveW(i) * EffectiveH(i)).ToArray();
        long maxArea = areas.Max();
        long minArea = areas.Min();
        bool hasAnyOffset = inputs.Any(i => i.HasOffset || i.OffsetX != 0 || i.OffsetY != 0);
        bool allSameSize = inputs.All(i => EffectiveW(i) == EffectiveW(inputs[0]) && EffectiveH(i) == EffectiveH(inputs[0]));
        bool hasMixedSize = minArea < maxArea * 60 / 100;
        var roles = inputs.Select(i => SpritePartNames.Classify(Path.GetFileNameWithoutExtension(i.DisplayName))).ToArray();
        bool hasKnownRole = roles.Any(r => r is not null);
        bool hasExplicitBase = inputs.Any(i => IsExplicitBaseStem(Path.GetFileNameWithoutExtension(i.DisplayName)));
        string? commonStem = FindCommonStem(inputs.Select(i => Path.GetFileNameWithoutExtension(i.DisplayName)).ToArray());

        bool IsOverlayRole(string? role) => role is "表情" or "眼睛" or "嘴型" or "眉毛" or "脸红" or "配饰" or "眼镜" or "帽子";

        if (requireStrongSignal)
        {
            bool offsetSignal = hasAnyOffset && (hasMixedSize || inputs.All(i => i.HasOffset));
            bool stemSignal = commonStem is { Length: >= 3 } &&
                              (hasMixedSize || CgOrSpritePrefixRegex().IsMatch(commonStem) || hasKnownRole || hasExplicitBase);
            if (!offsetSignal && !stemSignal) return false;
        }

        // Delegate full same-canvas sprite-part folders directly to SmartFilenameGrouper when there are no offsets
        // and either overlay roles are classified or every file has a recognized role (so unclassified face overlays
        // beside *_base are not turned on simultaneously as Kind.Other).
        if (!hasAnyOffset && allSameSize && hasKnownRole &&
            roles.Count(r => r is not null) >= 2 &&
            (roles.Any(IsOverlayRole) || roles.All(r => r is not null)) &&
            SpriteGeometry.Fits(EffectiveW(inputs[0]), EffectiveH(inputs[0])))
        {
            var grouper = SmartFilenameGrouper.GroupFiles(
                name,
                inputs.Select(i => (i.Key, EffectiveW(i), EffectiveH(i))).ToArray());
            var renamedLayers = grouper.Layers.Select((l, idx) =>
                l with { DisplayName = Path.GetFileNameWithoutExtension(inputs[idx].DisplayName), SourceRef = inputs[idx].Key, SourceRect = inputs[idx].SourceRect })
                .ToArray();
            composition = grouper with
            {
                Layers = renamedLayers,
                SourceFormatId = "studio.diff.auto"
            };
            return true;
        }

        bool hasContainerCanvas = inputs.Any(i => i.CanvasWidth > 0 && i.CanvasHeight > 0);
        bool anyNegative = inputs.Any(i => i.OffsetX < 0 || i.OffsetY < 0);
        bool allHaveOffsets = inputs.All(i => i.HasOffset);
        int minX = inputs.Min(i => i.OffsetX);
        int minY = inputs.Min(i => i.OffsetY);
        int shiftX = anyNegative || (allHaveOffsets && !hasContainerCanvas && minX > 0) ? -minX : 0;
        int shiftY = anyNegative || (allHaveOffsets && !hasContainerCanvas && minY > 0) ? -minY : 0;

        var items = inputs.Select((inp, idx) => new NormItem(
            inp,
            inp.OffsetX + shiftX,
            inp.OffsetY + shiftY,
            EffectiveW(inp),
            EffectiveH(inp),
            roles[idx])).ToArray();

        int canvasW = Math.Max(1, Math.Max(
            hasContainerCanvas && shiftX == 0 ? inputs.Max(i => i.CanvasWidth) : 0,
            (int)Math.Clamp(items.Max(i => i.Right), 1L, 16384L)));
        int canvasH = Math.Max(1, Math.Max(
            hasContainerCanvas && shiftY == 0 ? inputs.Max(i => i.CanvasHeight) : 0,
            (int)Math.Clamp(items.Max(i => i.Bottom), 1L, 16384L)));
        if (!SpriteGeometry.Fits(canvasW, canvasH)) return false;

        var fullCandidates = items
            .Where(i => i.Area >= maxArea * 60 / 100 && !IsOverlayRole(i.Role))
            .OrderBy(i => NaturalSortKey(Path.GetFileNameWithoutExtension(i.Input.DisplayName)), StringComparer.OrdinalIgnoreCase)
            .ToList();
        var explicitBases = fullCandidates
            .Where(i => IsExplicitBaseStem(Path.GetFileNameWithoutExtension(i.Input.DisplayName)))
            .ToList();
        bool splitByExplicitBase = explicitBases.Count > 0 && explicitBases.Count < fullCandidates.Count;
        var bases = splitByExplicitBase ? explicitBases : fullCandidates;
        if (bases.Count == 0)
        {
            bases.Add(items.OrderByDescending(i => i.Area).First());
        }

        var baseKeys = bases.Select(b => b.Input.Key).ToHashSet(StringComparer.Ordinal);
        var patches = items
            .Where(i => !baseKeys.Contains(i.Input.Key))
            .OrderBy(i => NaturalSortKey(Path.GetFileNameWithoutExtension(i.Input.DisplayName)), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var groups = new List<SpriteGroupDefinition>();
        var layers = new List<SpriteLayerDefinition>(items.Length);
        int z = 0;

        string? baseGroupId = bases.Count > 1 ? "base" : null;
        if (baseGroupId is not null)
            groups.Add(new(baseGroupId, patches.Count > 0 ? "底图" : "差分", MutuallyExclusive: true, Required: true, SortOrder: 0));

        for (int i = 0; i < bases.Count; i++)
        {
            var b = bases[i];
            layers.Add(new(
                $"base_{i}",
                Path.GetFileNameWithoutExtension(b.Input.DisplayName),
                b.Input.Key,
                b.X,
                b.Y,
                z++,
                Visible: i == 0,
                GroupId: baseGroupId,
                SourceRect: b.Input.SourceRect,
                Metadata: SizeMeta(b.W, b.H)));
        }

        int sortOrder = 1;
        // Named overlay roles become distinct mutually-exclusive groups.
        foreach (var roleGroup in patches.Where(p => p.Role is not null).GroupBy(p => p.Role!))
        {
            var members = roleGroup.ToArray();
            string gid = $"role_{sortOrder}";
            bool required = roleGroup.Key == "表情";
            groups.Add(new(gid, roleGroup.Key, MutuallyExclusive: members.Length > 1 || !required, Required: required, SortOrder: sortOrder++));
            for (int i = 0; i < members.Length; i++)
            {
                var p = members[i];
                layers.Add(new(
                    $"patch_{layers.Count}",
                    Path.GetFileNameWithoutExtension(p.Input.DisplayName),
                    p.Input.Key,
                    p.X,
                    p.Y,
                    z++,
                    Visible: required && i == 0,
                    GroupId: gid,
                    SourceRect: p.Input.SourceRect,
                    Metadata: SizeMeta(p.W, p.H)));
            }
        }

        // Unclassified patches (Event CG diffs) are clustered by spatial overlap.
        var unclassified = patches.Where(p => p.Role is null).ToArray();
        var clusters = ClusterOverlapping(unclassified);
        for (int ci = 0; ci < clusters.Count; ci++)
        {
            var cluster = clusters[ci];
            string gid = $"diff_{ci + 1}";
            string label = clusters.Count == 1 ? "差分" : $"差分 {ci + 1}";
            groups.Add(new(gid, label, MutuallyExclusive: true, Required: false, SortOrder: sortOrder++));
            for (int i = 0; i < cluster.Count; i++)
            {
                var p = cluster[i];
                layers.Add(new(
                    $"diff_{layers.Count}",
                    Path.GetFileNameWithoutExtension(p.Input.DisplayName),
                    p.Input.Key,
                    p.X,
                    p.Y,
                    z++,
                    Visible: splitByExplicitBase && i == 0,
                    GroupId: gid,
                    SourceRect: p.Input.SourceRect,
                    Metadata: SizeMeta(p.W, p.H)));
            }
        }

        string title = commonStem is { Length: >= 2 } ? commonStem : name;
        composition = new SpriteCompositionDefinition(
            title,
            title,
            canvasW,
            canvasH,
            groups,
            layers,
            SourceFormatId: "studio.diff.auto",
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" });
        return true;
    }

    public static IReadOnlyList<string> FindSiblingDiffNames(string targetName, IReadOnlyList<string> allSiblingNames)
    {
        string targetStem = Path.GetFileNameWithoutExtension(targetName);
        string family = ExtractFamilyStem(targetStem);
        if (family.Length < 2) return [targetName];

        var matches = new List<string>();
        foreach (string sib in allSiblingNames)
        {
            string stem = Path.GetFileNameWithoutExtension(sib);
            if (string.Equals(sib, targetName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ExtractFamilyStem(stem), family, StringComparison.OrdinalIgnoreCase) ||
                (stem.StartsWith(family, StringComparison.OrdinalIgnoreCase) &&
                 IsAllowedDiffSuffix(stem[family.Length..])))
            {
                matches.Add(sib);
                if (matches.Count >= MaxSiblingMatches) break;
            }
        }

        matches.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(
            NaturalSortKey(Path.GetFileNameWithoutExtension(a)),
            NaturalSortKey(Path.GetFileNameWithoutExtension(b))));
        return matches;
    }

    private static bool IsAllowedDiffSuffix(string suffix)
    {
        if (suffix.Length == 0) return true;
        if (suffix.Length == 1 && char.IsAsciiLetter(suffix[0])) return true;
        if (suffix[0] is '_' or '-')
        {
            string rest = suffix[1..];
            if (rest.Length == 0) return false;
            return rest.Length <= 6 && rest.All(char.IsAsciiLetterOrDigit);
        }
        return suffix.Length <= 3 && suffix.All(char.IsAsciiDigit);
    }

    private static bool IsExplicitBaseStem(string stem)
    {
        if (stem.Length >= 7 &&
            (stem.EndsWith("_base", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("-base", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("_body", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("-body", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (stem.Length >= 8 && stem.EndsWith("base", StringComparison.OrdinalIgnoreCase))
        {
            string prefix = stem[..^4];
            return char.IsAsciiDigit(prefix[^1]) && (prefix.Contains('_') || prefix.Contains('-'));
        }

        return false;
    }

    private static string ExtractFamilyStem(string stem)
    {
        var m = DiffSuffixRegex().Match(stem);
        if (m.Success)
        {
            string candidate = m.Groups["stem"].Value.TrimEnd('_', '-');
            if (candidate.Length >= 2) return candidate;
        }
        return stem;
    }

    private static string? FindCommonStem(IReadOnlyList<string> stems)
    {
        if (stems.Count < 2) return null;
        var families = stems.Select(ExtractFamilyStem).ToArray();
        if (families.All(f => string.Equals(f, families[0], StringComparison.OrdinalIgnoreCase)))
            return families[0];

        string prefix = stems[0];
        for (int i = 1; i < stems.Count; i++)
        {
            int max = Math.Min(prefix.Length, stems[i].Length);
            int len = 0;
            while (len < max && char.ToUpperInvariant(prefix[len]) == char.ToUpperInvariant(stems[i][len])) len++;
            prefix = prefix[..len];
            if (prefix.Length == 0) return null;
        }
        prefix = prefix.TrimEnd('_', '-', ' ');
        return prefix.Length >= 2 ? prefix : null;
    }

    private static List<List<NormItem>> ClusterOverlapping(NormItem[] items)
    {
        var clusters = new List<List<NormItem>>();
        foreach (var item in items)
        {
            bool placed = false;
            foreach (var cluster in clusters)
            {
                if (cluster.Any(existing => ComputeIoU(existing, item) >= 0.25 ||
                                            (existing.X == item.X && existing.Y == item.Y)))
                {
                    cluster.Add(item);
                    placed = true;
                    break;
                }
            }
            if (!placed) clusters.Add([item]);
        }
        return clusters;
    }

    private static double ComputeIoU(NormItem a, NormItem b)
    {
        long left = Math.Max(a.X, b.X);
        long top = Math.Max(a.Y, b.Y);
        long right = Math.Min(a.Right, b.Right);
        long bottom = Math.Min(a.Bottom, b.Bottom);
        if (right <= left || bottom <= top) return 0;
        double inter = (right - left) * (double)(bottom - top);
        double union = a.Area + b.Area - inter;
        return union > 0 ? inter / union : 0;
    }

    private static string NaturalSortKey(string value) =>
        NaturalTokenRegex().Replace(value, m =>
            char.IsAsciiDigit(m.Value[0]) ? m.Value.PadLeft(10, '0') : m.Value);

    private static Dictionary<string, string> SizeMeta(int w, int h) => new(StringComparer.Ordinal)
    {
        ["width"] = w.ToString(CultureInfo.InvariantCulture),
        ["height"] = h.ToString(CultureInfo.InvariantCulture)
    };
}
