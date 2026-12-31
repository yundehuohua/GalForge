using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.Application;
using GalForge.Core.Archives;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ArchiveRepackService _repackService;
    public RepackDialogViewModel RepackDialogVm => field ??= ForwardDialog(
        new RepackDialogViewModel(_registry, _repackService, _catalog, () => _lastOpenedRoot, _diagSink, _lifetime.Token),
        nameof(RepackMessage));

    public IReadOnlyList<IArchiveWriter> ArchiveWriters => RepackDialogVm.ArchiveWriters;
    public ObservableCollection<RepackSchemeOption> RepackSchemeOptions => RepackDialogVm.RepackSchemeOptions;
    public bool HasRepackVariant => RepackDialogVm.HasRepackVariant;
    public string RepackVariantHint => RepackDialogVm.RepackVariantHint;
    public bool HasRepackEncryption => RepackDialogVm.HasRepackEncryption;
    public IReadOnlyList<string> RepackEncryptionKeyNames => RepackDialogVm.RepackEncryptionKeyNames;
    public bool HasMultipleRepackKeys => RepackDialogVm.HasMultipleRepackKeys;
    public string RepackKeyHint => RepackDialogVm.RepackKeyHint;

    public string RepackInputDirectory
    {
        get => RepackDialogVm.RepackInputDirectory;
        set => RepackDialogVm.RepackInputDirectory = value;
    }

    public string RepackOutputPath
    {
        get => RepackDialogVm.RepackOutputPath;
        set => RepackDialogVm.RepackOutputPath = value;
    }

    public IArchiveWriter? SelectedRepackWriter
    {
        get => RepackDialogVm.SelectedRepackWriter;
        set => RepackDialogVm.SelectedRepackWriter = value;
    }

    public bool RepackCompress
    {
        get => RepackDialogVm.RepackCompress;
        set => RepackDialogVm.RepackCompress = value;
    }

    public bool RepackOverwrite
    {
        get => RepackDialogVm.RepackOverwrite;
        set => RepackDialogVm.RepackOverwrite = value;
    }

    public string RepackVariant
    {
        get => RepackDialogVm.RepackVariant;
        set => RepackDialogVm.RepackVariant = value;
    }

    public string RepackMessage
    {
        get => RepackDialogVm.StatusMessage;
        set => RepackDialogVm.SetStatus(value);
    }

    public RepackSchemeOption? SelectedRepackScheme
    {
        get => RepackDialogVm.SelectedRepackScheme;
        set => RepackDialogVm.SelectedRepackScheme = value;
    }

    public string? SelectedRepackKeyName
    {
        get => RepackDialogVm.SelectedRepackKeyName;
        set => RepackDialogVm.SelectedRepackKeyName = value;
    }

    public string RepackKeyValue
    {
        get => RepackDialogVm.RepackKeyValue;
        set => RepackDialogVm.RepackKeyValue = value;
    }

    internal void RefreshRepackSchemeOptions() => RepackDialogVm.RefreshRepackSchemeOptions();

    public IAsyncRelayCommand RepackCommand => field ??=
        CreateMainOperationCommand(RepackDialogVm, RepackDialogVm.RepackCommand);

    private T ForwardDialog<T>(T dialog, string messageProperty) where T : DialogOperationViewModel
    {
        dialog.PropertyChanged += (_, e) =>
        {
            // Only forward the original public properties. Operation state belongs to the dialog.
            if (e.PropertyName == nameof(dialog.StatusMessage))
                OnPropertyChanged(messageProperty);
            else if (e.PropertyName is not (nameof(dialog.StatusKind) or nameof(IsBusy) or
                nameof(ProgressValue) or nameof(IsProgressIndeterminate) or
                nameof(RepackDialogViewModel.RevealRepackKey) or nameof(RepackDialogViewModel.RevealRepackKeyLabel) or
                nameof(EncodeScriptDialogViewModel.IsTemplateRequired)))
                OnPropertyChanged(e.PropertyName);
        };
        return dialog;
    }

    // Legacy callers use the main progress bar and CancelActiveOperationCommand.
    // Running a dialog command directly never enters the main window's busy scope.
    private IAsyncRelayCommand CreateMainOperationCommand(DialogOperationViewModel dialog, IAsyncRelayCommand command)
    {
        // A dialog opened with the legacy DataContext passes its unwrapped model.
        // Only parameterless main-window calls need to mirror busy state.
        bool CanRun(object? source) => (ReferenceEquals(source, dialog) || CanOpenRoot) && command.CanExecute(null);

        async Task RunAsync(object? source)
        {
            if (!CanRun(source)) return;
            if (ReferenceEquals(source, dialog))
            {
                await command.ExecuteAsync(null);
                return;
            }

            long seq = BeginBusyOperation(true, out var cts);
            void MirrorProgress(object? sender, PropertyChangedEventArgs args)
            {
                switch (args.PropertyName)
                {
                    case nameof(ProgressValue): ProgressValue = dialog.ProgressValue; break;
                    case nameof(IsProgressIndeterminate): IsProgressIndeterminate = dialog.IsProgressIndeterminate; break;
                    case nameof(dialog.StatusMessage): StatusText = dialog.StatusMessage; break;
                }
            }

            dialog.PropertyChanged += MirrorProgress;
            try
            {
                using var registration = cts.Token.Register(() => dialog.CancelCommand.Execute(null));
                await command.ExecuteAsync(null);
            }
            finally
            {
                dialog.PropertyChanged -= MirrorProgress;
                EndBusyOperation(seq, cts);
            }
        }

        var facade = new AsyncRelayCommand<object?>(RunAsync, CanRun);
        command.CanExecuteChanged += (_, _) => facade.NotifyCanExecuteChanged();
        return facade;
    }
}
