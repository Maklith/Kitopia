using Kitopia.Feature.Localization;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Reflection;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.Notifications;
using PluginCore.Onnx;
using Serilog;
using PluginKitopia = PluginCore.Kitopia;

namespace Kitopia.Desktop.Features.Services.Plugin;

public static class PluginManager
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext(typeof(PluginManager));
    private static IReadOnlyList<PluginLocalInfo> AllPluginInfos = Array.Empty<PluginLocalInfo>();
    private static readonly ConcurrentDictionary<string, Plugin> EnablePlugins = new();
    private static readonly ReadOnlyDictionary<string, Plugin> EnabledView = new(EnablePlugins);
    private static readonly ConcurrentDictionary<string, PluginDownloadProgress> ActiveDownloads = new(StringComparer.OrdinalIgnoreCase);
    public static IReadOnlyDictionary<string, PluginDownloadProgress> Downloads => ActiveDownloads;
    private static readonly Dictionary<string, (WeakReference Context, bool Succeeded)> PendingUnloads = new();
    private static IServiceProvider? _hostServices;
    internal static IServiceProvider? HostServices => _hostServices ?? ServiceManager.Services;
    // All mutations run on the UI dispatcher. Shutdown closes admission before awaiting the current transaction.
    private static TaskCompletionSource? _operation;
    private static Task? _shutdown;

    public static Task InitAsync(CancellationToken cancellationToken = default) => InitAsync(null, cancellationToken);

    public static async Task InitAsync(IServiceProvider? hostServices, CancellationToken cancellationToken = default)
    {
        if (_shutdown is not null) return;
        var services = hostServices ?? ServiceManager.RequiredServices;
        _hostServices = services;
        PluginKitopia.ServiceProvider = services;
        PluginKitopia.ISearchItemTool = services.GetRequiredService<ISearchItemTool>();
        PluginKitopia.IClipboardService = services.GetRequiredService<IClipboardService>();
        PluginKitopia.Notifications = services.GetRequiredService<INotificationService>();
        PluginKitopia.WindowFeedback = services.GetRequiredService<IWindowFeedbackService>();
        PluginKitopia.Prompts = services.GetRequiredService<IPromptService>();
        PluginKitopia.TypeNames = CustomScenarioGlobe.TypeNames;
        // Older plugin binaries read this optional SDK field instead of TypeNames.
        typeof(PluginKitopia).GetField("_i18n", BindingFlags.Public | BindingFlags.Static)
            ?.SetValue(null, PluginKitopia.TypeNames);
        PluginKitopia.ToolTipConverters = CustomScenarioGlobe.ToolTipConverters;
        PluginKitopia.JsonConverters = CustomScenarioGlobe.JsonConverters;
        PluginKitopia.InferenceSessionManager = services.GetRequiredService<IInferenceSessionManager>();
        PluginKitopia.Logger = LogManager.Logger;
        await RunOperationAsync(async () =>
        {
            RefreshInstalled(handleRemovals: true);
            // A failed removal in an older version may have deleted the manifest before the locked DLL.
            foreach (var directory in Directory.GetDirectories(KitopiaPaths.PluginsDirectory))
            {
                if (Path.GetFileName(directory).StartsWith('.')) continue;
                var marker = Path.Combine(directory, ".update");
                if (!File.Exists(marker)) continue;
                var name = AllPluginInfos.FirstOrDefault(info =>
                    string.Equals(Path.TrimEndingDirectorySeparator(info.Path), directory, StringComparison.OrdinalIgnoreCase))
                    ?.ToPlgString() ?? Path.GetFileName(directory);
                try
                {
                    var version = (await File.ReadAllTextAsync(marker, cancellationToken)).Trim();
                    var package = await DownloadPackageAsync(name, version, cancellationToken);
                    if (await ApplyAsync(name, package,
                            ConfigManger.Config.EnabledPluginInfos.Any(item => item.NameSign == name), cancellationToken))
                        File.Delete(marker);
                }
                catch (Exception exception) { Logger.Error(exception, "启动时更新插件 {Plugin} 失败，保留更新标记", name); }
            }
            await EnableConfiguredPluginsAsync(cancellationToken);
            return true;
        }, refreshScenarios: static () => false);
    }

    internal static async Task EnableConfiguredPluginsAsync(CancellationToken cancellationToken)
    {
        // The first successful root synchronizes manifest metadata for the entire configured list.
        // Later roots only need another commit if they add a dependency or change an installation.
        var synchronized = new HashSet<string>();
        foreach (var name in ConfigManger.Config.EnabledPluginInfos.Select(info => info.NameSign).ToArray())
        {
            if (EnablePlugins.ContainsKey(name)) continue;
            try { await ApplyAsync(name, null, true, cancellationToken, startupConfigured: synchronized); }
            catch (Exception exception)
            {
                Logger.Error(exception, "启动插件 {Plugin} 失败", name);
                if (GetPluginLocalInfoByPlgStr(name) is { } info)
                {
                    info.LoadFailed = true;
                    info.LoadFailedReason = exception.Message;
                }
            }
        }
    }

    public static PluginLocalInfo? GetPluginLocalInfoByPlgStr(string plgStr)
    {
        return AllPluginInfos.FirstOrDefault(e => e.ToPlgString() == plgStr);
    }

    public static PluginLocalInfo? GetPluginLocalInfoOnlyOnEnableByPlgStr(string plgStr)
    {
        return EnablePlugins.TryGetValue(plgStr, out var value) && !value.IsStopping ? value.PluginInfo : null;
    }

    public static PluginBaseInfo? GetPluginBaseInfoByType(Type type)
    {
        var firstOrDefault = EnablePlugins.FirstOrDefault((e) => e.Value.IsPluginAssembly(type.Assembly));
        if (firstOrDefault.Value is null) return null;
        return firstOrDefault.Value.PluginInfo.PluginBaseInfo;
    }

    public static bool IsTypeFromThePlugin(Type type, string pluginName)
    {
        var firstOrDefault = EnablePlugins.FirstOrDefault((e) => e.Key == pluginName);
        if (firstOrDefault.Value is null) return false;
        return firstOrDefault.Value.IsPluginAssembly(type.Assembly);
    }

    public static IEnumerable<PluginLocalInfo> GetPluginLocalInfos()
    {
        return AllPluginInfos;
    }

    public static IReadOnlyDictionary<string, Plugin> GetEnablePlugins()
    {
        return EnabledView;
    }

    public static IServiceProvider GetServiceProvider(string plgStr)
    {
        return EnablePlugins[plgStr].ServiceProvider ?? throw new ObjectDisposedException(plgStr);
    }

    public static MethodInfo GetMethodInfo(string plgStr, string methodAbsolutelyName, string? methodId = null)
    {
        var plugin = EnablePlugins[plgStr];
        ObjectDisposedException.ThrowIf(plugin.IsStopping, plugin);
        return plugin.GetMethod(methodAbsolutelyName, methodId) ??
               throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.方法未找到, plgStr,
                   methodAbsolutelyName);
    }

    public static Type GetType(string[] strings)
    {
        if (EnablePlugins.TryGetValue(strings[0], out var value) && !value.IsStopping)
            return value.GetType(strings[1]) ??
                   throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.类未找到, strings[0],
                       strings[1]);

        throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.插件未找到, strings[0],
            strings[1]);
    }

    public static Task<bool> EnablePluginAsync(string pluginSign, CancellationToken cancellationToken = default) =>
        RunOperationAsync(() => ApplyAsync(pluginSign, null, true, cancellationToken));

    internal static Task<bool> RepairScenarioAsync(ScenarioRepair repair, CancellationToken cancellationToken) =>
        RunOperationAsync(() => ApplyAsync(string.Empty, null, true, cancellationToken, repair),
            refreshScenarios: () => repair.Applying);

    private static async Task<bool> RunOperationAsync(Func<Task<bool>> operation, Func<bool>? refreshScenarios = null)
    {
        // An action cannot await a transaction which may in turn have to drain that same action.
        if (ActionRegistry.IsExecutingPluginAction) return false;
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => RunOperationAsync(operation, refreshScenarios));
        if (_shutdown is not null) return false;
        if (_operation is not null)
        {
            HostServices?.GetService<INotificationService>()?.NotifyAsync(Lang.Get("lang.kitopia.plugin_operation_in_progress"), Lang.Get("lang.kitopia.wait_for_the_current_plugin_operation_to_finish"), NotificationSeverity.Warning);
            return false;
        }
        var completion = _operation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var semanticWasAvailable = false;
        try
        {
            semanticWasAvailable = EmbeddingGemmaModelPackage.IsComplete();
            return await operation();
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception exception)
        {
            Logger.Error(exception, "插件操作失败");
            HostServices?.GetService<INotificationService>()?.NotifyAsync(Lang.Get("lang.kitopia.plugin_operation_failed"), exception.Message, NotificationSeverity.Error);
            return false;
        }
        finally
        {
            try
            {
                foreach (var progress in ActiveDownloads.Values)
                    ReportDownloadProgress(progress with { IsDownloading = false });
                foreach (var info in AllPluginInfos) info.NotifyStatusChanged();
                WeakReferenceMessenger.Default.Send(new PluginsReloaded());
                if (_shutdown is null && refreshScenarios?.Invoke() != false)
                {
                    CustomScenarioManger.ReCheck(true);
                    if (!semanticWasAvailable && EmbeddingGemmaModelPackage.IsComplete())
                        HostServices?.GetService<IIndexMaintenanceService>()?.QueueBackgroundIndexing();
                }
            }
            catch (Exception exception) { Logger.Error(exception, "刷新插件界面或情景失败"); }
            finally
            {
                _operation = null;
                completion.SetResult();
            }
        }
    }

    public static Task ShutdownAsync(TimeSpan? scenarioTimeout = null, Func<Task>? beforePluginUnload = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        return _shutdown ??= ShutdownCoreAsync(scenarioTimeout, beforePluginUnload);
    }

    private static async Task ShutdownCoreAsync(TimeSpan? scenarioTimeout, Func<Task>? beforePluginUnload)
    {
        // Publish the shutdown task before any callback can reenter shutdown or start another operation.
        await Task.Yield();
        if (_operation is { } running) await running.Task;
        if (scenarioTimeout is { } timeout)
        {
            try { await RunShutdownScenariosAsync(timeout); }
            catch (Exception exception) { Logger.Error(exception, "退出时运行情景失败"); }
        }
        // UnloadAllAsync stops both dispatcher timers and external watches before draining runs.
        try { await CustomScenarioManger.UnloadAllAsync(); }
        catch (Exception exception) { Logger.Error(exception, "退出时卸载情景失败"); }

        if (beforePluginUnload is not null) await beforePluginUnload();
        var (sorted, cyclic) = PluginDependencyService.SafeTopologicalSort(
            EnablePlugins.Values.Select(plugin => plugin.PluginInfo).ToList());
        foreach (var info in sorted.Concat(cyclic).Reverse())
        {
            try { await UnloadCoreAsync(info, verifyCollection: false); }
            catch (Exception exception) { Logger.Error(exception, "退出时卸载插件 {Plugin} 失败", info.ToPlgString()); }
        }
        _hostServices = null;
    }

    private static async Task RunShutdownScenariosAsync(TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        await Task.WhenAll(CustomScenarioManger.CustomScenarios.ToArray().Select(RunAsync));

        async Task RunAsync(CustomScenario.CustomScenario scenario)
        {
            try
            {
                if (scenario.RunTrigger("Kitopia_SoftwareShutdown") is not { } run) return;
                try { await run.WaitAsync(deadline.Token); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    if (run.IsCompleted || !scenario.IsLatestRun(run)) return;
                    Logger.Warning("退出情景 {Scenario} 超时，请求停止", scenario.Name);
                    scenario.Stop();
                }
            }
            catch (Exception exception) { Logger.Error(exception, "退出情景 {Scenario} 执行失败", scenario.Name); }
        }
    }

    private static bool SameContract(PluginLocalInfo current, PluginLocalInfo info) =>
        current.ToPlgString() == info.ToPlgString() && current.PluginBaseInfo.Main == info.PluginBaseInfo.Main &&
        current.PluginBaseInfo.Version == info.PluginBaseInfo.Version &&
        current.PluginBaseInfo.ManifestVersion == info.PluginBaseInfo.ManifestVersion &&
        current.PluginBaseInfo.SdkVersion == info.PluginBaseInfo.SdkVersion &&
        current.HostCompatibilityError == info.HostCompatibilityError &&
        current.PluginBaseInfo.Dependencies.SequenceEqual(info.PluginBaseInfo.Dependencies) &&
        (current.PluginBaseInfo.OptionalDependencies ?? []).SequenceEqual(info.PluginBaseInfo.OptionalDependencies ?? []) &&
        current.IsPlatformCompatible == info.IsPlatformCompatible &&
        current.SupportedPlatforms.SequenceEqual(info.SupportedPlatforms, StringComparer.Ordinal);

    private static void RefreshInstalled(bool handleRemovals = false)
    {
        var discovered = PluginDiscoveryService.DiscoverPlugins(KitopiaPaths.PluginsDirectory, handleRemovals);
        var old = AllPluginInfos.ToDictionary(info => info.ToPlgString());
        for (var index = 0; index < discovered.Count; index++)
        {
            var info = discovered[index];
            if (old.TryGetValue(info.ToPlgString(), out var current) && current.Path == info.Path && current.FullPath == info.FullPath &&
                SameContract(current, info))
                discovered[index] = current;
            discovered[index].UnloadFailed = PendingUnloads.TryGetValue(info.ToPlgString(), out var pending) &&
                                             (!pending.Succeeded || pending.Context.IsAlive);
        }
        // Publish a complete snapshot so readers cannot observe a partially rescanned list.
        AllPluginInfos = discovered.AsReadOnly();
    }

    internal static async Task EnableOneAsync(PluginLocalInfo info)
    {
        var name = info.ToPlgString();
        if (EnablePlugins.ContainsKey(name)) return;
        if (!info.IsCompatible)
        {
            info.LoadFailed = true;
            info.LoadFailedReason ??= PluginDiscoveryService.CreateUnsupportedPlatformMessage(info.SupportedPlatforms);
            throw new InvalidOperationException(info.LoadFailedReason);
        }
        if (PendingUnloads.TryGetValue(name, out var previous))
        {
            if (!previous.Succeeded || previous.Context.IsAlive)
                throw new InvalidOperationException(Lang.Format("lang.kitopia.messages.plugin_value_could_not_be_unloaded_restart_before_enabling_it", info.PluginBaseInfo.Name));
            PendingUnloads.Remove(name);
            info.UnloadFailed = false;
        }
        ValidateDependencies(info, AllPluginInfos, EnablePlugins.Keys);
        var plugin = new Plugin(info, HostServices, EnabledView);
        try
        {
            plugin.Load();
            EnablePlugins[name] = plugin;
            plugin.Enable();
            foreach (var enabled in EnablePlugins.Values)
                if (enabled != plugin) enabled.RefreshOptionalDependencies(name);
            info.LoadFailed = false;
            info.LoadFailedReason = null;
        }
        catch (Exception exception)
        {
            EnablePlugins.TryRemove(name, out _);
            var cleanup = await plugin.UnloadAsync();
            PendingUnloads[name] = cleanup;
            info.UnloadFailed = !cleanup.Succeeded || cleanup.Context.IsAlive;
            info.LoadFailed = true;
            info.LoadFailedReason = exception.Message;
            throw;
        }
    }

    internal static void ValidateDependencies(PluginLocalInfo info, IEnumerable<PluginLocalInfo> available,
        IEnumerable<string> enabled)
    {
        if (info.HostCompatibilityError is { } error) throw new InvalidOperationException(error);
        var (valid, errors) = PluginDependencyService.CheckDependencies(
            available.Where(static item => item.IsCompatible).Select(item => item.PluginBaseInfo),
            info.PluginBaseInfo.Dependencies,
            enabled);
        if (!valid) throw new InvalidOperationException($"插件 {info.PluginBaseInfo.Name} 依赖检查失败：" +
            string.Join("；", errors.Select(error => error.Key == "Kitopia"
                ? $"Kitopia：{error.Value}（当前 {ConfigManger.Version}，要求 {info.PluginBaseInfo.Dependencies[error.Key]}）"
                : $"{error.Key}：{error.Value}")));
    }

    internal static async Task<bool> UnloadCoreAsync(PluginLocalInfo info, bool verifyCollection = true)
    {
        var name = info.ToPlgString();
        if (EnablePlugins.TryGetValue(name, out var plugin))
        {
            plugin.BeginStop();
            foreach (var enabled in EnablePlugins.Values)
                if (enabled != plugin) enabled.RefreshOptionalDependencies(name, removing: true);
            var cleanup = await plugin.UnloadAsync();
            EnablePlugins.TryRemove(name, out _);
            if (!verifyCollection) return cleanup.Succeeded;
            PendingUnloads[name] = cleanup;
        }
        if (PendingUnloads.TryGetValue(name, out var pending))
        {
            // Unload only requests collection. Yield so cleanup frames can unwind and finalizers can run.
            // Bound verification: a retained plugin must fail instead of silently starting another instance.
            for (var attempt = 0; attempt < 10 && pending.Context.IsAlive; attempt++)
            {
                await Task.Delay(50);
                GC.Collect();
            }
            info.UnloadFailed = !pending.Succeeded || pending.Context.IsAlive;
        }
        else
        {
            info.UnloadFailed = false;
        }
        if (!info.UnloadFailed) PendingUnloads.Remove(name);
        else Logger.Warning("插件 {Plugin} 动态卸载失败，清理成功：{CleanupSucceeded}，程序集上下文仍存活：{ContextAlive}，需要重启",
            name, pending.Succeeded, pending.Context.IsAlive);
        return !info.UnloadFailed;
    }

    private static List<PluginLocalInfo> GetAffectedPlugins(PluginLocalInfo target)
    {
        var dependents = new HashSet<PluginLocalInfo> { target };
        PluginDependencyService.GetAllDependentPlugins(target, AllPluginInfos, dependents);
        var (sorted, cyclic) = PluginDependencyService.SafeTopologicalSort(dependents.ToList());
        sorted.AddRange(cyclic);
        sorted.Reverse();
        return sorted;
    }

    private static async Task<bool> PrepareDependenciesAsync(PluginLocalInfo? root,
        Dictionary<string, PluginLocalInfo> candidates, List<PluginPackage> packages,
        Dictionary<string, Dictionary<string, string>> requirements, HashSet<string> visited,
        HashSet<string> visiting, CancellationToken cancellationToken, ScenarioRepair? repair)
    {
        // A scenario is a single root with several requirements, not a sequence of plugin transactions.
        var name = root?.ToPlgString() ?? string.Empty;
        var dependencies = root is null ? repair!.Scenario.Dependencies : root.PluginBaseInfo.Dependencies;
        if (visiting.Contains(name)) throw new InvalidOperationException($"插件依赖存在循环：{name}");
        if (visited.Contains(name)) return false;
        visiting.Add(name);
        foreach (var (dependency, range) in dependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (dependency == "Kitopia") continue;
            if (visiting.Contains(dependency)) throw new InvalidOperationException($"插件依赖存在循环：{dependency}");
            if (!requirements.TryGetValue(dependency, out var ranges))
                requirements[dependency] = ranges = repair?.InitialRanges(dependency) ?? [];
            ranges[name] = range;
            var forcePackage = repair is not null &&
                await repair.NeedsReplacementAsync(dependency, ranges.Values, cancellationToken);
            if (!candidates.TryGetValue(dependency, out var info) ||
                !info.IsCompatible || forcePackage && ReferenceEquals(info, GetPluginLocalInfoByPlgStr(dependency)) ||
                ranges.Values.Any(required => !PluginDependencyService.VersionInRange(info.PluginBaseInfo.Version, required)))
            {
                var staged = packages.FirstOrDefault(package => package.Info.ToPlgString() == dependency);
                var installed = AllPluginInfos.FirstOrDefault(item =>
                    item.ToPlgString() == dependency && item.IsCompatible);
                if (!forcePackage && staged is not null && installed is not null &&
                    ranges.Values.All(required => PluginDependencyService.VersionInRange(
                        installed.PluginBaseInfo.Version, required)))
                {
                    candidates[dependency] = installed;
                    staged.Dispose();
                    packages.Remove(staged);
                    return true;
                }
                if (repair is not null && PluginReleaseRules.IsHostBundled(dependency) &&
                    !PluginReleaseRules.IsBundledPluginUpdateAllowed(dependency))
                    throw new InvalidOperationException(Lang.Format("lang.kitopia.scenarios.bundled_extension",
                        installed?.PluginBaseInfo.Version ?? "-", range));
                var versions = repair is not null
                    ? await repair.GetReleasesAsync(dependency, cancellationToken)
                    : await PluginNetworkService.GetAvailableVersionsAsync(dependency, cancellationToken) ?? [];
                var version = repair is not null
                    ? repair.SelectVersion(dependency, versions, ranges.Values)
                    : PluginDependencyService.SelectDependencyVersion(
                        versions.Where(item => item.CanInstallOnCurrentPlatform &&
                            (item.CompatibilityByPlatform is null || item.CurrentPlatformCompatibility?.SupportsHost == true) &&
                            (installed is null || PluginDependencyService.IsVersionNewer(
                                item.Version, installed.PluginBaseInfo.Version)))
                            .Select(item => item.Version), ranges.Values.ToArray());
                if (version is null)
                    throw new InvalidOperationException(Lang.Format("lang.kitopia.plugins.no_compatible_dependency",
                        dependency, string.Join(" & ", ranges.Values)));
                var package = await DownloadPackageAsync(dependency, version, cancellationToken);
                packages.Add(package);
                candidates[dependency] = package.Info;
                if (staged is not null)
                {
                    staged.Dispose();
                    packages.Remove(staged);
                }
                return true;
            }
            if (await PrepareDependenciesAsync(info, candidates, packages, requirements, visited, visiting,
                    cancellationToken, repair)) return true;
        }
        visiting.Remove(name);
        if (root is not null) visited.Add(name);
        return false;
    }

    private static async Task<bool> ApplyAsync(string name, PluginPackage? replacement, bool enable,
        CancellationToken cancellationToken, ScenarioRepair? repair = null,
        IReadOnlyList<PluginLocalInfo>? expectedInstalled = null, HashSet<string>? startupConfigured = null)
    {
        var packages = new List<PluginPackage>();
        if (replacement is not null) packages.Add(replacement);
        var desiredBefore = ConfigManger.Config.EnabledPluginInfos.ToArray();
        var runningBefore = EnablePlugins.Keys.ToHashSet();
        var started = new List<PluginLocalInfo>();
        var stopped = new List<PluginLocalInfo>();
        var updatePending = false;
        var applying = false;
        string? updateDirectory = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (startupConfigured is null) RefreshInstalled();
            var installedBefore = AllPluginInfos;
            if (expectedInstalled is not null && !MatchesInstalled(expectedInstalled))
                throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.repair_changed"));
            if (replacement is not null)
                updateDirectory = GetPluginLocalInfoByPlgStr(name)?.Path ?? KitopiaPaths.GetPluginDirectory(name);
            else if (GetPluginLocalInfoByPlgStr(name) is { IsCompatible: false } incompatible)
                throw new InvalidOperationException(incompatible.LoadFailedReason ??
                    PluginDiscoveryService.CreateUnsupportedPlatformMessage(incompatible.SupportedPlatforms));
            var candidates = AllPluginInfos.Where(static info => info.IsCompatible)
                .ToDictionary(info => info.ToPlgString());
            if (replacement is not null) candidates[name] = replacement.Info;
            if (!candidates.TryGetValue(name, out var root) && repair is null)
                throw new InvalidOperationException($"插件 {name} 未安装。");
            HashSet<string> closure;
            var seenSelections = new HashSet<string>();
            while (true)
            {
                // A same-version reinstall changes the selection from the installed copy to a staged one.
                var selection = string.Join("|", candidates.OrderBy(item => item.Key)
                    .Select(item => $"{item.Key}={item.Value.PluginBaseInfo.Version}")) + ":" +
                    string.Join("|", packages.Select(package => package.Info.ToPlgString()).Order());
                if (!seenSelections.Add(selection))
                    throw new InvalidOperationException("插件依赖版本选择无法收敛。");
                closure = new HashSet<string>();
                var changed = await PrepareDependenciesAsync(root, candidates, packages,
                    new Dictionary<string, Dictionary<string, string>>(), closure, new HashSet<string>(),
                    cancellationToken, repair);
                if (!changed) break;
            }
            foreach (var package in packages.Where(package => !closure.Contains(package.Info.ToPlgString())).ToArray())
            {
                if (AllPluginInfos.FirstOrDefault(info => info.IsCompatible && info.ToPlgString() == package.Info.ToPlgString()) is { } installed)
                    candidates[package.Info.ToPlgString()] = installed;
                else
                    candidates.Remove(package.Info.ToPlgString());
                package.Dispose();
                packages.Remove(package);
            }
            // With no package changes, previously started roots were validated against this same snapshot.
            var localStartup = startupConfigured is not null && packages.Count == 0;
            var toEnable = localStartup ? closure : new HashSet<string>(runningBefore);
            if (enable && !localStartup) toEnable.UnionWith(closure);
            foreach (var target in toEnable.Concat(closure).Distinct())
                ValidateDependencies(candidates[target], candidates.Values, toEnable.Union(closure));
            var order = PluginDependencyService.TopologicalSort(candidates.Values.Where(info =>
                toEnable.Contains(info.ToPlgString())).ToList());
            cancellationToken.ThrowIfCancellationRequested();

            var replaced = packages.Select(package => GetPluginLocalInfoByPlgStr(package.Info.ToPlgString()))
                .Where(info => info is not null).Cast<PluginLocalInfo>().ToArray();
            var affected = new HashSet<PluginLocalInfo>();
            foreach (var old in replaced)
                foreach (var dependent in GetAffectedPlugins(old))
                    if (runningBefore.Contains(dependent.ToPlgString())) affected.Add(dependent);
            var stopOrder = PluginDependencyService.TopologicalSort(affected.ToList());
            stopOrder.Reverse();
            if (repair is not null)
            {
                var desiredSigns = desiredBefore.Select(item => item.NameSign).ToHashSet();
                var changes = repair.DescribeChanges(order, installedBefore, runningBefore, desiredSigns, affected, closure);
                if (changes.Count == 0)
                {
                    repair.ValidateApplied();
                    return true;
                }
                if (!await ScenarioRepair.ConfirmAsync(changes, cancellationToken)) return false;
            }

            // Downloads, confirmation and async unload can all yield to external changes. Never expand a staged plan.
            void ValidatePlan()
            {
                startupConfigured?.Clear();
                RefreshInstalled();
                if (!MatchesInstalled(installedBefore) ||
                    !desiredBefore.Select(item => (item.NameSign, item.Version)).SequenceEqual(
                        ConfigManger.Config.EnabledPluginInfos.Select(item => (item.NameSign, item.Version))) ||
                    candidates.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != candidates.Count ||
                    packages.Any(package => !SameContract(package.Info, PluginDiscoveryService.ReadPlugin(package.Info.Path)) ||
                        GetPluginLocalInfoByPlgStr(package.Info.ToPlgString()) is null &&
                        Directory.Exists(KitopiaPaths.GetPluginDirectory(package.Info.ToPlgString())) &&
                        !(expectedInstalled is null && ReferenceEquals(package, replacement) &&
                          File.Exists(Path.Combine(updateDirectory!, ".update")))))
                    throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.repair_changed"));
            }
            if (packages.Count != 0 || repair is not null) ValidatePlan();
            if (!runningBefore.SetEquals(EnablePlugins.Keys))
                throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.repair_changed"));
            cancellationToken.ThrowIfCancellationRequested();
            applying = true;
            if (repair is not null) repair.Applying = true;
            foreach (var dependent in stopOrder)
            {
                stopped.Add(dependent);
                if (!await UnloadCoreAsync(dependent))
                {
                    updatePending = true;
                    throw new InvalidOperationException(replacement is null
                        ? $"插件 {dependent.PluginBaseInfo.Name} 仍被引用，请重启后重试。"
                        : Lang.Format("lang.kitopia.messages.plugin_value_is_still_in_use_its_enabled_state_is_preserved_and_the_update_will_finish_after_restart", dependent.PluginBaseInfo.Name));
                }
            }
            foreach (var old in replaced.Where(info => !affected.Contains(info)))
            {
                if (!await UnloadCoreAsync(old))
                {
                    updatePending = true;
                    throw new InvalidOperationException(Lang.Format("lang.kitopia.messages.plugin_value_is_still_loaded_restart_to_update_it", old.PluginBaseInfo.Name));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (replaced.Length != 0) ValidatePlan();
            try
            {
                foreach (var package in packages)
                    package.Activate(GetPluginLocalInfoByPlgStr(package.Info.ToPlgString())?.Path ??
                        KitopiaPaths.GetPluginDirectory(package.Info.ToPlgString()));
            }
            catch (Exception exception) when (replacement is not null && exception is IOException or UnauthorizedAccessException)
            {
                updatePending = true;
                throw new IOException(Lang.Format("lang.kitopia.messages.plugin_value_directory_is_in_use_installation_will_be_retried_at_next_startup", replacement.Info.PluginBaseInfo.Name), exception);
            }
            if (!localStartup) RefreshInstalled();
            foreach (var candidate in order)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var installed = GetPluginLocalInfoByPlgStr(candidate.ToPlgString());
                if (installed is null || !SameContract(candidate, installed))
                    throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.repair_changed"));
                if (EnablePlugins.ContainsKey(candidate.ToPlgString())) continue;
                // An earlier plugin may have yielded or changed files. Recheck only the entry about to run.
                if (localStartup && !SameContract(installed, PluginDiscoveryService.ReadPlugin(installed.Path)))
                    throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.repair_changed"));
                await EnableOneAsync(installed);
                started.Add(installed);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Services and native resources can only be checked after enablement, while rollback is still possible.
            repair?.ValidateApplied();
            if (startupConfigured is null || !closure.IsSubsetOf(startupConfigured))
            {
                var desired = desiredBefore.Select(info => info.NameSign).ToHashSet();
                if (enable) desired.UnionWith(closure);
                ConfigManger.Config.EnabledPluginInfos.Clear();
                foreach (var sign in desired)
                    ConfigManger.Config.EnabledPluginInfos.Add(GetPluginLocalInfoByPlgStr(sign)?.PluginBaseInfo ??
                        desiredBefore.First(info => info.NameSign == sign));
                ConfigManger.Save("KitopiaConfig");
                startupConfigured?.UnionWith(desired);
            }
            foreach (var package in packages) package.Complete();
            return true;
        }
        catch when (applying)
        {
            for (var index = started.Count - 1; index >= 0; index--) await UnloadCoreAsync(started[index]);
            for (var index = packages.Count - 1; index >= 0; index--)
            {
                try { packages[index].Dispose(); }
                catch (Exception exception) { Logger.Error(exception, "恢复插件目录失败，备份目录已保留"); }
            }
            packages.Clear();
            ConfigManger.Config.EnabledPluginInfos.Clear();
            ConfigManger.Config.EnabledPluginInfos.AddRange(desiredBefore);
            if (updatePending && replacement is not null)
            {
                // Persist after rollback so restoring the old directory cannot discard the update request.
                Directory.CreateDirectory(updateDirectory!);
                File.WriteAllText(Path.Combine(updateDirectory!, ".update"), replacement.Info.PluginBaseInfo.Version);
                if (enable && !ConfigManger.Config.EnabledPluginInfos.Any(info => info.NameSign == name))
                {
                    ConfigManger.Config.EnabledPluginInfos.Add(replacement.Info.PluginBaseInfo);
                    ConfigManger.Save("KitopiaConfig");
                }
            }
            startupConfigured?.Clear();
            RefreshInstalled();
            foreach (var original in stopped.AsEnumerable().Reverse())
            {
                try { await EnableOneAsync(GetPluginLocalInfoByPlgStr(original.ToPlgString())!); }
                catch (Exception exception) { Logger.Error(exception, "恢复插件 {Plugin} 失败，保留重启时的启用设置", original.ToPlgString()); }
            }
            throw;
        }
        finally
        {
            foreach (var package in packages) package.Dispose();
        }
    }

    public static Task<bool> DownloadPluginAndEnable(string pluginSign, string? targetVersion = null,
        CancellationToken cancellationToken = default) =>
        RunOperationAsync(() => DownloadAndApplyAsync(pluginSign, targetVersion, true, cancellationToken));

    public static Task<bool> InstallDependencyAsync(string pluginSign, string versionRange, bool reinstall = false,
        CancellationToken cancellationToken = default, string? additionalRange = null) => RunOperationAsync(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        RefreshInstalled();
        string[] ranges = additionalRange is null ? [versionRange] : [versionRange, additionalRange];
        if (!reinstall && GetPluginLocalInfoByPlgStr(pluginSign) is { IsCompatible: true } installed &&
            ranges.All(range => PluginDependencyService.VersionInRange(installed.PluginBaseInfo.Version, range)))
            return await ApplyAsync(pluginSign, null, true, cancellationToken);

        var versions = await PluginNetworkService.GetAvailableVersionsAsync(pluginSign, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var version = PluginDependencyService.SelectDependencyVersion(versions?
            .Where(item => item.CanInstallOnCurrentPlatform &&
                           (item.CompatibilityByPlatform is null || item.CurrentPlatformCompatibility?.SupportsHost == true))
            .Select(item => item.Version) ?? [], ranges);
        if (version is null)
            throw new InvalidOperationException(Lang.Format("lang.kitopia.plugins.no_compatible_dependency", pluginSign, string.Join(" & ", ranges)));
        return await DownloadAndApplyAsync(pluginSign, version, true, cancellationToken);
    });

    public static Task<bool> Update(string pluginSign, string? targetVersion = null,
        CancellationToken cancellationToken = default) => RunOperationAsync(async () =>
    {
        if (PluginReleaseRules.IsHostBundled(pluginSign) &&
            !PluginReleaseRules.IsBundledPluginUpdateAllowed(pluginSign))
            return false;
        if (GetPluginLocalInfoByPlgStr(pluginSign) is null) return false;
        var enable = EnablePlugins.ContainsKey(pluginSign) ||
                     ConfigManger.Config.EnabledPluginInfos.Any(info => info.NameSign == pluginSign);
        return await DownloadAndApplyAsync(pluginSign, targetVersion, enable, cancellationToken);
    });

    private static async Task<bool> DownloadAndApplyAsync(string pluginSign, string? targetVersion, bool enable,
        CancellationToken cancellationToken)
    {
        if (PluginReleaseRules.IsHostBundled(pluginSign) &&
            !PluginReleaseRules.IsBundledPluginUpdateAllowed(pluginSign)) return false;
        var expectedInstalled = AllPluginInfos;
        var info = GetPluginLocalInfoByPlgStr(pluginSign)?.PluginBaseInfo ?? new PluginBaseInfo
        {
            NameSign = pluginSign, Name = pluginSign, Version = targetVersion ?? string.Empty
        };
        ReportDownloadProgress(new PluginDownloadProgress(info, targetVersion));
        var online = await PluginNetworkService.GetOnlinePluginInfo(pluginSign, cancellationToken);
        var versions = await PluginNetworkService.GetAvailableVersionsAsync(pluginSign, cancellationToken);
        if (versions is null || PluginNetworkService.SelectInstallCandidate(versions, targetVersion) is not { } selected)
            return false;
        targetVersion = selected.Version;
        if (online is not null) info = online.ToPluginBaseInfo();
        ReportDownloadProgress(new PluginDownloadProgress(info, targetVersion));
        var package = await DownloadPackageAsync(pluginSign, targetVersion, cancellationToken);
        return await ApplyAsync(pluginSign, package, enable, cancellationToken, expectedInstalled: expectedInstalled);
    }

    private static async Task<PluginPackage> DownloadPackageAsync(string pluginSign, string version,
        CancellationToken cancellationToken)
    {
        var info = Downloads.GetValueOrDefault(pluginSign)?.PluginInfo ??
                   GetPluginLocalInfoByPlgStr(pluginSign)?.PluginBaseInfo ?? new PluginBaseInfo
                   {
                       NameSign = pluginSign, Name = pluginSign, Version = version
                   };
        var progress = new PluginDownloadProgress(info, version);
        ReportDownloadProgress(progress);
        var package = await PluginNetworkService.DownloadPackageAsync(pluginSign, version, cancellationToken,
            (downloaded, total) =>
            {
                progress = progress with
                {
                    DownloadedBytes = downloaded, TotalBytes = total,
                    IsInstalling = total is > 0 && downloaded >= total
                };
                ReportDownloadProgress(progress);
            });
        ReportDownloadProgress(progress with { PluginInfo = package.Info.PluginBaseInfo, IsInstalling = true });
        return package;
    }

    internal static void ReportDownloadProgress(PluginDownloadProgress progress)
    {
        if (progress.IsDownloading) ActiveDownloads[progress.PluginInfo.NameSign] = progress;
        else ActiveDownloads.TryRemove(progress.PluginInfo.NameSign, out _);
        WeakReferenceMessenger.Default.Send(progress);
    }

    public static void DisablePlugin(PluginLocalInfo info)
    {
        if (PluginReleaseRules.IsHostBundled(info.ToPlgString())) return;
        RequestRemoval(info, delete: false);
    }

    public static void DeletePlugin(PluginLocalInfo info)
    {
        if (PluginReleaseRules.IsHostBundled(info.ToPlgString())) return;
        RequestRemoval(info, delete: true);
    }
    public static void DeletePlugin(string name)
    {
        if (GetPluginLocalInfoByPlgStr(name) is { } info) DeletePlugin(info);
    }

    private static bool MatchesInstalled(IReadOnlyList<PluginLocalInfo> before) =>
        before.Count == AllPluginInfos.Count && !before.Except(AllPluginInfos).Any();

    internal readonly record struct RemovalTarget(PluginLocalInfo Plugin, string Sign, string Version, string Path, string Entry)
    {
        internal RemovalTarget(PluginLocalInfo info)
            : this(info, info.ToPlgString(), info.PluginBaseInfo.Version, info.Path, info.FullPath) { }
    }

    internal static bool MatchesRemoval(IReadOnlySet<RemovalTarget> approved, IEnumerable<PluginLocalInfo> affected) =>
        approved.SetEquals(affected.Select(info => new RemovalTarget(info))) &&
        !approved.Any(item => PluginReleaseRules.IsHostBundled(item.Sign));

    private static void RequestRemoval(PluginLocalInfo info, bool delete)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RequestRemoval(info, delete));
            return;
        }
        var name = info.ToPlgString();
        if (_shutdown is not null || !ReferenceEquals(info, GetPluginLocalInfoByPlgStr(name))) return;
        var affected = GetAffectedPlugins(info);
        var approved = affected.Select(item => new RemovalTarget(item)).ToHashSet();
        if (!delete && affected.Count == 1)
        {
            _ = RemovePluginsAsync(name, false, approved);
            return;
        }
        var host = HostServices ?? throw new InvalidOperationException("应用服务尚未初始化。");
        _ = host.GetRequiredService<INotificationService>().NotifyAsync(new NotificationMessage
        {
            Title = Lang.Format(delete ? "lang.kitopia.plugins.delete_title" : "lang.kitopia.plugins.disable_title", info.PluginBaseInfo.Name),
            Body = Lang.Format("lang.kitopia.plugins.affected", string.Join("\n", affected.Select(item => item.PluginBaseInfo.Name))),
            Severity = NotificationSeverity.Warning,
            Duration = null,
            IsDismissible = false,
            Actions =
            [
                new NotificationAction
                {
                    Label = Lang.Get("lang.kitopia.ok"),
                    IsPrimary = true,
                    Callback = () => _ = RemovePluginsAsync(name, delete, approved)
                },
                new NotificationAction { Label = Lang.Get("lang.kitopia.cancel") }
            ]
        });
    }

    private static Task<bool> RemovePluginsAsync(string name, bool delete, IReadOnlySet<RemovalTarget> approved) => RunOperationAsync(async () =>
    {
        List<PluginLocalInfo> Revalidate()
        {
            RefreshInstalled();
            var current = GetPluginLocalInfoByPlgStr(name) is { } root ? GetAffectedPlugins(root) : [];
            if (!MatchesRemoval(approved, current))
                throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.repair_changed"));
            return current;
        }
        var affected = Revalidate();
        foreach (var info in affected) await UnloadCoreAsync(info);
        Revalidate();
        foreach (var info in affected)
        {
            var unloaded = !info.UnloadFailed;
            ConfigManger.Config.EnabledPluginInfos.RemoveAll(item => item.NameSign == info.ToPlgString());
            if (!unloaded)
                HostServices?.GetService<INotificationService>()?.NotifyAsync(Lang.Get("lang.kitopia.plugin_unload_failed"),
                    Lang.Format("lang.kitopia.messages.plugin_value_is_still_in_use_restart_to_finish_value", info.PluginBaseInfo.Name, (delete ? Lang.Get("lang.kitopia.delete") : Lang.Get("lang.kitopia.deactivate"))), NotificationSeverity.Warning);
            if (!delete) continue;
            File.Delete(Path.Combine(info.Path, ".update"));
            try
            {
                if (!unloaded) throw new IOException("插件仍被引用。");
                PluginDiscoveryService.RemovePluginDirectory(info.Path);
            }
            catch (IOException) { File.WriteAllText(Path.Combine(info.Path, ".remove"), string.Empty); }
            catch (UnauthorizedAccessException) { File.WriteAllText(Path.Combine(info.Path, ".remove"), string.Empty); }
        }
        ConfigManger.Save("KitopiaConfig");
        RefreshInstalled();
        return true;
    });
}
