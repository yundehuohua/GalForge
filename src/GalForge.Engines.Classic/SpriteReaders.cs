using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

public abstract class SpriteReader(string id, string display, string family, params string[] extensions)
    : ClassicFormat(id, display, family, extensions), ISpriteMetadataReader
{
    protected abstract ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c);

    public async ValueTask<Result<IReadOnlyList<SpriteCompositionDefinition>>> ReadAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid sprite metadata.");
            var sprite = await Parse(virtualName, source, context).ConfigureAwait(false);
            Pixels(sprite.CanvasWidth, sprite.CanvasHeight, context.Limits);
            Require(sprite.Layers.Count > 0);
            return Result<IReadOnlyList<SpriteCompositionDefinition>>.Ok([sprite]);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException or RegexMatchTimeoutException)
        { return Failure<IReadOnlyList<SpriteCompositionDefinition>>(e, virtualName); }
    }

    protected SpriteCompositionDefinition Definition(string name, int w, int h,
        IReadOnlyList<SpriteLayerDefinition> layers, IReadOnlyList<SpriteGroupDefinition>? groups = null) =>
        new(name, Path.GetFileNameWithoutExtension(name), w, h, groups ?? [], layers, SourceFormatId: FormatId);

    protected SpriteCompositionDefinition Layers(
        string name,
        JsonNode? tree,
        ResourceLimits limits,
        bool pimg,
        bool reverseZOrder = false,
        bool opacityByteScale = false)
    {
        var root = tree as JsonObject;
        var list = tree as JsonArray ?? root?["layers"] as JsonArray ?? root?["layer"] as JsonArray;
        if (list == null) throw new InvalidDataException("Missing layer array.");
        string stem = Path.GetFileNameWithoutExtension(name);
        var layers = new List<SpriteLayerDefinition>();
        var groups = new Dictionary<string, SpriteGroupDefinition>();
        var groupEffects = new Dictionary<string, (bool Visible, int Opacity)>();
        int w = Int(root, "width", 0), h = Int(root, "height", 0), right = 1, bottom = 1, count = 0;
        bool hasExplicitZ = false;
        void Visit(JsonArray array, string? parent)
        {
            foreach (var node in array)
            {
                Size(++count, limits.MaxEntryCount);
                if (node is not JsonObject row) throw new InvalidDataException("Invalid layer.");
                if (parent is null &&
                    NonEmptyField(row, "layer_id") is null &&
                    NonEmptyField(row, "id") is null &&
                    NonEmptyField(row, "name") is null &&
                    NonEmptyField(row, "layerFilename") is null &&
                    NonEmptyField(row, "layer_filename") is null &&
                    NonEmptyField(row, "source") is null &&
                    NonEmptyField(row, "file") is null &&
                    NonEmptyField(row, "filename") is null &&
                    NonEmptyField(row, "storage") is null &&
                    row["layers"] is null &&
                    (row["width"] is not null || row["height"] is not null))
                {
                    if (w == 0 && row["width"] is not null) w = Int(row, "width", 0);
                    if (h == 0 && row["height"] is not null) h = Int(row, "height", 0);
                    continue;
                }
                string id = Field(row, "layer_id") ?? Field(row, "id") ?? count.ToString();
                string title = NonEmptyField(row, "name") ?? id;
                string? group = NonEmptyField(row, "group_layer_id") ?? NonEmptyField(row, "group") ?? parent;
                if (group == "-1") group = null;
                int type = Int(row, "layer_type", 0);
                if (row["layers"] is JsonArray || type == 2)
                {
                    bool exclusive = (Field(row, "mutuallyExclusive") ?? Field(row, "mutually_exclusive")) is "1" or "true";
                    groups[id] = new(id, title, exclusive, Field(row, "required") is "1" or "true",
                        ParentGroupId: group);
                    if (pimg)
                        groupEffects[id] = (Field(row, "visible") is not ("false" or "0"),
                            Math.Clamp(Int(row, "opacity", 255), 0, 255));
                    if (row["layers"] is JsonArray children) Visit(children, id);
                    continue;
                }
                if (type >= 3) continue;
                if (group != null) groups.TryAdd(group, new(group, group));
                int x = Int(row, "left", Int(row, "x", 0)), y = Int(row, "top", Int(row, "y", 0));
                int width = Int(row, "width", 1), height = Int(row, "height", 1);
                Require(width >= 0 && height >= 0);
                if (width == 0 || height == 0) continue;
                Pixels(width, height, limits);
                right = Math.Max(right, checked(x + width));
                bottom = Math.Max(bottom, checked(y + height));
                string? source = NonEmptyField(row, "source") ?? NonEmptyField(row, "file") ??
                                 NonEmptyField(row, "filename") ?? NonEmptyField(row, "storage") ??
                                 NonEmptyField(row, "layerFilename") ?? NonEmptyField(row, "layer_filename");
                source ??= pimg || row["layer_id"] != null ? $"{stem}_{id}.png" : title;
                if (title == id && NonEmptyField(row, "name") is null)
                    title = Path.GetFileNameWithoutExtension(source);
                string visible = Field(row, "visible") ?? "1";
                float opacity = float.Parse(Field(row, "opacity") ?? "255", CultureInfo.InvariantCulture);
                Require(opacity is >= 0 and <= 255 && visible is "0" or "1" or "true" or "false");
                float normalizedOpacity = pimg || opacityByteScale || opacity > 1 ? opacity / 255f : opacity;
                if (row["z"] is not null) hasExplicitZ = true;
                var metadata = new Dictionary<string, string>
                {
                    ["width"] = width.ToString(), ["height"] = height.ToString(), ["layer_type"] = type.ToString()
                };
                if (NonEmptyField(row, "diff_id") is { } diffId && diffId != "-1") metadata["diff_id"] = diffId;
                layers.Add(new(id, title, source, x, y, Int(row, "z", layers.Count), visible is "1" or "true",
                    normalizedOpacity, GroupId: group, Metadata: metadata));
            }
        }
        Visit(list, null);
        if (groupEffects.Count > 0)
        {
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                string? parent = layer.GroupId;
                int opacity = (int)Math.Round(layer.Opacity * 255);
                bool visible = layer.Visible;
                for (int depth = 0; depth < 64 && parent is not null &&
                     groupEffects.TryGetValue(parent, out var effect); depth++)
                {
                    visible &= effect.Visible;
                    opacity = (opacity * effect.Opacity + 127) / 255;
                    parent = groups[parent].ParentGroupId;
                }
                layers[i] = layer with { Visible = visible, Opacity = opacity / 255f };
            }
        }
        // Some tables include a placeholder z column with the same value on every row.
        hasExplicitZ = hasExplicitZ && layers.Any(l => l.ZIndex != layers[0].ZIndex);
        if (reverseZOrder && !hasExplicitZ && layers.Count > 1)
        {
            for (int i = 0; i < layers.Count; i++)
                layers[i] = layers[i] with { ZIndex = layers.Count - 1 - i };
        }
        var definition = Definition(name, w == 0 ? right : w, h == 0 ? bottom : h, layers, groups.Values.ToList());
        return hasExplicitZ
            ? definition with { Metadata = new Dictionary<string, string> { ["explicit_z"] = "1" } }
            : definition;
    }

    private static int Int(JsonObject? row, string key, int fallback)
    {
        if (row?[key] is not JsonValue value) return fallback;
        if (value.TryGetValue<int>(out int intValue)) return intValue;
        if (value.TryGetValue<long>(out long longValue)) return checked((int)longValue);
        if (value.TryGetValue<double>(out double doubleValue))
        {
            Require(double.IsFinite(doubleValue) && Math.Truncate(doubleValue) == doubleValue &&
                    doubleValue >= int.MinValue && doubleValue <= int.MaxValue, "Invalid integer field.");
            return (int)doubleValue;
        }
        return int.Parse(value.ToString(), CultureInfo.InvariantCulture);
    }

    private static string? NonEmptyField(JsonObject? row, string key) =>
        Field(row, key) is { Length: > 0 } value ? value : null;

    private static string? Field(JsonObject? row, string key)
    {
        if (row?[key] is not JsonValue value) return null;
        if (value.TryGetValue<bool>(out bool b)) return b ? "true" : "false";
        return value.ToString();
    }

    protected static string Text(IBinarySource s, long max, bool probe = false)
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

public sealed class PimgSpriteMetadataReader() : SpriteReader("metadata.psb.pimg", "PSB layers", "M2 PSB / E-mote", ".pimg", ".psb", ".mdf"),
    IEmbeddedSpriteLayerReader
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("PSB\0"u8, 0), U32("mdf\0"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 8 && (Magic(s, "PSB\0"u8) || Magic(s, "mdf\0"u8));

    protected override bool HasProtection(string name, IBinarySource source) =>
        Magic(source, "PSB\0"u8) && source.ReadUInt16LE(6) != 0;

    protected override ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        var definition = Layers(name, PsbBinaryReader.Read(s, c.Limits), c.Limits, true, reverseZOrder: true);
        // PIMG diffs reference a base by ID, regardless of their position in the source table.
        var layers = definition.Layers.Select(l => l.Metadata!.ContainsKey("diff_id")
            ? l with { ZIndex = definition.Layers.Count } : l).ToArray();
        return ValueTask.FromResult(definition with { Layers = layers });
    }

    public IEnumerable<(string LayerId, DecodedImage Image)> ReadEmbeddedLayers(
        IBinarySource source, SpriteCompositionDefinition definition, OperationContext context) =>
        PimgImageDecoder.ReadEmbeddedLayers(source, definition, context);
}

public abstract class FrameReader(string id, ClassicImage decoder)
    : SpriteReader(id, decoder.DisplayName + " layers", decoder.EngineFamily, decoder.KnownExtensions.ToArray())
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        decoder.Probe(name, s, limits).IsMatch && (decoder is not G00ImageDecoder || s.ReadUInt8(0) == 2);

    protected override async ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        var result = await decoder.DecodeAsync(name, s, c).ConfigureAwait(false);
        if (!result.IsSuccess) throw new FormatFailure(result.Error!.Code, result.Error.Message);
        using var set = result.Value;
        var ordered = set.Images
            .Select((img, idx) => (Image: img, Index: idx,
                Priority: img.Metadata.TryGetValue("atx.priority", out var ps) && double.TryParse(ps, NumberStyles.Float, CultureInfo.InvariantCulture, out var pv) ? pv : idx))
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.Index)
            .ToArray();

        int canvasW = set.CanvasWidth ?? Math.Max(1, ordered.Max(x => Math.Max(x.Image.Width, x.Image.OffsetX + x.Image.Width)));
        int canvasH = set.CanvasHeight ?? Math.Max(1, ordered.Max(x => Math.Max(x.Image.Height, x.Image.OffsetY + x.Image.Height)));
        bool hasExplicitOrder = set.Images.Any(img => img.Metadata.ContainsKey("atx.priority"));

        var layers = ordered.Select((entry, z) =>
        {
            var img = entry.Image;
            SpriteBlendMode blend = img.Metadata.TryGetValue("atx.blend", out var b)
                ? b.ToLowerInvariant() switch
                {
                    "multiply" => SpriteBlendMode.Multiply,
                    "screen" => SpriteBlendMode.Screen,
                    "add" or "linear_dodge" => SpriteBlendMode.Add,
                    "overlay" => SpriteBlendMode.Overlay,
                    "darken" => SpriteBlendMode.Darken,
                    "lighten" => SpriteBlendMode.Lighten,
                    _ => SpriteBlendMode.Normal
                }
                : SpriteBlendMode.Normal;
            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["width"] = img.Width.ToString(CultureInfo.InvariantCulture),
                ["height"] = img.Height.ToString(CultureInfo.InvariantCulture)
            };
            return new SpriteLayerDefinition(entry.Index.ToString(CultureInfo.InvariantCulture), img.Name ?? entry.Index.ToString(CultureInfo.InvariantCulture),
                name, img.OffsetX, img.OffsetY, z, BlendMode: blend, SubImageIndex: entry.Index, Metadata: meta);
        }).ToArray();

        var def = Definition(name, canvasW, canvasH, layers);
        return hasExplicitOrder
            ? def with { Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" } }
            : def;
    }
}

public sealed class G00SpriteMetadataReader() : FrameReader("metadata.g00", new G00ImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;
}

public sealed class Hg3SpriteMetadataReader() : FrameReader("metadata.catsystem2.hg3", new Hg3ImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("HG-3"u8);
}

public sealed class PnaSpriteMetadataReader() : FrameReader("metadata.advhd.pna", new PnaImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PNAP"u8);
}

public sealed class CatSystemAtxSpriteMetadataReader() : FrameReader("metadata.catsystem.atx", new CatSystemAtxImageDecoder())
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x04034B50], RequiresKnownExtension: true);
}

public sealed class ShiinaRioS25SpriteMetadataReader() : FrameReader("metadata.shiinario.s25", new ShiinaRioS25ImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("S25\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!base.Matches(name, s, limits)) return false;
        uint count = s.ReadUInt32LE(4);
        int nonZero = 0;
        for (uint i = 0; i < count && 8L + i * 4L + 4L <= s.Length; i++)
        {
            if (s.ReadUInt32LE(8 + i * 4L) != 0 && ++nonZero >= 2)
                return true;
        }
        return false;
    }
}

public sealed class AdvHdWipSpriteMetadataReader() : FrameReader("metadata.advhd.wip", new WipImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("WIPF"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        !name.EndsWith(".msk", StringComparison.OrdinalIgnoreCase) &&
        base.Matches(name, s, limits) &&
        s.Length >= 8 &&
        s.ReadUInt16LE(4) >= 2;
}

public sealed class KaguyaAnmSpriteMetadataReader() : FrameReader("metadata.kaguya.anm", new KaguyaAnmImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("AN"u8);
}

public sealed class MngSpriteMetadataReader() : FrameReader("metadata.mng", new MngImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic([0x8A, 0x4D, 0x4E, 0x47]);
}

public sealed class MalieDziSpriteMetadataReader() : FrameReader("metadata.malie.dzi", new MalieDziImageDecoder())
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("DZI\r"u8, 0), U32("DZI\n"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!base.Matches(name, s, limits)) return false;
        int take = (int)Math.Min(s.Length, Math.Min(limits.MaxProbeBytes, 256));
        byte[] head = new byte[take];
        s.ReadExactlyAt(0, head);
        string[] lines = Encoding.ASCII.GetString(head).Replace("\r\n", "\n").Split('\n');
        return lines.Length >= 3 && int.TryParse(lines[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int groups) && groups >= 2;
    }
}

public sealed partial class KrkrFgimageMetadataReader() : SpriteReader("metadata.krkr.fgimage", "fgimage", "Kirikiri", ".txt", ".sinfo", ".json", ".pbd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.None;

    private static bool IsBinaryPbd(IBinarySource s) =>
        Magic(s, "TJS/ns0\0"u8) || Magic(s, "TJS/4s0\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (Magic(s, "KBAD100\0"u8) || IsBinaryPbd(s)) return true;
        if (!Extension(name)) return false;
        string text = Text(s, limits.MaxProbeBytes, true).TrimStart();
        if (text.StartsWith('{') || text.StartsWith('['))
            return text.Contains("\"layers\"") || text.Contains("\"layer_id\"") || text.Contains("\"source\"");
        if (Path.GetExtension(name).Equals(".sinfo", StringComparison.OrdinalIgnoreCase) && HasVariantDirectives(text))
            return true;
        return text.Contains('\t') && (text.Contains("layer_id") || text.Split('\n').Take(32).Any(line =>
        {
            var fields = line.Split('\t');
            return fields.Length >= 3 && fields[0].Length > 0 && int.TryParse(fields[1], out _) && int.TryParse(fields[2], out _);
        }));
    }

    protected override async ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        var limits = c.Limits;
        if (Magic(s, "KBAD100\0"u8))
            return await ReadVariantTableAsync(Layers(name, Pbd.Read(s, limits), limits, false), c, sinfo: true).ConfigureAwait(false);
        if (IsBinaryPbd(s))
        {
            byte[] raw = Bytes(s, 0, s.Length, limits.MaxMetadataBytes);
            Require(PbdDecoder.TryDecode(raw, out byte[] plain), "Invalid Kirikiri PBD stream.");
            int nodeLimit = (int)Math.Min(1_000_000L, Math.Max(4096L, (long)limits.MaxEntryCount * 32));
            Require(PbdDecoder.TryReadJson(plain, nodeLimit, out JsonNode? tree) && tree is not null,
                "Invalid Kirikiri PBD value tree.");
            var pbd = Layers(name, tree, limits, pimg: false, reverseZOrder: true, opacityByteScale: true);
            return await ReadVariantTableAsync(pbd, c, sinfo: true).ConfigureAwait(false);
        }
        string text = Text(s, limits.MaxMetadataBytes).TrimStart(' ', '\r', '\n');
        if (text.StartsWith('{') || text.StartsWith('['))
            return Layers(name, JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false }), limits, false);

        if (Path.GetExtension(name).Equals(".sinfo", StringComparison.OrdinalIgnoreCase) && HasVariantDirectives(text))
        {
            var merged = await LoadCompanionCoordTableForSinfoAsync(name, text, c).ConfigureAwait(false);
            Require(merged is not null, "Variant .sinfo file has no matching coordinate table (.pbd/.txt).");
            return merged!;
        }

        var sprite = ParseTsvSprite(name, text, limits);
        return await ReadVariantTableAsync(sprite, c, sinfo: Path.GetExtension(name).Equals(".sinfo", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
    }

    private SpriteCompositionDefinition ParseTsvSprite(string name, string text, ResourceLimits limits)
    {
        var rows = new JsonArray();
        var root = new JsonObject { ["layers"] = rows };
        string[]? columns = null;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith('#'))
            {
                if (!line.Contains("layer_id")) continue;
                line = line.TrimStart('#', ' ');
            }
            if (line.Count(ch => ch == '\t') > 128) throw new InvalidDataException("Too many stand table columns.");
            string[] fields = line.Split('\t');
            if (fields.Contains("layer_id") || fields.Contains("left") || fields.Contains("x"))
            { columns = fields; continue; }
            Size(rows.Count + 1, limits.MaxEntryCount);
            Require(fields.Length >= 3);
            var row = new JsonObject();
            columns ??= ["source", "x", "y", "width", "height", "z"];
            for (int i = 0; i < Math.Min(fields.Length, columns.Length); i++)
                if (fields[i].Length != 0 && columns[i].Length != 0) row[columns[i]] = fields[i];
            if (row["layer_id"] == null && row["source"] == null && row["name"] == null && row["file"] == null && row["storage"] == null)
            {
                root["width"] = row["width"]?.DeepClone();
                root["height"] = row["height"]?.DeepClone();
            }
            else rows.Add(row);
        }
        return Layers(name, root, limits, false);
    }
}
