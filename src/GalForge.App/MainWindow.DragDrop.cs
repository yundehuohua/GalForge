using Avalonia.Input;
using Avalonia.Platform.Storage;
using GalForge.App.Services;

namespace GalForge.App;

public sealed partial class MainWindow
{
    private void OnDragEnter(object? sender, DragEventArgs e) => UpdateDrag(e);
    private void OnDragOver(object? sender, DragEventArgs e) => UpdateDrag(e);

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        ClearDragOverlay();
    }

    private void ClearDragOverlay()
    {
        Vm?.SetDragOverlay(null);
    }

    private static DropDecision EvaluateDrag(DragEventArgs e, int tab, bool busy)
    {
        // DragOver fires repeatedly. Use the OS-supplied item type, without touching the disk.
        var items = e.DataTransfer.TryGetFiles()?.ToArray() ?? [];
        var paths = items
            .Select(f => f.TryGetLocalPath())
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToArray();
        return DropPolicy.Evaluate(paths, tab, busy, items.All(static item => item is IStorageFile));
    }

    private static DragDropEffects EffectFor(DropActionKind kind) =>
        kind is DropActionKind.OpenRoot or DropActionKind.ImportStudioImages
            ? DragDropEffects.Copy
            : DragDropEffects.None;

    private void UpdateDrag(DragEventArgs e)
    {
        try
        {
            if (Vm is not { } vm)
            {
                e.DragEffects = DragDropEffects.None;
                e.Handled = true;
                return;
            }
            var decision = EvaluateDrag(e, vm.SelectedTabIndex, !vm.CanOpenRoot);
            if (decision.Kind == DropActionKind.None)
            {
                e.DragEffects = DragDropEffects.None;
                vm.SetDragOverlay(null);
                e.Handled = true;
                return;
            }

            vm.SetDragOverlay(decision);
            e.DragEffects = EffectFor(decision.Kind);
            e.Handled = true;
        }
        catch (Exception ex)
        {
            ClearDragOverlay();
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            Vm?.ReportError($"拖放识别失败: {ex.Message}", isWarning: true);
        }
    }

    private async void OnDropAsync(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (Vm is not { } vm)
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            DropDecision decision;
            try
            {
                decision = EvaluateDrag(e, vm.SelectedTabIndex, !vm.CanOpenRoot);
            }
            catch (Exception ex)
            {
                e.DragEffects = DragDropEffects.None;
                vm.ReportError($"读取拖放内容失败: {ex.Message}", isWarning: true);
                return;
            }

            // Set DragEffects synchronously BEFORE any await so Win32 never reports Move back to the source app.
            e.DragEffects = EffectFor(decision.Kind);
            vm.SetDragOverlay(null);
            if (decision.Kind == DropActionKind.None) return;

            await RunSafeAsync(() => vm.HandleDropDecisionAsync(decision), "拖放打开");
        }
        finally
        {
            ClearDragOverlay();
        }
    }
}
