using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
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

    private const string RestartArgument = "--restart-after=";
    private const PipeOptions RestartPipeOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private static readonly TimeSpan RestartConnectTimeout = TimeSpan.FromSeconds(30);

    internal static string RestartArguments(string executable, Guid id)
    {
        // When hosted by dotnet, the entry assembly must precede the application's one private argument.
        var argument = $"{RestartArgument}{id:N}";
        return string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"\"{typeof(Program).Assembly.Location}\" {argument}"
            : argument;
    }

    // Keep the pipe open through shutdown. Only establishing the handoff has a deadline;
    // the replacement must not abandon an instance that is still draining writes.
    internal static async Task<NamedPipeServerStream> StartReplacementAsync(IDesktopShell shell, TimeSpan? timeout = null)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing executable path.");
        var id = Guid.NewGuid();
        var pipe = new NamedPipeServerStream($"Kitopia.Restart.{id:N}", PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, RestartPipeOptions);
        try
        {
            shell.LaunchExecutable(executable, RestartArguments(executable, id), AppContext.BaseDirectory);
            using var deadline = new CancellationTokenSource(timeout ?? RestartConnectTimeout);
            await pipe.WaitForConnectionAsync(deadline.Token);
            // An unacknowledged connection (e.g. a late child after timeout) must not take over.
            await pipe.WriteAsync(new byte[] { 1 }, deadline.Token);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    internal static async Task WaitForPreviousInstanceAsync(string argument)
    {
        var id = Guid.ParseExact(argument.AsSpan(RestartArgument.Length), "N");
        using var pipe = new NamedPipeClientStream(".", $"Kitopia.Restart.{id:N}", PipeDirection.In, RestartPipeOptions);
        var signal = new byte[1];
        using (var deadline = new CancellationTokenSource(RestartConnectTimeout))
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(signal, deadline.Token).ConfigureAwait(false);
        }
        if (signal[0] != 1 || await pipe.ReadAsync(signal).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Invalid restart handoff.");
    }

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

        // A replacement must not forward its empty command to the still-running instance.
        if (args is [var argument] && argument.StartsWith(RestartArgument, StringComparison.Ordinal))
        {
            try { WaitForPreviousInstanceAsync(argument).GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                Logger.Error(error, "Could not acquire the restart handoff");
                Environment.ExitCode = 1;
                return;
            }
            args = [];
        }

        ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder()
            .WithExceptionHandler(new MyCoolObservableExceptionHandler())
            .WithPlatformServices()
            .BuildApp();

        var services = ConfigureServices();
        // Compatibility bridge for the SDK and remaining legacy callers.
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
            // Once the UI loop has failed, dispatcher-based cleanup can no longer be awaited.
            Environment.ExitCode = 1;
        }
        finally
        {
            LogManager.Logger.Dispose();
        }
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
#if WINDOWS
        Platform.Windows.ScreenCapture.CaptureWindowPlatform.Configure(buildAvaloniaApp);
#endif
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
