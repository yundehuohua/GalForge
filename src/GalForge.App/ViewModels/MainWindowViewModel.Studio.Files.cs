using GalForge.App.Presentation;
using GalForge.App.Services;
using GalForge.Application;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Infrastructure.Security;
using GalForge.Studio;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Keep portable file names separate from live sources so Save As cannot invalidate an undo entry.
    private string? _portableProjectPath;
    private readonly Dictionary<(string Layer, string Source), string> _portableSources = [];

    public Task SaveStudioProjectAsync(string outputPath) =>
        IsClosing ? Task.CompletedTask : Track(SaveStudioProjectCoreAsync(outputPath));

    private async Task SaveStudioProjectCoreAsync(string outputPath)
    {
        if (!CanExportStudio || string.IsNullOrWhiteSpace(outputPath)) return;
        await _studioSaveGate.WaitAsync(_lifetime.Token);
        try
        {
            if (IsClosing || StudioLayers.Count == 0) return;
            long rev = _studio.Revision;
            var snapshotComp = BuildCurrentComposition();
            var cacheSnapshot = _studio.CreateSnapshot();
            string? baseDirSnapshot = _studio.AuthorizedBaseDir;
            string fullOutputPath = Path.GetFullPath(outputPath);
            string? destination = Path.GetDirectoryName(fullOutputPath);
            var liveLayers = snapshotComp.Layers;
            Dictionary<(string Layer, string Source), string>? portableSourcesSnapshot =
                !string.IsNullOrEmpty(destination) &&
                StringComparer.OrdinalIgnoreCase.Equals(fullOutputPath, _portableProjectPath)
                    ? new Dictionary<(string Layer, string Source), string>(_portableSources)
                    : null;
            bool saveAs = _portableProjectPath is not null && portableSourcesSnapshot is null;

            var saved = await Task.Run(async () =>
            {
                var saveComp = snapshotComp;
                var saveBaseDir = baseDirSnapshot;
                if (portableSourcesSnapshot is not null && !string.IsNullOrEmpty(destination))
                {
                    var reusedLayers = new SpriteLayerDefinition[liveLayers.Count];
                    bool canReuse = true;
                    for (int i = 0; i < liveLayers.Count; i++)
                    {
                        var layer = liveLayers[i];
                        if (portableSourcesSnapshot.TryGetValue((layer.LayerId, layer.SourceRef), out var relative) &&
                            SafePathValidator.ResolveSafeFullPath(destination, relative) is { IsSuccess: true } safe &&
                            File.Exists(safe.Value))
                        {
                            reusedLayers[i] = layer with { SourceRef = relative };
                        }
                        else if (StudioSessionManager.IsVirtualKey(layer.SourceRef) &&
                                 cacheSnapshot.ContainsKey(layer.SourceRef))
                        {
                            reusedLayers[i] = layer;
                        }
                        else
                        {
                            canReuse = false;
                            break;
                        }
                    }

                    if (canReuse)
                    {
                        // Reuse existing materialized assets on in-place saves; missing or new virtual assets re-materialize from cache.
                        saveComp = saveComp with { Layers = reusedLayers };
                        saveBaseDir = destination;
                    }
                }

                return await _studio.SaveProjectSnapshotAsync(
                    fullOutputPath,
                    saveComp,
                    _extractionService,
                    BuildContext(null, _lifetime.Token),
                    cacheSnapshot,
                    saveBaseDir,
                    copyRelativeAssets: saveAs).ConfigureAwait(false);
            }, _lifetime.Token);
            if (!saved.IsSuccess)
            {
                AddDiagnostic(saved.Error!);
                StatusText = $"保存项目失败（已中止，避免覆盖或损坏）: {saved.Error!.Message}";
                return;
            }

            if (_studio.Revision == rev)
            {
                _portableProjectPath = fullOutputPath;
                _portableSources.Clear();
                for (int i = 0; i < liveLayers.Count; i++)
                    _portableSources[(liveLayers[i].LayerId, liveLayers[i].SourceRef)] = saved.Value.Composition.Layers[i].SourceRef;
                MarkStudioSaved();
                StatusText = $"项目已安全保存（含可移植图层路径）: {outputPath}";
            }
            else
            {
                StatusText = $"项目快照已保存至 {outputPath}（保存期间检测到新的编辑，已保留当前画布状态与原目录绑定）";
            }
        }
        finally
        {
            _studioSaveGate.Release();
        }
    }

    public async Task LoadStudioProjectAsync(string projectPath)
    {
        if (!CanImportStudio) return;
        long revision = _studio.Revision;
        long opSeq = BeginBusyOperation(true, out var cts);
        try
        {
            var loaded = await SpriteProjectSerializer.LoadFromFileAsync(projectPath, cts.Token);
            if (!loaded.IsSuccess)
            {
                AddDiagnostic(loaded.Error!);
                StatusText = $"打开项目失败: {loaded.Error!.Message}";
                return;
            }
            if (!await ConfirmReplaceAsync(revision, cts.Token)) return;
            _studio.Clear();
            LoadComposition(loaded.Value, Path.GetDirectoryName(Path.GetFullPath(projectPath)));
            _portableProjectPath = Path.GetFullPath(projectPath);
            MarkStudioSaved();
            await RefreshStudioPreviewAsync();
            StatusText = $"已打开项目: {loaded.Value.Name}";
        }
        catch (OperationCanceledException) { StatusText = "打开项目已取消"; }
        finally { EndBusyOperation(opSeq, cts); }
    }

    private SpriteRenderOptions BuildStudioRenderOptions() => new(
        TrimTransparent: TrimOnExport,
        TrimPadding: TrimOnExport ? Math.Clamp(StudioTrimPadding, 0, 256) : 0,
        MaxOutputWidth: LimitStudioExportSize ? Math.Clamp(StudioMaxExportWidth, 16, 16384) : null,
        MaxOutputHeight: LimitStudioExportSize ? Math.Clamp(StudioMaxExportHeight, 16, 16384) : null);

    public async Task ExportStudioPsdAsync(string outputPath)
    {
        if (!CanExportStudio) return;
        var comp = BuildCurrentComposition();
        if (PsdExportVisibleOnly)
        {
            var visibleLayers = comp.Layers.Where(l => l.Visible).ToArray();
            if (visibleLayers.Length == 0)
            {
                StatusText = "当前没有可见图层可供导出分层 PSD";
                return;
            }
            comp = comp with { Layers = visibleLayers };
        }
        var cacheSnapshot = _studio.CreateSnapshot();
        string? baseDirSnapshot = _studio.AuthorizedBaseDir;

        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        StatusText = "正在导出分层 PSD…";
        try
        {
            var result = await Task.Run(() => EncodePsdAsync(comp, cacheSnapshot, baseDirSnapshot, ct), ct);
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            if (result.Error is not null || result.Bytes is null)
            {
                if (result.Error is not null) AddDiagnostic(result.Error);
                StatusText = $"{result.Stage}: {result.Error?.Message}";
                return;
            }

            await AtomicFile.WriteBytesAsync(outputPath, result.Bytes, ct);
            StatusText = $"分层 PSD 已导出: {outputPath}（{comp.Layers.Count} 层，{FormatSize(result.Bytes.Length)}）";
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "PSD 导出已取消";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }

    private async Task<(byte[]? Bytes, DiagnosticMessage? Error, string Stage)> EncodePsdAsync(
        SpriteCompositionDefinition composition, IReadOnlyDictionary<string, byte[]> assets,
        string? baseDir, CancellationToken ct)
    {
        // Both the flattened preview and the PSD layers must use the same snapshot of each asset.
        // Atlas layers may share a bitmap but have different crop rectangles and offsets.
        var images = new Dictionary<string, DecodedImage>(StringComparer.Ordinal);
        var layers = new List<(SpriteLayerDefinition, DecodedImage)>(composition.Layers.Count);
        try
        {
            foreach (var layer in composition.Layers)
            {
                ct.ThrowIfCancellationRequested();
                if (!images.TryGetValue(layer.SourceRef, out var image))
                {
                    var read = await StudioSessionManager.ResolveLayerFromSnapshotAsync(
                        layer, assets, baseDir, ResourceLimits.Default, ct).ConfigureAwait(false);
                    if (!read.IsSuccess) return (null, read.Error, "PSD 图层读取失败");
                    image = read.Value;
                    images.Add(layer.SourceRef, image);
                }
                layers.Add((layer, image));
            }

            var rendered = await _compositor.RenderAsync(composition,
                (layer, _) => ValueTask.FromResult(Result<DecodedImage>.Ok(images[layer.SourceRef])),
                new SpriteRenderOptions(TrimTransparent: false), ct).ConfigureAwait(false);
            if (!rendered.IsSuccess) return (null, rendered.Error, "PSD 合并渲染失败");

            using var merged = rendered.Value;
            ct.ThrowIfCancellationRequested();
            var psd = PsdWriter.WritePsd(composition, layers, merged, usePackBitsRle: true);
            return psd.IsSuccess ? (psd.Value, null, string.Empty) : (null, psd.Error, "PSD 导出失败");
        }
        finally
        {
            foreach (var image in images.Values) image.Dispose();
        }
    }

    private string BatchFilenameTemplate(bool webp)
    {
        string desiredExt = webp ? ".webp" : ".png";
        string tpl = string.IsNullOrWhiteSpace(BatchTemplate)
            ? $"{{name}}_{{index:D4}}{desiredExt}"
            : BatchTemplate.Trim();
        // Always normalize the final extension so output filenames match the selected encoder.
        string currentExt = Path.GetExtension(tpl);
        if (!string.Equals(currentExt, desiredExt, StringComparison.OrdinalIgnoreCase))
        {
            tpl = string.IsNullOrEmpty(currentExt)
                ? tpl + desiredExt
                : tpl[..^currentExt.Length] + desiredExt;
        }

        return tpl;
    }

    public async Task BatchExportStudioAsync(string outputDirectory, bool webp)
    {
        if (!CanExportStudio) return;
        var comp = BuildCurrentComposition();
        string tpl = BatchFilenameTemplate(webp);
        bool infer = InferStudioGroups;
        var filter = BuildCurrentVariantFilter();
        var renderOptions = BuildStudioRenderOptions();
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        var progress = new ThrottledProgress(p =>
        {
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            IsProgressIndeterminate = false;
            ProgressValue = (p.Fraction ?? 0) * 100.0;
            StatusText = $"批量导出 {p.Completed:N0}/{p.Total:N0}: {p.CurrentItem}";
        });

        try
        {
            var cacheSnapshot = _studio.CreateSnapshot();
            string? baseDirSnapshot = _studio.AuthorizedBaseDir;
            var root = _lastOpenedRoot;
            var plan = await Task.Run(() => BatchSpriteExporter.BuildPlan(comp, tpl, ResourceLimits.Default, infer, filter), ct);
            ct.ThrowIfCancellationRequested();

            if (plan.ExceedsLimit)
            {
                StatusText = $"批量组合数 ({plan.TotalCombinations}) 超出上限 ({ResourceLimits.Default.MaxBatchCombinations})";
                return;
            }
            if (plan.TotalCombinations == 0)
            {
                StatusText = "当前图层与筛选条件下没有可导出的组合（请检查分组是否为空、已隐藏或已被全部取消勾选）。";
                return;
            }
            if (plan.CollisionPaths.Count > 0)
            {
                StatusText = $"检测到文件名冲突（请调整模板）: {string.Join(", ", plan.CollisionPaths.Take(5))}";
                return;
            }

            var existingPaths = await Task.Run(() => plan.Items
                .Where(item =>
                {
                    ct.ThrowIfCancellationRequested();
                    var path = _extractionService.ValidateDestinationPath(outputDirectory, item.RelativeOutputPath);
                    return path.IsSuccess && File.Exists(path.Value);
                })
                .Select(item => item.RelativeOutputPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase), ct);
            int existing = existingPaths.Count;
            if (existing > 0 && !await ConfirmAsync("覆盖已有图片",
                    $"共导出 {plan.TotalCombinations:N0} 张，其中 {existing:N0} 张与目录中的文件同名。确定覆盖吗？", "覆盖"))
            {
                StatusText = "已取消批量导出，原有文件已保留";
                return;
            }
            ct.ThrowIfCancellationRequested();
            var res = await Task.Run(async () =>
            {
                foreach (var layer in comp.Layers)
                {
                    ct.ThrowIfCancellationRequested();
                    if (cacheSnapshot.ContainsKey(layer.SourceRef) || string.IsNullOrEmpty(baseDirSnapshot)) continue;
                    var safe = SafePathValidator.ResolveSafeFullPath(baseDirSnapshot, layer.SourceRef);
                    if (!safe.IsSuccess) continue;
                    var readRes = await StudioSessionManager.ReadFileBoundedAsync(safe.Value, ResourceLimits.Default.MaxDecodedImageBytes, ct);
                    if (readRes.IsSuccess)
                    {
                        cacheSnapshot[layer.SourceRef] = readRes.Value;
                    }
                }

                var ctx = BuildContext(root, ct, progress);
                return await BatchSpriteExporter.ExecuteAsync(
                    comp,
                    plan,
                    outputDirectory,
                    (l, token) => _studio.ResolveLayerCachedAsync(l, cacheSnapshot, baseDirSnapshot, ResourceLimits.Default, token),
                    _compositor,
                    _extractionService,
                    renderOptions,
                    webp: webp,
                    context: ctx,
                    overwrite: existing > 0,
                    authorizedOverwritePaths: existingPaths);
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            AddDiagnostics(res.Diagnostics);
            StatusText = res.Cancelled
                ? $"批量导出已取消（已完成 {res.Succeeded:N0}）"
                : $"批量导出完成: 成功 {res.Succeeded:N0}/{plan.TotalCombinations:N0}, 失败 {res.Failed:N0}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "批量导出已取消";
        }
        finally
        {
            progress.Complete();
            EndBusyOperation(opSeq, cts);
        }
    }

    public async Task BatchComposeSelectedMetadataAsync(string outputDirectory, bool webp)
    {
        if (!CanBatchComposeSelectedMetadata || _vfs is not { } vfs) return;
        var metadataNodes = GetEffectiveSelectedNodes().Where(UiFormat.IsSpriteMetadata).ToArray();
        if (metadataNodes.Length == 0)
        {
            StatusText = "请先选择至少一份立绘元数据文件";
            return;
        }

        string tpl = BatchFilenameTemplate(webp);
        var renderOptions = BuildStudioRenderOptions();
        var root = _lastOpenedRoot;
        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        var progress = new ThrottledProgress(p =>
        {
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            IsProgressIndeterminate = p.Fraction is null;
            if (p.Fraction is { } fraction) ProgressValue = fraction * 100.0;
            StatusText = $"整批立绘合成 {p.Completed:N0}/{p.Total:N0}: {p.CurrentItem}";
        });

        try
        {
            var queue = new SpriteBatchQueueService(new SpriteManifestLoader(_registry, _compositor), _compositor, _extractionService);
            // Preflight resolves the queue's real subfolders and output plan from metadata only,
            // so confirmation matches exactly what the export will write without decoding textures on the UI thread.
            var preflightOptions = new SpriteBatchQueueOptions(tpl, renderOptions, WebP: webp, Overwrite: false, CreateSubfolderPerCharacter: true);
            var preflight = await Task.Run(
                () => queue.PreflightAsync(vfs, metadataNodes, outputDirectory, preflightOptions, BuildContext(root, ct, progress)), ct);
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;

            var authorizedPaths = new HashSet<string>(preflight.ExistingOutputPaths, StringComparer.OrdinalIgnoreCase);
            bool overwrite = false;
            if (authorizedPaths.Count > 0)
            {
                int directoryCount = preflight.ExistingOutputDirectories.Count;
                if (!await ConfirmAsync("覆盖已有立绘文件",
                        $"目标位置已有 {authorizedPaths.Count:N0} 个与本次导出同名的图片文件（位于 {directoryCount:N0} 个角色子目录）。确定仅覆盖这些已确认的文件吗？", "覆盖继续"))
                {
                    StatusText = "已取消整批立绘合成，原有文件已保留";
                    return;
                }
                overwrite = true;
            }
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            ct.ThrowIfCancellationRequested();

            var options = new SpriteBatchQueueOptions(tpl, renderOptions, WebP: webp, Overwrite: overwrite, CreateSubfolderPerCharacter: true);
            var res = await Task.Run(
                () => queue.RunAsync(vfs, metadataNodes, outputDirectory, options, BuildContext(root, ct, progress), preflight, authorizedPaths), ct);
            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;

            AddDiagnostics(res.Diagnostics);
            StatusText = res.Cancelled
                ? $"整批立绘合成已取消（已完成 {res.TotalExportedImages:N0} 张）"
                : $"整批立绘合成完成：{res.SucceededCharacters}/{res.TotalCharacters} 角色成功，共 {res.TotalExportedImages:N0} 张（跳过 {res.SkippedCharacters}，失败 {res.TotalFailedImages:N0}）";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "整批立绘合成已取消";
        }
        finally
        {
            progress.Complete();
            EndBusyOperation(opSeq, cts);
        }
    }

    public async Task ExportStudioImageAsync(string outputPath, bool webp)
    {
        if (!CanExportStudio) return;
        var comp = BuildCurrentComposition();
        var snapshot = _studio.CreateSnapshot();
        string? baseDirSnapshot = _studio.AuthorizedBaseDir;
        var renderOptions = BuildStudioRenderOptions();

        long opSeq = BeginBusyOperation(indeterminate: true, out var cts);
        var ct = cts.Token;
        try
        {
            var outcome = await Task.Run(async () =>
            {
                var res = await _compositor.RenderAsync(
                    comp,
                    (l, token) => _studio.ResolveLayerCachedAsync(l, snapshot, baseDirSnapshot, ResourceLimits.Default, token),
                    renderOptions,
                    ct).ConfigureAwait(false);
                if (!res.IsSuccess) return (Bytes: (byte[]?)null, Width: 0, Height: 0, Error: res.Error);

                using var img = res.Value;
                ct.ThrowIfCancellationRequested();
                var encoded = webp ? _compositor.EncodeWebP(img) : _compositor.EncodePng(img);
                return encoded.IsSuccess
                    ? (Bytes: (byte[]?)encoded.Value, Width: img.Width, Height: img.Height, Error: (DiagnosticMessage?)null)
                    : (Bytes: (byte[]?)null, Width: 0, Height: 0, Error: encoded.Error);
            }, ct);

            if (opSeq != Volatile.Read(ref _busyOpSeq)) return;
            if (outcome.Error is not null || outcome.Bytes is null)
            {
                if (outcome.Error is not null)
                {
                    AddDiagnostic(outcome.Error);
                    StatusText = $"导出失败: {outcome.Error.Message}";
                }
                return;
            }

            await AtomicFile.WriteBytesAsync(outputPath, outcome.Bytes, ct);
            StatusText = $"立绘已导出: {outputPath} ({outcome.Width}×{outcome.Height})";
        }
        catch (OperationCanceledException)
        {
            if (opSeq == Volatile.Read(ref _busyOpSeq)) StatusText = "立绘导出已取消";
        }
        finally
        {
            EndBusyOperation(opSeq, cts);
        }
    }
}
