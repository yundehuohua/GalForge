using System.Text.RegularExpressions;
using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>Infers editable layer groups from loose English or Japanese sprite names.</summary>
public static partial class SmartFilenameGrouper
{
    private enum Kind { Body, Clothing, Other, Expression, Blush, Accessory }

    [GeneratedRegex(@"^(?:pose|stand|ポーズ|立ち絵?|立絵)[a-z0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Pose();

    [GeneratedRegex(@"^(?:(?<body>body|base|素体|体|身体|本体|ベース)" +
        @"|(?<clothing>服|衣服|衣装|制服|cloth(?:es|ing)?|outfit|dress|costume)" +
        @"|(?<expression>face|expr(?:ession)?|顔|表情|笑顔|笑い|泣き|smile|happy|sad|angry)" +
        @"|(?<blush>blush|頬|ほほ|頬染め|赤面|照れ)" +
        @"|(?<accessory>accessor(?:y|ies)|acc|hat|ribbon|アクセ(?:サリー?)?|小物|帽子|リボン))" +
        @"[a-z]?\d*$", RegexOptions.CultureInvariant)]
    private static partial Regex Part();

    private static Kind? Classify(string token)
    {
        if (Pose().IsMatch(token)) return Kind.Body;
        var match = Part().Match(token);
        if (!match.Success) return null;
        if (match.Groups["body"].Success) return Kind.Body;
        if (match.Groups["clothing"].Success) return Kind.Clothing;
        if (match.Groups["blush"].Success) return Kind.Blush;
        if (match.Groups["accessory"].Success) return Kind.Accessory;
        return Kind.Expression;
    }

    /// <summary>
    /// Body/pose choices are required. Clothing and expressions are optional alternatives.
    /// Blush, accessories and unknown parts are independently toggleable.
    /// </summary>
    public static SpriteCompositionDefinition GroupFiles(string groupName,
        IReadOnlyList<(string FilePath, int Width, int Height)> files)
    {
        if (files.Count == 0 || files.Any(f => f.Width != files[0].Width || f.Height != files[0].Height ||
            !SpriteGeometry.Fits(f.Width, f.Height)))
            throw new ArgumentException("Expected images sharing one valid canvas.", nameof(files));

        var groups = new Dictionary<string, SpriteGroupDefinition>();
        var layers = new List<SpriteLayerDefinition>();
        foreach (var (path, _, _) in files)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            string[] tokens = name.ToLowerInvariant().Split(['_', '-', ' ', '.', '　'], StringSplitOptions.RemoveEmptyEntries);
            int first = Array.FindIndex(tokens, t => Classify(t).HasValue);
            string prefix = string.Join('_', tokens.Take(first < 0 ? 1 : first));
            Kind kind = Kind.Other;
            for (int i = Math.Max(0, first); i < tokens.Length; i++)
                if (Classify(tokens[i]) is { } part) kind = part;

            // A pose alone is a body choice. On overlays it qualifies the character.
            if (kind != Kind.Body && first >= 0 && Pose().IsMatch(tokens[first]))
                prefix = string.Join('_', tokens.Take(first + 1));
            string label = string.IsNullOrEmpty(prefix) ? kind.ToString() : $"{prefix} {kind}";
            string id = label.Replace(' ', '_').ToLowerInvariant();
            bool exclusive = kind is Kind.Body or Kind.Clothing or Kind.Expression;
            int z = (int)kind * 100;
            bool added = groups.TryAdd(id, new(id, label, exclusive, kind == Kind.Body, z));
            bool visible = exclusive ? added : kind == Kind.Other;
            layers.Add(new($"layer-{layers.Count + 1}", name, path, ZIndex: z, Visible: visible, GroupId: id));
        }

        return new(groupName, groupName, files[0].Width, files[0].Height,
            groups.Values.OrderBy(g => g.SortOrder).ToArray(), layers);
    }
}
