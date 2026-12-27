using System.Buffers;
using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Newtonsoft.Json.Linq;
using PluginCore;
using PluginCore.Notifications;
using Serilog;

namespace Kitopia.Desktop.Features.Services.MQTT;


/// <summary>
/// MQTT管理器，负责MQTT服务器的初始化和消息处理
/// MQTT manager responsible for MQTT server initialization and message handling
/// </summary>
public class MqttManager
{
    private const string ExplorerMenuTarget = "explorer-menu";
    private static ILogger Logger = LogManager.Logger.ForContext<MqttManager>();
        
    /// <summary>
    /// MQTT服务器实例 / MQTT server instance
    /// </summary>
    public static MqttServer? Server;
    public static int Port { get; private set; }
    public static TaskCompletionSource PluginsReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        
    private static FileStream? _portFile;
    private static IServiceProvider? _hostServices;
    private static IServiceProvider HostServices => _hostServices ?? ServiceManager.Services
        ?? throw new InvalidOperationException("应用服务尚未初始化。");

    /// <summary>
    /// 初始化MQTT服务器
    /// Initialize MQTT server
    /// </summary>
    /// <returns>异步任务 / Asynchronous task. Returns true if startup args were sent to another instance.</returns>
    public static async Task<bool> Init(string[] args, IServiceProvider? hostServices = null)
    {
        if (hostServices is not null) _hostServices = hostServices;
        _portFile = await AcquirePortFileAsync(KitopiaPaths.PortFilePath, args);
        if (_portFile is null) return true;
        try
        {
            _portFile.SetLength(0);
            var nowPort = 6600;
            restart:
            var mqttServerFactory = new MqttServerFactory();
            var mqttServerOptions = mqttServerFactory.CreateServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                .WithDefaultEndpointPort(nowPort).Build();
            Server = mqttServerFactory.CreateMqttServer(mqttServerOptions);
            Server.ClientConnectedAsync += Server_ClientConnectedAsync;
            Server.ClientDisconnectedAsync += Server_ClientDisconnectedAsync;
            Server.InterceptingPublishAsync += Server_InterceptingPublishAsync;

            try
            {
                await Server.StartAsync();
            }
            catch (Exception e) when (nowPort < IPEndPoint.MaxPort)
            {
                Server.ClientConnectedAsync -= Server_ClientConnectedAsync;
                Server.ClientDisconnectedAsync -= Server_ClientDisconnectedAsync;
                Server.InterceptingPublishAsync -= Server_InterceptingPublishAsync;
                Server.Dispose();
                nowPort++;
                Logger.Debug(e, "MQTT启动失败,尝试启动端口{Port}", nowPort);
                goto restart;
            }

            Port = nowPort;
            _portFile.Write(Encoding.UTF8.GetBytes(nowPort.ToString()));
            _portFile.Flush();
            return false;
        }
        catch
        {
            Server?.Dispose();
            Server = null;
            _portFile.Dispose();
            _portFile = null;
            throw;
        }
    }

    internal static async Task<FileStream?> AcquirePortFileAsync(string portFilePath, string[] args)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                // Keep one writer for the instance lifetime while allowing other instances to read its port.
                return new FileStream(portFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                try
                {
                    string portText;
                    using (var stream = new FileStream(portFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var reader = new StreamReader(stream))
                        portText = await reader.ReadToEndAsync(deadline.Token);

                    if (int.TryParse(portText, out var port) && port is > 0 and <= IPEndPoint.MaxPort)
                    {
                        using var client = new MqttClientFactory().CreateMqttClient();
                        var options = new MqttClientOptionsBuilder().WithTcpServer(IPAddress.Loopback.ToString(), port)
                            .WithTimeout(TimeSpan.FromSeconds(1)).Build();
                        var connection = await client.ConnectAsync(options, deadline.Token);
                        if (connection.ResultCode == MqttClientConnectResultCode.Success)
                        {
                            var result = StartupArgumentManager.Parse(args);
                            var payload = BuildActionPayload(result);
                            if (!string.IsNullOrWhiteSpace(result.ActionId))
                                payload["actionId"] = result.ActionId;
                            payload["type"] = (int)result.Action;
                            await client.PublishAsync(new MqttApplicationMessage
                            {
                                Topic = "test", Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload.ToString())),
                                QualityOfServiceLevel = MqttQualityOfServiceLevel.ExactlyOnce
                            }, deadline.Token);
                            return null;
                        }
                    }
                }
                catch (Exception forwardingException) when (forwardingException is IOException or
                    UnauthorizedAccessException or MqttCommunicationException or OperationCanceledException)
                {
                    if (deadline.IsCancellationRequested)
                        Logger.Warning(forwardingException, "无法将启动参数转发到现有实例，端口文件：{PortFilePath}", portFilePath);
                }

                // The owner may still be starting its broker, or may exit before publishing the port.
                if (deadline.IsCancellationRequested) throw;
                await Task.Delay(100);
            }
        }
    }

    public static async Task StopAsync()
    {
        try
        {
            if (Server is not null) await Server.StopAsync(new MqttServerStopOptions());
        }
        finally
        {
            Server?.Dispose();
            Server = null;
            Port = 0;
            _portFile?.Dispose();
            _portFile = null;
        }
    }
    
    // Static method to handle local args if we are the server
    public static async Task ProcessLocalArgs(string[] args, IServiceProvider? hostServices = null)
    {
        if (hostServices is not null) _hostServices = hostServices;
        var result = StartupArgumentManager.Parse(args);
        if (!string.IsNullOrWhiteSpace(result.ActionId))
        {
            var registry = HostServices.GetService<IActionRegistry>();
            var values = result.Values.Count > 0 ? result.Values : string.IsNullOrEmpty(result.Value)
                ? [] : [result.Value];
            await registry!.ExecuteAsync(result.ActionId, new ActionContext(ActionOrigin.Explorer,
                new Dictionary<string, object?> { ["files"] = values }));
            return;
        }

        if (result.Action == StartupAction.None ||
            result.Action == StartupAction.RepeatStartup && result.Value != ExplorerMenuTarget) return;
        await HandleAction(result.Action, BuildActionPayload(result));
    }

    private static async Task HandleAction(StartupAction action, JObject jObject)
    {
        var actionId = jObject["actionId"]?.ToString();
        if (!string.IsNullOrWhiteSpace(actionId))
        {
            await PluginsReady.Task;
            var inputValues = ExtractActionValues(jObject, jObject["value"]?.ToString() ?? string.Empty);
            await HostServices.GetRequiredService<IActionRegistry>().ExecuteAsync(actionId,
                new ActionContext(ActionOrigin.Explorer,
                    new Dictionary<string, object?> { ["files"] = inputValues }));
            return;
        }

        var searchFeature = HostServices.GetService<ISearchFeatureService>()!;
        var notifications = HostServices.GetService<INotificationService>();
        var value = jObject["value"]?.ToString() ?? string.Empty;
        var values = ExtractActionValues(jObject, value);

        switch (action)
        {
            case StartupAction.RepeatStartup when value == ExplorerMenuTarget:
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var navigation = HostServices.GetRequiredService<INavigationService>();
                    navigation.Navigate("settings/field/" + nameof(KitopiaConfig.checkKitopiaCompanion));
                    navigation.Open("window/main");
                });
                break;
            }
            case StartupAction.RepeatStartup:
            {
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (Application.Current!.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    {
                        if (desktop.MainWindow != null)
                        {
                            desktop.MainWindow.Show();
                            desktop.MainWindow.WindowState = WindowState.Normal;
                            HostServices.GetService<IWindowTool>()
                                .SetForegroundWindow(desktop.MainWindow.TryGetPlatformHandle().Handle);
                        }
                    }
                });
                break;
            }
            case StartupAction.PluginAdd:
            case StartupAction.DownloadPlugin:
            {
                var pluginSign = jObject.GetValue("pluginSign", StringComparison.OrdinalIgnoreCase)?.ToString();
                var version = jObject.GetValue("pluginVersion", StringComparison.OrdinalIgnoreCase)?.ToString()
                    ?? jObject.GetValue("version", StringComparison.OrdinalIgnoreCase)?.ToString();
                if (string.IsNullOrWhiteSpace(pluginSign))
                {
                    pluginSign = values.FirstOrDefault();
                    version ??= values.Skip(1).FirstOrDefault();
                }

                if (!string.IsNullOrWhiteSpace(pluginSign))
                {
                    var onlinePluginInfo = await PluginNetworkService.GetOnlinePluginInfo(pluginSign);
                    if (onlinePluginInfo == null)
                    {
                        notifications?.NotifyAsync(Lang.Get("lang.kitopia.url_operation_failed"),
                            Lang.Format("lang.kitopia.plugins.not_found", pluginSign), NotificationSeverity.Error);
                        break;
                    }

                    var versions = await PluginNetworkService.GetAvailableVersionsAsync(onlinePluginInfo.NameSign);
                    if (versions is null)
                    {
                        notifications?.NotifyAsync(Lang.Get("lang.kitopia.url_operation_failed"),
                            Lang.Format("lang.kitopia.unable_to_retrieve_versions_for_plugin_value", onlinePluginInfo.Name), NotificationSeverity.Warning);
                        break;
                    }

                    var candidate = PluginNetworkService.SelectInstallCandidate(versions, version);
                    if (candidate is null)
                    {
                        var reason = string.IsNullOrWhiteSpace(version)
                            ? Lang.Format("lang.kitopia.plugins.no_installable_version", onlinePluginInfo.Name)
                            : versions.FirstOrDefault(item => item.Version == version && item.CanDownloadOnCurrentPlatform) is { } rejected
                                ? $"{onlinePluginInfo.Name} v{version} · {rejected.CompatibilityText}"
                                : Lang.Format("lang.kitopia.cannot_download_value_value_try_a_version_compatible_with_this_system", onlinePluginInfo.Name, version);
                        notifications?.NotifyAsync(Lang.Get("lang.kitopia.url_operation_failed"), reason, NotificationSeverity.Warning);
                        break;
                    }

                    var supportSystems = string.Join(", ", candidate.AvailablePlatforms.Select(PluginInfoUiHelper.FormatPlatformName).Distinct());
                    var authorName = await PluginNetworkService.GetAuthorNameAsync(onlinePluginInfo.AuthorId)
                        ?? Lang.Format("lang.kitopia.users.default_name", onlinePluginInfo.AuthorId);
                    var request = new NoticeDialogRequest
                    {
                        Title = Lang.Format("lang.kitopia.plugins.install_title", onlinePluginInfo.Name),
                        Body = Lang.Format("lang.kitopia.plugins.install_details", onlinePluginInfo.NameSign,
                            onlinePluginInfo.DescriptionShort ?? onlinePluginInfo.Description ?? Lang.Get("lang.kitopia.no_summary"),
                            candidate.Version, supportSystems, authorName, onlinePluginInfo.DownloadCounts)
                            + Environment.NewLine + candidate.CompatibilityText,
                        Severity = NotificationSeverity.Info,
                        Actions =
                        [
                            new NotificationAction
                            {
                                Label = Lang.Get("lang.kitopia.install"),
                                IsPrimary = true,
                                Callback = () => _ = InstallPluginFromUrlAsync(onlinePluginInfo, candidate.Version)
                            },
                            new NotificationAction { Label = Lang.Get("lang.kitopia.cancel") }
                        ]
                    };

                    await ShowPluginInstallDialogAsync(request, notifications);
                }
                break;
            }
            case StartupAction.DownloadScenario:
            {
                if (!long.TryParse(value, out var scenarioId) || scenarioId <= 0) break;
                var version = jObject.GetValue("version", StringComparison.OrdinalIgnoreCase)?.ToString();
                if (string.IsNullOrWhiteSpace(version)) version = null;
                try
                {
                    var scenario = await ScenarioMarketService.GetScenarioAsync(scenarioId);
                    await ShowPluginInstallDialogAsync(new NoticeDialogRequest
                    {
                        Title = Lang.Format("lang.kitopia.scenarios.import_title", scenario.Name),
                        Body = Lang.Format("lang.kitopia.messages.value_author_value_version_value", scenario.Description, scenario.Author, version ?? Lang.Get("lang.kitopia.scenarios.auto_version")),
                        CanLightDismiss = true,
                        Actions =
                        [
                            new NotificationAction { Label = Lang.Get("lang.kitopia.import"), IsPrimary = true, Callback = () => _ = ImportScenarioFromUrlAsync(scenario.Id, version) },
                            new NotificationAction { Label = Lang.Get("lang.kitopia.cancel") }
                        ]
                    }, notifications);
                }
                catch (Exception exception)
                {
                    Logger.Error(exception, "无法获取市场情景 {ScenarioId}", scenarioId);
                    await notifications!.NotifyAsync(Lang.Get("lang.kitopia.scenario_import_failed"), exception.Message, NotificationSeverity.Error);
                }
                break;
            }
            case StartupAction.IndexAdd:
                if (!string.IsNullOrEmpty(value))
                {
                    searchFeature.AddToIndex(value);
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.index_operation"), Lang.Format("lang.kitopia.indexing.added", value));
                }
                break;
            case StartupAction.IndexRemove:
                if (!string.IsNullOrEmpty(value))
                {
                    searchFeature.RemoveFromIndex(value);
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.index_operation"), Lang.Format("lang.kitopia.indexing.removed", value));
                }
                break;
            case StartupAction.IndexCheck:
                if (!string.IsNullOrEmpty(value))
                {
                    var exists = searchFeature.IsIndexed(value);
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.index_status"), Lang.Format(exists ? "lang.kitopia.indexing.present" : "lang.kitopia.indexing.missing", value));
                }
                break;
            case StartupAction.PinAdd:
                if (!string.IsNullOrEmpty(value))
                {
                    searchFeature.SetPinned(value, true);
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.favorite_operation"), Lang.Format("lang.kitopia.favorites.added", value));
                }
                break;
            case StartupAction.PinRemove:
                if (!string.IsNullOrEmpty(value))
                {
                    searchFeature.SetPinned(value, false);
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.favorite_operation"), Lang.Format("lang.kitopia.favorites.removed", value));
                }
                break;
            case StartupAction.PinCheck:
                if (!string.IsNullOrEmpty(value))
                {
                    var pinned = searchFeature.IsPinned(value);
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.favorite_status"), Lang.Format(pinned ? "lang.kitopia.favorites.added" : "lang.kitopia.favorites.missing", value));
                }
                break;
            case StartupAction.PluginCheck:
                if (!string.IsNullOrEmpty(value))
                {
                    var info = PluginManager.GetPluginLocalInfoByPlgStr(value);
                    var installed = info != null;
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.plugin_status"), Lang.Format(installed ? "lang.kitopia.plugins.installed" : "lang.kitopia.plugins.not_installed", value));
                }
                break;
            case StartupAction.PluginRemove:
                if (!string.IsNullOrEmpty(value))
                {
                    var pluginInfo = PluginManager.GetPluginLocalInfoByPlgStr(value);
                    var pluginDisplayName = pluginInfo != null ? pluginInfo.PluginBaseInfo.Name : value;
                    var request = new NoticeDialogRequest
                    {
                        Title = Lang.Get("lang.kitopia.plugins.uninstall_title"),
                        Body = Lang.Format("lang.kitopia.plugins.uninstall_request", pluginDisplayName, value),
                        Severity = NotificationSeverity.Warning,
                        Actions =
                        [
                            new NotificationAction
                            {
                                Label = Lang.Get("lang.kitopia.confirm_uninstall"),
                                IsPrimary = true,
                                Callback = () =>
                                {
                                    PluginManager.DeletePlugin(value);
                                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.plugin_operation"), Lang.Format("lang.kitopia.plugins.uninstalled", pluginDisplayName), NotificationSeverity.Success);
                                }
                            },
                            new NotificationAction { Label = Lang.Get("lang.kitopia.cancel") }
                        ]
                    };
                    await ShowPluginInstallDialogAsync(request, notifications);
                }
                break;
            case StartupAction.LanFileShare:
            {
                var filePaths = values
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(path => path.Trim().Trim('"'))
                    .Where(File.Exists)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var lanFileShareWindow = HostServices.GetService<ILanFileShareWindow>();
                if (lanFileShareWindow == null)
                {
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.lan_sharing"), Lang.Get("lang.kitopia.the_sharing_window_is_unavailable"), NotificationSeverity.Warning);
                    break;
                }

                await Dispatcher.UIThread.InvokeAsync(() => lanFileShareWindow.Show(filePaths));

                if (filePaths.Count == 0)
                {
                    notifications?.NotifyAsync(Lang.Get("lang.kitopia.lan_sharing"), Lang.Get("lang.kitopia.no_files_available_to_send_were_found"), NotificationSeverity.Warning);
                }
            }
                break;
            case StartupAction.FileLocksmith:
            {
                var windowService = HostServices.GetService<IFileLocksmithWindow>();
                if (windowService != null)
                {
                    var targetList = values.Count > 0
                        ? values.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim().Trim('"')).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                        : string.IsNullOrWhiteSpace(value) ? [] : [value.Trim().Trim('"')];

                    string? rootDir = null;
                    List<string>? targetFiles = null;

                    if (targetList.Count == 1 && Directory.Exists(targetList[0]))
                    {
                        rootDir = targetList[0];
                    }
                    else if (targetList.Count > 0)
                    {
                        targetFiles = targetList;
                    }

                    await Dispatcher.UIThread.InvokeAsync(() => windowService.ShowForScope(rootDir, targetFiles));
                }
                break;
            }
            case StartupAction.Login:
            {
                var code = jObject["code"]?.ToString();
                var state = jObject["state"]?.ToString();
                if (string.IsNullOrWhiteSpace(code))
                {
                    code = value;
                }

                var accountService = HostServices.GetService<IAccountService>();
                if (accountService != null)
                {
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        await accountService.ExchangeCodeAndLoginAsync(code, state);
                    }
                    else
                    {
                        Logger.Warning("收到 Login 动作但未提供合法的 authorization_code，已拒绝");
                    }
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                        desktop.MainWindow != null)
                    {
                        desktop.MainWindow.Show();
                        desktop.MainWindow.WindowState = WindowState.Normal;
                        desktop.MainWindow.Activate();
                        var platformHandle = desktop.MainWindow.TryGetPlatformHandle();
                        if (platformHandle is not null)
                        {
                            HostServices.GetService<IWindowTool>()?.SetForegroundWindow(platformHandle.Handle);
                        }
                    }
                });
                break;
            }
            case StartupAction.ImageCompression:
            case StartupAction.VideoCompression:
            case StartupAction.BatchRename:
            {
                await PluginsReady.Task;
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (StartupArgumentManager.Handlers.TryGetValue(action, out var handler))
                        await handler(values);
                    else if (notifications != null)
                        await notifications.NotifyAsync(Lang.Get("lang.kitopia.action_failed"),
                            Lang.Format("lang.kitopia.plugins.not_installed", "KitopiaEx"), NotificationSeverity.Error);
                });
                break;
            }
        }
    }

    private static async Task ShowPluginInstallDialogAsync(NoticeDialogRequest request, INotificationService? notifications)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
                desktop.MainWindow is not { } mainWindow)
            {
                if (notifications is not null)
                {
                    await notifications.NotifyAsync(new NotificationMessage
                    {
                        Title = request.Title,
                        Body = request.Body,
                        Severity = request.Severity,
                        Duration = null,
                        Actions = request.Actions
                    });
                }
                return;
            }

            mainWindow.Show();
            mainWindow.WindowState = WindowState.Normal;
            mainWindow.Activate();
            var platformHandle = mainWindow.TryGetPlatformHandle();
            if (platformHandle is not null)
            {
                HostServices.GetService<IWindowTool>()?.SetForegroundWindow(platformHandle.Handle);
            }

            await HostServices.GetRequiredService<IPromptService>().ShowDialogAsync(mainWindow, request);
        });
    }

    private static async Task ImportScenarioFromUrlAsync(long id, string? version)
    {
        var notifications = HostServices.GetRequiredService<INotificationService>();
        try
        {
            var imported = await ScenarioMarketService.ImportAsync(id, version: version);
            await notifications.NotifyAsync(Lang.Get("lang.kitopia.scenario_imported"), imported.HasInit ? imported.Name : $"{imported.Name}：{imported.InitError}", NotificationSeverity.Success);
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "从 URL 导入情景失败 {ScenarioId}", id);
            await notifications.NotifyAsync(Lang.Get("lang.kitopia.scenario_import_failed"), exception.Message, NotificationSeverity.Error);
        }
    }

    private static async Task InstallPluginFromUrlAsync(OnlinePluginInfo plugin, string version)
    {
        var notifications = HostServices.GetRequiredService<INotificationService>();
        var installed = await PluginManager.DownloadPluginAndEnable(plugin.NameSign, version);
        await notifications.NotifyAsync(Lang.Get("lang.kitopia.url_operation"), Lang.Format(installed
            ? "lang.kitopia.plugins.install_succeeded"
            : "lang.kitopia.plugins.install_failed", plugin.Name),
            installed ? NotificationSeverity.Success : NotificationSeverity.Error);
    }

    private static JObject BuildActionPayload(StartupResult result)
    {
        var payload = new JObject
        {
            ["value"] = result.Value ?? string.Empty
        };

        if (result.Values.Count > 0)
        {
            payload["values"] = JArray.FromObject(result.Values);
        }

        foreach (var kv in result.Extras)
        {
            payload[kv.Key] = kv.Value;
        }

        return payload;
    }

    private static IReadOnlyList<string> ExtractActionValues(JObject payload, string fallbackValue)
    {
        if (payload["values"] is JArray array)
        {
            var values = array
                .Values<string>()
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path.Trim().Trim('"'))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (values.Count > 0)
            {
                return values;
            }
        }

        return StartupArgumentManager.UnpackValues(fallbackValue)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim().Trim('"'))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task Server_InterceptingPublishAsync(InterceptingPublishEventArgs arg)
    {
        if (arg.ApplicationMessage.Topic != "test") return;
        var s = Encoding.UTF8.GetString(arg.ApplicationMessage.Payload);
        Logger.Debug($"Publish {arg.ApplicationMessage.Topic} {s}");
        try
        {
            var jObject = JObject.Parse(s);
            var jToken = jObject["type"];
            var action = jToken != null ? (StartupAction)jToken.ToObject<int>() : StartupAction.None;

            if (action == StartupAction.RepeatStartup && (string?)jObject["value"] == ExplorerMenuTarget)
                await PluginsReady.Task;
            await HandleAction(action, jObject);
        }
        catch (Exception e)
        {
            Logger.Error( e,"来自URL的操作出现错误");
        }
    }

    private static async Task Server_ClientDisconnectedAsync(ClientDisconnectedEventArgs arg)
    {
        Logger.Debug($"Client {arg.ClientId} disconnected.");
    }

    private static async Task Server_ClientConnectedAsync(ClientConnectedEventArgs arg)
    {
        Logger.Debug($"Client {arg.ClientId} connected.");
    }
}
