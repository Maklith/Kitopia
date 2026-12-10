using Kitopia.Feature.Localization;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ReactiveUI;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Account;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Features.Services.Onnx;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.ViewModel.Account;
using Kitopia.Desktop.Features.ViewModel.Main;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Desktop.Features.ViewModel.Windows;
using Kitopia.Desktop.Ocr;
#if WINDOWS
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Platform.Windows.AppTools;
using Kitopia.Desktop.Platform.Windows.Bluetooth;
using Kitopia.Desktop.Platform.Windows.Everything;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;
using Kitopia.Desktop.Platform.Windows.Services;
#endif
#if LINUX
using Kitopia.Desktop.Platform.Linux;
#endif
using Kitopia.Desktop.Abstractions;
using Kitopia.Desktop.Abstractions.FileSystem;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Abstractions.TextSelection;
using Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;
using Kitopia.Feature.Avalonia.DeviceCommunication.Views;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.PluginHost;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.ProcessUsage;
using Kitopia.Desktop.Features.Search.Services;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Ocr;
using DesktopOcrService = Kitopia.Desktop.Features.Ocr.IOcrService;
using Kitopia.Desktop.Pages;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Windows;
using Kitopia.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Kitopia.Feature.DeviceCommunication.Identity;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using PluginCore;
using PluginCore.Media;
using PluginCore.Onnx;
using Serilog;
using SharpHook;
using ScreenCaptureWindow = Kitopia.Desktop.Services.ScreenCaptureWindow;
using SharedApplication = Kitopia.Feature.DeviceCommunication.Application;
using SharedCodecs = Kitopia.Feature.DeviceCommunication.Codecs;
using SharedDeviceCommunication = Kitopia.Feature.DeviceCommunication;
using SharedMessageAppService = Kitopia.Feature.DeviceCommunication.Application.IMessageAppService;
using SharedProtocol = Kitopia.Feature.DeviceCommunication.Protocol;
using SharedSecurity = Kitopia.Feature.DeviceCommunication.Security;
using SharedSessions = Kitopia.Feature.DeviceCommunication.Sessions;
using SharedTransport = Kitopia.Feature.DeviceCommunication.Transport;
using TaskEditor = Kitopia.Desktop.Windows.TaskEditors.TaskEditor;

namespace Kitopia.Desktop;

internal class Program {
    private static readonly Lazy<ILogger> _logger = new(() => LogManager.Logger.ForContext<Program>());
    private static ILogger Logger => _logger.Value;

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args) {
        if (args.Length > 0 && args[0] == OnnxRuntimeProbe.CommandLineArgument) {
            if (args.Length != 6) {
                Environment.ExitCode = 2;
                return;
            }
            // Native probe failures must exit without opening a Windows error dialog.
            if (OperatingSystem.IsWindows()) SetErrorMode(0x0003);
            OnnxRuntimeProbe.RunAsync(args[1], args[2], int.Parse(args[3], CultureInfo.InvariantCulture), args[4], args[5])
                .GetAwaiter().GetResult();
            return;
        }
        ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder()
            .WithExceptionHandler(new MyCoolObservableExceptionHandler())
            .WithPlatformServices()
            .BuildApp();
        ServiceManager.Services = ConfigureServices();
        try {
            TaskScheduler.UnobservedTaskException += (_, eventArgs) => { Logger.Error(eventArgs.Exception, "错误"); };

            AppDomain.CurrentDomain.UnhandledException += (_, e) => {
                Logger.Fatal((Exception)e.ExceptionObject, "错误");
            };

            if (MqttManager.Init(args).GetAwaiter().GetResult()) {
                return;
            }

            Task.Run(async () => {
                while (Application.Current is null) await Task.Delay(100);
                try {
                    await OnStartupAsync(args);
                }
                catch (Exception e) {
                    Logger.Fatal(e, "启动失败");
                    ExitApplication(1);
                }
            });
            BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception e) {
            Logger.Fatal(e, "");
            ExitApplication(1);
        }
    }

    private static void ExitApplication(int exitCode = 0) {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime) {
            LogManager.Logger.Dispose();
            Environment.Exit(exitCode);
            return;
        }
        ServiceManager.Services.GetService<IApplicationService>()!.ExitAsync(exitCode).GetAwaiter().GetResult();
    }

    [MemberNotNull]
    private static IServiceProvider ConfigureServices() {
        DeviceCommunicationDiagnostics.Current = new DesktopDeviceCommunicationDiagnostics(LogManager.Logger);
        var services = new ServiceCollection();
        services.AddDesktopPluginHost();
        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<Kitopia.Feature.DeviceCommunication.Application.IChatNotificationSink,
            DesktopChatNotificationSink>();
        services.AddTransient<IHotKeyEditor, HotKeyEditorService>();
        services.AddSingleton<ITaskEditorOpenService, TaskEditorOpenService>();
        services.AddTransient<Kitopia.Desktop.Features.CustomScenario.Services.IScenarioUploadService, ScenarioUploadService>();
        services.AddSingleton<IThemeChange, ThemeChange>();

        services.AddSingleton<ISearchItemChooseService, SearchItemChooseService>();
        services.AddSingleton<IFeatureFilePicker, DesktopFeatureFilePicker>();
        services.AddSingleton<IMouseQuickWindowService, MouseQuickWindowService>();
        services.AddSingleton<IndexTranslationService>();
        services.AddSingleton<BingTranslationService>();
        services.AddSingleton<TranslationService>();
        services.AddSingleton<ITranslationService>(provider => provider.GetRequiredService<TranslationService>());
        services.AddSingleton<ISelectionTextTranslator>(provider => provider.GetRequiredService<TranslationService>());
#if WINDOWS
        services.AddSingleton<IQuickMenuService, QuickMenuService>();
        services.AddSingleton<ExplorerFileSelection>();
        services.AddSingleton<SimpleGlobalHook>();
        services.AddSingleton<SharpHook.IEventSimulator, SharpHook.EventSimulator>();
#endif
        services.AddTransient<ISearchWindowService, SearchWindowService>();
        services.AddTransient<IScreenCaptureWindow, ScreenCaptureWindow>();

        services.AddSingleton<ConfigManger>();
        services.AddSingleton<IConfigService>(provider => provider.GetRequiredService<ConfigManger>());
        services.AddSingleton<PluginCore.Config.IConfigProvider>(provider => provider.GetRequiredService<ConfigManger>());
        services.AddSingleton<IAccountService, AccountService>();
        services.AddSingleton<AccountCardViewModel>();
        services.AddSingleton<IDeviceIdentityStore, DesktopDeviceIdentityStore>();
        services.AddSingleton<Kitopia.Feature.DeviceCommunication.Codecs.IDeviceIdentityProvider,
            Kitopia.Feature.DeviceCommunication.Identity.DeviceIdentityProvider>();
        services.AddSingleton<Kitopia.Feature.DeviceCommunication.Discovery.IDeviceCommunicationSettings, DesktopDeviceCommunicationSettings>();
        services.AddSingleton<SharedTransport.ILocalDataEndpointProvider, DesktopLocalDataEndpointProvider>();
        services.AddSingleton<DeviceDiscoveryService>();
        services.AddSingleton<IDeviceDiscoveryService>(provider => provider.GetRequiredService<DeviceDiscoveryService>());
        services.AddSingleton<SharedTransport.IRemoteIdentityResolver, DesktopRemoteIdentityResolver>();
        services.AddSingleton<SharedSecurity.DeviceTransportSecurity>();
        services.AddSingleton<SharedSessions.IFileTransferSessionStore, SharedSessions.FileTransferSessionStore>();
        services.AddSingleton<SharedCodecs.MessageCodecRegistry>();
        services.AddSingleton<SharedApplication.IncomingMessageBuffer>();
        services.AddSingleton<SharedApplication.IIncomingMessageSink, DesktopIncomingMessageSink>();
        services.AddSingleton<SharedApplication.FileTransferPayloadHandler>();
        services.AddSingleton<SharedDeviceCommunication.DeviceMessageDispatcher>();
        services.AddSingleton<SharedProtocol.ProtocolSession>(serviceProvider =>
        {
            var dispatcher = serviceProvider.GetRequiredService<SharedDeviceCommunication.DeviceMessageDispatcher>();
            return new SharedProtocol.ProtocolSession(dispatcher.DispatchAsync, dispatcher.DispatchAttachmentAsync);
        });
        services.AddSingleton<SharedTransport.ILocalDataListener, SharedTransport.LocalDataListenerHost>();
        services.AddSingleton<SharedDeviceCommunication.DeviceTransportService>();
        services.AddSingleton<SharedMessageAppService, SharedApplication.MessageAppService>();
        services.AddSingleton<SharedDeviceCommunication.IDeviceCommunicationRuntime,
            SharedDeviceCommunication.DeviceCommunicationRuntime>();


        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<DesktopOcrService, PaddleOcrService>();
        services.AddSingleton<PluginCore.IOcrService>(e => e.GetRequiredService<DesktopOcrService>());
        services.AddSingleton<IIndexService, IndexService>();
        services.AddSingleton<IIndexMaintenanceService, IndexMaintenanceService>();
        #if WINDOWS
        services.AddSingleton<IProcessUsageService>(_ => new ProcessUsageService(AppToolService.ReadProcessTimes));
        #else
        services.AddSingleton<IProcessUsageService, ProcessUsageService>();
        #endif
        services.AddTransient<IInferenceSessionManager, InferenceSessionManager>();
        services.AddSingleton<IOnnxRuntimeProbe>(_ => new OnnxRuntimeProbe(
            Environment.ProcessPath ?? throw new InvalidOperationException("The application executable path is unavailable."),
            typeof(Program).Assembly.Location, MqttManager.Port));
        #if WINDOWS
        services.AddSingleton<IHotKetImpl, HotKeyImpl>();
        services.AddTransient<IScreenCaptureManager, ScreenCaptureManager>();
        services.AddTransient<IScreenCapture, ScreenCaptureByWgc>();
        services.AddSingleton<IScreenRecordingService, ScreenRecordingService>();

        services.AddTransient<IEverythingAvailabilityService, EverythingAvailabilityService>();
        services.AddTransient<IAppToolService, AppToolService>();
        services.AddSingleton<ISearchItemTool, SearchItemTool>();
        services.AddSingleton<IDesktopPlatformInfo, WindowsDesktopPlatformInfo>();
        services.AddSingleton<IDesktopShell, ShellUtils>();
        services.AddTransient<IClipboardService, ClipboardWindow>();
        services.AddTransient<Kitopia.Feature.DeviceCommunication.Application.IChatClipboardService,
            DesktopChatClipboardService>();
        services.AddSingleton<IWindowTool, WindowToolServiceWindow>();
        services.AddSingleton<ITextSelectionService, WindowsTextSelectionService>();
        services.AddSingleton<SelectionTranslationWindowViewModel>();
        services.AddSingleton<SelectionTranslationWindow>();
        services.AddSingleton<ISelectionTranslationService, SelectionTranslationService>();
        services.AddSingleton<IApplicationService, ApplicationService>();
        services.AddTransient<IImageTool, ImageTool>();
        services.AddTransient<IExplorerContextMenuService, ExplorerContextMenuService>();
        services.AddTransient<IExplorerContextMenuConfiger, ExplorerContextMenuConfiger>();
        services.AddTransient<IFileLockService, FileLocksmithService>();
        services.AddTransient<ILanFileShareWindow, LanFileShareWindow>(_ => {
            return Dispatcher.UIThread.Invoke(() => new LanFileShareWindow());
        });
        #endif

        #if LINUX
        services.AddTransient<IAppToolService, AppToolLinuxService>();
        services.AddSingleton<ISearchItemTool, SearchItemTool>();
        services.AddSingleton<IDesktopPlatformInfo, LinuxDesktopPlatformInfo>();
        services.AddSingleton<IDesktopShell, LinuxDesktopShell>();
        services.AddTransient<IFileLockService, LinuxFileLockService>();

        #endif

        services.AddTransient<IFileLocksmithWindow, FileLocksmithWindow>(_ => {
            return Dispatcher.UIThread.Invoke((() => new FileLocksmithWindow()));
        });


        services.AddTransient<TaskEditorViewModel>();
        services.AddTransient<TaskEditor>(e => new TaskEditor { DataContext = e.GetService<TaskEditorViewModel>() });
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>(e => new MainWindow { DataContext = e.GetService<MainWindowViewModel>() });
        services.AddSingleton<SearchWindowViewModel>(e => new SearchWindowViewModel { IsActive = true });
        services.AddSingleton<ISearchFeatureService>(e => e.GetRequiredService<SearchWindowViewModel>());
        services.AddSingleton<SearchWindow>(e => new SearchWindow
            { DataContext = e.GetService<SearchWindowViewModel>() });
        services.AddTransient<MouseQuickWindowViewModel>();
        services.AddTransient<MouseQuickWindow>(e => new MouseQuickWindow
            { DataContext = e.GetService<MouseQuickWindowViewModel>() });
        services.AddSingleton<HomePageViewModel>(e => new HomePageViewModel(e.GetRequiredService<IActionRegistry>()) { IsActive = true });
        services.AddKeyedSingleton<UserControl, HomePage>("HomePage",
            (e, _) => new HomePage { DataContext = e.GetService<HomePageViewModel>() });
        services.AddSingleton<CustomScenariosManagerPageViewModel>(e => new CustomScenariosManagerPageViewModel
            { IsActive = true });
        services.AddKeyedSingleton<UserControl, CustomScenariosManagerPage>("CustomScenariosManagerPage",
            (e, _) => new CustomScenariosManagerPage
                { DataContext = e.GetService<CustomScenariosManagerPageViewModel>() });
        services.AddSingleton<HotKeyManagerPageViewModel>(e => new HotKeyManagerPageViewModel());
        services.AddKeyedSingleton<UserControl, HotKeyManagerPage>("HotKeyManagerPage",
            (e, _) => new HotKeyManagerPage { DataContext = e.GetService<HotKeyManagerPageViewModel>() });
        services.AddKeyedTransient<UserControl, PluginManagerPage>("PluginManagerPage",
            (e, _) => new PluginManagerPage { DataContext = e.GetService<PluginManagerPageViewModel>() });
        services.AddKeyedSingleton<UserControl, PluginSettingSelectPage>("PluginSettingSelectPage",
            (e, _) => new PluginSettingSelectPage { DataContext = e.GetService<PluginSettingViewModel>() });
        services.AddKeyedTransient<UserControl, MarketPage>("MarketPage",
            (e, _) => new MarketPage { DataContext = e.GetService<MarketPageViewModel>() });
        services.AddTransient<OnnxModelManagerPageViewModel>();
        services.AddKeyedTransient<UserControl, OnnxModelManagerPage>("OnnxModelManagerPage",
            (e, _) => new OnnxModelManagerPage { DataContext = e.GetService<OnnxModelManagerPageViewModel>() });
        services.AddTransient<IndexStatusPageViewModel>();
        services.AddKeyedTransient<UserControl, IndexStatusPage>("IndexStatusPage",
            (e, _) => new IndexStatusPage { DataContext = e.GetRequiredService<IndexStatusPageViewModel>() });
        services.AddSingleton<Kitopia.Feature.DeviceCommunication.Application.IChatAttachmentStore,
            DesktopChatAttachmentStore>();
        services.AddSingleton<Kitopia.Feature.DeviceCommunication.Application.IChatPlatformService,
            DesktopChatPlatformService>();
        services.AddSingleton<DeviceCommunicationPageViewModel>(e => new DeviceCommunicationPageViewModel(
            e.GetRequiredService<IDeviceDiscoveryService>(),
            e.GetRequiredService<SharedMessageAppService>(),
            e.GetRequiredService<Kitopia.Feature.DeviceCommunication.Application.IChatAttachmentStore>(),
            e.GetRequiredService<Kitopia.Feature.DeviceCommunication.Application.IChatPlatformService>(),
            e.GetRequiredService<Kitopia.Feature.DeviceCommunication.Discovery.IDeviceCommunicationSettings>(),
            e.GetRequiredService<Kitopia.Feature.DeviceCommunication.Application.IChatNotificationSink>(),
            e.GetService<Kitopia.Feature.DeviceCommunication.Application.IChatClipboardService>(),
            autoSelectFirstConversation: true,
            bluetooth: e.GetService<SharedTransport.IBluetoothTextChatService>()));
        services.AddKeyedTransient<UserControl, DeviceCommunicationPage>("DeviceChatPage",
            (e, _) => new DeviceCommunicationPage { DataContext = e.GetService<DeviceCommunicationPageViewModel>() });


        services.AddSingleton<SettingPage>(e => new SettingPage());
        #if WINDOWS
        services.AddSingleton<GitHubUpdateService>();
        #endif

#if WINDOWS
        return services.BuildWithWindowsBluetooth();
#elif LINUX
        return services.BuildWithLinuxBluetooth();
#else
        return services.BuildServiceProvider();
#endif
    }

    private static void CheckAndDeleteLogFiles() {
        // 定义日志文件的目录
        var logDirectory = KitopiaPaths.LogsDirectory;
        Logger.Debug($"检查日志目录:{logDirectory}");
        // 定义要保留的日志文件的时间范围，这里是一周
        var timeSpan = TimeSpan.FromDays(2);

        // 获取当前的日期
        var currentDate = DateTime.Today;

        // 获取目录下的所有日志文件，按照最后修改时间排序
        try {
            var logFiles = Directory.EnumerateFiles(logDirectory)
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime);

            // 遍历每个日志文件
            foreach (var logFile in logFiles)
                // 计算日志文件的最后修改时间和当前日期的差值
                // 如果差值大于要保留的时间范围，就删除该日志文件
                if (currentDate - logFile.LastWriteTime > timeSpan) {
                    Logger.Debug($"删除日志文件:{logFile.FullName}");
                    logFile.Delete();
                }
        }
        catch (Exception e) {
            // ignored
        }
    }

    private static async Task<bool> CheckUpdates(bool toastIfNoUpdate = false) {
        return await ServiceManager.Services.GetService<IApplicationService>()!.CheckUpdate(toastIfNoUpdate);
    }

    private static async Task OnStartupAsync(string[] arg) {
        Logger.Information("启动");
        CheckAndDeleteLogFiles();
        ServiceManager.Services.GetService<IToastService>()!.Init();

        Task.Run((async () => {
            while (true) {
                if (!await CheckUpdates()) {
                    return;
                }

                await Task.Delay(TimeSpan.FromMinutes(30));
            }
        }));


        ServiceManager.Services.GetService<IHotKetImpl>()!.Init();
        Logger.Debug("注册热键管理器完成");
        ConfigManger.Init();
        Logger.Information("配置文件初始化完成");
        _ = Task.Run(async () =>
        {
            try
            {
                var accountService = ServiceManager.Services.GetService<IAccountService>();
                if (accountService != null)
                {
                    await accountService.InitializeAsync();
                    Logger.Information("账户服务后台初始化完成");
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "账户服务异步初始化失败");
            }
        });
        PluginOverall.InitializeContextMenu();
        ServiceManager.Services.GetService<IHotKetImpl>()!.StartHook();
#if WINDOWS
        await Dispatcher.UIThread.InvokeAsync(() =>
            ServiceManager.Services.GetService<ISelectionTranslationService>()?.Start());
#endif

        if (ConfigManger.Config.checkKitopiaCompanion) {
            if (ServiceManager.Services.GetService<IExplorerContextMenuService>()!.RegisterAsync()
                .GetAwaiter()
                .GetResult()) {
                Logger.Information("资源管理器右键菜单注册完成");
            }
            else {
                Logger.Warning("资源管理器右键菜单注册失败");
            }
        }

        switch (ConfigManger.Config.themeChoice) {
            case ThemeEnum.跟随系统: {
                ServiceManager.Services.GetService<IThemeChange>()!
                    .followSys(true);
                break;
            }
            case ThemeEnum.深色: {
                ServiceManager.Services.GetService<IThemeChange>()!
                    .followSys(false);
                ServiceManager.Services.GetService<IThemeChange>()!
                    .changeTo("theme_dark");
                break;
            }
            case ThemeEnum.浅色: {
                ServiceManager.Services.GetService<IThemeChange>()!
                    .followSys(false);
                ServiceManager.Services.GetService<IThemeChange>()!
                    .changeTo("theme_light");
                break;
            }
        }

        ServiceManager.Services.GetRequiredService<IThemeChange>()
            .SetAccentColor(ConfigManger.Config.followSystemAccentColor, ConfigManger.Config.accentColor);
        Logger.Information("主题初始化完成");

        await PluginManager.InitAsync();
        MqttManager.PluginsReady.TrySetResult();
        Logger.Information("插件管理器初始化完成");
        CustomScenarioManger.Init();
        await MqttManager.ProcessLocalArgs(arg);
        Logger.Information("场景管理器初始化完成");
        ServiceManager.Services.GetService<SharedMessageAppService>();
        ServiceManager.Services.GetService<SharedDeviceCommunication.IDeviceCommunicationRuntime>()!
            .StartAsync().GetAwaiter().GetResult();

        if (!await ServiceManager.Services.GetRequiredService<IApplicationService>()
                .ChangeAutoStartAsync(ConfigManger.Config.autoStart, ConfigManger.Config.preferEarlyStartup,
                    allowElevation: false)) {
            _ = ServiceManager.Services.GetRequiredService<IToastService>()
                .Show(Lang.Get("lang.kitopia.start_at_login"), Lang.Get("lang.kitopia.startup_setting_repair_required"));
        }

        ServiceManager.Services.GetService<IApplicationService>()!.Init();
        _ = Task.Run(async () =>
        {
            try
            {
                await ServiceManager.Services.GetRequiredService<IIndexMaintenanceService>().InitializeAsync();
            }
            catch (Exception exception)
            {
                Logger.Warning(exception, "Unified index initialization failed; the search UI remains available.");
            }
            finally
            {
                Dispatcher.UIThread.Post(() => { ServiceManager.Services.GetService<SearchWindowViewModel>(); });
            }
        });
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp() {
        var buildAvaloniaApp = AppBuilder.Configure<App>();
        buildAvaloniaApp.UsePlatformDetect();
        buildAvaloniaApp.With(new FontManagerOptions {
            DefaultFamilyName = "avares://Kitopia.Desktop/Assets/HarmonyOS_Sans_SC_Regular.ttf#HarmonyOS Sans",
            FontFallbacks = [
                new FontFallback {
                    FontFamily =
                        new FontFamily("avares://Kitopia.Desktop/Assets/HarmonyOS_Sans_SC_Regular.ttf#HarmonyOS Sans")
                }
            ]
        });
        buildAvaloniaApp.With(new RenderOptions {
            EdgeMode = EdgeMode.Antialias,
            BitmapInterpolationMode = BitmapInterpolationMode.HighQuality
        });
        buildAvaloniaApp.With(new TextOptions() {
            TextRenderingMode = TextRenderingMode.Antialias,
        });
        buildAvaloniaApp.LogToTrace();
        return buildAvaloniaApp;
    }
}
