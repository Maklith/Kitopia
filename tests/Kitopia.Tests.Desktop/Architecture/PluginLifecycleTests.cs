using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Pages;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.ConfigField;

namespace KitopiaTest.Architecture;

[TestClass]
[DoNotParallelize]
public sealed class PluginLifecycleTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Startup_ReusesDiscoveryAndOnlyCommitsNewDependencies(bool requiresProvider, bool rejectDependencySave)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            Assert.IsEmpty(PluginManager.GetEnablePlugins());
            var prefix = "startup-" + Guid.NewGuid().ToString("N");
            var first = prefix + "-first";
            var consumer = prefix + "-consumer";
            var provider = prefix + "-provider";
            var last = prefix + "-last";
            var missing = prefix + "-missing";
            string[] installed = [first, provider, consumer, last];
            var config = new StartupConfig(rejectDependencySave)
            {
                EnabledPluginInfos = [new() { NameSign = first }, new() { NameSign = missing, Version = "0.9.0" },
                    new() { NameSign = consumer }, new() { NameSign = last }, new() { NameSign = first }]
            };
            var configPath = KitopiaPaths.GetConfigFilePath(nameof(KitopiaConfig));
            var originals = new[] { configPath, configPath + ".bak" }.ToDictionary(path => path,
                path => File.Exists(path) ? File.ReadAllBytes(path) : null);
            var installedField = typeof(PluginManager).GetField("AllPluginInfos", BindingFlags.NonPublic | BindingFlags.Static)!;
            var previousInstalled = installedField.GetValue(null);
            var previousServices = ServiceManager.Services;
            var previousConfigs = ConfigManger.Configs;
            using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
            try
            {
                ServiceManager.Services = services;
                ConfigManger.Configs = new() { [nameof(KitopiaConfig)] = config };
                foreach (var name in installed)
                {
                    var directory = Directory.CreateDirectory(KitopiaPaths.GetPluginDirectory(name)).FullName;
                    var manifest = new PluginManifest
                    {
                        Name = name, NameSign = name, Version = "1.0.0", Description = "", Main = "PluginUnload.dll"
                    };
                    if (name == consumer && requiresProvider) manifest.Dependencies.Add(provider, "[1.0.0,2.0.0)");
                    File.Copy(Path.Combine(AppContext.BaseDirectory, "PluginFixture", manifest.Main), Path.Combine(directory, manifest.Main));
                    File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(manifest));
                }
                var snapshot = PluginDiscoveryService.DiscoverPlugins(KitopiaPaths.PluginsDirectory).AsReadOnly();
                installedField.SetValue(null, snapshot);
                await PluginManager.EnableConfiguredPluginsAsync(CancellationToken.None);

                var enabled = PluginManager.GetEnablePlugins();
                Assert.IsTrue(enabled.ContainsKey(first));
                Assert.IsTrue(enabled.ContainsKey(last));
                Assert.AreEqual(!rejectDependencySave, enabled.ContainsKey(consumer));
                Assert.AreEqual(requiresProvider && !rejectDependencySave, enabled.ContainsKey(provider));
                Assert.AreEqual(rejectDependencySave, PluginManager.GetPluginLocalInfoByPlgStr(consumer)!.LoadFailed);
                if (!rejectDependencySave)
                {
                    // RefreshInstalled publishes a new list even when it reuses every individual entry.
                    Assert.AreSame(snapshot, PluginManager.GetPluginLocalInfos());
                    Assert.AreEqual(requiresProvider ? 2 : 1, config.SaveAttempts);
                }
                var saved = JsonSerializer.Deserialize<KitopiaConfig>(File.ReadAllText(configPath), ConfigManger.DefaultOptions)!;
                var expected = new List<string> { first, missing, consumer, last };
                if (requiresProvider && !rejectDependencySave) expected.Add(provider);
                foreach (var list in new[] { config.EnabledPluginInfos, saved.EnabledPluginInfos })
                {
                    CollectionAssert.AreEqual(expected, list.Select(info => info.NameSign).ToArray());
                    foreach (var info in list) Assert.AreEqual(info.NameSign == missing ? "0.9.0" : "1.0.0", info.Version);
                }
            }
            finally
            {
                try
                {
                    foreach (var name in installed.Reverse())
                        if (PluginManager.GetPluginLocalInfoByPlgStr(name) is { } info)
                            await PluginManager.UnloadCoreAsync(info);
                }
                finally
                {
                    installedField.SetValue(null, previousInstalled);
                    ServiceManager.Services = previousServices;
                    ConfigManger.Configs = previousConfigs;
                    foreach (var (path, contents) in originals)
                        if (contents is null) File.Delete(path);
                        else File.WriteAllBytes(path, contents);
                    foreach (var directory in installed.Select(KitopiaPaths.GetPluginDirectory))
                        if (Directory.Exists(directory)) Directory.Delete(directory, true);
                }
            }
        });
    }

    private sealed class StartupConfig(bool rejectDependencySave) : KitopiaConfig
    {
        internal int SaveAttempts { get; private set; }

        public override void BeforeSave()
        {
            if (++SaveAttempts == 2 && rejectDependencySave) throw new IOException("Dependency save failed.");
        }
    }

    [TestMethod]
    public async Task Shutdown_WaitsForOperationThenDisposesDependentsFirstWithoutChangingEnabledConfig()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var operation = typeof(PluginManager).GetField("_operation", flags)!;
            var shutdown = typeof(PluginManager).GetField("_shutdown", flags)!;
            var host = typeof(PluginManager).GetField("_hostServices", flags)!;
            var previousHost = host.GetValue(null);
            var enabled = (IDictionary<string, Plugin>)typeof(PluginManager).GetField("EnablePlugins", flags)!.GetValue(null)!;
            Assert.IsEmpty(enabled);
            Assert.IsEmpty(CustomScenarioManger.CustomScenarios);
            Assert.IsNull(shutdown.GetValue(null));
            Assert.IsNull(operation.GetValue(null));
            ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig() };
            ConfigManger.Config.EnabledPluginInfos.Add(new PluginBaseInfo { NameSign = "exit-provider" });
            var before = ConfigManger.Config.EnabledPluginInfos.ToArray();
            var stopped = new List<string>();
            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Add(string name, Dictionary<string, string> dependencies)
            {
                var plugin = new Plugin(new PluginLocalInfo
                {
                    PluginBaseInfo = new PluginBaseInfo { NameSign = name, Dependencies = dependencies }
                });
                typeof(Plugin).GetProperty(nameof(Plugin.ServiceProvider))!.SetValue(plugin, new ExitProvider(name, stopped));
                enabled.Add(name, plugin);
            }
            Task? exit = null;
            try
            {
                Add("exit-provider", []);
                Add("exit-consumer", new() { ["exit-provider"] = "*" });
                operation.SetValue(null, running);
                exit = PluginManager.ShutdownAsync();
                Assert.AreSame(exit, PluginManager.ShutdownAsync());
                await Task.Yield();
                Assert.IsFalse(await PluginManager.EnablePluginAsync("rejected"));
                Assert.IsEmpty(stopped);
                running.SetResult();
                await exit;
                CollectionAssert.AreEqual(new[] { "exit-consumer", "exit-provider" }, stopped);
                CollectionAssert.AreEqual(before, ConfigManger.Config.EnabledPluginInfos.ToArray());
                Assert.IsEmpty(enabled);
            }
            finally
            {
                running.TrySetResult();
                try { if (exit is not null) await exit; }
                finally
                {
                    enabled.Remove("exit-consumer");
                    enabled.Remove("exit-provider");
                    host.SetValue(null, previousHost);
                    operation.SetValue(null, null);
                    shutdown.SetValue(null, null);
                }
            }
        });
    }

    private sealed class ExitProvider(string name, List<string> stopped) : IServiceProvider, IAsyncDisposable
    {
        public object? GetService(Type serviceType) => null;
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            stopped.Add(name);
        }
    }

    [TestMethod]
    public async Task OptionalConsumer_ThrowingCallback_DoesNotInterruptProviderEnableOrUnload()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var name = "test-optional-" + Guid.NewGuid().ToString("N");
            var directory = Path.Combine(Path.GetTempPath(), name);
            Directory.CreateDirectory(directory);
            var events = Path.Combine(directory, "events.txt");
            var configPath = KitopiaPaths.GetConfigFilePath(name + "#PluginLifecycle.FixtureConfig");
            File.WriteAllText(configPath, JsonSerializer.Serialize(new { FailureStage = "optional", EventsFile = events }));
            var previousServices = ServiceManager.Services;
            var previousPluginServices = PluginCore.Kitopia.ServiceProvider;
            using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton<IHotKetImpl>(new HotKeyImpl())
                .AddSingleton<IConfigProvider, ConfigManger>().BuildServiceProvider();
            ServiceManager.Services = services;
            PluginCore.Kitopia.ServiceProvider = services;
            var provider = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    Name = "Provider", NameSign = name + "-provider", Version = "1.0.0", Main = "PluginUnload.dll", Dependencies = []
                },
                Path = Path.Combine(AppContext.BaseDirectory, "PluginFixture") + Path.DirectorySeparatorChar,
                FullPath = Path.Combine(AppContext.BaseDirectory, "PluginFixture", "PluginUnload.dll")
            };
            var consumer = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    Name = "Consumer", NameSign = name, Version = "1.0.0", Main = "PluginLifecycle.dll", Dependencies = [],
                    OptionalDependencies = new() { [provider.ToPlgString()] = "[1.0.0,2.0.0)" }
                },
                Path = provider.Path, FullPath = Path.Combine(provider.Path, "PluginLifecycle.dll")
            };
            try
            {
                await PluginManager.EnableOneAsync(consumer);
                await PluginManager.EnableOneAsync(provider);
                Assert.IsTrue(PluginManager.GetEnablePlugins().ContainsKey(provider.ToPlgString()));
                CollectionAssert.Contains(File.ReadAllLines(events), "optional:" + provider.ToPlgString());
                Assert.IsTrue(await PluginManager.UnloadCoreAsync(provider));
                Assert.IsFalse(PluginManager.GetEnablePlugins().ContainsKey(provider.ToPlgString()));
                Assert.IsTrue(PluginManager.GetEnablePlugins().ContainsKey(consumer.ToPlgString()));
                CollectionAssert.Contains(File.ReadAllLines(events), "optional:");
            }
            finally
            {
                await PluginManager.UnloadCoreAsync(consumer);
                await PluginManager.UnloadCoreAsync(provider);
                ConfigManger.RemoveConfig(name);
                ServiceManager.Services = previousServices;
                PluginCore.Kitopia.ServiceProvider = previousPluginServices;
                File.Delete(configPath);
                File.Delete(configPath + ".bak");
                Directory.Delete(directory, true);
            }
            return true;
        });
    }

    [TestMethod]
    public async Task SettingPage_Unloaded_ReleasesConfigWithoutSavingChanges()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previousServices = ServiceManager.Services;
            using var provider = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
            ServiceManager.Services = provider;
            var page = new SettingPage();
            var window = new Window { Content = page };
            try
            {
                var config = ShowAndUnloadSettings(page, window);
                for (var attempt = 0; attempt < 10 && config.IsAlive; attempt++)
                {
                    await Task.Delay(50);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    GC.Collect();
                }
                Assert.IsFalse(config.IsAlive, "A cached settings page must not retain a plugin config through its controls.");
                GC.KeepAlive(page);
            }
            finally
            {
                window.Close();
                ServiceManager.Services = previousServices;
            }
            return true;
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ShowAndUnloadSettings(SettingPage page, Window window)
    {
        var config = new SettingsConfig { Name = "test-unload-settings" };
        page.ChangeConfig(config);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(page.IsLoaded);
        config.ConfigChanged += (_, _) => Assert.Fail("Releasing controls must not change configuration values.");
        window.Content = null;
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(page.IsLoaded);
        Assert.IsEmpty(page.FindControl<StackPanel>("StackPanel")!.Children);
        Assert.AreEqual(HotKeyType.Mouse, config.Mode);
        return new WeakReference(config);
    }

    private sealed class SettingsConfig : ConfigBase
    {
        [ConfigField("Folders", "", fieldType: ConfigFieldType.目录列表)]
        public ObservableCollection<string> Folders = [];

        [ConfigField<HotKeyType>("Mode", "")]
        public HotKeyType Mode = HotKeyType.Mouse;

        [ConfigField("Clear folders", "", fieldType: ConfigFieldType.按钮, actionName: "Clear")]
        public void ClearFolders() => Folders.Clear();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("config")]
    [DataRow("no-hotkeys")]
    [DataRow("factory")]
    [DataRow("enable")]
    [DataRow("disable")]
    public async Task Unload_AfterLifecycleStage_CleansRegistrationsAndReportsRetainedContext(string failureStage)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            await ExerciseLifecycleAsync(failureStage);
            return true;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Unload_RequiresContextCollection_BlocksRetainedInstance(bool retainContext)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var name = "test-unload-" + Guid.NewGuid().ToString("N");
            var previousServices = ServiceManager.Services;
            using var provider = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton<IHotKetImpl>(new HotKeyImpl()).BuildServiceProvider();
            ServiceManager.Services = provider;
            var info = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    Name = name, NameSign = name, Version = "1.0.0", Main = "PluginUnload.dll", Dependencies = new()
                },
                Path = Path.Combine(AppContext.BaseDirectory, "PluginFixture") + Path.DirectorySeparatorChar,
                FullPath = Path.Combine(AppContext.BaseDirectory, "PluginFixture", "PluginUnload.dll")
            };
            try
            {
                var weak = await EnableAndRetainDuringUnloadAsync(info, retainContext);
                Assert.IsTrue(await PluginManager.UnloadCoreAsync(info));
                Assert.IsFalse(weak.IsAlive, "Success must mean the collectible context was actually reclaimed.");
                Assert.IsFalse(info.UnloadFailed);
                await PluginManager.EnableOneAsync(info);
                Assert.IsTrue(await PluginManager.UnloadCoreAsync(info));
            }
            finally
            {
                await PluginManager.UnloadCoreAsync(info);
                ServiceManager.Services = previousServices;
            }
            return true;
        });
    }

    // Keep strong references out of the caller's stack while it verifies GC completion.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> EnableAndRetainDuringUnloadAsync(PluginLocalInfo info,
        bool retainContext, Action? afterEnable = null)
    {
        await PluginManager.EnableOneAsync(info);
        afterEnable?.Invoke();
        var context = PluginManager.GetEnablePlugins()[info.ToPlgString()].AssemblyLoadContext;
        var weak = new WeakReference(context, trackResurrection: true);
        if (retainContext)
        {
            Assert.IsFalse(await PluginManager.UnloadCoreAsync(info));
            Assert.IsTrue(info.UnloadFailed);
            Assert.IsTrue(weak.IsAlive);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => PluginManager.EnableOneAsync(info));
            GC.KeepAlive(context);
        }
        return weak;
    }

    private static void VerifyFloatingDependency(string name, int sourceFormat)
    {
        using var graph = ScenarioGraphEditing.Create();
        var methods = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.Childrens["LifecycleFixture"].Methods;
        var template = methods.Values.Single(n => n.ScenarioMethod is { MethodId: "top-alias" });
        graph.Nodes.Add((ScenarioMethodNode)template.Copy());
        graph.Dependencies[name] = "1.0.*";
        var legacy = JsonSerializer.SerializeToNode(graph, ConfigManger.DefaultOptions)!.AsObject();
        if (sourceFormat == 2)
        {
            legacy["FormatVersion"] = 2;
            legacy["RuntimeVersion"] = "[1.0.0,1.1.0)";
            legacy["Dependencies"]!["Kitopia"] = "[0.0.0]";
        }
        var uuid = ScenarioMarketService.PrepareImport(legacy);
        Assert.IsTrue(ScenarioDependencies.Inspect(legacy).IsCompatible);
        var imported = ScenarioMarketService.ImportVerified(legacy, uuid, default);
        try
        {
            Assert.IsTrue(ScenarioDependencies.Check(imported).IsCompatible);
            var firstWrite = JsonNode.Parse(File.ReadAllBytes(KitopiaPaths.GetCustomScenarioFilePath(uuid)))!.AsObject();
            Assert.AreEqual(3, firstWrite["FormatVersion"]!.GetValue<int>());
            Assert.IsFalse(firstWrite.ContainsKey("RuntimeVersion"));
            Assert.AreEqual(uuid, firstWrite["Uuid"]!.GetValue<string>());
            Assert.AreEqual("[0.0.0]", firstWrite["Dependencies"]!["Kitopia"]!.GetValue<string>());
            using (var firstOpen = CustomScenarioManger.ReadGraph(firstWrite))
                Assert.IsTrue(ScenarioDependencies.Check(firstOpen).IsCompatible);
            Assert.IsTrue(CustomScenarioManger.Save(imported));
            var saved = JsonNode.Parse(File.ReadAllBytes(KitopiaPaths.GetCustomScenarioFilePath(uuid)))!.AsObject();
            using var reopened = CustomScenarioManger.ReadGraph(saved);
            var range = ScenarioDependencies.Check(reopened).Dependencies[name];
            Assert.IsTrue(PluginDependencyService.VersionInRange("1.0.2", range));
            Assert.IsFalse(PluginDependencyService.VersionInRange("1.1.0", range));
            Assert.IsFalse(PluginDependencyService.VersionInRange("1.0.2-beta", range));
        }
        // Keep the import registered for the plugin unload below. RemoveAsync would
        // explicitly save all plugin settings, defeating the no-save assertion.
        finally { File.Delete(KitopiaPaths.GetCustomScenarioFilePath(uuid)); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseLifecycleAsync(string failureStage)
    {
        var name = "test-lifecycle-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), name);
        Directory.CreateDirectory(directory);
        var events = Path.Combine(directory, "events.txt");
        var key = name + "#PluginLifecycle.FixtureConfig";
        var configPath = KitopiaPaths.GetConfigFilePath(key);
        var json = JsonSerializer.Serialize(new { FailureStage = failureStage, EventsFile = events });
        File.WriteAllText(configPath, json);
        var hotkeys = new HotKeyImpl();
        var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>();
        if (failureStage != "no-hotkeys") services.AddSingleton<IHotKetImpl>(hotkeys);
        using var provider = services.AddSingleton<IPluginManger, PluginMangerService>()
            .AddSingleton<ICustomScenarioPluginIntegration, CustomScenarioPluginIntegration>()
            .AddSingleton<IConfigProvider, ConfigManger>().BuildServiceProvider();
        var previousServices = ServiceManager.Services;
        var previousPluginServices = PluginCore.Kitopia.ServiceProvider;
        ServiceManager.Services = provider;
        PluginCore.Kitopia.ServiceProvider = provider;
        var info = new PluginLocalInfo
        {
            PluginBaseInfo = new PluginBaseInfo
            {
                Name = name, NameSign = name, Version = "1.0.0", Main = "PluginLifecycle.dll", Dependencies = new()
            },
            Path = Path.Combine(AppContext.BaseDirectory, "PluginFixture") + Path.DirectorySeparatorChar,
            FullPath = Path.Combine(AppContext.BaseDirectory, "PluginFixture", "PluginLifecycle.dll")
        };
        WeakReference? context = null;
        using var triggerScenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario();
        var installedField = typeof(PluginManager).GetField("AllPluginInfos", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousInstalled = installedField.GetValue(null);
        try
        {
            installedField.SetValue(null, new[] { info });
            if (failureStage is "config" or "factory" or "enable")
            {
                await Assert.ThrowsAsync<Exception>(() => PluginManager.EnableOneAsync(info));
                Assert.IsFalse(PluginManager.GetEnablePlugins().ContainsKey(name));
            }
            else
            {
                context = await EnableAndRetainDuringUnloadAsync(info, false, () =>
                {
                    var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
                    Assert.IsTrue(Kitopia.Feature.Localization.Lang.Current.Keys.Contains("lang.pluginlifecycle.title"));
                    Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.pluginlifecycle.title"),
                        PluginCore.Localization.Lang.Get("lang.pluginlifecycle.title"));
                    var direct = root.Childrens[name].Methods.Single().Value;
                    Assert.AreEqual("Direct fixture method", direct.Title);
                    Assert.IsNotNull(direct.ScenarioMethod);
                    Assert.IsTrue(root.Childrens[name].Methods.ContainsKey(direct.ScenarioMethod.MethodAbsolutelyName));
                    Assert.IsNull(PluginManager.GetEnablePlugins()[name].GetMethod(
                        direct.ScenarioMethod.MethodAbsolutelyName.Replace("DirectScenarioMethod", "UnmarkedScenarioMethod")));
                    var top = root.Childrens["LifecycleFixture"].Methods;
                    Assert.IsTrue(top.Values.Any(node => node.Title == "Top fixture method"));
                    Assert.HasCount(4, top);
                    foreach (var node in top.Values)
                    {
                        Assert.IsNotNull(node.Title);
                        Assert.IsNotNull(node.ScenarioMethod);
                        if (!node.Title.StartsWith("Top fixture", StringComparison.Ordinal)) continue;
                        Assert.IsNotNull(PluginManager.GetEnablePlugins()[name].GetMethod(
                            node.ScenarioMethod.MethodAbsolutelyName, node.ScenarioMethod.MethodId));
                        var jsonNode = JsonSerializer.Serialize(node, ConfigManger.DefaultOptions);
                        var restored = JsonSerializer.Deserialize<ScenarioMethodNode>(jsonNode, ConfigManger.DefaultOptions);
                        Assert.IsNotNull(restored);
                        Assert.IsNotNull(restored.ScenarioMethod);
                        Assert.AreEqual(node.Title, restored.Title);
                        Assert.AreEqual(node.ScenarioMethod.MethodId, restored.ScenarioMethod.MethodId);
                        Assert.IsNotNull(restored.ScenarioMethod.Method);
                        Assert.AreEqual("TopScenarioMethod", restored.ScenarioMethod.Method.Name);
                    }
                    var alias = top.Values.Single(n => n.ScenarioMethod is { MethodId: "top-alias" });
                    var stable = JsonSerializer.SerializeToNode(alias, ConfigManger.DefaultOptions);
                    Assert.IsNotNull(stable);
                    var binding = stable["ScenarioMethod"];
                    Assert.IsNotNull(binding);
                    Assert.IsFalse(binding.AsObject().ContainsKey("ContractVersion"));
                    binding["MethodId"] = "previous.top";
                    binding["MethodAbsolutelyName"] = "former.namespace#FormerMethod|obsolete";
                    binding["ContractVersion"] = 99;
                    var upgraded = stable.Deserialize<ScenarioMethodNode>(ConfigManger.DefaultOptions);
                    Assert.IsNotNull(upgraded);
                    Assert.IsNotNull(upgraded.ScenarioMethod);
                    Assert.AreEqual("top-alias", upgraded.ScenarioMethod.MethodId);
                    var rewritten = JsonSerializer.SerializeToNode(upgraded, ConfigManger.DefaultOptions)!;
                    Assert.IsFalse(rewritten["ScenarioMethod"]!.AsObject().ContainsKey("ContractVersion"));
                    binding["MethodId"] = "unknown.method";
                    binding["MethodAbsolutelyName"] = direct.ScenarioMethod.MethodAbsolutelyName;
                    Assert.ThrowsExactly<CustomScenarioLoadFromJsonException>(() =>
                        stable.Deserialize<ScenarioMethodNode>(ConfigManger.DefaultOptions));
                    var typed = top.Values.Single(node => node.Title == "lang.pluginlifecycle.typed_method");
                    using (var graph = ScenarioGraphEditing.Create())
                    {
                        var changed = (ScenarioMethodNode)typed.Copy();
                        changed.Output[1].InputObject.SerializeType = typeof(string);
                        graph.Nodes.Add(changed);
                        var saved = JsonSerializer.SerializeToNode(graph, ConfigManger.DefaultOptions)!.AsObject();
                        var error = Assert.ThrowsExactly<ScenarioCompatibilityException>(() => CustomScenarioManger.ReadGraph(saved));
                        var issue = error.Compatibility.Issues.Single();
                        Assert.AreEqual("BINDING_FAILED", issue.Code);
                        Assert.AreEqual(name, issue.Name);
                        StringAssert.Contains(issue.Message, "Typed fixture method");
                    }
                    Assert.IsNotNull(typed.ScenarioMethod);
                    Assert.IsNotNull(typed.ScenarioMethod.Method);
                    Assert.IsTrue(top.ContainsKey(typed.ScenarioMethod.MethodAbsolutelyName));
                    Assert.IsNotNull(PluginManager.GetEnablePlugins()[name].GetMethod(
                        typed.ScenarioMethod.MethodAbsolutelyName));
                    typed.Input[2].InputObject.Value = 23;
                    var legacyNode = JsonNode.Parse(JsonSerializer.Serialize(typed, ConfigManger.DefaultOptions))!;
                    var legacyMethod = legacyNode["ScenarioMethod"]!;
                    var legacySignature = string.Join('|', typed.ScenarioMethod.MethodAbsolutelyName.Split('|')
                        .Where((_, index) => index != 3));
                    // A stable ID permits a trailing optional input, never a renamed binding or a missing required input.
                    var legacyInputs = legacyNode["Input"]!["$values"]!.AsArray();
                    legacyInputs.RemoveAt(3);
                    var extended = legacyNode.Deserialize<ScenarioMethodNode>(ConfigManger.DefaultOptions)!;
                    Assert.AreEqual(23, extended.Input[2].InputObject.Value);
                    Assert.AreEqual("offset", extended.Input[3].BindingName);
                    Assert.AreEqual(0, extended.Input[3].InputObject.Value);
                    var count = legacyInputs[2]!;
                    count["BindingName"] = "offset";
                    Assert.ThrowsExactly<CustomScenarioLoadFromJsonException>(() =>
                        legacyNode.Deserialize<ScenarioMethodNode>(ConfigManger.DefaultOptions));
                    count["BindingName"] = "count";
                    legacyInputs.RemoveAt(2);
                    Assert.ThrowsExactly<CustomScenarioLoadFromJsonException>(() =>
                        legacyNode.Deserialize<ScenarioMethodNode>(ConfigManger.DefaultOptions));
                    legacyInputs.Add(count);
                    legacyMethod["MethodAbsolutelyName"] = legacySignature;
                    Assert.AreEqual(typed.ScenarioMethod.Method, PluginManager.GetEnablePlugins()[name]
                        .GetMethod(legacySignature, typed.ScenarioMethod.MethodId));
                    legacyMethod.AsObject().Remove("MethodId");
                    legacyMethod["Attribute"]!["Name"] = "Typed fixture method";
                    legacyMethod["Attribute"]!.AsObject().Remove("Id");
                    legacyMethod["Attribute"]!["ParameterName"]!["input"] = "Fixture input";
                    legacyMethod["Attribute"]!["ParameterName"]!["count"] = "Old count";
                    legacyMethod["Attribute"]!["ParameterName"]!["return"] = "Old result";
                    var legacyOutputs = legacyNode["Output"]!["$values"]!;
                    legacyInputs[0]!["Title"] = "流输入";
                    legacyInputs[1]!["Title"] = "Fixture input";
                    legacyInputs[2]!["Title"] = "Old count";
                    legacyOutputs[0]!["Title"] = "流输出";
                    legacyOutputs[1]!["Title"] = "Old result";
                    foreach (var customLabel in new[] { false, true })
                    {
                        legacyNode["Title"] = customLabel ? "My node" : "Typed fixture method";
                        legacyInputs[2]!["Title"] = customLabel ? "My count" : "Old count";
                        var restored = legacyNode.Deserialize<ScenarioMethodNode>(ConfigManger.DefaultOptions);
                        Assert.IsNotNull(restored);
                        Assert.IsNotNull(restored.ScenarioMethod);
                        Assert.AreEqual(customLabel ? "My node" : "lang.pluginlifecycle.typed_method", restored.Title);
                        Assert.AreEqual(customLabel ? "My count" : "lang.pluginlifecycle.count", restored.Input[2].Title);
                        Assert.AreEqual("lang.pluginlifecycle.input", restored.Input[1].Title);
                        Assert.AreEqual("lang.pluginlifecycle.result", restored.Output[1].Title);
                        Assert.AreEqual("lang.kitopia.stream_input", restored.Input[0].Title);
                        Assert.AreEqual("lang.kitopia.stream_output", restored.Output[0].Title);
                        Assert.AreEqual("Typed fixture method", restored.ScenarioMethod.MethodId);
                        Assert.IsNotNull(restored.ScenarioMethod.Attribute);
                        Assert.AreEqual("lang.pluginlifecycle.typed_method", restored.ScenarioMethod.Attribute.Name);
                        Assert.AreEqual(23, restored.Input[2].InputObject.Value);
                        Assert.AreSame(restored, restored.Input[2].Source);
                        Assert.AreSame(restored, restored.Output[1].Source);
                        Assert.HasCount(4, restored.Input);
                        Assert.AreEqual(0, restored.Input[3].InputObject.Value);
                        Assert.IsTrue(restored.Input[3].InputObject.IsSelf);
                        Assert.AreSame(restored, restored.Input[3].Source);
                    }
                    var localItem = top.Values.Single(node => node.ScenarioMethod is { HasLocalItemInputs: true });
                    Assert.IsNotNull(localItem.ScenarioMethod);
                    Assert.IsNotNull(localItem.ScenarioMethod.Method);
                    localItem.Input[1].InputObject.Value = "CustomScenario:child";
                    Assert.AreEqual(localItem.ScenarioMethod.Method, PluginManager.GetEnablePlugins()[name]
                        .GetMethod(localItem.ScenarioMethod.MethodAbsolutelyName, localItem.ScenarioMethod.MethodId));
                    var localItemJson = JsonNode.Parse(JsonSerializer.Serialize(localItem, ConfigManger.DefaultOptions))!;
                    foreach (var legacy in new[] { false, true })
                    {
                        if (legacy)
                        {
                            localItemJson["ScenarioMethod"]!["Attribute"]!.AsObject().Remove("SupportsLocalItemInputs");
                            localItemJson["ScenarioMethod"]!["MethodAbsolutelyName"] = string.Join('|',
                                localItem.ScenarioMethod.MethodAbsolutelyName.Split('|').Where((_, index) => index != 2));
                        }
                        var restored = localItemJson.Deserialize<ScenarioMethodNode>(ConfigManger.DefaultOptions);
                        Assert.IsNotNull(restored);
                        Assert.IsNotNull(restored.ScenarioMethod);
                        Assert.IsTrue(restored.ScenarioMethod.HasLocalItemInputs);
                        Assert.AreEqual(localItem.ScenarioMethod.Method, restored.ScenarioMethod.Method);
                        Assert.HasCount(2, restored.Input);
                        Assert.AreEqual("CustomScenario:child", restored.Input[1].InputObject.Value);
                        Assert.AreEqual(typeof(SearchViewItem), restored.Input[1].InputObject.ShowType);
                    }
                    var mixed = root.Childrens["Kitopia"].Childrens["节点控制"].Methods;
                    Assert.IsTrue(mixed.Values.Any(node => node.Title == "Condition" &&
                        node.ScenarioMethod is { PluginInfo: { } plugin } && plugin.ToPlgString() == name));
                    Assert.IsTrue(mixed.ContainsKey("Condition"));
                    triggerScenario.AutoTriggers.Add(name + "_FixtureTrigger");
                    Assert.IsTrue(triggerScenario.IsUseThePlugin(name));
                    CustomScenarioManger.CustomScenarios.Add(triggerScenario);
                });
                if (failureStage == "")
                {
                    VerifyFloatingDependency(name, 1);
                    VerifyFloatingDependency(name, 2);
                }
                Assert.IsTrue(ConfigManger.AllConfigs.ContainsKey(key));
            }
            var unloaded = await PluginManager.UnloadCoreAsync(info);
            if (failureStage == "disable") Assert.IsFalse(unloaded);
            if (context is not null && unloaded) Assert.IsFalse(context.IsAlive);
            if (!unloaded)
            {
                Assert.IsTrue(info.UnloadFailed);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => PluginManager.EnableOneAsync(info));
            }
            Assert.IsFalse(System.Runtime.Loader.AssemblyLoadContext.All.Any(context => context.Name == "PluginLifecycle.dll_plugin"));
            Assert.IsFalse(ConfigManger.AllConfigs.ContainsKey(key));
            Assert.IsFalse(Kitopia.Feature.Localization.Lang.Current.Keys.Contains("lang.pluginlifecycle.title"));
            Assert.IsEmpty(hotkeys.GetAllRegistered());
            Assert.IsFalse(CustomScenarioManger.CustomScenarios.Contains(triggerScenario));
            Assert.IsEmpty(provider.GetRequiredService<IActionRegistry>().GetActions());
            Assert.IsFalse(PluginOverall.SearchWindowInputDataAnalyzers.ContainsKey(name));
            Assert.IsFalse(ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.Childrens.ContainsKey(name));
            Assert.IsFalse(ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.Childrens.ContainsKey("LifecycleFixture"));
            var builtInMethods = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.Childrens["Kitopia"]
                .Childrens["节点控制"].Methods;
            Assert.IsFalse(builtInMethods.Values.Any(node =>
            {
                Assert.IsNotNull(node.ScenarioMethod);
                return node.ScenarioMethod.PluginInfo is { } plugin && plugin.ToPlgString() == name;
            }));
            Assert.IsTrue(builtInMethods.ContainsKey("Condition"));
            Assert.AreEqual(json, File.ReadAllText(configPath));
            if (failureStage is "" or "no-hotkeys" or "enable" or "disable")
                CollectionAssert.AreEqual(new[] { "enabled", "stopped", "disposed" }, File.ReadAllLines(events));
        }
        finally
        {
            installedField.SetValue(null, previousInstalled);
            CustomScenarioManger.CustomScenarios.Remove(triggerScenario);
            await PluginManager.UnloadCoreAsync(info);
            ServiceManager.Services = previousServices;
            PluginCore.Kitopia.ServiceProvider = previousPluginServices;
            ConfigManger.RemoveConfig(name);
            File.Delete(configPath);
            File.Delete(configPath + ".bak");
            Directory.Delete(directory, true);
        }
    }
}
