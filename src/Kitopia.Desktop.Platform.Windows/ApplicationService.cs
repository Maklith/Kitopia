using System.Globalization;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Updates;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.UI.Updates;
using Microsoft.Win32;
using PluginCore;
using PluginCore.Notifications;
using Serilog;

namespace Kitopia.Desktop.Platform.Windows;

public partial class ApplicationService : IApplicationService {
    private static readonly ILogger Logger = LogManager.Logger.ForContext<ApplicationService>();
    private readonly Func<ReleaseNotesDialogViewModel, Task<bool>> _updateDialogPresenter;

    private readonly GitHubUpdateService _updates;
    private readonly INotificationService _notifications;
    private readonly IDesktopShell _shell;
    private readonly IDesktopLifetime _lifetime;
    private readonly ReleaseNotesStore? _releaseNotesStore;

    public ApplicationService(GitHubUpdateService updates, INotificationService notifications,
        IDesktopShell shell, IDesktopLifetime lifetime, ReleaseNotesStore? releaseNotesStore = null,
        Func<ReleaseNotesDialogViewModel, Task<bool>>? updateDialogPresenter = null) {
        _updates = updates;
        _notifications = notifications;
        _shell = shell;
        _lifetime = lifetime;
        _releaseNotesStore = releaseNotesStore;
        _updateDialogPresenter = updateDialogPresenter ?? ReleaseNotesDialog.ShowOnMainWindowAsync;
    }

    public void Init() {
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
        var notifications = _notifications;
        var stopping = _lifetime.Stopping;
        var (succeeded, update) = await _updates.CheckForUpdatesAsync(stopping);
        if (update is null) {
            if (succeeded && toastIfNoUpdate)
                await notifications.NotifyAsync(Lang.Get("lang.kitopia.update"), Lang.Get("lang.kitopia.no_updates"));
            return true;
        }

        Logger.Information("发现新版本:{Version}", update.Version);
        var config = ConfigManger.Config;
        var silent = config.allowSilentUpdates && !toastIfNoUpdate;
        var currentLanguageTag = string.IsNullOrWhiteSpace(config.language)
            ? Lang.Current.Culture.Name
            : config.language.Trim();
        var notesOverride = await _updates.GetReleaseNotesOverrideAsync(
            update.Version,
            string.IsNullOrWhiteSpace(currentLanguageTag) ? "en-US" : currentLanguageTag, stopping);
        var overrideMatchesLanguage = notesOverride is not null &&
                                      OverrideMatchesTargetLanguage(notesOverride.Language, config.language);
        var effectiveOverride = overrideMatchesLanguage ? notesOverride : null;
        var baseOriginalNotes = effectiveOverride?.ReleaseNotes ?? update.ReleaseNotes;
        ReleaseNotesDialogViewModel? dialogViewModel = null;
        using var translationCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        if (!silent) {
            var offerSilent = !config.allowSilentUpdates;
            var decisionTcs = new TaskCompletionSource<UpdatePromptChoice>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = stopping.Register(() => decisionTcs.TrySetResult(UpdatePromptChoice.Cancel));
            var dialogOpened = 0;
            var title = Lang.Format("lang.kitopia.messages.kitopia_update_new_version_value", update.Version);
            dialogViewModel = new ReleaseNotesDialogViewModel(
                title,
                update.Version,
                baseOriginalNotes,
                originalMarkdown: effectiveOverride is not null ? update.ReleaseNotes : null,
                publishedAt: update.PublishedAt,
                showUpdateActions: true,
                offerSilentUpdate: offerSilent,
                onChoice: selected => decisionTcs.TrySetResult(selected));
            if (effectiveOverride is null) {
                _ = dialogViewModel.StartTranslationAsync(cancellationToken: translationCts.Token);
            }

            var actions = new List<NotificationAction> {
                new() {
                    Label = Lang.Get("lang.kitopia.download_and_update"),
                    IsPrimary = true,
                    Callback = () => decisionTcs.TrySetResult(UpdatePromptChoice.InstallOnce)
                },
                new() {
                    Label = Lang.Get("lang.kitopia.cancel"),
                    Callback = () => decisionTcs.TrySetResult(UpdatePromptChoice.Cancel)
                }
            };
            if (offerSilent) {
                actions.Add(new NotificationAction {
                    Label = Lang.Get("lang.kitopia.allow_silent_updates"),
                    Callback = () => decisionTcs.TrySetResult(UpdatePromptChoice.AllowSilent)
                });
            }

            var request = new NotificationMessage {
                Title = title,
                Body = Lang.Format(
                    offerSilent ? "lang.kitopia.silent_update_toast" : "lang.kitopia.messages.new_version_toast_value",
                    update.Version),
                Severity = NotificationSeverity.Info,
                Duration = null,
                Actions = actions,
                IsDismissible = false,
                DismissOnClick = true,
                OnClick = () => {
                    if (Interlocked.Exchange(ref dialogOpened, 1) == 1) return;
                    _ = OpenUpdateDialogAsync(dialogViewModel, decisionTcs, _updateDialogPresenter);
                }
            };

            var showToastTask = notifications.NotifyAsync(request);
            var completed = await Task.WhenAny(decisionTcs.Task, showToastTask);
            UpdatePromptChoice choice;
            if (completed == decisionTcs.Task || Volatile.Read(ref dialogOpened) == 1) {
                choice = await decisionTcs.Task;
                if (completed == decisionTcs.Task && Volatile.Read(ref dialogOpened) == 1) {
                    dialogViewModel.Close();
                }
            }
            else {
                choice = UpdatePromptChoice.None;
                decisionTcs.TrySetResult(choice);
            }

            if (choice == UpdatePromptChoice.Cancel) {
                translationCts.Cancel();
                return false;
            }

            if (choice == UpdatePromptChoice.AllowSilent) {
                if (!config.allowSilentUpdates) {
                    config.allowSilentUpdates = true;
                    try {
                        ConfigManger.Save(config.Name);
                    }
                    catch (Exception ex) {
                        config.allowSilentUpdates = false;
                        Logger.Error(ex, "保存静默更新设置失败");
                        translationCts.Cancel();
                        return true;
                    }
                    config.OnConfigChanged(this, nameof(config.allowSilentUpdates), true);
                }
                silent = true;
            }
            else if (choice != UpdatePromptChoice.InstallOnce) {
                translationCts.Cancel();
                return true;
            }
        }

        INotificationProgress? progressToast = null;
        try {
            if (!silent)
                progressToast = notifications.StartProgress(Lang.Get("lang.kitopia.update"),
                    Lang.Get("lang.kitopia.update_download_started"), NotificationSeverity.Info);
            var lastProgress = -1;
            var installerArguments = config.createShortcutsOnUpdate ? "--silent" : "--silent --no-shortcuts";
            await _updates.DownloadAndLaunchAsync(update, _shell,
                installerArguments, progressToast is null ? null : (downloaded, _) => {
                    var progress = (int)((double)downloaded / update.FileSize * 100);
                    if (progress <= lastProgress) return;
                    lastProgress = progress;
                    progressToast.Report(progress, Lang.Format("lang.kitopia.messages.download_progress_value", progress));
                }, stopping);
            var displayNotes = dialogViewModel is not null && dialogViewModel.HasDisplayableOriginalNotes
                ? dialogViewModel.BestAvailableMarkdown
                : baseOriginalNotes;
            try {
                _releaseNotesStore?.SavePending(update.Version, displayNotes, update.ReleaseNotes, update.PublishedAt,
                    wasSilentUpdate: silent);
                translationCts.Cancel();
                if (progressToast is not null) {
                    progressToast.Complete(Lang.Get("lang.kitopia.update_launching_installer"));
                    await Task.Delay(2000, stopping);
                }
            }
            finally {
                await _lifetime.ExitAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
            return false;
        }
        catch (Exception ex) {
            translationCts.Cancel();
            Logger.Error(ex, "更新失败");
            var title = Lang.Get("lang.kitopia.update_failed");
            var message = Lang.Format("lang.kitopia.messages.download_failed_value", ex.Message);
            if (progressToast is not null) progressToast.Fail(message, title);
            else _ = notifications.NotifyAsync(title, message, NotificationSeverity.Error);
        }
        return true;
    }

    private static bool OverrideMatchesTargetLanguage(string overrideLanguage, string? configuredLanguage) {
        if (string.IsNullOrWhiteSpace(overrideLanguage))
            return false;

        try {
            var overrideCulture = CultureInfo.GetCultureInfo(overrideLanguage);
            return TranslationLanguageResolver.TryMapCulture(overrideCulture, out var overrideTarget) &&
                   TranslationLanguageResolver.TryResolveCurrentLanguage(configuredLanguage, Lang.Current.Culture,
                       out var desiredTarget) &&
                   overrideTarget == desiredTarget;
        }
        catch (CultureNotFoundException) {
            return false;
        }
    }

    private static async Task OpenUpdateDialogAsync(
        ReleaseNotesDialogViewModel viewModel,
        TaskCompletionSource<UpdatePromptChoice> decisionTcs,
        Func<ReleaseNotesDialogViewModel, Task<bool>> presenter) {
        try {
            await presenter(viewModel);
        }
        catch (Exception ex) {
            Logger.Warning(ex, "Failed to show update release notes dialog.");
        }
        finally {
            decisionTcs.TrySetResult(UpdatePromptChoice.None);
        }
    }

    internal static Task<string?> TranslateReleaseNotesAsync(
        string? releaseNotes,
        ITranslationService? translationService = null,
        string? configuredLanguage = null,
        CultureInfo? fallbackCulture = null)
        => ReleaseNotesDialogViewModel.TranslateMarkdownAsync(
            releaseNotes, translationService, configuredLanguage, fallbackCulture);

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
