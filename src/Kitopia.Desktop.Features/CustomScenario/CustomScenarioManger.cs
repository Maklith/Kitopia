using Kitopia.Feature.Localization;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using PluginCore.Notifications;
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
                _processesSeen[rule.Value] = ScenarioExternalTrigger.IsProcessRunning(rule.Value, false, out _);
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
                var occurred = DateTimeOffset.Now;
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    var key = (rule.Trigger, args.FullPath);
                    if (_lastSignalTicks.TryGetValue(key, out var previous) && now - previous < 500) return;
                    _lastSignalTicks[key] = now;
                    Run(rule.Trigger, new ScenarioRunInputs
                    {
                        TriggerKind = single ? "file" : "directory", TriggerTime = occurred,
                        Path = args.FullPath, Change = args.ChangeType
                    });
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
                var running = ScenarioExternalTrigger.IsProcessRunning(process, previous == false, out var start);
                if (running is null)
                {
                    // Preserve the last successful baseline. A first successful query still
                    // establishes state without emitting an edge.
                    continue;
                }

                _processesSeen[process] = running.Value;
                if (start != null)
                    Run(ScenarioExternalTrigger.Prefix(ScenarioExternalTriggerKind.Process) + process, start);
            }
        }

        private void Run(string trigger, ScenarioRunInputs inputs)
        {
            if (ExternalTriggerRegistrations.TryGetValue(_scenario.Uuid, out var current) &&
                ReferenceEquals(current.Registration, this)) _ = _scenario.RunExternal(trigger, inputs);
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
        // Shutdown is dispatched and awaited by the host, never by the generic plugin event bus.
        if (trigger is null or "Kitopia_SoftwareShutdown" || ScenarioSchedule.IsReserved(trigger) || ScenarioExternalTrigger.IsReserved(trigger)) return;
        // Plugins can raise events on worker threads; editor state belongs to the UI thread.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RunTrigger(trigger));
            return;
        }
        StringBuilder sb = new();
        foreach (var customScenario in CustomScenarios.ToArray())
            if (customScenario.RunTrigger(trigger) != null) sb.AppendLine(customScenario.Name);

        if (sb.Length != 0)
        {
            var triggerName = CustomScenarioGlobe.Triggers.TryGetValue(trigger, out var info) ? Lang.Get(info.Name ?? trigger) : trigger;
            sb.Insert(0, Lang.Format("lang.kitopia.scenarios.triggered", triggerName));
            Logger.Information(sb.ToString());
            ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(Lang.Get("lang.kitopia.scenarios"),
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
        var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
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
            if (!previous.IsOffline) previous.UnRegisterHotKey();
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

        // A scenario action can refer to another file enumerated later in the same directory.
        foreach (var graph in CustomScenarios.Where(item => !item.HasInit && item.Nodes.Count >= 2))
            if (graph.VerifyGraph()) graph.InitHotKey();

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
            if (!customScenario.IsOffline) customScenario.UnRegisterHotKey();
            await customScenario.DisposeAsync();
        }

        CustomScenarios.Clear();
    }

    public static void Reload()
    {
        UnloadAll();
        LoadAll();
    }

    internal static CustomScenario ReadGraph(JsonObject root)
    {
        var compatibility = ScenarioDependencies.Inspect(root);
        if (!compatibility.IsCompatible) throw new ScenarioCompatibilityException(compatibility);
        CustomScenario? graph = null;
        try
        {
            graph = root.Deserialize<CustomScenario>(ConfigManger.DefaultOptions) ?? throw new JsonException();
            if (graph.AutoDependencyNames is null) throw new JsonException(nameof(graph.AutoDependencyNames));
            if (root["FormatVersion"]?.GetValue<int>() is 2 or ScenarioDependencies.CurrentFormat)
            {
                graph.Dependencies.Remove("Kitopia");
                if (root["LegacyProductVersion"] is { } legacy) graph.Dependencies["Kitopia"] = legacy.GetValue<string>();
                graph.CreatedWith = root["CreatedWith"]?.Deserialize<ScenarioOrigin>();
                ScenarioDependencies.RestoreExplicitRanges(graph, root);
            }
            graph.OnDeserialized();
            graph.IsRunning = false;
            foreach (var node in graph.Nodes) node.ConnectorInit();
            return graph;
        }
        catch (CustomScenarioLoadFromJsonException error)
        {
            graph?.Dispose();
            var name = error.PluginName;
            var message = error.FailedType switch
            {
                CustomScenarioLoadFromJsonFailedType.插件未找到 => $"{name}: {Lang.Get("lang.kitopia.plugins.dependency_missing")}",
                CustomScenarioLoadFromJsonFailedType.插件未启用 => $"{name}: {Lang.Get("lang.kitopia.disabled")}",
                CustomScenarioLoadFromJsonFailedType.类的序列化转换器未找到 =>
                    Lang.Format("lang.kitopia.messages.file_value_missing_serializer_for_value_it_may_belong_to_a_plugin", root["Name"], name),
                _ => Lang.Format(name is "kitopiaex" or "Kitopia" ? "lang.kitopia.scenarios.bundled_method" :
                    "lang.kitopia.scenarios.stale_method", name, error.MethodName)
            };
            throw new ScenarioCompatibilityException(new(compatibility.Dependencies, [new("BINDING_FAILED", name, message)]));
        }
        catch
        {
            graph?.Dispose();
            throw;
        }
    }

    internal static void RegisterImported(CustomScenario graph, byte[] definition)
    {
        if (graph.IsOffline) throw new InvalidOperationException(graph.InitError);
        graph.DefinitionFileVersion = Convert.ToHexString(SHA256.HashData(definition));
        try
        {
            graph.InitHotKey();
            ReplaceScenarioInstance(graph);
        }
        catch
        {
            if (CustomScenarios.Contains(graph)) UnregisterScenario(graph);
            throw;
        }
    }

    public static void Load(FileInfo fileInfo)
    {
        var uuid = Path.GetFileNameWithoutExtension(fileInfo.Name);
        if (CustomScenarios.Any(e => e.Uuid == uuid)) return;
        var name = uuid;
        JsonObject? root = null;
        try
        {
            var definition = File.ReadAllBytes(fileInfo.FullName);
            using var reader = new StreamReader(new MemoryStream(definition, writable: false));
            root = JsonNode.Parse(reader.ReadToEnd(),
                documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
                ?? throw new JsonException();
            name = root["Name"]?.GetValue<string>() ?? uuid;
            var graph = ReadGraph(root);
            graph.DefinitionFileVersion = Convert.ToHexString(SHA256.HashData(definition));
            graph.RestoreLocalState();
            if (graph.VerifyGraph()) graph.InitHotKey();
            ReplaceScenarioInstance(graph);
        }
        catch (Exception error)
        {
            Logger.Error(error, "情景文件 {Path} 加载失败", fileInfo.FullName);
            var result = (error as ScenarioCompatibilityException)?.Compatibility;
            var message = result?.Message ?? Lang.Format(
                "lang.kitopia.messages.unable_to_load_scenario_file_value_the_file_may_be_corrupted", fileInfo.FullName) +
                Environment.NewLine + error.Message;
            var failed = new CustomScenario { Name = name, Uuid = uuid, HasInit = false, InitError = message, IsActive = false };
            // A corrupt or unsupported document remains a non-editable failure.
            if (root != null && result != null && CanEditOffline(result))
            {
                try
                {
                    if (root["Uuid"]?.GetValue<string>() != uuid) throw new JsonException("Uuid");
                    _ = new OfflineScenarioGraph(root);
                    failed.Description = root["Description"]?.GetValue<string>() ?? "";
                    failed.RestoreLocalState();
                    failed.OfflineDocument = root;
                }
                catch (Exception invalid) when (invalid is JsonException or FormatException or InvalidOperationException or ArgumentException)
                {
                    Logger.Warning(invalid, "情景文件 {Path} 无法安全编辑", fileInfo.FullName);
                }
            }
            CustomScenarios.Add(failed);
            var actions = new List<NotificationAction>();
            if (result?.CanRepair == true)
            {
                actions.Add(new NotificationAction
                {
                    Label = Lang.Get("lang.kitopia.scenarios.repair_dependencies"),
                    IsPrimary = true,
                    Callback = async () =>
                    {
                        if (!CustomScenarios.Contains(failed)) return;
                        try
                        {
                            // The notification can outlive an offline edit or a plugin change.
                            var current = failed.OfflineDocument is { } document ? ScenarioDependencies.Inspect(document) : result;
                            if (!current.IsCompatible && !await current.RepairAsync()) return;
                            await Dispatcher.UIThread.InvokeAsync(() => Reload(failed));
                        }
                        catch (Exception exception)
                        {
                            ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(
                                Lang.Get("lang.kitopia.plugin_installation_failed"), exception.Message, NotificationSeverity.Error);
                        }
                    }
                });
            }
            actions.Add(new NotificationAction { Label = Lang.Get("lang.kitopia.got_it") });
            _ = ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(new NotificationMessage
            {
                Title = Lang.Format("lang.kitopia.messages.unable_to_load_custom_scenario_value", name),
                Body = message,
                Severity = NotificationSeverity.Error,
                Duration = null,
                IsDismissible = false,
                Actions = actions
            });
        }
    }

    internal static bool CanEditOffline(ScenarioCompatibility result) => !result.IsCompatible &&
        result.Issues.All(issue => issue.Code is "MISSING" or "DISABLED" or "INCOMPATIBLE" or "INCOMPLETE" or
            "NODE_MISSING" or "BINDING_FAILED" or "HOST_INCOMPATIBLE" or "STALE_PLUGIN");

    // Only the explicit offline choice after verified download and failed strict preflight uses this path.
    internal static CustomScenario ImportOfflineDraft(JsonObject root, ScenarioCompatibility compatibility,
        CancellationToken cancellationToken = default)
    {
        if (!CanEditOffline(compatibility)) throw new ScenarioCompatibilityException(compatibility);
        cancellationToken.ThrowIfCancellationRequested();
        var document = root.DeepClone().AsObject();
        var uuid = ScenarioMarketService.PrepareImport(document);
        document.Remove("LastRun");
        document.Remove("RunHotKey");
        document.Remove("StopHotKey");
        document.Remove("IsRunning");
        _ = new OfflineScenarioGraph(document);
        var scenario = new CustomScenario
        {
            Uuid = uuid, Name = document["Name"]!.GetValue<string>(), Description = document["Description"]?.GetValue<string>() ?? "",
            HasInit = false, IsActive = false, InitError = compatibility.Message, OfflineDocument = document
        };
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(document, ConfigManger.DefaultOptions);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(KitopiaPaths.CustomScenariosDirectory);
            WriteDefinition(scenario, json);
            CustomScenarios.Add(scenario);
            return scenario;
        }
        catch
        {
            scenario.Dispose();
            throw;
        }
    }

    internal static void SaveOffline(CustomScenario scenario, JsonObject original, OfflineScenarioGraph draft)
    {
        if (!ReferenceEquals(scenario.OfflineDocument, original) || !CustomScenarios.Contains(scenario))
            throw new IOException(Lang.Get("lang.kitopia.scenarios.file_changed"));
        var root = draft.Root;
        var name = root["Name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name)) throw new JsonException(Lang.Get("lang.kitopia.enter_a_scenario_name"));
        if (root["Uuid"]?.GetValue<string>() != scenario.Uuid) throw new JsonException("Uuid");
        var committed = root.DeepClone().AsObject();
        // Preserve the original wire format and opaque values until a strict load can migrate them.
        WriteDefinition(scenario, JsonSerializer.SerializeToUtf8Bytes(committed, ConfigManger.DefaultOptions), original);
        scenario.OfflineDocument = committed;
        scenario.Name = name;
        scenario.Description = committed["Description"]?.GetValue<string>() ?? "";
    }

    public static bool Save(CustomScenario scenario)
    {
        if (scenario.IsOffline || !scenario.HasInit && scenario.Nodes.Count == 0 ||
            CustomScenarios.Any(item => item.IsOffline && item.Uuid == scenario.Uuid)) return false;
        if (string.IsNullOrWhiteSpace(scenario.Name))
        {
            ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(
                Lang.Get("lang.kitopia.scenario_save_failed"), Lang.Get("lang.kitopia.enter_a_scenario_name"), NotificationSeverity.Warning);
            return false;
        }
        var normalizedTriggers = scenario.AutoTriggers.Select(ScenarioExternalTrigger.Canonicalize).ToArray();
        if (!scenario.AutoTriggers.SequenceEqual(normalizedTriggers)) scenario.AutoTriggers = [.. normalizedTriggers];
        if (scenario.AutoTriggers.Any(trigger =>
                (ScenarioSchedule.IsReserved(trigger) && !ScenarioSchedule.TryParse(trigger, out _)) ||
                (ScenarioExternalTrigger.IsReserved(trigger) &&
                 !ScenarioExternalTrigger.TryParse(trigger, out _)))) return false;

        var persisted = false;
        try
        {
            WriteDefinition(scenario, ScenarioDependencies.Serialize(scenario));
            persisted = true;
            scenario.VerifyGraph();
            var wasRegistered = CustomScenarios.Contains(scenario);
            ReplaceScenarioInstance(scenario);
            if (!wasRegistered)
            {
                try { scenario.InitHotKey(); }
                catch (Exception e)
                {
                    Logger.Error(e, "情景已保存，但快捷键注册失败: {Scenario}", scenario.Name);
                    ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(
                        Lang.Get("lang.kitopia.hotkey_registration_failed"), Lang.Format("lang.kitopia.messages.scenario_value_saved_check_its_hotkey_settings", scenario.Name), NotificationSeverity.Warning);
                }
            }
            scenario.NotifySaved();
            return true;
        }
        catch (Exception e) when (persisted)
        {
            // Rolling back the editor now would leave its graph out of sync with the committed file.
            Logger.Error(e, "情景已保存，但更新运行时注册或通知失败: {Scenario}", scenario.Name);
            try
            {
                ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(
                    Lang.Get("lang.kitopia.scenario_information_saved"),
                    Lang.Format("lang.kitopia.scenarios.runtime_update_failed", scenario.Name),
                    NotificationSeverity.Warning);
            }
            catch (Exception error) { Logger.Warning(error, "无法显示情景保存提醒"); }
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

                    _ = ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(new NotificationMessage
                    {
                        Title = Lang.Format("lang.kitopia.messages.unable_to_save_custom_scenario_value", scenario.Name),
                        Body = content,
                        Severity = NotificationSeverity.Error,
                        Duration = null,
                        IsDismissible = false,
                        Actions = [new NotificationAction { Label = Lang.Get("lang.kitopia.got_it") }]
                    });
                    break;
                }
                default:
                    ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(
                        Lang.Get("lang.kitopia.scenario_save_failed"), Lang.Format("lang.kitopia.messages.unable_to_save_scenario_value_value", scenario.Name, e.FailedType), NotificationSeverity.Error);
                    break;
            }
            return false;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ScenarioCompatibilityException)
        {
            Logger.Error(e, "情景保存失败: {Scenario}", scenario.Name);
            ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(
                Lang.Get("lang.kitopia.scenario_save_failed"), Lang.Format("lang.kitopia.messages.unable_to_save_scenario_value_value", scenario.Name, e.Message), NotificationSeverity.Error);
            return false;
        }
    }

    internal static bool HasCurrentDefinition(CustomScenario scenario)
    {
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        if (scenario.DefinitionFileVersion is not { } version) return !File.Exists(path);
        try { return version == DefinitionVersion(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string DefinitionVersion(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static void WriteDefinition(CustomScenario scenario, byte[] json, JsonObject? original = null)
    {
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var expected = scenario.DefinitionFileVersion;
        var version = Convert.ToHexString(SHA256.HashData(json));
        try
        {
            File.WriteAllBytes(temporaryPath, json);
            if (original != null)
            {
                // Offline documents compare structurally, but pin the exact bytes accepted for this commit.
                var bytes = File.ReadAllBytes(path);
                using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
                var current = JsonNode.Parse(reader.ReadToEnd(),
                    documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (!JsonNode.DeepEquals(original, current)) throw new IOException(Lang.Get("lang.kitopia.scenarios.file_changed"));
                expected = Convert.ToHexString(SHA256.HashData(bytes));
            }
            else if (!scenario.IsOffline)
            {
                if (!HasCurrentDefinition(scenario)) throw new IOException(Lang.Get("lang.kitopia.scenarios.file_changed"));
                scenario.PersistLocalState();
            }

            if (expected == null)
                File.Move(temporaryPath, path);
            else
            {
                var backup = Path.ChangeExtension(temporaryPath, ".bak");
                if (DefinitionVersion(path) != expected) throw new IOException(Lang.Get("lang.kitopia.scenarios.file_changed"));
                try { File.Replace(temporaryPath, path, backup); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException && File.Exists(backup))
                {
                    // A failed replace can already have moved the original to the backup.
                    throw new IOException(error.Message + Environment.NewLine + backup, error);
                }
                ConfirmDefinitionReplacement(path, backup, expected, version);
            }
            scenario.DefinitionFileVersion = scenario.IsOffline ? null : version;
        }
        finally { DeleteTemporaryFile(temporaryPath); }
    }

    internal static void ConfirmDefinitionReplacement(string path, string backup, string expected, string version)
    {
        var draft = Path.ChangeExtension(backup, ".draft");
        try
        {
            var replaced = DefinitionVersion(backup);
            if (DefinitionVersion(path) == version)
            {
                if (replaced == expected)
                {
                    DeleteTemporaryFile(backup);
                    return;
                }

                // A pathname check is not a CAS. Inspect what was actually moved, and never
                // overwrite a newer file that appears during recovery. Keep both copies on failure.
                File.Move(path, draft);
                var restore = draft;
                try
                {
                    if (DefinitionVersion(draft) == version) restore = backup;
                }
                finally { File.Move(restore, path); }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException(RecoveryMessage(), error);
        }
        throw new IOException(RecoveryMessage());

        string RecoveryMessage() => string.Join(Environment.NewLine,
            new[] { Lang.Get("lang.kitopia.scenarios.file_changed"), path, backup, draft }
                .Where(item => item != backup && item != draft || File.Exists(item)));
    }

    private static void DeleteTemporaryFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(error, "清理情景临时文件失败: {Path}", path);
        }
    }


    public static async Task RemoveAsync(CustomScenario scenario)
    {
        // A delayed confirmation must not delete a replacement with the same UUID.
        if (!CustomScenarios.Contains(scenario)) return;
        File.Delete(KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid));
        scenario.DeleteLocalState();
        UnregisterScenario(scenario);
        await scenario.DisposeAsync();
    }

    private static void UnregisterScenario(CustomScenario scenario)
    {
        UnregisterAction(scenario.Uuid);
        UnregisterExternalTriggers(scenario.Uuid);
        if (!scenario.IsOffline) scenario.UnRegisterHotKey();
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
            if (!CustomScenarios[i].IsOffline && CustomScenarios[i].IsUseThePlugin(plugStr))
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
        if (!CustomScenarios.Contains(scenario) || scenario.IsOffline &&
            ServiceManager.Services?.GetService<ITaskEditorOpenService>()?.IsEditing(scenario) == true) return;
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
