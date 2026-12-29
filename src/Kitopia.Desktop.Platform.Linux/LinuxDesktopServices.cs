using Kitopia.Desktop.Abstractions;
using Kitopia.Desktop.Abstractions.FileSystem;
using Kitopia.Desktop.Abstractions.Shell;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Platform.Linux;

public static class LinuxDesktopServices
{
    public static IServiceCollection AddLinuxDesktopServices(this IServiceCollection services)
    {
        services.AddTransient<IClipboardService, ClipboardLinux>();
        services.AddSingleton<IDesktopPlatformInfo, LinuxDesktopPlatformInfo>();
        services.AddSingleton<IDesktopShell, LinuxDesktopShell>();
        services.AddTransient<IFileLockService, LinuxFileLockService>();
        return services;
    }
}
