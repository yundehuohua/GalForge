using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public enum RepackSchemeMode
{
    Manual = 0,
    AutoMatchDirectory = 1,
    SavedOverride = 2
}

public sealed record RepackSchemeOption(
    string DisplayName,
    RepackSchemeMode Mode,
    UserKeyOverride? Override = null);

public sealed partial class RepackDialogViewModel : DialogOperationViewModel
{
    private readonly ArchiveRepackService _repackService;
    private readonly ISchemeCatalog _catalog;
    private readonly Func<string?>? _currentRoot;

    public RepackDialogViewModel(FormatRegistry registry, ArchiveRepackService service, ISchemeCatalog catalog,
        Func<string?>? currentRoot = null, IDiagnosticSink? diagnostics = null, CancellationToken lifetime = default)
        : base(diagnostics, lifetime)
    {
        ArchiveWriters = registry.ArchiveWriters;
        _repackService = service;
        _catalog = catalog;
        _currentRoot = currentRoot;
        SelectedRepackWriter = ArchiveWriters.FirstOrDefault();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(RevealRepackKeyLabel))]
    private bool _revealRepackKey;

    public string RevealRepackKeyLabel => RevealRepackKey ? "隐藏密钥" : "显示密钥";
    public IReadOnlyList<IArchiveWriter> ArchiveWriters { get; }

    private readonly Dictionary<string, string> _repackExtraParams = new(StringComparer.OrdinalIgnoreCase);
    private bool _applyingRepackScheme;

    public ObservableCollection<RepackSchemeOption> RepackSchemeOptions { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RepackCommand))]
    private string _repackInputDirectory = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RepackCommand))]
    private string _repackOutputPath = string.Empty;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RepackCommand))]
    [NotifyPropertyChangedFor(
        nameof(RepackVariantHint),
        nameof(HasRepackVariant),
        nameof(HasRepackEncryption),
        nameof(RepackEncryptionKeyNames),
        nameof(HasMultipleRepackKeys),
        nameof(RepackKeyHint))]
    private IArchiveWriter? _selectedRepackWriter;

    [ObservableProperty] private bool _repackCompress = true;
    [ObservableProperty] private bool _repackOverwrite;
    [ObservableProperty] private string _repackVariant = string.Empty;
    [ObservableProperty] private RepackSchemeOption? _selectedRepackScheme;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RepackKeyHint))]
    private string? _selectedRepackKeyName;
    [ObservableProperty] private string _repackKeyValue = string.Empty;

    public bool HasRepackVariant => RepackVariantHint.Length > 0;
    public string RepackVariantHint => SelectedRepackWriter?.SupportedVariants switch
    {
        null or { Count: 0 } => string.Empty,
        { Count: 1 } single => $"默认 {single[0]}",
        var variants => $"默认 {variants[0]}，可填 {string.Join(" / ", variants.Skip(1))}"
    };

    public bool HasRepackEncryption => SelectedRepackWriter?.SupportsEncryption == true;
    public IReadOnlyList<string> RepackEncryptionKeyNames => SelectedRepackWriter?.EncryptionKeyNames ?? [];
    public bool HasMultipleRepackKeys => RepackEncryptionKeyNames.Count > 1;
    public string RepackKeyHint => SelectedRepackKeyName switch
    {
        "xp3_xor_key" => "可选，如 0xAB 或 AABBCCDD",
        "xp3_cxdec_scheme" => "可选，XP3 方案 JSON",
        "v_code2" => "可选，CatSystem2 v_code2 口令",
        "kif_seed" => "可选，uint 或 0x 十六进制种子",
        "zip_password" => "可选，ZipCrypto 密码",
        "escude_seed" => "可选，默认 0x12345678",
        "ypf_name_key" => "可选，单字节如 0xAA（默认 0xAA）",
        "siglus_key" => "可选，32 位十六进制密钥",
        { Length: > 0 } key => $"可选，输入 {key}",
        _ => "可选，留空表示不加密"
    };

    partial void OnSelectedRepackWriterChanged(IArchiveWriter? value)
    {
        RevealRepackKey = false;
        RepackVariant = string.Empty;
        RepackCompress = value?.SupportsCompression == true;
        RepackOverwrite = false;
        _applyingRepackScheme = true;
        try
        {
            _repackExtraParams.Clear();
            SelectedRepackKeyName = value?.EncryptionKeyNames.FirstOrDefault();
            RepackKeyValue = string.Empty;
        }
        finally
        {
            _applyingRepackScheme = false;
        }
        RefreshRepackSchemeOptions();
        if (value is not null && !string.IsNullOrWhiteSpace(RepackOutputPath))
            RepackOutputPath = Path.ChangeExtension(RepackOutputPath, value.DefaultExtension);
    }

    partial void OnSelectedRepackSchemeChanged(RepackSchemeOption? value)
    {
        RevealRepackKey = false;
        if (_applyingRepackScheme) return;
        _applyingRepackScheme = true;
        try
        {
            _repackExtraParams.Clear();
            if (value?.Mode == RepackSchemeMode.SavedOverride && value.Override?.Parameters is { } parameters)
            {
                foreach (var (k, v) in parameters)
                {
                    if (!string.IsNullOrEmpty(v))
                        _repackExtraParams[k] = v;
                }

                string? preferredKey = SelectedRepackWriter?.EncryptionKeyNames
                    .FirstOrDefault(k => _repackExtraParams.ContainsKey(k))
                    ?? SelectedRepackWriter?.EncryptionKeyNames.FirstOrDefault();
                SelectedRepackKeyName = preferredKey;
                RepackKeyValue = preferredKey is not null && _repackExtraParams.TryGetValue(preferredKey, out string? v2)
                    ? v2
                    : string.Empty;
            }
            else
            {
                SelectedRepackKeyName = SelectedRepackWriter?.EncryptionKeyNames.FirstOrDefault();
                RepackKeyValue = string.Empty;
            }
        }
        finally
        {
            _applyingRepackScheme = false;
        }
    }

    partial void OnSelectedRepackKeyNameChanged(string? value)
    {
        RevealRepackKey = false;
        if (_applyingRepackScheme) return;
        _applyingRepackScheme = true;
        try
        {
            RepackKeyValue = value is not null && _repackExtraParams.TryGetValue(value, out string? existing)
                ? existing
                : string.Empty;
        }
        finally
        {
            _applyingRepackScheme = false;
        }
    }

    partial void OnRepackKeyValueChanged(string value)
    {
        if (_applyingRepackScheme || string.IsNullOrWhiteSpace(SelectedRepackKeyName)) return;
        if (string.IsNullOrEmpty(value))
            _repackExtraParams.Remove(SelectedRepackKeyName);
        else
            _repackExtraParams[SelectedRepackKeyName] = value;
    }

    internal void RefreshRepackSchemeOptions()
    {
        string? prevOverrideId = SelectedRepackScheme?.Override?.Id;
        RepackSchemeMode? prevMode = SelectedRepackScheme?.Mode;
        _applyingRepackScheme = true;
        try
        {
            RepackSchemeOptions.Clear();
            var manual = new RepackSchemeOption("手动输入 / 不加密", RepackSchemeMode.Manual);
            var autoMatch = new RepackSchemeOption("自动匹配目录方案", RepackSchemeMode.AutoMatchDirectory);
            RepackSchemeOptions.Add(manual);
            RepackSchemeOptions.Add(autoMatch);

            if (SelectedRepackWriter is { SupportsEncryption: true } writer && _catalog is not null)
            {
                foreach (var ov in _catalog.UserOverrides)
                {
                    if (!string.Equals(ov.EngineId, writer.FormatId, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ov.EngineId, writer.EngineFamily, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string label = string.IsNullOrWhiteSpace(ov.MatchGameFolder)
                        ? ov.Label
                        : $"{ov.Label} ({ov.MatchGameFolder})";
                    RepackSchemeOptions.Add(new RepackSchemeOption(label, RepackSchemeMode.SavedOverride, ov));
                }
            }

            RepackSchemeOption? restore = null;
            if (prevMode == RepackSchemeMode.SavedOverride && prevOverrideId is not null)
            {
                restore = RepackSchemeOptions.FirstOrDefault(o =>
                    o.Mode == RepackSchemeMode.SavedOverride &&
                    string.Equals(o.Override?.Id, prevOverrideId, StringComparison.OrdinalIgnoreCase));
            }
            else if (prevMode == RepackSchemeMode.AutoMatchDirectory)
            {
                restore = autoMatch;
            }
            SelectedRepackScheme = restore ?? manual;
        }
        finally
        {
            _applyingRepackScheme = false;
        }
    }

    partial void OnRepackOutputPathChanged(string value) => RepackOverwrite = false;

    private bool CanRepack() => !IsBusy && SelectedRepackWriter is not null &&
        !string.IsNullOrWhiteSpace(RepackInputDirectory) && !string.IsNullOrWhiteSpace(RepackOutputPath);

    [RelayCommand(CanExecute = nameof(CanRepack))]
    private async Task RepackAsync()
    {
        if (!CanRepack() || SelectedRepackWriter is not { } writer) return;
        string source = RepackInputDirectory, output = RepackOutputPath;
        bool overwrite = RepackOverwrite;
        var options = new ArchiveWriteOptions(RepackCompress && writer.SupportsCompression, RepackVariant.Trim());

        var manualKeys = new DictionaryKeyMaterialProvider();
        foreach (var (k, v) in _repackExtraParams)
        {
            if (!string.IsNullOrEmpty(v))
                manualKeys.SetForEngine(writer.FormatId, k, v);
        }
        string? root = _currentRoot?.Invoke();
        IKeyMaterialProvider keys = SelectedRepackScheme?.Mode == RepackSchemeMode.AutoMatchDirectory
            ? _catalog.BuildKeyProvider(!string.IsNullOrWhiteSpace(root) ? root : source, manualKeys)
            : manualKeys;

        RepackOverwrite = false;
        RevealRepackKey = false;
        await RunOperationAsync("打包", "打包已取消",
            p => p.Stage == "pack.scan"
                ? $"正在扫描目录，已找到 {p.Completed:N0} 个文件"
                : $"正在写入 {UiFormat.Size(p.Completed)} / {UiFormat.Size(p.Total)} · {p.CurrentItem}",
            context => _repackService.RepackAsync(source, output, writer.FormatId, options, overwrite, context),
            summary => $"打包完成 · {summary.EntryCount:N0} 个文件 · {UiFormat.Size(summary.OutputBytes)}\n{summary.OutputPath}",
            keys);
    }
}
