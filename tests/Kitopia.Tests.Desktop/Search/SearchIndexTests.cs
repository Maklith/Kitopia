using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services.Config;
using PluginCore;

namespace KitopiaTest.Search;

[TestClass]
public sealed class SearchIndexTests
{
    [TestMethod]
    public void TryAddAndRemove_Entry_UpdatesIndex()
    {
        var index = new SearchIndex();
        var entry = CreateEntry("c:\\apps\\kitopia.exe", "Kitopia");

        Assert.IsTrue(index.TryAdd(entry));
        Assert.IsFalse(index.TryAdd(entry));
        Assert.AreEqual(1, index.Count);
        Assert.IsTrue(index.TryGetValue(entry.OnlyKey, out var stored));
        Assert.AreEqual(entry, stored);

        Assert.IsTrue(index.TryRemove(entry.OnlyKey));
        Assert.AreEqual(0, index.Count);
        Assert.IsFalse(index.ContainsKey(entry.OnlyKey));
    }

    [TestMethod]
    public void RemoveWhere_MatchingEntries_RemovesOnlyMatches()
    {
        var index = new SearchIndex();
        index.TryAdd(CreateEntry("keep", "Keep"));
        index.TryAdd(CreateEntry("remove-1", "Remove one"));
        index.TryAdd(CreateEntry("remove-2", "Remove two"));

        var removed = index.RemoveWhere((key, _) => key.StartsWith("remove", StringComparison.Ordinal));

        Assert.AreEqual(2, removed);
        Assert.AreEqual(1, index.Count);
        Assert.IsTrue(index.ContainsKey("keep"));
    }

    [TestMethod]
    public void ToSearchViewItem_Entry_PreservesSearchMetadata()
    {
        var entry = new SearchEntry
        {
            DisplayName = "Kitopia",
            OnlyKey = "kitopia",
            FileType = FileType.应用程序,
            Arguments = "--open",
            StartDirectory = "c:\\apps",
            IconPath = "c:\\apps\\kitopia.ico",
            IconSymbol = 42
        };

        var item = entry.ToSearchViewItem();

        Assert.AreEqual(entry.DisplayName, item.ItemDisplayName);
        Assert.AreEqual(entry.OnlyKey, item.OnlyKey);
        Assert.AreEqual(entry.FileType, item.FileType);
        Assert.AreEqual(entry.Arguments, item.Arguments);
        Assert.AreEqual(entry.StartDirectory, item.StartDirectory);
        Assert.AreEqual(entry.IconPath, item.IconPath);
        Assert.AreEqual(entry.IconSymbol, item.IconSymbol);
        Assert.IsTrue(item.IsVisible);
    }

    [TestMethod]
    public async Task TryAddAndRefreshSearcher_ChineseDisplayName_IsSearchableByPinyin()
    {
        var index = new SearchIndex();
        var entry = CreateEntry("calculator", "测试工具");

        Assert.IsTrue(index.TryAddAndRefreshSearcher(entry));

        await WaitUntilAsync(() => index.Search("ceshi").Any(result => result.Source == entry));
    }

    [TestMethod]
    public async Task TryRemoveAndRefreshSearcher_ExistingEntry_RemovesItFromPinyinSearch()
    {
        var index = new SearchIndex();
        var entry = CreateEntry("calculator", "测试工具");
        index.TryAddAndRefreshSearcher(entry);
        await WaitUntilAsync(() => index.Search("ceshi").Any(result => result.Source == entry));

        Assert.IsTrue(index.TryRemoveAndRefreshSearcher(entry.OnlyKey));

        await WaitUntilAsync(() => index.Search("ceshi").All(result => result.Source != entry));
    }

    [TestMethod]
    public async Task SearchAsync_WhenSemanticSearchIsUnavailable_ReturnsPinyinMatches()
    {
        var index = new SearchIndex();
        var entry = CreateEntry("calculator", "测试工具");
        index.TryAddAndRefreshSearcher(entry);
        await WaitUntilAsync(() => index.Search("ceshi").Any(result => result.Source == entry));

        var results = await index.SearchSemanticallyAsync("ceshi", index.Search("ceshi"), CancellationToken.None);

        var result = results.Single(result => result.Source == entry);
        Assert.IsNotNull(result.CharMatchResults);
        Assert.IsTrue(result.Weight > 0);
    }

    [TestMethod]
    public async Task SearchAsync_WhenCanceled_StopsBeforeSemanticRetrieval()
    {
        var index = new SearchIndex();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => index.SearchSemanticallyAsync("query", [], cancellation.Token));
    }

    [TestMethod]
    public async Task Search_WithLimit_ReturnsTheBestMatchingEntries()
    {
        var index = new SearchIndex();
        index.TryAddAndRefreshSearcher(CreateEntry("first", "Calculator"));
        index.TryAdd(CreateEntry("second", "Calendar"));
        index.TryAdd(CreateEntry("third", "Calligraphy"));
        index.RebuildSearcher();

        await WaitUntilAsync(() => index.Search("cal").Count == 3);

        var results = index.Search("cal", 2, CancellationToken.None);

        Assert.AreEqual(2, results.Count);
        CollectionAssert.AreEqual(
            index.Search("cal").Take(2).Select(result => result.Source.OnlyKey).ToArray(),
            results.Select(result => result.Source.OnlyKey).ToArray());
    }

    [TestMethod]
    public void Search_WithCanceledToken_StopsPinyinSearch()
    {
        var index = new SearchIndex();
        index.TryAdd(CreateEntry("calculator", "Calculator"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(
            () => index.Search("calculator", 10, cancellation.Token));
    }

    [TestMethod]
    public void ShouldSearchSemantically_UsesQueryAndPinyinThresholds()
    {
        Assert.IsFalse(SearchIndex.ShouldSearchSemantically("a", 0));
        Assert.IsTrue(SearchIndex.ShouldSearchSemantically("ab", 0));
        Assert.IsTrue(SearchIndex.ShouldSearchSemantically("ab", 9));
        Assert.IsFalse(SearchIndex.ShouldSearchSemantically("ab", 10));
    }

    [TestMethod]
    public void Rank_RecentFrequentHistory_OnlyReordersCloseResults()
    {
        var now = new DateTime(2026, 8, 12, 12, 0, 0, DateTimeKind.Utc);
        var first = new SearchIndexResult(CreateEntry("first", "First"), 0.0200, null);
        var closeRecent = new SearchIndexResult(CreateEntry("close", "Close"), 0.0198, null);
        var distantRecent = new SearchIndexResult(CreateEntry("distant", "Distant"), 0.0100, null);
        var history = new Dictionary<string, HistoryItem>
        {
            ["close"] = new() { AccessTimes = [now, now.AddHours(-1), now.AddDays(-1), now.AddDays(-2), now.AddDays(-3), now.AddDays(-4)] },
            ["distant"] = new() { AccessTimes = [now, now.AddHours(-1), now.AddDays(-1), now.AddDays(-2), now.AddDays(-3), now.AddDays(-4)] }
        };

        var ranked = SearchResultRanker.Rank([first, closeRecent, distantRecent], history, now);

        CollectionAssert.AreEqual(new[] { closeRecent, first, distantRecent }, ranked);
    }

    [TestMethod]
    public void PathIdentifier_NonRootedSearchText_SkipsRelativeDiskProbes()
    {
        var tempFile = Path.Combine(Environment.CurrentDirectory, $"kitopia-rel-{Guid.NewGuid():N}.txt");
        File.WriteAllText(tempFile, "rel");
        try
        {
            var identifier = new Kitopia.Desktop.Features.Search.InputProcessing.PathIdentifier();
            var relativeName = Path.GetFileName(tempFile);
            Assert.IsEmpty(identifier.IdentifyInputData(PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags.InputChanged, relativeName).ToArray());

            var fullMatches = identifier.IdentifyInputData(PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags.InputChanged, tempFile).ToArray();
            Assert.IsTrue(fullMatches.Any(item => item.InputType == PluginCore.SearchWindow.InputData.InputType.文件 && Equals(item.Data, tempFile)));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [TestMethod]
    public void MathIdentifier_ValidAndNonMathInputs_ClassifiesAccurately()
    {
        var identifier = new Kitopia.Desktop.Features.Search.InputProcessing.MathIdentifier();
        const PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags flags =
            PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags.InputChanged;

        foreach (var valid in new[] { "1+2*3", "(10-2)/4", "2^10" })
        {
            var items = identifier.IdentifyInputData(flags, valid).ToArray();
            Assert.HasCount(1, items, $"Expected math match for '{valid}'.");
            Assert.AreEqual(PluginCore.SearchWindow.InputData.InputType.数学表达式, items[0].InputType);
            Assert.AreEqual(valid, items[0].Data);
        }

        foreach (var invalid in new[] { null, string.Empty, "hello", "ceshi-tool", "a+b", "数学1+2", "12345" })
        {
            Assert.IsEmpty(identifier.IdentifyInputData(flags, invalid).ToArray(),
                $"Expected no math match for '{invalid ?? "<null>"}'.");
        }
    }

    [TestMethod]
    public void KnowCommandIdentifier_MatchesExactFirstTokenWithoutDuplicates()
    {
        var identifier = new Kitopia.Desktop.Features.Search.InputProcessing.KnowCommandIdentifier();
        const PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags flags =
            PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags.InputChanged;

        foreach (var (input, expected) in new[]
                 {
                     ("git", "git"),
                     ("  GIT status  ", "GIT status"),
                     ("ping 127.0.0.1", "ping 127.0.0.1"),
                     ("docker-compose up", "docker-compose up")
                 })
        {
            var items = identifier.IdentifyInputData(flags, input).ToArray();
            Assert.HasCount(1, items, $"Expected single command match for '{input}'.");
            Assert.AreEqual(PluginCore.SearchWindow.InputData.InputType.命令, items[0].InputType);
            Assert.AreEqual(expected, items[0].Data);
        }

        foreach (var invalid in new[] { null, string.Empty, "   ", "git-bash", "pingyin", "curlfoo", "cmdlet", "route66", "arps" })
        {
            Assert.IsEmpty(identifier.IdentifyInputData(flags, invalid).ToArray(),
                $"Expected no command match for '{invalid ?? "<null>"}'.");
        }
    }

    [TestMethod]
    public void UrlIdentifier_AcceptsHttpUrlsAndLikelyWebHosts_RejectsAmbiguousInputs()
    {
        var identifier = new Kitopia.Desktop.Features.Search.InputProcessing.UrlIdentifier();
        const PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags flags =
            PluginCore.SearchWindow.InputDataAnalyzer.InputDataAnalyzeTimeFlags.InputChanged;

        foreach (var (input, expected) in new[]
                 {
                     ("https://example.com/path?q=1", "https://example.com/path?q=1"),
                     ("http://intranet/status", "http://intranet/status"),
                     ("github.com/Maklith/Kitopia", "https://github.com/Maklith/Kitopia"),
                     ("example.com", "https://example.com/"),
                     ("www.example.local", "https://www.example.local/"),
                     ("localhost:3000", "http://localhost:3000/"),
                     ("localhost/health", "http://localhost/health"),
                     ("example.com:8080/api", "https://example.com:8080/api"),
                     ("example.com/r?u=https://a.com", "https://example.com/r?u=https://a.com"),
                     ("example.com?next=http://a.com", "https://example.com/?next=http://a.com")
                 })
        {
            var items = identifier.IdentifyInputData(flags, input).ToArray();
            Assert.HasCount(1, items, $"Expected single URL match for '{input}'.");
            Assert.AreEqual(PluginCore.SearchWindow.InputData.InputType.网址, items[0].InputType);
            Assert.AreEqual(expected, items[0].Data);
        }

        foreach (var invalid in new[]
                 {
                     null, string.Empty, "   ", "localhost", "README.md", "app.json", "foo.exe",
                     "file:///C:/test.txt", "javascript:alert(1)", "mailto:a@b.com",
                     "example.com:99999", "https://example.com extra", Path.Combine(Path.GetTempPath(), "example.com")
                 })
        {
            Assert.IsEmpty(identifier.IdentifyInputData(flags, invalid).ToArray(),
                $"Expected no URL match for '{invalid ?? "<null>"}'.");
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail("The search index did not publish its refreshed Pinyin snapshot in time.");
            }

            await Task.Delay(20);
        }
    }

    private static SearchEntry CreateEntry(string key, string displayName)
    {
        return new SearchEntry
        {
            OnlyKey = key,
            DisplayName = displayName,
            FileType = FileType.文件
        };
    }
}
