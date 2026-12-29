using System.Reflection;
using System.Threading.Channels;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Data.Sqlite;
using PluginCore.Config;

namespace KitopiaTest.Indexing;

[TestClass]
[DoNotParallelize]
public sealed class ManagedFileMonitorTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("kitopia-file-watch-").FullName;
    private readonly KitopiaConfig _config = new() { useEverythingForIndexing = false, enableSemanticSearch = false };
    private Dictionary<string, ConfigBase> _original = null!;
    private string Watched => Path.Combine(_root, "Watched");

    [TestInitialize]
    public void Initialize()
    {
        _original = ConfigManger.Configs;
        ConfigManger.Configs = new() { ["KitopiaConfig"] = _config };
        _config.transientDirectoryNames.Clear();
        _config.transientDirectoryNames.Add("skip");
        foreach (var path in ManagedFileDiscovery.Roots(_config)) _config.ignoreItems.Add(path);
        _config.managedIndexDirectories.Add(Directory.CreateDirectory(Watched).FullName);
    }

    [TestCleanup]
    public void Cleanup()
    {
        ConfigManger.Configs = _original;
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    [TestMethod]
    public void ClassifyChanges_UsesCurrentRulesAndDoesNotGuessAboutOfflineParents()
    {
        var explicitFile = Path.Combine(_root, "explicit.bin");
        _config.managedIndexFiles.Add(explicitFile);
        var transient = Directory.CreateDirectory(Path.Combine(Watched, "skip")).FullName;
        var ignored = Path.Combine(Watched, "ignored.md");
        _config.ignoreItems.Add(ignored);
        var allowed = Path.Combine(Watched, "allowed.md");
        string[] files = [explicitFile, allowed, ignored, Path.Combine(Watched, "other.bin"),
            Path.Combine(transient, "report.md"), Path.Combine(_root, "unrelated.md")];
        foreach (var file in files) File.WriteAllText(file, "fixture");
        var removed = Path.Combine(Watched, "removed.md");
        var changes = ManagedFileDiscovery.ClassifyChanges(_config,
            [.. files, removed, Path.Combine(Watched, "offline", "report.md")], CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { allowed, explicitFile }, changes.Upserts);
        CollectionAssert.AreEquivalent(new[] { removed }, changes.Deleted);
        CollectionAssert.AreEquivalent(changes.Upserts, ManagedFileDiscovery.Enumerate(_config, CancellationToken.None).ToList());
        _config.managedIndexDirectories.Clear();
        Assert.IsEmpty(ManagedFileDiscovery.ClassifyChanges(_config, [allowed], CancellationToken.None).Upserts);
    }

    [TestMethod]
    public void ClassifyChanges_LinkReplacementRevokesAutomaticButNotExplicitMembership()
    {
        var target = Path.Combine(_root, "outside.md");
        File.WriteAllText(target, "outside");
        var link = Path.Combine(Watched, "report.md");
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Inconclusive($"Symbolic links unavailable: {error.Message}");
        }
        var changes = ManagedFileDiscovery.ClassifyChanges(_config, [link], CancellationToken.None);
        CollectionAssert.AreEqual(new[] { link }, changes.Excluded);
        Assert.IsEmpty(changes.Upserts);
        Assert.IsEmpty(changes.Deleted);
        _config.managedIndexFiles.Add(link);
        var explicitChanges = ManagedFileDiscovery.ClassifyChanges(_config, [link], CancellationToken.None);
        CollectionAssert.AreEqual(new[] { link }, explicitChanges.Upserts);
        Assert.IsEmpty(explicitChanges.Excluded);
    }

    [TestMethod]
    public async Task Monitor_RenameSettlesTogetherAndDirectoryMovesRequestReconciliation()
    {
        var original = Path.Combine(Watched, "source.md");
        var moved = Path.Combine(Watched, "moved.md");
        File.WriteAllText(original, "content");
        var batches = Channel.CreateUnbounded<(IReadOnlyCollection<string> Paths, bool Rescan)>();
        using var monitor = new ManagedFileMonitor();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        monitor.UpdateRoots(_config);
        var task = monitor.WatchAsync((paths, rescan) => batches.Writer.TryWrite((paths, rescan is not null)), cancellation.Token);
        try
        {
            File.Move(original, moved);
            var rename = await batches.Reader.ReadAsync(cancellation.Token);
            Assert.IsFalse(rename.Rescan);
            CollectionAssert.AreEquivalent(new[] { original, moved }, rename.Paths.ToArray());
            var incoming = Directory.CreateDirectory(Path.Combine(_root, "incoming"));
            File.WriteAllText(Path.Combine(incoming.FullName, "nested.md"), "nested");
            var timestamp = File.GetLastWriteTimeUtc(moved);
            File.WriteAllText(moved, "changed");
            File.SetLastWriteTimeUtc(moved, timestamp);
            incoming.MoveTo(Path.Combine(Watched, "incoming"));
            var calibrated = false;
            var changed = false;
            while (!calibrated || !changed)
            {
                var batch = await batches.Reader.ReadAsync(cancellation.Token);
                calibrated |= batch.Rescan;
                changed |= batch.Paths.Contains(moved);
            }
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [TestMethod]
    public async Task Maintenance_ReopenedFileDefersPreviouslyQueuedStableChangeUntilNextReadySignal()
    {
        var path = Path.Combine(Watched, "reopened.md");
        var store = new IndexVectorStore(Path.Combine(_root, "index.db"));
        using var index = new IndexService();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(IndexService).GetField("_store", flags)!.SetValue(index, store);
        var maintenance = new IndexMaintenanceService(index, new Host(_config, CancellationToken.None));
        var type = typeof(IndexMaintenanceService);
        var queue = type.GetMethod("QueueFileChanges", flags)!
            .CreateDelegate<Action<IReadOnlyCollection<string>, HashSet<string>?>>(maintenance);
        var gate = type.GetField("_backgroundIndexingLock", flags)!.GetValue(maintenance)!;
        var worker = type.GetField("_backgroundIndexingTask", flags)!;
        File.WriteAllText(path, "first");
        Task pass;
        using (var writer = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            // The worker cannot take the old hint until both notifications have been queued.
            lock (gate)
            {
                queue([path], null);
                writer.WriteByte(42);
                writer.Flush();
                queue([], new HashSet<string>(IndexService.EntryKeyComparer) { path });
                pass = (Task)worker.GetValue(maintenance)!;
            }
            await pass.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(store.ContainsManagedFilePath(path));
        }
        lock (gate)
        {
            queue([path], null);
            pass = (Task)worker.GetValue(maintenance)!;
        }
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(store.ContainsManagedFilePath(path));
    }

    [TestMethod]
    public async Task Maintenance_StableFilesAndExplicitPathsUpdateWithoutRestartAndStopDrainsSubscriptions()
    {
        using var stopping = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var explicitFile = Path.Combine(_root, "explicit.bin");
        _config.managedIndexFiles.Add(explicitFile);
        var store = new IndexVectorStore(Path.Combine(_root, "index.db"));
        using var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        var host = new Host(_config, stopping.Token);
        var service = new IndexMaintenanceService(index, host, host, lifetime: host);
        try
        {
            await service.InitializeAsync(timeout.Token);
            await service.InitializeAsync(timeout.Token);
            Assert.AreEqual(1, host.Refreshes);
            await service.StopBackgroundIndexingAsync();
            Assert.IsFalse(host.Stopped);
            var path = Path.Combine(Watched, "live.md");
            using (var stream = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                stream.WriteByte(42);
                stream.Flush();
                var staged = Directory.CreateDirectory(Path.Combine(_root, "staged"));
                File.WriteAllText(Path.Combine(staged.FullName, "probe.md"), "probe");
                var incoming = Path.Combine(Watched, "incoming");
                staged.MoveTo(incoming);
                await File.WriteAllTextAsync(explicitFile, "external", timeout.Token);
                await UntilAsync(() => store.ContainsManagedFilePath(Path.Combine(incoming, "probe.md")));
                await UntilAsync(() => store.ContainsManagedFilePath(explicitFile));
                Assert.IsFalse(store.ContainsManagedFilePath(path));
                stream.WriteByte(43);
            }
            await UntilAsync(() => store.ContainsManagedFilePath(path));
            Assert.AreEqual(path, index.SearchPinyin("live", 10, timeout.Token).Single().Source.OnlyKey);
            File.Delete(path);
            await UntilAsync(() => !store.ContainsManagedFilePath(path));
            Assert.IsTrue(store.ContainsManagedFilePath(explicitFile));
            await service.RefreshApplicationsAsync(timeout.Token);
            Assert.AreEqual(2, host.Refreshes);
        }
        finally
        {
            stopping.Cancel();
            await service.StopBackgroundIndexingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsTrue(host.Stopped);
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.RefreshApplicationsAsync());

        async Task UntilAsync(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(100, timeout.Token);
        }
    }

    private sealed class Host(KitopiaConfig config, CancellationToken stopping) : IConfigService, IDesktopLifetime, IApplicationIndexer
    {
        public int Refreshes { get; private set; }
        public bool Stopped { get; private set; }
        public CancellationToken Stopping => stopping;
        public KitopiaConfig Config => config;
        public Task ExitAsync(int exitCode = 0) => throw new NotSupportedException();
        public Task RestartAsync() => throw new NotSupportedException();
        public Task RefreshAsync(Func<IEnumerable<SearchEntry>, CancellationToken, Task> publish, CancellationToken cancellationToken)
        {
            Refreshes++;
            return Task.CompletedTask;
        }
        public async Task WatchAsync(Func<IEnumerable<SearchEntry>, CancellationToken, Task> publish, CancellationToken cancellationToken)
        {
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { Stopped = true; }
        }
    }
}
