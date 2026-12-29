namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IApplicationService
{
    public void Init();
    public Task<bool> ChangeAutoStartAsync(bool autoStart, bool preferEarlyStartup, bool allowElevation);
    public Task<bool> CheckUpdate(bool toastIfNoUpdate);
}
