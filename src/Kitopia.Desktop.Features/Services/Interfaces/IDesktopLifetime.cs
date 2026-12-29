namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IDesktopLifetime
{
    CancellationToken Stopping { get; }
    Task ExitAsync(int exitCode = 0);
    Task RestartAsync();
}
