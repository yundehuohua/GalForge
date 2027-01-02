using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal static class LuaTableHelper
{
    public static string StripComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inDouble = false, inSingle = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inDouble)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length) sb.Append(text[++i]);
                else if (c == '"') inDouble = false;
                continue;
            }
            if (inSingle)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length) sb.Append(text[++i]);
                else if (c == '\'') inSingle = false;
                continue;
            }
            if (c == '"') { inDouble = true; sb.Append(c); continue; }
            if (c == '\'') { inSingle = true; sb.Append(c); continue; }
            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                if (i + 3 < text.Length && text[i + 2] == '[' && text[i + 3] == '[')
                {
                    int close = text.IndexOf("]]", i + 4, StringComparison.Ordinal);
                    if (close < 0) break;
                    i = close + 1;
                    continue;
                }
                while (i < text.Length && text[i] is not ('\r' or '\n')) i++;
                if (i < text.Length) sb.Append(text[i]);
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string? ExtractBlock(string text, string key, int startIndex = 0)
    {
        int idx = FindAssignment(text, key, startIndex);
        if (idx < 0) return null;
        int brace = text.IndexOf('{', idx);
        if (brace < 0) return null;
        return ExtractBalancedBraces(text, brace, out _);
    }

    public static int FindAssignment(string text, string key, int startIndex = 0)
    {
        for (int i = startIndex; i < text.Length;)
        {
            int pos = text.IndexOf(key, i, StringComparison.OrdinalIgnoreCase);
            if (pos < 0) return -1;
            bool leftOk = pos == 0 || !(char.IsLetterOrDigit(text[pos - 1]) || text[pos - 1] == '_');
            int after = pos + key.Length;
            bool rightOk = after >= text.Length || !(char.IsLetterOrDigit(text[after]) || text[after] == '_');
            if (leftOk && rightOk)
            {
                int p = after;
                while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
                if (p < text.Length && text[p] == '=')
                {
                    p++;
                    while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
                    if (p < text.Length && text[p] == '{') return p;
                }
            }
            i = after;
        }
        return -1;
    }

    public static string? ExtractBalancedBraces(string text, int openIndex, out int closeIndex)
    {
        closeIndex = -1;
        if (openIndex < 0 || openIndex >= text.Length || text[openIndex] != '{') return null;
        int depth = 0;
        bool inDouble = false, inSingle = false;
        for (int i = openIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (inDouble)
            {
                if (c == '\\' && i + 1 < text.Length) i++;
                else if (c == '"') inDouble = false;
                continue;
            }
            if (inSingle)
            {
                if (c == '\\' && i + 1 < text.Length) i++;
                else if (c == '\'') inSingle = false;
                continue;
            }
            if (c == '"') inDouble = true;
            else if (c == '\'') inSingle = true;
            else if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    closeIndex = i;
                    return text.Substring(openIndex + 1, i - openIndex - 1);
                }
            }
        }
        return null;
    }

    public static IReadOnlyList<string> SplitTopLevelEntries(string body)
    {
        var items = new List<string>();
        int depth = 0, start = 0;
        bool inDouble = false, inSingle = false;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (inDouble)
            {
                if (c == '\\' && i + 1 < body.Length) i++;
                else if (c == '"') inDouble = false;
                continue;
            }
            if (inSingle)
            {
                if (c == '\\' && i + 1 < body.Length) i++;
                else if (c == '\'') inSingle = false;
                continue;
            }
            if (c == '"') inDouble = true;
            else if (c == '\'') inSingle = true;
            else if (c == '{') depth++;
            else if (c == '}' && depth > 0) depth--;
            else if (c == ',' && depth == 0)
            {
                string part = body[start..i].Trim();
                if (part.Length > 0) items.Add(part);
                start = i + 1;
            }
        }
        string tail = body[start..].Trim();
        if (tail.Length > 0) items.Add(tail);
        return items;
    }

    public static string? Unquote(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length >= 2 && ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            return trimmed[1..^1];
        return null;
    }
}

public sealed partial class ArtemisSpriteMetadataReader()
    : SpriteReader("metadata.artemis.sprite", "Artemis sprite table", "Artemis", ".ipt", ".ast")
{
    private static readonly Regex Fields = new(
        """(?<key>[a-z_]+)\s*[:=]\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[-.\w/\\]+))""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex QuotedLiteral = new(
        """(?:"(?<value>[^"]+)"|'(?<value>[^']+)')""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ModeExpr = new(
        """\bmode\s*=\s*(?:"(?<mode>[^"]+)"|'(?<mode>[^']+)')""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ScenarioMarker = new(
        """\b(?:astver|astname|linknext|linkback)\s*=|\b(?:ast|text|block_\d+)\s*=\s*\{|\{\s*["'](?:text|savetitle|bgm|se|vo|cgdel|fgdel|fgact|msgoff|msgon|extrans|quake|movie|select|excall|exreturn|rt2|ruby)["']\s*[,}]""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ScenarioStageCommand = new(
        """^\s*["'](?:bg|fg|fg2|cg|ev)["']\s*,""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ScenarioStageAttr = new(
        """\b(?:path\s*=\s*["']:|(?:speed|time|sync|ch|mx|my)\s*=)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name)) return false;
        string text = LuaTableHelper.StripComments(Text(s, limits.MaxProbeBytes, true));
        if (IsScenarioScript(name, text)) return false;
        if (TryParseStructuredIpt(name, text, limits, probeOnly: true, out _)) return true;
        return Rows(text).Any(IsLayer);
    }

    private static bool IsScenarioScript(string name, string text)
    {
        if (ScenarioMarker.IsMatch(text)) return true;
        bool isAst = Path.GetExtension(name).Equals(".ast", StringComparison.OrdinalIgnoreCase);
        foreach (string fragment in text.Split(['{', '}'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (ScenarioStageCommand.IsMatch(fragment) && (isAst || ScenarioStageAttr.IsMatch(fragment)))
                return true;
        }
        return false;
    }

    private static bool IsInt(JsonNode? node) =>
        node is JsonValue v && int.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool OptionalInt(JsonObject row, string key) =>
        row[key] is null || IsInt(row[key]);

    private static bool IsLayer(JsonObject row)
    {
        string? source = (row["file"] ?? row["storage"] ?? row["filename"] ?? row["source"] ?? row["name"])?.ToString();
        return !string.IsNullOrWhiteSpace(source) &&
               (row["x"] ?? row["left"]) != null && (row["y"] ?? row["top"]) != null &&
               OptionalInt(row, "x") && OptionalInt(row, "left") &&
               OptionalInt(row, "y") && OptionalInt(row, "top") &&
               OptionalInt(row, "width") && OptionalInt(row, "height");
    }

    private static IEnumerable<JsonObject> Rows(string text)
    {
        foreach (string fragment in text.Split(['{', '}'], StringSplitOptions.RemoveEmptyEntries))
        {
            var row = new JsonObject();
            foreach (Match m in Fields.Matches(fragment))
            {
                string key = m.Groups["key"].Value.ToLowerInvariant();
                if (row.ContainsKey(key) && IsLayer(row)) { yield return row; row = new(); }
                row[key] = m.Groups["value"].Value;
            }
            if (row.Count > 0) yield return row;
        }
    }

    private static bool TryParseStructuredIpt(
        string name, string text, ResourceLimits limits, bool probeOnly, out SpriteCompositionDefinition? definition)
    {
        definition = null;
        string? mode = ModeExpr.Match(text) is { Success: true } mm ? mm.Groups["mode"].Value.Trim().ToLowerInvariant() : null;
        int iptOpen = LuaTableHelper.FindAssignment(text, "ipt");
        if (iptOpen < 0) return false;
        string? iptBody = LuaTableHelper.ExtractBalancedBraces(text, iptOpen, out _);
        if (iptBody is null) return false;

        string? baseFile = null;
        int canvasW = 0, canvasH = 0;
        var layers = new List<SpriteLayerDefinition>();
        var groups = new List<SpriteGroupDefinition>();
        int count = 0;

        foreach (string entry in LuaTableHelper.SplitTopLevelEntries(iptBody))
        {
            if (entry.StartsWith("base", StringComparison.OrdinalIgnoreCase))
            {
                int brace = entry.IndexOf('{');
                if (brace < 0) continue;
                string? baseBody = LuaTableHelper.ExtractBalancedBraces(entry, brace, out _);
                if (baseBody is null) continue;
                foreach (string field in LuaTableHelper.SplitTopLevelEntries(baseBody))
                {
                    if (!field.Contains('=') && baseFile is null && LuaTableHelper.Unquote(field) is { Length: > 0 } q)
                    {
                        baseFile = q;
                        continue;
                    }
                    var m = Fields.Match(field);
                    if (!m.Success) continue;
                    string k = m.Groups["key"].Value.ToLowerInvariant();
                    string v = m.Groups["value"].Value;
                    if (k is "w" or "width" && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w > 0)
                        canvasW = w;
                    else if (k is "h" or "height" && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) && h > 0)
                        canvasH = h;
                    else if (k is "file" or "source" or "storage" && !string.IsNullOrWhiteSpace(v))
                        baseFile = v;
                }
                continue;
            }

            if (!entry.StartsWith('{')) continue;
            string? rowBody = LuaTableHelper.ExtractBalancedBraces(entry, 0, out _);
            if (rowBody is null) continue;
            if (!probeOnly) Size(++count, limits.MaxEntryCount);

            if (mode is "anime_full" or "anime")
            {
                string? frameFile = null;
                foreach (string field in LuaTableHelper.SplitTopLevelEntries(rowBody))
                {
                    if (!field.Contains('=') && LuaTableHelper.Unquote(field) is { Length: > 0 } q)
                    {
                        frameFile = q;
                        break;
                    }
                    var fm = Fields.Match(field);
                    if (fm.Success && fm.Groups["key"].Value.ToLowerInvariant() is "file" or "source" or "storage" &&
                        !string.IsNullOrWhiteSpace(fm.Groups["value"].Value))
                    {
                        frameFile = fm.Groups["value"].Value;
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(frameFile)) continue;
                if (probeOnly) return true;
                int idx = layers.Count;
                layers.Add(new($"frame_{idx + 1}", Path.GetFileNameWithoutExtension(frameFile), frameFile,
                    0, 0, idx, Visible: idx == 0, GroupId: "frames"));
                continue;
            }

            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? positional = null;
            foreach (Match fm in Fields.Matches(rowBody))
                attrs[fm.Groups["key"].Value] = fm.Groups["value"].Value;
            foreach (string field in LuaTableHelper.SplitTopLevelEntries(rowBody))
            {
                if (!field.Contains('=') && positional is null && LuaTableHelper.Unquote(field) is { Length: > 0 } q)
                {
                    positional = q;
                    break;
                }
            }

            string? file = attrs.GetValueOrDefault("file") ?? attrs.GetValueOrDefault("storage") ??
                           attrs.GetValueOrDefault("filename") ?? attrs.GetValueOrDefault("source") ??
                           attrs.GetValueOrDefault("name");
            if (string.IsNullOrWhiteSpace(file))
                continue;

            int x = 0, y = 0;
            bool xOk = TryGetInt(attrs, "x", "left", out x);
            bool yOk = TryGetInt(attrs, "y", "top", out y);
            if (!xOk || !yOk) continue;

            if (probeOnly) return true;
            string id = attrs.GetValueOrDefault("id") ?? (layers.Count + 1).ToString(CultureInfo.InvariantCulture);
            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            if (TryGetInt(attrs, "w", "width", out int lw) && lw > 0) meta["width"] = lw.ToString(CultureInfo.InvariantCulture);
            if (TryGetInt(attrs, "h", "height", out int lh) && lh > 0) meta["height"] = lh.ToString(CultureInfo.InvariantCulture);
            layers.Add(new(id, positional ?? Path.GetFileNameWithoutExtension(file), file, x, y,
                layers.Count + 1, Visible: true, Metadata: meta.Count > 0 ? meta : null));
        }

        if (layers.Count == 0) return false;
        if (probeOnly) return true;

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mode == "diff" && !string.IsNullOrWhiteSpace(baseFile))
        {
            var baseMeta = new Dictionary<string, string>(StringComparer.Ordinal);
            if (canvasW > 0) baseMeta["width"] = canvasW.ToString(CultureInfo.InvariantCulture);
            if (canvasH > 0) baseMeta["height"] = canvasH.ToString(CultureInfo.InvariantCulture);
            var baseLayer = new SpriteLayerDefinition("base", Path.GetFileNameWithoutExtension(baseFile), baseFile,
                0, 0, 0, Visible: true, Metadata: baseMeta.Count > 0 ? baseMeta : null);
            layers.Insert(0, baseLayer);
            metadata["explicit_z"] = "1";
        }
        else if (mode == "cut")
        {
            for (int i = 0; i < layers.Count; i++) layers[i] = layers[i] with { ZIndex = i };
            metadata["explicit_z"] = "1";
        }
        else if (mode is "anime_full" or "anime")
        {
            groups.Add(new("frames", "动画帧", MutuallyExclusive: true, Required: true, SortOrder: 0));
            metadata["explicit_z"] = "1";
        }

        int finalW = canvasW > 0 ? canvasW : Math.Max(1, layers.Max(l => Math.Max(1, l.OffsetX + (l.Metadata is not null && l.Metadata.TryGetValue("width", out var ws) && int.TryParse(ws, out int ww) ? ww : 1))));
        int finalH = canvasH > 0 ? canvasH : Math.Max(1, layers.Max(l => Math.Max(1, l.OffsetY + (l.Metadata is not null && l.Metadata.TryGetValue("height", out var hs) && int.TryParse(hs, out int hh) ? hh : 1))));
        Pixels(finalW, finalH, limits);
        definition = new SpriteCompositionDefinition(
            name,
            Path.GetFileNameWithoutExtension(name),
            finalW,
            finalH,
            groups,
            layers,
            SourceFormatId: "metadata.artemis.sprite",
            Metadata: metadata.Count > 0 ? metadata : null);
        return true;
    }

    private static bool TryGetInt(Dictionary<string, string> map, string primary, string fallback, out int value)
    {
        value = 0;
        if (map.TryGetValue(primary, out string? raw) || map.TryGetValue(fallback, out raw))
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        return false;
    }

    protected override ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        string text = LuaTableHelper.StripComments(Text(s, c.Limits.MaxMetadataBytes));
        Require(!IsScenarioScript(name, text), "Artemis scenario script is not sprite metadata.");
        if (TryParseStructuredIpt(name, text, c.Limits, probeOnly: false, out var structured) && structured is not null)
            return ValueTask.FromResult(structured);

        var layers = new JsonArray();
        var root = new JsonObject { ["layers"] = layers };
        foreach (var row in Rows(text))
        {
            if (IsLayer(row))
            {
                Size(layers.Count + 1L, c.Limits.MaxEntryCount);
                layers.Add(row);
            }
            else if (IsInt(row["width"]) && IsInt(row["height"]))
            {
                root["width"] = row["width"]!.DeepClone();
                root["height"] = row["height"]!.DeepClone();
            }
        }
        return ValueTask.FromResult(Layers(name, root, c.Limits, false));
    }
}

public sealed class ArtemisExlistMetadataReader()
    : ClassicFormat("metadata.artemis.exlist", "Artemis sprite table (exlist)", "Artemis", ".tbl"), ISpriteMetadataReader
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name)) return false;
        string text = ReadText(s, limits.MaxProbeBytes, probe: true);
        return text.Contains("exfgtable", StringComparison.OrdinalIgnoreCase) &&
               text.Contains("fg", StringComparison.OrdinalIgnoreCase) &&
               (text.Contains("fuku", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("pose", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("face", StringComparison.OrdinalIgnoreCase));
    }

    public async ValueTask<Result<IReadOnlyList<SpriteCompositionDefinition>>> ReadAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid Artemis exlist table.");
            string text = LuaTableHelper.StripComments(ReadText(source, context.Limits.MaxMetadataBytes, probe: false));
            string? rootBody = LuaTableHelper.ExtractBlock(text, "exfgtable");
            Require(rootBody is not null, "Missing exfgtable block.");
            string? fgBody = LuaTableHelper.ExtractBlock(rootBody!, "fg");
            Require(fgBody is not null, "Missing exfgtable.fg block.");

            var sizes = new List<string>();
            if (LuaTableHelper.ExtractBlock(fgBody!, "size") is { } sizeBody)
            {
                foreach (string entry in LuaTableHelper.SplitTopLevelEntries(sizeBody))
                    if (LuaTableHelper.Unquote(entry) is { Length: > 0 } sz) sizes.Add(sz);
            }
            if (sizes.Count == 0) sizes.AddRange(["no", "z1", "z2"]);

            var definitions = new List<SpriteCompositionDefinition>();
            int charIndex = 0;
            foreach (string entry in LuaTableHelper.SplitTopLevelEntries(fgBody!))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!entry.StartsWith('{')) continue;
                string? chBody = LuaTableHelper.ExtractBalancedBraces(entry, 0, out _);
                if (chBody is null) continue;
                charIndex++;

                var charDef = await BuildCharacterAsync(virtualName, charIndex, chBody, sizes, context)
                    .ConfigureAwait(false);
                if (charDef is not null) definitions.Add(charDef);
            }

            Require(definitions.Count > 0, "exlist.tbl did not resolve any character sprites.");
            return Result<IReadOnlyList<SpriteCompositionDefinition>>.Ok(definitions);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return Failure<IReadOnlyList<SpriteCompositionDefinition>>(e, virtualName);
        }
    }

    private async ValueTask<SpriteCompositionDefinition?> BuildCharacterAsync(
        string sourceName, int index, string body, List<string> sizes, OperationContext ctx)
    {
        string? rawPath = ExtractStringField(body, "path");
        string? head = ExtractStringField(body, "head");
        if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(head)) return null;

        var fukus = new List<string>();
        if (LuaTableHelper.ExtractBlock(body, "fuku") is { } fukuBody)
        {
            foreach (string item in LuaTableHelper.SplitTopLevelEntries(fukuBody))
                if (LuaTableHelper.Unquote(item) is { Length: > 0 } fk) fukus.Add(fk);
        }

        var poses = new List<(string Pose, string Arms)>();
        if (LuaTableHelper.ExtractBlock(body, "pose") is { } poseBody)
        {
            foreach (string item in LuaTableHelper.SplitTopLevelEntries(poseBody))
            {
                if (!item.StartsWith('{')) continue;
                string? pInner = LuaTableHelper.ExtractBalancedBraces(item, 0, out _);
                if (pInner is null) continue;
                var parts = LuaTableHelper.SplitTopLevelEntries(pInner);
                if (parts.Count >= 2 &&
                    LuaTableHelper.Unquote(parts[0]) is { Length: > 0 } pose &&
                    LuaTableHelper.Unquote(parts[1]) is { Length: > 0 } arms)
                {
                    poses.Add((pose, arms));
                }
            }
        }

        var facesByPose = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (LuaTableHelper.ExtractBlock(body, "face") is { } faceBody)
        {
            foreach (string item in LuaTableHelper.SplitTopLevelEntries(faceBody))
            {
                int eq = item.IndexOf('=');
                int brace = item.IndexOf('{');
                if (eq <= 0 || brace <= eq) continue;
                string poseKey = item[..eq].Trim();
                string? listBody = LuaTableHelper.ExtractBalancedBraces(item, brace, out _);
                if (listBody is null) continue;
                var list = new List<string>();
                foreach (string fItem in LuaTableHelper.SplitTopLevelEntries(listBody))
                    if (LuaTableHelper.Unquote(fItem) is { Length: > 0 } fc) list.Add(fc);
                if (list.Count > 0) facesByPose[poseKey] = list;
            }
        }

        if (fukus.Count == 0 || poses.Count == 0 || facesByPose.Count == 0) return null;

        string charSlug = rawPath.Replace(":fg/", "", StringComparison.OrdinalIgnoreCase).Trim('/', '\\');
        string charName = head.TrimEnd('_', '-');
        if (string.IsNullOrWhiteSpace(charName)) charName = charSlug.Length > 0 ? charSlug : $"char_{index}";

        // Prefer highest resolution variant available (sizes are typically ordered ["no","z1","z2"]).
        var preferredSizes = sizes.AsEnumerable().Reverse().ToArray();
        string[] candidatePrefixes = [$"image/fg/{charSlug}", $"fg/{charSlug}", $"image/hd/fg/{charSlug}"];

        string? resolvedDir = null;
        string? resolvedSize = null;
        if (ctx.CompanionResolver is { } resolver)
        {
            foreach (string sz in preferredSizes)
            {
                foreach (string prefix in candidatePrefixes)
                {
                    string dir = $"{prefix}/{sz}/";
                    foreach (var (pose, arms) in poses)
                    {
                        foreach (string rawFuku in fukus)
                        {
                            if (rawFuku == "99") continue;
                            string fk = rawFuku.Split('|')[0];
                            string[] probeFiles =
                            [
                                $"{dir}{head}{sz}{pose}{fk}{arms}0.png",
                                $"{dir}{head}{sz}{pose}{fk}{arms}.png"
                            ];
                            foreach (string probeFile in probeFiles)
                            {
                                var attempt = await resolver.TryOpenCompanionAsync(probeFile, ctx).ConfigureAwait(false);
                                if (attempt.IsSuccess)
                                {
                                    await using var _ = attempt.Value;
                                    resolvedDir = dir;
                                    resolvedSize = sz;
                                    goto FoundDir;
                                }
                            }
                        }
                    }
                }
            }
        }
        FoundDir:
        if (resolvedDir is null || resolvedSize is null || ctx.CompanionResolver is null) return null;

        var rawItems = new List<(string Id, string Label, string Path, string Kind, string Pose, PngCoordinateInfo Info)>();
        var dressChoices = new List<SpriteVariantChoice>();
        var faceChoices = new List<SpriteVariantChoice>();
        var seenLayerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawFuku in fukus)
        {
            if (rawFuku == "99") continue;
            string fk = rawFuku.Split('|')[0];
            foreach (var (pose, arms) in poses)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                string[] bodyCandidates =
                [
                    $"{head}{resolvedSize}{pose}{fk}{arms}0.png",
                    $"{head}{resolvedSize}{pose}{fk}{arms}.png"
                ];
                foreach (string fileName in bodyCandidates)
                {
                    string fullRef = resolvedDir + fileName;
                    if (!seenLayerIds.Add(fullRef)) continue;
                    var opened = await ctx.CompanionResolver.TryOpenCompanionAsync(fullRef, ctx).ConfigureAwait(false);
                    if (!opened.IsSuccess) continue;
                    await using var src = opened.Value;
                    if (!PngCoordinateMetadata.TryRead(src, ctx.Limits, out var info)) continue;
                    string layerId = $"body_{rawItems.Count}";
                    string label = $"{pose}{fk}{arms}";
                    rawItems.Add((layerId, label, fullRef, "body", pose, info));
                    dressChoices.Add(new(label, [layerId]) { Outfit = pose });
                    break;
                }
            }
        }

        foreach (var (pose, faces) in facesByPose)
        {
            foreach (string fc in faces)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                string fullRef = $"{resolvedDir}{fc}.png";
                if (!seenLayerIds.Add(fullRef)) continue;
                var opened = await ctx.CompanionResolver.TryOpenCompanionAsync(fullRef, ctx).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                await using var src = opened.Value;
                if (!PngCoordinateMetadata.TryRead(src, ctx.Limits, out var info)) continue;
                string layerId = $"face_{rawItems.Count}";
                rawItems.Add((layerId, fc, fullRef, "face", pose, info));
                faceChoices.Add(new(fc, [layerId]) { Outfit = pose });
            }
        }

        var pairedPoses = dressChoices.Select(c => c.Outfit).Intersect(faceChoices.Select(c => c.Outfit)).ToHashSet();
        dressChoices = dressChoices.Where(c => pairedPoses.Contains(c.Outfit)).ToList();
        faceChoices = faceChoices.Where(c => pairedPoses.Contains(c.Outfit)).ToList();
        if (dressChoices.Count == 0 || faceChoices.Count == 0) return null;

        var usedIds = dressChoices.SelectMany(c => c.LayerIds).Concat(faceChoices.SelectMany(c => c.LayerIds)).ToHashSet();
        var activeItems = rawItems.Where(x => usedIds.Contains(x.Id)).ToArray();

        int minX = activeItems.Min(x => x.Info.OffsetX);
        int minY = activeItems.Min(x => x.Info.OffsetY);
        int maxR = activeItems.Max(x => checked(x.Info.OffsetX + (x.Info.FrameWidth ?? x.Info.Width)));
        int maxB = activeItems.Max(x => checked(x.Info.OffsetY + (x.Info.FrameHeight ?? x.Info.Height)));
        int canvasW = Math.Max(1, checked(maxR - minX));
        int canvasH = Math.Max(1, checked(maxB - minY));
        Pixels(canvasW, canvasH, ctx.Limits);

        string initialDressId = dressChoices[0].LayerIds[0];
        string initialFaceId = faceChoices.First(c => c.Outfit == dressChoices[0].Outfit).LayerIds[0];
        var layers = new List<SpriteLayerDefinition>(activeItems.Length);
        int z = 0;
        foreach (var item in activeItems.OrderBy(x => x.Kind == "body" ? 0 : 1))
        {
            var srcRect = item.Info.FrameCount > 1 && item.Info.FrameWidth is int fw && item.Info.FrameHeight is int fh
                ? new SpriteSourceRect(0, 0, fw, fh)
                : (SpriteSourceRect?)null;
            layers.Add(new(
                item.Id,
                item.Label,
                item.Path,
                item.Info.OffsetX - minX,
                item.Info.OffsetY - minY,
                z++,
                Visible: item.Id == initialDressId || item.Id == initialFaceId,
                SourceRect: srcRect,
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["width"] = (srcRect?.Width ?? item.Info.Width).ToString(CultureInfo.InvariantCulture),
                    ["height"] = (srcRect?.Height ?? item.Info.Height).ToString(CultureInfo.InvariantCulture)
                }));
        }

        return new SpriteCompositionDefinition(
            $"{sourceName}:{charName}",
            charName,
            canvasW,
            canvasH,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["artemis.size"] = resolvedSize,
                ["artemis.char"] = charName
            })
        {
            VariantAxes =
            [
                new("dress", "服装与姿势", dressChoices),
                new("face", "表情", faceChoices)
            ]
        };
    }

    private static string? ExtractStringField(string body, string field)
    {
        var match = Regex.Match(body, $@"\b{field}\s*=\s*(?:""(?<v>[^""]+)""|'(?<v>[^']+)')",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        return match.Success ? match.Groups["v"].Value : null;
    }

    private static string ReadText(IBinarySource s, long max, bool probe)
    {
        var bytes = Bytes(s, 0, probe ? Math.Min(s.Length, max) : s.Length, max);
        if (bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble)) return Wide.GetString(bytes, 2, bytes.Length - 2);
        try { return Utf8.GetString(bytes).TrimStart('\ufeff'); }
        catch (DecoderFallbackException) { return Sjis.GetString(bytes); }
    }
}

public sealed partial class ArtemisPosPngSpriteMetadataReader()
    : SpriteReader("metadata.artemis.pospng", "Artemis pos PNG sprite", "Artemis", ".png")
{
    private const int MaxSiblingsScanned = 1024;
    private const int MaxIncludedLayers = 512;

    [GeneratedRegex(@"^(?<prefix>[a-z0-9]+_(?:no|z\d+|xl|ll|l|m|s|xs|ss)?)(?<pose>[a-z])(?<variant>\d+[a-z0-9_]*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BodyStemRegex();

    [GeneratedRegex(@"^(?<pose>[a-z])(?:_(?<part>[a-z]+))?(?<num>\d{3,}[a-z0-9_]*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OverlayStemRegex();

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x474E5089], RequiresKnownExtension: true);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name)) return false;
        string normalized = name.Replace('\\', '/');
        if (normalized.Contains("/fa/", StringComparison.OrdinalIgnoreCase)) return false;
        if (!PngCoordinateMetadata.TryRead(s, limits, out var info) || !info.IsArtemisPos) return false;
        return IsBodyCandidate(Path.GetFileNameWithoutExtension(name), info);
    }

    private static bool IsBodyCandidate(string stem, PngCoordinateInfo info)
    {
        if (info.Width < 180 || info.Height < 400 || (long)info.Width * info.Height < 100_000)
            return false;
        return !OverlayStemRegex().IsMatch(stem);
    }

    protected override async ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        Require(c.CompanionResolver is not null, "Artemis pos PNG requires a companion resolver.");
        Require(PngCoordinateMetadata.TryRead(s, c.Limits, out var selfInfo) && selfInfo.IsArtemisPos,
            "Missing Artemis pos metadata.");

        string selfFile = Path.GetFileName(name.Replace('\\', '/'));
        string selfStem = Path.GetFileNameWithoutExtension(selfFile);
        var selfBodyMatch = BodyStemRegex().Match(selfStem);
        string? selfPrefix = selfBodyMatch.Success ? selfBodyMatch.Groups["prefix"].Value : null;
        string? selfPose = selfBodyMatch.Success ? selfBodyMatch.Groups["pose"].Value.ToLowerInvariant() : null;

        var siblings = await c.CompanionResolver!.ListSiblingsAsync(string.Empty, c.CancellationToken).ConfigureAwait(false);
        var candidates = siblings
            .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .Take(MaxSiblingsScanned)
            .ToList();
        if (!candidates.Contains(selfFile, StringComparer.OrdinalIgnoreCase))
            candidates.Insert(0, selfFile);

        var bodies = new List<(string File, string Stem, string? Prefix, string? Pose, PngCoordinateInfo Info)>();
        var overlays = new List<(string File, string Stem, string? Pose, string Part, PngCoordinateInfo Info)>();

        foreach (string sib in candidates)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (bodies.Count + overlays.Count >= MaxIncludedLayers) break;

            PngCoordinateInfo info;
            if (string.Equals(sib, selfFile, StringComparison.OrdinalIgnoreCase))
            {
                info = selfInfo;
            }
            else
            {
                var opened = await c.CompanionResolver.TryOpenCompanionAsync(sib, c).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                await using var sibSrc = opened.Value;
                if (!PngCoordinateMetadata.TryRead(sibSrc, c.Limits, out info) || !info.IsArtemisPos) continue;
            }

            string stem = Path.GetFileNameWithoutExtension(sib);
            if (IsBodyCandidate(stem, info))
            {
                var bm = BodyStemRegex().Match(stem);
                string? prefix = bm.Success ? bm.Groups["prefix"].Value : null;
                string? pose = bm.Success ? bm.Groups["pose"].Value.ToLowerInvariant() : null;
                if (selfPrefix is null || string.Equals(prefix, selfPrefix, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(sib, selfFile, StringComparison.OrdinalIgnoreCase))
                {
                    bodies.Add((sib, stem, prefix, pose, info));
                }
            }
            else
            {
                var om = OverlayStemRegex().Match(stem);
                string? pose = om.Success ? om.Groups["pose"].Value.ToLowerInvariant() : null;
                string part = ClassifyPart(om.Success ? om.Groups["part"].Value : string.Empty);
                overlays.Add((sib, stem, pose, part, info));
            }
        }

        if (bodies.Count == 0)
            bodies.Add((selfFile, selfStem, selfPrefix, selfPose, selfInfo));

        long maxBodyArea = bodies.Max(b => (long)(b.Info.FrameWidth ?? b.Info.Width) * (b.Info.FrameHeight ?? b.Info.Height));
        var matchedOverlays = overlays
            .Where(o =>
            {
                int ow = o.Info.FrameWidth ?? o.Info.Width;
                int oh = o.Info.FrameHeight ?? o.Info.Height;
                long area = (long)ow * oh;
                if (area <= 0 || area > maxBodyArea * 55 / 100) return false;
                return bodies.Any(b => (o.Pose is null || b.Pose is null || string.Equals(o.Pose, b.Pose, StringComparison.OrdinalIgnoreCase)) &&
                                       OverlapsEnough(b.Info, o.Info));
            })
            .ToList();

        Require(matchedOverlays.Count > 0, "No sibling face overlays matched this Artemis pos PNG.");

        // Pair only bodies that have at least one overlay (if pose tokens are present).
        var validPoses = matchedOverlays.Where(o => o.Pose is not null).Select(o => o.Pose!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool usePoseScoping = validPoses.Count > 0 && bodies.Any(b => b.Pose is not null);
        if (usePoseScoping)
            bodies = bodies.Where(b => b.Pose is null || validPoses.Contains(b.Pose)).ToList();
        Require(bodies.Count > 0, "No bodies matched sibling Artemis overlays.");

        var allRects = bodies.Select(b => b.Info).Concat(matchedOverlays.Select(o => o.Info)).ToArray();
        int minX = allRects.Min(r => r.OffsetX);
        int minY = allRects.Min(r => r.OffsetY);
        int maxR = allRects.Max(r => checked(r.OffsetX + (r.FrameWidth ?? r.Width)));
        int maxB = allRects.Max(r => checked(r.OffsetY + (r.FrameHeight ?? r.Height)));
        int canvasW = Math.Max(1, checked(maxR - minX));
        int canvasH = Math.Max(1, checked(maxB - minY));
        Pixels(canvasW, canvasH, c.Limits);

        bool multiPose = usePoseScoping && bodies.Select(b => b.Pose).Where(p => p is not null).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        var layers = new List<SpriteLayerDefinition>(bodies.Count + matchedOverlays.Count);
        var dressChoices = new List<SpriteVariantChoice>(bodies.Count);
        var faceChoices = new List<SpriteVariantChoice>();
        var partChoices = new Dictionary<string, List<SpriteVariantChoice>>(StringComparer.OrdinalIgnoreCase);

        string preferredBodyFile = bodies.Any(b => string.Equals(b.File, selfFile, StringComparison.OrdinalIgnoreCase))
            ? selfFile
            : bodies[0].File;
        string? preferredBodyPose = bodies.First(b => string.Equals(b.File, preferredBodyFile, StringComparison.OrdinalIgnoreCase)).Pose;
        var initialVisibleIds = new HashSet<string>(StringComparer.Ordinal);

        int z = 0;
        foreach (var b in bodies)
        {
            string id = $"body_{layers.Count}";
            var srcRect = b.Info.FrameCount > 1 && b.Info.FrameWidth is int fw && b.Info.FrameHeight is int fh
                ? new SpriteSourceRect(0, 0, fw, fh)
                : (SpriteSourceRect?)null;
            bool vis = string.Equals(b.File, preferredBodyFile, StringComparison.OrdinalIgnoreCase);
            if (vis) initialVisibleIds.Add(id);
            layers.Add(new(id, b.Stem, b.File, b.Info.OffsetX - minX, b.Info.OffsetY - minY, z++, vis, SourceRect: srcRect,
                Metadata: SizeMeta(srcRect?.Width ?? b.Info.Width, srcRect?.Height ?? b.Info.Height)));
            dressChoices.Add(new(b.Stem, [id]) { Outfit = multiPose ? b.Pose : null });
        }

        int PartOrder(string part) => part switch
        {
            "face" => 0, "brow" => 1, "eye" => 2, "mouth" => 3, "blush" => 4, _ => 5
        };

        foreach (var o in matchedOverlays.OrderBy(x => PartOrder(x.Part)).ThenBy(x => x.Stem, StringComparer.OrdinalIgnoreCase))
        {
            string id = $"ov_{layers.Count}";
            var srcRect = o.Info.FrameCount > 1 && o.Info.FrameWidth is int fw && o.Info.FrameHeight is int fh
                ? new SpriteSourceRect(0, 0, fw, fh)
                : (SpriteSourceRect?)null;
            layers.Add(new(id, o.Stem, o.File, o.Info.OffsetX - minX, o.Info.OffsetY - minY, z++, false, SourceRect: srcRect,
                Metadata: SizeMeta(srcRect?.Width ?? o.Info.Width, srcRect?.Height ?? o.Info.Height)));

            var choice = new SpriteVariantChoice(o.Stem, [id]) { Outfit = multiPose ? o.Pose : null };
            if (o.Part == "face")
            {
                faceChoices.Add(choice);
            }
            else
            {
                if (!partChoices.TryGetValue(o.Part, out var list))
                    partChoices[o.Part] = list = [];
                list.Add(choice);
            }
        }

        var axes = new List<SpriteVariantAxis> { new("dress", "服装与姿势", dressChoices) };
        if (faceChoices.Count > 0)
        {
            axes.Add(new("face", "表情", faceChoices));
            var initFace = faceChoices.FirstOrDefault(fc => !multiPose || string.Equals(fc.Outfit, preferredBodyPose, StringComparison.OrdinalIgnoreCase))
                           ?? faceChoices[0];
            foreach (var id in initFace.LayerIds) initialVisibleIds.Add(id);
        }
        foreach (var (part, list) in partChoices.OrderBy(kv => PartOrder(kv.Key)))
        {
            if (list.Count == 0) continue;
            string label = part switch
            {
                "brow" => "眉毛",
                "eye" => "眼睛",
                "mouth" => "嘴型",
                "blush" => "脸红",
                _ => part
            };
            axes.Add(new(part, label, list));
            var initPart = list.FirstOrDefault(pc => !multiPose || string.Equals(pc.Outfit, preferredBodyPose, StringComparison.OrdinalIgnoreCase))
                           ?? list[0];
            foreach (var id in initPart.LayerIds) initialVisibleIds.Add(id);
        }

        for (int i = 0; i < layers.Count; i++)
            layers[i] = layers[i] with { Visible = initialVisibleIds.Contains(layers[i].LayerId) };

        string displayName = selfPrefix is not null ? selfPrefix.TrimEnd('_') : selfStem;
        string dedupKey = $"artemis.pospng:{(selfPrefix ?? selfStem).ToLowerInvariant()}:{(multiPose ? "all" : selfPose ?? "any")}";
        return new SpriteCompositionDefinition(
            name,
            displayName,
            canvasW,
            canvasH,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["batch_dedup_key"] = dedupKey
            })
        {
            VariantAxes = axes
        };
    }

    private static bool OverlapsEnough(PngCoordinateInfo body, PngCoordinateInfo overlay)
    {
        int bw = body.FrameWidth ?? body.Width, bh = body.FrameHeight ?? body.Height;
        int ow = overlay.FrameWidth ?? overlay.Width, oh = overlay.FrameHeight ?? overlay.Height;
        long left = Math.Max(body.OffsetX, overlay.OffsetX);
        long top = Math.Max(body.OffsetY, overlay.OffsetY);
        long right = Math.Min((long)body.OffsetX + bw, (long)overlay.OffsetX + ow);
        long bottom = Math.Min((long)body.OffsetY + bh, (long)overlay.OffsetY + oh);
        if (right <= left || bottom <= top) return false;
        long overlap = (right - left) * (bottom - top);
        long overlayArea = (long)ow * oh;
        return overlayArea > 0 && overlap * 10 >= overlayArea * 7;
    }

    private static string ClassifyPart(string partToken) => partToken.ToLowerInvariant() switch
    {
        "brow" or "brows" or "eyebrow" or "eyebrows" or "mayu" => "brow",
        "eye" or "eyes" or "me" => "eye",
        "mouth" or "lip" or "lips" or "kuchi" => "mouth",
        "cheek" or "cheeks" or "blush" or "tere" or "hoho" => "blush",
        _ => "face"
    };

    private static Dictionary<string, string> SizeMeta(int w, int h) => new(StringComparer.Ordinal)
    {
        ["width"] = w.ToString(CultureInfo.InvariantCulture),
        ["height"] = h.ToString(CultureInfo.InvariantCulture)
    };
}
