namespace GalForge.App.Services;

public interface IUserInteractionService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText, CancellationToken cancellationToken = default);
}
