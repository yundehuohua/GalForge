using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Presentation;
using GalForge.Core.Operations;

namespace GalForge.App.ViewModels;

public enum DialogStatusKind
{
    Info,
    Success,
    Warning,
    Danger
}

public abstract partial class DialogOperationViewModel(
    IDiagnosticSink? diagnostics, CancellationToken lifetime) : ObservableObject
{
    private CancellationTokenSource? _operation;

    public bool IsBusy
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) CancelCommand.NotifyCanExecuteChanged();
        }
    }

    public double ProgressValue { get; private set => SetProperty(ref field, value); }
    public bool IsProgressIndeterminate { get; private set => SetProperty(ref field, value); }
    public DialogStatusKind StatusKind { get; private set => SetProperty(ref field, value); }
    public string StatusMessage { get; private set => SetProperty(ref field, value); } = string.Empty;

    public void SetStatus(string message, DialogStatusKind kind = DialogStatusKind.Info)
    {
        StatusKind = kind;
        StatusMessage = message;
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _operation?.Cancel();

    protected async Task RunOperationAsync<T>(
        string operation, string cancelledMessage,
        Func<OperationProgress, string> formatProgress,
        Func<OperationContext, Task<Result<T>>> run,
        Func<T, string> formatResult,
        IKeyMaterialProvider? keys = null)
    {
        if (IsBusy || lifetime.IsCancellationRequested) return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _operation = cts;
        var progress = new ThrottledProgress(p =>
        {
            IsProgressIndeterminate = p.Fraction is null;
            ProgressValue = (p.Fraction ?? 0) * 100;
            StatusMessage = formatProgress(p);
        });
        var context = new OperationContext
        {
            CancellationToken = cts.Token,
            Progress = progress,
            Keys = keys ?? EmptyKeyMaterialProvider.Instance,
            Diagnostics = diagnostics ?? NullDiagnosticSink.Instance
        };

        try
        {
            IsBusy = true;
            ProgressValue = 0;
            IsProgressIndeterminate = true;
            SetStatus($"正在准备{operation}…");
            var result = await Task.Run(() => run(context), cts.Token);
            if (!result.IsSuccess)
            {
                var error = result.Error!;
                diagnostics?.Report(error);
                string source = string.IsNullOrEmpty(error.Source) ? string.Empty : $"\n{error.Source}";
                SetStatus($"{operation}失败 · {error.Message}{source}", DialogStatusKind.Danger);
                return;
            }

            ProgressValue = 100;
            SetStatus(formatResult(result.Value), DialogStatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            SetStatus(cancelledMessage, DialogStatusKind.Warning);
        }
        catch (Exception ex)
        {
            SetStatus($"{operation}失败 · {ex.Message}", DialogStatusKind.Danger);
            diagnostics?.Report(DiagnosticMessage.Error(DiagnosticCode.IoError, StatusMessage));
        }
        finally
        {
            progress.Complete();
            _operation = null;
            IsProgressIndeterminate = false;
            IsBusy = false;
        }
    }
}
