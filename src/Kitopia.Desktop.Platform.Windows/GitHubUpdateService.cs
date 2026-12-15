using System.Runtime.InteropServices;
using Avalonia.Controls.Notifications;
using Microsoft.Extensions.DependencyInjection;
using NuGet.Versioning;
using Serilog;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Downloads;
using Kitopia.Feature.Localization;
using PluginCore;

namespace Kitopia.Desktop.Platform.Windows;

public class GitHubUpdateService(HttpClient? httpClient = null, DownloadManager? manager = null)
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<GitHubUpdateService>();
    private readonly HttpClient _client = httpClient ?? PluginNetworkService.HttpClient;
    private DownloadManager Manager => manager ?? DesktopDownloads.Manager;

    public async Task<(bool succeeded, ArtifactManifest? update)> CheckForUpdatesAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rid = GetRuntimeIdentifier(RuntimeInformation.ProcessArchitecture);
            var allowPrerelease = ConfigManger.Config?.allowPrereleaseUpdates == true;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{ConfigManger.ApiUrl}/api/v1/download/client/latest?rid={rid}&allowPrerelease={(allowPrerelease ? "true" : "false")}");
            var manifest = await Manager.GetManifestAsync(_client, request, "client", cancellationToken);
            if (manifest is null) return (true, null);

            var version = manifest.Version;
            if (version.StartsWith('v') || version.StartsWith('V')) version = version[1..];
            if (version != version.Trim() || !NuGetVersion.TryParse(version, out var latest) ||
                manifest.RuntimeIdentifier != rid || manifest.FileName != $"Kitopia{version}_{rid}_Installer.exe" ||
                manifest.Channel != (latest.IsPrerelease ? "prerelease" : "stable") ||
                latest.IsPrerelease && !allowPrerelease)
                throw new InvalidDataException(Lang.Get("lang.kitopia.cannot_check_for_updates_invalid_release_version"));

            if (!NuGetVersion.TryParse(ServiceManager.Version, out var current))
                throw new InvalidDataException(Lang.Get("lang.kitopia.cannot_check_for_updates_invalid_current_version"));

            return (true, VersionComparer.VersionRelease.Compare(latest, current) > 0 ? manifest : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Error checking for updates");
            _ = ServiceManager.Services.GetRequiredService<IToastService>().Show(Lang.Get("lang.kitopia.update"),
                Lang.Format("lang.kitopia.messages.update_check_failed_value", ex.Message), NotificationType.Error);
            return (false, null);
        }
    }

    internal static string GetRuntimeIdentifier(Architecture architecture) => architecture switch
    {
        Architecture.X86 => "win-x86",
        Architecture.X64 => "win-x64",
        Architecture.Arm64 => "win-arm64",
        _ => throw new PlatformNotSupportedException($"Unsupported update architecture: {architecture}")
    };

    internal async Task DownloadAndLaunchAsync(ArtifactManifest update, IDesktopShell shell, string arguments,
        Action<long, long?>? reportProgress, CancellationToken cancellationToken = default)
    {
        var directory = Directory.CreateDirectory(Path.Combine(KitopiaPaths.TempDirectory, $"update-{Guid.NewGuid():N}"));
        var path = Path.Combine(directory.FullName, update.FileName);
        try
        {
            await Manager.DownloadAsync(_client, update, path, reportProgress, cancellationToken);
            // Keep the verified file open without write/delete sharing until ShellExecuteEx returns.
            await using var installer = await Manager.OpenVerifiedAsync(path, update, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            shell.Open(installer.Name, arguments);
        }
        catch
        {
            directory.Delete(true);
            throw;
        }
    }
}
