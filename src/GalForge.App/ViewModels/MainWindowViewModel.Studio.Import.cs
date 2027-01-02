using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Infrastructure.Security;
using GalForge.Studio;
using SkiaSharp;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public async Task SendSelectedToStudioAsync()
    {
        if (!CanImportStudio || _vfs is not { } vfs) return;
        var nodes = GetEffectiveSelectedNodes().Where(UiFormat.CanSendToStudio).ToArray();
        if (nodes.Length == 0)
        {
            StatusText = "请先选择图像或立绘元数据文件";
            return;
        }

        var root = _lastOpenedRoot;
        bool single = nodes.Length == 1;
        bool emptyStudio = !HasStudioLayers;
        string name = nodes[0].Name;
        var reader = new StudioImportReader(_registry, _compositor);
        StatusText = single ? $"正在载入到立绘合成: {name}" : $"正在批量送入 {nodes.Length} 张图像到立绘合成…";
        await ImportLayersAsync(
            ct => reader.ReadSelectionAsync(vfs, nodes, BuildContext(root, ct), emptyStudio),
            single ? name : null, fromExplorer: true);
    }

    public bool CanComposeSiblingDiffs => !IsBusy && _vfs is not null &&
        GetEffectiveSelectedNodes() is [{ } single] &&
        (single.Capabilities & ArchiveEntryCapabilities.PreviewImage) != 0 &&
        !UiFormat.IsContainer(single) && !UiFormat.IsUnavailable(single);

    public async Task ComposeSiblingDiffsForSelectedAsync()
    {
        if (!CanComposeSiblingDiffs || _vfs is not { } vfs) return;
        var selected = GetEffectiveSelectedNodes();
        if (selected.Count != 1) return;
        var seed = selected[0];
        var siblings = _allCurrentEntries.ToArray();
        var root = _lastOpenedRoot;
        var reader = new StudioImportReader(_registry, _compositor);
        StatusText = $"正在自动检索并拼合「{seed.Name}」的同组差分…";
        await ImportLayersAsync(
            ct => reader.ReadSiblingDiffGroupAsync(vfs, seed, siblings, BuildContext(root, ct)),
            seed.Name, fromExplorer: true);
    }

    public Task ImportStudioImagesAsync(IReadOnlyList<string> filePaths)
    {
        if (!CanImportStudio || filePaths.Count == 0) return Task.CompletedTask;
        var paths = filePaths.ToArray();
        return ImportLayersAsync(ct => StudioImportReader.ReadFilesAsync(paths, ct), null, fromExplorer: false);
    }

    private async Task ImportLayersAsync(Func<CancellationToken, Task<StudioImport>> read,
        string? singleName, bool fromExplorer)
    {
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        try
        {
            var result = await Task.Run(async () =>
            {
                var imported = await read(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                imported.ArrangeLayers();
                return imported;
            }, ct);
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            bool accepted = result.Composition is null
                ? CanCommitImport(revision, ct)
                : await ConfirmReplaceAsync(revision, ct);
            if (!accepted)
            {
                if (fromExplorer) StatusText = "未替换当前立绘，已保留画布内容";
                return;
            }
            AddDiagnostics(result.Diagnostics);

            if (result.Composition is { } composition)
            {
                _studio.Clear();
                foreach (var (key, bytes) in result.Assets) _studio.ImageCache[key] = bytes;
                LoadComposition(composition, baseDir: null);
            }
            else if (result.Layers.Count > 0)
            {
                AppendLayers(result, singleName);
            }
            else
            {
                StatusText = result.SkippedMetadata > 0
                    ? "立绘元数据请单独选中后再送入，以完整加载其图层与分组结构"
                    : result.Diagnostics.FirstOrDefault()?.Message ?? "选中的文件中没有可载入的图像";
                return;
            }

            if (fromExplorer)
            {
                SelectedTabIndex = 1;
                StatusText = $"已送入立绘合成，当前共 {StudioLayers.Count} 层";
            }
            StudioHint = DescribeImport(result, singleName, fromExplorer);
            await RefreshStudioPreviewAsync();
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq))
                StatusText = !fromExplorer ? "已取消导入图层" : singleName is null ? "已取消批量载入立绘" : "已取消载入立绘";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    private string DescribeImport(StudioImport result, string? singleName, bool fromExplorer)
    {
        int count = result.Layers.Count;
        if (!fromExplorer) return $"已导入 {count} 张图层。可在画布直接拖拽，或用方向键微调 1px（Shift+方向键 10px）。";
        if (result.IsDecodedImage) return $"已载入图像: {singleName}（当前共 {StudioLayers.Count} 层）";
        if (result.Composition?.VariantAxes is { Count: > 0 })
            return $"已读取 {singleName ?? result.Composition.Name} 的组合表。点击「合成全部」即可导出所有搭配，无需逐层勾选。";
        if (result.Composition is not null)
            return $"已加载元数据 {singleName ?? result.Composition.Name}（{StudioLayers.Count} 层，已解析 {result.Assets.Count} 张贴图）";
        if (singleName is not null) return $"已添加图层「{singleName}」（当前共 {StudioLayers.Count} 层）";
        return result.SkippedMetadata > 0
            ? $"已批量添加 {count} 张图层（另有 {result.SkippedMetadata} 个立绘元数据文件已跳过，请单选送入以加载完整分组）"
            : $"已批量添加 {count} 张图层（当前共 {StudioLayers.Count} 层），可在画布上直接拖拽调整位置";
    }

    private void AppendLayers(StudioImport result, string? singleName)
    {
        _suppressLayerRefresh = true;
        try
        {
            // Explicit source depths can be sparse (e.g. 10, 20, 30).
            // Appended layers must draw above the last one even in that case.
            if (StudioLayers.Count > 0 && StudioLayers[^1].ZIndex > int.MaxValue - result.Layers.Count)
                ReindexLayers();
            int nextDepth = StudioLayers.Count == 0 ? 0 : StudioLayers[^1].ZIndex + 1;
            foreach (var item in result.Layers)
            {
                if (result.IsDecodedImage) _studio.ImageCache.TryAdd(item.Key, result.Assets[item.Key]);
                else _studio.ImageCache[item.Key] = result.Assets[item.Key];

                int requiredW = Math.Clamp(Math.Max(Math.Max(item.Width, item.CanvasWidth), (int)Math.Clamp((long)item.X + item.Width, 1L, 16384L)), 1, 16384);
                int requiredH = Math.Clamp(Math.Max(Math.Max(item.Height, item.CanvasHeight), (int)Math.Clamp((long)item.Y + item.Height, 1L, 16384L)), 1, 16384);
                if (StudioLayers.Count == 0)
                {
                    SetCanvasSize(requiredW, requiredH);
                    StudioTitle = singleName ?? Path.GetFileNameWithoutExtension(item.Name);
                }
                else
                {
                    StudioCanvasWidth = Math.Max(StudioCanvasWidth, requiredW);
                    StudioCanvasHeight = Math.Max(StudioCanvasHeight, requiredH);
                }

                string id = Guid.NewGuid().ToString("N");
                StudioLayers.Add(new StudioLayerViewModel(new SpriteLayerDefinition(
                    result.IsDecodedImage ? id : id[..8], item.Name, item.Key, item.X, item.Y, nextDepth++, true,
                    SourceRect: item.SourceRect)));
            }
            SelectedStudioLayer = StudioLayers[^1];
        }
        finally
        {
            _suppressLayerRefresh = false;
        }

        BumpStudioRevision();
        RefreshFilteredStudioLayers();
        RebuildStudioVariantAxes();
        RefreshStudioBatchSummary();
    }

    public async Task ImportStudioFolderAsync(string folderPath)
    {
        if (!CanImportStudio || string.IsNullOrWhiteSpace(folderPath)) return;
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        string[]? fallbackFiles = null;
        try
        {
            var rootCheck = await Task.Run(() => SafePathValidator.ValidateRootPath(folderPath), ct);
            if (!rootCheck.IsSuccess)
            {
                AddDiagnostic(rootCheck.Error!);
                StudioHint = rootCheck.Error!.Message;
                return;
            }
            var scan = await Task.Run(() =>
            {
                var results = new List<(string FilePath, int Width, int Height)>();
                foreach (string f in Directory.EnumerateFiles(rootCheck.Value, "*",
                             new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Path.GetExtension(f).ToLowerInvariant() is not (".png" or ".webp" or ".bmp" or ".jpg" or ".jpeg"))
                        continue;
                    using var codec = SKCodec.Create(f);
                    if (codec is not null && codec.Info.Width > 0 && codec.Info.Height > 0)
                    {
                        results.Add((f, codec.Info.Width, codec.Info.Height));
                    }
                }
                results.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.FilePath, right.FilePath));
                return results.ToArray();
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
            if (scan.Length == 0)
            {
                StudioHint = "所选目录中没有可解码的图片文件";
                return;
            }

            bool sameCanvas = scan.All(f => f.Width == scan[0].Width && f.Height == scan[0].Height);
            if (scan.Length == 1)
            {
                fallbackFiles = scan.Select(f => f.FilePath).ToArray();
            }
            else
            {
                var loaded = await Task.Run(async () =>
                {
                    var relFiles = new List<(string FilePath, int Width, int Height)>(scan.Length);
                    var diffInputs = new List<SpriteDiffLayerInput>(scan.Length);
                    var cache = new Dictionary<string, byte[]>(scan.Length, StringComparer.OrdinalIgnoreCase);
                    var errors = new List<DiagnosticMessage>();
                    foreach (var item in scan)
                    {
                        ct.ThrowIfCancellationRequested();
                        var readRes = await StudioSessionManager.ReadFileBoundedAsync(item.FilePath, ResourceLimits.Default.MaxDecodedImageBytes, ct).ConfigureAwait(false);
                        if (!readRes.IsSuccess)
                        {
                            errors.Add(readRes.Error!);
                            continue;
                        }
                        string rel = Path.GetRelativePath(rootCheck.Value, item.FilePath).Replace('\\', '/');
                        cache[rel] = readRes.Value;
                        relFiles.Add((rel, item.Width, item.Height));
                        bool hasCoord = GalForge.Core.Media.PngCoordinateMetadata.TryRead(readRes.Value, out var coord, ResourceLimits.Default.MaxImageDimension);
                        SpriteSourceRect? srcRect = hasCoord && coord.FrameCount > 1 && coord.FrameWidth is int fw && coord.FrameHeight is int fh
                            ? new SpriteSourceRect(0, 0, fw, fh)
                            : null;
                        diffInputs.Add(new(rel, Path.GetFileName(item.FilePath), item.Width, item.Height,
                            hasCoord ? coord.OffsetX : 0, hasCoord ? coord.OffsetY : 0, 0, 0, hasCoord, srcRect));
                    }
                    return (relFiles, diffInputs, cache, errors);
                }, ct);

                if (opSeq != Volatile.Read(ref _busyOpSeq) || !CanCommitImport(revision, ct)) return;
                AddDiagnostics(loaded.errors);
                if (loaded.relFiles.Count == 0)
                {
                    StudioHint = "所选目录中没有可读取的图片文件";
                    return;
                }

                bool hasAnyOffset = loaded.diffInputs.Any(d => d.HasOffset);
                if (!sameCanvas || hasAnyOffset)
                {
                    string name = Path.GetFileName(rootCheck.Value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (SpriteDiffSetAssembler.TryAssembleSelection(
                            string.IsNullOrEmpty(name) ? "sprite" : name, loaded.diffInputs, requireStrongSignal: false, out var assembled) &&
                        assembled is not null)
                    {
                        if (!await ConfirmReplaceAsync(revision, ct)) return;
                        _studio.Clear();
                        foreach (var kv in loaded.cache) _studio.ImageCache[kv.Key] = kv.Value;
                        LoadComposition(SpriteLayerOrder.ArrangeImport(assembled), rootCheck.Value);
                        await RefreshStudioPreviewAsync();
                        StudioHint = $"自动拼合差分完成：{assembled.Groups.Count} 组，{assembled.Layers.Count} 层";
                    }
                    else
                    {
                        fallbackFiles = scan.Select(f => f.FilePath).ToArray();
                    }
                }
                else
                {
                    if (!await ConfirmReplaceAsync(revision, ct)) return;
                    _studio.Clear();
                    foreach (var kv in loaded.cache) _studio.ImageCache[kv.Key] = kv.Value;

                    string name = Path.GetFileName(rootCheck.Value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var def = SmartFilenameGrouper.GroupFiles(string.IsNullOrEmpty(name) ? "sprite" : name, loaded.relFiles);
                    LoadComposition(SpriteLayerOrder.ArrangeImport(def), rootCheck.Value);
                    await RefreshStudioPreviewAsync();
                    StudioHint = $"智能分组完成：{def.Groups.Count} 组，{def.Layers.Count} 层";
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "已取消智能分组导入";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq))
            {
                StudioHint = DescribeReadFailure(ex.Message);
                ReportError(StudioHint);
            }
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }

        if (fallbackFiles is not null && revision == _studio.Revision) await ImportStudioImagesAsync(fallbackFiles);
    }
}
