using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Windows.TaskEditors;
using NodifyM.Avalonia.Controls;
using Point = Avalonia.Point;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.CustomScenario.Views;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Utils;
using ModelContextProtocol;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class OfflineScenarioEditorTests
{
    private static JsonObject Document() => JsonNode.Parse("""
        {
          "$id":"1", "Name":"offline", "FormatVersion":3, "Uuid":"00000000-0000-0000-0000-000000000001",
          "Dependencies":{"Kitopia":"[0.0.0]","offline-missing":"[0.0.0-0,)","unknown-service":"[2.0.0,3.0.0)"},
          "AutoDependencyNames":["offline-missing","unknown-service"],
          "Nodes":{"$id":"2","$values":[
            {"$id":"3","$type":"ScenarioMethodNode","ScenarioMethod":{"Type":11},"Input":[],
             "Output":[{"$id":"4","Source":{"$ref":"3"},"IsConnected":true}]},
            {"$id":"5","$type":"ScenarioMethodNode","ScenarioMethod":{"Type":11},"Input":[],"Output":[]},
            {"$id":"6","$type":"ScenarioMethodNode","Location":"20, 30","Title":"old",
             "ScenarioMethod":{"$id":"1","Type":0,"IsFromPlugin":true,"MethodId":"old.id",
                "PluginInfo":{"PluginBaseInfo":{"NameSign":"offline-missing"}},"extension":[1,2,3]},
             "Input":{"$id":"7","$values":[{"$id":"8","Source":{"$ref":"6"},"Title":"input",
                "InputObject":{"SerializeType":"unknown-service Custom.Type","Value":{"$id":"1","opaque":[123,true,null]}}}]},
             "Output":[]}
          ]},
          "Connections":{"$id":"9","$values":[{"$id":"10","Source":{"$ref":"4"},"Target":{"$ref":"8"}}]}
        }
        """)!.AsObject();

    [TestMethod]
    public void StrictFailure_ExplicitOfflineCopyAndLocalReload_PreserveOpaquePortsAndRejectStaleSaves()
    {
        var previous = ServiceManager.Services;
        using var services = ScenarioPersistenceTests.CreateServices();
        ServiceManager.Services = services;
        var root = Document();
        root["AutoTriggers"] = new JsonArray("unsafe");
        root["RunHotKey"] = new JsonObject();
        string? path = null;
        Kitopia.Desktop.Features.CustomScenario.CustomScenario? scenario = null;
        try
        {
            var failure = Assert.ThrowsExactly<ScenarioCompatibilityException>(() => CustomScenarioManger.ReadGraph(root));
            scenario = CustomScenarioManger.ImportOfflineDraft(root, failure.Compatibility);
            path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
            Assert.AreNotEqual(root["Uuid"]!.GetValue<string>(), scenario.Uuid);
            Assert.IsTrue(scenario.IsOffline);
            Assert.IsFalse(scenario.HasInit);
            var diagnostic = scenario.InitError;
            Assert.IsFalse(scenario.VerifyGraph());
            Assert.AreEqual(diagnostic, scenario.InitError);
            Assert.AreEqual("OFFLINE_DRAFT", ScenarioDependencies.Check(scenario).Issues.Single().Code);
            Assert.ThrowsExactly<ScenarioCompatibilityException>(() => ScenarioDependencies.Serialize(scenario));
            Assert.ThrowsExactly<McpException>(() => new ScenarioDraft(scenario));
            Assert.IsFalse(CustomScenarioManger.Save(scenario));
            Assert.IsNull(services.GetRequiredService<IActionRegistry>().Find(scenario.Definition.Id));
            Assert.IsEmpty(scenario.Nodes);
            var editor = new OfflineScenarioEditorViewModel(scenario);
            var node = editor.Graph.Nodes[2];
            node.Location = new Point(40, 60);
            node.Title = "renamed";
            editor.Provider = "new-missing";
            editor.MethodId = "new.id";
            editor.ReplaceCommand.Execute(null);
            Assert.IsFalse(editor.Dependencies.Groups.Any(group => group.Provider == "offline-missing"));
            StringAssert.Contains(editor.Dependencies.Groups.Single(group => group.Provider == "new-missing").Details, "new.id");
            editor.SaveCommand.Execute(null);
            Assert.IsFalse(editor.IsModified, editor.Status);
            var saved = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            var raw = saved["Nodes"]!["$values"]![2]!;
            Assert.AreEqual("renamed", raw["Title"]!.GetValue<string>());
            Assert.AreEqual("new.id", raw["ScenarioMethod"]!["MethodId"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(root["Nodes"]!["$values"]![2]!["Input"], raw["Input"]));
            Assert.IsTrue(JsonNode.DeepEquals(root["Connections"], saved["Connections"]));
            Assert.IsFalse(saved.ContainsKey("RunHotKey"));
            Assert.IsEmpty(saved["AutoTriggers"]!.AsArray());
            Assert.IsNotNull(saved["Dependencies"]!["unknown-service"]);
            CustomScenarioManger.CustomScenarios.Remove(scenario);
            scenario.Dispose();
            CustomScenarioManger.Load(new FileInfo(path));
            scenario = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == Path.GetFileNameWithoutExtension(path));
            Assert.IsTrue(scenario.IsOffline, scenario.InitError);
            var reopened = new OfflineScenarioEditorViewModel(scenario);
            Assert.AreEqual(new Point(40, 60), reopened.Graph.Nodes[2].Location);
            reopened.Name = "another edit";
            File.WriteAllText(path, "{}");
            reopened.SaveCommand.Execute(null);
            Assert.IsTrue(reopened.IsModified);
            Assert.AreEqual("{}", File.ReadAllText(path));
        }
        finally
        {
            try
            {
                if (scenario != null) CustomScenarioManger.CustomScenarios.Remove(scenario);
                scenario?.Dispose();
                if (path != null) File.Delete(path);
            }
            finally { ServiceManager.Services = previous; }
        }
    }

    [TestMethod]
    public Task Canvas_RendersUnknownMethodAndConnectionWithoutChangingDocument() => HeadlessTest.RunAsync(() =>
    {
        var root = Document();
        using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario
            { HasInit = false, OfflineDocument = root, Name = "offline" };
        var editor = new OfflineScenarioEditorViewModel(scenario);
        var window = new OfflineScenarioEditor { DataContext = editor };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var panel = window.GetVisualDescendants().OfType<ScenarioDependencyPanel>().Single();
            var report = (ScenarioDependencyReport)panel.DataContext!;
            Assert.AreEqual(Lang.Get("lang.kitopia.requirements.offline"), report.Status);
            Assert.HasCount(2, report.Groups);
            Assert.IsFalse(report.Details.Contains("[0.0.0"));
            StringAssert.Contains(report.Details, "old.id");
            StringAssert.Contains(report.Technical!, "v3");
            var canvas = window.FindControl<NodifyEditor>("Editor")!;
            var nodes = canvas.GetVisualDescendants().OfType<Node>().ToArray();
            Assert.HasCount(3, nodes);
            var unknown = nodes.Single(node => node.DataContext == editor.Graph.Nodes[2]);
            Assert.IsTrue(unknown.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "old.id"));
            // Nodify's pending-drag template owns a separate Connection even with no graph edges.
            var connection = editor.Graph.Connections.Single();
            var edge = canvas.GetVisualDescendants().OfType<Connection>()
                .Single(line => ReferenceEquals(line.DataContext, connection));
            Assert.IsTrue(edge.IsEffectivelyVisible);
            Assert.AreNotEqual(edge.Source, edge.Target);
            Assert.AreSame(editor.Graph.Nodes[2], editor.SelectedNode);
            Assert.IsFalse(editor.IsModified);
            Assert.IsTrue(JsonNode.DeepEquals(root, editor.Graph.Root));
            editor.DeleteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(editor.IsModified);
            Assert.IsEmpty(editor.Graph.Connections);
            var updated = (ScenarioDependencyReport)panel.DataContext!;
            Assert.IsFalse(updated.Details.Contains("old.id"));
            Assert.AreEqual("unknown-service", updated.Groups.Single().Provider);
            Assert.HasCount(2, canvas.GetVisualDescendants().OfType<Node>().ToArray());
            Assert.IsFalse(canvas.GetVisualDescendants().Contains(edge));
            Assert.IsFalse(canvas.GetVisualDescendants().OfType<Connection>().Any(line => line.DataContext is OfflineScenarioGraph.Edge));
            Assert.IsTrue(JsonNode.DeepEquals(root, Document()));
        }
        finally
        {
            editor.IsModified = false;
            window.Close();
        }
    });

    [TestMethod]
    [DataRow("bad:name")]
    [DataRow("bad\u007fname")]
    [DataRow("provider ")]
    [DataRow("$ref")]
    [DataRow("Kitopia")]
    public void Replace_InvalidProvider_LeavesRawDocumentUntouched(string provider)
    {
        var root = Document();
        var graph = new OfflineScenarioGraph(root);
        Assert.ThrowsExactly<JsonException>(() => graph.Replace(graph.Nodes[2], provider, "new.id"));
        Assert.IsTrue(JsonNode.DeepEquals(Document(), root));
    }

    [TestMethod]
    public void Delete_ProtectsExternalReferencesAndRemovesOnlyKnownUnusedRequirements()
    {
        var root = Document();
        var graph = new OfflineScenarioGraph(root);
        root["extension"] = new JsonObject { ["$ref"] = "8" };
        var before = root.DeepClone();
        Assert.ThrowsExactly<JsonException>(() => graph.Delete(graph.Nodes[2]));
        Assert.IsTrue(JsonNode.DeepEquals(before, root));
        root.Remove("extension");
        graph.Delete(graph.Nodes[2]);
        Assert.IsEmpty(graph.Connections);
        Assert.IsFalse(graph.Nodes[0].Output[0].Raw["IsConnected"]!.GetValue<bool>());
        Assert.IsNull(root["Dependencies"]!["offline-missing"]);
        Assert.IsNotNull(root["Dependencies"]!["unknown-service"]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RemovingLastMediaMethod_ReleasesBundledServiceButKeepsManualRange(bool manual)
    {
        var root = Document();
        var graph = new OfflineScenarioGraph(root);
        graph.Replace(graph.Nodes[2], "kitopiaex", "ffmpeg.crop_video");
        root["Dependencies"]!["kitopiaffmpeg"] = "[1.0.0,2.0.0)";
        if (manual) root["ExplicitDependencyRanges"] = new JsonObject { ["kitopiaffmpeg"] = "[1.0.0,)" };
        else root["AutoDependencyNames"]!.AsArray().Add("kitopiaffmpeg");
        graph.Delete(graph.Nodes[2]);
        Assert.AreEqual(manual ? "[1.0.0,)" : null, root["Dependencies"]!["kitopiaffmpeg"]?.GetValue<string>());
        Assert.IsNull(root["ExplicitDependencyRanges"]?["kitopiaffmpeg"]);
    }
}
