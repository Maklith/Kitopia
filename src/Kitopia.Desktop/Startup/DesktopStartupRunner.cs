using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Account;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Services.Updates;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Features.UI.Updates;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.ViewModel.Windows;
using Kitopia.Feature.DeviceCommunication;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;
using Serilog;
using SharedMessageAppService = Kitopia.Feature.DeviceCommunication.Application.IMessageAppService;

namespace Kitopia.Desktop.Startup;

internal sealed class DesktopStartupRunner
{
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;
    private readonly IDesktopLifetime _lifetime;
    private readonly object _pendingHotKeyIssuesGate = new();
    private readonly HashSet<string> _pendingHotKeyIssueUuids = new(StringComparer.Ordinal);
    private int _hotKeyFlushScheduled;
    private int _firstRunCompleted;
    private int _startupHotKeySummaryCompleted;

    public DesktopStartupRunner(IServiceProvider services, ILogger logger, IDesktopLifetime lifetime)
    {
        _services = services;
        _logger = logger;
        _lifetime = lifetime;
    }

    private IServiceProvider services => _services;
    private ILogger logger => _logger;

    public async Task RunAsync(string[] args)
    {
        try
        {
            logger.Information("启动");
            InitializeCoreInfrastructure();
            var isFirstRunSetupPending = ConfigManger.IsFirstRunSetupPending;
            await InitializeDesktopIntegrationsAsync(isFirstRunSetupPending);
            await InitializePluginsAndScenariosAsync();
            _lifetime.Stopping.ThrowIfCancellationRequested();
            await InitializeRuntimeServicesAsync(isFirstRunSetupPending);
            _lifetime.Stopping.ThrowIfCancellationRequested();
            MqttManager.PluginsReady.TrySetResult();
            await DispatchStartupRequestAsync(args);
        }
        catch (OperationCanceledException) when (_lifetime.Stopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.Fatal(exception, "启动失败");
            MqttManager.PluginsReady.TrySetCanceled();
            await _lifetime.ExitAsync(1);
        }
    }

    public async Task CompleteFirstRunSetupAsync(bool showConflictSummary)
    {
        if (Interlocked.CompareExchange(ref _firstRunCompleted, 1, 0) != 0)
            return;

        var previous = ConfigManger.Config.hasCompletedFirstRunSetup;
        try
        {
            ConfigManger.Config.hasCompletedFirstRunSetup = true;
            await ConfigManger.SaveAsync("KitopiaConfig");
        }
        catch (Exception exception)
        {
            ConfigManger.Config.hasCompletedFirstRunSetup = previous;
            Interlocked.Exchange(ref _firstRunCompleted, 0);
            logger.Error(exception, "保存首次使用完成状态失败");
            return;
        }

        services.GetRequiredService<INavigationService>().Navigate("home");
        ActivateHotKeysAndHooks(showConflictSummary);
        _ = ApplyDeferredSystemIntegrationsAsync();
        _ = InitializeSearchIndexAsync();
    }

    private void ActivateHotKeysAndHooks(bool showConflictSummary)
    {
        if (services.GetService<IHotKetImpl>() is not { } hotKeys) return;
        hotKeys.StartHook();
#if WINDOWS
        Dispatcher.UIThread.Post(() =>
            services.GetService<ISelectionTranslationService>()?.Start());
#endif
        var conflicts = hotKeys.ActivateDeferred();
        Interlocked.Exchange(ref _startupHotKeySummaryCompleted, 1);
        if (conflicts.Count == 0 || !showConflictSummary)
            return;

        ShowHotKeyIssuesSummary(conflicts);
    }

    internal void ShowHotKeyIssuesSummary(IReadOnlyList<HotKeyModel> issues)
    {
        if (issues.Count == 0)
            return;

        var hotKeys = services.GetRequiredService<IHotKetImpl>();
        var notifications = services.GetService<INotificationService>();
        if (notifications is null)
            return;

        var separator = Lang.Get("lang.kitopia.hotkey_list_separator");
        var names = string.Join(separator, issues.Select(model => Converter.HotKeySignNameToStringCtr.FormatFriendlyName(model.SignName)));
        var isSingle = issues.Count == 1;
        var singleUuid = issues[0].UUID;
        var singleReason = isSingle
            ? HotKeyDisplay.FailureReason(hotKeys.GetStatus(singleUuid), hotKeys, Converter.HotKeySignNameToStringCtr.FormatFriendlyName)
            : string.Empty;
        var actions = new List<NotificationAction>
        {
            new()
            {
                Label = isSingle
                    ? Lang.Get("lang.kitopia.set_again")
                    : Lang.Get("lang.kitopia.onboarding.open_hotkey_manager"),
                IsPrimary = true,
                Callback = () =>
                {
                    var navigation = services.GetRequiredService<INavigationService>();
                    navigation.Open("window/main");
                    navigation.Navigate("hotkey");
                    if (isSingle)
                    {
                        hotKeys.RequestUserModify(singleUuid, string.IsNullOrEmpty(singleReason) ? null : singleReason);
                    }
                }
            }
        };
        if (isSingle)
        {
            actions.Add(new NotificationAction
            {
                Label = Lang.Get("lang.kitopia.onboarding.open_hotkey_manager"),
                Callback = () =>
                {
                    var navigation = services.GetRequiredService<INavigationService>();
                    navigation.Open("window/main");
                    navigation.Navigate("hotkey");
                }
            });
        }
        else
        {
            actions.Add(new NotificationAction
            {
                Label = Lang.Get("lang.kitopia.close"),
                Callback = () => { }
            });
        }

        var singleBody = string.IsNullOrEmpty(singleReason)
            ? Lang.Get("lang.kitopia.onboarding.hotkey_single_conflict_body")
            : $"{singleReason}\n{Lang.Get("lang.kitopia.onboarding.hotkey_single_conflict_body")}";

        _ = notifications.NotifyAsync(new NotificationMessage
        {
            Title = isSingle
                ? Lang.Format("lang.kitopia.messages.unable_to_set_hotkey_value", names)
                : Lang.Format("lang.kitopia.onboarding.hotkey_conflicts_summary_title_value", issues.Count),
            Body = isSingle
                ? singleBody
                : Lang.Format("lang.kitopia.onboarding.hotkey_conflicts_summary_body", issues.Count, names),
            Severity = NotificationSeverity.Warning,
            Duration = null,
            Actions = actions
        });
    }

    internal void RegisterHotKeyIssueListener()
    {
        if (WeakReferenceMessenger.Default.IsRegistered<HotKeyChanged>(this))
            return;

        WeakReferenceMessenger.Default.Register<HotKeyChanged>(this, static (recipient, message) =>
        {
            var runner = (DesktopStartupRunner)recipient;
            if (Volatile.Read(ref runner._startupHotKeySummaryCompleted) == 0 ||
                message.Kind != HotKeyChangeKind.Added)
                return;

            var hotKeys = runner._services.GetRequiredService<IHotKetImpl>();
            if (!hotKeys.GetStatus(message.Uuid).NeedsAttention)
                return;

            lock (runner._pendingHotKeyIssuesGate)
                runner._pendingHotKeyIssueUuids.Add(message.Uuid);

            if (Interlocked.CompareExchange(ref runner._hotKeyFlushScheduled, 1, 0) == 0)
                Dispatcher.UIThread.Post(runner.FlushPendingHotKeyIssues, DispatcherPriority.Background);
        });
    }

    private void FlushPendingHotKeyIssues()
    {
        string[] uuids;
        lock (_pendingHotKeyIssuesGate)
        {
            Interlocked.Exchange(ref _hotKeyFlushScheduled, 0);
            if (_pendingHotKeyIssueUuids.Count == 0)
                return;
            uuids = _pendingHotKeyIssueUuids.ToArray();
            _pendingHotKeyIssueUuids.Clear();
        }

        var hotKeys = _services.GetRequiredService<IHotKetImpl>();
        var issues = uuids
            .Where(uuid => hotKeys.GetStatus(uuid).NeedsAttention)
            .Select(hotKeys.GetByUuid)
            .OfType<HotKeyModel>()
            .ToArray();
        ShowHotKeyIssuesSummary(issues);
    }

    private async Task ApplyDeferredSystemIntegrationsAsync()
    {
        if (services.GetService<IApplicationService>() is { } appService)
        {
            try
            {
                if (!await appService.ChangeAutoStartAsync(
                        ConfigManger.Config.autoStart,
                        ConfigManger.Config.preferEarlyStartup,
                        allowElevation: false))
                {
                    _ = services.GetRequiredService<INotificationService>()
                        .NotifyAsync(Lang.Get("lang.kitopia.start_at_login"), Lang.Get("lang.kitopia.startup_setting_repair_required"), NotificationSeverity.Warning);
                }
            }
            catch (Exception exception)
            {
                logger.Warning(exception, "应用开机自启设置失败");
            }
        }
    }

    private void InitializeCoreInfrastructure()
    {
        CleanupExpiredLogFiles();
        services.GetRequiredService<INotificationLifecycle>().Initialize();

        if (services.GetService<IHotKetImpl>() is { } hotKeys)
        {
            hotKeys.Init();
            RegisterHotKeyIssueListener();
            logger.Debug("注册热键管理器完成");
        }
        ConfigManger.Init();
        logger.Information("配置文件初始化完成");
        _ = InitializeAccountAsync();
    }

    private async Task InitializeDesktopIntegrationsAsync(bool isFirstRunSetupPending)
    {
        PluginOverall.InitializeContextMenu(
            services.GetService<IActionRegistry>(),
            services.GetService<IExplorerContextMenuConfiger>());
        if (!isFirstRunSetupPending)
        {
            services.GetService<IHotKetImpl>()?.StartHook();
#if WINDOWS
            await Dispatcher.UIThread.InvokeAsync(() =>
                services.GetService<ISelectionTranslationService>()?.Start());
#endif
            await ApplyDeferredSystemIntegrationsAsync();
        }

        ApplyThemeConfiguration();
        logger.Information("主题初始化完成");
    }

    private async Task InitializePluginsAndScenariosAsync()
    {
        await PluginManager.InitAsync(services, _lifetime.Stopping);
        _lifetime.Stopping.ThrowIfCancellationRequested();
        logger.Information("插件管理器初始化完成");
        CustomScenarioManger.Init();
        if (McpAccess.Enabled) await services.GetRequiredService<IMcpServer>().RestartAsync();
        logger.Information("场景管理器初始化完成");
    }

    internal async Task DispatchStartupRequestAsync(string[] args)
    {
        try
        {
            await MqttManager.ProcessLocalArgs(args, services);
        }
        catch (Exception error)
        {
            // Arguments can contain OAuth credentials and file paths. Do not log the command line.
            logger.Warning(error, "Could not handle the startup request; the desktop remains available.");
        }
    }

    private async Task InitializeRuntimeServicesAsync(bool isFirstRunSetupPending)
    {
        services.GetService<SharedMessageAppService>();
        var communication = services.GetRequiredService<IDeviceCommunicationRuntime>();
        try { await communication.StartAsync(_lifetime.Stopping); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.Warning(error, "Device communication is unavailable; continuing desktop startup.");
        }

        var appService = services.GetService<IApplicationService>();
        appService?.Init();
        if (appService is not null) _ = RunPeriodicUpdateChecksAsync(appService);

        if (isFirstRunSetupPending)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var navigation = services.GetRequiredService<INavigationService>();
                navigation.Navigate("onboarding");
                navigation.Open("window/main");
            });
            return;
        }

        Interlocked.Exchange(ref _startupHotKeySummaryCompleted, 1);
        if (services.GetService<IHotKetImpl>() is { } hotKeys)
            ShowHotKeyIssuesSummary(hotKeys.GetAttentionHotKeys());

        _ = ShowPendingReleaseNotesIfUpdatedAsync();
        _ = InitializeSearchIndexAsync();
    }

    private void ApplyThemeConfiguration()
    {
        var themeChange = services.GetRequiredService<IThemeChange>();
        switch (ConfigManger.Config.themeChoice)
        {
            case ThemeEnum.跟随系统:
                themeChange.followSys(true);
                break;
            case ThemeEnum.深色:
                themeChange.followSys(false);
                themeChange.changeTo("theme_dark");
                break;
            case ThemeEnum.浅色:
                themeChange.followSys(false);
                themeChange.changeTo("theme_light");
                break;
        }

        themeChange.SetAccentColor(ConfigManger.Config.followSystemAccentColor, ConfigManger.Config.accentColor);
    }

    internal async Task ShowPendingReleaseNotesIfUpdatedAsync()
    {
        try
        {
            var store = services.GetRequiredService<ReleaseNotesStore>();
            var notes = store.PromotePendingForCurrentVersion(ServiceManager.Version);
            if (notes is null)
            {
                return;
            }

            Window? silentOwner = null;
            if (notes.WasSilentUpdate)
            {
                await Dispatcher.UIThread.Resume();
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
                    { MainWindow: { } window }) return;

                // Tray startup shows a minimized owner. Wait for a real show or restore, not just Opened.
                while (!window.IsVisible || window.WindowState == WindowState.Minimized)
                {
                    await window.GetObservable(Visual.IsVisibleProperty)
                        .CombineLatest(window.GetObservable(Window.WindowStateProperty),
                            (visible, state) => visible && state != WindowState.Minimized)
                        .FirstAsync(visible => visible)
                        .ToTask(_lifetime.Stopping);
                    await Dispatcher.Yield();
                }
                _lifetime.Stopping.ThrowIfCancellationRequested();
                silentOwner = window;
            }

            var viewModel = new ReleaseNotesDialogViewModel(
                Lang.Format("lang.kitopia.updated_to_value", notes.Version),
                notes.Version,
                notes.Markdown,
                originalMarkdown: notes.OriginalMarkdown,
                publishedAt: notes.PublishedAt);
            using var translationCts = new CancellationTokenSource();
            _ = viewModel.StartTranslationAsync(
                onTranslated: translated => store.UpdateCurrentTranslation(notes.Version, translated),
                cancellationToken: translationCts.Token);

            try
            {
                if (silentOwner is not null)
                    await ReleaseNotesDialog.ShowInMainWindowOverlayAsync(silentOwner, viewModel);
                else if (!await ReleaseNotesDialog.ShowOnMainWindowAsync(viewModel))
                    return;

                store.MarkVersionSeen(notes.Version);
            }
            finally
            {
                translationCts.Cancel();
            }
        }
        catch (OperationCanceledException) when (_lifetime.Stopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.Warning(exception, "Failed to display release notes after update.");
        }
    }

    private async Task RunPeriodicUpdateChecksAsync(IApplicationService appService)
    {
        var stopping = _lifetime.Stopping;
        try
        {
            while (!stopping.IsCancellationRequested && await appService.CheckUpdate(false))
                await Task.Delay(TimeSpan.FromMinutes(30), stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error) { logger.Warning(error, "Periodic update checking stopped."); }
    }

    private async Task InitializeAccountAsync()
    {
        try
        {
            var accountService = services.GetService<IAccountService>();
            if (accountService is not null)
            {
                await accountService.InitializeAsync(_lifetime.Stopping);
                logger.Information("账户服务后台初始化完成");
            }
        }
        catch (OperationCanceledException) when (_lifetime.Stopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.Error(exception, "账户服务异步初始化失败");
        }
    }

    private async Task InitializeSearchIndexAsync()
    {
        try
        {
            await services.GetRequiredService<IIndexMaintenanceService>().InitializeAsync(_lifetime.Stopping);
        }
        catch (OperationCanceledException) when (_lifetime.Stopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.Warning(exception, "Unified index initialization failed; the search UI remains available.");
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_lifetime.Stopping.IsCancellationRequested) services.GetService<SearchWindowViewModel>();
            });
        }
    }

    private void CleanupExpiredLogFiles()
    {
        var logDirectory = KitopiaPaths.LogsDirectory;
        logger.Debug($"检查日志目录:{logDirectory}");
        var retentionWindow = TimeSpan.FromDays(2);
        var currentDate = DateTime.Today;

        try
        {
            var logFiles = Directory.EnumerateFiles(logDirectory)
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime);

            foreach (var logFile in logFiles)
            {
                if (currentDate - logFile.LastWriteTime > retentionWindow)
                {
                    logger.Debug($"删除日志文件:{logFile.FullName}");
                    logFile.Delete();
                }
            }
        }
        catch (Exception)
        {
            // ignored
        }
    }
}
