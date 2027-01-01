using System.Globalization;
using System.Text.Json.Nodes;

namespace GalForge.Engines.Classic;

/// <summary>
/// Decodes M2 / E-mote PIMG (PSB layered image) documents by rendering embedded TLG layers.
/// Base layers become complete preview images; layers with diff_id are composited on their base.
/// </summary>
public sealed class PimgImageDecoder()
    : ClassicImage("image.psb.pimg", "PIMG (PSB layers)", "M2 PSB / E-mote", ".pimg")
{
    private const int MaxImages = 8;
    private const int MaxGroupDepth = 64;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name) || s.Length < 8) return false;
        if (Magic(s, "mdf\0"u8)) return true;
        if (!Magic(s, "PSB\0"u8)) return false;
        int version = s.ReadUInt16LE(4);
        return version is >= 2 and <= 4;
    }

    protected override bool HasProtection(string name, IBinarySource source)
    {
        if (!Magic(source, "PSB\0"u8) || source.Length < 40 || source.ReadUInt16LE(6) == 0) return false;
        try
        {
            uint root = source.ReadUInt32LE(36);
            if (root >= 40 && root + 1 <= source.Length && source.ReadUInt8(root) == 0x21) return false;
        }
        catch
        {
        }
        return true;
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        using var document = PsbBinaryReader.Open(s, c.Limits);
        if (document.Root is not JsonObject root) throw new InvalidDataException("PIMG root must be an object.");
        int canvasWidth = Int(root["width"], 0), canvasHeight = Int(root["height"], 0);
        Require(canvasWidth > 0 && canvasHeight > 0, "PIMG is missing canvas dimensions.");
        int canvasBytes = Pixels(canvasWidth, canvasHeight, c.Limits);
        if (root["layers"] is not JsonArray layerNodes) throw new InvalidDataException("PIMG is missing layer array.");

        var resources = Resources(root);
        var layers = new List<Layer>();
        var groups = new Dictionary<int, Layer>();
        int count = 0;
        foreach (var node in layerNodes)
        {
            Size(++count, c.Limits.MaxEntryCount);
            if (node is not JsonObject row) throw new InvalidDataException("Invalid PIMG layer.");
            int id = Int(row["layer_id"], -1);
            int layerType = Int(row["layer_type"], 0);
            var layer = new Layer(
                id,
                Text(row["name"]) ?? id.ToString(CultureInfo.InvariantCulture),
                Int(row["left"], 0), Int(row["top"], 0),
                Math.Max(0, Int(row["width"], 0)), Math.Max(0, Int(row["height"], 0)),
                Math.Clamp(Int(row["opacity"], 255), 0, 255),
                Bool(row["visible"], true),
                layerType != 0,
                Int(row["diff_id"], -1),
                Int(row["group_layer_id"], -1));
            if (layer.IsGroup)
            {
                if (id >= 0) groups[id] = layer;
                continue;
            }
            layers.Add(layer);
        }

        var images = new List<DecodedImage>();
        long used = 0;
        bool hasDiff = layers.Any(l => l.DiffId >= 0);
        if (!hasDiff)
        {
            byte[] pixels = new byte[canvasBytes];
            int drawn = 0;
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                var layer = layers[i];
                var (visible, opacity) = Effective(layer, groups);
                if (!visible || opacity == 0) continue;
                using var image = await DecodeLayerAsync(layer, document, resources, c).ConfigureAwait(false);
                if (image is null) continue;
                Draw(pixels, canvasWidth, canvasHeight, image, layer.Left, layer.Top, opacity);
                drawn++;
            }
            if (drawn == 0)
                throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "PIMG contains no decodable embedded TLG layers.");
            images.Add(new DecodedImage(canvasWidth, canvasHeight, pixels)
            {
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight,
                Name = Path.GetFileNameWithoutExtension(name),
                Metadata = Meta(layers.Count, null)
            });
            used += canvasBytes;
            return new DecodedImageSet(images) { CanvasWidth = canvasWidth, CanvasHeight = canvasHeight };
        }

        var baseCanvases = new Dictionary<int, byte[]>();
        foreach (var baseLayer in layers.Where(l => l.DiffId < 0))
        {
            if (images.Count >= MaxImages || used + canvasBytes > c.Limits.MaxDecodedImageBytes) break;
            var (visible, opacity) = Effective(baseLayer, groups);
            if (opacity == 0) continue;
            using var image = await DecodeLayerAsync(baseLayer, document, resources, c).ConfigureAwait(false);
            if (image is null) continue;
            byte[] pixels = new byte[canvasBytes];
            Draw(pixels, canvasWidth, canvasHeight, image, baseLayer.Left, baseLayer.Top, opacity);
            baseCanvases[baseLayer.Id] = pixels;
            // A hidden base still supplies pixels for its visible diff layers.
            if (!visible) continue;
            images.Add(new DecodedImage(canvasWidth, canvasHeight, pixels)
            {
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight,
                Name = baseLayer.Name,
                Metadata = Meta(layers.Count, baseLayer.Id)
            });
            used += canvasBytes;
        }

        foreach (var diffLayer in layers.Where(l => l.DiffId >= 0))
        {
            if (images.Count >= MaxImages || used + canvasBytes > c.Limits.MaxDecodedImageBytes) break;
            var (visible, opacity) = Effective(diffLayer, groups);
            if (!visible || opacity == 0) continue;
            if (!baseCanvases.TryGetValue(diffLayer.DiffId, out var basePixels)) continue;
            using var image = await DecodeLayerAsync(diffLayer, document, resources, c).ConfigureAwait(false);
            if (image is null) continue;
            byte[] pixels = (byte[])basePixels.Clone();
            Draw(pixels, canvasWidth, canvasHeight, image, diffLayer.Left, diffLayer.Top, opacity);
            images.Add(new DecodedImage(canvasWidth, canvasHeight, pixels)
            {
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight,
                Name = diffLayer.Name,
                Metadata = Meta(layers.Count, diffLayer.DiffId)
            });
            used += canvasBytes;
        }

        if (images.Count == 0)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "PIMG contains no decodable embedded TLG layers.");
        return new DecodedImageSet(images) { CanvasWidth = canvasWidth, CanvasHeight = canvasHeight };
    }

    private sealed record Layer(
        int Id, string Name, int Left, int Top, int Width, int Height,
        int Opacity, bool Visible, bool IsGroup, int DiffId, int GroupId);

    private readonly record struct ResourceRef(string Key, PsbBinaryReader.Resource Resource);

    private static Dictionary<int, ResourceRef> Resources(JsonObject root)
    {
        var result = new Dictionary<int, ResourceRef>();
        foreach (var pair in root)
        {
            if (pair.Value is not JsonValue value || !value.TryGetValue<PsbBinaryReader.Resource>(out var resource))
                continue;
            int dot = pair.Key.IndexOf('.');
            if (dot <= 0 || !int.TryParse(pair.Key.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out int layerId))
                continue;
            if (!result.TryGetValue(layerId, out var existing) || Priority(pair.Key) < Priority(existing.Key))
                result[layerId] = new ResourceRef(pair.Key, resource);
        }
        return result;
    }

    private static int Priority(string key) =>
        string.Equals(Path.GetExtension(key), ".tlg", StringComparison.OrdinalIgnoreCase) ? 0 : 1;

    private static (bool Visible, int Opacity) Effective(Layer layer, IReadOnlyDictionary<int, Layer> groups)
    {
        bool visible = layer.Visible;
        int opacity = layer.Opacity;
        int groupId = layer.GroupId;
        for (int depth = 0; groupId >= 0 && depth < MaxGroupDepth; depth++)
        {
            if (!groups.TryGetValue(groupId, out var group)) break;
            visible &= group.Visible;
            opacity = (opacity * group.Opacity + 127) / 255;
            groupId = group.GroupId;
        }
        return (visible, opacity);
    }

    private static ValueTask<DecodedImage?> DecodeLayerAsync(
        Layer layer, PsbDocument document, IReadOnlyDictionary<int, ResourceRef> resources, OperationContext c)
    {
        return ValueTask.FromResult(layer.Id >= 0 && resources.TryGetValue(layer.Id, out var reference)
            ? DecodeResource(layer.Name, document, reference, c) : null);
    }

    internal static IEnumerable<(string LayerId, DecodedImage Image)> ReadEmbeddedLayers(
        IBinarySource source, SpriteCompositionDefinition definition, OperationContext context)
    {
        using var document = PsbBinaryReader.Open(source, context.Limits);
        if (document.Root is not JsonObject root) yield break;
        var resources = Resources(root);
        foreach (var layer in definition.Layers)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (int.TryParse(layer.LayerId, NumberStyles.None, CultureInfo.InvariantCulture, out int id) &&
                resources.TryGetValue(id, out var reference) &&
                DecodeResource(layer.DisplayName, document, reference, context) is { } image)
                yield return (layer.LayerId, image);
        }
    }

    private static DecodedImage? DecodeResource(string name, PsbDocument document, ResourceRef reference, OperationContext c)
    {
        byte[] bytes;
        try
        {
            bytes = document.ReadResource(reference.Resource, c.Limits.MaxMemoryCacheBytes);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure)
        {
            return null;
        }
        if (bytes.Length < 8 || !bytes.AsSpan(0, 3).SequenceEqual("TLG"u8)) return null;
        using var source = new MemoryBinarySource(bytes);
        try
        {
            return TlgImageDecoder.DecodeOne(name + ".tlg", source, c);
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
            return null;
        }
    }

    private static void Draw(byte[] canvas, int canvasWidth, int canvasHeight,
        DecodedImage source, int left, int top, int opacity)
    {
        if (opacity <= 0) return;
        byte[] pixels = source.Pixels;
        int width = source.Width, height = source.Height, stride = source.Stride;
        int x0 = Math.Max(0, left), y0 = Math.Max(0, top);
        int x1 = Math.Min(canvasWidth, checked(left + width)), y1 = Math.Min(canvasHeight, checked(top + height));
        for (int y = y0; y < y1; y++)
        {
            int sy = y - top;
            for (int x = x0; x < x1; x++)
            {
                int si = sy * stride + (x - left) * 4;
                int alpha = pixels[si + 3];
                if (alpha == 0) continue;
                if (opacity != 255) alpha = (alpha * opacity + 127) / 255;
                if (alpha == 0) continue;
                int di = (y * canvasWidth + x) * 4;
                if (alpha == 255)
                {
                    canvas[di] = pixels[si];
                    canvas[di + 1] = pixels[si + 1];
                    canvas[di + 2] = pixels[si + 2];
                    canvas[di + 3] = 255;
                    continue;
                }
                int destinationAlpha = canvas[di + 3];
                int sourceWeight = alpha * 255;
                int destinationWeight = destinationAlpha * (255 - alpha);
                if (destinationWeight == 0)
                {
                    canvas[di] = pixels[si];
                    canvas[di + 1] = pixels[si + 1];
                    canvas[di + 2] = pixels[si + 2];
                    canvas[di + 3] = (byte)alpha;
                    continue;
                }
                int weight = sourceWeight + destinationWeight;
                canvas[di] = (byte)((pixels[si] * sourceWeight + canvas[di] * destinationWeight + weight / 2) / weight);
                canvas[di + 1] = (byte)((pixels[si + 1] * sourceWeight + canvas[di + 1] * destinationWeight + weight / 2) / weight);
                canvas[di + 2] = (byte)((pixels[si + 2] * sourceWeight + canvas[di + 2] * destinationWeight + weight / 2) / weight);
                canvas[di + 3] = (byte)((weight + 127) / 255);
            }
        }
    }

    private static Dictionary<string, string> Meta(int layers, int? baseLayerId)
    {
        var metadata = new Dictionary<string, string>
        {
            ["pimg.layers"] = layers.ToString(CultureInfo.InvariantCulture)
        };
        if (baseLayerId is int id) metadata["pimg.baseLayerId"] = id.ToString(CultureInfo.InvariantCulture);
        return metadata;
    }

    private static int Int(JsonNode? node, int fallback)
    {
        if (node is not JsonValue value) return fallback;
        if (value.TryGetValue<int>(out int i)) return i;
        if (value.TryGetValue<long>(out long l)) return l is >= int.MinValue and <= int.MaxValue ? (int)l : fallback;
        if (value.TryGetValue<double>(out double d)) return d is >= int.MinValue and <= int.MaxValue ? (int)d : fallback;
        return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;
    }

    private static bool Bool(JsonNode? node, bool fallback)
    {
        if (node is not JsonValue value) return fallback;
        if (value.TryGetValue<bool>(out bool b)) return b;
        if (value.TryGetValue<int>(out int i)) return i != 0;
        if (value.TryGetValue<long>(out long l)) return l != 0;
        return fallback;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value ? value.ToString() : null;
}
