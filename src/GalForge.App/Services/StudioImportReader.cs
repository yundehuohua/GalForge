using GalForge.Application;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.Security;
using GalForge.Studio;

namespace GalForge.App.Services;

internal sealed record ImportedLayer(string Key, string Name, int Width, int Height, int X = 0, int Y = 0);

/// <summary>One import, staged off the UI thread until the editor accepts its revision.</summary>
internal sealed class StudioImport
{
    public Dictionary<string, byte[]> Assets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ImportedLayer> Layers { get; } = [];
    public List<DiagnosticMessage> Diagnostics { get; } = [];
    public SpriteCompositionDefinition? Composition { get; set; }
    public int SkippedMetadata { get; set; }
    public bool IsDecodedImage { get; set; }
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

    public async Task<StudioImport> ReadSelectionAsync(
        VirtualFileSystem vfs, IReadOnlyList<VfsNode> nodes, OperationContext context)
    {
        var result = new StudioImport();
        var ct = context.CancellationToken;
        bool single = nodes.Count == 1;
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
            // A single manifest replaces the project. Multi-select only appends image layers.
            if (single && registry.MatchSpriteMetadata(node.Name, source, ctx.Limits) is { } metadata)
            {
                var read = await metadata.Reader.ReadAsync(node.Name, source, ctx).ConfigureAwait(false);
                if (read.IsSuccess && read.Value.Count > 0)
                {
                    await ReadManifestAsync(result, read.Value[0], vfs.SessionId, node, source, ctx).ConfigureAwait(false);
                    return result;
                }
            }

            if (registry.MatchImage(node.Name, source, ctx.Limits) is { } image)
            {
                var decoded = await image.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
                if (decoded.IsSuccess)
                {
                    using var set = decoded.Value;
                    AddFrames(result, set, vfs.SessionId, node, single, ct);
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
        return result;
    }

    private void AddFrames(StudioImport result, DecodedImageSet set, string sessionId,
        VfsNode node, bool single, CancellationToken ct)
    {
        if (set.Images.Count == 0)
        {
            result.Diagnostics.Add(DiagnosticMessage.Warn(DiagnosticCode.MalformedData, "图像不包含可导入的帧", node.Name));
            return;
        }

        var layers = single ? new List<SpriteLayerDefinition>(set.Images.Count) : null;
        for (int i = 0; i < set.Images.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var frame = set.Images[i];
            string key = StudioSessionManager.MakeVfsKey(sessionId, node.Id.Value, i);
            if (!CacheFrame(result, key, frame)) continue;
            string name = frame.Name ?? $"{node.Name}_{i}";
            if (layers is not null)
                layers.Add(new($"layer_{i}", name, key, frame.OffsetX, frame.OffsetY, i, true));
            else
                result.Layers.Add(new(key, set.Images.Count == 1 ? node.Name : name,
                    frame.Width, frame.Height, frame.OffsetX, frame.OffsetY));
        }

        if (layers is not { Count: > 0 }) return;
        result.IsDecodedImage = true;
        int width = Math.Max(1, set.CanvasWidth ?? set.Images[0].Width);
        int height = Math.Max(1, set.CanvasHeight ?? set.Images[0].Height);
        if (layers.Count == 1)
        {
            var layer = layers[0];
            result.Layers.Add(new(layer.SourceRef, layer.DisplayName, width, height, layer.OffsetX, layer.OffsetY));
        }
        else
        {
            result.Composition = new("studio-active", node.Name, width, height, [], layers);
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
        string sessionId, VfsNode node, IBinarySource source, OperationContext ctx)
    {
        DecodedImageSet? embedded = null;
        if (registry.MatchImage(node.Name, source, ctx.Limits) is { } image)
        {
            var decoded = await image.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
            if (decoded.IsSuccess) embedded = decoded.Value;
        }
        using var ownedImages = embedded;

        var layers = new List<SpriteLayerDefinition>(definition.Layers.Count);
        foreach (var layer in definition.Layers)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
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

        var opened = await ctx.CompanionResolver!.TryOpenCompanionAsync(normalized.Value, ctx).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            result.Diagnostics.Add(DiagnosticMessage.Warn(DiagnosticCode.MissingCompanion,
                $"立绘元数据引用的图层未能解析: {layer.SourceRef}", node.Name));
            return null;
        }

        await using var source = opened.Value;
        if (registry.MatchImage(normalized.Value, source, ctx.Limits) is { } match)
        {
            var decoded = await match.Decoder.DecodeAsync(normalized.Value, source, ctx).ConfigureAwait(false);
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
