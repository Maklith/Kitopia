using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class UtilityNodeTests
{
    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public void NodeMetadata_EachLanguage_HasUniqueIdsDescriptionsAndPortLabels(string language)
    {
        Type[] types = [typeof(TextNodes), typeof(RegexNodes), typeof(ListNodes), typeof(JsonNodes), typeof(LogicNodes),
            typeof(DateTimeNodes), typeof(FileNodes), typeof(InteractionNodes), typeof(WindowNodes)];
        using var stream = typeof(TextNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{language}.json");
        Assert.IsNotNull(stream);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            var category = type.GetCustomAttribute<ScenarioMethodCategoryAttribute>();
            Assert.IsNotNull(category);
            Assert.IsFalse(string.IsNullOrWhiteSpace(labels[category.Name]));
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var node = method.GetCustomAttribute<ScenarioMethodAttribute>();
                Assert.IsNotNull(node, method.Name);
                Assert.IsFalse(string.IsNullOrWhiteSpace(node.Id));
                Assert.IsTrue(ids.Add(node.Id), node.Id);
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name]));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name + ".description"]));
                Assert.AreEqual(typeof(CancellationToken), method.GetParameters()[^1].ParameterType, method.Name);
                foreach (var parameter in method.GetParameters()[..^1])
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName(parameter.Name)]));
                    if (!parameter.HasDefaultValue) continue;
                    Assert.IsTrue(parameter.IsDefined(typeof(SelfInput)), parameter.Name);
                }
                if (method.ReturnType != typeof(void) && method.ReturnType != typeof(Task))
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName("return")]));
            }
        }
    }

    [TestMethod]
    public void Graph_FileListAndActionDictionary_MatchHostConnectors()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        ScenarioMethodNode Node(Type type, string name)
        {
            var method = type.GetMethod(name)!;
            return new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                ScenarioMethodType.PluginMethod, services).GenerateNode();
        }

        var files = Node(typeof(InteractionNodes), nameof(InteractionNodes.ClipboardFiles));
        var at = Node(typeof(ListNodes), nameof(ListNodes.At));
        var read = Node(typeof(FileNodes), nameof(FileNodes.ReadText));
        var single = Node(typeof(InteractionNodes), nameof(InteractionNodes.PickFile));
        var multiple = Node(typeof(InteractionNodes), nameof(InteractionNodes.PickFiles));
        var save = Node(typeof(InteractionNodes), nameof(InteractionNodes.PickSavePath));
        Assert.IsTrue(ScenarioGraph.CanConnect(single.Output[1], read.Input[1]));
        Assert.IsTrue(ScenarioGraph.CanConnect(single.Output[1], Node(typeof(OpenCvNodes), nameof(OpenCvNodes.ReadFile)).Input[1]));
        Assert.IsTrue(ScenarioGraph.CanConnect(save.Output[1], Node(typeof(FileNodes), nameof(FileNodes.CreateText)).Input[1]));
        Assert.IsTrue(ScenarioGraph.CanConnect(multiple.Output[1], Node(typeof(FileManagementNodes), nameof(FileManagementNodes.BatchRenameFiles)).Input[1]));
        Assert.IsFalse(ScenarioGraph.CanConnect(multiple.Output[1], read.Input[1]));
        Assert.IsNotNull(multiple.ScenarioMethod);
        Assert.AreEqual("interaction.pick-files", multiple.ScenarioMethod.MethodId);
        Assert.AreEqual(true, multiple.Input[1].InputObject.Value);
        Assert.AreEqual(typeof(IReadOnlyList<string>), files.Output[1].InputObject.SerializeType);
        Assert.IsTrue(ScenarioGraph.CanConnect(files.Output[1], at.Input[1]));
        Assert.AreEqual(0, at.Input[2].InputObject.Value);
        Assert.IsTrue(ScenarioGraph.CanConnect(at.Output[1], read.Input[1]));
        var count = Node(typeof(ListNodes), nameof(ListNodes.Count));
        var number = Node(typeof(LogicNodes), nameof(LogicNodes.FromInteger));
        var compare = Node(typeof(LogicNodes), nameof(LogicNodes.Compare));
        Assert.IsTrue(ScenarioGraph.CanConnect(count.Output[1], number.Input[1]));
        Assert.IsTrue(ScenarioGraph.CanConnect(number.Output[1], compare.Input[1]));
        var action = new ScenarioMethod(ScenarioMethodType.Action).GenerateNode();
        var set = Node(typeof(JsonNodes), nameof(JsonNodes.Set));
        Assert.IsTrue(ScenarioGraph.CanConnect(files.Output[1], set.Input[2]));
        Assert.IsTrue(ScenarioGraph.CanConnect(set.Output[1], action.Input[2]));
    }

    [TestMethod]
    public void List_FilePathsAndMixedLineEndings_PreserveOrderingAndEmptyItems()
    {
        var list = new ListNodes();
        var paths = new TextNodes().Split("first file.txt\r\n\nthird.txt");
        Assert.AreEqual(3, list.Count(paths));
        Assert.AreEqual("first file.txt", list.At(paths));
        Assert.AreEqual("first file.txt||third.txt", list.Join(paths, "|"));
        Assert.AreEqual("third.txt", list.At(list.Single(list.At(paths, 2))));
        Assert.AreEqual("none", list.At([], 0, "none"));
        Assert.AreEqual("", list.At(paths, -1));
        Assert.AreEqual("", list.At(paths, paths.Count));
    }

    [TestMethod]
    public void Regex_ExtractionAndReplacement_SupportCaptureGroups()
    {
        var regex = new RegexNodes();
        Assert.IsTrue(regex.IsMatch("item 42"));
        CollectionAssert.AreEqual(new[] { "12", "345" }, regex.Matches("A12 B345").ToArray());
        Assert.AreEqual("12-A", regex.Replace("A12", @"([A-Z])(\d+)", "$2-$1"));
        Assert.AreEqual(0, regex.Matches("none").Count);
    }

    [TestMethod]
    public void Dictionary_Set_PreservesTypedActionInputsAndOriginalBranch()
    {
        var json = new JsonNodes();
        var original = json.Parse("""{"text":"old","enabled":true,"nested":{"number":2},"empty":null}""");
        var files = new[] { "one.txt", "two.txt" };
        var changed = json.Set(json.Set(original, "new"), files, "files");
        Assert.AreEqual("old", json.GetText(original));
        Assert.IsFalse(original.ContainsKey("files"));
        Assert.AreSame(files, changed["files"]);
        Assert.AreEqual("new", json.GetText(changed));
        Assert.AreEqual("true", json.GetText(changed, "enabled"));
        Assert.AreEqual("2", json.GetText(json.Parse(json.GetText(changed, "nested")), "number"));
        Assert.AreEqual("fallback", json.GetText(changed, "empty", "fallback"));
        Assert.AreEqual("fallback", json.GetText(changed, "missing", "fallback"));
        Assert.AreEqual("""["one.txt","two.txt"]""", json.GetText(json.Parse(json.Serialize(changed)), "files"));
        Assert.ThrowsExactly<JsonException>(() => json.Parse("null"));
        Assert.ThrowsExactly<JsonException>(() => json.Parse("[]"));
    }

    [TestMethod]
    public void Logic_ParsedDecimalAndComparison_UseInvariantFormatsAndRejectZeroDivision()
    {
        var logic = new LogicNodes();
        var total = logic.Calculate(logic.ParseNumber("1.25"), 2, "*");
        Assert.AreEqual("2.50", logic.FormatNumber(total, "F2"));
        Assert.IsTrue(logic.Boolean(logic.Compare(total, 2.5, ">="), false, "xor"));
        Assert.IsTrue(logic.Boolean(false, operation: "NOT"));
        Assert.ThrowsExactly<DivideByZeroException>(() => logic.Calculate(1, 0, "/"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => logic.Compare(1, 2, "?"));
    }

    [TestMethod]
    public async Task DateAndDelay_LeapDayAndCancellation_RespectOffsetAndStopWaiting()
    {
        var time = new DateTimeNodes();
        Assert.AreEqual("2024-02-29 23:00 +08:00", time.OffsetDate("2024-03-01T23:00:00+08:00", -1, "yyyy-MM-dd HH:mm zzz"));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => time.Delay(-1));
        using var cancellation = new CancellationTokenSource();
        var waiting = time.Delay(60000, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public void FileNodes_PathOperations_OnlyCreateDirectoriesWhenRequested()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var nodes = new FileNodes();
            var folder = Path.Combine(root.FullName, "a", "b");
            var source = Path.Combine(folder, "a.b.txt");
            Assert.AreEqual(".txt", nodes.Extension(source));
            Assert.AreEqual("", nodes.Extension("README"));
            Assert.AreEqual(Path.Combine(folder, "a.b.png"), nodes.ChangeExtension(source, "png"));
            Assert.AreEqual(Path.Combine(folder, "a.b"), nodes.ChangeExtension(source, ""));
            Assert.ThrowsExactly<ArgumentException>(() => nodes.ChangeExtension(source, "a/b"));
            Assert.ThrowsExactly<OperationCanceledException>(() => nodes.CreateDirectory(folder, new CancellationToken(true)));
            Assert.IsFalse(Directory.Exists(folder));
            Assert.AreEqual(folder, nodes.CreateDirectory(folder));
            Assert.AreEqual(folder, nodes.CreateDirectory(folder));
            Assert.IsEmpty(Directory.GetFiles(folder));
            var text = new TextNodes();
            Assert.IsTrue(text.IsBlank(""));
            Assert.IsTrue(text.IsBlank(" \r\n"));
            Assert.IsFalse(text.IsBlank(source));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task FileNodes_NewDestinationOnly_KeepSourceAndRefuseExistingTargets()
    {
        var directory = Directory.CreateTempSubdirectory("KitopiaUtility-");
        try
        {
            var files = new FileNodes();
            var source = files.Combine(directory.FullName, "source.txt");
            var target = files.Combine(directory.FullName, "copy.txt");
            var cancelled = files.Combine(directory.FullName, "cancelled.txt");
            const string content = "first\n\u6587\u672c";
            Assert.AreEqual(source, await files.CreateText(source, content));
            Assert.AreEqual(target, await files.Copy(source, target));
            Assert.AreEqual(content, await files.ReadText(target));
            await Assert.ThrowsExactlyAsync<IOException>(() => files.CreateText(target, "changed"));
            await Assert.ThrowsExactlyAsync<IOException>(() => files.Copy(source, target));
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => files.CreateText(cancelled, content, new CancellationToken(true)));
            Assert.IsFalse(files.Exists(cancelled));
            Assert.AreEqual(content, await files.ReadText(source));
            Assert.AreEqual(content, await files.ReadText(target));
            CollectionAssert.AreEqual(new[] { target, source }, files.ListFiles(directory.FullName, "*.txt").ToArray());
            Assert.AreEqual("copy", files.FileName(target, false));
            Assert.AreEqual(directory.FullName, files.DirectoryName(target));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
