using CommunityToolkit.Mvvm.Input;
using GalForge.Application;
using GalForge.Core.Media;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public EncodeScriptDialogViewModel EncodeScriptDialogVm => field ??= ForwardDialog(
        new EncodeScriptDialogViewModel(diagnostics: _diagSink, lifetime: _lifetime.Token),
        nameof(EncodeScriptMessage));

    public IReadOnlyList<ITextEncoder> ScriptEncoders => EncodeScriptDialogVm.ScriptEncoders;
    public IReadOnlyList<string> ScriptVariants => EncodeScriptDialogVm.ScriptVariants;
    public IReadOnlyList<string> ScriptEncodings => EncodeScriptDialogVm.ScriptEncodings;
    public bool IsNexasScript => EncodeScriptDialogVm.IsNexasScript;
    public bool CanChooseScriptEncoding => EncodeScriptDialogVm.CanChooseScriptEncoding;
    public string EncodeScriptOutputHint => EncodeScriptDialogVm.EncodeScriptOutputHint;
    public string EncodeScriptTemplateHint => EncodeScriptDialogVm.EncodeScriptTemplateHint;
    public string ScriptOutputExtension => EncodeScriptDialogVm.ScriptOutputExtension;

    public string EncodeScriptInputPath
    {
        get => EncodeScriptDialogVm.EncodeScriptInputPath;
        set => EncodeScriptDialogVm.EncodeScriptInputPath = value;
    }

    public string EncodeScriptOutputPath
    {
        get => EncodeScriptDialogVm.EncodeScriptOutputPath;
        set => EncodeScriptDialogVm.EncodeScriptOutputPath = value;
    }

    public string EncodeScriptOriginalPath
    {
        get => EncodeScriptDialogVm.EncodeScriptOriginalPath;
        set => EncodeScriptDialogVm.EncodeScriptOriginalPath = value;
    }

    public ITextEncoder? SelectedScriptEncoder
    {
        get => EncodeScriptDialogVm.SelectedScriptEncoder;
        set => EncodeScriptDialogVm.SelectedScriptEncoder = value;
    }

    public bool EncodeScriptIsDirectoryMode
    {
        get => EncodeScriptDialogVm.EncodeScriptIsDirectoryMode;
        set => EncodeScriptDialogVm.EncodeScriptIsDirectoryMode = value;
    }

    public string? EncodeScriptVariant
    {
        get => EncodeScriptDialogVm.EncodeScriptVariant;
        set => EncodeScriptDialogVm.EncodeScriptVariant = value;
    }

    public string? EncodeScriptEncoding
    {
        get => EncodeScriptDialogVm.EncodeScriptEncoding;
        set => EncodeScriptDialogVm.EncodeScriptEncoding = value;
    }

    public bool EncodeScriptCompress
    {
        get => EncodeScriptDialogVm.EncodeScriptCompress;
        set => EncodeScriptDialogVm.EncodeScriptCompress = value;
    }

    public bool EncodeScriptOverwrite
    {
        get => EncodeScriptDialogVm.EncodeScriptOverwrite;
        set => EncodeScriptDialogVm.EncodeScriptOverwrite = value;
    }

    public string EncodeScriptMessage
    {
        get => EncodeScriptDialogVm.StatusMessage;
        set => EncodeScriptDialogVm.SetStatus(value);
    }

    public string EncodeScriptChsTable
    {
        get => EncodeScriptDialogVm.EncodeScriptChsTable;
        set => EncodeScriptDialogVm.EncodeScriptChsTable = value;
    }

    public void AttachScriptWritebackService(ScriptWritebackService service) =>
        EncodeScriptDialogVm.AttachScriptWritebackService(service);

    public IAsyncRelayCommand EncodeScriptCommand => field ??= CreateEncodeScriptCommand();

    private IAsyncRelayCommand CreateEncodeScriptCommand()
    {
        var command = EncodeScriptDialogVm.EncodeScriptCommand;
        var facade = new AsyncRelayCommand(
            () => CanOpenRoot ? command.ExecuteAsync(null) : Task.CompletedTask,
            () => CanOpenRoot && command.CanExecute(null));
        command.CanExecuteChanged += (_, _) => facade.NotifyCanExecuteChanged();
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CanOpenRoot)) facade.NotifyCanExecuteChanged();
        };
        return facade;
    }
}
