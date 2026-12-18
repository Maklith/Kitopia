namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IProcessPicker
{
    Task<string?> PickProcessAsync(
        string title,
        object? owner = null,
        CancellationToken cancellationToken = default);
}
