using Avalonia.Controls;
using GalForge.App.Dialogs;
using GalForge.App.Services;

namespace GalForge.App.Interaction;

internal sealed class WindowInteractionService(Window owner) : IUserInteractionService
{
    public async Task<bool> ConfirmAsync(string title, string message, string confirmText, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        if (!owner.IsVisible) return false;

        bool destructive = confirmText.Contains("删除", StringComparison.Ordinal) ||
                           confirmText.Contains("清空", StringComparison.Ordinal) ||
                           confirmText.Contains("放弃", StringComparison.Ordinal) ||
                           confirmText.Contains("覆盖", StringComparison.Ordinal) ||
                           confirmText.Contains("替换", StringComparison.Ordinal);

        var dialog = new ConfirmDialog(title, message, confirmText, destructive);
        using var reg = cancellationToken.Register(() =>
        {
            try { dialog.Close(false); } catch { }
        });
        return await dialog.ShowDialog<bool>(owner);
    }
}
