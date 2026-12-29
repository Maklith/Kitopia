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
    private int _reloading;
    private CancellationTokenSource? _backgroundIndexingCancellation;
    private Task? _backgroundIndexingTask;
    private bool _backgroundIndexingRequested;

    public IndexMaintenanceService(IIndexService index, IConfigService config, IApplicationIndexer? applications = null,
        IEverythingService? everything = null, IDesktopLifetime? lifetime = null)
    {
        _stopping = lifetime?.Stopping ?? default;
        _index = index;
        _applications = applications;
        _config = config;
        _everything = everything;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // Keep first-use search responsive: applications and pinyin are ready before the
        // potentially long Everything, document, image, and OCR passes are queued.
        if (_applications is not null) await Task.Run(ReloadApplications, cancellationToken);
        await Task.Run(() => RefreshWindowOpenEntries(rebuildPinyin: false), cancellationToken);
        // AppIndexer inserts the application batch through TryAdd, which does not rebuild by
        // itself. Publish that batch before the managed-file and semantic indexing passes begin.
        await _index.RebuildPinyinSearcherAsync(cancellationToken);
        await RefreshManagedFilesAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        QueueBackgroundIndexing();
    }

    public async Task RefreshEverythingFilesAsync(CancellationToken cancellationToken = default)
    {
        await _everythingRefreshGate.WaitAsync(cancellationToken);
        try
        {
            if (!_config.Config.useEverythingForIndexing)
            {
                await SynchronizeEverythingFilesAsync([], cancellationToken);
                return;
            }

            if (_everything is null)
            {
                UpdateDiscoveryStatus("Everything service is unavailable; keeping the previous managed file manifest.");
                return;
            }

            if (!_everything.IsAvailable(cancellationToken))
            {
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
                    () => SynchronizeEverythingFilesAsync(
                        EnumerateFilteredEverythingFiles(_everything, cancellationToken),
                        cancellationToken),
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

    private async Task SynchronizeEverythingFilesAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        if (await _index.SynchronizeFilesAsync(paths, IndexSource.EverythingManaged, cancellationToken))
        {
            await _index.RebuildPinyinSearcherAsync(cancellationToken);
        }
    }

    public async Task RefreshManagedFilesAsync(CancellationToken cancellationToken = default)
    {
        await _managedRefreshGate.WaitAsync(cancellationToken);
        try
        {
            var config = _config.Config;
            var changed = await Task.Run(
                () => _index.SynchronizeFilesAsync(
                    ManagedFileDiscovery.Enumerate(config, cancellationToken),
                    IndexSource.Manual,
                    cancellationToken),
                cancellationToken);
            if (changed)
            {
                await _index.RebuildPinyinSearcherAsync(cancellationToken);
            }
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

    private void ReloadApplications()
    {
        if (Interlocked.Exchange(ref _reloading, 1) != 0)
        {
            return;
        }

        try
        {
            _applications!.Refresh(_index);
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Application index refresh failed.");
        }
        finally
        {
            Volatile.Write(ref _reloading, 0);
        }
    }

    public async Task StopBackgroundIndexingAsync()
    {
        CancellationTokenSource? cancellation;
        Task? task;
        lock (_backgroundIndexingLock)
        {
            cancellation = _backgroundIndexingCancellation;
            task = _backgroundIndexingTask;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The background task finished after its state was read.
        }
        if (task is null)
        {
            return;
        }

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            // The caller deliberately stopped the startup indexing pass.
        }
    }

    public void QueueBackgroundIndexing()
    {
        lock (_backgroundIndexingLock)
        {
            // Shutdown cancels the lifetime before it takes this same gate to drain the active pass.
            if (_stopping.IsCancellationRequested) return;
            if (_backgroundIndexingTask is { IsCompleted: false })
            {
                _backgroundIndexingRequested = true;
                return;
            }

            var cancellation = new CancellationTokenSource();
            _backgroundIndexingCancellation = cancellation;
            _backgroundIndexingTask = Task.Run(() => RunBackgroundIndexingAsync(cancellation));
        }
    }

    private async Task RunBackgroundIndexingAsync(CancellationTokenSource cancellation)
    {
        try
        {
            while (true)
            {
                await RefreshEverythingFilesAsync(cancellation.Token);
                await _index.IndexIncrementalAsync(IndexRebuildScope.Files, cancellation.Token);
                lock (_backgroundIndexingLock)
                {
                    if (!_backgroundIndexingRequested)
                    {
                        _backgroundIndexingCancellation = null;
                        _backgroundIndexingTask = null;
                        break;
                    }
                    _backgroundIndexingRequested = false;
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
                if (ReferenceEquals(_backgroundIndexingCancellation, cancellation))
                {
                    _backgroundIndexingCancellation = null;
                    _backgroundIndexingTask = null;
                    _backgroundIndexingRequested = false;
                }
            }

            cancellation.Dispose();
        }
    }

    private static void UpdateDiscoveryStatus(string message)
    {
        Logger.Information("{Message}", message);
    }

}
