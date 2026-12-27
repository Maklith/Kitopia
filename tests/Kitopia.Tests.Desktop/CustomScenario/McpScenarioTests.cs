using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using PluginCore;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class McpScenarioTests
{
    [TestMethod]
    public void Permissions_Defaults_DisabledWithSeparateApprovalsAndUnknownDenied()
    {
        var config = new KitopiaConfig();
        Assert.IsFalse(config.mcpEnabled);
        Assert.AreEqual(30513, config.mcpPort);
        foreach (var op in new[] { "list", "read", "edit", "save", "overwrite", "run", "triggers", "delete", "result" })
            Assert.AreEqual(McpPermission.Ask, McpAccess.PermissionFor(config, op), op);
        Assert.AreEqual(McpPermission.Allow, McpAccess.PermissionFor(config, "draft"));
        config.mcpPermissions["run"] = McpPermission.Allow;
        config.mcpPermissions["action_execute"] = McpPermission.Allow;
        Assert.AreEqual(McpPermission.Allow, McpAccess.PermissionFor(config, "run"));
        Assert.AreEqual(McpPermission.Ask, McpAccess.PermissionFor(config, "result"));
        Assert.AreEqual(McpPermission.Deny, McpAccess.PermissionFor(config, "action_execute"));
        Assert.IsFalse(JsonSerializer.Serialize(config, ConfigManger.DefaultOptions).Contains("McpToken", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void Catalog_UsesLivePaletteWithoutPublishingUserScenarios()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        using var hidden = ScenarioGraphEditing.Create();
        hidden.Name = "PrivateScenarioName";
        using var registration = registry.Register(hidden);
        using var graph = ScenarioGraphEditing.Create();
        var catalog = new ScenarioCatalog(registry, graph);
        var entries = JsonSerializer.Serialize(catalog.Search("", null, 0, 30));
        StringAssert.Contains(entries, "builtin:Condition");
        Assert.IsFalse(entries.Contains(hidden.Name));
        Assert.ThrowsExactly<McpException>(() => catalog.Create("action:" + hidden.Definition.Id));
        var constant = catalog.Create("constant:String");
        constant.Input[0].InputObject.Value = "secret";
        Assert.IsNull(catalog.Create("constant:String").Input[0].InputObject.Value);
        var details = JsonSerializer.Serialize(catalog.Describe(["builtin:Condition"]));
        StringAssert.Contains(details, "i1");
        StringAssert.Contains(details, "flow");
        Assert.IsFalse(details.Contains("\"contractVersion\""));
        Assert.IsFalse(details.Contains("\"since\""));
    }

    [TestMethod]
    public void Variables_BatchUsesNewDeclarations_ChangedTypeRequiresRebinding()
    {
        var draft = new ScenarioDraft(null);
        try
        {
            using var batch = JsonDocument.Parse("""
                [{"op":"add_node","id":"first","type":"constant:Int32"},
                 {"op":"add_variable","name":"x","type":"int","value":1},
                 {"op":"add_node","id":"get","type":"VariableGet:x"}]
                """);
            draft.Apply(batch.RootElement, null, null, default);
            Assert.IsEmpty(ScenarioGraphEditing.Validate(draft.Graph));
            using var change = JsonDocument.Parse("""
                [{"op":"remove_variable","name":"x"},{"op":"add_variable","name":"x","type":"string"}]
                """);
            draft.Apply(change.RootElement, null, null, default);
            StringAssert.Contains(JsonSerializer.Serialize(ScenarioGraphEditing.Validate(draft.Graph)), "changed_declaration_type");
        }
        finally { draft.Graph.Dispose(); }
    }

    [TestMethod]
    public void ListVariables_RoundTrip_PreserveTypesAndInitialValues()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>().BuildServiceProvider();
        var draft = new ScenarioDraft(null);
        try
        {
            ServiceManager.Services = services;
            using var batch = JsonDocument.Parse("""
                [{"op":"add_variable","type":"files","name":"paths","value":["a","b"]},
                 {"op":"add_variable","type":"string[]","name":"names","value":["c","d"]}]
                """);
            draft.Apply(batch.RootElement, null, null, default);
            var json = JsonSerializer.Serialize(draft.Graph, ConfigManger.DefaultOptions);
            using var loaded = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>(json, ConfigManger.DefaultOptions)!;
            Assert.AreEqual(typeof(IReadOnlyList<string>), loaded.Values["paths"].SerializeType);
            Assert.AreEqual(typeof(string[]), loaded.Values["names"].SerializeType);
            CollectionAssert.AreEqual(new[] { "a", "b" }, (string[])loaded.Values["paths"].Value!);
            CollectionAssert.AreEqual(new[] { "c", "d" }, (string[])loaded.Values["names"].Value!);
        }
        finally
        {
            draft.Graph.Dispose();
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    public void Apply_LateErrorOrCancellation_LeavesOriginalAndPreviousRevisionIntact()
    {
        using var original = ScenarioGraphEditing.Create();
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>().BuildServiceProvider();
        ServiceManager.Services = services;
        ScenarioDraft draft;
        try { draft = new ScenarioDraft(original); }
        finally { ServiceManager.Services = previous; }
        try
        {
            using var first = JsonDocument.Parse("""
                [{"op":"set_metadata","name":"new"},{"op":"add_node","id":"text","type":"constant:String"},
                 {"op":"set_value","port":"text.i0","value":"secret"}]
                """);
            draft.Apply(first.RootElement, null, null, default);
            var firstGraph = draft.Graph;
            Assert.AreEqual(1, draft.Revision);
            Assert.AreNotEqual("new", original.Name);
            Assert.HasCount(2, original.Nodes);
            var description = JsonSerializer.Serialize(ScenarioDraft.Describe(draft.Graph, draft.Nodes, 0, 10));
            Assert.IsFalse(description.Contains("secret"));
            using var bad = JsonDocument.Parse("""
                [{"op":"remove_node","id":"text"},{"op":"add_node","id":"bad","type":"unknown"}]
                """);
            Assert.ThrowsExactly<McpException>(() => draft.Apply(bad.RootElement, null, null, default));
            using var empty = JsonDocument.Parse("[]");
            Assert.ThrowsExactly<OperationCanceledException>(() => draft.Apply(empty.RootElement, null, [], new CancellationToken(true)));
            Assert.AreSame(firstGraph, draft.Graph);
            Assert.AreEqual(1, draft.Revision);
            Assert.AreEqual("secret", ((ScenarioMethodNode)draft.Nodes["text"]).Input[0].InputObject.Value);
            Assert.IsFalse(CustomScenarioManger.CustomScenarios.Contains(draft.Graph));
        }
        finally { draft.Graph.Dispose(); }
    }
}
