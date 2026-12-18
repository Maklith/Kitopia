using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using ScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class McpGraphTests
{
    private static Dictionary<string, ScenarioNodeBase> Roots(ScenarioModel graph) =>
        new() { ["start"] = graph.Nodes[0], ["tick"] = graph.Nodes[1] };

    private static void Apply(ScenarioModel graph, Dictionary<string, ScenarioNodeBase> nodes, string operations)
    {
        using var document = JsonDocument.Parse(operations);
        ScenarioGraphEditing.Apply(graph, nodes, document.RootElement, type => type switch
        {
            "branch" => new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode(),
            "split" => new ScenarioMethod(ScenarioMethodType.OneToMany).GenerateNode(),
            "equal" => new ScenarioMethod(ScenarioMethodType.Equal).GenerateNode(),
            _ => throw new ArgumentException("Unknown node type.")
        });
    }

    [TestMethod]
    [DataRow(typeof(QrCoder), nameof(QrCoder.GenerateQrCode), "text")]
    [DataRow(typeof(WaitDebugNodes), nameof(WaitDebugNodes.WaitForPath), "path")]
    [DataRow(typeof(DateTimeNodes), nameof(DateTimeNodes.Difference), "start,end")]
    [DataRow(typeof(WindowNodes), nameof(WindowNodes.Find), "title")]
    public void Validate_EditablePluginArgumentWithoutUsableDefault_RequiresValueForMcp(Type type, string name, string fields)
    {
        using var graph = ScenarioGraphEditing.Create();
        using var services = new ServiceCollection().BuildServiceProvider();
        var method = type.GetMethod(name)!;
        var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
            ScenarioMethodType.PluginMethod, services).GenerateNode();
        graph.Nodes.Add(node);
        var errors = JsonSerializer.SerializeToElement(ScenarioGraphEditing.Validate(graph));
        Assert.IsFalse(node.InputDataIsEnough(graph.Connections));
        CollectionAssert.AreEqual(fields.Split(','), errors.EnumerateArray().Select(error =>
        {
            Assert.AreEqual("missing_value", error.GetProperty("code").GetString());
            return error.GetProperty("binding").GetString();
        }).ToArray());
        foreach (var field in fields.Split(',')) node.Input.Single(p => p.BindingName == field).InputObject.Value = "2026-01-01";
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        Assert.IsTrue(node.InputDataIsEnough(graph.Connections));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Validate_RequiredValue_TracksBlankLiteralThroughForwarders(bool throughKnot)
    {
        using var graph = ScenarioGraphEditing.Create();
        using var services = new ServiceCollection().BuildServiceProvider();
        var method = typeof(WaitDebugNodes).GetMethod(nameof(WaitDebugNodes.WaitForPath))!;
        var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
            ScenarioMethodType.PluginMethod, services).GenerateNode();
        var constants = ScenarioMethodCategoryGroup.ForEditor(null, graph).Childrens["lang.kitopia.scenarios.base_types"];
        var text = (ScenarioMethodNode)constants.Methods.Values.Single(n =>
            n.Input[0].InputObject.SerializeType == typeof(string) && !n.Input[0].OnlySelfInput).Copy();
        text.Input[0].InputObject.Value = "  ";
        graph.Nodes.Add(text);
        graph.Nodes.Add(node);
        var path = node.Input.Single(p => p.BindingName == "path");
        if (throughKnot)
        {
            var edge = new ConnectionItem { Source = text.Output[0], Target = path };
            graph.Connections.Add(edge);
            var editor = new TaskEditorViewModel();
            editor.Load(graph);
            editor.SplitConnection(edge, default);
        }
        else
        {
            var forward = (ScenarioMethodNode)text.Copy();
            forward.Input[0].InputObject.Value = "unused";
            graph.Nodes.Add(forward);
            graph.Connections.Add(new ConnectionItem { Source = text.Output[0], Target = forward.Input[0] });
            graph.Connections.Add(new ConnectionItem { Source = forward.Output[0], Target = path });
        }
        var error = JsonSerializer.SerializeToElement(ScenarioGraphEditing.Validate(graph).Single());
        Assert.AreEqual("missing_value", error.GetProperty("code").GetString());
        Assert.AreEqual("path", error.GetProperty("binding").GetString());
        Assert.IsFalse(node.InputDataIsEnough(graph.Connections));
        text.Input[0].InputObject.Value = @"C:\Example";
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        Assert.IsTrue(node.InputDataIsEnough(graph.Connections));
    }

    [TestMethod]
    public void Create_ApplyAndCopy_UsesEditorRootsWithoutSavingRunningOrRetainingCallbacks()
    {
        using var graph = ScenarioGraphEditing.Create();
        var nodes = Roots(graph);
        Assert.HasCount(2, graph.Nodes);
        Assert.AreEqual(ActionSurface.Home | ActionSurface.Scenario, graph.ActionSurfaces);
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        var saved = false;
        graph.Saved += (_, _) => saved = true;
        Apply(graph, nodes, """
            [{"op":"set_metadata","name":"Test","description":"Draft"},
             {"op":"add_node","type":"split","id":"a"},
             {"op":"set_value","port":"a.i1","value":3},
             {"op":"add_node","type":"split","id":"b"},
             {"op":"connect","from":"start.o0","to":"a.i0"},
             {"op":"connect","from":"a.o2","to":"b.i0"},
             {"op":"arrange"}]
            """);
        Assert.AreEqual("Test", graph.Name);
        Assert.AreEqual("Draft", graph.Description);
        Assert.IsTrue(nodes["b"].Location.X > nodes["a"].Location.X);
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        using var copy = new ScenarioModel();
        TaskEditorViewModel.CopyGraph(graph, copy, null);
        Assert.HasCount(2, copy.Connections);
        Assert.IsTrue(copy.Connections.All(edge => edge.Source.IsConnected && edge.Target.IsConnected &&
            edge.SplitConnectionCommand == null));
        Assert.AreSame(copy.Nodes[2], copy.Connections[1].Source.Source);
        Assert.AreNotSame(nodes["a"], copy.Nodes[2]);

        Apply(graph, nodes, """
            [{"op":"set_value","port":"a.i1","value":1},
             {"op":"disconnect","from":"start.o0","to":"a.i0"},
             {"op":"remove_node","id":"a"}]
            """);
        Assert.IsFalse(nodes.ContainsKey("a"));
        Assert.IsFalse(((ScenarioMethodNode)nodes["b"]).Input[0].IsConnected);
        Assert.IsEmpty(graph.Connections);
        Assert.HasCount(2, copy.Connections);
        Assert.AreEqual(3, ((ScenarioMethodNode)copy.Nodes[2]).Input[1].InputObject.Value);
        Assert.IsFalse(saved);
        Assert.AreEqual(default, graph.LastRun);
    }

    [TestMethod]
    public void Apply_ChangingEntries_RemovesAutomaticPortsAndEdgesButRetainsManualInput()
    {
        using var graph = ScenarioGraphEditing.Create();
        var nodes = Roots(graph);
        Apply(graph, nodes, """
            [{"op":"add_input","name":"query","type":"string"},
             {"op":"set_entries","entries":["Search","Scenario"]},
             {"op":"add_node","id":"compare","type":"equal"},
             {"op":"connect","from":"start.o1","to":"compare.i1"},
             {"op":"connect","from":"start.o3","to":"compare.i2"}]
            """);
        var start = (ScenarioMethodNode)nodes["start"];
        Assert.HasCount(5, start.Output);
        Assert.AreEqual("query", start.Output[1].BindingName);
        Assert.AreEqual("inputs", start.Output[2].BindingName);
        Assert.AreEqual("inputs", start.Output[3].EntrySource);
        Assert.IsTrue(graph.AutoCreatedInputNames.SetEquals(["inputs"]));
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        Apply(graph, nodes, """[{"op":"set_entries","entries":["Scenario"]}]""");
        Assert.IsTrue(graph.IsHaveInputValue);
        Assert.HasCount(2, start.Output);
        Assert.AreSame(start.Output[1], graph.Connections.Single().Source);
        Assert.IsFalse(((ScenarioMethodNode)nodes["compare"]).Input[2].IsConnected);
        Apply(graph, nodes, """[{"op":"remove_input","name":"query"}]""");
        Assert.IsFalse(graph.IsHaveInputValue);
        Assert.HasCount(1, start.Output);
        Assert.IsEmpty(graph.Connections);
    }

    [TestMethod]
    public void Apply_VariableDeclarations_SeparateStoredAndTemporaryValues()
    {
        using var graph = ScenarioGraphEditing.Create();
        var nodes = Roots(graph);
        Apply(graph, nodes, """
            [{"op":"add_variable","name":"count","type":"int","value":7},
             {"op":"add_variable","name":"count","temporary":true}]
            """);
        Assert.AreEqual(7, graph.Values["count"].Value);
        Assert.AreEqual(typeof(object), graph.TempValue["count"].SerializeType);
        Apply(graph, nodes, """[{"op":"remove_variable","name":"count","temporary":true}]""");
        Assert.IsTrue(graph.Values.ContainsKey("count"));
        Assert.IsFalse(graph.TempValue.ContainsKey("count"));
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("[null]")]
    [DataRow("""[{"op":"run"}]""")]
    [DataRow("""[{"op":"remove_node","id":"tick"}]""")]
    [DataRow("""[{"op":"add_node","id":"a","type":"split"}]""")]
    [DataRow("""[{"op":"add_input","name":"x","type":"System.IO.FileInfo"}]""")]
    [DataRow("""[{"op":"set_entries","entries":["1"]}]""")]
    [DataRow("""[{"op":"set_entries","entries":["Explorer","ScreenCapture"]}]""")]
    [DataRow("""[{"op":"set_value","port":"a.i1","value":11}]""")]
    [DataRow("""[{"op":"set_value","port":"a.i1","value":{"$type":"not a number"}}]""")]
    [DataRow("""[{"op":"set_value","port":"a.o0","value":1}]""")]
    [DataRow("""[{"op":"set_value","port":"a.i0","value":1}]""")]
    [DataRow("""[{"op":"connect","from":"start.o0","to":"a.i1"}]""")]
    [DataRow("""[{"op":"connect","from":"start.o00","to":"a.i0"}]""")]
    [DataRow("""[{"op":"connect","from":"start.o1","to":"a.i0"}]""")]
    [DataRow("""[{"op":"connect","from":"a.i0","to":"start.o0"}]""")]
    [DataRow("""[{"op":"connect","from":"a.o0","to":"missing.i0"}]""")]
    [DataRow("""[{"op":"disconnect","from":"start.o0","to":"a.i0"}]""")]
    [DataRow("""[{"op":"connect","from":"b.o0","to":"a.i0"}]""")]
    public void Apply_InvalidOperation_RejectsDraft(string operations)
    {
        using var graph = ScenarioGraphEditing.Create();
        var nodes = Roots(graph);
        Apply(graph, nodes, """
            [{"op":"add_node","id":"a","type":"split"},
             {"op":"add_node","id":"b","type":"split"},
             {"op":"connect","from":"a.o0","to":"b.i0"}]
            """);
        Assert.ThrowsExactly<ArgumentException>(() => Apply(graph, nodes, operations));
    }

    [TestMethod]
    public void Validate_MissingTriggerAndRequiredInput_ReportsLocationsWithoutMutatingGraph()
    {
        using var graph = ScenarioGraphEditing.Create();
        var nodes = Roots(graph);
        Apply(graph, nodes, """
            [{"op":"add_node","id":"a","type":"branch"},
             {"op":"connect","from":"start.o0","to":"a.i0"}]
            """);
        graph.AutoTriggers.Add("Kitopia_SoftwareStarted");
        graph.AutoTriggers.Add("test:missing-trigger");
        var branch = (ScenarioMethodNode)nodes["a"];
        branch.Status = NodeStatus.Verified;
        branch.RunError = "previous";
        graph.InitError = "existing";
        var errors = JsonSerializer.SerializeToElement(ScenarioGraphEditing.Validate(graph));
        Assert.AreEqual(2, errors.GetArrayLength());
        var trigger = errors.EnumerateArray().Single(item => item.GetProperty("code").GetString() == "missing_trigger");
        Assert.AreEqual("test:missing-trigger", trigger.GetProperty("trigger").GetString());
        var missing = errors.EnumerateArray().Single(item => item.GetProperty("code").GetString() == "missing_input");
        Assert.AreEqual(2, missing.GetProperty("nodeIndex").GetInt32());
        Assert.AreEqual("i1", missing.GetProperty("port").GetString());
        Assert.AreEqual(NodeStatus.Verified, branch.Status);
        Assert.AreEqual("previous", branch.RunError);
        Assert.AreEqual("existing", graph.InitError);
        Assert.IsTrue(graph.HasInit);
        Assert.HasCount(2, graph.AutoTriggers);
        Assert.AreEqual(default, graph.LastRun);
    }

    [TestMethod]
    public void Validate_ExistingInvalidEdges_DetectsCycleAndStalePort()
    {
        using var graph = ScenarioGraphEditing.Create();
        var nodes = Roots(graph);
        Apply(graph, nodes, """
            [{"op":"add_node","id":"a","type":"split"},
             {"op":"add_node","id":"b","type":"split"},
             {"op":"connect","from":"a.o0","to":"b.i0"}]
            """);
        var a = (ScenarioMethodNode)nodes["a"];
        var b = (ScenarioMethodNode)nodes["b"];
        graph.Connections.Add(new ConnectionItem { Source = b.Output[0], Target = a.Input[0] });
        var errors = JsonSerializer.SerializeToElement(ScenarioGraphEditing.Validate(graph));
        Assert.AreEqual("cycle", errors[0].GetProperty("code").GetString());
        b.Output.RemoveAt(0);
        errors = JsonSerializer.SerializeToElement(ScenarioGraphEditing.Validate(graph));
        Assert.AreEqual("dangling_connection", errors[0].GetProperty("code").GetString());
        Assert.AreEqual(1, errors[0].GetProperty("connectionIndex").GetInt32());
    }

    [TestMethod]
    public void Literal_OnlyAcceptsDeclaredSafeTypesAndDefinedEnumNames()
    {
        using var document = JsonDocument.Parse("""["Search", ["a", "b"], [1], 1e500, "1"]""");
        var values = document.RootElement;
        Assert.AreEqual(ActionSurface.Search, ScenarioGraphEditing.Literal(typeof(ActionSurface), values[0]));
        CollectionAssert.AreEqual(new[] { "a", "b" },
            (string[])ScenarioGraphEditing.Literal(typeof(IReadOnlyList<string>), values[1]));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioGraphEditing.Literal(typeof(object), values[0]));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioGraphEditing.Literal(typeof(string[]), values[2]));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioGraphEditing.Literal(typeof(double), values[3]));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioGraphEditing.Literal(typeof(ActionSurface), values[4]));
    }
}
