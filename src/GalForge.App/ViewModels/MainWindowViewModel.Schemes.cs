using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Collections;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public BulkObservableCollection<UserKeyOverride> PersonalUserOverrides { get; } = [];
    public bool HasPersonalUserOverrides => PersonalUserOverrides.Count > 0;
    public IReadOnlyList<UserKeyOverride> PackProvidedOverrides =>
        (_catalog as ISchemeOverrideSources)?.PackProvidedOverrides ?? [];
    public IReadOnlyList<PackOverrideEntry> PackProvidedOverrideEntries =>
        (_catalog as ISchemeOverrideSources)?.PackProvidedOverrideEntries ?? [];
    public bool HasPackProvidedOverrides => PackProvidedOverrideEntries.Count > 0;

    [ObservableProperty] private int _schemesRightTabIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCorruptUserOverridesWarning))] private string _corruptUserOverridesWarningText = string.Empty;
    public bool HasCorruptUserOverridesWarning => !string.IsNullOrEmpty(CorruptUserOverridesWarningText);
    private string? _lastReportedCatalogHealthError;

    [ObservableProperty] private int _schemeFilterIndex;
    [ObservableProperty] private string _schemeResultCountText = string.Empty;
    public bool HasSchemeSearchQuery => !string.IsNullOrEmpty(SchemeSearchQuery);
    public string RevealKeyPasswordLabel => RevealKeyPassword ? "隐藏" : "显示";
    public string KeyReturnButtonText => _pendingKeyRetry is null ? "返回资源解包" : "返回资源解包并重试打开";
    partial void OnSchemeFilterIndexChanged(int value) => ApplySchemeFilter();
    partial void OnRevealKeyPasswordChanged(bool value) => OnPropertyChanged(nameof(RevealKeyPasswordLabel));
    partial void OnHasPendingKeyRetryChanged(bool value) => OnPropertyChanged(nameof(KeyReturnButtonText));

    [RelayCommand]
    private void ClearSchemeSearch() => SchemeSearchQuery = string.Empty;

    private void ResetKeyForm()
    {
        RevealKeyPassword = false;
        NewOverrideLabel = NewOverrideFolderMatch = NewOverrideKeyValue = string.Empty;
        NewOverrideEngineId = NewOverrideKeyName = KeyFormatHint = KeyFormContext = string.Empty;
        _keyFormatHintRaw = null;
        KeyValidationError = null;
    }

    private void InvalidateRuntimeKeyState()
    {
        Interlocked.Increment(ref _runtimeKeySeq);
        _runtimeKeyCts?.Cancel();
        if (!IsExtractingRuntimeKey)
        {
            _runtimeKeyCts?.Dispose();
            _runtimeKeyCts = null;
        }
        _runtimeKeyContext = null;
        RuntimeKeyCandidates.Clear();
        RuntimeKeyStatus = string.Empty;
        IsExtractingRuntimeKey = false;
    }

    [RelayCommand]
    private void GoToKeySettings(ProtectionHint? hint)
    {
        hint ??= ActiveProtectionHint;
        if (hint is null) return;
        ActiveProtectionHint = hint;
        string folder = GameFolderName.FromPath(_lastOpenedRoot) ?? string.Empty;
        _suppressKeySchemeHintClear = true;
        try
        {
            SelectedKeyScheme = KeyedSchemes.FirstOrDefault(s => string.Equals(s.FormatId, hint.FormatId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _suppressKeySchemeHintClear = false;
        }
        NewOverrideEngineId = hint.FormatId;
        NewOverrideKeyName = hint.KeyName;
        NewOverrideFolderMatch = folder;
        NewOverrideLabel = string.IsNullOrEmpty(folder) ? hint.SchemeName : $"{folder} · {hint.EngineFamily}";
        NewOverrideKeyValue = string.Empty;
        RevealKeyPassword = false;
        _keyFormatHintRaw = SelectedKeyScheme?.Parameters.FirstOrDefault(p => p.KeyName == hint.KeyName)?.FormatHint;
        KeyFormatHint = hint.FormatHint;
        SelectedKeyGuide = hint.KeyGuide ?? SelectedKeyScheme?.KeyGuide ?? string.Empty;
        KeyFormContext = hint.NodeId is null
            ? $"正在为 {hint.EngineFamily}（{hint.FormatId}）填写 {hint.KeyName}"
            : $"正在为「{hint.NodeName}」（{hint.EngineFamily}）填写 {hint.KeyName}";
        _pendingKeyRetry = hint.NodeId;
        HasPendingKeyRetry = false;
        SchemesRightTabIndex = 0;
        SelectedTabIndex = 2;
        KeyEntryFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void PrefillKeyFormFromScheme(SchemeCatalogEntry? entry)
    {
        if (entry is null) return;
        ActiveProtectionHint = null;
        _pendingKeyRetry = null;
        HasPendingKeyRetry = false;
        if (SelectedKeyScheme == entry) OnSelectedKeySchemeChanged(entry);
        else SelectedKeyScheme = entry;
        RevealKeyPassword = false;
        SchemesRightTabIndex = 0;
        KeyFormContext = $"为 {entry.DisplayName} 填写 {entry.Parameters.FirstOrDefault()?.KeyName}";
        KeyEntryFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedKeySchemeChanged(SchemeCatalogEntry? value)
    {
        if (!_suppressKeySchemeHintClear)
        {
            ResetKeyForm();
            ActiveProtectionHint = null;
            _pendingKeyRetry = null;
            HasPendingKeyRetry = false;
        }
        SelectedKeyGuide = value?.KeyGuide ?? string.Empty;
        if (value?.Parameters.FirstOrDefault() is not { } p) return;
        NewOverrideEngineId = value.FormatId;
        NewOverrideKeyName = p.KeyName;
        _keyFormatHintRaw = p.FormatHint;
        KeyFormatHint = UiFormat.LocalizeFormatHint(p.FormatHint);
        ValidateKeyValue();
    }

    partial void OnNewOverrideKeyValueChanged(string value) => ValidateKeyValue();

    private void ValidateKeyValue()
    {
        KeyValidationError = null;
        if (string.IsNullOrWhiteSpace(NewOverrideKeyValue)) return;
        if (UiFormat.TryGetHexLength(_keyFormatHintRaw, out int len))
        {
            string norm = UiFormat.NormalizeHex(NewOverrideKeyValue);
            if (norm.Length != len || !norm.All(Uri.IsHexDigit))
            {
                KeyValidationError = $"需要 {len} 位十六进制字符，当前为 {norm.Length} 位" + (norm.All(Uri.IsHexDigit) ? "" : "（含非十六进制字符）");
            }
        }
    }

    [RelayCommand]
    private Task RetryProtectedArchiveAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            var id = _pendingKeyRetry ?? ActiveProtectionHint?.NodeId;
            _pendingKeyRetry = null;
            HasPendingKeyRetry = false;
            SelectedTabIndex = 0;
            if (id is null) return;
            var node = _allCurrentEntries.FirstOrDefault(n => n.Id == id.Value);
            if (node is not null) await OpenEntryAsync(node);
            else StatusText = "请在资源列表中重新双击该封包以重试";
        }, "重试打开封包");

    [RelayCommand]
    private Task ImportDiscoveredPlaintextKeyAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            if (DiscoveredPlaintextKey is not { } key) return;
            var ov = new UserKeyOverride(
                Guid.NewGuid().ToString("N")[..12],
                key.Label,
                key.EngineId,
                key.MatchGameFolder,
                new Dictionary<string, string> { [key.KeyName] = key.KeyValue });
            await _catalog.SaveUserOverrideAsync(ov);
            DiscoveredPlaintextKey = null;
            RefreshCatalogCollections();
            StatusText = $"已从 {key.RelativePath} 自动导入密钥（{key.EngineFamily}）";
        }, "导入明文密钥");

    public async Task ImportSystemJsonAsync(string filePath)
    {
        var parsed = PlaintextConfigKeyDetector.TryReadSystemJsonFile(filePath, _lastOpenedRoot);
        if (!parsed.IsSuccess)
        {
            AddDiagnostic(parsed.Error!);
            StatusText = $"导入 System.json 失败：{parsed.Error!.Message}";
            return;
        }

        var key = parsed.Value;
        var ov = new UserKeyOverride(
            Guid.NewGuid().ToString("N")[..12],
            key.Label,
            key.EngineId,
            key.MatchGameFolder,
            new Dictionary<string, string> { [key.KeyName] = key.KeyValue });
        await _catalog.SaveUserOverrideAsync(ov);
        if (DiscoveredPlaintextKey is not null &&
            string.Equals(DiscoveredPlaintextKey.EngineId, key.EngineId, StringComparison.OrdinalIgnoreCase))
        {
            DiscoveredPlaintextKey = null;
        }
        RefreshCatalogCollections();
        StatusText = $"已从 System.json 导入密钥：{ov.Label}";
    }

    public async Task ImportKeyOverridesJsonAsync(string filePath)
    {
        var res = await _catalog.ImportUserOverridesAsync(filePath);
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            StatusText = $"导入密钥方案失败：{res.Error!.Message}";
            return;
        }

        RefreshCatalogCollections();
        StatusText = $"已导入 {res.Value} 条密钥方案到本地 schemes.user.json";
    }

    public async Task ExportKeyOverridesJsonAsync(string outputPath)
    {
        var res = await _catalog.ExportUserOverridesAsync(outputPath);
        if (!res.IsSuccess)
        {
            AddDiagnostic(res.Error!);
            StatusText = $"导出密钥方案失败：{res.Error!.Message}";
            return;
        }

        StatusText = $"已导出 {res.Value} 条密钥方案：{outputPath}";
    }

    public Task ExtractRuntimeKeyAsync(string executablePath, ProtectionHint? hint = null) =>
        IsClosing ? Task.CompletedTask : Track(ExtractRuntimeKeyCoreAsync(executablePath, hint));

    private async Task ExtractRuntimeKeyCoreAsync(string executablePath, ProtectionHint? hint)
    {
        if (IsExtractingRuntimeKey) return;
        if (!OperatingSystem.IsWindows())
        {
            ReportError("运行时密钥提取目前仅支持 Windows。");
            return;
        }

        var target = ResolveRuntimeKeyTarget(hint);
        if (target is null)
        {
            ReportError("请先打开游戏并选中需要密钥的封包，或在「密钥与方案」页选择目标格式。", isWarning: true);
            return;
        }

        string root = !string.IsNullOrWhiteSpace(_lastOpenedRoot) ? _lastOpenedRoot : OpenedRootPath;
        string? gameFolder = null;
        try
        {
            gameFolder = Directory.Exists(root)
                ? Path.GetFullPath(root)
                : File.Exists(root) ? Path.GetDirectoryName(Path.GetFullPath(root)) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                       or PathTooLongException or System.Security.SecurityException)
        {
        }
        if (gameFolder is null || !Directory.Exists(gameFolder))
        {
            ReportError("请先打开游戏目录，再启动游戏程序提取密钥。", isWarning: true);
            return;
        }

        int delaySeconds = Math.Clamp(RuntimeKeyDelaySeconds, 0, 60);
        _runtimeKeyCts?.Cancel();
        var cts = new CancellationTokenSource();
        _runtimeKeyCts = cts;
        long seq = Interlocked.Increment(ref _runtimeKeySeq);
        var context = new RuntimeKeyContext(
            seq,
            gameFolder,
            target.FormatId,
            target.KeyName,
            target.EngineFamily,
            target.NodeId);
        _runtimeKeyContext = context;
        IsExtractingRuntimeKey = true;
        RuntimeKeyCandidates.Clear();
        RuntimeKeyStatus = $"正在校验封包并分析游戏程序（可离线恢复时不会启动游戏；否则注入探针并等待 {delaySeconds} 秒）…";
        StatusText = RuntimeKeyStatus;

        try
        {
            string? archivePath = await ResolveArchivePathAsync(target, cts.Token);
            if (seq != Volatile.Read(ref _runtimeKeySeq)) return;

            var request = new RuntimeKeyExtractionRequest(
                gameFolder,
                executablePath,
                archivePath,
                target.FormatId,
                target.KeyName,
                target.EngineFamily,
                target.FormatHint,
                Arguments: string.IsNullOrWhiteSpace(RuntimeKeyArguments) ? null : RuntimeKeyArguments.Trim(),
                StartupDelayMilliseconds: delaySeconds * 1000);
            var ctx = BuildContext(gameFolder, cts.Token);
            var res = await _runtimeKeyExtractor.ExtractAsync(request, ctx);
            if (seq != Volatile.Read(ref _runtimeKeySeq)) return;

            if (!res.IsSuccess)
            {
                AddDiagnostic(res.Error!);
                RuntimeKeyStatus = $"运行时密钥提取失败：{res.Error!.Message}";
                StatusText = RuntimeKeyStatus;
                return;
            }

            var report = res.Value;
            if (report.Diagnostics.Count > 0)
            {
                AddDiagnostics(report.Diagnostics.Select(note => DiagnosticMessage.Info(note)).ToArray());
            }
            RuntimeKeyCandidates.ReplaceAll(report.Candidates.Select(ToRuntimeCandidateView));

            string prefix = report.AttachedToExistingProcess
                ? $"已附加到运行中的游戏（PID {report.ProcessId}）"
                : report.ProcessId == 0
                    ? "已离线校验封包"
                    : $"已启动游戏并扫描（PID {report.ProcessId}）";
            string scanned = FormatSize(report.BytesScanned);
            if (report.Candidates.Count == 0)
            {
                RuntimeKeyStatus = $"{prefix}，扫描 {scanned}，未找到能通过 {target.FormatId} 校验的 {target.KeyName} 候选。";
                StatusText = RuntimeKeyStatus;
                return;
            }

            var best = report.Candidates[0];
            RuntimeKeyStatus = $"{prefix}，扫描 {scanned}，找到 {report.Candidates.Count} 个候选；最佳置信度 {best.Confidence * 100:0}%（{best.Evidence}）。";
            StatusText = RuntimeKeyStatus;

            if (!best.IsStronglyVerified)
            {
                RuntimeKeyStatus += " 未达到自动保存标准（需强校验通过，置信度 ≥ 90%），请手动采用候选。";
                StatusText = RuntimeKeyStatus;
                return;
            }

            var saveRes = await SaveRuntimeKeyAsync(context, best, autoExtracted: true, cts.Token);
            if (seq != Volatile.Read(ref _runtimeKeySeq)) return;
            if (saveRes.IsSuccess)
            {
                RuntimeKeyStatus += saveRes.Value.HasManualConfigConflict
                    ? " 已自动保存最佳候选，但检测到已有手动配置优先级更高；如仍无法打开请检查该配置。"
                    : " 已自动保存最佳候选。";
            }
            else
            {
                RuntimeKeyStatus += $" 自动保存失败：{saveRes.Error!.Message}";
                AddDiagnostic(saveRes.Error!);
            }
            StatusText = RuntimeKeyStatus;
        }
        catch (OperationCanceledException)
        {
            if (seq == Volatile.Read(ref _runtimeKeySeq))
            {
                RuntimeKeyStatus = "运行时密钥提取已取消。";
                StatusText = RuntimeKeyStatus;
            }
        }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _runtimeKeySeq))
            {
                AddDiagnostic(DiagnosticMessage.Error(DiagnosticCode.IoError, ex.Message));
                RuntimeKeyStatus = $"运行时密钥提取失败：{ex.Message}";
                StatusText = RuntimeKeyStatus;
            }
        }
        finally
        {
            if (ReferenceEquals(_runtimeKeyCts, cts)) _runtimeKeyCts = null;
            cts.Dispose();
            if (seq == Volatile.Read(ref _runtimeKeySeq))
            {
                IsExtractingRuntimeKey = false;
            }
        }
    }

    [RelayCommand]
    private Task ApplyRuntimeKeyCandidateAsync(RuntimeKeyCandidateView? candidate) =>
        candidate is null ? Task.CompletedTask : RunGuardedCommandAsync(async () =>
        {
            var context = _runtimeKeyContext;
            if (context is null || context.Seq != Volatile.Read(ref _runtimeKeySeq))
            {
                ReportError("候选结果已过期，请重新提取密钥。", isWarning: true);
                return;
            }

            var model = new RuntimeKeyCandidate(
                candidate.Value,
                candidate.Source,
                candidate.Evidence,
                candidate.Confidence,
                candidate.Verified);
            var saveRes = await SaveRuntimeKeyAsync(context, model, autoExtracted: false, CancellationToken.None);
            if (!saveRes.IsSuccess)
            {
                AddDiagnostic(saveRes.Error!);
                ReportError(saveRes.Error!.Message);
            }
        }, "采用候选密钥");

    private async Task<Result<RuntimeKeySaveOutcome>> SaveRuntimeKeyAsync(
        RuntimeKeyContext context,
        RuntimeKeyCandidate candidate,
        bool autoExtracted,
        CancellationToken ct)
    {
        if (context.Seq != Volatile.Read(ref _runtimeKeySeq))
        {
            return Result<RuntimeKeySaveOutcome>.Fail(
                DiagnosticCode.Cancelled,
                "候选结果已过期，未保存。");
        }

        var request = new RuntimeKeyExtractionRequest(
            context.GameFolder,
            string.Empty,
            ArchivePath: null,
            context.FormatId,
            context.KeyName,
            context.EngineFamily);
        var saveRes = await RuntimeKeyPersistence.SaveAsync(
            _catalog, request, candidate, requireStrongVerification: autoExtracted, cancellationToken: ct);
        if (!saveRes.IsSuccess) return saveRes;
        if (context.Seq != Volatile.Read(ref _runtimeKeySeq)) return saveRes;

        RefreshCatalogCollections();
        if (_vfs is not null && context.NodeId is { } invalidatedNode)
        {
            await _vfs.InvalidateArchiveAsync(invalidatedNode);
        }
        _pendingKeyRetry = context.NodeId;
        HasPendingKeyRetry = _pendingKeyRetry is not null;
        StatusText = autoExtracted
            ? $"已从游戏进程自动提取并保存 {context.KeyName}。"
            : $"已采用候选密钥并保存 {context.KeyName}。";

        if (SelectedTabIndex == 0 && _pendingKeyRetry is not null)
        {
            await RetryProtectedArchiveAsync();
        }
        return saveRes;
    }

    private ProtectionHint? ResolveRuntimeKeyTarget(ProtectionHint? hint)
    {
        hint ??= ActiveProtectionHint;
        if (hint is not null) return hint;

        var scheme = SelectedKeyScheme;
        if (scheme is null && !string.IsNullOrWhiteSpace(NewOverrideEngineId))
        {
            scheme = KeyedSchemes.FirstOrDefault(s =>
                string.Equals(s.FormatId, NewOverrideEngineId, StringComparison.OrdinalIgnoreCase));
        }
        if (scheme is null) return null;

        var param = scheme.Parameters.FirstOrDefault(p =>
                        string.Equals(p.KeyName, NewOverrideKeyName, StringComparison.OrdinalIgnoreCase))
                    ?? scheme.Parameters.FirstOrDefault();
        if (param is null) return null;

        return new ProtectionHint(
            null,
            scheme.DisplayName,
            scheme.EngineFamily,
            scheme.FormatId,
            scheme.DisplayName,
            param.KeyName,
            param.DisplayName,
            UiFormat.LocalizeFormatHint(param.FormatHint),
            string.Empty,
            false,
            null,
            null,
            scheme.KeyGuide);
    }

    private async Task<string?> ResolveArchivePathAsync(ProtectionHint hint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string root = !string.IsNullOrWhiteSpace(_lastOpenedRoot) ? _lastOpenedRoot : OpenedRootPath;
        if (string.IsNullOrWhiteSpace(root)) return null;
        if (File.Exists(root)) return Path.GetFullPath(root);
        if (!Directory.Exists(root) || hint.NodeId is not { } nodeId) return null;

        var node = _allCurrentEntries.FirstOrDefault(n => n.Id == nodeId);
        if (node is null && _vfs is not null)
        {
            var res = await _vfs.GetNodeAsync(nodeId, ct);
            if (res.IsSuccess) node = res.Value;
        }
        if (node is null) return null;
        if (node.Kind == VfsNodeKind.ArchiveEntry)
        {
            string? anchor = _vfs?.TryGetHostAnchorPath(nodeId);
            return !string.IsNullOrWhiteSpace(anchor) && File.Exists(anchor) ? Path.GetFullPath(anchor) : null;
        }

        string baseDir = Path.GetFullPath(root);
        string rel = node.DisplayPath.TrimStart('/', '\\')
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(rel)) return null;

        string candidate = Path.GetFullPath(Path.Combine(baseDir, rel));
        string prefix = baseDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return File.Exists(candidate) ? candidate : null;
    }

    private static RuntimeKeyCandidateView ToRuntimeCandidateView(RuntimeKeyCandidate candidate)
    {
        string badge = candidate.Verified
            ? candidate.IsStronglyVerified ? "强校验通过" : "已校验"
            : "未验证";
        return new RuntimeKeyCandidateView(
            candidate.Value,
            UiFormat.MaskSecret(candidate.Value),
            candidate.Source,
            candidate.Evidence,
            candidate.Verified,
            badge,
            candidate.Confidence);
    }

    [RelayCommand]
    private Task AddUserKeyOverrideAsync() =>
        RunGuardedCommandAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(NewOverrideKeyName) || string.IsNullOrWhiteSpace(NewOverrideKeyValue))
            {
                StatusText = "请输入密钥名称和密钥值";
                return;
            }

            ValidateKeyValue();
            if (KeyValidationError is not null)
            {
                StatusText = $"密钥格式不正确：{KeyValidationError}";
                return;
            }

            string value = UiFormat.TryGetHexLength(_keyFormatHintRaw, out _)
                ? UiFormat.NormalizeHex(NewOverrideKeyValue)
                : NewOverrideKeyValue.Trim();

            var ov = new UserKeyOverride(
                Guid.NewGuid().ToString("N")[..12],
                string.IsNullOrWhiteSpace(NewOverrideLabel) ? NewOverrideEngineId : NewOverrideLabel.Trim(),
                NewOverrideEngineId.Trim(),
                string.IsNullOrWhiteSpace(NewOverrideFolderMatch) ? null : NewOverrideFolderMatch.Trim(),
                new Dictionary<string, string> { [NewOverrideKeyName.Trim()] = value });

            await _catalog.SaveUserOverrideAsync(ov);
            if (_vfs is not null)
            {
                VfsNodeId? retryNode = _pendingKeyRetry ?? ActiveProtectionHint?.NodeId;
                if (retryNode is { } invalidatedNode)
                {
                    await _vfs.InvalidateArchiveAsync(invalidatedNode);
                }
            }
            NewOverrideKeyValue = string.Empty;
            RevealKeyPassword = false;
            RefreshCatalogCollections();
            StatusText = $"已保存密钥覆盖: {ov.Label}";
            if (_pendingKeyRetry is not null || HasOpenedRoot)
            {
                HasPendingKeyRetry = true;
                StatusText += _pendingKeyRetry is not null
                    ? " — 点击「返回资源解包并重试打开」"
                    : " — 点击「返回资源解包」继续浏览";
            }
        }, "保存密钥覆盖");

    private bool CanRemoveUserKeyOverride(UserKeyOverride? item) =>
        item is not null && PersonalUserOverrides.Contains(item);

    [RelayCommand(CanExecute = nameof(CanRemoveUserKeyOverride))]
    private Task RemoveUserKeyOverrideAsync(UserKeyOverride? item) =>
        item is null ? Task.CompletedTask : RunGuardedCommandAsync(async () =>
        {
            if (!CanRemoveUserKeyOverride(item)) return;
            if (!await ConfirmAsync("移除密钥覆盖", $"确定移除「{item.Label}」的本地密钥覆盖吗？", "移除")) return;
            await _catalog.RemoveUserOverrideAsync(item.Id);
            RefreshCatalogCollections();
            StatusText = $"已移除密钥覆盖: {item.Label}";

            if (!string.IsNullOrWhiteSpace(_lastOpenedRoot))
            {
                string? currentFolder = GameFolderName.FromPath(_lastOpenedRoot);
                bool affectsCurrent = string.IsNullOrWhiteSpace(item.MatchGameFolder)
                    ? !item.ExactFolderMatch
                    : (!string.IsNullOrWhiteSpace(currentFolder) &&
                       (item.ExactFolderMatch
                           ? string.Equals(currentFolder, item.MatchGameFolder.Trim(), StringComparison.OrdinalIgnoreCase)
                           : currentFolder.Contains(item.MatchGameFolder, StringComparison.OrdinalIgnoreCase)));
                if (affectsCurrent)
                {
                    bool reloaded = await OpenPathAsync(_lastOpenedRoot, switchToExplorer: false);
                    if (reloaded)
                    {
                        StatusText = "已移除密钥覆盖并刷新当前游戏会话；受保护封包需重新配置密钥。";
                    }
                }
            }
        }, "移除密钥覆盖");

    private void RefreshCatalogCollections()
    {
        BuiltInSchemes.ReplaceAll(_catalog.BuiltIn.Schemes);
        KeyedSchemes.ReplaceAll(_catalog.BuiltIn.Schemes.Where(s => s.Parameters.Count > 0));
        PersonalUserOverrides.ReplaceAll((_catalog as ISchemeOverrideSources)?.PersonalUserOverrides ?? _catalog.UserOverrides);
        UserOverrides.ReplaceAll(_catalog.UserOverrides);
        OnPropertyChanged(nameof(HasPersonalUserOverrides));
        OnPropertyChanged(nameof(PackProvidedOverrides));
        OnPropertyChanged(nameof(PackProvidedOverrideEntries));
        OnPropertyChanged(nameof(HasPackProvidedOverrides));
        RefreshCatalogHealthBanner();
        RemoveUserKeyOverrideCommand.NotifyCanExecuteChanged();
        RefreshRepackSchemeOptions();
        ApplySchemeFilter();
    }

    private void RefreshCatalogHealthBanner()
    {
        if (_catalog is ISchemeCatalogHealth { UserOverridesLoadError: { Length: > 0 } err } health)
        {
            string backupName = string.IsNullOrWhiteSpace(health.CorruptUserOverridesBackupPath)
                ? string.Empty
                : $"（已备份为 {Path.GetFileName(health.CorruptUserOverridesBackupPath)}）";
            CorruptUserOverridesWarningText = $"本机 schemes.user.json 读取失败，已阻止覆盖以保护原文件{backupName}：{err}";
        }
        else
        {
            CorruptUserOverridesWarningText = string.Empty;
        }
    }

    private void SyncCatalogHealthWarnings()
    {
        RefreshCatalogHealthBanner();
        if (_catalog is ISchemeCatalogHealth { UserOverridesLoadError: { Length: > 0 } err } health)
        {
            string key = $"{err}|{health.CorruptUserOverridesBackupPath}";
            if (!string.Equals(_lastReportedCatalogHealthError, key, StringComparison.Ordinal))
            {
                _lastReportedCatalogHealthError = key;
                AddDiagnosticIfNotDuplicate(DiagnosticMessage.Warn(
                    DiagnosticCode.MalformedData, CorruptUserOverridesWarningText, "schemes.user.json"));
            }
        }
        else
        {
            _lastReportedCatalogHealthError = null;
        }

        if (PackCatalog is { } packCatalog)
        {
            foreach (var skipped in packCatalog.GetSkippedPacks())
            {
                AddDiagnosticIfNotDuplicate(DiagnosticMessage.Warn(
                    skipped.Code, $"已跳过社区方案包 {skipped.FileName}：{skipped.Reason}", skipped.FileName));
            }
        }
    }

    private void ApplySchemeFilter()
    {
        string q = SchemeSearchQuery.Trim();
        var list = new List<SchemeCatalogEntry>(BuiltInSchemes.Count);
        for (int i = 0; i < BuiltInSchemes.Count; i++)
        {
            var s = BuiltInSchemes[i];
            bool match = SchemeFilterIndex switch
            {
                1 => s.Parameters.Count > 0 || s.DefaultStatus == EngineSupportStatus.ProtectedResource,
                2 => s.DefaultStatus == EngineSupportStatus.Supported,
                3 => s.DefaultStatus != EngineSupportStatus.Supported,
                _ => true
            };
            if (!match) continue;
            if (q.Length == 0 || s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.FormatId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.EngineFamily.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (s.Notes?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) ||
                s.Extensions.Any(e => e.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(s);
            }
        }
        FilteredBuiltInSchemes.ReplaceAll(list);
        SchemeResultCountText = $"{list.Count:N0} / {BuiltInSchemes.Count:N0}";
    }
}
