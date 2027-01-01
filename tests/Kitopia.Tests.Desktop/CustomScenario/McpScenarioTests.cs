using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Services;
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
    public void Catalog_PlanFiltersBeforeRankingEachTermAndSearchKeepsRelatedMatches()
    {
        using var graph = ScenarioGraphEditing.Create();
        var catalog = new ScenarioCatalog(null, graph);
        var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 1,
            ["constant:String", "constant:Boolean"], outputType: "boolean", plan: true));
        var terms = plan.GetProperty("byTerm");
        Assert.AreEqual(0, terms.GetProperty("constant:String").GetArrayLength());
        Assert.AreEqual("constant:Boolean", terms.GetProperty("constant:Boolean")[0].GetString());
        var search = JsonSerializer.SerializeToElement(catalog.Search("constant:String", null, 0, 1, outputType: "boolean"));
        Assert.AreEqual("NO_MATCHING_SIGNATURE", search.GetProperty("reason").GetString());
        Assert.AreEqual("constant:String", search.GetProperty("related")[0].GetProperty("id").GetString());
    }

    private sealed class PaletteProbe : IAction
    {
        public int Reads { get; set; }
        public ActionSurface Surfaces { get; set; } = ActionSurface.Home;

        public ActionDefinition Definition
        {
            get
            {
                Reads++;
                return new ActionDefinition
                {
                    Id = "test/palette", Name = "Palette probe", Description = "", Category = "Test",
                    IconSymbol = 0, Order = 0, Surfaces = Surfaces
                };
            }
        }

        public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [TestMethod]
    public Task Edit_DryRunAndCommit_BuildPaletteOncePerRequestAndBindCandidateVariables() => HeadlessTest.RunAsync(async () =>
    {
        var config = new KitopiaConfig { mcpEnabled = true };
        typeof(KitopiaConfig).GetField("_mcpToken", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(config, new Lazy<string>("test-only"));
        ConfigManger.Configs = new() { [config.Name] = config };
        using var services = new ServiceCollection().AddSingleton<ITaskEditorOpenService, TaskEditorOpenService>()
            .AddSingleton<IPluginManger, PluginMangerService>().AddSingleton<IActionRegistry, ActionRegistry>()
            .BuildServiceProvider();
        ServiceManager.Services = services;
        using var tools = new ScenarioTools(services);
        // A Home-only action is read once by GetActions and filtered out before editor node creation.
        var probe = new PaletteProbe();
        using var registration = services.GetRequiredService<IActionRegistry>().Register(probe);
        var first = (await tools.Edit(default, [new("add_variable", Name: "x", Type: "int")])).StructuredContent!.Value;
        var id = first.GetProperty("draftId").GetString()!;
        probe.Reads = 0;
        ScenarioOperation[] batch = [
            new("add_node", "constant", "constant:Int32"),
            new("remove_variable", Name: "x"), new("add_variable", Name: "x", Type: "string"),
            new("add_node", "stored", "VariableGet:x"), new("add_variable", Name: "local", Temporary: true),
            new("add_node", "temp", "TempVariableGet:local")
        ];
        var trial = (await tools.Edit(default, batch, id, 1, dryRun: true)).StructuredContent!.Value;
        Assert.AreEqual(1, probe.Reads);
        Assert.IsTrue(trial.GetProperty("valid").GetBoolean(), trial.ToString());
        var plan = trial.GetProperty("planId").GetString();
        var before = (await tools.Get(id, default)).StructuredContent!.Value;
        Assert.AreEqual(1, before.GetProperty("revision").GetInt32());
        Assert.AreEqual(2, before.GetProperty("graph").GetProperty("total").GetInt32());
        config.mcpPermissions["draft"] = McpPermission.Deny;
        var denied = await Assert.ThrowsExactlyAsync<McpException>(() => tools.Edit(default, planId: plan));
        StringAssert.Contains(denied.Message, "ACCESS_DENIED");
        Assert.AreEqual(1, probe.Reads);
        config.mcpPermissions["draft"] = McpPermission.Allow;
        var committed = (await tools.Edit(default, planId: plan, includeGraph: true)).StructuredContent!.Value;
        Assert.AreEqual(2, probe.Reads);
        Assert.AreEqual(2, committed.GetProperty("revision").GetInt32());
        Assert.IsTrue(committed.GetProperty("valid").GetBoolean(), committed.ToString());
        var graph = (await tools.Get(id, default)).StructuredContent!.Value.GetProperty("graph");
        var stored = graph.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "stored");
        var output = stored.GetProperty("ports").EnumerateArray().Single(p => p.GetProperty("key").GetString() == "o1");
        Assert.AreEqual("string", output.GetProperty("type").GetString());

        var next = (await tools.Edit(default, [new("add_node", "more", "constant:Int32")], id, 2, dryRun: true))
            .StructuredContent!.Value;
        probe.Surfaces = ActionSurface.Scenario;
        var stale = await Assert.ThrowsExactlyAsync<McpException>(() => tools.Edit(default, planId: next.GetProperty("planId").GetString()));
        StringAssert.Contains(stale.Message, "PLAN_STALE");
        var after = (await tools.Get(id, default)).StructuredContent!.Value;
        Assert.AreEqual(2, after.GetProperty("revision").GetInt32());
        Assert.IsTrue(JsonElement.DeepEquals(graph, after.GetProperty("graph")));
    });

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
            var firstGraph = draft.Graph;
            var firstNodes = draft.Nodes;
            Assert.AreNotSame(original.Nodes[0], firstNodes["start"]);
            draft.Apply(first.RootElement, null, null, default, unpublished: true);
            Assert.AreSame(firstGraph, draft.Graph);
            Assert.AreSame(firstNodes, draft.Nodes);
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
            draft.Apply(empty.RootElement, null, null, default);
            Assert.AreEqual(2, draft.Revision);
            Assert.AreNotSame(firstGraph, draft.Graph);
            Assert.AreSame(draft.Graph.Nodes[2], draft.Nodes["text"]);
            Assert.AreNotSame(firstNodes["text"], draft.Nodes["text"]);
        }
        finally { draft.Graph.Dispose(); }
    }
}
