using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.ConfigField;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace PluginLifecycle;

public sealed class FixtureConfig : ConfigBase
{
    public string FailureStage = "";
    public string EventsFile = "";
    [ConfigField("Fixture", "", fieldType: ConfigFieldType.快捷键)]
    public HotKeyModel Hotkey = new() { Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<HotKeyModel> HotkeyAction => _ => Record("hotkey");
    public void Record(string value) => File.AppendAllLines(EventsFile, [value]);
    public override void AfterLoad()
    {
        if (FailureStage == "config") throw new InvalidOperationException("config failure");
    }
}

public sealed class LifecyclePlugin(FixtureConfig config) : IPlugin
{
    [ScenarioMethod("Direct fixture method")]
    public void DirectScenarioMethod(CancellationToken cancellationToken) { }

    public void UnmarkedScenarioMethod(CancellationToken cancellationToken) { }

    public static IServiceProvider GetServiceProvider()
    {
        var services = Kitopia.ServiceProvider ?? throw new InvalidOperationException("The host must bind services before plugin activation.");
        var config = services.GetRequiredService<IConfigProvider>().Get<FixtureConfig>();
        if (config.FailureStage == "factory") throw new InvalidOperationException("factory failure");
        return new ServiceCollection().AddSingleton(config).AddSingleton<LifecyclePlugin>()
            .AddSingleton<AsyncResource>().BuildServiceProvider();
    }

    public void OnEnabled(IServiceProvider provider, Dictionary<string, IServiceProvider> dependencies)
    {
        provider.GetRequiredService<AsyncResource>();
        config.Record("enabled");
        if (config.FailureStage == "enable") throw new InvalidOperationException("enable failure");
    }

    public void OnDisabled() => throw new InvalidOperationException("The host must await OnDisabledAsync.");
    public void OnOptionalDependenciesChanged(Dictionary<string, IServiceProvider> dependencies)
    {
        config.Record("optional:" + string.Join(",", dependencies.Keys.Order()));
        if (config.FailureStage == "optional") throw new InvalidOperationException("optional callback failure");
    }
    public async ValueTask OnDisabledAsync(CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        config.Record("stopped");
        if (config.FailureStage == "disable") throw new InvalidOperationException("disable failure");
    }
}

[ScenarioMethodCategory("LifecycleFixture", true)]
public sealed class TopScenarioMethods
{
    [ScenarioMethod("Top fixture method")]
    [ScenarioMethod("Top fixture alias", Id = "top-alias", Aliases = ["previous.top"])]
    public static void TopScenarioMethod(CancellationToken cancellationToken) { }

    [ScenarioMethod("lang.pluginlifecycle.typed_method", "input=lang.pluginlifecycle.input",
        "count=lang.pluginlifecycle.count", "offset=lang.pluginlifecycle.offset", "return=lang.pluginlifecycle.result", Id = "Typed fixture method")]
    public static int TypedScenarioMethod(FixtureInput input, [SelfInput] int count,
        [SelfInput] int offset = 0, CancellationToken cancellationToken = default) => count + offset;

    [ScenarioMethod("lang.pluginlifecycle.local_item", Id = "Local item fixture", SupportsLocalItemInputs = true)]
    public static void LocalItemMethod([SelfInput] string item, object[]? inputValues = null,
        CancellationToken cancellationToken = default) { }
}

public sealed class FixtureInput;

public sealed class FixtureTrigger : CustomScenarioTrigger;

[ScenarioMethodCategory("Kitopia/节点控制", true)]
public sealed class MixinScenarioMethods
{
    [ScenarioMethod("Condition")]
    public static void MixinScenarioMethod(CancellationToken cancellationToken) { }
}

public sealed class AsyncResource(FixtureConfig config) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        config.Record("disposed");
    }
}
