using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using PluginCore.Notifications;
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

public sealed record ReleaseNotesOverride(
    string Version,
    string Language,
    string ReleaseNotes,
    DateTimeOffset UpdatedAt);

public class GitHubUpdateService(HttpClient? httpClient = null, DownloadManager? manager = null,
    INotificationService? notifications = null)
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
            _ = notifications?.NotifyAsync(Lang.Get("lang.kitopia.update"),
                Lang.Format("lang.kitopia.messages.update_check_failed_value", ex.Message), PluginCore.Notifications.NotificationSeverity.Error);
            return (false, null);
        }
    }

    internal async Task<ReleaseNotesOverride?> GetReleaseNotesOverrideAsync(
        string version,
        string language,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var url = $"{ConfigManger.ApiUrl}/api/v1/download/client/release-notes" +
                      $"?version={Uri.EscapeDataString(version.TrimStart('v', 'V'))}" +
                      $"&lang={Uri.EscapeDataString(language.Trim())}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _client.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound || !response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("flag", out var flag) || flag.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("releaseNotes", out var notesElement) || notesElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var releaseNotes = notesElement.GetString();
            if (string.IsNullOrWhiteSpace(releaseNotes))
            {
                return null;
            }

            var resolvedVersion = data.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? version
                : version;
            var resolvedLanguage = data.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String
                ? l.GetString() ?? string.Empty
                : string.Empty;
            var updatedAt = data.TryGetProperty("updatedAt", out var u) && u.ValueKind == JsonValueKind.String &&
                            DateTimeOffset.TryParse(u.GetString(), out var parsed)
                ? parsed
                : default;
            return new ReleaseNotesOverride(resolvedVersion, resolvedLanguage, releaseNotes, updatedAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to fetch optional release notes override for {Version} ({Language}).",
                version, language);
            return null;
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
            shell.LaunchExecutable(installer.Name, arguments);
        }
        catch
        {
            try { directory.Delete(true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(error, "Failed to clean up the update directory {Directory}", directory.FullName);
            }
            throw;
        }
    }
}
