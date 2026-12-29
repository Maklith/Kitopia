#region

using System.Collections.Concurrent;
using Kitopia.Feature.Localization;
using System.Reflection;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute;
using PluginCore.CustomScenario.Attribute.ConfigField;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Onnx;
using PluginCore.SearchWindow.InputData;
using PluginCore.SearchWindow.InputDataAnalyzer;
using Serilog;

#endregion

namespace Kitopia.Desktop.Features.Services.Plugin;

public class Plugin
{
    private static ILogger Logger = LogManager.Logger.ForContext<Plugin>();

    private AssemblyLoadContextH? _plugin;
    private IPlugin? _pluginService;
    private bool _enabled;
    private readonly IServiceProvider? _hostServices;
    private readonly IReadOnlyDictionary<string, Plugin> _enabledPlugins;
    private readonly PluginCalls _calls = new();
    private ConcurrentDictionary<PluginInferenceSession, IServiceScope>? _sessionScopes;
    private Task? _draining;
    private IServiceProvider? _provider;
    private IHotKetImpl? _hotKeys;

    public IServiceProvider? ServiceProvider
    {
        get => _calls.IsStopping ? null : _provider;
        private set => _provider = value;
    }
    internal bool IsStopping => _calls.IsStopping;
    internal AssemblyLoadContextH AssemblyLoadContext => _plugin!;
    private readonly List<string> _hotKeyIds = new();
    private readonly List<IDisposable> _actionRegistrations = new();

    private void AddConfig(string key, ConfigBase defaults)
    {
        var config = ConfigManger.LoadConfig(key, defaults);
        _hotKeys ??= _hostServices?.GetService<IHotKetImpl>();
        if (_hotKeys is null) return;
        foreach (var field in config.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
        {
            if (field.GetCustomAttribute<ConfigField>() is not { FieldType: ConfigFieldType.快捷键 } attribute ||
                field.GetValue(config) is not HotKeyModel model) continue;
            var callback = config.GetType().GetProperty($"{field.Name}Action")?.GetValue(config) as Action<HotKeyModel>;
            if (callback is null && attribute.ActionName is { } actionName && config.invokes.TryGetValue(actionName, out var action))
                callback = action as Action<HotKeyModel>;
            if (callback is null)
                throw new InvalidOperationException($"未找到快捷键 {model.SignName} 的触发方法。");
            void Invoke(HotKeyModel hotkey)
            {
                using var call = _calls.TryEnter();
                if (call is not null) callback(hotkey);
            }
            _hotKeyIds.Add(model.UUID);
            if (ConfigManger.IsFirstRunSetupPending)
                _hotKeys.RegisterDeferred(model, Invoke);
            else
                _hotKeys.Register(model, Invoke);
        }
    }

    public Plugin(
        PluginLocalInfo pluginInfo,
        IServiceProvider? hostServices = null,
        IReadOnlyDictionary<string, Plugin>? enabledPlugins = null)
    {
        PluginInfo = pluginInfo;
        _hostServices = hostServices ?? PluginManager.HostServices;
        _enabledPlugins = enabledPlugins ?? PluginManager.GetEnablePlugins();
    }

    internal void Load()
    {
        var pluginInfo = PluginInfo;
        _plugin = new AssemblyLoadContextH(
            pluginInfo.FullPath,
            pluginInfo.FullPath.Split(Path.DirectorySeparatorChar).Last() + "_plugin",
            pluginInfo.PluginBaseInfo.Dependencies,
            dependencyName => _enabledPlugins.TryGetValue(dependencyName, out var dependency) && !dependency.IsStopping
                ? dependency.AssemblyLoadContext : null);

        Logger.Debug($"加载插件:{pluginInfo.FullPath}");
        PluginCore.Localization.Lang.Lookup = Lang.Get;
        PluginCore.Localization.Lang.BindingSource = Lang.Current;
        Lang.Current.RegisterAssembly(_dll);
        var t = _dll.GetExportedTypes();
        //Dictionary<string, (MethodInfo, object)> methodInfos = new();
        ScenarioMethodCategoryGroup pluginMainScenarioMethodCategoryGroup = new();


        List<OnnxModelInfoWrapper> onnxModelInfos = new();
        List<Func<InputDataAnalyzeTimeFlags, string?, IEnumerable<InputData>>> inputDataIdentifier = new();
        Dictionary<string, Func<IInferenceSession>> onnxRuntimes = new();
        var entryType = AssemblyLoadContextH.GetEntryType(t, PluginInfo.ToPlgString());

        foreach (var type in t)
        {
            if (type.IsAbstract || !typeof(ConfigBase).IsAssignableFrom(type)) continue;
            var instance = (ConfigBase)Activator.CreateInstance(type)!;
            AddConfig($"{PluginInfo.ToPlgString()}#{type.FullName}", instance);
        }

        ServiceProvider = AssemblyLoadContextH.CreateServiceProvider(entryType);
        _pluginService = AssemblyLoadContextH.ResolveEntry(ServiceProvider, entryType);

        pluginMainScenarioMethodCategoryGroup.Name = PluginInfo.PluginBaseInfo.Name;
        var hasScenarioMethods = false;

        foreach (var type in t)
        {
            if (type.IsAbstract || type.IsInterface) continue;
            if (typeof(CustomScenarioTrigger).IsAssignableFrom(type))
            {
                var fieldInfo = type.GetField("Info");
                var customScenarioTriggerInfo = (CustomScenarioTriggerInfo)(fieldInfo is null
                    ? new CustomScenarioTriggerInfo { Name = $"{PluginInfo.ToPlgString()}_{type.Name}" }
                    : fieldInfo.GetValue(null)!);
                customScenarioTriggerInfo.PluginInfo = PluginInfo.ToPlgString();
                customScenarioTriggerInfo.TriggerType = type;
                CustomScenarioGlobe.Triggers.Add($"{PluginInfo.ToPlgString()}_{type.Name}",
                    customScenarioTriggerInfo);
            }

            if (typeof(IInferenceSession).IsAssignableFrom(type))
            {
                var scopes = ServiceProvider.GetService<IServiceScopeFactory>();
                using var probe = scopes?.CreateScope();
                var device = ((IInferenceSession)(probe?.ServiceProvider ?? ServiceProvider).GetRequiredService(type)).Device;
                if (scopes is not null) _sessionScopes ??= new();
                onnxRuntimes.Add(device, () =>
                {
                    using var call = _calls.Enter();
                    // Non-DI providers retain their original session ownership contract.
                    if (scopes is null)
                        return new PluginInferenceSession((IInferenceSession)_provider!.GetRequiredService(type), _calls);

                    var scope = scopes.CreateScope();
                    try
                    {
                        var backend = (IInferenceSession)scope.ServiceProvider.GetRequiredService(type);
                        var session = new PluginInferenceSession(backend, _calls, _sessionScopes);
                        _sessionScopes![session] = scope;
                        return session;
                    }
                    catch
                    {
                        scope.Dispose();
                        throw;
                    }
                });
            }

            if (typeof(IInputDataIdentifier).IsAssignableFrom(type))
            {
                var identifier = (IInputDataIdentifier)ServiceProvider.GetRequiredService(type);
                inputDataIdentifier.Add((timeFlag, filePath) =>
                {
                    using var call = _calls.TryEnter();
                    return call is null ? [] : identifier.IdentifyInputData(timeFlag, filePath).ToArray();
                });
            }


            var scenarioMethodCategoryAttribute = type.GetCustomAttribute<ScenarioMethodCategoryAttribute>();
            ScenarioMethodCategoryGroup? scenarioMethodCategoryGroup = null;
            foreach (var methodInfo in type.GetMethods())
            {
                var scenarioAttributes = methodInfo.GetCustomAttributes<ScenarioMethodAttribute>().ToArray();
                foreach (var scenarioMethodAttribute in scenarioAttributes)
                {
                    var parameterInfos = methodInfo.GetParameters();
                    if (parameterInfos.Length == 0) continue;
                    var parameterType = parameterInfos[^1].ParameterType;
                    if (parameterType != typeof(CancellationToken) &&
                        Nullable.GetUnderlyingType(parameterType) != typeof(CancellationToken))
                        continue;

                    var scenarioMethodInfo = new ScenarioMethod(methodInfo, PluginInfo, scenarioMethodAttribute,
                        ScenarioMethodType.PluginMethod, ServiceProvider);
                    scenarioMethodCategoryGroup ??= scenarioMethodCategoryAttribute is null
                        ? pluginMainScenarioMethodCategoryGroup
                        : ScenarioMethodCategoryGroup.GetScenarioMethodCategoryGroupByAttribute(
                            scenarioMethodCategoryAttribute, pluginMainScenarioMethodCategoryGroup);
                    var key = scenarioAttributes.Length == 1
                        ? scenarioMethodInfo.MethodAbsolutelyName
                        : $"{scenarioMethodInfo.MethodAbsolutelyName}#{scenarioMethodInfo.MethodId}";
                    scenarioMethodCategoryGroup.Methods.Add(key,
                        scenarioMethodInfo.GenerateNode());
                    hasScenarioMethods = true;
                }

            }

            foreach (var propertyInfo in type.GetProperties())
                if (propertyInfo.GetCustomAttribute<OnnxModelInfoAttribute>() is { } onnxModelInfoAttribute)
                {
                    var value = propertyInfo.GetValue(ServiceProvider!.GetService(propertyInfo.DeclaringType!));
                    if (value is OnnxModelInfo onnxModelInfo)
                    {
                        if (!Path.IsPathRooted(onnxModelInfo.ModelPath))
                            onnxModelInfo.ModelPath = Path.GetFullPath(Path.Combine(pluginInfo.Path, onnxModelInfo.ModelPath));
                        onnxModelInfo.RequiredFiles = onnxModelInfo.RequiredFiles
                            .Select(path => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(pluginInfo.Path, path)))
                            .ToArray();
                        onnxModelInfos.Add(new OnnxModelInfoWrapper
                        {
                            Model = onnxModelInfo,
                            PluginStr = PluginInfo.ToPlgString()
                        });
                    }
                }
        }


        PluginOverall.OnnxModelInfos.Add(PluginInfo.ToPlgString(), onnxModelInfos);
        PluginOverall.OnnxRuntimes.Add(PluginInfo.ToPlgString(), onnxRuntimes);
        if (!PluginOverall.SearchWindowInputDataIdentifies.TryAdd(PluginInfo.ToPlgString(), inputDataIdentifier))
            throw new InvalidOperationException($"Input data identifiers are already registered for {PluginInfo.ToPlgString()}.");

        if (pluginMainScenarioMethodCategoryGroup.Methods.Count != 0 ||
            pluginMainScenarioMethodCategoryGroup.Childrens.Count != 0)
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.Childrens.Add(PluginInfo.ToPlgString(),
                pluginMainScenarioMethodCategoryGroup);
        if (hasScenarioMethods)
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.OnPropertyChanged(
                nameof(ScenarioMethodCategoryGroup));
    }

    internal void Enable()
    {
        if (_enabled) return;

        var dependencyServiceProviders = new Dictionary<string, IServiceProvider>();
        if (PluginInfo.PluginBaseInfo.Dependencies != null)
        {
            foreach (var dependency in PluginInfo.PluginBaseInfo.Dependencies)
            {
                if (dependency.Key == "Kitopia") continue;
                if (_enabledPlugins.TryGetValue(dependency.Key, out var plugin) &&
                    plugin.ServiceProvider != null)
                {
                    dependencyServiceProviders.Add(dependency.Key, plugin.ServiceProvider);
                }
            }
        }

        foreach (var dependency in PluginInfo.PluginBaseInfo.OptionalDependencies ?? [])
            if (_enabledPlugins.TryGetValue(dependency.Key, out var plugin) &&
                PluginDependencyService.VersionInRange(plugin.PluginInfo.PluginBaseInfo.Version, dependency.Value) &&
                plugin.ServiceProvider != null)
                dependencyServiceProviders[dependency.Key] = plugin.ServiceProvider;

        // Treat a partially completed callback as enabled so the unload path can still clean it up.
        _enabled = true;
        _pluginService!.OnEnabled(ServiceProvider!, dependencyServiceProviders);
        var actionRegistry = (_hostServices ?? throw new InvalidOperationException("应用服务尚未初始化。"))
            .GetRequiredService<IActionRegistry>();
        foreach (var actionType in _dll.GetExportedTypes().Where(type => type.IsClass && !type.IsAbstract &&
                     !type.ContainsGenericParameters && typeof(IAction).IsAssignableFrom(type)))
        {
            var action = (IAction)ServiceProvider!.GetRequiredService(actionType);
            _actionRegistrations.Add(actionRegistry is ActionRegistry registry
                ? registry.Register(action, _calls) : actionRegistry.Register(action));
        }
    }

    internal void RefreshOptionalDependencies(string changedDependency, bool removing = false)
    {
        if (!_enabled || PluginInfo.PluginBaseInfo.OptionalDependencies is not { Count: > 0 } dependencies ||
            !dependencies.ContainsKey(changedDependency)) return;
        var providers = new Dictionary<string, IServiceProvider>();
        foreach (var dependency in dependencies)
            if ((!removing || dependency.Key != changedDependency) && _enabledPlugins.TryGetValue(dependency.Key, out var plugin) &&
                PluginDependencyService.VersionInRange(plugin.PluginInfo.PluginBaseInfo.Version, dependency.Value) &&
                plugin.ServiceProvider != null)
                providers[dependency.Key] = plugin.ServiceProvider;
        try { _pluginService!.OnOptionalDependenciesChanged(providers); }
        catch (Exception exception)
        {
            Logger.Error(exception, "插件 {Plugin} 的可选依赖变化回调失败", PluginInfo.ToPlgString());
        }
    }

    private Assembly _dll => _plugin!.Assembly;

    public PluginLocalInfo PluginInfo { get; }


    public Type? GetType(string typeName)
    {
        if (_plugin is not { } context) return null;
        foreach (var assembly in context.Assemblies)
            if (assembly.GetType(typeName) is { } type)
                return type;

        return null;
    }

    public bool IsPluginAssembly(Assembly assembly)
    {
        return _plugin?.Assemblies.Any(x => x == assembly) == true;
    }

    public MethodInfo? GetMethod(string methodAbsolutelyName, string? methodId = null)
    {
        // Mixed and top-level categories can live outside the plugin's own subtree.
        IEnumerable<ScenarioMethod> Registered(ScenarioMethodCategoryGroup group)
        {
            foreach (var node in group.Methods.Values)
                if (node.ScenarioMethod is { Method: not null } method && ReferenceEquals(method.PluginInfo, PluginInfo))
                    yield return method;
            foreach (var child in group.Childrens.Values)
            foreach (var method in Registered(child))
                yield return method;
        }

        var methods = Registered(ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup);
        if (methodId is not null)
        {
            if (string.IsNullOrWhiteSpace(methodId)) return null;
            var matches = methods.Where(method => ScenarioMethod.MatchesId(method.Attribute, methodId)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0].Method : null;
        }

        // Only pre-ID files use the CLR signature. Compare registered names, never resolve types from JSON.
        if (string.IsNullOrWhiteSpace(methodAbsolutelyName)) return null;
        var saved = methodAbsolutelyName.Split('|');
        if (saved.Length < 2) return null;
        bool MatchesSignature(ScenarioMethod method)
        {
            var signature = method._methodAbsolutelyName ?? method.MethodAbsolutelyName;
            if (!signature.StartsWith(saved[0] + "|", StringComparison.Ordinal)) return false;
            var current = signature.Split('|');
            return method.Method is { } implementation && current.Length >= saved.Length && current[^1] == saved[^1] &&
                   current.AsSpan(0, saved.Length - 1).SequenceEqual(saved.AsSpan(0, saved.Length - 1)) &&
                   implementation.GetParameters().Skip(saved.Length - 2).SkipLast(1).All(parameter => parameter.HasDefaultValue);
        }

        var legacy = methods.Where(MatchesSignature).Select(method => method.Method).Distinct().Take(2).ToArray();
        return legacy.Length == 1 ? legacy[0] : null;
    }


    internal void BeginStop() => _draining ??= _calls.StopAsync();

    public async ValueTask<(WeakReference Context, bool Succeeded)> UnloadAsync(CancellationToken cancellationToken = default)
    {
        BeginStop();
        var name = PluginInfo.ToPlgString();
        var succeeded = true;
        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception exception)
            {
                succeeded = false;
                Logger.Error(exception, "清理插件 {Plugin} 资源失败", name);
            }
        }

        async Task CleanupAsync(Func<Task> action)
        {
            try { await action().ConfigureAwait(false); }
            catch (Exception exception)
            {
                succeeded = false;
                Logger.Error(exception, "清理插件 {Plugin} 资源失败", name);
            }
        }

        _actionRegistrations.ForEach(registration => Cleanup(registration.Dispose));
        _actionRegistrations.Clear();
        if (_hotKeys is { } hotkeys)
            foreach (var uuid in _hotKeyIds)
                Cleanup(() =>
                {
                    if (!hotkeys.Remove(uuid) && hotkeys.GetByUuid(uuid) is not null)
                        throw new InvalidOperationException($"快捷键 {uuid} 无法注销。");
                });
        _hotKeyIds.Clear();
        PluginOverall.OnnxModelInfos.Remove(name);
        PluginOverall.OnnxRuntimes.Remove(name);
        PluginOverall.SearchWindowInputDataIdentifies.TryRemove(name, out _);
        await CleanupAsync(() => CustomScenarioManger.UnloadWhichUseThePluginAsync(name));
        await CleanupAsync(() => _draining!);
        // No new sessions or calls can enter. Detach idle clients before disposing plugin services.
        if (_sessionScopes is not null)
            foreach (var session in _sessionScopes.Keys) Cleanup(session.Release);
        Cleanup(() => ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.RemoveMethodsByPluginName(name));
        foreach (var trigger in CustomScenarioGlobe.Triggers.Where(pair => pair.Value.PluginInfo == name)
                     .Select(pair => pair.Key).ToArray())
            CustomScenarioGlobe.Triggers.Remove(trigger);
        if (_enabled && _pluginService is not null)
        {
            try { await _pluginService.OnDisabledAsync(cancellationToken); }
            catch (Exception exception) { succeeded = false; Logger.Error(exception, "停用插件 {Plugin} 失败", name); }
            _enabled = false;
        }
        Cleanup(() => ConfigManger.RemoveConfig(name));
        // Remove plugin-owned converter keys even if OnDisabled failed before unregistering them.
        foreach (var type in CustomScenarioGlobe.ToolTipConverters.Where(pair =>
                     IsPluginAssembly(pair.Key.Assembly) || IsPluginAssembly(pair.Value.Method.Module.Assembly) ||
                     pair.Value.Target is { } target && IsPluginAssembly(target.GetType().Assembly))
                     .Select(pair => pair.Key).ToArray())
            CustomScenarioGlobe.ToolTipConverters.Remove(type);
        foreach (var type in CustomScenarioGlobe.JsonConverters.Where(pair =>
                     IsPluginAssembly(pair.Key.Assembly) || IsPluginAssembly(pair.Value.GetType().Assembly))
                     .Select(pair => pair.Key).ToArray())
            CustomScenarioGlobe.JsonConverters.Remove(type);
        _pluginService = null;
        try
        {
            if (_provider is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
            else if (_provider is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception exception) { succeeded = false; Logger.Error(exception, "释放插件 {Plugin} 服务容器失败", name); }
        finally { ServiceProvider = null; }

        if (_plugin is not null)
        {
            var assemblyName = _dll.GetName().Name!;
            var prefix = "lang." + assemblyName.ToLowerInvariant() + ".";
            foreach (var key in CustomScenarioGlobe.TypeNames.Where(pair => pair.Value.StartsWith(prefix, StringComparison.Ordinal))
                         .Select(pair => pair.Key).ToArray())
                CustomScenarioGlobe.TypeNames.Remove(key);
            Cleanup(() => Lang.Current.UnregisterAssembly(assemblyName));
        }

        var context = _plugin;
        _plugin = null;
        var weakReference = new WeakReference(context, trackResurrection: true);
        if (context is not null) Cleanup(context.Unload);
        return (weakReference, succeeded);
    }
}
