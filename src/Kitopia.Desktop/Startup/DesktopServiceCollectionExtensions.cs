using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Kitopia.Desktop.Abstractions;
using Kitopia.Desktop.Abstractions.FileSystem;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Abstractions.TextSelection;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Mcp;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Ocr;
using Kitopia.Desktop.Features.PluginHost;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.ProcessUsage;
using Kitopia.Desktop.Features.Search.Services;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Account;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Features.Services.Onnx;
using Kitopia.Desktop.Features.Services.Updates;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Features.ViewModel.Account;
using Kitopia.Desktop.Features.ViewModel.Main;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Desktop.Features.ViewModel.Windows;
using Kitopia.Desktop.Ocr;
using Kitopia.Desktop.Pages;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.ViewModels;
using Kitopia.Desktop.Windows;
using Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;
using Kitopia.Feature.Avalonia.DeviceCommunication.Views;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Identity;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Media;
using PluginCore.Notifications;
using PluginCore.Onnx;
#if WINDOWS
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Platform.Windows.AppTools;
using Kitopia.Desktop.Platform.Windows.Bluetooth;
using Kitopia.Desktop.Platform.Windows.Everything;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;
using Kitopia.Desktop.Platform.Windows.Services;
using SharpHook;
#endif
#if LINUX
using Kitopia.Desktop.Platform.Linux;
#endif
using DesktopOcrService = Kitopia.Desktop.Features.Ocr.IOcrService;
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

namespace Kitopia.Desktop.Startup;

internal static class DesktopServiceCollectionExtensions
{
    public static IServiceCollection AddDesktopCoreServices(this IServiceCollection services)
    {
        services.AddSingleton<IDesktopLifetime, DesktopLifetime>();
        services.AddDesktopPluginHost();
        services.AddSingleton<DesktopNotificationService>();
        services.AddSingleton<INotificationService>(provider => provider.GetRequiredService<DesktopNotificationService>());
        services.AddSingleton<INotificationLifecycle>(provider => provider.GetRequiredService<DesktopNotificationService>());
        services.AddSingleton<INotificationInbox>(provider => provider.GetRequiredService<DesktopNotificationService>());
        services.AddSingleton<IWindowFeedbackService, WindowFeedbackService>();
        services.AddSingleton<IPromptService, DesktopPromptService>();
        services.AddSingleton<IThemeChange, ThemeChange>();
        services.AddSingleton<IFeatureFilePicker, DesktopFeatureFilePicker>();
        services.AddSingleton<IProcessPicker, DesktopProcessPicker>();

        services.AddSingleton<ConfigManger>();
        services.AddSingleton<IConfigService>(provider => provider.GetRequiredService<ConfigManger>());
        services.AddSingleton<PluginCore.Config.IConfigProvider>(provider => provider.GetRequiredService<ConfigManger>());
        services.AddSingleton<IAccountService, AccountService>();
        services.AddSingleton<AccountCardViewModel>();
        services.AddSingleton<INavigationService>(provider =>
            new NavigationService(provider.GetService<IWindowTool>()));
        services.AddSingleton<ReleaseNotesStore>();
#if WINDOWS
        services.AddSingleton<GitHubUpdateService>();
#endif
        return services;
    }

    public static IServiceCollection AddDesktopSearchAndAiServices(this IServiceCollection services)
    {
        services.AddSingleton<ISearchItemChooseService, SearchItemChooseService>();
        services.AddSingleton<ISearchItemTool, SearchItemTool>();
        services.AddSingleton<IMouseQuickWindowService, MouseQuickWindowService>();
        services.AddTransient<ISearchWindowService, SearchWindowService>();

        services.AddSingleton<IndexTranslationService>();
        services.AddSingleton<BingTranslationService>();
        services.AddSingleton<TranslationService>();
        services.AddSingleton<ITranslationService>(provider => provider.GetRequiredService<TranslationService>());
        services.AddSingleton<ISelectionTextTranslator>(provider => provider.GetRequiredService<TranslationService>());

        services.AddSingleton<DesktopOcrService, PaddleOcrService>();
        services.AddTransient<IOcrResultWindow, OcrResultShowWindow>();
        services.AddSingleton<PluginCore.IOcrService>(provider => provider.GetRequiredService<DesktopOcrService>());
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
            typeof(DesktopServiceCollectionExtensions).Assembly.Location,
            MqttManager.Port));

        return services;
    }

    public static IServiceCollection AddDesktopDeviceCommunication(this IServiceCollection services)
    {
        DeviceCommunicationDiagnostics.Current = new DesktopDeviceCommunicationDiagnostics(LogManager.Logger);

        services.AddSingleton<SharedApplication.IChatNotificationSink, DesktopChatNotificationSink>();
        services.AddSingleton<IDeviceIdentityStore, DesktopDeviceIdentityStore>();
        services.AddSingleton<SharedCodecs.IDeviceIdentityProvider, DeviceIdentityProvider>();
        services.AddSingleton<IDeviceCommunicationSettings, DesktopDeviceCommunicationSettings>();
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
        services.AddSingleton<SharedProtocol.ProtocolSession>(provider =>
        {
            var dispatcher = provider.GetRequiredService<SharedDeviceCommunication.DeviceMessageDispatcher>();
            return new SharedProtocol.ProtocolSession(dispatcher.DispatchAsync, dispatcher.DispatchAttachmentAsync);
        });
        services.AddSingleton<SharedTransport.ILocalDataListener, SharedTransport.LocalDataListenerHost>();
        services.AddSingleton<SharedDeviceCommunication.DeviceTransportService>();
        services.AddSingleton<SharedMessageAppService, SharedApplication.MessageAppService>();
        services.AddSingleton<SharedDeviceCommunication.IDeviceCommunicationRuntime,
            SharedDeviceCommunication.DeviceCommunicationRuntime>();
        services.AddSingleton<SharedApplication.IChatAttachmentStore, DesktopChatAttachmentStore>();
        services.AddSingleton<SharedApplication.IChatPlatformService, DesktopChatPlatformService>();
        services.AddTransient<SharedApplication.IChatClipboardService, DesktopChatClipboardService>();

        services.AddSingleton<DeviceCommunicationPageViewModel>(provider => new DeviceCommunicationPageViewModel(
            provider.GetRequiredService<IDeviceDiscoveryService>(),
            provider.GetRequiredService<SharedMessageAppService>(),
            provider.GetRequiredService<SharedApplication.IChatAttachmentStore>(),
            provider.GetRequiredService<SharedApplication.IChatPlatformService>(),
            provider.GetRequiredService<IDeviceCommunicationSettings>(),
            provider.GetRequiredService<SharedApplication.IChatNotificationSink>(),
            provider.GetService<SharedApplication.IChatClipboardService>(),
            autoSelectFirstConversation: true,
            bluetooth: provider.GetService<SharedTransport.IBluetoothTextChatService>()));
        services.AddKeyedTransient<UserControl, DeviceCommunicationPage>("DeviceChatPage",
            (provider, _) => new DeviceCommunicationPage { DataContext = provider.GetService<DeviceCommunicationPageViewModel>() });

        return services;
    }

    public static IServiceCollection AddDesktopUiAndScenarios(this IServiceCollection services)
    {
        services.AddSingleton<ITaskEditorOpenService, TaskEditorOpenService>();
        services.AddSingleton<IMcpServer, McpServerHost>();
        services.AddTransient<IScenarioUploadService, ScenarioUploadService>();

        services.AddTransient<IFileLocksmithWindow, FileLocksmithWindow>(_ =>
            Dispatcher.UIThread.Invoke(() => new FileLocksmithWindow()));

        services.AddTransient<TaskEditorViewModel>();
        services.AddTransient<TaskEditor>(provider => new TaskEditor { DataContext = provider.GetService<TaskEditorViewModel>() });
        services.AddSingleton<AppViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton(provider => new MainWindow(provider.GetRequiredService<MainWindowViewModel>));
        services.AddSingleton(provider => new SearchWindowViewModel(
            provider.GetRequiredService<IIndexService>(), provider.GetRequiredService<IIndexMaintenanceService>(),
            provider.GetRequiredService<ISearchItemTool>(), provider.GetService<IEverythingService>(),
            provider.GetService<IClipboardService>(),
            provider.GetRequiredService<IActionRegistry>(), provider.GetRequiredService<IProcessUsageService>())
            { IsActive = true });
        services.AddSingleton<ISearchFeatureService>(provider => provider.GetRequiredService<SearchWindowViewModel>());
        services.AddSingleton<SearchWindow>(provider => new SearchWindow { DataContext = provider.GetService<SearchWindowViewModel>() });
        // The preview window disposes its own model. A disposable transient resolved from the
        // root container would also be retained by that container until application exit.
        services.AddTransient(_ => new MouseQuickWindow { DataContext = new MouseQuickWindowViewModel() });

        services.AddSingleton<DesktopStartupRunner>(provider =>
            new DesktopStartupRunner(provider, LogManager.Logger.ForContext<DesktopStartupRunner>(),
                provider.GetRequiredService<IDesktopLifetime>()));
        services.AddKeyedSingleton<Func<UserControl>>("OnboardingPage",
            (provider, _) => () =>
            {
                var runner = provider.GetRequiredService<DesktopStartupRunner>();
                var hotKeys = provider.GetService<IHotKetImpl>();
                var explorerMenuSettings = provider.GetService<IExplorerContextMenuService>() is not null
                    ? provider.GetService<ExplorerMenuSettings>()
                    : null;
                var viewModel = new OnboardingPageViewModel(
                    ConfigManger.Config,
                    hotKeys,
                    provider.GetRequiredService<IThemeChange>(),
                    runner.CompleteFirstRunSetupAsync,
                    Converter.HotKeySignNameToStringCtr.FormatFriendlyName,
                    hasHotKeySupport: hotKeys is not null,
                    hasAutoStartSupport: provider.GetService<IApplicationService>() is not null,
                    hasExplorerContextMenuSupport: explorerMenuSettings is not null,
                    hasEverythingSupport: provider.GetService<IEverythingService>() is not null,
                    hasSelectionTranslationSupport: provider.GetService<ISelectionTranslationService>() is not null,
                    isCompanionInstalled: explorerMenuSettings is not null
                        ? () => provider.GetService<ExplorerMenuSettings>()?.IsInstalled == true
                        : null,
                    installCompanion: explorerMenuSettings?.InstallCompanion);
                return new OnboardingPage { DataContext = viewModel };
            });
        services.AddSingleton<HomePageViewModel>(provider =>
            new HomePageViewModel(provider.GetRequiredService<IActionRegistry>()) { IsActive = true });
        services.AddKeyedSingleton<UserControl, HomePage>("HomePage",
            (provider, _) => new HomePage { DataContext = provider.GetService<HomePageViewModel>() });
        services.AddSingleton<DeviceScenarioNodes>();
        services.AddSingleton<HostScenarioNodes>();
        services.AddSingleton<CustomScenariosManagerPageViewModel>(_ => new CustomScenariosManagerPageViewModel { IsActive = true });
        services.AddKeyedSingleton<UserControl, CustomScenariosManagerPage>("CustomScenariosManagerPage",
            (provider, _) => new CustomScenariosManagerPage { DataContext = provider.GetService<CustomScenariosManagerPageViewModel>() });
        services.AddSingleton<HotKeyManagerPageViewModel>();
        services.AddKeyedSingleton<UserControl, HotKeyManagerPage>("HotKeyManagerPage",
            (provider, _) => new HotKeyManagerPage { DataContext = provider.GetService<HotKeyManagerPageViewModel>() });
        services.AddKeyedTransient<UserControl, PluginManagerPage>("PluginManagerPage",
            (provider, _) => new PluginManagerPage { DataContext = provider.GetService<PluginManagerPageViewModel>() });
        services.AddKeyedSingleton<UserControl, PluginSettingSelectPage>("PluginSettingSelectPage",
            (provider, _) => new PluginSettingSelectPage { DataContext = provider.GetService<PluginSettingViewModel>() });
        services.AddKeyedTransient<UserControl, MarketPage>("MarketPage",
            (provider, _) => new MarketPage { DataContext = ActivatorUtilities.CreateInstance<MarketPageViewModel>(provider) });
        services.AddTransient<OnnxModelManagerPageViewModel>();
        services.AddKeyedTransient<UserControl, OnnxModelManagerPage>("OnnxModelManagerPage",
            (provider, _) => new OnnxModelManagerPage { DataContext = provider.GetService<OnnxModelManagerPageViewModel>() });
        services.AddKeyedTransient<UserControl, IndexStatusPage>("IndexStatusPage",
            (provider, _) => new IndexStatusPage { DataContext = ActivatorUtilities.CreateInstance<IndexStatusPageViewModel>(provider) });
        services.AddTransient<DownloadCenterPageViewModel>();
        services.AddKeyedTransient<UserControl, DownloadCenterPage>("DownloadCenterPage",
            (provider, _) => new DownloadCenterPage { DataContext = provider.GetRequiredService<DownloadCenterPageViewModel>() });
        services.AddSingleton<SettingPage>(_ => new SettingPage());

        return services;
    }

    public static IServiceCollection AddDesktopPlatformServices(this IServiceCollection services)
    {
#if WINDOWS
        services.AddTransient<IHotKeyEditor, HotKeyEditorService>();
        services.AddTransient<IScreenCaptureWindow, ScreenCaptureWindow>();
        services.AddSingleton<IQuickMenuService, QuickMenuService>();
        services.AddSingleton<ExplorerFileSelection>();
        services.AddSingleton<SimpleGlobalHook>();
        services.AddSingleton<IEventSimulator, EventSimulator>();
        services.AddSingleton<IHotKetImpl, HotKeyImpl>();
        services.AddTransient<IScreenCaptureManager, ScreenCaptureManager>();
        services.AddTransient<IScreenCapture, ScreenCaptureByWgc>();
        services.AddSingleton<IScreenRecordingService, ScreenRecordingService>();

        services.AddSingleton<IApplicationIndexer, AppIndexer>();
        if (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86)
            services.AddSingleton<IEverythingService, EverythingService>();
        services.AddTransient<IAppToolService, AppToolService>();
        services.AddSingleton<IDesktopPlatformInfo, WindowsDesktopPlatformInfo>();
        services.AddSingleton<IDesktopShell, ShellUtils>();
        services.AddTransient<IClipboardService, ClipboardWindow>();
        services.AddSingleton<IWindowTool, WindowToolServiceWindow>();
        services.AddSingleton<WindowProcessId>(WindowToolServiceWindow.GetWindowProcessId);
        services.AddTransient<IDesktopControl, WindowsDesktopControl>();
        services.AddSingleton<ITextSelectionService, WindowsTextSelectionService>();
        services.AddSingleton<SelectionTranslationWindowViewModel>();
        services.AddSingleton<SelectionTranslationWindow>();
        services.AddSingleton<Func<SelectionTranslationWindow>>(provider => provider.GetRequiredService<SelectionTranslationWindow>);
        services.AddSingleton<ISelectionTranslationService, SelectionTranslationService>();
        services.AddSingleton<IApplicationService, ApplicationService>();
        services.AddTransient<IImageTool, ImageTool>();
        services.AddTransient<IExplorerContextMenuService, ExplorerContextMenuService>();
        services.AddTransient<IExplorerContextMenuConfiger, ExplorerContextMenuConfiger>();
        services.AddTransient(provider => new ExplorerMenuSettings(provider.GetRequiredService<IExplorerContextMenuConfiger>(),
            ExplorerContextMenuService.FindCompanionLocalState(), ExplorerContextMenuService.InstallCompanion));
        services.AddTransient<IFileLockService, FileLocksmithService>();
        services.AddTransient<ILanFileShareWindow, LanFileShareWindow>(_ =>
            Dispatcher.UIThread.Invoke(() => new LanFileShareWindow()));
#endif
#if LINUX
        services.AddLinuxDesktopServices();
#endif
        return services;
    }

    public static IServiceProvider BuildDesktopServiceProvider(this IServiceCollection services)
    {
#if WINDOWS
        return services.BuildWithWindowsBluetooth();
#elif LINUX
        return services.BuildWithLinuxBluetooth();
#else
        return services.BuildServiceProvider();
#endif
    }
}
