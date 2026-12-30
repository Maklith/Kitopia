using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.CustomScenario.Views;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Windows.TaskEditors;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using ScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioDependencyEditorTests
{
    [TestMethod]
    public async Task Editor_RemoveLastPluginNode_DropsDependencyWithoutChangingSavedDeclarations()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            using var scenario = editor.Scenario;
            try
            {
                var plugin = new PluginLocalInfo
                {
                    PluginBaseInfo = new PluginBaseInfo { NameSign = "dependencyfixture", Version = "1.2.0" }
                };
                var sign = plugin.ToPlgString();
                var method = new ScenarioMethod(ScenarioMethodType.PluginMethod)
                {
                    PluginInfo = plugin, MethodId = "fixture.read"
                };
                var first = new ScenarioMethodNode { ScenarioMethod = method };
                var second = new ScenarioMethodNode { ScenarioMethod = method };
                scenario.Nodes.Add(first);
                Assert.AreEqual("[0.0.0-0,)", editor.Dependencies.Requirements[sign]);
                Assert.IsTrue(PluginDependencyService.VersionInRange("3.0.0", editor.Dependencies.Requirements[sign]));
                var group = editor.Dependencies.Groups.Single();
                Assert.AreEqual(sign, group.Provider);
                Assert.AreEqual(Lang.Get("lang.kitopia.plugins.dependency_missing"), group.Status);
                StringAssert.Contains(group.Details, "fixture.read");
                Assert.IsFalse(group.Details.Contains(ScenarioDependencies.AnyVersion));
                scenario.Dependencies[sign] = "[1.1.0,3.0.0)";
                scenario.AutoDependencyNames.Add(sign);
                scenario.Dependencies["manual"] = "[2.0.0,)";
                editor.Load(scenario);
                var range = editor.Dependencies.Requirements[sign];
                Assert.IsTrue(PluginDependencyService.VersionInRange("1.1.0", range));
                Assert.AreEqual("[0.0.0-0,)", range, "A previous automatic range is not a manual constraint.");
                Assert.IsTrue(PluginDependencyService.VersionInRange("1.0.0", range));
                Assert.IsTrue(PluginDependencyService.VersionInRange("2.0.0-rc.1", range));
                Assert.IsTrue(PluginDependencyService.VersionInRange("3.0.0", range));
                Assert.AreEqual("[2.0.0,)", editor.Dependencies.Requirements["manual"]);
                var manual = editor.Dependencies.Groups.Single(item => item.Provider == "manual");
                StringAssert.Contains(manual.Details, "≥2.0.0");
                Assert.AreEqual(Lang.Get("lang.kitopia.requirements.manual"), manual.Summary);
                scenario.Nodes.Add(second);
                Assert.AreEqual(Lang.Format("lang.kitopia.requirements.nodes", 1),
                    editor.Dependencies.Groups.Single(item => item.Provider == sign).Summary);
                editor.DelNodeCommand.Execute(first);
                Assert.AreEqual(range, editor.Dependencies.Requirements[sign]);
                editor.DelNodeCommand.Execute(second);
                Assert.IsFalse(editor.Dependencies.Requirements.ContainsKey(sign));
                Assert.IsFalse(editor.Dependencies.Requirements.ContainsKey("Kitopia"));
                Assert.AreEqual("[1.1.0,3.0.0)", scenario.Dependencies[sign]);
                Assert.AreEqual("[2.0.0,)", scenario.Dependencies["manual"]);
                editor.IsPreview = true;
                editor.Load(scenario);
                Assert.AreEqual("[2.0.0,)", editor.Dependencies.Requirements["manual"]);
                Assert.IsFalse(editor.Dependencies.Requirements.ContainsKey(sign));
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(editor);
            }
            return Task.FromResult(true);
        });
    }

    [TestMethod]
    public void Editor_CountsDistinctStaticActionsByIdAcrossGenericAndNamedNodes()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            var registry = services.GetRequiredService<IActionRegistry>();
            using var graph = new ScenarioModel();
            foreach (var action in KitopiaActions.Create(services).Where(a => a.Definition.Id is "kitopia/search" or "kitopia/index"))
            {
                registry.Register(action);
                var node = new ScenarioMethod(ScenarioMethodType.Action).GenerateNode();
                node.Input[1].InputObject.Value = action.Definition.Id;
                graph.Nodes.Add(node);
            }
            var generic = new ScenarioDependencyReport(ScenarioDependencies.CheckForDisplay(graph)).Groups.Single();
            Assert.AreEqual(Lang.Format("lang.kitopia.requirements.nodes", 2), generic.Summary);
            StringAssert.Contains(generic.Details, "kitopia/search");
            StringAssert.Contains(generic.Details, "kitopia/index");
            graph.Nodes.Add(ScenarioMethod.CreateActionNode(registry.Find("kitopia/search")!));
            var mixed = new ScenarioDependencyReport(ScenarioDependencies.CheckForDisplay(graph)).Groups.Single();
            Assert.AreEqual(generic.Summary, mixed.Summary);
            Assert.HasCount(2, mixed.Details.Split(Environment.NewLine));
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public async Task Editor_ReadOnlyList_TracksVariableAndInputTypes()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var previous = ServiceManager.Services;
            using var provider = new ServiceCollection().AddSingleton<IPluginManger, FixtureManager>().BuildServiceProvider();
            ServiceManager.Services = provider;
            var editor = new TaskEditorViewModel();
            using var scenario = editor.Scenario;
            var window = new TaskEditor { DataContext = editor, Width = 1280, Height = 800 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var panel = window.FindControl<ScenarioDependencyPanel>("DependencyPanel")!;
                var list = panel.FindControl<ItemsControl>("DependencyList")!;
                Assert.AreEqual(0, list.ItemCount);
                StringAssert.Contains(editor.Dependencies.Technical!, "v3");
                scenario.Values.Add("stored", new CustomScenarioValue(typeof(Uri), null!));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.IsTrue(editor.IsModified);
                Assert.AreEqual(1, list.ItemCount);
                var labels = list.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
                Assert.Contains("dependencyfixture", labels);
                Assert.Contains(Lang.Format("lang.kitopia.requirements.type", nameof(Uri)), labels);
                Assert.Contains(Lang.Get("lang.kitopia.plugins.dependency_missing"), labels);
                Assert.IsFalse(labels.Any(label => label?.Contains("v3") == true || label?.Contains("[0.0.0-0,)") == true));
                Assert.IsFalse(list.GetVisualDescendants().Any(control => control is TextBox));
                var expander = list.GetVisualDescendants().OfType<Expander>().Single();
                Assert.IsTrue(expander.IsExpanded);
                expander.IsExpanded = false;
                Assert.IsTrue(editor.Dependencies.Groups.Single().HasIssue);
                editor.InputValues.Add("input", new CustomScenarioValue(typeof(Uri), null!));
                scenario.Values.Remove("stored");
                Assert.AreEqual(1, list.ItemCount);
                editor.InputValues.Remove("input");
                Assert.AreEqual(0, list.ItemCount);
                scenario.TempValue.Add("temp", new CustomScenarioValue(typeof(Uri), null!));
                Assert.AreEqual(1, list.ItemCount);
                scenario.TempValue.Remove("temp");
                Assert.AreEqual(0, list.ItemCount);
            }
            finally
            {
                editor.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                ServiceManager.Services = previous;
            }
            return Task.FromResult(true);
        });
    }

    private sealed class FixtureManager : IPluginManger
    {
        public Type GetType(string[] name) => throw new NotSupportedException();
        public PluginBaseInfo? GetPluginInfo(Type type) => type == typeof(Uri)
            ? new PluginBaseInfo { NameSign = "dependencyfixture", Version = "1.2.0" } : null;
        public bool IsTypeFromThePlugin(Type type, string pluginName) => GetPluginInfo(type)?.NameSign == pluginName;
    }

    [TestMethod]
    public async Task Editor_SaveFailure_PreservesDeclarationsUntilRetryWithCurrentGraph()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            using var scenario = editor.Scenario;
            var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
            var previous = ServiceManager.Services;
            using var provider = new ServiceCollection()
                .AddSingleton<IPluginManger, PluginMangerService>()
                .AddSingleton<IActionRegistry, ActionRegistry>()
                .BuildServiceProvider();
            ServiceManager.Services = provider;
            try
            {
                var original = scenario.Dependencies;
                var names = scenario.AutoDependencyNames;
                original["Kitopia"] = "[0.0.0-0,)";
                original["manual"] = "[2.0.0,)";
                names.Add("Kitopia");
                var range = editor.Dependencies.Requirements["Kitopia"];
                Assert.AreEqual(original["Kitopia"], range);
                Assert.AreEqual(original["manual"], editor.Dependencies.Requirements["manual"]);
                var invalid = new ScenarioMethodNode
                {
                    ScenarioMethod = new ScenarioMethod(ScenarioMethodType.PluginMethod)
                    {
                        PluginInfo = new PluginLocalInfo
                        {
                            PluginBaseInfo = new PluginBaseInfo { NameSign = "dependencyfixture", Version = "1.2.0" }
                        }
                    }
                };
                invalid.Input.Add(new ConnectorItem
                {
                    Source = invalid, ConnectorType = ConnectorType.Input,
                    InputObject = new CustomScenarioValue(typeof(NodeConnectorClass), null!)
                });
                scenario.Nodes.Add(invalid);
                editor.Connect(((ScenarioMethodNode)scenario.Nodes[0]).Output[0], invalid.Input[0], false);
                Assert.HasCount(1, scenario.Connections);
                Assert.HasCount(3, editor.Dependencies.Requirements);
                Assert.HasCount(3, editor.Dependencies.Groups);
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsFalse(File.Exists(path));
                Assert.Contains(invalid, scenario.Nodes);
                Assert.HasCount(1, scenario.Connections);
                Assert.IsTrue(editor.IsModified);
                Assert.AreSame(original, scenario.Dependencies);
                Assert.AreSame(names, scenario.AutoDependencyNames);
                Assert.AreEqual("[0.0.0-0,)", original["Kitopia"]);
                Assert.AreEqual("[2.0.0,)", original["manual"]);
                editor.DelNodeCommand.Execute(invalid);
                // A missing explicit requirement must still block a desktop save, just as in MCP.
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsTrue(editor.IsModified);
                Assert.IsFalse(File.Exists(path));
                original.Remove("manual");
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsFalse(editor.IsModified);
                using var saved = CustomScenarioManger.ReadGraph(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(path))!.AsObject());
                Assert.AreEqual(range, scenario.Dependencies.Single().Value);
                Assert.AreEqual(range, saved.Dependencies["Kitopia"]);
                Assert.HasCount(1, saved.Dependencies);
                Assert.IsEmpty(saved.AutoDependencyNames);
                editor.IsPreview = true;
                editor.Load(saved);
                Assert.AreEqual(range, editor.Dependencies.Requirements["Kitopia"]);
                Assert.IsFalse(editor.IsModified);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                CustomScenarioManger.CustomScenarios.Remove(scenario);
                File.Delete(path);
                ServiceManager.Services = previous;
            }
            return Task.FromResult(true);
        });
    }
}
