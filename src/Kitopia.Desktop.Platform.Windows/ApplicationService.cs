using System.Globalization;
using Kitopia.Feature.Localization;
using Avalonia.Controls.Notifications;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Feature.DeviceCommunication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using PluginCore;
using Serilog;

namespace Kitopia.Desktop.Platform.Windows;

public partial class ApplicationService : IApplicationService {
    private static readonly ILogger Logger = LogManager.Logger.ForContext<ApplicationService>();

    public void Init() {
        InitUrlProtocol();
    }

    public async Task RestartAsync() {
        ConfigManger.Save();
        ServiceManager.Services.GetService<IDesktopShell>()!.Open(
            ResolveExecutablePath(), "", AppDomain.CurrentDomain.BaseDirectory);
        await ExitAsync().ConfigureAwait(false);
    }

    public async Task StopAsync() {
        await ExitAsync().ConfigureAwait(false);
    }

    public async Task ExitAsync(int exitCode = 0) {
        ConfigManger.Save();
        ServiceManager.Services.GetService<ISelectionTranslationService>()?.Stop();
        if (ServiceManager.Services.GetService<IMcpServer>() is IAsyncDisposable mcp)
            await mcp.DisposeAsync().ConfigureAwait(false);
        var startupMessageBroker = ServiceManager.Services.GetService<IStartupMessageBroker>();
        if (startupMessageBroker is not null) {
            await startupMessageBroker.StopAsync().ConfigureAwait(false);
        }
        var deviceCommunication = ServiceManager.Services.GetService<IDeviceCommunicationRuntime>();
        if (deviceCommunication is not null) {
            await deviceCommunication.StopAsync().ConfigureAwait(false);
        }

        Logger.Information("程序退出");
        LogManager.Logger.Dispose();
        ServiceManager.Services.GetService<IToastService>()!.Unregister();
        Environment.Exit(exitCode);
    }

    public void InitUrlProtocol() {
        var protocolName = "kitopiaurl";

        try {
            // 创建或打开HKEY_CLASSES_ROOT下的URL Protocol键
            using (var key = Registry.CurrentUser.CreateSubKey("Software\\Classes\\" + protocolName)) {
                // 设置默认值为描述你的协议的字符串
                key.SetValue(null, "URL: Kitopia");
                key.SetValue("URL Protocol", "");

                // 创建一个子键用于处理打开协议的操作
                using (var commandKey = key.CreateSubKey("shell\\open\\command")) {
                    // 设置默认值为你的应用程序可执行文件的路径，包括 "%1" 用于参数
                    var appPath = $"\"{ResolveExecutablePath()}\" \"%1\"";
                    commandKey.SetValue(null, appPath);
                    commandKey.Flush();
                }

                key.Flush();
            }

            Logger.Debug("定义URL Protocol成功");
        }
        catch (Exception ex) {
            Logger.Error(ex, "定义URL Protocol失败");
        }
    }

    public async Task<bool> CheckUpdate(bool toastIfNoUpdate) {
        bool continueUpdate = true;
        var updates = ServiceManager.Services.GetRequiredService<GitHubUpdateService>();
        var (succeeded, update) = await updates.CheckForUpdatesAsync();
        if (update is not null) {
            var latestVersion = update.Version;
            Logger.Information("发现新版本:{Version}", latestVersion);
            var releaseNotes = await TranslateReleaseNotesAsync(update.ReleaseNotes);
            var dialog = new DialogContent {
                Title = Lang.Format("lang.kitopia.messages.kitopia_update_new_version_value", latestVersion),
                Content = Lang.Format("lang.kitopia.messages.new_version_value_is_available_download_now_release_notes_value", latestVersion, releaseNotes ?? Lang.Get("lang.kitopia.no_release_notes")),
                PrimaryButtonText = Lang.Get("lang.kitopia.download_and_update"),
                SecondaryButtonText = Lang.Get("lang.kitopia.cancel"),
                PrimaryAction = async void () => {
                    IToastProgressHandle? progressToast = null;
                    try {
                        var toastService = ServiceManager.Services.GetService<IToastService>()!;
                        progressToast = toastService.ShowProgress("更新", "开始下载更新...", NotificationType.Information);
                        var lastProgress = -1;
                        var installerArguments = ConfigManger.Config.createShortcutsOnUpdate
                            ? "--silent"
                            : "--silent --no-shortcuts";
                        await updates.DownloadAndLaunchAsync(update, ServiceManager.Services.GetRequiredService<IDesktopShell>(),
                            installerArguments, (downloaded, _) => {
                                var progress = (int)((double)downloaded / update.FileSize * 100);
                                if (progress <= lastProgress) return;
                                lastProgress = progress;
                                progressToast.Update(progress, Lang.Format("lang.kitopia.messages.download_progress_value", progress));
                            });
                        progressToast.Complete("下载完成，正在启动安装程序...");
                        await Task.Delay(2000);
                        await ExitAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) {
                        Logger.Error(ex, "更新失败");
                        if (progressToast is not null) {
                            progressToast.Fail(Lang.Format("lang.kitopia.messages.download_failed_value", ex.Message), "更新失败");
                        }
                        else {
                            _ =ServiceManager.Services.GetService<IToastService>()!
                                .Show(Lang.Get("lang.kitopia.update_failed"), Lang.Format("lang.kitopia.messages.download_failed_value", ex.Message), NotificationType.Error);
                        }
                    }
                },
                CloseAction = () => { continueUpdate = false; },
                SecondaryAction = () => { continueUpdate = false; }
            };
            await ServiceManager.Services.GetService<IToastService>()!.Show(dialog.ToToastRequest());
        }
        else {
            if (succeeded && toastIfNoUpdate) {
                var toastService = ServiceManager.Services.GetService<IToastService>()!;
                await toastService.Show(Lang.Get("lang.kitopia.update"), Lang.Get("lang.kitopia.no_updates"));
            }
        }

        return continueUpdate;
    }

    internal static async Task<string?> TranslateReleaseNotesAsync(
        string? releaseNotes,
        ITranslationService? translationService = null,
        string? configuredLanguage = null,
        CultureInfo? fallbackCulture = null)
    {
        if (string.IsNullOrWhiteSpace(releaseNotes))
        {
            return releaseNotes;
        }

        translationService ??= ServiceManager.Services?.GetService<ITranslationService>();
        if (translationService is null)
        {
            return releaseNotes;
        }

        try
        {
            var targetLanguage = GetTranslationTargetLanguage(configuredLanguage, fallbackCulture);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var translated = await translationService.TranslateAsync(
                releaseNotes,
                TranslationSourceLanguage.Auto,
                targetLanguage,
                cts.Token).ConfigureAwait(false);

            return string.IsNullOrWhiteSpace(translated) ? releaseNotes : translated;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to translate release notes to current language.");
            return releaseNotes;
        }
    }

    internal static Task<string?> TranslateReleaseNotesAsync(
        string? releaseNotes,
        ITranslationService? translationService,
        CultureInfo fallbackCulture)
        => TranslateReleaseNotesAsync(releaseNotes, translationService, null, fallbackCulture);

    internal static TranslationTargetLanguage GetTranslationTargetLanguage(
        string? configuredLanguage = null,
        CultureInfo? fallbackCulture = null)
        => TranslationLanguageResolver.ResolveTargetLanguageOrDefault(configuredLanguage, fallbackCulture);

    internal static TranslationTargetLanguage GetTranslationTargetLanguage(CultureInfo culture)
        => TranslationLanguageResolver.TryMapCulture(culture, out var language)
            ? language
            : TranslationTargetLanguage.SimplifiedChinese;

    private static string ResolveExecutablePath() {
        return string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Kitopia.Desktop.exe")
            : Environment.ProcessPath;
    }
}
