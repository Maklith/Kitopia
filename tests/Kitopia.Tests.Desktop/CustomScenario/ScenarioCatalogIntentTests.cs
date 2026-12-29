using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.Localization;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass, DoNotParallelize]
public sealed class ScenarioCatalogIntentTests
{
    [TestMethod]
    public void Catalog_ScenarioTitlesAndLegacyNodes_PreserveActionDefinitionsAndIds()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var actions = KitopiaActions.Create(services);
        var capture = actions.Single(a => a.Definition.Id == "kitopia/screenshot");
        using var screenshot = registry.Register(capture);
        using var chat = registry.Register(actions.Single(a => a.Definition.Id == "kitopia/device-chat"));
        using var qr = registry.Register(new KitopiaEx.ScreenCaptureExs.QRCode());
        using var graph = ScenarioGraphEditing.Create();
        var groups = ScenarioMethodCategoryGroup.ForEditor(registry, graph).Childrens;
        var entries = groups["lang.kitopia.nodes.feature_entries"].Methods;
        Assert.AreEqual("lang.kitopia.nodes.open_screenshot", entries["kitopia/screenshot"].Title);
        Assert.AreEqual("lang.kitopia.nodes.navigate.devices", entries["kitopia/device-chat"].Title);
        Assert.AreEqual("lang.kitopia.screenshot", capture.Definition.Name);
        var catalog = new ScenarioCatalog(registry, graph);
        var copy = catalog.Create("action:kitopiaex/qr-code");
        Assert.AreEqual("lang.kitopia.nodes.qr_copy", copy.Title);
        Assert.HasCount(2, copy.Input);
        Assert.HasCount(1, copy.Output);
        Assert.IsNotNull(copy.ScenarioMethod);
        Assert.AreEqual("kitopiaex/qr-code", copy.ScenarioMethod.ValueName);
        Assert.AreEqual("lang.kitopia.nodes.fixed_text", catalog.Create("constant:String").Title);
        Assert.AreEqual("lang.kitopia.nodes.fixed_integer", catalog.Create("constant:Int32").Title);
        Assert.AreEqual("lang.kitopia.nodes.fixed_decimal", catalog.Create("constant:Double").Title);
        Assert.AreEqual("lang.kitopia.nodes.fixed_boolean", catalog.Create("constant:Boolean").Title);
        Assert.HasCount(2, catalog.Create("builtin:OneToTwo").Output);
        Assert.IsTrue(groups["lang.kitopia.nodes.compatibility"].Methods.Values.Any(node =>
            node.ScenarioMethod is { Type: ScenarioMethodType.OneToTwo }));
        var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10,
            ["两个分支", "builtin:OneToTwo", "失败重试", "retry", "获取触发文件路径"], plan: true));
        var terms = plan.GetProperty("byTerm");
        Assert.AreEqual("builtin:OneToMany", terms.GetProperty("两个分支")[0].GetString());
        Assert.AreEqual("builtin:OneToTwo", terms.GetProperty("builtin:OneToTwo")[0].GetString());
        Assert.AreEqual("builtin:Try", terms.GetProperty("失败重试")[0].GetString());
        Assert.AreEqual("builtin:Try", terms.GetProperty("retry")[0].GetString());
        Assert.AreEqual("builtin:TriggerContext", terms.GetProperty("获取触发文件路径")[0].GetString());
    }

    [TestMethod]
    public void Search_EditorAndPlan_DistinguishDataFromToolsAndSideEffects()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>()
            .AddSingleton<HostScenarioNodes>().AddSingleton<DeviceScenarioNodes>().BuildServiceProvider();
        var registry = services.GetRequiredService<IActionRegistry>();
        foreach (var action in KitopiaActions.Create(services)) registry.Register(action);
        using var qr = registry.Register(new KitopiaEx.ScreenCaptureExs.QRCode());
        var group = new ScenarioMethodCategoryGroup { Name = "intent-fixture" };
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        Type[] types = [typeof(ScreenCaptureNode), typeof(QrCoder), typeof(FileNodes), typeof(FileUtilityNodes),
            typeof(DesktopInteractionNodes), typeof(InteractionNodes), typeof(DialogNodes), typeof(ProcessNodes),
            typeof(WaitDebugNodes), typeof(TextNodes), typeof(KitopiaEx.CustomScenarioMethods.Image)];
        foreach (var method in types.SelectMany(type => type.GetMethods()))
        {
            var attr = method.GetCustomAttribute<ScenarioMethodAttribute>();
            if (attr?.Id is not ("获取指定区域截图数据" or "识别QRCode" or "file.copy-new" or "path.copy-many" or
                "clipboard.write-files" or "process.start" or "wait.file-written" or "wait.path" or "interaction.pick-file" or
                "interaction.input-text" or "interaction.prompt" or "保存图片到文件" or "保存图片到指定位置" or "image.save" or "text.split")) continue;
            group.Methods.Add(attr.Id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
        }
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        root.Childrens.Add(group.Name, group);
        ServiceManager.Services = services;
        try
        {
            var editor = new TaskEditorViewModel();
            using var graph = editor.Scenario;
            var picker = new TaskNodeSearchViewModel(null, editor, default);
            var catalog = new ScenarioCatalog(registry, graph);
            var expected = new Dictionary<string, string>
            {
                ["截图"] = "获取指定区域截图数据", ["打开截图工具"] = "action:kitopia/screenshot",
                ["识别二维码"] = "识别QRCode", ["识别二维码并复制"] = "action:kitopiaex/qr-code",
                ["复制文件"] = "file.copy-new", ["复制文件到剪贴板"] = "clipboard.write-files",
                ["启动应用"] = "process.start", ["搜索应用"] = "plugin:host:host.search-apps",
                ["等待写完"] = "wait.file-written", ["等待出现"] = "wait.path",
                ["选择文件"] = "interaction.pick-file", ["输入文本"] = "interaction.input-text",
                ["保存图片"] = "image.save", ["获取选中文本"] = "plugin:host:host.selected-text"
            };
            var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, [.. expected.Keys], plan: true));
            foreach (var (query, use) in expected)
            {
                picker.SearchText = query;
                var id = use.Contains(':') ? use : "plugin:kitopiaex:" + use;
                Assert.AreEqual(id, ScenarioCatalog.TypeId(picker.SelectedNode!.Node), query);
                Assert.AreEqual(use, plan.GetProperty("byTerm").GetProperty(query)[0].GetString(), query);
            }
            foreach (var id in new[] { "interaction.prompt", "保存图片到文件", "保存图片到指定位置" })
            {
                var method = catalog.Create("plugin:kitopiaex:" + id).ScenarioMethod;
                Assert.IsNotNull(method, id);
                Assert.AreEqual(id, method.MethodId);
            }
            picker.SearchText = "保存图片到文件";
            var selected = picker.SelectedNode;
            Assert.IsNotNull(selected);
            Assert.IsNotNull(selected.Node.ScenarioMethod);
            Assert.AreEqual("保存图片到文件", selected.Node.ScenarioMethod.MethodId);
            StringAssert.Contains(selected.Detail, Lang.Get("lang.kitopia.nodes.hint.overwrite"));
            picker.SearchText = "选中文件";
            Assert.AreEqual(Lang.Get("lang.kitopia.nodes.selection_hint"), picker.Context);
            Assert.IsFalse(picker.FilteredNodes.Any(item =>
            {
                Assert.IsNotNull(item.Node.ScenarioMethod);
                return item.Node.ScenarioMethod.MethodId == "interaction.pick-file";
            }));
            var selection = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, ["选中文件", "复制文件"], plan: true));
            Assert.AreEqual("$entry.files", selection.GetProperty("refByTerm").GetProperty("选中文件").GetString());
            Assert.AreEqual("path.copy-many", selection.GetProperty("byTerm").GetProperty("复制文件")[0].GetString());

            var split = catalog.Create("plugin:kitopiaex:text.split").Output[1];
            var files = catalog.Create("constant:files").Output[0];
            Assert.AreEqual(Lang.Get("lang.kitopia.nodes.text_list"), NodeSearchItemViewModel.TypeName(split));
            Assert.AreEqual(Lang.Get("lang.kitopia.scenario_input_file_paths"), NodeSearchItemViewModel.TypeName(files));
            Assert.AreEqual("files", ScenarioCatalog.TypeKey(split.InputObject.SerializeType));
            Assert.IsTrue(ScenarioGraph.CanConnect(split, catalog.Create("plugin:kitopiaex:path.copy-many").Input[1]));
            var lists = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, ["text.split", "path.copy-many"], plan: true))
                .GetProperty("nodes");
            Assert.AreEqual("text", lists.GetProperty("text.split").GetProperty("listKinds").GetProperty("result").GetString());
            Assert.AreEqual("paths", lists.GetProperty("path.copy-many").GetProperty("listKinds").GetProperty("paths").GetString());
            var ports = JsonSerializer.SerializeToElement(catalog.Describe(["plugin:host:host.search-files"]))[0].GetProperty("ports");
            Assert.AreEqual("paths", ports.EnumerateArray().Single(p => p.GetProperty("key").GetString() == "o1").GetProperty("listKind").GetString());
            Assert.AreEqual("text", ports.EnumerateArray().Single(p => p.GetProperty("key").GetString() == "o2").GetProperty("listKind").GetString());
            var device = catalog.Create("plugin:device:device.online").ScenarioMethod;
            Assert.IsNotNull(device);
            Assert.AreEqual("device.online", device.MethodId);
        }
        finally
        {
            root.Childrens.Remove(group.Name);
            ServiceManager.Services = previous;
        }
    }
}
