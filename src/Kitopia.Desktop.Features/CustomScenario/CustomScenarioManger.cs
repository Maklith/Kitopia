using Kitopia.Feature.Localization;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using Serilog;

namespace Kitopia.Desktop.Features.CustomScenario;

public class CustomScenarioManger
{
    private sealed record ActionRegistration(CustomScenario Scenario, ActionDefinition Definition,
        IDisposable Token);

    private sealed class ExternalTriggerRegistration : IDisposable
    {
        private readonly CustomScenario _scenario;
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<string, bool?> _processesSeen = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Trigger, string Path), long> _lastSignalTicks = [];

        internal ExternalTriggerRegistration(CustomScenario scenario) => _scenario = scenario;

        internal void Register(ScenarioExternalTrigger rule)
        {
            if (rule.Kind == ScenarioExternalTriggerKind.Process)
                _processesSeen[rule.Value] = ScenarioExternalTrigger.IsProcessRunning(rule.Value);
            else
            {
                var token = _stop.Token;
                // Start local watches before Save returns. A disconnected share may block on open.
                _ = rule.Value.StartsWith(@"\\", StringComparison.Ordinal)
                    ? Task.Run(() => WatchAsync(rule, token), token)
                    : WatchAsync(rule, token);
            }
        }

        private async Task WatchAsync(ScenarioExternalTrigger rule, CancellationToken token)
        {
            var single = rule.Kind == ScenarioExternalTriggerKind.File;
            var directory = single ? Path.GetDirectoryName(rule.Value)! : rule.Value;
            var retrying = false;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (single && Directory.Exists(rule.Value)) throw new IOException("Expected a file, not a directory.");
                    using var watcher = new FileSystemWatcher(directory, single ? Path.GetFileName(rule.Value) : "*")
                    {
                        IncludeSubdirectories = !single,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
                    };
                    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
                    watcher.Error += (_, error) => failed.TrySetResult(error.GetException());
                    watcher.Changed += OnChanged;
                    watcher.Created += OnChanged;
                    watcher.Renamed += OnChanged;
                    token.ThrowIfCancellationRequested();
                    watcher.EnableRaisingEvents = true;
                    var error = await failed.Task.WaitAsync(token).ConfigureAwait(false);
                    Logger.Warning(error, "情景 {Scenario} 的文件监听中断: {Trigger}", _scenario.Name, rule.Trigger);
                    retrying = true;
                }
                catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    if (!retrying) Logger.Warning(error, "情景 {Scenario} 的文件监听注册失败: {Trigger}", _scenario.Name, rule.Trigger);
                    retrying = true;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }

            void OnChanged(object sender, FileSystemEventArgs args)
            {
                // A rename can match either the old or the new name. Only the destination counts.
                if (token.IsCancellationRequested || (single && !string.Equals(args.FullPath, rule.Value,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) ||
                    !File.Exists(args.FullPath)) return;
                var now = Environment.TickCount64;
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    var key = (rule.Trigger, args.FullPath);
                    if (_lastSignalTicks.TryGetValue(key, out var previous) && now - previous < 500) return;
                    _lastSignalTicks[key] = now;
                    Run(rule.Trigger);
                });
            }
        }

        internal void Tick()
        {
            var cutoff = Environment.TickCount64 - 500;
            foreach (var (key, ticks) in _lastSignalTicks)
                if (ticks <= cutoff) _lastSignalTicks.Remove(key);
            foreach (var (process, previous) in _processesSeen)
            {
                if (_stop.IsCancellationRequested) return;
                var running = ScenarioExternalTrigger.IsProcessRunning(process);
                if (running is null)
                {
                    // Preserve the last successful baseline. A first successful query still
                    // establishes state without emitting an edge.
                    continue;
                }

                _processesSeen[process] = running.Value;
                if (running.Value && previous == false)
                    Run(ScenarioExternalTrigger.Prefix(ScenarioExternalTriggerKind.Process) + process);
            }
        }

        private void Run(string trigger)
        {
            if (ExternalTriggerRegistrations.TryGetValue(_scenario.Uuid, out var current) &&
                ReferenceEquals(current.Registration, this)) _ = _scenario.RunExternal(trigger);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    private sealed record ExternalTriggerRegistrationEntry(CustomScenario Scenario,
        ExternalTriggerRegistration Registration, IReadOnlyList<string> Triggers);

    public static ObservableCollection<CustomScenario> CustomScenarios = new();
    private static readonly Dictionary<string, ActionRegistration> ActionRegistrations = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ExternalTriggerRegistrationEntry> ExternalTriggerRegistrations = new(StringComparer.Ordinal);
    private static ILogger Logger = LogManager.Logger.ForContext<CustomScenarioManger>();
    private static DispatcherTimer? _scheduleTimer;
    private static DispatcherTimer? _externalTriggerTimer;


    public static void Init()
    {
        WeakReferenceMessenger.Default.Unregister<string, string>("null", "CustomScenarioTrigger");
        WeakReferenceMessenger.Default.Register<string, string>("null", "CustomScenarioTrigger",
            (_, name) => RunTrigger(ResolveTriggerKey(name)));
        WeakReferenceMessenger.Default.Unregister<Type, string>("null", "CustomScenarioTrigger");
        WeakReferenceMessenger.Default.Register<Type, string>("null", "CustomScenarioTrigger",
            (_, type) => RunTrigger(ResolveTriggerKey(type)));

        LoadAll();
        WeakReferenceMessenger.Default.Send("Kitopia_SoftwareStarted", "CustomScenarioTrigger");
    }

    private static void RunTrigger(string? trigger)
    {
        if (trigger is null || ScenarioSchedule.IsReserved(trigger) || ScenarioExternalTrigger.IsReserved(trigger)) return;
        //设置当前线程最高优先级
        Thread.CurrentThread.Priority = ThreadPriority.Highest;
        StringBuilder sb = new();
        foreach (var customScenario in CustomScenarios.ToArray())
            if (customScenario.AutoTriggers.Contains(trigger))
            {
                sb.AppendLine(customScenario.Name);
                if (trigger == "Kitopia_SoftwareShutdown")
                    ThreadPool.QueueUserWorkItem(o => { customScenario.Run(onExit: true); });
                else
                    customScenario.Run();
            }

        if (sb.Length != 0)
        {
            var triggerName = CustomScenarioGlobe.Triggers.TryGetValue(trigger, out var info) ? Lang.Get(info.Name ?? trigger) : trigger;
            sb.Insert(0, Lang.Format("lang.kitopia.scenarios.triggered", triggerName));
            Logger.Information(sb.ToString());
            ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(Lang.Get("lang.kitopia.scenarios"),
                sb.ToString());
        }
        else
        {
            Logger.Information($"情景触发器\"{trigger}\"没有触发情景");
        }
    }

    internal static string? ResolveTriggerKey(string name)
    {
        if (CustomScenarioGlobe.Triggers.ContainsKey(name)) return name;
        var matches = CustomScenarioGlobe.Triggers.Keys
            .Where(key => key.EndsWith("_" + name, StringComparison.Ordinal))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static string? ResolveTriggerKey(Type type) =>
        CustomScenarioGlobe.Triggers.FirstOrDefault(pair => pair.Value.TriggerType == type).Key;

    private static void RegisterAction(CustomScenario scenario)
    {
        var registry = ServiceManager.Services.GetRequiredService<IActionRegistry>();
        var definition = scenario.Definition;
        if (ActionRegistrations.TryGetValue(scenario.Uuid, out var current) &&
            ReferenceEquals(current.Scenario, scenario) && DefinitionsEqual(current.Definition, definition))
            return;

        UnregisterAction(scenario.Uuid);
        ActionRegistrations[scenario.Uuid] = new ActionRegistration(scenario, definition,
            registry.Register(scenario));
    }

    private static void ReplaceScenarioInstance(CustomScenario scenario)
    {
        var normalizedTriggers = scenario.AutoTriggers.Select(ScenarioExternalTrigger.Canonicalize).ToArray();
        if (!scenario.AutoTriggers.SequenceEqual(normalizedTriggers)) scenario.AutoTriggers = [.. normalizedTriggers];
        scenario.CommitTriggers(DateTimeOffset.UtcNow);
        foreach (var previous in CustomScenarios.Where(existing => existing.Uuid == scenario.Uuid &&
                     !ReferenceEquals(existing, scenario)).ToArray())
        {
            UnregisterAction(previous.Uuid);
            UnregisterExternalTriggers(previous.Uuid);
            previous.UnRegisterHotKey();
            previous.Dispose();
            CustomScenarios.Remove(previous);
        }

        if (!CustomScenarios.Contains(scenario)) CustomScenarios.Add(scenario);
        RegisterAction(scenario);
        RegisterExternalTriggers(scenario);
    }

    private static void RegisterExternalTriggers(CustomScenario scenario)
    {
        var triggers = scenario.AutoTriggers.Where(ScenarioExternalTrigger.IsReserved).Distinct().ToArray();
        if (ExternalTriggerRegistrations.TryGetValue(scenario.Uuid, out var existing) &&
            ReferenceEquals(existing.Scenario, scenario) && existing.Triggers.SequenceEqual(triggers))
            return;

        UnregisterExternalTriggers(scenario.Uuid);
        if (triggers.Length == 0) return;
        var registration = new ExternalTriggerRegistration(scenario);
        ExternalTriggerRegistrations[scenario.Uuid] = new(scenario, registration, triggers);
        foreach (var trigger in triggers)
            if (ScenarioExternalTrigger.TryParse(trigger, out var rule)) registration.Register(rule);
    }

    private static void UnregisterExternalTriggers(string uuid)
    {
        if (!ExternalTriggerRegistrations.Remove(uuid, out var entry)) return;
        entry.Registration.Dispose();
    }

    private static void ProcessExternalTriggers()
    {
        foreach (var entry in ExternalTriggerRegistrations.Values.ToArray())
        {
            try { entry.Registration.Tick(); }
            catch (Exception error) { Logger.Warning(error, "检查情景外部进程触发器失败: {Scenario}", entry.Scenario.Name); }
        }
    }

    private static bool DefinitionsEqual(ActionDefinition left, ActionDefinition right) =>
        left.Id == right.Id && left.Name == right.Name && left.Description == right.Description &&
        left.Category == right.Category && left.IconSymbol == right.IconSymbol && left.Order == right.Order &&
        left.Surfaces == right.Surfaces && left.Inputs.SequenceEqual(right.Inputs);

    private static void UnregisterAction(string uuid)
    {
        if (!ActionRegistrations.Remove(uuid, out var registration)) return;
        registration.Token.Dispose();
    }

    private static void LoadAll()
    {
        Directory.CreateDirectory(KitopiaPaths.CustomScenariosDirectory);

        var info = new DirectoryInfo(KitopiaPaths.CustomScenariosDirectory);
        foreach (var fileInfo in info.GetFiles())
            if (fileInfo.Extension == ".json")
                Load(fileInfo);

        Logger.Debug($"加载情景信息完成共{CustomScenarios.Count}情景被识别");
        if (_scheduleTimer == null)
        {
            _scheduleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.UIThread);
            _scheduleTimer.Tick += ScheduleTick;
        }
        _scheduleTimer.Interval = UntilNextMinute();
        _scheduleTimer.Start();
        if (_externalTriggerTimer == null)
        {
            _externalTriggerTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.UIThread)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _externalTriggerTimer.Tick += (_, _) => ProcessExternalTriggers();
        }
        _externalTriggerTimer.Start();
    }

    private static void ScheduleTick(object? sender, EventArgs args)
    {
        if (sender is not DispatcherTimer { IsEnabled: true } timer) return;
        foreach (var scenario in CustomScenarios.ToArray())
        {
            try { _ = scenario.RunScheduled(DateTimeOffset.UtcNow); }
            catch (Exception error) { Logger.Error(error, "情景定时触发失败: {Scenario}", scenario.Name); }
        }
        timer.Interval = UntilNextMinute();
    }

    private static TimeSpan UntilNextMinute() =>
        TimeSpan.FromTicks(TimeSpan.TicksPerMinute - DateTimeOffset.UtcNow.UtcTicks % TimeSpan.TicksPerMinute)
        + TimeSpan.FromMilliseconds(100);

    public static void UnloadAll()
    {
        UnloadAllAsync().GetAwaiter().GetResult();
    }

    public static async Task UnloadAllAsync()
    {
        _scheduleTimer?.Stop();
        _externalTriggerTimer?.Stop();
        foreach (var registration in ExternalTriggerRegistrations.Values)
            registration.Registration.Dispose();
        ExternalTriggerRegistrations.Clear();
        foreach (var registration in ActionRegistrations.Values) registration.Token.Dispose();
        ActionRegistrations.Clear();
        foreach (var customScenario in CustomScenarios) {
            customScenario.UnRegisterHotKey();
            await customScenario.DisposeAsync();
        }

        CustomScenarios.Clear();
    }

    public static void Reload()
    {
        UnloadAll();
        LoadAll();
    }

    public static void Load(FileInfo fileInfo)
    {
        var fileInfoName = fileInfo.Name.Replace(".json", "");
        if (CustomScenarios.Any(e => e.Uuid == fileInfoName)) return;

        string? json = null;
        try
        {
            json = File.ReadAllText(fileInfo.FullName);
            var deserializeObject = JsonSerializer.Deserialize<CustomScenario>(json, ConfigManger.DefaultOptions);

            deserializeObject.OnDeserialized();


            deserializeObject.IsRunning = false;


            foreach (var deserializeObjectNode in deserializeObject.Nodes) deserializeObjectNode.ConnectorInit();
            if (deserializeObject.VerifyGraph()) deserializeObject.InitHotKey();
            ReplaceScenarioInstance(deserializeObject);
        }
        catch (CustomScenarioLoadFromJsonException e1)
        {
            var name = fileInfoName;
            Logger.Error(e1, "情景文件 {Path} 加载失败", fileInfo.FullName);
            using (var document = JsonDocument.Parse(json!))
                if (document.RootElement.TryGetProperty(nameof(CustomScenario.Name), out var property))
                    name = property.GetString() ?? fileInfoName;

            switch (e1.FailedType)
            {
                case CustomScenarioLoadFromJsonFailedType.插件未找到:
                {
                    var content = Lang.Format("lang.kitopia.messages.file_value_required_plugin_value_is_missing", fileInfo.FullName, e1.PluginName);
                    var dialog = new DialogContent
                    {
                        Title = Lang.Format("lang.kitopia.messages.unable_to_load_custom_scenario_value", name),
                        Content = content,
                        PrimaryButtonText = Lang.Get("lang.kitopia.install_automatically_from_the_market"),
                        CloseButtonText = Lang.Get("lang.kitopia.got_it"),
                        PrimaryAction = async () =>
                        {
                            var pluginIntegration = ServiceManager.Services
                                .GetRequiredService<ICustomScenarioPluginIntegration>();
                            var onlinePluginInfo = await pluginIntegration
                                .GetOnlinePluginAsync(e1.PluginName);
                            if (onlinePluginInfo is null)
                            {
                                ServiceManager.Services.GetService<IToastService>().Show(Lang.Get("lang.kitopia.automatic_plugin_download_failed"),
                                    $"未找到插件:{e1.PluginName}");
                                return;
                            }

                            var downloadPluginOnline = await pluginIntegration.DownloadAndEnableAsync(
                                onlinePluginInfo.NameSign,
                                onlinePluginInfo.Version);

                            if (downloadPluginOnline)
                                ServiceManager.Services.GetService<IToastService>()
                                    .Show(Lang.Get("lang.kitopia.plugin_downloaded_automatically"), Lang.Format("lang.kitopia.messages.downloaded_and_enabled_value", onlinePluginInfo.Name));
                            else
                                ServiceManager.Services.GetService<IToastService>().Show(Lang.Get("lang.kitopia.automatic_plugin_download_failed"),
                                    Lang.Format("lang.kitopia.messages.unable_to_download_plugin_value", e1.PluginName));
                        }
                    };
                    ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(
                        dialog.ToToastRequest());
                    break;
                }
                case CustomScenarioLoadFromJsonFailedType.插件未启用:
                {
                    var pluginIntegration = ServiceManager.Services
                        .GetRequiredService<ICustomScenarioPluginIntegration>();
                    var pluginByPlgStr = pluginIntegration.GetInstalledPlugin(e1.PluginName);

                    if (pluginByPlgStr is null)
                    {
                        break;
                    }

                    var content =
                        Lang.Format("lang.kitopia.messages.file_value_required_plugin_value_is_disabled", fileInfo.FullName, pluginByPlgStr.Name);

                    var dialog = new DialogContent
                    {
                        Title = Lang.Format("lang.kitopia.messages.unable_to_load_custom_scenario_value", name),
                        Content = content,
                        PrimaryButtonText = Lang.Get("lang.kitopia.enable_this_plugin"),
                        CloseButtonText = Lang.Get("lang.kitopia.got_it"),
                        PrimaryAction = async () => { await pluginIntegration.EnablePluginAsync(e1.PluginName); }
                    };
                    ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(
                        dialog.ToToastRequest());
                    break;
                }
                case CustomScenarioLoadFromJsonFailedType.方法未找到:
                {
                    var content =
                        Lang.Format("lang.kitopia.messages.file_value_required_plugin_method_is_missing_plugin_value_method_value_update_the_plugin_or_edit_this_node", fileInfo.FullName, e1.PluginName, e1.MethodName);
                    var dialog = new DialogContent
                    {
                        Title = Lang.Format("lang.kitopia.messages.unable_to_load_custom_scenario_value", name),
                        Content = content,
                        CloseButtonText = Lang.Get("lang.kitopia.got_it")
                    };
                    ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(
                        dialog.ToToastRequest());
                    break;
                }
                case CustomScenarioLoadFromJsonFailedType.类未找到:
                {
                    break;
                }
                case CustomScenarioLoadFromJsonFailedType.类的序列化转换器未找到:
                {
                    var content = Lang.Format("lang.kitopia.messages.file_value_missing_serializer_for_value_it_may_belong_to_a_plugin", fileInfo.FullName, e1.PluginName);

                    var dialog = new DialogContent
                    {
                        Title = Lang.Format("lang.kitopia.messages.unable_to_load_custom_scenario_value", name),
                        Content = content,
                        CloseButtonText = Lang.Get("lang.kitopia.got_it")
                    };
                    ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(
                        dialog.ToToastRequest());
                    break;
                }
                default:
                    break;
            }
            CustomScenarios.Add(new CustomScenario
            {
                Name = name,
                Uuid = fileInfoName,
                HasInit = false,
                InitError = e1.FailedType switch
                {
                    CustomScenarioLoadFromJsonFailedType.插件未找到 => $"缺少插件：{e1.PluginName}",
                    CustomScenarioLoadFromJsonFailedType.插件未启用 => $"插件未启用：{e1.PluginName}",
                    CustomScenarioLoadFromJsonFailedType.方法未找到 => $"方法未找到：{e1.MethodName}",
                    CustomScenarioLoadFromJsonFailedType.类未找到 => $"类型未找到：{e1.MethodName}",
                    CustomScenarioLoadFromJsonFailedType.类的序列化转换器未找到 =>
                        $"缺少序列化转换器：{e1.PluginName}",
                    _ => e1.FailedType.ToString()
                },
                IsActive = false
            });
        }
        catch (Exception e)
        {
            Logger.Error(e,"错误");
            var content = Lang.Format("lang.kitopia.messages.unable_to_load_scenario_file_value_the_file_may_be_corrupted", fileInfo.FullName);
            var dialog = new DialogContent
            {
                Title = Lang.Format("lang.kitopia.messages.unable_to_load_custom_scenario_value", fileInfo.Name),
                Content = content,
                CloseButtonText = Lang.Get("lang.kitopia.got_it"),
                PrimaryAction = () => { }
            };
            ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(
                dialog.ToToastRequest());
            CustomScenarios.Add(new CustomScenario
            {
                Name = fileInfo.Name,
                Uuid = fileInfoName,
                IsRunning = false,
                HasInit = false,
                InitError = "加载失败疑似文件已损坏",
                IsActive = false
            });
        }
    }


    public static bool Save(CustomScenario scenario)
    {
        var normalizedTriggers = scenario.AutoTriggers.Select(ScenarioExternalTrigger.Canonicalize).ToArray();
        if (!scenario.AutoTriggers.SequenceEqual(normalizedTriggers)) scenario.AutoTriggers = [.. normalizedTriggers];
        if (scenario.AutoTriggers.Any(trigger =>
                (ScenarioSchedule.IsReserved(trigger) && !ScenarioSchedule.TryParse(trigger, out _)) ||
                (ScenarioExternalTrigger.IsReserved(trigger) &&
                 !ScenarioExternalTrigger.TryParse(trigger, out _)))) return false;
        if (!scenario.HasInit && scenario.AutoTriggers.Any(trigger =>
                ScenarioSchedule.IsReserved(trigger) || ScenarioExternalTrigger.IsReserved(trigger))) scenario.VerifyGraph();

        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            var j = JsonSerializer.Serialize(scenario, ConfigManger.DefaultOptions);
            File.WriteAllText(temporaryPath, j);
            File.Move(temporaryPath, path, true);
            var wasRegistered = CustomScenarios.Contains(scenario);
            ReplaceScenarioInstance(scenario);
            if (!wasRegistered)
            {
                try { scenario.InitHotKey(); }
                catch (Exception e)
                {
                    Logger.Error(e, "情景已保存，但快捷键注册失败: {Scenario}", scenario.Name);
                    ServiceManager.Services.GetService<IToastService>()?.Show(
                        Lang.Get("lang.kitopia.hotkey_registration_failed"), Lang.Format("lang.kitopia.messages.scenario_value_saved_check_its_hotkey_settings", scenario.Name));
                }
            }
            scenario.NotifySaved();
            return true;
        }

        catch (CustomScenarioLoadFromJsonException e)
        {
            Logger.Error(e, "情景保存失败: {Scenario}", scenario.Name);
            switch (e.FailedType)
            {
                case CustomScenarioLoadFromJsonFailedType.类的序列化转换器未找到:
                {
                    var content = Lang.Format("lang.kitopia.messages.unable_to_save_scenario_value_missing_serializer_for_value_it_may_belong_to_a_plugin", scenario.Name, e.PluginName);

                    var dialog = new DialogContent
                    {
                        Title = Lang.Format("lang.kitopia.messages.unable_to_save_custom_scenario_value", scenario.Name),
                        Content = content,
                        CloseButtonText = Lang.Get("lang.kitopia.got_it")
                    };
                    ServiceManager.Services.GetService<IToastService>()?.Show(dialog.ToToastRequest());
                    break;
                }
                default:
                    ServiceManager.Services.GetService<IToastService>()?.Show(
                        Lang.Get("lang.kitopia.scenario_save_failed"), Lang.Format("lang.kitopia.messages.unable_to_save_scenario_value_value", scenario.Name, e.FailedType));
                    break;
            }
            return false;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Logger.Error(e, "情景保存失败: {Scenario}", scenario.Name);
            ServiceManager.Services.GetService<IToastService>()?.Show(
                Lang.Get("lang.kitopia.scenario_save_failed"), Lang.Format("lang.kitopia.messages.unable_to_save_scenario_value_value", scenario.Name, e.Message));
            return false;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); }
                catch (IOException e) { Logger.Warning(e, "清理情景临时文件失败: {Path}", temporaryPath); }
                catch (UnauthorizedAccessException e) { Logger.Warning(e, "清理情景临时文件失败: {Path}", temporaryPath); }
            }
        }
    }


    public static async Task RemoveAsync(CustomScenario scenario)
    {
        // A delayed confirmation must not delete a replacement with the same UUID.
        if (!CustomScenarios.Contains(scenario)) return;
        File.Delete(KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid));
        UnregisterScenario(scenario);
        await scenario.DisposeAsync();
    }

    private static void UnregisterScenario(CustomScenario scenario)
    {
        UnregisterAction(scenario.Uuid);
        UnregisterExternalTriggers(scenario.Uuid);
        scenario.UnRegisterHotKey();
        CustomScenarios.Remove(scenario);
        ConfigManger.Save();
    }

    public static void UnloadWhichUseThePlugin(string plugStr)
    {
        UnloadWhichUseThePluginAsync(plugStr).GetAwaiter().GetResult();
    }

    public static async Task UnloadWhichUseThePluginAsync(string plugStr)
    {
        for (var i = CustomScenarios.Count - 1; i >= 0; i--)
            if (CustomScenarios[i].IsUseThePlugin(plugStr))
            {
                var customScenario = CustomScenarios[i];
                UnregisterAction(customScenario.Uuid);
                UnregisterExternalTriggers(customScenario.Uuid);
                customScenario.UnRegisterHotKey();
                await customScenario.DisposeAsync();
                CustomScenarios.RemoveAt(i);
            }
    }

    public static void Reload(CustomScenario scenario)
    {
        if (!CustomScenarios.Contains(scenario)) return;
        UnregisterScenario(scenario);
        scenario.Dispose();
        var configF = new FileInfo(KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid));
        if (configF.Exists) Load(configF);
    }

    public static void ReCheck(bool onlyError = true)
    {
        var toRemove = new List<CustomScenario>();
        if (onlyError)
            foreach (var customScenario in CustomScenarios.Where(e => !e.HasInit))
                toRemove.Add(customScenario);
        else
            foreach (var customScenario in CustomScenarios)
                toRemove.Add(customScenario);

        foreach (var customScenario in toRemove)
        {
            if (customScenario.IsRunning) customScenario.Stop();

            Reload(customScenario);
        }

        LoadAll();
    }
}
