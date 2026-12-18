using Avalonia.Controls;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IToastConfirmationService
{
    Task<bool> ConfirmAsync(Window owner, string header, string text, string confirm, string cancel,
        CancellationToken cancellationToken = default);
}
