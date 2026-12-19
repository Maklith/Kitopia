using System.Reflection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using Kitopia.Desktop.Abstractions.TextSelection;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class HostScenarioNodeTests
{
    [TestMethod]
    public void GenerateNode_UsesStableIdsAndLocalizedDataPortsWithoutExposingCancellation()
    {
        var type = typeof(HostScenarioNodes);
        Assert.AreEqual("lang.kitopia.nodes.host.category", type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name);
        var ids = new List<string>();
        foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            var attribute = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
            ids.Add(attribute.Id!);
            var node = new ScenarioMethod(ScenarioMethodType.PluginMethod)
            {
                Method = method, Attribute = attribute, MethodId = attribute.Id
            }.GenerateNode();
            StringAssert.StartsWith(node.Title!, "lang.kitopia.nodes.host.");
            foreach (var port in node.Input.Skip(1).Concat(node.Output.Skip(1)))
                StringAssert.StartsWith(port.Title!, "lang.kitopia.");
            if (attribute.Id == "host.window-process")
            {
                Assert.AreEqual(typeof(nint), node.Input[1].InputObject.SerializeType);
                CollectionAssert.AreEqual(new[] { "Pid", "Name", "Executable" }, node.Output.Skip(1).Select(p => p.AutoUnboxPropertyName).ToArray());
                continue;
            }
            if (attribute.Id == "host.selected-text")
            {
                Assert.AreEqual(1, node.Input.Count);
                Assert.AreEqual(typeof(string), node.Output.Single(p => p.Title == "lang.kitopia.nodes.text").InputObject.SerializeType);
                continue;
            }
            CollectionAssert.AreEqual(new[] { "query", "limit" }, node.Input.Skip(1).Select(p => p.BindingName).ToArray());
            Assert.IsTrue(node.Input.Skip(1).All(p => p.InputObject.IsSelf));
            CollectionAssert.AreEqual(new[] { "Keys", "Names" }, node.Output.Skip(1).Select(p => p.AutoUnboxPropertyName).ToArray());
            Assert.IsTrue(node.Output.Skip(1).All(p => p.InputObject.SerializeType == typeof(IReadOnlyList<string>)));
        }
        CollectionAssert.AreEquivalent(new[] { "host.search-files", "host.search-apps", "host.search-results", "host.selected-text", "host.window-process" }, ids);
    }

    [TestMethod]
    public void WindowProcess_ResolvesExactHandleAndPreservesProcessIdentity()
    {
        var nodes = new HostScenarioNodes(DispatchProxy.Create<IIndexService, SearchProxy>(),
            windowProcessId: handle => handle == 42 ? Environment.ProcessId : 0);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert.AreEqual(new HostScenarioNodes.WindowProcess(process.Id, process.ProcessName, Environment.ProcessPath!),
            nodes.GetWindowProcess(42));
        Assert.AreEqual(new HostScenarioNodes.WindowProcess(0, "", ""), nodes.GetWindowProcess(43));
    }

    [TestMethod]
    public async Task Search_FiltersBeforeLimitingAndPreservesRankAndOpenKeys()
    {
        var index = DispatchProxy.Create<IIndexService, SearchProxy>();
        var search = (SearchProxy)index;
        var folder = Path.GetTempPath();
        var file = Path.Combine(folder, "report.pdf");
        var image = Path.Combine(folder, "report.png");
        var app = Path.Combine(folder, "editor.exe");
        search.Results =
        [
            Hit(FileType.命令, "command", "command"), Hit(FileType.窗口, "window", "window"),
            Hit(FileType.自定义情景, "CustomScenario:id", "scenario"), Hit(FileType.URL, "https://example.org", "url"),
            Hit(FileType.文件, "relative.txt", "relative"), Hit(FileType.应用程序, " ", "invalid"),
            Hit(FileType.文件夹, folder, "folder"), Hit(FileType.应用程序, app, "Editor", "shortcut.lnk"),
            Hit(FileType.PDF文档, file, "report"), Hit(FileType.UWP应用, "Package!App", "Editor"),
            Hit(FileType.图像, image, "photo")
        ];
        using var cancellation = new CancellationTokenSource();
        var nodes = new HostScenarioNodes(index);
        var files = await nodes.SearchFilesAsync("  report  ", 1, cancellation.Token);
        CollectionAssert.AreEqual(new[] { file }, files.Keys.ToArray());
        CollectionAssert.AreEqual(new[] { "report" }, files.Names.ToArray());
        var apps = await nodes.SearchAppsAsync("editor", ct: cancellation.Token);
        CollectionAssert.AreEqual(new[] { app, "Package!App" }, apps.Keys.ToArray());
        CollectionAssert.AreEqual(new[] { "Editor", "Editor" }, apps.Names.ToArray());
        var all = await nodes.GetSearchResultsAsync("all", int.MaxValue, cancellation.Token);
        CollectionAssert.AreEqual(new[] { folder, app, file, "Package!App", image }, all.Keys.ToArray());
        CollectionAssert.AreEqual(new[] { "folder", "Editor", "report", "Editor", "photo" }, all.Names.ToArray());
        CollectionAssert.AreEqual(new[]
        {
            (nameof(IIndexService.SearchPinyin), "report", 100, cancellation.Token),
            (nameof(IIndexService.SearchPinyin), "editor", 100, cancellation.Token),
            (nameof(IIndexService.SearchAsync), "all", 100, cancellation.Token)
        }, search.Calls);
    }

    [TestMethod]
    public async Task Search_SkipsEmptyQueriesAndDiscardsCanceledResults()
    {
        var index = DispatchProxy.Create<IIndexService, SearchProxy>();
        var search = (SearchProxy)index;
        var nodes = new HostScenarioNodes(index);
        Assert.AreEqual(0, (await nodes.SearchFilesAsync(" ")).Keys.Count);
        Assert.AreEqual(0, (await nodes.SearchAppsAsync("app", 0)).Names.Count);
        using var cancellation = new CancellationTokenSource();
        search.OnSearch = cancellation.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await nodes.GetSearchResultsAsync("editor", ct: cancellation.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await nodes.SearchFilesAsync("file", ct: cancellation.Token));
        Assert.AreEqual(1, search.Calls.Count);
    }

    [TestMethod]
    public async Task GetSelectedText_UsesForegroundSelectionOnlyAndHandlesMissingServiceAndCancellation()
    {
        var index = DispatchProxy.Create<IIndexService, SearchProxy>();
        Assert.AreEqual("", await new HostScenarioNodes(index).GetSelectedTextAsync());
        using var cancellation = new CancellationTokenSource();
        var selection = new Selection();
        var nodes = new HostScenarioNodes(index, selection);
        Assert.AreEqual("", await nodes.GetSelectedTextAsync(cancellation.Token));
        selection.Snapshot = new TextSelectionSnapshot("  line 1\nline 2  ", 1, null, null);
        Assert.AreEqual(selection.Snapshot.Text, await nodes.GetSelectedTextAsync(cancellation.Token));
        Assert.AreEqual(cancellation.Token, selection.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await nodes.GetSelectedTextAsync(cancellation.Token));
        Assert.AreEqual(2, selection.Calls);
        Assert.AreEqual(0, ((SearchProxy)index).Calls.Count);
    }

    private static SearchIndexResult Hit(FileType type, string key, string name, string? launchPath = null) =>
        new(new SearchEntry { FileType = type, OnlyKey = key, DisplayName = name, LaunchPath = launchPath }, 1, null);

    private class SearchProxy : DispatchProxy
    {
        public IReadOnlyList<SearchIndexResult> Results { get; set; } = [];
        public List<(string, string, int, CancellationToken)> Calls { get; } = [];
        public Action? OnSearch { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add((targetMethod!.Name, (string)args![0]!, (int)args[1]!, (CancellationToken)args[2]!));
            Assert.IsNull(args[3]);
            OnSearch?.Invoke();
            return targetMethod.Name switch
            {
                nameof(IIndexService.SearchPinyin) => Results,
                nameof(IIndexService.SearchAsync) => Task.FromResult(Results),
                _ => throw new NotSupportedException(targetMethod.Name)
            };
        }
    }

    private sealed class Selection : ITextSelectionService
    {
        public TextSelectionSnapshot? Snapshot { get; set; }
        public int Calls { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task<TextSelectionSnapshot?> TryGetSelectionAsync(bool allowClipboardFallback, CancellationToken cancellationToken)
        {
            Assert.IsFalse(allowClipboardFallback);
            Calls++;
            Token = cancellationToken;
            return Task.FromResult(Snapshot);
        }
    }
}
