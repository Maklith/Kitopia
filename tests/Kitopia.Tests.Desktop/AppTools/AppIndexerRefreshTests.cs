using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Platform.Windows.AppTools;
using PluginCore;
using PluginCore.Config;
using Vanara.Windows.Shell;

namespace KitopiaTest.AppTools;

[TestClass]
[DoNotParallelize]
public sealed class AppIndexerRefreshTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"Kitopia-StartMenu-{Guid.NewGuid():N}");
    private Dictionary<string, ConfigBase> _originalConfigs = null!;
    private string Common => Path.Combine(_root, "Common");
    private string User => Path.Combine(_root, "User");

    [TestInitialize]
    public void Initialize()
    {
        _originalConfigs = ConfigManger.Configs;
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig" }
        };
        Directory.CreateDirectory(Common);
        Directory.CreateDirectory(User);
    }

    [TestCleanup]
    public void Cleanup()
    {
        ConfigManger.Configs = _originalConfigs;
        Directory.Delete(_root, true);
    }

    [TestMethod]
    public async Task RefreshAsync_DuplicateTargetsAndMissingRoot_PreservesAliasesUntilConfirmedRemoval()
    {
        using var index = new IndexService();
        var applications = new AppIndexer(new RecordingNotificationService(), [Common, User], false);
        var first = Path.Combine(Common, "First.url");
        var second = Path.Combine(User, "Second.URL");
        const string target = "https://example.invalid/app";
        WriteUrl(first, target);
        WriteUrl(second, target);
        var manual = new SearchEntry { OnlyKey = Path.Combine(_root, "missing.txt"), DisplayName = "Manual", FileType = FileType.文件 };
        Assert.IsTrue(index.TryAdd(manual, IndexSource.Manual));

        await applications.RefreshAsync(index.SynchronizeApplicationsAsync, CancellationToken.None);
        Assert.IsTrue(index.TryGetValue(target, out var winner));
        Assert.AreEqual("First", winner.DisplayName);
        File.Delete(first);
        await applications.RefreshAsync(index.SynchronizeApplicationsAsync, CancellationToken.None);
        Assert.IsTrue(index.TryGetValue(target, out var remaining));
        Assert.AreEqual("Second", remaining.DisplayName);

        Directory.Delete(User, recursive: true);
        await applications.RefreshAsync(index.SynchronizeApplicationsAsync, CancellationToken.None);
        Assert.IsTrue(index.TryGetValue(target, out _));
        Directory.CreateDirectory(User);
        await applications.RefreshAsync(index.SynchronizeApplicationsAsync, CancellationToken.None);
        Assert.IsFalse(index.TryGetValue(target, out _));
        Assert.IsTrue(index.TryGetValue(manual.OnlyKey, out var entry));
        Assert.AreEqual(manual, entry);
    }

    [TestMethod]
    public async Task RefreshAsync_ShellLinksWithSameExecutable_PromotesRemainingLaunchArguments()
    {
        using var index = new IndexService();
        var applications = new AppIndexer(new RecordingNotificationService(), [Common, User], false);
        var target = Path.Combine(_root, "Tool.exe");
        File.WriteAllBytes(target, []);
        var first = Path.Combine(Common, "First.lnk");
        var second = Path.Combine(User, "Second.lnk");
        ShellLink.Create(first, target, null, _root, "--first").Dispose();
        ShellLink.Create(second, target, null, _root, "--second").Dispose();

        await applications.RefreshAsync(index.SynchronizeApplicationsAsync, CancellationToken.None);
        var original = index.GetEntriesSnapshot().Single().Value;
        Assert.AreEqual(first, original.LaunchPath);
        Assert.AreEqual("--first", original.Arguments);
        using (var link = new ShellLink(first))
            link.IconLocation = new IconLocation(target, 2);
        await applications.RefreshAsync(index.SynchronizeApplicationsAsync, CancellationToken.None);
        Assert.IsTrue(index.TryGetValue(original.OnlyKey, out var updated));
        Assert.AreEqual(new IconLocation(target, 2).ToString(), updated.IconPath);
        File.Delete(first);
        await applications.RefreshAsync(index.SynchronizeApplicationsAsync, CancellationToken.None);
        Assert.IsTrue(index.TryGetValue(original.OnlyKey, out var promoted));
        Assert.AreEqual(second, promoted.LaunchPath);
        Assert.AreEqual("--second", promoted.Arguments);
    }

    [TestMethod]
    public void StartMenu_IncrementalUpdates_ResolveOnlyReportedPathsAndKeepLockedShortcuts()
    {
        var menu = new StartMenu(Common);
        var first = Path.Combine(Common, "First.url");
        var second = Path.Combine(Common, "Second.url");
        const string shared = "https://example.invalid/shared";
        const string changed = "https://example.invalid/changed";
        WriteUrl(first, shared);
        WriteUrl(second, shared);
        menu.Refresh(null, [], CancellationToken.None);
        Assert.AreEqual(2, menu.Entries.Count());

        WriteUrl(first, changed);
        WriteUrl(second, "https://example.invalid/unreported");
        menu.Refresh([first, first], [], CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { changed, shared }, menu.Entries.Select(entry => entry.OnlyKey).ToArray());
        using (File.Open(second, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            menu.Refresh(null, [], CancellationToken.None);
            Assert.IsTrue(menu.Entries.Any(entry => entry.OnlyKey == shared));
        }

        var renamed = Path.Combine(Common, "Renamed.url");
        File.Move(first, renamed);
        File.Delete(second);
        menu.Refresh([first, renamed, second], [], CancellationToken.None);
        var result = menu.Entries.Single();
        Assert.AreEqual(changed, result.OnlyKey);
        Assert.AreEqual("Renamed", result.DisplayName);
    }

    [TestMethod]
    public void StartMenu_DirectoryMoves_ReconcileNestedEntriesAndSkipUnrelatedFiles()
    {
        var menu = new StartMenu(Common);
        var outside = Directory.CreateDirectory(Path.Combine(_root, "Staged")).FullName;
        File.WriteAllText(Path.Combine(outside, "Nested.appref-ms"), "application");
        File.WriteAllText(Path.Combine(outside, "Readme.txt"), "text");
        var inside = Path.Combine(Common, "Tools");
        Directory.Move(outside, inside);
        menu.Refresh([inside], [], CancellationToken.None);
        Assert.AreEqual(Path.Combine(inside, "Nested.appref-ms"), menu.Entries.Single().OnlyKey);
        Directory.Move(inside, outside);
        menu.Refresh([inside], [], CancellationToken.None);
        Assert.IsFalse(menu.Entries.Any());
    }

    [TestMethod]
    public async Task WatchAsync_ChangedAndReplacedRoots_TracksBothMenusAndDrainsOnCancellation()
    {
        using var index = new IndexService();
        using var stop = new CancellationTokenSource();
        Directory.Delete(User);
        var applications = new AppIndexer(new RecordingNotificationService(), [Common, User], false);
        var watching = applications.WatchAsync(index.SynchronizeApplicationsAsync, stop.Token);
        var link = Path.Combine(Common, "Tool.url");
        var renamed = Path.Combine(Common, "Renamed.url");
        var userApp = Path.Combine(User, "Other.appref-ms");
        const string before = "https://example.invalid/before";
        const string after = "https://example.invalid/after";
        try
        {
            await applications.RefreshAsync(index.SynchronizeApplicationsAsync, stop.Token);
            WriteUrl(link, before);
            await UntilAsync(() => index.TryGetValue(before, out _));
            WriteUrl(link, after);
            File.Move(link, renamed);
            Directory.CreateDirectory(User);
            File.WriteAllText(userApp, "application");
            await UntilAsync(() => !index.TryGetValue(before, out _) && index.TryGetValue(after, out var item)
                && item.DisplayName == "Renamed" && index.TryGetValue(userApp, out _));
            File.Delete(renamed);
            File.Delete(userApp);
            await UntilAsync(() => !index.TryGetValue(after, out _) && !index.TryGetValue(userApp, out _));
            WriteUrl(link, before);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => watching.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.IsFalse(index.TryGetValue(before, out _));
        await Assert.ThrowsAsync<OperationCanceledException>(() => applications.RefreshAsync(index.SynchronizeApplicationsAsync, stop.Token));
        Assert.IsFalse(index.TryGetValue(before, out _));
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(50, timeout.Token);
    }

    private static void WriteUrl(string path, string url) =>
        File.WriteAllText(path, $"[InternetShortcut]\r\nURL={url}\r\nIconFile=test.ico\r\n");
}
