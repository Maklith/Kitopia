using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Windows.TaskEditors;
using KitopiaEx.CustomScenarioMethods;
using KitopiaTest.Services;
using Microsoft.Extensions.DependencyInjection;
using NodifyM.Avalonia.Controls;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Media;
using ExtensionPlugin = KitopiaEx.KitopiaEx;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class McpRecipeTests
{
    private const string Steps = """
        [ {"id":"images","use":"path.filter-images","args":{"paths":"$entry.files"}},
          {"id":"compress","use":"ffmpeg.compress_images","args":{"paths":"$images.result","format":"WebP","lossless":true,"outputDirectory":"$entry.directory"}},
          {"id":"folder","use":"path.combine","args":{"directory":"$entry.directory","name":"原图"}},
          {"id":"archive","use":"path.move-many","args":{"paths":"$images.result","directory":"$folder.result"}} ]
        """;

    [TestMethod]
    [DataRow("", "", "nested")]
    [DataRow("", "x", "fallback")]
    [DataRow("x", "", "outer")]
    public async Task Steps_NestedBranch_ExecutesOnlySelectedArmsAndJoins(string outer, string inner, string expected)
    {
        var steps = JsonSerializer.Deserialize<ScenarioStep[]>("""
            [{"id":"blank","use":"text.is-blank","args":{"text":""}},
             {"id":"default","use":"text.concat","args":{"left":"fallback"}},
             {"id":"choice","use":"if","args":{"value":"$blank","type":"string",
               "then":[{"id":"again","use":"text.is-blank","args":{"text":""}},
                       {"id":"inner","use":"if","args":{"value":"$again","type":"string",
                         "then":[{"id":"yes","use":"text.concat","args":{"left":"nested"}}],
                         "thenResult":"$yes","elseResult":"$default"}}],
               "else":[{"id":"no","use":"text.concat","args":{"left":"outer"}}],
               "thenResult":"$inner","elseResult":"$no"}},
             {"id":"optional","use":"if","args":{"value":"$blank","then":[{"id":"side","use":"text.concat"}]}},
             {"id":"final","use":"text.concat","args":{"left":"$choice","right":"$$"}}]
            """, JsonSerializerOptions.Web)!;
        steps[0].Args!["text"] = JsonSerializer.SerializeToElement(outer);
        var then = steps[2].Args!["then"].Deserialize<ScenarioStep[]>(JsonSerializerOptions.Web)!;
        then[0].Args!["text"] = JsonSerializer.SerializeToElement(inner);
        steps[2].Args!["then"] = JsonSerializer.SerializeToElement(then, JsonSerializerOptions.Web);
        using var services = new ServiceCollection().AddSingleton<TextNodes>().BuildServiceProvider();
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        var group = new ScenarioMethodCategoryGroup { Name = "recipe-branch" };
        foreach (var method in typeof(TextNodes).GetMethods())
        {
            var attr = method.GetCustomAttribute<ScenarioMethodAttribute>();
            if (attr?.Id is "text.concat" or "text.is-blank")
                group.Methods.Add(attr.Id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
        }
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var draft = new ScenarioDraft(null);
        root.Childrens.Add(group.Name, group);
        try
        {
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            var operations = ScenarioStep.Expand("branch", null, steps, "nested");
            draft.Apply(JsonSerializer.SerializeToElement(operations, json), null, null, default);
            Assert.AreEqual("nested", draft.Graph.Description);
            Assert.IsEmpty(ScenarioGraphEditing.Validate(draft.Graph));
            var ran = await draft.Graph.ExecutePhaseAsync(draft.Graph.Nodes[0], new(), default);
            Assert.AreEqual(outer.Length == 0, ran.Contains(draft.Nodes["side"]));
            Assert.AreEqual(outer.Length != 0, ran.Contains(draft.Nodes["no"]));
            Assert.AreEqual(expected == "nested", ran.Contains(draft.Nodes["yes"]));
            Assert.IsTrue(ran.Contains(draft.Nodes["final"]));
            Assert.AreEqual(expected + "$", ((ScenarioMethodNode)draft.Nodes["final"]).Output[1].InputObject.Value);
        }
        finally
        {
            draft.Graph.Dispose();
            root.Childrens.Remove(group.Name);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Steps_NotEmpty_UsesNativeCountAndSelectsArm(bool hasImage)
    {
        var steps = JsonSerializer.Deserialize<ScenarioStep[]>("""
            [{"id":"images","use":"path.filter-images","args":{"paths":"$entry.files"}},
             {"id":"branch","use":"if","args":{"condition":{"notEmpty":"$images"},
               "then":[{"id":"yes","use":"math.format","args":{"value":"$branch_count"}}],
               "else":[{"id":"no","use":"math.format","args":{"value":"$branch_count"}}]}},
             {"id":"end","use":"text.concat"}]
            """, JsonSerializerOptions.Web)!;
        using var services = new ServiceCollection().AddSingleton<ListNodes>().AddSingleton<LogicNodes>()
            .AddSingleton<FileManagementNodes>().AddSingleton<TextNodes>().AddSingleton<FileNodes>().BuildServiceProvider();
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        var group = new ScenarioMethodCategoryGroup { Name = "recipe-count" };
        foreach (var type in new[] { typeof(ListNodes), typeof(LogicNodes), typeof(FileManagementNodes), typeof(TextNodes), typeof(FileNodes) })
        foreach (var method in type.GetMethods())
        {
            var attr = method.GetCustomAttribute<ScenarioMethodAttribute>();
            if (attr?.Id is "list.count" or "math.compare" or "math.format" or "path.filter-images" or "text.concat" or "path.combine")
                group.Methods.Add(attr.Id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
        }
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var draft = new ScenarioDraft(null);
        var dir = Directory.CreateTempSubdirectory();
        root.Childrens.Add(group.Name, group);
        try
        {
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            var catalog = new ScenarioCatalog(null, draft.Graph);
            var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10,
                ["数量", "大于", "拼接", "格式化"], plan: true), json);
            var terms = plan.GetProperty("byTerm");
            Assert.AreEqual("list.count", terms.GetProperty("数量")[0].GetString());
            Assert.AreEqual("math.compare", terms.GetProperty("大于")[0].GetString());
            CollectionAssert.AreEquivalent(new[] { "path.combine", "text.concat" },
                terms.GetProperty("拼接").EnumerateArray().Select(v => v.GetString()).ToArray());
            StringAssert.Contains(plan.GetProperty("steps").GetString(), "notEmpty");
            var ops = ScenarioStep.Expand("count", "Explorer", steps);
            draft.Apply(JsonSerializer.SerializeToElement(ops, json), null, null, default);
            Assert.IsEmpty(ScenarioGraphEditing.Validate(draft.Graph));
            var path = Path.Combine(dir.FullName, hasImage ? "image.png" : "ignore.txt");
            File.WriteAllText(path, "test");
            Assert.IsTrue(draft.Graph.TryCreateRunInputs([new[] { path }], out var inputs));
            var ran = await draft.Graph.ExecutePhaseAsync(draft.Graph.Nodes[0], inputs, default);
            Assert.IsTrue(ran.Contains(draft.Nodes["end"]));
            Assert.IsFalse(ran.Contains(draft.Nodes[hasImage ? "no" : "yes"]));
            var chosen = (ScenarioMethodNode)draft.Nodes[hasImage ? "yes" : "no"];
            Assert.AreEqual(hasImage ? "1" : "0", chosen.Output[1].InputObject.Value);
        }
        finally
        {
            draft.Graph.Dispose();
            root.Childrens.Remove(group.Name);
            dir.Delete(true);
        }
    }

    [TestMethod]
    [DataRow("{\"condition\":{\"notEmpty\":\"$ok\"},\"value\":\"$ok\"}", "INVALID_IF")]
    [DataRow("{\"condition\":{\"notEmpty\":\"$ok\",\"extra\":true}}", "INVALID_IF")]
    [DataRow("{\"condition\":{\"notEmpty\":\"$absent\"}}", "INVALID_REFERENCE")]
    [DataRow("{\"value\":\"$ok\",\"type\":\"string\",\"thenResult\":\"$x\"}", "INVALID_IF")]
    [DataRow("{\"value\":\"$ok\",\"then\":[{\"id\":\"x\",\"use\":\"text.concat\"}],\"else\":[{\"id\":\"y\",\"use\":\"text.concat\",\"args\":{\"left\":\"$x\"}}]}", "INVALID_REFERENCE")]
    [DataRow("{\"value\":\"$ok\",\"then\":[{\"id\":\"x\",\"use\":\"text.concat\"}]}", "INVALID_REFERENCE")]
    [DataRow("{\"value\":\"$ok\",\"then\":{}}", "INVALID_IF")]
    public void Steps_InvalidBranch_RejectsBeforeEditing(string args, string code)
    {
        ScenarioStep[] steps = [new("ok", "text.is-blank"), new("choice", "if", JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(args)),
            new("after", "text.concat", new() { ["left"] = JsonSerializer.SerializeToElement("$x") })];
        var error = Assert.ThrowsExactly<ModelContextProtocol.McpException>(() => ScenarioStep.Expand(null, null, steps));
        StringAssert.Contains(error.Message, code);
    }

    [TestMethod]
    public void Steps_Expansion_EnforcesDepthAndOperationBounds()
    {
        ScenarioStep[] block = [new("leaf", "if", new() { ["value"] = JsonSerializer.SerializeToElement("$ok") })];
        for (var i = 0; i < 8; i++)
            block = [new("branch" + i, "if", new() { ["value"] = JsonSerializer.SerializeToElement("$ok"),
                ["then"] = JsonSerializer.SerializeToElement(block, JsonSerializerOptions.Web) })];
        var eight = block[0].Args!["then"].Deserialize<ScenarioStep[]>(JsonSerializerOptions.Web)!;
        Assert.AreEqual(8, ScenarioStep.Expand(null, null, [new("ok", "text.is-blank"), .. eight])
            .Count(op => op.Type == "builtin:Condition"));
        var deep = Assert.ThrowsExactly<ModelContextProtocol.McpException>(() =>
            ScenarioStep.Expand(null, null, [new("ok", "text.is-blank"), .. block]));
        StringAssert.Contains(deep.Message, "8 nested");
        var longRecipe = Enumerable.Range(0, 65).Select(i => new ScenarioStep("n" + i, "text.concat")).ToArray();
        Assert.ThrowsExactly<ModelContextProtocol.McpException>(() => ScenarioStep.Expand(null, null, longRecipe));
    }

    [TestMethod]
    [DataRow("flow")]
    [DataRow("i0")]
    public void Recipe_ArgumentCannotReplaceGeneratedFlow(string port)
    {
        var steps = JsonSerializer.Deserialize<ScenarioStep[]>(Steps, JsonSerializerOptions.Web)!;
        steps[^1].Args![port] = JsonSerializer.SerializeToElement("$images.flow");
        var error = Assert.ThrowsExactly<ModelContextProtocol.McpException>(() =>
            ScenarioStep.Expand(null, "Explorer", steps).ToArray());
        StringAssert.Contains(error.Message, "INVALID_STEP_ARGUMENT");
    }

    [TestMethod]
    public void Catalog_ExplorerVariableId_TakesPrecedenceOverEntryInSearchAndPlan()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Values.Add("explorer", new CustomScenarioValue(typeof(string), "value"));
        var catalog = new ScenarioCatalog(null, graph);
        const string id = "VariableGet:explorer";
        var search = JsonSerializer.SerializeToElement(catalog.Search(id, null, 0, 10));
        Assert.AreEqual(id, search.GetProperty("matches")[0].GetProperty("id").GetString());
        var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, [id, "Explorer"], plan: true));
        Assert.AreEqual(id, plan.GetProperty("byTerm").GetProperty(id)[0].GetString());
        Assert.AreEqual("Explorer", plan.GetProperty("entryByTerm").GetProperty("Explorer").GetString());
        Assert.IsFalse(plan.GetProperty("entryByTerm").TryGetProperty(id, out _));
    }

    [TestMethod]
    public void Catalog_SearchAndPlan_MatchEditorPinyin()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Values.Add("打开浏览器", new CustomScenarioValue(typeof(string), ""));
        var catalog = new ScenarioCatalog(null, graph);
        string[] queries = ["dkllq", "dk llq", "dakailiulanqi"];
        var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, queries, plan: true));
        foreach (var query in queries)
        {
            var search = JsonSerializer.SerializeToElement(catalog.Search(query, null, 0, 10));
            var id = search.GetProperty("matches")[0].GetProperty("id").GetString();
            StringAssert.Contains(id, "打开浏览器");
            Assert.AreEqual(id, plan.GetProperty("byTerm").GetProperty(query)[0].GetString());
        }
    }

    [TestMethod]
    public void Catalog_EntryReferences_PointToNativeStartOutputs()
    {
        using var graph = ScenarioGraphEditing.Create();
        var catalog = new ScenarioCatalog(null, graph);
        var references = new Dictionary<string, string>
        {
            ["当前目录"] = "directory", ["current folder"] = "directory", ["选中的文件"] = "files",
            ["selected files explorer"] = "files", ["$entry.files"] = "files", ["搜索文本"] = "text",
            ["搜索输入项"] = "inputs", ["来源窗口"] = "sourceWindow", ["截图输入"] = "capture"
        };
        var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, [.. references.Keys], plan: true));
        foreach (var (term, name) in references)
        {
            var entry = plan.GetProperty("entryByTerm").GetProperty(term).GetString()!;
            StringAssert.Contains(plan.GetProperty("entries").GetProperty(entry).GetString(), name + ":");
            Assert.AreEqual("$entry." + name, plan.GetProperty("refByTerm").GetProperty(term).GetString());
            Assert.AreEqual(0, plan.GetProperty("byTerm").GetProperty(term).GetArrayLength());
        }
        var search = JsonSerializer.SerializeToElement(catalog.Search("当前目录", null, 0, 10));
        Assert.AreEqual("Explorer", search.GetProperty("entryByTerm").GetProperty("当前目录").GetString());
        Assert.AreEqual("$entry.directory", search.GetProperty("refByTerm").GetProperty("当前目录").GetString());
    }

    [TestMethod]
    public void Catalog_TaskPhrases_RankActionsAndDistinguishMoveFromRemove()
    {
        using var services = new ServiceCollection().AddSingleton<FileNodes>().AddSingleton<FileManagementNodes>()
            .AddSingleton<FfmpegNodes>().AddSingleton<MouseNodes>().BuildServiceProvider();
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        var group = new ScenarioMethodCategoryGroup { Name = "task-phrases" };
        foreach (var type in new[] { typeof(FileNodes), typeof(FileManagementNodes), typeof(FfmpegNodes), typeof(MouseNodes) })
        foreach (var method in type.GetMethods())
        {
            var attr = method.GetCustomAttribute<ScenarioMethodAttribute>();
            if (attr?.Id != null)
                group.Methods.Add(attr.Id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
        }
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        root.Childrens.Add(group.Name, group);
        using var graph = ScenarioGraphEditing.Create();
        try
        {
            var catalog = new ScenarioCatalog(null, graph);
            var expected = new Dictionary<string, string>
            {
                ["image compress lossless"] = "ffmpeg.compress_images",
                ["create directory folder"] = "path.create-directory",
                ["move file"] = "path.move-many",
                ["get parent directory path filename"] = "path.directory",
                ["get directory path"] = "path.directory",
                ["新建文件夹"] = "path.create-directory",
                ["创建目录"] = "path.create-directory",
                ["获取目录路径"] = "path.directory",
                ["filter selected image files"] = "path.filter-images",
                ["loop foreach list"] = "builtin:ForEach",
                ["filter image files"] = "path.filter-images",
                ["if condition"] = "builtin:Condition",
                ["move original files to folder"] = "path.move-many",
                ["批量无损压缩图片"] = "ffmpeg.compress_images",
                ["筛选选中的图片文件"] = "path.filter-images",
                ["mouse move"] = "mouse.move"
            };
            const string explorer = "explorer context menu selected files";
            var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, [explorer, .. expected.Keys], plan: true));
            Assert.AreEqual("Explorer", plan.GetProperty("entryByTerm").GetProperty(explorer).GetString());
            foreach (var (term, id) in expected)
            {
                var choices = plan.GetProperty("byTerm").GetProperty(term);
                Assert.IsTrue(choices.GetArrayLength() > 0 && choices[0].GetString() == id, $"{term}: {choices}");
            }
            foreach (var term in new[] { "move file", "新建文件夹", "get directory path" })
                Assert.AreEqual(1, plan.GetProperty("byTerm").GetProperty(term).GetArrayLength(), term);
            var alternatives = JsonSerializer.SerializeToElement(catalog.Search("move file", null, 0, 10, plan: true));
            Assert.AreEqual("path.move-new", alternatives.GetProperty("byTerm").GetProperty("move file")[1].GetString());
            var explicitId = JsonSerializer.SerializeToElement(catalog.Search("ffmpeg.compress_image", null, 0, 10,
                ["选中文件"], plan: true));
            Assert.AreEqual("ffmpeg.compress_image", explicitId.GetProperty("byTerm").GetProperty("ffmpeg.compress_image")[0].GetString());
            var singleImage = explicitId.GetProperty("nodes").GetProperty("ffmpeg.compress_image");
            Assert.AreEqual("inputPath", singleImage.GetProperty("required")[0].GetString());
            Assert.IsFalse(singleImage.GetProperty("defaults").TryGetProperty("inputPath", out _));
            Assert.AreEqual("", singleImage.GetProperty("defaults").GetProperty("outputDirectory").GetString());
            var steps = plan.GetProperty("example").GetProperty("edit").GetProperty("steps");
            Assert.AreEqual("path.combine", steps[2].GetProperty("use").GetString());
            var nodes = plan.GetProperty("nodes");
            foreach (var step in steps.EnumerateArray())
                Assert.IsTrue(nodes.TryGetProperty(step.GetProperty("use").GetString()!, out _));
            var move = nodes.GetProperty("path.move-many");
            Assert.AreEqual("paths", move.GetProperty("referenceOnly")[0].GetString());
            CollectionAssert.AreEqual(new[] { "paths", "directory" }, move.GetProperty("required").EnumerateArray().Select(p => p.GetString()).ToArray());
            Assert.AreEqual(JsonValueKind.Null, move.GetProperty("defaults").ValueKind);
            Assert.IsFalse(move.GetProperty("signature").GetString()!.Contains("directory:string?"));
            var directory = JsonSerializer.SerializeToElement(catalog.Describe(["path.move-many"]))[0].GetProperty("ports")
                .EnumerateArray().Single(p => p.GetProperty("binding").GetString() == "directory");
            Assert.IsTrue(directory.GetProperty("required").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, directory.GetProperty("value").ValueKind);
            Assert.AreEqual("", nodes.GetProperty("ffmpeg.compress_images").GetProperty("defaults").GetProperty("outputDirectory").GetString());
            StringAssert.Contains(plan.GetProperty("steps").GetString(), "interaction.pick-folder");
            var moves = JsonSerializer.SerializeToElement(catalog.Search("move", null, 0, 30)).GetProperty("matches");
            Assert.IsFalse(moves.ToString().Contains("remove_audio"));
            var page = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 80));
            Assert.AreEqual(30, page.GetProperty("limit").GetInt32());
            Assert.AreEqual(30, page.GetProperty("nextOffset").GetInt32());
            Assert.IsFalse(page.GetProperty("matches")[0].TryGetProperty("signature", out _));
            var full = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 30, compact: false));
            Assert.IsTrue(full.GetProperty("matches")[0].TryGetProperty("signature", out _));
        }
        finally { root.Childrens.Remove(group.Name); }
    }

    [TestMethod]
    public void Preflight_MoveClipboardFiles_RequiresDestinationOrReference()
    {
        using var services = new ServiceCollection().AddSingleton<FileManagementNodes>().AddSingleton<InteractionNodes>()
            .AddSingleton<DesktopInteractionNodes>().BuildServiceProvider();
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        var group = new ScenarioMethodCategoryGroup { Name = "clipboard-move" };
        foreach (var type in new[] { typeof(FileManagementNodes), typeof(InteractionNodes), typeof(DesktopInteractionNodes) })
        foreach (var method in type.GetMethods())
        {
            var attr = method.GetCustomAttribute<ScenarioMethodAttribute>();
            if (attr?.Id is "clipboard.read-files" or "path.move-many" or "interaction.pick-folder" or
                "interaction.pick-file" or "interaction.pick-files" or "interaction.pick-save-path")
                group.Methods.Add(attr.Id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
        }
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var draft = new ScenarioDraft(null);
        root.Childrens.Add(group.Name, group);
        try
        {
            var catalog = new ScenarioCatalog(null, draft.Graph);
            var choices = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10,
                ["选择文件", "选择目录", "选择多个文件", "选择保存位置", "固定目录"], plan: true)).GetProperty("byTerm");
            Assert.AreEqual("interaction.pick-file", choices.GetProperty("选择文件")[0].GetString());
            Assert.AreEqual("interaction.pick-folder", choices.GetProperty("选择目录")[0].GetString());
            Assert.AreEqual("interaction.pick-files", choices.GetProperty("选择多个文件")[0].GetString());
            Assert.AreEqual("interaction.pick-save-path", choices.GetProperty("选择保存位置")[0].GetString());
            Assert.AreEqual("constant:directory", choices.GetProperty("固定目录")[0].GetString());
            var steps = JsonSerializer.Deserialize<ScenarioStep[]>("""
                [{"id":"files","use":"clipboard.read-files"},
                 {"id":"move","use":"path.move-many","args":{"paths":"$files"}}]
                """, JsonSerializerOptions.Web)!;
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            JsonElement Preflight() => JsonSerializer.SerializeToElement(draft.Apply(
                JsonSerializer.SerializeToElement(ScenarioStep.Expand("move", null, steps, null), json),
                null, null, default, dryRun: true, planId: "checked"));
            foreach (var value in new[] { null, "", "  " })
            {
                if (value != null) steps[^1].Args!["directory"] = JsonSerializer.SerializeToElement(value);
                var result = Preflight();
                Assert.IsFalse(result.GetProperty("graphValid").GetBoolean());
                Assert.AreEqual(JsonValueKind.Null, result.GetProperty("planId").ValueKind);
                var error = result.GetProperty("errors").EnumerateArray().Single();
                Assert.AreEqual("missing_value", error.GetProperty("code").GetString());
                Assert.AreEqual("directory", error.GetProperty("binding").GetString());
            }
            steps[^1].Args!["directory"] = JsonSerializer.SerializeToElement(@"C:\Archive");
            Assert.IsTrue(Preflight().GetProperty("graphValid").GetBoolean());
            steps = [steps[0], new ScenarioStep("folder", "interaction.pick-folder"), steps[1]];
            steps[^1].Args!["directory"] = JsonSerializer.SerializeToElement("$folder");
            Assert.IsTrue(Preflight().GetProperty("graphValid").GetBoolean());
            using var wired = JsonDocument.Parse("""
                [{"op":"add_node","id":"folder","type":"constant:String"},
                 {"op":"set_value","port":"folder.i0","value":" "},
                 {"op":"add_node","id":"files","type":"plugin:kitopiaex:clipboard.read-files"},
                 {"op":"add_node","id":"move","type":"plugin:kitopiaex:path.move-many"},
                 {"op":"connect","from":"files.o1","to":"move.i1"},
                 {"op":"connect","from":"folder.o0","to":"move.i2"}]
                """);
            var wiredResult = JsonSerializer.SerializeToElement(draft.Apply(wired.RootElement, null, null, default, dryRun: true));
            var blank = wiredResult.GetProperty("errors").EnumerateArray().Single();
            Assert.AreEqual("missing_value", blank.GetProperty("code").GetString());
            Assert.AreEqual("directory", blank.GetProperty("binding").GetString());
            Assert.AreEqual(2, draft.Graph.Nodes.Count);
        }
        finally
        {
            draft.Graph.Dispose();
            root.Childrens.Remove(group.Name);
        }
    }

    [TestMethod]
    public async Task Catalog_ExplorerPlan_RanksPathsAndSkipsEmptySelections()
    {
        using var services = new ServiceCollection().AddSingleton<FileNodes>().AddSingleton<FileManagementNodes>()
            .AddSingleton<ListNodes>().AddSingleton<LogicNodes>().AddSingleton<InteractionNodes>()
            .AddSingleton<FfmpegNodes>().BuildServiceProvider();
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        var group = new ScenarioMethodCategoryGroup { Name = "explorer-plan" };
        foreach (var type in new[] { typeof(FileNodes), typeof(FileManagementNodes), typeof(ListNodes), typeof(LogicNodes),
                     typeof(InteractionNodes), typeof(FfmpegNodes) })
        foreach (var method in type.GetMethods())
        {
            var attr = method.GetCustomAttribute<ScenarioMethodAttribute>();
            if (attr?.Id != null)
                group.Methods.Add(attr.Id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
        }
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var draft = new ScenarioDraft(null);
        root.Childrens.Add(group.Name, group);
        try
        {
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            var catalog = new ScenarioCatalog(null, draft.Graph);
            string[] queries = ["explorer", "selected files", "image compress", "image", "file move", "create directory", "folder", "loop", "path", "filter"];
            var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, queries, plan: true), json);
            StringAssert.Contains(plan.GetProperty("explorer").GetString(), "skip trigger");
            var terms = plan.GetProperty("byTerm");
            Assert.AreEqual("path.move-many", terms.GetProperty("file move")[0].GetString());
            Assert.AreEqual("path.create-directory", terms.GetProperty("create directory")[0].GetString());
            Assert.AreEqual("path.directory", terms.GetProperty("folder")[0].GetString());
            Assert.AreEqual("path.combine", terms.GetProperty("path")[0].GetString());
            foreach (var query in new[] { "path", "路径", "folder", "文件夹", "目录" })
            {
                var matches = JsonSerializer.SerializeToElement(catalog.Search(query, null, 0, 2)).GetProperty("matches");
                CollectionAssert.AreEquivalent(new[] { "plugin:kitopiaex:path.combine", "plugin:kitopiaex:path.directory" },
                    matches.EnumerateArray().Select(m => m.GetProperty("id").GetString()).ToArray());
            }
            var example = plan.GetProperty("example");
            StringAssert.Contains(example.GetProperty("purpose").GetString(), "converted pixels");
            Assert.IsTrue(plan.GetProperty("nodes").TryGetProperty("interaction.notify", out _));
            var steps = example.GetProperty("edit").GetProperty("steps").Deserialize<ScenarioStep[]>(json)!;
            draft.Apply(JsonSerializer.SerializeToElement(ScenarioStep.Expand(null, "Explorer", steps), json), null, null, default);
            Assert.IsEmpty(ScenarioGraphEditing.Validate(draft.Graph));
            Assert.IsTrue(draft.Nodes.ContainsKey("empty"));
            group.Methods.Remove("interaction.notify");
            var withoutNotify = JsonSerializer.SerializeToElement(new ScenarioCatalog(null, draft.Graph)
                .Search("ffmpeg.compress_images", null, 0, 1, plan: true, compact: true), json);
            Assert.IsFalse(withoutNotify.TryGetProperty("explorer", out _));
            var edit = withoutNotify.GetProperty("example").GetProperty("edit");
            steps = edit.GetProperty("steps").Deserialize<ScenarioStep[]>(json)!;
            var silent = new ScenarioDraft(null);
            try
            {
                silent.Apply(JsonSerializer.SerializeToElement(ScenarioStep.Expand(null, "Explorer", steps), json), null, null, default);
                Assert.IsEmpty(ScenarioGraphEditing.Validate(silent.Graph));
                Assert.IsTrue(silent.Graph.TryCreateRunInputs([new[] { typeof(McpRecipeTests).Assembly.Location }], out var inputs));
                var ran = await silent.Graph.ExecutePhaseAsync(silent.Graph.Nodes[0], inputs, default);
                Assert.IsTrue(ran.Contains(silent.Nodes["selected"]));
                Assert.IsFalse(ran.Contains(silent.Nodes["compress"]));
                Assert.IsFalse(ran.Contains(silent.Nodes["archive"]));
            }
            finally { silent.Graph.Dispose(); }
        }
        finally
        {
            draft.Graph.Dispose();
            root.Childrens.Remove(group.Name);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Recipe_ExplorerSelection_OnlyArchivesOriginalsAfterCompression(bool corruptLast)
    {
        var ffmpeg = new Ffmpeg(FfmpegTestAssets.ToolDirectory);
        if (!ffmpeg.HasRequiredFiles) Assert.Inconclusive("FFmpeg bundle required");
        using var services = new ServiceCollection().AddSingleton(ffmpeg).AddSingleton<FileNodes>()
            .AddSingleton<FileManagementNodes>().AddSingleton<FfmpegNodes>().BuildServiceProvider();
        var previous = ExtensionPlugin.Ffmpeg;
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var directory = Directory.CreateTempSubdirectory();
        var draft = new ScenarioDraft(null);
        try
        {
            new ExtensionPlugin().OnOptionalDependenciesChanged(new() { ["kitopiaffmpeg"] = services });
            var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
            var group = new ScenarioMethodCategoryGroup { Name = "fixture" };
            foreach (var type in new[] { typeof(FileNodes), typeof(FileManagementNodes), typeof(FfmpegNodes) })
            foreach (var method in type.GetMethods())
            {
                var attr = method.GetCustomAttribute<ScenarioMethodAttribute>();
                if (attr?.Id is "path.filter-images" or "path.combine" or "path.move-many" or "ffmpeg.compress_images")
                    group.Methods.Add(attr.Id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
            }
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = group;
            var catalog = new ScenarioCatalog(null, draft.Graph);
            var results = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 2,
                ["filter-images", "compress_images", "move-many"], inputType: "files", batch: true));
            Assert.AreEqual(3, results.GetProperty("total").GetInt32());
            StringAssert.Contains(results.GetProperty("naming").GetString(), "{index:000}");
            Assert.AreEqual(2, results.GetProperty("nextOffset").GetInt32());
            StringAssert.Contains(results.ToString(), "paths:files");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            var example = results.GetProperty("example").GetProperty("edit");
            var plan = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 1,
                ["path", "ffmpeg.compress_images", "compress_images", "path.combine", "missing-node"], plan: true), json);
            var terms = plan.GetProperty("byTerm");
            StringAssert.Contains(plan.GetProperty("naming").GetString(), "{name}");
            Assert.AreEqual("WebP", plan.GetProperty("nodes").GetProperty("ffmpeg.compress_images").GetProperty("defaults").GetProperty("format").GetString());
            var delta = JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 10, ["压缩", "移动"], plan: true,
                catalogVersion: plan.GetProperty("catalogVersion").GetString(), knownIds: ["plugin:kitopiaex:ffmpeg.compress_images"]), json);
            Assert.IsFalse(delta.TryGetProperty("naming", out _));
            Assert.IsFalse(delta.TryGetProperty("example", out _));
            Assert.AreEqual("path.move-many", delta.GetProperty("nodes").EnumerateObject().Single().Name);
            StringAssert.Contains(plan.GetProperty("nodes").GetProperty("ffmpeg.compress_images").GetProperty("signature").GetString(), "outputNameFormat:string?");
            Assert.AreEqual(2, terms.GetProperty("path").GetArrayLength());
            Assert.AreEqual(0, terms.GetProperty("missing-node").GetArrayLength());
            Assert.AreEqual("path.combine", terms.GetProperty("path.combine")[0].GetString());
            Assert.AreEqual(1, plan.GetProperty("nodes").EnumerateObject().Count(p => p.Name == "ffmpeg.compress_images"));
            StringAssert.Contains(plan.GetProperty("nodes").GetProperty("ffmpeg.compress_images").GetProperty("choices").ToString(), "WebP");
            Assert.IsTrue(JsonElement.DeepEquals(example, plan.GetProperty("example").GetProperty("edit")));
            StringAssert.Contains(JsonSerializer.Serialize(catalog.Describe(["path.combine"])), "directory");
            var steps = example.GetProperty("steps").Deserialize<ScenarioStep[]>(json)!;
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(Steps), example.GetProperty("steps")));
            Assert.IsFalse(JsonSerializer.SerializeToElement(catalog.Search("", null, 0, 30), json).TryGetProperty("example", out _));
            Assert.IsFalse(JsonSerializer.SerializeToElement(catalog.Search("move-many", null, 0, 30), json).TryGetProperty("example", out _));
            var details = JsonSerializer.SerializeToElement(catalog.Describe(["plugin:kitopiaex:ffmpeg.compress_images"]), json);
            Assert.AreEqual(plan.GetProperty("naming").GetString(), details[0].GetProperty("naming").GetString());
            var namePort = details[0].GetProperty("ports").EnumerateArray().Single(p => p.GetProperty("key").GetString() == "i9");
            Assert.AreEqual("outputNameFormat", namePort.GetProperty("binding").GetString());
            Assert.AreEqual("{name}_compressed", namePort.GetProperty("value").GetString());
            Assert.IsFalse(JsonSerializer.SerializeToElement(catalog.Search("move-many", null, 0, 30), json).TryGetProperty("naming", out _));
            Assert.AreEqual("WebP", details[0].GetProperty("ports").EnumerateArray().Single(p =>
                p.GetProperty("key").GetString() == "i2").GetProperty("value").GetString());

            var unsafeSteps = JsonSerializer.Deserialize<ScenarioStep[]>("""
                [{"id":"filter","use":"path.filter-images","args":{"paths":"$entry.files"}},
                 {"id":"sub","use":"path.combine","args":{"directory":"$entry.directory","name":"原图"}},
                 {"id":"move","use":"path.move-many","args":{"paths":"$filter.result","directory":"$sub.result"}},
                 {"id":"compress","use":"ffmpeg.compress_images","args":{"paths":"$move.result","format":"Original","quality":100,"lossless":true,"outputDirectory":"$entry.directory"}}]
                """, json)!;
            var trial = JsonSerializer.SerializeToElement(draft.Apply(JsonSerializer.SerializeToElement(
                ScenarioStep.Expand(null, "Explorer", unsafeSteps), json), null, null, default, dryRun: true), json);
            Assert.AreEqual(0, draft.Revision);
            Assert.IsTrue(trial.GetProperty("graphValid").GetBoolean());
            Assert.IsTrue(trial.GetProperty("layoutValid").GetBoolean());
            CollectionAssert.AreEquivalent(new[] { "MOVE_BEFORE_COMPRESSION", "LOSSLESS_NOT_GUARANTEED" },
                trial.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()).ToArray());
            if (!corruptLast) steps[1].Args!["outputNameFormat"] = JsonSerializer.SerializeToElement("{index:000}_{name}");
            draft.Apply(JsonSerializer.SerializeToElement(ScenarioStep.Expand("图片归档", example.GetProperty("entry").GetString(), steps), json), null, null, default);
            var graph = draft.Graph;
            Assert.AreEqual(1, draft.Revision);
            Assert.HasCount(6, graph.Nodes);
            Assert.HasCount(10, graph.Connections);
            Assert.IsTrue(draft.Nodes["folder"].Location.X - draft.Nodes["compress"].Location.X > 598,
                "Leave room for the measured compression control even before preview.");
            Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
            var diagnostics = JsonSerializer.SerializeToElement(draft.Diagnostics(graph, draft.Nodes));
            Assert.IsTrue(diagnostics.GetProperty("layoutValid").GetBoolean());
            Assert.AreEqual(0, diagnostics.GetProperty("warnings").GetArrayLength());
            var text = Path.Combine(directory.FullName, "ignore.txt");
            await File.WriteAllTextAsync(text, "keep");
            var paths = Enumerable.Range(1, 12).Select(i => Path.Combine(directory.FullName, $"图{i}.png")).ToArray();
            using var pixels = new Mat(48, 64, MatType.CV_8UC3, new Scalar(10, 80, 220));
            foreach (var path in paths) Assert.IsTrue(Cv2.ImWrite(path, pixels));
            if (corruptLast) await File.WriteAllTextAsync(paths[^1], "invalid");
            Assert.IsTrue(graph.TryCreateRunInputs([paths.Append(text).ToArray()], out var inputs));
            var run = graph.ExecutePhaseAsync(graph.Nodes[0], inputs, default);
            var archive = Path.Combine(directory.FullName, "原图");
            if (corruptLast)
            {
                await Assert.ThrowsAsync<Exception>(() => run);
                Assert.IsTrue(paths.All(File.Exists));
                Assert.IsFalse(Directory.Exists(archive));
            }
            else
            {
                await run;
                Assert.AreEqual(12, directory.GetFiles("*.webp").Length);
                Assert.IsTrue(File.Exists(Path.Combine(directory.FullName, "001_图1.webp")));
                Assert.IsTrue(File.Exists(Path.Combine(directory.FullName, "012_图12.webp")));
                Assert.IsTrue(paths.All(p => !File.Exists(p) && File.Exists(Path.Combine(archive, Path.GetFileName(p)))));
            }
            Assert.AreEqual("keep", await File.ReadAllTextAsync(text));
            group.Methods.Remove("path.move-many");
            var partial = new ScenarioCatalog(null, graph).Search("compress_images", null, 0, 10);
            var remaining = JsonSerializer.SerializeToElement(partial, json);
            Assert.AreEqual(1, remaining.GetProperty("total").GetInt32());
            Assert.IsFalse(remaining.TryGetProperty("example", out _));
        }
        finally
        {
            draft.Graph.Dispose();
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = root;
            typeof(ExtensionPlugin).GetProperty(nameof(ExtensionPlugin.Ffmpeg))!.SetValue(null, previous);
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task Preview_Refresh_MeasuresAndFitsWithoutOverlappingNodes()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(() =>
        {
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { DataContext = model, Width = 1200, Height = 700 };
            using var services = new ServiceCollection().AddSingleton(window).BuildServiceProvider();
            var preview = new TaskEditorOpenService(services);
            var draft = new ScenarioDraft(null);
            try
            {
                for (var i = 0; i < 5; i++)
                {
                    var from = i == 0 ? "start" : "split" + (i - 1);
                    var id = "split" + i;
                    draft.Apply(JsonSerializer.SerializeToElement(new object[] {
                        new { op = "add_node", id, type = "builtin:OneToMany" },
                        new { op = "connect", from = from + ".o0", to = id + ".flow" } }), null, null, default);
                    preview.Preview("draft", () => ScenarioDraft.Copy(draft.Graph), i == 0, draft.ArrangePreview);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var editor = window.FindControl<NodifyEditor>("Editor")!;
                    var bounds = editor.GetVisualDescendants().OfType<BaseNode>().Select(view =>
                        new Avalonia.Rect(((ScenarioNodeBase)view.DataContext!).Location, view.Bounds.Size)).ToArray();
                    Assert.HasCount(i + 3, bounds);
                    Assert.IsTrue(bounds.All(b => b.Width > 0 && b.Height > 0 && b.Right * editor.Zoom <= ((Control)editor.Parent!).Bounds.Width + 1));
                    for (var j = 0; j < bounds.Length; j++)
                        Assert.IsFalse(bounds.Skip(j + 1).Any(b => bounds[j].Intersects(b)));
                }
            }
            finally
            {
                preview.ClosePreview("draft");
                draft.Graph.Dispose();
            }
            return Task.CompletedTask;
        }, CancellationToken.None);
    }
}
