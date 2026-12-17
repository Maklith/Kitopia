using System;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Kitopia.Desktop.Features.Mcp;

namespace Kitopia.Desktop.Mcp;

public sealed class McpServerHost(IServiceProvider desktopServices) : IMcpServer, IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private WebApplication? _server;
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
            _server = await StartTransportAsync(_tools, McpAccess.Port, McpAccess.Token);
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
            {
                await using (server)
                {
                    await server.StopAsync();
                }
            }
        }
        finally
        {
            if (tools is not null)
                await Dispatcher.UIThread.InvokeAsync(tools.Dispose);
        }
    }

    internal static async Task<WebApplication> StartTransportAsync(ScenarioTools tools, int port, string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));

        // No appsettings, environment URLs, forwarded headers or default logging providers.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            options.Limits.MaxConcurrentConnections = 8;
            options.Limits.MaxRequestBodySize = 256 * 1024;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        });
        builder.Services.AddRouting();
        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools(typeof(ScenarioTools).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => method.IsDefined(typeof(McpServerToolAttribute)))
                .Select(method => McpServerTool.Create(method, tools)));

        var app = builder.Build();
        try
        {
            app.Use(async (context, next) =>
            {
                var headers = context.Request.Headers;
                var host = context.Request.Host.Value;
                var portSuffix = context.Connection.LocalPort == 80 && context.Request.Host.Port is null
                    ? "" : $":{context.Connection.LocalPort}";
                if ((host != $"127.0.0.1{portSuffix}" &&
                     !string.Equals(host, $"localhost{portSuffix}", StringComparison.OrdinalIgnoreCase)) ||
                    (headers.ContainsKey("Origin") &&
                     (headers.Origin is not [string origin] ||
                      !string.Equals(origin, $"http://{host}", StringComparison.OrdinalIgnoreCase))))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                if (headers.Authorization is not [string authorization] ||
                    !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                    !CryptographicOperations.FixedTimeEquals(tokenHash,
                        SHA256.HashData(Encoding.UTF8.GetBytes(authorization[7..]))))
                {
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                using var request = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted, app.Lifetime.ApplicationStopping);
                context.RequestAborted = request.Token;
                await next(context);
            });
            app.UseRouting();
            app.MapMcp("/mcp");
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }
}
