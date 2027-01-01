using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore;
using PluginCore.SearchWindow.InputDataAnalyzer;
using Serilog;

namespace Kitopia.Desktop.Features.Indexing;

/// <summary>
/// Refreshes application and plug-in supplied entries without giving an index to a UI view model.
/// </summary>
public sealed class IndexMaintenanceService : IIndexMaintenanceService
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<IndexMaintenanceService>();
    private readonly IConfigService _config;
    private readonly IEverythingService? _everything;
    private readonly CancellationToken _stopping;
    private readonly IIndexService _index;
    private readonly IApplicationIndexer? _applications;
    private readonly Dictionary<object, List<string>> _analyzerIndexedKeys = new();
    private readonly SemaphoreSlim _everythingRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _managedRefreshGate = new(1, 1);
    private readonly object _backgroundIndexingLock = new();
    private readonly ManagedFileMonitor? _files;
    private Task _applicationWatcher = Task.CompletedTask;
    private Task _fileWatcher = Task.CompletedTask;
    private Task? _initialization;
    private Task? _applicationRefresh;
    private CancellationTokenSource? _backgroundIndexingCancellation;
    private Task? _backgroundIndexingTask;
    private bool _backgroundIndexingRequested;
    private HashSet<string>? _rescanHints;
    private readonly HashSet<string> _changedApplications = new(IndexService.EntryKeyComparer);
    private readonly HashSet<string> _changedPaths = new(IndexService.EntryKeyComparer);

    public IndexMaintenanceService(IIndexService index, IConfigService config, IApplicationIndexer? applications = null,
        IEverythingService? everything = null, IDesktopLifetime? lifetime = null)
    {
        _stopping = lifetime?.Stopping ?? default;
        _index = index;
        _applications = applications;
        _config = config;
        _everything = everything;
        if (_stopping.CanBeCanceled) _files = new ManagedFileMonitor();
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_backgroundIndexingLock)
        {
            _stopping.ThrowIfCancellationRequested();
            return _initialization ??= Task.Run(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
                var token = linked.Token;
                token.ThrowIfCancellationRequested();
                if (_applications is not null)
                {
                    if (_stopping.CanBeCanceled) _applicationWatcher = _applications.WatchAsync(PublishApplicationsAsync, _stopping);
                    try { await RefreshApplicationsAsync(token); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        Logger.Warning(error, "Application index refresh failed.");
                    }
                }
                RefreshWindowOpenEntries(rebuildPinyin: false);
                // Share the last committed manifest load with early searches, before discovery runs.
                await Task.WhenAll(_index.RebuildPinyinSearcherAsync(token), _index.WarmManagedFilesAsync(token));
                if (_files is not null) _fileWatcher = _files.WatchAsync(QueueFileChanges, _stopping);
                await RefreshManagedFilesAsync(token);
                token.ThrowIfCancellationRequested();
                QueueBackgroundIndexing();
            }, cancellationToken);
        }
    }

    public bool CanRefreshApplications => _applications is not null;

    public Task RefreshApplicationsAsync(CancellationToken cancellationToken = default)
    {
        if (_applications is null) throw new NotSupportedException();
        lock (_backgroundIndexingLock)
        {
            _stopping.ThrowIfCancellationRequested();
            if (_applicationRefresh is { IsCompleted: false }) return _applicationRefresh.WaitAsync(cancellationToken);
            return _applicationRefresh = Task.Run(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
                await _applications.RefreshAsync(PublishApplicationsAsync, linked.Token);
            }, cancellationToken);
        }
    }

    private async Task PublishApplicationsAsync(IEnumerable<SearchEntry> entries, CancellationToken token)
    {
        var keys = await _index.SynchronizeApplicationsAsync(entries, token);
        if (keys.Count == 0 || !_config.Config.enableSemanticSearch) return;
        lock (_backgroundIndexingLock)
        {
            // Startup schedules an incremental pass over all entries after discovery.
            if (_stopping.IsCancellationRequested || _initialization is { IsCompleted: false }) return;
            _changedApplications.UnionWith(keys);
            if (_backgroundIndexingTask is null) StartWorker();
        }
    }

    public Task RefreshEverythingFilesAsync(CancellationToken cancellationToken = default) =>
        RefreshEverythingFilesAsync(true, cancellationToken);

    private async Task RefreshEverythingFilesAsync(bool allowStart, CancellationToken cancellationToken)
    {
        await _everythingRefreshGate.WaitAsync(cancellationToken);
        try
        {
            if (!_config.Config.useEverythingForIndexing)
            {
                await _index.SynchronizeFilesAsync([], IndexSource.EverythingManaged, cancellationToken);
                return;
            }

            if (_everything is null)
            {
                UpdateDiscoveryStatus("Everything service is unavailable; keeping the previous managed file manifest.");
                return;
            }

            if (!_everything.IsAvailable(cancellationToken))
            {
                // Periodic reconciliation must not launch another program or repeatedly request consent.
                if (!allowStart) return;
                if (_config.Config.autoStartEverything) _everything.AutoStart(_index);
                for (var attempt = 0; attempt < 12 && !_everything.IsAvailable(cancellationToken); attempt++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                }

                if (!_everything.IsAvailable(cancellationToken))
                {
                    UpdateDiscoveryStatus("Everything is not running; managed file discovery is waiting for it to start.");
                    return;
                }
            }

            try
            {
                await Task.Run(
                    () => _index.SynchronizeFilesAsync(EnumerateFilteredEverythingFiles(_everything, cancellationToken),
                        IndexSource.EverythingManaged, cancellationToken),
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Logger.Warning(exception, "Everything file discovery failed.");
                UpdateDiscoveryStatus(exception.Message);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            _everythingRefreshGate.Release();
        }
    }

    public Task RefreshManagedFilesAsync(CancellationToken cancellationToken = default) =>
        RefreshManagedFilesAsync(null, cancellationToken);

    private async Task RefreshManagedFilesAsync(HashSet<string>? hints, CancellationToken cancellationToken)
    {
        await _managedRefreshGate.WaitAsync(cancellationToken);
        try
        {
            var config = _config.Config;
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_initialization is not null && !_stopping.IsCancellationRequested) _files?.UpdateRoots(config);
                var paths = ManagedFileDiscovery.Enumerate(config, cancellationToken);
                if (hints is { Count: > 0 })
                {
                    var directories = hints.Where(Path.EndsInDirectorySeparator).ToArray();
                    paths = paths.Where(path =>
                    {
                        // Directory moves may not raise child events. Retain busy files' previous membership.
                        if (hints.Contains(path)) return _index.TryGetValue(path, out _);
                        if (!directories.Any(root => IndexService.IsSameOrDescendantPath(path, root))) return true;
                        try
                        {
                            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                            return true;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            hints.Add(path);
                            _files?.Retry(path);
                            return _index.TryGetValue(path, out _);
                        }
                    });
                }
                return _index.SynchronizeFilesAsync(paths, IndexSource.Manual, cancellationToken);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.Warning(exception, "Managed file discovery failed; keeping the previous manifest.");
        }
        finally
        {
            _managedRefreshGate.Release();
        }
    }

    private IEnumerable<string> EnumerateFilteredEverythingFiles(IEverythingService everything, CancellationToken cancellationToken)
    {
        var config = _config.Config;
        var ignoredPaths = IndexService.GetIgnoredPathSnapshot(config);
        foreach (var path in everything.EnumerateIndexedFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (IndexService.ShouldAutomaticallyIndexFile(
                    fullPath,
                    enforceAllowedFileExtensions: false,
                    ignoredPaths: ignoredPaths, config: config))
            {
                yield return fullPath;
            }
        }
    }

    public void AddPluginItems(IEnumerable<SearchViewItem> items)
    {
        var changed = false;
        foreach (var item in items) changed |= _index.TryAdd(ToSearchEntry(item), IndexSource.Plugin);
        if (changed) _index.RebuildPinyinSearcher();
    }

    public void RemovePluginItems(IEnumerable<string> keys)
    {
        var changed = false;
        foreach (var key in keys) changed |= _index.TryRemove(key);
        if (changed) _index.RebuildPinyinSearcher();
    }

    public IReadOnlyList<string> RemoveAnalyzerIndex(object analyzer)
    {
        lock (_analyzerIndexedKeys)
        {
            if (!_analyzerIndexedKeys.Remove(analyzer, out var keys)) return [];
            RemovePluginItems(keys);
            return keys;
        }
    }

    private static SearchEntry ToSearchEntry(SearchViewItem item) => new()
    {
        DisplayName = item.ItemDisplayName,
        OnlyKey = item.OnlyKey,
        FileType = item.FileType,
        IconSymbol = item.IconSymbol,
        Arguments = item.Arguments,
        LaunchPath = item.LaunchPath,
        IconPath = item.IconPath,
        StartDirectory = item.StartDirectory
    };

    public void RefreshWindowOpenEntries() => RefreshWindowOpenEntries(rebuildPinyin: true);

    private void RefreshWindowOpenEntries(bool rebuildPinyin)
    {
        var changed = false;
        lock (_analyzerIndexedKeys)
        {
            foreach (var (_, analyzers) in PluginOverall.SearchWindowInputDataAnalyzers)
            foreach (var analyzerTuple in analyzers)
            {
                if ((analyzerTuple.Item1() & InputDataAnalyzeTimeFlags.WindowOpenUpdateIndex) == 0)
                {
                    continue;
                }

                var entries = new List<SearchEntry>();
                foreach (var item in analyzerTuple.Item2([]))
                {
                    if (string.IsNullOrWhiteSpace(item.OnlyKey) || string.IsNullOrWhiteSpace(item.ItemDisplayName))
                    {
                        continue;
                    }

                    entries.Add(ToSearchEntry(item));
                }

                changed |= SynchronizeAnalyzerEntries(analyzerTuple, entries);
            }
        }

        if (changed && rebuildPinyin)
        {
            _index.RebuildPinyinSearcher();
        }
    }

    private bool SynchronizeAnalyzerEntries(object analyzer, IReadOnlyList<SearchEntry> entries)
    {
        var incoming = entries
            .GroupBy(entry => entry.OnlyKey, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToDictionary(entry => entry.OnlyKey, entry => entry, StringComparer.Ordinal);
        var changed = false;
        if (_analyzerIndexedKeys.TryGetValue(analyzer, out var oldKeys))
        {
            foreach (var key in oldKeys.Where(key => !incoming.ContainsKey(key)))
            {
                changed |= _index.TryRemove(key);
            }
        }

        foreach (var entry in incoming.Values)
        {
            if (_index.TryGetValue(entry.OnlyKey, out var existing)
                && existing.Equals(entry))
            {
                continue;
            }

            changed |= _index.TryAdd(entry, IndexSource.Plugin);
        }

        _analyzerIndexedKeys[analyzer] = incoming.Keys.ToList();
        return changed;
    }

    private async Task ApplyChangesAsync(string[] paths, CancellationToken token)
    {
        await _managedRefreshGate.WaitAsync(token);
        try
        {
            var (upserts, deleted, excluded) = ManagedFileDiscovery.ClassifyChanges(_config.Config, paths, token);
            if (upserts.Count != 0 || deleted.Count != 0 || excluded.Count != 0)
                await _index.ApplyFileChangesAsync(upserts, deleted, token, excluded);
        }
        finally { _managedRefreshGate.Release(); }
    }

    public async Task StopBackgroundIndexingAsync()
    {
        CancellationTokenSource? cancellation;
        Task? task;
        lock (_backgroundIndexingLock)
        {
            cancellation = _backgroundIndexingCancellation;
            task = _backgroundIndexingTask;
            _backgroundIndexingRequested = false;
            _rescanHints = null;
            _changedApplications.Clear();
            _changedPaths.Clear();
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The background task finished after its state was read.
        }
        if (_stopping.IsCancellationRequested)
        {
            // A manual file refresh stops one pass, not the subscriptions. Only shutdown drains them.
            try { await (_initialization ?? Task.CompletedTask); }
            catch (Exception error) { Logger.Debug(error, "Index initialization stopped."); }
            try
            {
                await Task.WhenAll(_applicationWatcher, _fileWatcher, _applicationRefresh ?? Task.CompletedTask,
                    task ?? Task.CompletedTask);
            }
            catch (OperationCanceledException) { }
            finally
            {
                await _managedRefreshGate.WaitAsync();
                try { _files?.Dispose(); }
                finally { _managedRefreshGate.Release(); }
            }
            return;
        }
        if (task is null) return;

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            // The caller deliberately stopped the startup indexing pass.
        }
    }

    public void QueueBackgroundIndexing() => QueueFileChanges([], null);

    private void QueueFileChanges(IReadOnlyCollection<string> paths, HashSet<string>? rescanHints)
    {
        lock (_backgroundIndexingLock)
        {
            if (_stopping.IsCancellationRequested) return;
            if (rescanHints is not null)
            {
                if (_rescanHints is not null) rescanHints.UnionWith(_rescanHints.Where(Path.EndsInDirectorySeparator));
                // A file may have reopened while its earlier ready notification was still queued.
                _changedPaths.ExceptWith(rescanHints);
                _rescanHints = rescanHints;
            }
            foreach (var path in paths)
            {
                _rescanHints?.Remove(path);
                _changedPaths.Remove(path);
                if (_changedPaths.Count < ManagedFileMonitor.Capacity) _changedPaths.Add(path);
                else _rescanHints ??= new HashSet<string>(IndexService.EntryKeyComparer);
            }
            _backgroundIndexingRequested |= paths.Count == 0 || _rescanHints is not null;
            if (_backgroundIndexingTask is null) StartWorker();
        }
    }

    private void StartWorker()
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        _backgroundIndexingCancellation = cancellation;
        _backgroundIndexingTask = Task.Run(() => RunBackgroundIndexingAsync(cancellation));
    }

    private async Task RunBackgroundIndexingAsync(CancellationTokenSource cancellation)
    {
        try
        {
            while (true)
            {
                bool background;
                HashSet<string>? hints;
                string[] paths, applications;
                lock (_backgroundIndexingLock)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (!_backgroundIndexingRequested && _changedPaths.Count == 0 && _changedApplications.Count == 0) break;
                    background = _backgroundIndexingRequested;
                    hints = _rescanHints;
                    paths = _changedPaths.ToArray();
                    applications = _changedApplications.ToArray();
                    _changedPaths.Clear();
                    _changedApplications.Clear();
                    _backgroundIndexingRequested = false;
                    _rescanHints = null;
                }
                if (paths.Length > 0) await ApplyChangesAsync(paths, cancellation.Token);
                if (hints is not null) await RefreshManagedFilesAsync(hints, cancellation.Token);
                if (background)
                {
                    await RefreshEverythingFilesAsync(hints is null, cancellation.Token);
                    await _index.IndexIncrementalAsync(IndexRebuildScope.Files, cancellation.Token, hints);
                }
                else if (applications.Length != 0)
                {
                    await _index.IndexApplicationChangesAsync(applications, cancellation.Token);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Logger.Information("Background file indexing was cancelled.");
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Background document and image indexing failed.");
        }
        finally
        {
            lock (_backgroundIndexingLock)
            {
                _backgroundIndexingCancellation = null;
                _backgroundIndexingTask = null;
                // Preserve changes received while the previous pass was stopping or failing.
                if (!_stopping.IsCancellationRequested && (_backgroundIndexingRequested || _changedPaths.Count > 0 || _changedApplications.Count > 0))
                    StartWorker();
            }

            cancellation.Dispose();
        }
    }

    private static void UpdateDiscoveryStatus(string message)
    {
        Logger.Information("{Message}", message);
    }

}
