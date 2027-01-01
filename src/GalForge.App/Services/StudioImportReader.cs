using GalForge.Application;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Security;
using GalForge.Studio;

namespace GalForge.App.Services;

internal sealed record ImportedLayer(string Key, string Name, int Width, int Height, int X = 0, int Y = 0, int CanvasWidth = 0, int CanvasHeight = 0);

/// <summary>One import, staged off the UI thread until the editor accepts its revision.</summary>
internal sealed class StudioImport
{
    public Dictionary<string, byte[]> Assets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ImportedLayer> Layers { get; } = [];
    public List<DiagnosticMessage> Diagnostics { get; } = [];
    public SpriteCompositionDefinition? Composition { get; set; }
    public int SkippedMetadata { get; set; }
    public bool IsDecodedImage { get; set; }

    public void ArrangeLayers()
    {
        if (Composition is not null)
        {
            Composition = SpriteLayerOrder.ArrangeImport(Composition);
            return;
        }
        // Sorting an incoming selection must not disturb layers already on the canvas.
        SpriteLayerOrder.ArrangeLooseLayers(Layers, l => l.Name);
    }
}

internal sealed class StudioImportReader(FormatRegistry registry, ISpriteCompositor compositor)
{
    public static async Task<StudioImport> ReadFilesAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var result = new StudioImport();
        foreach (string path in paths)
        {
            ct.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(path);
            var read = await StudioSessionManager.ReadFileBoundedAsync(full, ResourceLimits.Default.MaxDecodedImageBytes, ct)
                .ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                result.Diagnostics.Add(read.Error!);
                continue;
            }
            AddStandardImage(result, StudioSessionManager.MakeLocalKey(full), full, read.Value, ResourceLimits.Default);
        }
        return result;
    }

    private static void AddStandardImage(StudioImport result, string key, string name, byte[] bytes, ResourceLimits limits)
    {
        var decoded = StraightAlphaImageDecoder.DecodeBytes(bytes, limits, name);
        if (!decoded.IsSuccess)
        {
            result.Diagnostics.Add(decoded.Error!);
            return;
        }
        using var image = decoded.Value;
        result.Assets[key] = bytes;
        result.Layers.Add(new(key, Path.GetFileName(name), image.Width, image.Height));
    }

    private static readonly string[] CompanionImageExtensions = [".tlg", ".png", ".webp", ".bmp", ".jpg", ".jpeg"];
    private static readonly string[] SiblingMetadataExtensions = [".pbd", ".txt", ".sinfo", ".json"];

    public async Task<StudioImport> ReadSelectionAsync(
        VirtualFileSystem vfs, IReadOnlyList<VfsNode> nodes, OperationContext context, bool emptyStudio)
    {
        var result = new StudioImport();
        var ct = context.CancellationToken;
        bool single = nodes.Count == 1;
        var siblingMetadataCache = new Dictionary<string, SpriteCompositionDefinition?>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            var opened = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
            if (!opened.IsSuccess)
            {
                result.Diagnostics.Add(opened.Error!);
                continue;
            }

            await using var source = opened.Value;
            ct.ThrowIfCancellationRequested();
            var ctx = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));
            // Opening a manifest explicitly loads the entire set, even when images are not selected.
            if (single && registry.MatchSpriteMetadata(node.Name, source, ctx.Limits) is { } metadata)
            {
                var read = await metadata.Reader.ReadAsync(node.Name, source, ctx).ConfigureAwait(false);
                if (read.IsSuccess && read.Value.Count > 0)
                {
                    var definition = read.Value[0];
                    await ReadManifestAsync(result, definition with { SourceFormatId = definition.SourceFormatId ?? metadata.Reader.FormatId },
                        vfs.SessionId, node, source, ctx, metadata.Reader as IEmbeddedSpriteLayerReader).ConfigureAwait(false);
                    return result;
                }
            }

            if (registry.MatchImage(node.Name, source, ctx.Limits) is { } image)
            {
                var decoded = await image.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
                if (decoded.IsSuccess)
                {
                    using var set = decoded.Value;
                    var offsetOverride = await TryResolveSiblingOffsetAsync(node.Name, set, siblingMetadataCache, ctx)
                        .ConfigureAwait(false);
                    AddFrames(result, set, vfs.SessionId, node, single, ct, offsetOverride);
                    if (!single || result.Layers.Count > 0 || result.Composition is not null) continue;
                }
                else if (!single)
                {
                    result.Diagnostics.Add(decoded.Error!);
                    continue;
                }
            }
            else if (!single && registry.MatchSpriteMetadata(node.Name, source, ctx.Limits) is not null)
            {
                result.SkippedMetadata++;
                continue;
            }

            var bytes = await source.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            AddStandardImage(result, StudioSessionManager.MakeVfsKey(vfs.SessionId, node.Id.Value), node.Name, bytes, ctx.Limits);
        }
        // Preserve group relationships when a complete set of sibling slices is sent to an empty canvas.
        // A partial or mixed selection keeps the normal append semantics.
        if (emptyStudio && !single && siblingMetadataCache.Count == 1 &&
            siblingMetadataCache.Values.Single() is { } sibling && sibling.Layers.Count == result.Layers.Count)
        {
            var images = new Dictionary<string, ImportedLayer>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in result.Layers)
                if (!images.TryAdd(Path.GetFileNameWithoutExtension(item.Name), item)) return result;
            var layers = new List<SpriteLayerDefinition>();
            foreach (var layer in sibling.Layers)
            {
                if (!images.Remove(Path.GetFileNameWithoutExtension(layer.SourceRef), out var item)) return result;
                layers.Add(layer with { SourceRef = item.Key, OffsetX = item.X, OffsetY = item.Y });
            }
            result.Composition = sibling with { Layers = layers };
        }
        return result;
    }

    private async Task<(int X, int Y, int CanvasW, int CanvasH)?> TryResolveSiblingOffsetAsync(
        string nodeName, DecodedImageSet set,
        Dictionary<string, SpriteCompositionDefinition?> cache, OperationContext ctx)
    {
        if (ctx.CompanionResolver is null || set.Images.Count != 1) return null;
        var frame = set.Images[0];
        if (frame.OffsetX != 0 || frame.OffsetY != 0) return null;

        string stem = Path.GetFileNameWithoutExtension(nodeName);
        int sep = stem.LastIndexOf('_');
        if (sep <= 0 || sep >= stem.Length - 1) return null;

        string prefix = stem[..sep];
        string layerId = stem[(sep + 1)..];
        if (!cache.TryGetValue(prefix, out var definition))
        {
            definition = await TryLoadSiblingMetadataAsync(prefix, ctx).ConfigureAwait(false);
            cache[prefix] = definition;
        }
        if (definition is null) return null;

        var matched = definition.Layers.FirstOrDefault(l =>
                          string.Equals(l.LayerId, layerId, StringComparison.OrdinalIgnoreCase))
                      ?? definition.Layers.FirstOrDefault(l =>
                          !string.IsNullOrWhiteSpace(l.SourceRef) &&
                          string.Equals(Path.GetFileNameWithoutExtension(l.SourceRef), stem, StringComparison.OrdinalIgnoreCase));
        if (matched is null) return null;

        return (matched.OffsetX, matched.OffsetY, definition.CanvasWidth, definition.CanvasHeight);
    }

    private async Task<SpriteCompositionDefinition?> TryLoadSiblingMetadataAsync(string prefix, OperationContext ctx)
    {
        foreach (string ext in SiblingMetadataExtensions)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var norm = SafePathValidator.NormalizeRelativePath(prefix + ext);
            if (!norm.IsSuccess) continue;

            var opened = await ctx.CompanionResolver!.TryOpenCompanionAsync(norm.Value, ctx).ConfigureAwait(false);
            if (!opened.IsSuccess) continue;

            await using var metaSource = opened.Value;
            if (registry.MatchSpriteMetadata(norm.Value, metaSource, ctx.Limits) is not { } match) continue;

            var parsed = await match.Reader.ReadAsync(norm.Value, metaSource, ctx).ConfigureAwait(false);
            if (parsed.IsSuccess && parsed.Value.Count > 0)
                return parsed.Value[0];
        }
        return null;
    }

    private void AddFrames(StudioImport result, DecodedImageSet set, string sessionId,
        VfsNode node, bool single, CancellationToken ct,
        (int X, int Y, int CanvasW, int CanvasH)? offsetOverride = null)
    {
        if (set.Images.Count == 0)
        {
            result.Diagnostics.Add(DiagnosticMessage.Warn(DiagnosticCode.MalformedData, "图像不包含可导入的帧", node.Name));
            return;
        }

        var layers = single ? new List<SpriteLayerDefinition>(set.Images.Count) : null;
        int canvasW = Math.Max(1, Math.Max(set.CanvasWidth ?? set.Images[0].Width, offsetOverride?.CanvasW ?? 0));
        int canvasH = Math.Max(1, Math.Max(set.CanvasHeight ?? set.Images[0].Height, offsetOverride?.CanvasH ?? 0));
        for (int i = 0; i < set.Images.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var frame = set.Images[i];
            int ox = offsetOverride?.X ?? frame.OffsetX;
            int oy = offsetOverride?.Y ?? frame.OffsetY;
            string key = StudioSessionManager.MakeVfsKey(sessionId, node.Id.Value, i);
            if (!CacheFrame(result, key, frame)) continue;
            string name = frame.Name ?? $"{node.Name}_{i}";
            if (layers is not null)
                layers.Add(new($"layer_{i}", name, key, ox, oy, i, true));
            else
                result.Layers.Add(new(key, set.Images.Count == 1 ? node.Name : name,
                    frame.Width, frame.Height, ox, oy, canvasW, canvasH));
        }

        if (layers is not { Count: > 0 }) return;
        result.IsDecodedImage = true;
        if (layers.Count == 1)
        {
            var layer = layers[0];
            result.Layers.Add(new(layer.SourceRef, layer.DisplayName,
                set.Images[0].Width, set.Images[0].Height, layer.OffsetX, layer.OffsetY, canvasW, canvasH));
        }
        else
        {
            result.Composition = new("studio-active", node.Name, canvasW, canvasH, [], layers);
        }
    }

    private bool CacheFrame(StudioImport result, string key, DecodedImage frame)
    {
        if (result.Assets.ContainsKey(key)) return true;
        var encoded = compositor.EncodePng(frame);
        if (!encoded.IsSuccess)
        {
            result.Diagnostics.Add(encoded.Error!);
            return false;
        }
        result.Assets[key] = encoded.Value;
        return true;
    }

    private async Task ReadManifestAsync(StudioImport result, SpriteCompositionDefinition definition,
        string sessionId, VfsNode node, IBinarySource source, OperationContext ctx, IEmbeddedSpriteLayerReader? layerReader)
    {
        DecodedImageSet? embedded = null;
        var embeddedKeys = new Dictionary<string, string>();
        if (layerReader is not null)
        {
            int index = 0;
            foreach (var (id, frame) in layerReader.ReadEmbeddedLayers(source, definition, ctx))
            {
                using var owned = frame;
                string key = StudioSessionManager.MakeVfsKey(sessionId, node.Id.Value, index++);
                if (CacheFrame(result, key, frame)) embeddedKeys[id] = key;
            }
        }
        else if (registry.MatchImage(node.Name, source, ctx.Limits) is { } image)
        {
            var decoded = await image.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
            if (decoded.IsSuccess) embedded = decoded.Value;
        }
        using var ownedImages = embedded;

        var layers = new List<SpriteLayerDefinition>(definition.Layers.Count);
        foreach (var layer in definition.Layers)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (embeddedKeys.TryGetValue(layer.LayerId, out var embeddedKey))
            {
                layers.Add(layer with { SourceRef = embeddedKey });
                continue;
            }
            string? key = null;
            if (embedded is not null && layer.SubImageIndex is int i && i >= 0 && i < embedded.Images.Count &&
                (string.Equals(layer.SourceRef, node.Name, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Path.GetFileName(layer.SourceRef), node.Name, StringComparison.OrdinalIgnoreCase)))
            {
                key = StudioSessionManager.MakeVfsKey(sessionId, node.Id.Value, i);
                CacheFrame(result, key, embedded.Images[i]);
            }
            else if (!string.IsNullOrEmpty(layer.SourceRef) && ctx.CompanionResolver is not null)
            {
                key = await CacheCompanionAsync(result, layer, sessionId, node, ctx).ConfigureAwait(false);
            }
            layers.Add(key is null ? layer : layer with { SourceRef = key });
        }
        result.Composition = definition with { Layers = layers };
    }

    private async Task<string?> CacheCompanionAsync(StudioImport result, SpriteLayerDefinition layer,
        string sessionId, VfsNode node, OperationContext ctx)
    {
        var normalized = SafePathValidator.NormalizeRelativePath(layer.SourceRef);
        if (!normalized.IsSuccess)
        {
            result.Diagnostics.Add(normalized.Error!);
            return null;
        }

        int index = Math.Max(0, layer.SubImageIndex ?? 0);
        string key = StudioSessionManager.MakeVfsCompanionKey(sessionId, node.Id.Value, normalized.Value, index);
        if (result.Assets.ContainsKey(key)) return key;

        string resolvedPath = normalized.Value;
        var opened = await ctx.CompanionResolver!.TryOpenCompanionAsync(resolvedPath, ctx).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            string currentExt = Path.GetExtension(resolvedPath);
            string withoutExt = Path.ChangeExtension(resolvedPath, null);
            bool knownImageExt = CompanionImageExtensions.Contains(currentExt, StringComparer.OrdinalIgnoreCase);
            foreach (string altExt in CompanionImageExtensions)
            {
                if (string.Equals(altExt, currentExt, StringComparison.OrdinalIgnoreCase)) continue;
                ctx.CancellationToken.ThrowIfCancellationRequested();
                string candidate = withoutExt + altExt;
                var altAttempt = await ctx.CompanionResolver.TryOpenCompanionAsync(candidate, ctx).ConfigureAwait(false);
                if (altAttempt.IsSuccess)
                {
                    opened = altAttempt;
                    resolvedPath = candidate;
                    break;
                }
                if (!knownImageExt && currentExt.Length > 0)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    string appended = resolvedPath + altExt;
                    var appendAttempt = await ctx.CompanionResolver.TryOpenCompanionAsync(appended, ctx).ConfigureAwait(false);
                    if (appendAttempt.IsSuccess)
                    {
                        opened = appendAttempt;
                        resolvedPath = appended;
                        break;
                    }
                }
            }
        }
        if (!opened.IsSuccess)
        {
            result.Diagnostics.Add(DiagnosticMessage.Warn(DiagnosticCode.MissingCompanion,
                $"立绘元数据引用的图层未能解析: {layer.SourceRef}", node.Name));
            return null;
        }

        await using var source = opened.Value;
        if (registry.MatchImage(resolvedPath, source, ctx.Limits) is { } match)
        {
            var decoded = await match.Decoder.DecodeAsync(resolvedPath, source, ctx).ConfigureAwait(false);
            if (decoded.IsSuccess)
            {
                using var set = decoded.Value;
                if (set.Images.Count > 0)
                {
                    CacheFrame(result, key, set.Images[index < set.Images.Count ? index : 0]);
                    return key;
                }
            }
        }

        if (source.Length <= ctx.Limits.MaxDecodedImageBytes)
            result.Assets[key] = await source.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes, ctx.CancellationToken)
                .ConfigureAwait(false);
        return key;
    }
}
