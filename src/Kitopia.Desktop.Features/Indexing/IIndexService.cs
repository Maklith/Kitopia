using Kitopia.Desktop.Features.Search;

namespace Kitopia.Desktop.Features.Indexing;

/// <summary>
/// Owns every searchable index. UI surfaces may query it, but do not own an index or an ONNX session.
/// </summary>
public interface ISearchEntryIndex
{
    bool TryAdd(SearchEntry entry);

    bool ContainsKey(string onlyKey);

    IReadOnlyList<KeyValuePair<string, SearchEntry>> GetEntriesSnapshot();
}

public interface IIndexService : ISearchEntryIndex, IIndexQuery
{
    event EventHandler<IndexStatusSnapshot>? StatusChanged;

    IndexStatusSnapshot GetStatus();

    bool TryAdd(SearchEntry entry, IndexSource source = IndexSource.Application);

    bool TryRemove(string onlyKey);

    Task RemoveIgnoredEntriesAsync(CancellationToken cancellationToken = default);


    int RemoveWhere(Func<string, SearchEntry, bool> predicate);

    Task<IReadOnlyList<string>> SynchronizeApplicationsAsync(IEnumerable<SearchEntry> entries, CancellationToken cancellationToken = default);

    Task IndexApplicationChangesAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>
    /// Streams a managed-file discovery pass into the persistent manifest. The enumerable is
    /// consumed once and is never materialized as a complete path list.
    /// </summary>
    Task<bool> SynchronizeFilesAsync(
        IEnumerable<string> paths,
        IndexSource source,
        CancellationToken cancellationToken = default);

    Task ApplyFileChangesAsync(IReadOnlyCollection<string> upserts, IReadOnlyCollection<string> deleted,
        CancellationToken cancellationToken, IReadOnlyCollection<string>? excluded = null);

    Task WarmManagedFilesAsync(CancellationToken cancellationToken);

    void RebuildPinyinSearcher();

    Task RebuildPinyinSearcherAsync(CancellationToken cancellationToken = default);

    Task IndexIncrementalAsync(IndexRebuildScope scope, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? deferredFiles = null);

    Task RebuildAsync(IndexRebuildScope scope, CancellationToken cancellationToken = default);

    Task ResetAsync(CancellationToken cancellationToken = default);

    void PauseIndexing();

    void ResumeIndexing();

    void SetForegroundPause(bool paused);

    void CancelIndexing();
}

/// <summary>Read-only search surface. Resolved from the same process-wide index as maintenance.</summary>
public interface IIndexQuery
{
    bool TryGetValue(string onlyKey, out SearchEntry entry);

    /// <summary>
    /// Ranks indexed names together with query-local candidates. Transient entries are never
    /// registered in the index or persisted; callers retain their execution bindings.
    /// </summary>
    IReadOnlyList<SearchIndexResult> SearchPinyin(
        string query,
        int maximumResults,
        CancellationToken cancellationToken,
        IReadOnlyList<SearchEntry>? transientEntries = null);

    /// <summary>
    /// Adds semantic fallback to lexical matches. Prepared pinyin results must belong to the
    /// same query; passing them reuses the already published application and file matches.
    /// </summary>
    Task<IReadOnlyList<SearchIndexResult>> SearchAsync(
        string query,
        int maximumResults,
        CancellationToken cancellationToken,
        IReadOnlyList<SearchIndexResult>? pinyinResults = null);

}

/// <summary>Optional platform source for applications and shortcuts.</summary>
public interface IApplicationIndexer
{
    Task RefreshAsync(Func<IEnumerable<SearchEntry>, CancellationToken, Task> publish, CancellationToken cancellationToken);

    Task WatchAsync(Func<IEnumerable<SearchEntry>, CancellationToken, Task> publish, CancellationToken cancellationToken);
}

/// <summary>
/// Owns refreshes of index sources. Search UI may request a refresh, but never owns entries or vectors.
/// </summary>
public interface IIndexMaintenanceService
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    bool CanRefreshApplications { get; }

    Task RefreshApplicationsAsync(CancellationToken cancellationToken = default);

    Task RefreshEverythingFilesAsync(CancellationToken cancellationToken = default);

    Task RefreshManagedFilesAsync(CancellationToken cancellationToken = default);

    Task StopBackgroundIndexingAsync();

    void QueueBackgroundIndexing();

    void RefreshWindowOpenEntries();

    void AddPluginItems(IEnumerable<PluginCore.SearchViewItem> items);

    void RemovePluginItems(IEnumerable<string> keys);

    IReadOnlyList<string> RemoveAnalyzerIndex(object analyzer);
}

public enum IndexSource
{
    Application,
    Plugin,
    Manual,
    Document,
    Image,
    EverythingManaged
}

public enum IndexRebuildScope
{
    All,
    Pinyin,
    Documents,
    Images,
    Files
}
