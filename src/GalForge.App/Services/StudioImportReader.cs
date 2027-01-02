using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Security;
using GalForge.Studio;

namespace GalForge.App.Services;

internal sealed record ImportedLayer(
    string Key,
    string Name,
    int Width,
    int Height,
    int X = 0,
    int Y = 0,
    int CanvasWidth = 0,
    int CanvasHeight = 0,
    SpriteSourceRect? SourceRect = null,
    bool HasEmbeddedOffset = false);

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
    private readonly SpriteManifestLoader _manifestLoader = new(registry, compositor);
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

    private static void AddStandardImage(StudioImport result, string key, string name, byte[] bytes, ResourceLimits limits,
        (int X, int Y, int CanvasW, int CanvasH)? offsetOverride = null)
    {
        var decoded = StraightAlphaImageDecoder.DecodeBytes(bytes, limits, name);
        if (!decoded.IsSuccess)
        {
            result.Diagnostics.Add(decoded.Error!);
            return;
        }
        using var image = decoded.Value;
        bool hasCoord = PngCoordinateMetadata.TryRead(bytes, out var coord, limits.MaxImageDimension);
        int ox = offsetOverride?.X ?? (hasCoord ? coord.OffsetX : 0);
        int oy = offsetOverride?.Y ?? (hasCoord ? coord.OffsetY : 0);
        int cw = offsetOverride?.CanvasW ?? 0;
        int ch = offsetOverride?.CanvasH ?? 0;
        SpriteSourceRect? srcRect = hasCoord && coord.FrameCount > 1 && coord.FrameWidth is int fw && coord.FrameHeight is int fh
            ? new SpriteSourceRect(0, 0, fw, fh)
            : null;
        result.Assets[key] = bytes;
        result.Layers.Add(new(key, Path.GetFileName(name), image.Width, image.Height, ox, oy, cw, ch, srcRect,
            HasEmbeddedOffset: offsetOverride is not null || hasCoord));
    }

    private static readonly string[] SiblingMetadataExtensions = [".pbd", ".txt", ".sinfo", ".json", ".ipt"];

    private static bool IsBestEffortSiblingSpriteMetadata(string formatId) =>
        formatId is "metadata.artemis.pospng" or "metadata.bgi.base";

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
                    if (read.Value.Count > 1)
                    {
                        result.Diagnostics.Add(DiagnosticMessage.Info(
                            $"该元数据包含 {read.Value.Count} 组立绘，已载入「{definition.Name}」；在资源列表右键选择「批量合成立绘…」可一次导出全部 {read.Value.Count} 组。",
                            node.Name));
                    }
                    await ReadManifestAsync(result, definition with { SourceFormatId = definition.SourceFormatId ?? metadata.Reader.FormatId },
                        vfs.SessionId, node, source, ctx, metadata.Reader as IEmbeddedSpriteLayerReader).ConfigureAwait(false);
                    return result;
                }
                if (read.Error is not null && !IsBestEffortSiblingSpriteMetadata(metadata.Reader.FormatId))
                {
                    result.Diagnostics.Add(read.Error);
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
            var csvOffset = await TryReadSiblingCsvOffsetAsync(node.Name, ctx).ConfigureAwait(false);
            AddStandardImage(result, StudioSessionManager.MakeVfsKey(vfs.SessionId, node.Id.Value), node.Name, bytes, ctx.Limits, csvOffset);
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
        else if (emptyStudio && !single && result.Composition is null && result.Layers.Count >= 2)
        {
            var diffInputs = result.Layers.Select(l => new SpriteDiffLayerInput(
                l.Key, l.Name, l.Width, l.Height, l.X, l.Y, l.CanvasWidth, l.CanvasHeight,
                l.HasEmbeddedOffset, l.SourceRect)).ToArray();
            if (SpriteDiffSetAssembler.TryAssembleSelection(
                    Path.GetFileNameWithoutExtension(nodes[0].Name), diffInputs, requireStrongSignal: true, out var assembled) &&
                assembled is not null)
            {
                result.Composition = assembled;
            }
        }
        return result;
    }

    public async Task<StudioImport> ReadSiblingDiffGroupAsync(
        VirtualFileSystem vfs, VfsNode seedNode, IReadOnlyList<VfsNode> siblingNodes, OperationContext context)
    {
        var result = new StudioImport();
        var ct = context.CancellationToken;
        ct.ThrowIfCancellationRequested();

        // Check Artemis pos-PNG metadata first so body + pose-matched faces work seamlessly.
        var openedSeed = await vfs.OpenSourceAsync(seedNode.Id, context).ConfigureAwait(false);
        if (openedSeed.IsSuccess)
        {
            await using var seedSrc = openedSeed.Value;
            var ctx = context.WithCompanionResolver(vfs.CreateCompanionResolver(seedNode.Id));
            if (registry.MatchSpriteMetadata(seedNode.Name, seedSrc, ctx.Limits) is { } meta &&
                IsBestEffortSiblingSpriteMetadata(meta.Reader.FormatId))
            {
                var parsed = await meta.Reader.ReadAsync(seedNode.Name, seedSrc, ctx).ConfigureAwait(false);
                if (parsed.IsSuccess && parsed.Value.Count > 0)
                {
                    await ReadManifestAsync(result, parsed.Value[0], vfs.SessionId, seedNode, seedSrc, ctx, null).ConfigureAwait(false);
                    return result;
                }
            }
        }

        var imageSiblings = siblingNodes
            .Where(n => (n.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0 &&
                        !UiFormat.IsContainer(n) && !UiFormat.IsUnavailable(n))
            .ToArray();
        var nameMap = new Dictionary<string, VfsNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in imageSiblings) nameMap.TryAdd(n.Name, n);
        nameMap.TryAdd(seedNode.Name, seedNode);

        var matchedNames = SpriteDiffSetAssembler.FindSiblingDiffNames(seedNode.Name, nameMap.Keys.ToArray());
        var selectedNodes = matchedNames
            .Select(n => nameMap.GetValueOrDefault(n))
            .Where(n => n is not null)
            .Cast<VfsNode>()
            .ToArray();
        if (selectedNodes.Length == 0) selectedNodes = [seedNode];

        var imported = await ReadSelectionAsync(vfs, selectedNodes, context, emptyStudio: false).ConfigureAwait(false);
        if (imported.Composition is not null || imported.Layers.Count < 2)
            return imported;

        var diffInputs = imported.Layers.Select(l => new SpriteDiffLayerInput(
            l.Key, l.Name, l.Width, l.Height, l.X, l.Y, l.CanvasWidth, l.CanvasHeight,
            l.HasEmbeddedOffset, l.SourceRect)).ToArray();
        if (SpriteDiffSetAssembler.TryAssembleSelection(
                Path.GetFileNameWithoutExtension(seedNode.Name), diffInputs, requireStrongSignal: false, out var assembled) &&
            assembled is not null)
        {
            imported.Composition = assembled;
        }
        return imported;
    }

    private static async Task<(int X, int Y, int CanvasW, int CanvasH)?> TryReadSiblingCsvOffsetAsync(
        string nodeName, OperationContext ctx)
    {
        if (ctx.CompanionResolver is null) return null;
        string csvName = Path.GetFileNameWithoutExtension(nodeName) + ".csv";
        var norm = SafePathValidator.NormalizeRelativePath(csvName);
        if (!norm.IsSuccess) return null;
        var opened = await ctx.CompanionResolver.TryOpenCompanionAsync(norm.Value, ctx).ConfigureAwait(false);
        if (!opened.IsSuccess) return null;
        await using var src = opened.Value;
        if (src.Length is <= 0 or > 4096) return null;
        byte[] raw = await src.ReadAllBytesBoundedAsync(4096, ctx.CancellationToken).ConfigureAwait(false);
        string text = System.Text.Encoding.UTF8.GetString(raw).Trim().TrimStart('\ufeff');
        string[] parts = text.Split([',', '\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int ox) &&
            int.TryParse(parts[1], out int oy))
        {
            return (ox, oy, 0, 0);
        }
        return null;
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
                    frame.Width, frame.Height, ox, oy, canvasW, canvasH,
                    HasEmbeddedOffset: offsetOverride is not null || frame.OffsetX != 0 || frame.OffsetY != 0));
        }

        if (layers is not { Count: > 0 }) return;
        result.IsDecodedImage = true;
        if (layers.Count == 1)
        {
            var layer = layers[0];
            result.Layers.Add(new(layer.SourceRef, layer.DisplayName,
                set.Images[0].Width, set.Images[0].Height, layer.OffsetX, layer.OffsetY, canvasW, canvasH,
                HasEmbeddedOffset: offsetOverride is not null || layer.OffsetX != 0 || layer.OffsetY != 0));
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
        var loaded = await _manifestLoader.LoadFromDefinitionAsync(
            definition, sessionId, node.Id.Value, node.Name, source, ctx, layerReader).ConfigureAwait(false);
        foreach (var (key, bytes) in loaded.Assets) result.Assets[key] = bytes;
        result.Diagnostics.AddRange(loaded.Diagnostics);
        result.Composition = loaded.Composition;
    }
}
