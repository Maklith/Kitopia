using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.DeviceCommunication;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Startup;

internal sealed class DesktopLifetime(IServiceProvider services) : IDesktopLifetime
{
    private readonly CancellationTokenSource _stopping = new();
    private TaskCompletionSource? _exit;
    public CancellationToken Stopping => _stopping.Token;

    public Task RestartAsync() => ExitAsync(0, restart: true);
    public Task ExitAsync(int exitCode = 0) => ExitAsync(exitCode, restart: false);

    private async Task ExitAsync(int exitCode, bool restart)
    {
        // A shutdown scenario or plugin callback may itself await ExitAsync/RestartAsync.
        // Waiting for the outer exit here would make the host wait for its own completion.
        if (Stopping.IsCancellationRequested) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _exit, completion, null) is { } existing)
        {
            await existing.Task;
            return;
        }

        try
        {
            using var replacement = restart
                ? await Program.StartReplacementAsync(services.GetRequiredService<IDesktopShell>())
                : null;
            await StopServicesAsync(exitCode);
            LogManager.Logger.Information("程序退出");
            LogManager.Logger.Dispose();
            Environment.Exit(exitCode);
        }
        catch (Exception error) when (restart && !Stopping.IsCancellationRequested)
        {
            LogManager.Logger.Error(error, "Could not start a replacement process; keeping the current instance running.");
            Interlocked.Exchange(ref _exit, null);
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    internal async Task StopServicesAsync(int exitCode = 0, TimeSpan? scenarioTimeout = null)
    {
        // Resolve each participant inside its own failure boundary, including during a partial startup.
        await Stop("cancellation", () => _stopping.CancelAsync());
        await Stop("MQTT", () =>
        {
            if (services.GetService<IStartupMessageBroker>() is not { } broker) return null;
            MqttManager.PluginsReady.TrySetCanceled();
            return broker.StopAsync();
        });
        await Stop("MCP", () => (services.GetService<IMcpServer>() as IAsyncDisposable)?.DisposeAsync().AsTask());
        var hostStopped = false;
        await Stop("plugins and scenarios", () => services.GetService<IPluginManger>() is null
            ? null : Dispatcher.UIThread.InvokeAsync(() => PluginManager.ShutdownAsync(
                exitCode == 0 ? scenarioTimeout ?? TimeSpan.FromSeconds(10) : null, StopHostAsync)));
        // Partial startup or dispatcher failure must not skip the independent host steps.
        if (!hostStopped) await StopHostAsync();
        await Stop("device communication", () => services.GetService<IDeviceCommunicationRuntime>()?.StopAsync());
        await Stop("notifications", () =>
        {
            services.GetService<INotificationLifecycle>()?.Shutdown();
            return null;
        });

        async Task StopHostAsync()
        {
            await Stop("selection translation", () =>
            {
                services.GetService<ISelectionTranslationService>()?.Stop();
                return null;
            });
            await Stop("index", () =>
            {
                services.GetService<IIndexService>()?.CancelIndexing();
                return services.GetService<IIndexMaintenanceService>()?.StopBackgroundIndexingAsync();
            });
            await Stop("configuration", () =>
            {
                // Save changes made by shutdown scenarios while plugin settings are still registered.
                services.GetService<IConfigService>()?.Save();
                return null;
            });
            hostStopped = true;
        }

        static async Task Stop(string name, Func<Task?> stop)
        {
            try
            {
                if (stop() is { } task) await task;
            }
            catch (Exception error)
            {
                LogManager.Logger.Error(error, "Failed to stop {Participant}", name);
            }
        }
    }
}
