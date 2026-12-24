using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Mcp;

namespace Kitopia.Desktop.Mcp;

public sealed class McpServerHost(IServiceProvider desktopServices) : IMcpServer, IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private McpHttpServer? _server;
    private ScenarioTools? _tools;
    private bool _disposed;

    public bool IsRunning => _server is not null;
    public string? Error { get; private set; }

    public Task RestartAsync() => ReconfigureAsync(dispose: false);

    public ValueTask DisposeAsync() => new(ReconfigureAsync(dispose: true));

    private async Task ReconfigureAsync(bool dispose)
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = dispose;
            Error = null;
            await StopAsync();
            if (dispose || !McpAccess.Enabled) return;

            _tools = new ScenarioTools(desktopServices);
            _server = new McpHttpServer(_tools, McpAccess.Port, McpAccess.Token);
        }
        catch (Exception exception)
        {
            Error = exception.GetType().Name;
            await StopAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopAsync()
    {
        var server = _server;
        var tools = _tools;
        _server = null;
        _tools = null;
        try
        {
            if (server is not null)
                await server.DisposeAsync();
        }
        finally
        {
            if (tools is not null)
                await Dispatcher.UIThread.InvokeAsync(tools.Dispose);
        }
    }
}
