using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Services;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty] private string _vgmstreamValidationText = string.Empty;
    [ObservableProperty] private bool? _vgmstreamValidationOk;
    private Task _settingsWrite = Task.CompletedTask;
    private long _settingsVersion;

    partial void OnIsDarkThemeChanged(bool value) => SaveSettings();
    partial void OnIsRailExpandedChanged(bool value) => SaveSettings();
    partial void OnVgmstreamPathChanged(string value) => ToolSettingsChanged();
    partial void OnVgmstreamArgsChanged(string value) => ToolSettingsChanged();
    partial void OnVgmstreamEnabledChanged(bool value)
    {
        ValidateVgmstreamCommand.NotifyCanExecuteChanged();
        ToolSettingsChanged();
    }

    private void ToolSettingsChanged()
    {
        VgmstreamValidationOk = null;
        VgmstreamValidationText = string.Empty;
        NotifyAudioCommands();
        SaveSettings();
    }

    private void SaveSettings()
    {
        if (IsClosing || !_settingsLoaded) return;
        var snapshot = new AppSettings(VgmstreamEnabled, VgmstreamPath, VgmstreamArgs, IsDarkTheme, IsRailExpanded,
            AutoCheckUpdates, SkippedUpdateVersion,
            Math.Clamp(AudioVolumePercent / 100.0, 0.0, 1.0),
            AudioAutoAdvance,
            AudioLoopSingle,
            IsExplorerGalleryView);
        long version = Interlocked.Increment(ref _settingsVersion);
        var previous = _settingsWrite;
        _settingsWrite = Track(Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            if (version != Volatile.Read(ref _settingsVersion)) return;
            try { await _settingsStore.SaveAsync(snapshot).ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Settings write: {0}", ex); }
        }));
    }

    private static string? ValidateToolSettings(string path, string args)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return "请选择现有的可执行文件（.exe）并使用完整路径";
        if (!args.Contains("{input}", StringComparison.Ordinal) ||
            !(args.Contains("{output_file}", StringComparison.Ordinal) || args.Contains("{output_dir}", StringComparison.Ordinal)))
            return "参数需包含 {input} 和 {output_file} 或 {output_dir}";
        string rest = args.Replace("{input}", "").Replace("{output_file}", "").Replace("{output_dir}", "");
        if (rest.IndexOfAny(['{', '}']) >= 0 || rest.Count(c => c == '"') % 2 != 0 || rest.Any(char.IsControl))
            return "参数中含未知占位符、未闭合引号或控制字符";
        return null;
    }

    [RelayCommand(CanExecute = nameof(VgmstreamEnabled))]
    private async Task ValidateVgmstreamAsync()
    {
        string path = VgmstreamPath, args = VgmstreamArgs;
        string? error = await Task.Run(() => ValidateToolSettings(path, args));
        if (IsClosing || path != VgmstreamPath || args != VgmstreamArgs) return;
        VgmstreamValidationOk = error is null;
        VgmstreamValidationText = error ?? "路径和参数格式有效，未运行外部工具";
        NotifyAudioCommands();
    }
}
