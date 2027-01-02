using System.Text.RegularExpressions;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using GalForge.Infrastructure.IO;
using GalForge.Infrastructure.Security;
using GalForge.Infrastructure.Vfs;
using GalForge.Studio;

namespace GalForge.Application;

public sealed record LoadedSpriteManifest(
    SpriteCompositionDefinition Composition,
    Dictionary<string, byte[]> Assets,
    IReadOnlyList<DiagnosticMessage> Diagnostics)
{
    /// <summary>
    /// Companion paths actually opened for layers (after extension fallback), relative to the
    /// metadata directory or archive root so hosts can protect real source files from overwrite.
    /// </summary>
    public IReadOnlyList<string> ResolvedCompanionPaths { get; init; } = [];
}

public sealed record SpriteBatchQueueOptions(
    string FilenameTemplate,
    SpriteRenderOptions RenderOptions,
    bool WebP = false,
    bool Overwrite = true,
    bool CreateSubfolderPerCharacter = true,
    SpriteVariantFilter? VariantFilter = null);

public sealed record SpriteBatchCharacterResult(
    string SourceName,
    string OutputSubfolder,
    int TotalCombinations,
    int Succeeded,
    int Failed,
    bool Skipped,
    string? SkipReason);

public sealed record SpriteBatchQueueResult(
    int TotalCharacters,
    int SucceededCharacters,
    int SkippedCharacters,
    int TotalExportedImages,
    int TotalFailedImages,
    bool Cancelled,
    IReadOnlyList<SpriteBatchCharacterResult> Characters,
    IReadOnlyList<DiagnosticMessage> Diagnostics);

/// <summary>
/// Loads sprite metadata manifests (embedded or companion-backed) into an isolated asset dictionary
/// shared by Studio single-import and multi-character batch export queues.
/// </summary>
public sealed class SpriteManifestLoader(FormatRegistry registry, ISpriteCompositor compositor)
{
    public static readonly string[] CompanionImageExtensions = [".tlg", ".png", ".webp", ".bmp", ".jpg", ".jpeg", ".eri"];

    public Task<Result<LoadedSpriteManifest>> LoadMetadataNodeAsync(
        VirtualFileSystem vfs, VfsNode node, OperationContext context) =>
        LoadFirstAsync(LoadAllMetadataNodeAsync(vfs, node, context));

    public async Task<Result<IReadOnlyList<LoadedSpriteManifest>>> LoadAllMetadataNodeAsync(
        VirtualFileSystem vfs, VfsNode node, OperationContext context)
    {
        var ct = context.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var opened = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
        if (!opened.IsSuccess) return opened.MapFailure<IReadOnlyList<LoadedSpriteManifest>>();

        await using var source = opened.Value;
        ct.ThrowIfCancellationRequested();
        var ctx = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));
        var metadata = registry.MatchSpriteMetadata(node.Name, source, ctx.Limits);
        if (metadata is null)
            return Result<IReadOnlyList<LoadedSpriteManifest>>.Fail(DiagnosticCode.UnsupportedFormat, "Not a recognized sprite metadata file.", node.Name);

        var read = await metadata.Value.Reader.ReadAsync(node.Name, source, ctx).ConfigureAwait(false);
        if (!read.IsSuccess || read.Value.Count == 0)
            return Result<IReadOnlyList<LoadedSpriteManifest>>.Fail(
                read.Error?.Code ?? DiagnosticCode.MalformedData,
                read.Error?.Message ?? "Sprite metadata contains no compositions.",
                node.Name);

        var loaded = new List<LoadedSpriteManifest>(read.Value.Count);
        foreach (var rawDef in read.Value)
        {
            ct.ThrowIfCancellationRequested();
            var definition = rawDef with { SourceFormatId = rawDef.SourceFormatId ?? metadata.Value.Reader.FormatId };
            loaded.Add(await LoadFromDefinitionAsync(
                definition, vfs.SessionId, node.Id.Value, node.Name, source, ctx,
                metadata.Value.Reader as IEmbeddedSpriteLayerReader).ConfigureAwait(false));
        }
        return Result<IReadOnlyList<LoadedSpriteManifest>>.Ok(loaded);
    }

    public async Task<Result<IReadOnlyList<SpriteCompositionDefinition>>> ReadMetadataDefinitionsNodeAsync(
        VirtualFileSystem vfs, VfsNode node, OperationContext context)
    {
        var ct = context.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var opened = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
        if (!opened.IsSuccess) return opened.MapFailure<IReadOnlyList<SpriteCompositionDefinition>>();

        await using var source = opened.Value;
        ct.ThrowIfCancellationRequested();
        var ctx = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));
        var metadata = registry.MatchSpriteMetadata(node.Name, source, ctx.Limits);
        if (metadata is null)
            return Result<IReadOnlyList<SpriteCompositionDefinition>>.Fail(DiagnosticCode.UnsupportedFormat, "Not a recognized sprite metadata file.", node.Name);

        var read = await metadata.Value.Reader.ReadAsync(node.Name, source, ctx).ConfigureAwait(false);
        if (!read.IsSuccess || read.Value.Count == 0)
            return Result<IReadOnlyList<SpriteCompositionDefinition>>.Fail(
                read.Error?.Code ?? DiagnosticCode.MalformedData,
                read.Error?.Message ?? "Sprite metadata contains no compositions.",
                node.Name);

        var definitions = new List<SpriteCompositionDefinition>(read.Value.Count);
        foreach (var rawDef in read.Value)
        {
            ct.ThrowIfCancellationRequested();
            var definition = rawDef with { SourceFormatId = rawDef.SourceFormatId ?? metadata.Value.Reader.FormatId };
            definitions.Add(SpriteLayerOrder.ArrangeImport(definition));
        }
        return Result<IReadOnlyList<SpriteCompositionDefinition>>.Ok(definitions);
    }

    public Task<Result<LoadedSpriteManifest>> LoadLocalMetadataFileAsync(
        string filePath, OperationContext context) =>
        LoadFirstAsync(LoadAllLocalMetadataFileAsync(filePath, context));

    public async Task<Result<IReadOnlyList<LoadedSpriteManifest>>> LoadAllLocalMetadataFileAsync(
        string filePath, OperationContext context)
    {
        var ct = context.CancellationToken;
        ct.ThrowIfCancellationRequested();
        string full = Path.GetFullPath(filePath);
        if (!File.Exists(full))
            return Result<IReadOnlyList<LoadedSpriteManifest>>.Fail(DiagnosticCode.IoError, $"Metadata file not found: {full}", full);

        string parentDir = Path.GetDirectoryName(full) ?? Path.GetPathRoot(full)!;
        string name = Path.GetFileName(full);
        await using var source = new FileBinarySource(full);
        var ctx = context.WithCompanionResolver(new HostCompanionResolver(parentDir, "", strictRelative: false));
        var metadata = registry.MatchSpriteMetadata(name, source, ctx.Limits);
        if (metadata is null)
            return Result<IReadOnlyList<LoadedSpriteManifest>>.Fail(DiagnosticCode.UnsupportedFormat, "Not a recognized sprite metadata file.", name);

        var read = await metadata.Value.Reader.ReadAsync(name, source, ctx).ConfigureAwait(false);
        if (!read.IsSuccess || read.Value.Count == 0)
            return Result<IReadOnlyList<LoadedSpriteManifest>>.Fail(
                read.Error?.Code ?? DiagnosticCode.MalformedData,
                read.Error?.Message ?? "Sprite metadata contains no compositions.",
                name);

        string sessionId = Guid.NewGuid().ToString("N");
        var loaded = new List<LoadedSpriteManifest>(read.Value.Count);
        foreach (var rawDef in read.Value)
        {
            ct.ThrowIfCancellationRequested();
            var definition = rawDef with { SourceFormatId = rawDef.SourceFormatId ?? metadata.Value.Reader.FormatId };
            loaded.Add(await LoadFromDefinitionAsync(
                definition, sessionId, name, name, source, ctx,
                metadata.Value.Reader as IEmbeddedSpriteLayerReader).ConfigureAwait(false));
        }
        return Result<IReadOnlyList<LoadedSpriteManifest>>.Ok(loaded);
    }

    private static async Task<Result<LoadedSpriteManifest>> LoadFirstAsync(Task<Result<IReadOnlyList<LoadedSpriteManifest>>> task)
    {
        var res = await task.ConfigureAwait(false);
        return res.IsSuccess
            ? Result<LoadedSpriteManifest>.Ok(res.Value[0])
            : res.MapFailure<LoadedSpriteManifest>();
    }

    public async Task<LoadedSpriteManifest> LoadFromDefinitionAsync(
        SpriteCompositionDefinition definition,
        string sessionId,
        string nodeIdValue,
        string nodeName,
        IBinarySource source,
        OperationContext ctx,
        IEmbeddedSpriteLayerReader? layerReader)
    {
        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = new List<DiagnosticMessage>();
        DecodedImageSet? embedded = null;
        var embeddedKeys = new Dictionary<string, string>();
        if (layerReader is not null)
        {
            int index = 0;
            foreach (var (id, frame) in layerReader.ReadEmbeddedLayers(source, definition, ctx))
            {
                using var owned = frame;
                string key = StudioSessionManager.MakeVfsKey(sessionId, nodeIdValue, index++);
                if (CacheFrame(assets, diagnostics, key, frame)) embeddedKeys[id] = key;
            }
        }
        else if (registry.MatchImage(nodeName, source, ctx.Limits) is { } image)
        {
            var decoded = await image.Decoder.DecodeAsync(nodeName, source, ctx).ConfigureAwait(false);
            if (decoded.IsSuccess) embedded = decoded.Value;
        }
        using var ownedImages = embedded;

        var layers = new List<SpriteLayerDefinition>(definition.Layers.Count);
        var resolvedCompanions = new List<string>();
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
                (string.Equals(layer.SourceRef, nodeName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Path.GetFileName(layer.SourceRef), nodeName, StringComparison.OrdinalIgnoreCase)))
            {
                key = StudioSessionManager.MakeVfsKey(sessionId, nodeIdValue, i);
                CacheFrame(assets, diagnostics, key, embedded.Images[i]);
            }
            else if (!string.IsNullOrEmpty(layer.SourceRef) && ctx.CompanionResolver is not null)
            {
                key = await CacheCompanionAsync(assets, diagnostics, layer, sessionId, nodeIdValue, nodeName, ctx, resolvedCompanions)
                    .ConfigureAwait(false);
            }
            layers.Add(key is null ? layer : layer with { SourceRef = key });
        }

        var arranged = SpriteLayerOrder.ArrangeImport(definition with { Layers = layers });
        return new(arranged, assets, diagnostics) { ResolvedCompanionPaths = resolvedCompanions };
    }

    private bool CacheFrame(Dictionary<string, byte[]> assets, List<DiagnosticMessage> diagnostics, string key, DecodedImage frame)
    {
        if (assets.ContainsKey(key)) return true;
        var encoded = compositor.EncodePng(frame);
        if (!encoded.IsSuccess)
        {
            diagnostics.Add(encoded.Error!);
            return false;
        }
        assets[key] = encoded.Value;
        return true;
    }

    private async Task<string?> CacheCompanionAsync(
        Dictionary<string, byte[]> assets,
        List<DiagnosticMessage> diagnostics,
        SpriteLayerDefinition layer,
        string sessionId,
        string nodeIdValue,
        string nodeName,
        OperationContext ctx,
        List<string> resolvedCompanions)
    {
        var normalized = SafePathValidator.NormalizeRelativePath(layer.SourceRef);
        if (!normalized.IsSuccess)
        {
            diagnostics.Add(normalized.Error!);
            return null;
        }

        int index = Math.Max(0, layer.SubImageIndex ?? 0);
        string key = StudioSessionManager.MakeVfsCompanionKey(sessionId, nodeIdValue, normalized.Value, index);
        if (assets.ContainsKey(key)) return key;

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
            diagnostics.Add(DiagnosticMessage.Warn(DiagnosticCode.MissingCompanion,
                $"立绘元数据引用的图层未能解析: {layer.SourceRef}", nodeName));
            return null;
        }
        if (!resolvedCompanions.Contains(resolvedPath, StringComparer.OrdinalIgnoreCase))
            resolvedCompanions.Add(resolvedPath);

        await using var source = opened.Value;
        if (registry.MatchImage(resolvedPath, source, ctx.Limits) is { } match)
        {
            var decoded = await match.Decoder.DecodeAsync(resolvedPath, source, ctx).ConfigureAwait(false);
            if (decoded.IsSuccess)
            {
                using var set = decoded.Value;
                if (set.Images.Count > 0)
                {
                    CacheFrame(assets, diagnostics, key, set.Images[index < set.Images.Count ? index : 0]);
                    return key;
                }
            }
        }

        if (source.Length <= ctx.Limits.MaxDecodedImageBytes)
            assets[key] = await source.ReadAllBytesBoundedAsync(ctx.Limits.MaxDecodedImageBytes, ctx.CancellationToken)
                .ConfigureAwait(false);
        return key;
    }
}

/// <summary>Describes one resolved character directory/file conflict discovered without loading textures.</summary>
public sealed record SpriteBatchPreflightCharacter(
    string DisplayLabel,
    string SourceName,
    string OutputSubfolder,
    int TotalCombinations,
    IReadOnlyList<string> OutputRelativePaths,
    bool Skipped,
    string? SkipReason);

public sealed record SpriteBatchPreflightResult(
    IReadOnlyList<SpriteBatchPreflightCharacter> Characters,
    IReadOnlyList<string> ExistingOutputPaths,
    IReadOnlyList<string> ExistingOutputDirectories,
    int TotalCombinations,
    IReadOnlyList<DiagnosticMessage> Diagnostics)
{
    internal IReadOnlyList<PlannedCharacter>? Entries { get; init; }
}

internal sealed record PlannedCharacter(
    int NodeIndex,
    string SourceName,
    int ManifestIndex,
    string DisplayLabel,
    string OutputSubfolder,
    int TotalCombinations,
    IReadOnlyList<string> OutputRelativePaths,
    BatchExportPlan? Plan,
    bool Skipped,
    string? SkipReason,
    DiagnosticMessage? Diagnostic);

/// <summary>
/// Exports multiple sprite metadata manifests sequentially into isolated subfolders while
/// releasing each character's decoded image cache before starting the next character.
/// </summary>
public sealed class SpriteBatchQueueService(
    SpriteManifestLoader loader,
    ISpriteCompositor compositor,
    IExtractionService extractionService)
{
    private static readonly Regex ReservedDeviceName = new(
        @"^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string MakeSafeSubfolderName(string name, bool stripExtension = true)
    {
        string raw = string.IsNullOrWhiteSpace(name) ? "sprite" : name;
        string stem = stripExtension ? Path.GetFileNameWithoutExtension(raw) : raw;
        if (string.IsNullOrWhiteSpace(stem)) stem = raw;
        string cleaned = new string(stem.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (string.IsNullOrEmpty(cleaned)) return "sprite";
        return ReservedDeviceName.IsMatch(cleaned) ? "_" + cleaned : cleaned;
    }

    private static string CombineRelativePath(string subfolder, string relativePath) =>
        string.IsNullOrEmpty(subfolder) ? relativePath : Path.Combine(subfolder, relativePath);

    private string ResolveFilenameTemplate(SpriteBatchQueueOptions options) =>
        string.IsNullOrWhiteSpace(options.FilenameTemplate)
            ? $"{{name}}_{{index:D4}}.{(options.WebP ? "webp" : "png")}"
            : options.FilenameTemplate;

    private async Task<List<PlannedCharacter>> BuildPlansAsync(
        VirtualFileSystem vfs,
        IReadOnlyList<VfsNode> metadataNodes,
        SpriteBatchQueueOptions options,
        OperationContext context)
    {
        var ct = context.CancellationToken;
        var entries = new List<PlannedCharacter>();
        var usedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDedupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string template = ResolveFilenameTemplate(options);

        string UniqueFolder(string sourceName, bool stripExtension)
        {
            string baseName = MakeSafeSubfolderName(sourceName, stripExtension);
            string candidate = baseName;
            for (int suffix = 2; !usedFolders.Add(candidate); suffix++)
                candidate = $"{baseName}_{suffix}";
            return candidate;
        }

        for (int i = 0; i < metadataNodes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var node = metadataNodes[i];
            IReadOnlyList<SpriteCompositionDefinition> definitions;
            try
            {
                var read = await loader.ReadMetadataDefinitionsNodeAsync(vfs, node, context).ConfigureAwait(false);
                if (!read.IsSuccess)
                {
                    var reason = read.Error!.Message;
                    var diag = DiagnosticMessage.Warn(read.Error!.Code,
                        $"已跳过立绘元数据 {node.Name}: {reason}", node.Name);
                    entries.Add(new(i, node.Name, -1, node.Name, string.Empty, 0, [], null, true, reason, diag));
                    continue;
                }
                definitions = read.Value;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var diag = DiagnosticMessage.Warn(DiagnosticCode.IoError, $"已跳过立绘元数据 {node.Name}: {ex.Message}", node.Name);
                entries.Add(new(i, node.Name, -1, node.Name, string.Empty, 0, [], null, true, ex.Message, diag));
                continue;
            }

            bool multiManifest = definitions.Count > 1;
            for (int m = 0; m < definitions.Count; m++)
            {
                ct.ThrowIfCancellationRequested();
                var comp = definitions[m];
                if (comp.Metadata?.TryGetValue("batch_dedup_key", out string? dedupKey) == true &&
                    !string.IsNullOrWhiteSpace(dedupKey) &&
                    !seenDedupKeys.Add(dedupKey))
                {
                    continue;
                }

                string displayLabel = multiManifest ? $"{node.Name} · {comp.Name}" : node.Name;
                // File names lose their extension once; composition names are already stems.
                string subfolder = options.CreateSubfolderPerCharacter
                    ? UniqueFolder(multiManifest ? comp.Name : node.Name, stripExtension: !multiManifest)
                    : string.Empty;

                if (comp.Layers.Count == 0)
                {
                    const string reason = "不包含图层";
                    var diag = DiagnosticMessage.Warn(DiagnosticCode.MalformedData, $"已跳过空立绘元数据: {displayLabel}", displayLabel);
                    entries.Add(new(i, node.Name, m, displayLabel, subfolder, 0, [], null, true, reason, diag));
                    continue;
                }

                var plan = BatchSpriteExporter.BuildPlan(comp, template, context.Limits, inferGroups: true, filter: options.VariantFilter);
                if (plan.TotalCombinations == 0 || plan.ExceedsLimit || plan.CollisionPaths.Count > 0)
                {
                    string reason = plan.ExceedsLimit
                        ? $"组合数 ({plan.TotalCombinations:N0}) 超出上限 ({context.Limits.MaxBatchCombinations:N0})"
                        : plan.CollisionPaths.Count > 0
                            ? $"存在文件名冲突 ({plan.CollisionPaths[0]})"
                            : "当前筛选条件下无有效组合";
                    var diag = DiagnosticMessage.Warn(
                        plan.ExceedsLimit ? DiagnosticCode.ResourceLimitExceeded :
                        plan.CollisionPaths.Count > 0 ? DiagnosticCode.CollisionDetected : DiagnosticCode.InvalidProject,
                        $"已跳过立绘 {displayLabel}: {reason}", displayLabel);
                    entries.Add(new(i, node.Name, m, displayLabel, subfolder, plan.TotalCombinations, [], plan, true, reason, diag));
                    continue;
                }

                var relativePaths = plan.Items
                    .Select(item => CombineRelativePath(subfolder, item.RelativeOutputPath))
                    .ToArray();
                entries.Add(new(i, node.Name, m, displayLabel, subfolder, plan.TotalCombinations, relativePaths, plan, false, null, null));
            }
        }
        return entries;
    }

    public async Task<SpriteBatchPreflightResult> PreflightAsync(
        VirtualFileSystem vfs,
        IReadOnlyList<VfsNode> metadataNodes,
        string outputRoot,
        SpriteBatchQueueOptions options,
        OperationContext context)
    {
        var ct = context.CancellationToken;
        var entries = await BuildPlansAsync(vfs, metadataNodes, options, context).ConfigureAwait(false);
        var existingPaths = new List<string>();
        var existingPathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingDirectories = new List<string>();
        var existingDirectorySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalCombinations = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Skipped) continue;
            totalCombinations += entry.TotalCombinations;
            foreach (string relativePath in entry.OutputRelativePaths)
            {
                ct.ThrowIfCancellationRequested();
                var validated = extractionService.ValidateDestinationPath(outputRoot, relativePath);
                if (!validated.IsSuccess || !File.Exists(validated.Value)) continue;
                if (!existingPathSet.Add(relativePath)) continue;
                existingPaths.Add(relativePath);
                string directory = string.IsNullOrEmpty(entry.OutputSubfolder) ? "." : entry.OutputSubfolder;
                if (existingDirectorySet.Add(directory)) existingDirectories.Add(directory);
            }
        }

        var characters = entries.Select(entry => new SpriteBatchPreflightCharacter(
            entry.DisplayLabel,
            entry.SourceName,
            entry.OutputSubfolder,
            entry.TotalCombinations,
            entry.OutputRelativePaths,
            entry.Skipped,
            entry.SkipReason)).ToArray();
        var diagnostics = entries.Where(entry => entry.Diagnostic is not null).Select(entry => entry.Diagnostic!).ToArray();
        return new SpriteBatchPreflightResult(characters, existingPaths, existingDirectories, totalCombinations, diagnostics)
        {
            Entries = entries
        };
    }

    public async Task<SpriteBatchQueueResult> RunAsync(
        VirtualFileSystem vfs,
        IReadOnlyList<VfsNode> metadataNodes,
        string outputRoot,
        SpriteBatchQueueOptions options,
        OperationContext context,
        SpriteBatchPreflightResult? preflight = null,
        IReadOnlySet<string>? authorizedOverwritePaths = null)
    {
        var ct = context.CancellationToken;
        IReadOnlyList<PlannedCharacter> entries = preflight?.Entries ?? await BuildPlansAsync(vfs, metadataNodes, options, context).ConfigureAwait(false);
        var results = new List<SpriteBatchCharacterResult>(entries.Count);
        var diagnostics = new List<DiagnosticMessage>();
        int succeededChars = 0, skippedChars = 0, exportedImages = 0, failedImages = 0;
        bool cancelled = false;

        void ReportDiag(DiagnosticMessage diag)
        {
            diagnostics.Add(diag);
            context.Diagnostics.Report(diag);
        }

        void AddSkipped(PlannedCharacter entry, int totalCombinations)
        {
            if (entry.Diagnostic is not null) ReportDiag(entry.Diagnostic);
            skippedChars++;
            results.Add(new(entry.DisplayLabel, entry.OutputSubfolder, totalCombinations, 0, 0, true, entry.SkipReason));
        }

        int cursor = 0;
        while (cursor < entries.Count)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            int nodeIndex = entries[cursor].NodeIndex;
            int groupEnd = cursor;
            while (groupEnd < entries.Count && entries[groupEnd].NodeIndex == nodeIndex) groupEnd++;
            var group = new List<PlannedCharacter>(groupEnd - cursor);
            for (int k = cursor; k < groupEnd; k++) group.Add(entries[k]);
            cursor = groupEnd;
            if (nodeIndex < 0 || nodeIndex >= metadataNodes.Count)
            {
                foreach (var entry in group) AddSkipped(entry, entry.TotalCombinations);
                continue;
            }

            var node = metadataNodes[nodeIndex];
            context.Progress?.Report(new("BatchQueue", nodeIndex, metadataNodes.Count, $"正在读取 {nodeIndex + 1}/{metadataNodes.Count} {node.Name}"));

            if (group.All(entry => entry.Skipped))
            {
                foreach (var entry in group) AddSkipped(entry, entry.TotalCombinations);
                continue;
            }

            IReadOnlyList<LoadedSpriteManifest> manifests;
            try
            {
                var loadRes = await loader.LoadAllMetadataNodeAsync(vfs, node, context).ConfigureAwait(false);
                if (!loadRes.IsSuccess)
                {
                    skippedChars++;
                    var warn = DiagnosticMessage.Warn(loadRes.Error!.Code,
                        $"已跳过立绘元数据 {node.Name}: {loadRes.Error.Message}", node.Name);
                    ReportDiag(warn);
                    results.Add(new(node.Name, string.Empty, 0, 0, 0, true, loadRes.Error.Message));
                    continue;
                }
                manifests = loadRes.Value;
                foreach (var m in manifests)
                    foreach (var d in m.Diagnostics)
                        ReportDiag(d);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                skippedChars++;
                ReportDiag(DiagnosticMessage.Warn(DiagnosticCode.IoError, $"已跳过立绘元数据 {node.Name}: {ex.Message}", node.Name));
                results.Add(new(node.Name, string.Empty, 0, 0, 0, true, ex.Message));
                continue;
            }

            foreach (var entry in group)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                if (entry.Skipped)
                {
                    AddSkipped(entry, entry.TotalCombinations);
                    continue;
                }
                if (entry.Plan is null || entry.ManifestIndex < 0 || entry.ManifestIndex >= manifests.Count)
                {
                    var reason = "元数据已变化，未能匹配导出计划";
                    ReportDiag(DiagnosticMessage.Warn(DiagnosticCode.MalformedData,
                        $"已跳过立绘 {entry.DisplayLabel}: {reason}", entry.DisplayLabel));
                    skippedChars++;
                    results.Add(new(entry.DisplayLabel, entry.OutputSubfolder, entry.TotalCombinations, 0, 0, true, reason));
                    continue;
                }

                var loaded = manifests[entry.ManifestIndex];
                var comp = loaded.Composition;
                var plan = entry.Plan;
                string displayLabel = entry.DisplayLabel;
                string subfolder = entry.OutputSubfolder;
                string charDir = string.IsNullOrEmpty(subfolder) ? outputRoot : Path.Combine(outputRoot, subfolder);
                var charSession = new StudioSessionManager();
                try
                {
                    foreach (var (key, bytes) in loaded.Assets) charSession.ImageCache[key] = bytes;
                    var cacheSnapshot = charSession.CreateSnapshot();
                    int charIndex = nodeIndex;
                    int charCount = metadataNodes.Count;
                    var childProgress = context.Progress is null
                        ? null
                        : new Progress<OperationProgress>(p =>
                        {
                            context.Progress.Report(new("BatchQueue",
                                p.Completed, p.Total, $"{charIndex + 1}/{charCount} {displayLabel} · {p.CurrentItem}"));
                        });
                    var charContext = new OperationContext
                    {
                        CancellationToken = ct,
                        Progress = childProgress,
                        Diagnostics = context.Diagnostics,
                        Keys = context.Keys,
                        Limits = context.Limits,
                        CompanionResolver = context.CompanionResolver
                    };
                    IExtractionService writeService = authorizedOverwritePaths is null
                        ? extractionService
                        : new AuthorizedOverwriteExtractionService(extractionService, subfolder, authorizedOverwritePaths);

                    var exportRes = await BatchSpriteExporter.ExecuteAsync(
                        comp,
                        plan,
                        charDir,
                        (l, token) => charSession.ResolveLayerCachedAsync(l, cacheSnapshot, null, context.Limits, token),
                        compositor,
                        writeService,
                        options.RenderOptions,
                        webp: options.WebP,
                        context: charContext,
                        overwrite: options.Overwrite).ConfigureAwait(false);

                    exportedImages += exportRes.Succeeded;
                    failedImages += exportRes.Failed;
                    diagnostics.AddRange(exportRes.Diagnostics);
                    if (exportRes.Cancelled)
                    {
                        cancelled = true;
                        results.Add(new(displayLabel, subfolder, plan.TotalCombinations, exportRes.Succeeded, exportRes.Failed, false, "已取消"));
                        break;
                    }
                    if (exportRes.Failed == 0) succeededChars++;
                    results.Add(new(displayLabel, subfolder, plan.TotalCombinations, exportRes.Succeeded, exportRes.Failed, false, null));
                }
                finally
                {
                    charSession.Clear();
                }
            }
            if (cancelled) break;
        }

        return new(results.Count, succeededChars, skippedChars, exportedImages, failedImages, cancelled, results, diagnostics);
    }

    private sealed class AuthorizedOverwriteExtractionService(
        IExtractionService inner,
        string subfolder,
        IReadOnlySet<string> authorizedOverwritePaths) : IExtractionService
    {
        private bool IsAuthorized(string relativePath) =>
            authorizedOverwritePaths.Contains(CombineRelativePath(subfolder, relativePath));

        public Result<string> ValidateDestinationPath(string outputRoot, string relativePath) =>
            inner.ValidateDestinationPath(outputRoot, relativePath);

        public IReadOnlyList<string> DetectCollisions(string outputRoot, IEnumerable<string> relativePaths) =>
            inner.DetectCollisions(outputRoot, relativePaths);

        public ValueTask<Result<string>> WriteStreamAtomicAsync(
            string outputRoot,
            string relativePath,
            Stream source,
            OperationContext context,
            bool overwrite = true) =>
            inner.WriteStreamAtomicAsync(outputRoot, relativePath, source, context, overwrite && IsAuthorized(relativePath));

        public ValueTask<Result<string>> WriteBytesAtomicAsync(
            string outputRoot,
            string relativePath,
            ReadOnlyMemory<byte> data,
            OperationContext context,
            bool overwrite = true) =>
            inner.WriteBytesAtomicAsync(outputRoot, relativePath, data, context, overwrite && IsAuthorized(relativePath));
    }
}
