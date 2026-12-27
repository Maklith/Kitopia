using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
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
                Assert.AreEqual("[0.0.0-0,)", editor.Dependencies[sign]);
                Assert.IsTrue(PluginDependencyService.VersionInRange("3.0.0", editor.Dependencies[sign]));
                scenario.Dependencies[sign] = "[1.1.0,3.0.0)";
                scenario.AutoDependencyNames.Add(sign);
                scenario.Dependencies["manual"] = "[2.0.0,)";
                editor.Load(scenario);
                var range = editor.Dependencies[sign];
                Assert.IsTrue(PluginDependencyService.VersionInRange("1.1.0", range));
                Assert.AreEqual("[0.0.0-0,)", range, "A previous automatic range is not a manual constraint.");
                Assert.IsTrue(PluginDependencyService.VersionInRange("1.0.0", range));
                Assert.IsTrue(PluginDependencyService.VersionInRange("2.0.0-rc.1", range));
                Assert.IsTrue(PluginDependencyService.VersionInRange("3.0.0", range));
                Assert.AreEqual("[2.0.0,)", editor.Dependencies["manual"]);
                scenario.Nodes.Add(second);
                editor.DelNodeCommand.Execute(first);
                Assert.AreEqual(range, editor.Dependencies[sign]);
                editor.DelNodeCommand.Execute(second);
                Assert.IsFalse(editor.Dependencies.ContainsKey(sign));
                Assert.IsFalse(editor.Dependencies.ContainsKey("Kitopia"));
                Assert.AreEqual("[1.1.0,3.0.0)", scenario.Dependencies[sign]);
                Assert.AreEqual("[2.0.0,)", scenario.Dependencies["manual"]);
                editor.IsPreview = true;
                editor.Load(scenario);
                Assert.AreEqual("[2.0.0,)", editor.Dependencies["manual"]);
                Assert.IsFalse(editor.Dependencies.ContainsKey(sign));
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(editor);
            }
            return Task.FromResult(true);
        });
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
                var list = window.FindControl<ItemsControl>("DependencyList")!;
                Assert.AreEqual(1, list.ItemCount);
                scenario.Values.Add("stored", new CustomScenarioValue(typeof(Uri), null!));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.IsTrue(editor.IsModified);
                Assert.AreEqual(2, list.ItemCount);
                var labels = list.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
                Assert.Contains("v3", labels);
                Assert.Contains("dependencyfixture", labels);
                Assert.Contains("[0.0.0-0,)", labels);
                Assert.IsFalse(list.GetVisualParent()!.GetVisualDescendants().Any(control => control is TextBox or Button));
                editor.InputValues.Add("input", new CustomScenarioValue(typeof(Uri), null!));
                scenario.Values.Remove("stored");
                Assert.AreEqual(2, list.ItemCount);
                editor.InputValues.Remove("input");
                Assert.AreEqual(1, list.ItemCount);
                scenario.TempValue.Add("temp", new CustomScenarioValue(typeof(Uri), null!));
                Assert.AreEqual(2, list.ItemCount);
                scenario.TempValue.Remove("temp");
                Assert.AreEqual(1, list.ItemCount);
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
                var range = editor.Dependencies["Kitopia"];
                Assert.AreEqual(original["Kitopia"], range);
                Assert.AreEqual(original["manual"], editor.Dependencies["manual"]);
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
                Assert.HasCount(4, editor.Dependencies);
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
                Assert.AreEqual(range, editor.Dependencies["Kitopia"]);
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
