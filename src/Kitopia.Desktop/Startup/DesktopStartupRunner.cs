using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Account;
using Kitopia.Desktop.Features.Services.Config;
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
using Serilog;
using SharedMessageAppService = Kitopia.Feature.DeviceCommunication.Application.IMessageAppService;

namespace Kitopia.Desktop.Startup;

internal sealed class DesktopStartupRunner(IServiceProvider services, ILogger logger)
{
    public async Task RunAsync(string[] args)
    {
        try
        {
            logger.Information("启动");
            InitializeCoreInfrastructure();
            await InitializeDesktopIntegrationsAsync();
            await InitializePluginsAndScenariosAsync(args);
            await InitializeRuntimeServicesAsync();
        }
        catch (Exception exception)
        {
            logger.Fatal(exception, "启动失败");
            await ExitApplicationAsync(1);
        }
    }

    private void InitializeCoreInfrastructure()
    {
        CleanupExpiredLogFiles();
        services.GetRequiredService<IToastService>().Init();

        services.GetRequiredService<IHotKetImpl>().Init();
        logger.Debug("注册热键管理器完成");
        ConfigManger.Init();
        logger.Information("配置文件初始化完成");
        _ = InitializeAccountAsync();
    }

    private async Task InitializeDesktopIntegrationsAsync()
    {
        PluginOverall.InitializeContextMenu(
            services.GetService<IActionRegistry>(),
            services.GetService<IExplorerContextMenuConfiger>());
        services.GetRequiredService<IHotKetImpl>().StartHook();
#if WINDOWS
        await Dispatcher.UIThread.InvokeAsync(() =>
            services.GetService<ISelectionTranslationService>()?.Start());
#endif
        if (ConfigManger.Config.checkKitopiaCompanion)
        {
            if (await services.GetRequiredService<IExplorerContextMenuService>().RegisterAsync())
                logger.Information("资源管理器右键菜单注册完成");
            else
                logger.Warning("资源管理器右键菜单注册失败");
        }

        ApplyThemeConfiguration();
        logger.Information("主题初始化完成");
    }

    private async Task InitializePluginsAndScenariosAsync(string[] args)
    {
        await PluginManager.InitAsync(services);
        logger.Information("插件管理器初始化完成");
        CustomScenarioManger.Init();
        // Forwarded Explorer requests need both plugin and scenario actions registered.
        MqttManager.PluginsReady.TrySetResult();
        await MqttManager.ProcessLocalArgs(args, services);
        if (McpAccess.Enabled) await services.GetRequiredService<IMcpServer>().RestartAsync();
        logger.Information("场景管理器初始化完成");
    }

    private async Task InitializeRuntimeServicesAsync()
    {
        services.GetService<SharedMessageAppService>();
        await services.GetRequiredService<IDeviceCommunicationRuntime>().StartAsync();

        var appService = services.GetRequiredService<IApplicationService>();
        if (!await appService.ChangeAutoStartAsync(
                ConfigManger.Config.autoStart,
                ConfigManger.Config.preferEarlyStartup,
                allowElevation: false))
        {
            _ = services.GetRequiredService<IToastService>()
                .Show(Lang.Get("lang.kitopia.start_at_login"), Lang.Get("lang.kitopia.startup_setting_repair_required"));
        }

        appService.Init();
        _ = ShowPendingReleaseNotesIfUpdatedAsync();
        _ = RunPeriodicUpdateChecksAsync();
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

    private async Task ShowPendingReleaseNotesIfUpdatedAsync()
    {
        try
        {
            var store = services.GetRequiredService<ReleaseNotesStore>();
            var notes = store.PromotePendingForCurrentVersion(ServiceManager.Version);
            if (notes is null)
            {
                return;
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

            var opened = await ReleaseNotesDialog.ShowOnMainWindowAsync(viewModel);
            translationCts.Cancel();
            if (opened)
            {
                store.MarkVersionSeen(ServiceManager.Version);
            }
        }
        catch (Exception exception)
        {
            logger.Warning(exception, "Failed to display release notes after update.");
        }
    }

    private async Task RunPeriodicUpdateChecksAsync()
    {
        var appService = services.GetRequiredService<IApplicationService>();
        while (await appService.CheckUpdate(false))
        {
            await Task.Delay(TimeSpan.FromMinutes(30));
        }
    }

    private async Task InitializeAccountAsync()
    {
        try
        {
            var accountService = services.GetService<IAccountService>();
            if (accountService is not null)
            {
                await accountService.InitializeAsync();
                logger.Information("账户服务后台初始化完成");
            }
        }
        catch (Exception exception)
        {
            logger.Error(exception, "账户服务异步初始化失败");
        }
    }

    private async Task InitializeSearchIndexAsync()
    {
        try
        {
            await services.GetRequiredService<IIndexMaintenanceService>().InitializeAsync();
        }
        catch (Exception exception)
        {
            logger.Warning(exception, "Unified index initialization failed; the search UI remains available.");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => services.GetService<SearchWindowViewModel>());
        }
    }

    private async Task ExitApplicationAsync(int exitCode)
    {
        if (services.GetService<IApplicationService>() is { } appService)
        {
            await appService.ExitAsync(exitCode);
            return;
        }

        LogManager.Logger.Dispose();
        Environment.Exit(exitCode);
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
