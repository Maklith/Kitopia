using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Startup;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using ReactiveUI;
using Serilog;

namespace Kitopia.Desktop;

internal class Program
{
    private static readonly Lazy<ILogger> _logger = new(() => LogManager.Logger.ForContext<Program>());
    private static ILogger Logger => _logger.Value;

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        ServiceManager.Version = ConfigManger.Version.ToFullString();
        if (args.Length > 0 && args[0] == OnnxRuntimeProbe.CommandLineArgument)
        {
            if (args.Length != 6)
            {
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

        var services = ConfigureServices();
        // Retained solely as a backward-compatibility bridge for PluginCore SDK callers.
        ServiceManager.Services = services;

        try
        {
            TaskScheduler.UnobservedTaskException += (_, eventArgs) => { Logger.Error(eventArgs.Exception, "错误"); };

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Logger.Fatal((Exception)e.ExceptionObject, "错误");
            };

            if (MqttManager.Init(args, services).GetAwaiter().GetResult())
            {
                return;
            }

            var startupRunner = services.GetRequiredService<DesktopStartupRunner>();
            BuildAvaloniaApp(() => new App(services, () => startupRunner.RunAsync(args)))
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception e)
        {
            Logger.Fatal(e, "");
            ExitApplication(services, 1);
        }
    }

    private static void ExitApplication(IServiceProvider? services, int exitCode = 0)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime)
        {
            LogManager.Logger.Dispose();
            Environment.Exit(exitCode);
            return;
        }

        (services ?? ServiceManager.Services)?.GetService<IApplicationService>()!
            .ExitAsync(exitCode).GetAwaiter().GetResult();
    }

    [MemberNotNull]
    private static IServiceProvider ConfigureServices()
    {
        return new ServiceCollection()
            .AddDesktopCoreServices()
            .AddDesktopSearchAndAiServices()
            .AddDesktopDeviceCommunication()
            .AddDesktopUiAndScenarios()
            .AddDesktopPlatformServices()
            .BuildDesktopServiceProvider();
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp() =>
        ConfigureAvaloniaApp(AppBuilder.Configure<App>());

    private static AppBuilder BuildAvaloniaApp(Func<App> appFactory) =>
        ConfigureAvaloniaApp(AppBuilder.Configure(appFactory));

    private static AppBuilder ConfigureAvaloniaApp(AppBuilder buildAvaloniaApp)
    {
        buildAvaloniaApp.UsePlatformDetect();
        buildAvaloniaApp.With(new FontManagerOptions
        {
            DefaultFamilyName = "avares://Kitopia.Desktop/Assets/HarmonyOS_Sans_SC_Regular.ttf#HarmonyOS Sans",
            FontFallbacks =
            [
                new FontFallback
                {
                    FontFamily =
                        new FontFamily("avares://Kitopia.Desktop/Assets/HarmonyOS_Sans_SC_Regular.ttf#HarmonyOS Sans")
                }
            ]
        });
        buildAvaloniaApp.With(new RenderOptions
        {
            EdgeMode = EdgeMode.Antialias,
            BitmapInterpolationMode = BitmapInterpolationMode.HighQuality
        });
        buildAvaloniaApp.With(new TextOptions
        {
            TextRenderingMode = TextRenderingMode.Antialias,
        });
        buildAvaloniaApp.LogToTrace();
        return buildAvaloniaApp;
    }
}
