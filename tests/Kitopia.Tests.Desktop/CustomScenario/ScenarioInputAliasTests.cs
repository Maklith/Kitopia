using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioInputAliasTests
{
    [ScenarioMethodAttribute("Join", "first=lang.fixture.first", Id = "fixture.join")]
    private static string Join([SelfInput, ScenarioInputAlias("old"), ScenarioInputAlias("older")] string first,
        [SelfInput] string second) => $"{first}:{second}";

    [ScenarioMethodAttribute("Single")]
    private static void Single([ScenarioInputAlias("old")] string first) { }

    [ScenarioMethodAttribute("Plain")]
    private static void Plain(string first) { }

    [ScenarioMethodAttribute("Collision")]
    private static void Collision([ScenarioInputAlias("shared"), ScenarioInputAlias("second")] string first,
        [ScenarioInputAlias("shared")] string second) { }

    private static ScenarioMethodNode CreateNode(string methodName)
    {
        var method = typeof(ScenarioInputAliasTests).GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic);
        Assert.IsNotNull(method, methodName);
        var attribute = method.GetCustomAttribute<ScenarioMethodAttribute>();
        Assert.IsNotNull(attribute, methodName);
        return new ScenarioMethod(ScenarioMethodType.PluginMethod)
        {
            Method = method,
            Attribute = attribute,
            MethodId = ScenarioMethod.GetMethodId(attribute),
            ServiceProvider = ServiceManager.Services
        }.GenerateNode();
    }

    [TestMethod]
    [DataRow("old", "Old label", "lang.fixture.first")]
    [DataRow("older", "My label", "My label")]
    public async Task Load_ExplicitAlias_KeepsConnectorAndArgumentsAndPersistsCurrentName(
        string alias, string title, string expectedTitle)
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            var node = CreateNode(nameof(Join));
            Assert.IsNotNull(node.ScenarioMethod);
            node.ScenarioMethod.PreviousAttribute = new ScenarioMethodAttribute("Join", $"{alias}=Old label");
            var port = node.Input[1];
            port.BindingName = alias;
            port.Title = title;
            port.InputObject.Value = "a";
            node.Input[2].InputObject.Value = "b";

            ((IJsonOnDeserialized)node).OnDeserialized();
            ((IJsonOnDeserialized)node).OnDeserialized();

            Assert.AreSame(port, node.Input[1]);
            Assert.AreEqual(expectedTitle, port.Title);
            Assert.AreEqual("first", port.BindingName);
            Assert.AreEqual("second", node.Input[2].BindingName);
            var values = new ObservableDictionary<string, CustomScenarioValue>();
            Assert.IsTrue(await node.InvokeAsync(default, [], values, values, values));
            Assert.AreEqual("a:b", node.Output[1].InputObject.Value);
            var saved = JsonSerializer.SerializeToNode(node, ConfigManger.DefaultOptions)!;
            Assert.AreEqual("first", saved["Input"]!["$values"]![1]!["BindingName"]!.GetValue<string>());
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public void Load_CurrentNames_AreNotShadowedByAliases()
    {
        var node = CreateNode(nameof(Collision));
        ((IJsonOnDeserialized)node).OnDeserialized();
        Assert.AreEqual("first", node.Input[1].BindingName);
        Assert.AreEqual("second", node.Input[2].BindingName);
    }

    [TestMethod]
    [DataRow(nameof(Collision), 1, "shared")]
    [DataRow(nameof(Collision), 1, "second")]
    [DataRow(nameof(Join), 2, "old")]
    [DataRow(nameof(Join), 1, "OLD")]
    [DataRow(nameof(Join), 1, "unknown")]
    [DataRow(nameof(Join), 1, null)]
    [DataRow(nameof(Single), 1, null)]
    [DataRow(nameof(Plain), 1, null)]
    public void Load_AmbiguousReusedOrUndeclaredName_RejectsWithoutGuessing(string method, int index, string? binding)
    {
        var node = CreateNode(method);
        node.Input[index].BindingName = binding;
        node.Input[index].Title = "old";
        Assert.ThrowsExactly<CustomScenarioLoadFromJsonException>(() => ((IJsonOnDeserialized)node).OnDeserialized());
    }

    [TestMethod]
    public void Load_LegacyUnchangedTitle_RecoversBindingName()
    {
        var node = CreateNode(nameof(Plain));
        node.Input[1].BindingName = null;
        ((IJsonOnDeserialized)node).OnDeserialized();
        Assert.AreEqual("first", node.Input[1].BindingName);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Load_ExplicitAlias_DoesNotBypassTypeOrCustomPortChecks(bool customPort)
    {
        var node = CreateNode(nameof(Join));
        var port = node.Input[1];
        port.BindingName = "old";
        if (customPort) port.IsPluginInputConnector = true;
        else port.InputObject.SerializeType = typeof(int);
        Assert.ThrowsExactly<CustomScenarioLoadFromJsonException>(() => ((IJsonOnDeserialized)node).OnDeserialized());
        Assert.AreEqual("old", port.BindingName);
    }
}
