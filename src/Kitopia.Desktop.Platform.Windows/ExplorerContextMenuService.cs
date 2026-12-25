using System.Diagnostics;
using Kitopia.Desktop.Features.Services;
using Kitopia.Feature.Localization;
using PluginCore;
using PluginCore.Notifications;
using Serilog;
using Windows.Management.Deployment;

namespace Kitopia.Desktop.Platform.Windows;

public class ExplorerContextMenuService(INotificationService notifications) : IExplorerContextMenuService
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<IExplorerContextMenuService>();

    public static string? FindCompanionLocalState()
    {
        var package = new PackageManager().FindPackagesForUser(string.Empty)
            .FirstOrDefault(x => x.Id.Name == "Maklith.KitopiaCompanion");
        return package is null ? null : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", package.Id.FamilyName, "LocalState");
    }

    public static void InstallCompanion() =>
        Process.Start(new ProcessStartInfo("ms-windows-store://pdp/?productid=9MV77XCQ37FP") { UseShellExecute = true });

    public Task<bool> RegisterAsync()
    {
        if (FindCompanionLocalState() is not null) return Task.FromResult(true);
        Logger.Warning("Kitopia伴侣程序未安装，无法注册右键菜单");
        _ = notifications.NotifyAsync(new NotificationMessage
        {
            Title = Lang.Get("lang.kitopia.notice"),
            Body = Lang.Get("lang.kitopia.install_kitopia_companion_to_use_explorer_context_menus"),
            Severity = NotificationSeverity.Warning,
            Duration = null,
            Actions =
            [
                new NotificationAction
                {
                    Label = Lang.Get("lang.kitopia.install_companion"),
                    IsPrimary = true,
                    Callback = InstallCompanion
                }
            ]
        });
        return Task.FromResult(false);
    }

    public Task<bool> UnregisterAsync()
    {
        return Task.FromResult(false);
    }
}
