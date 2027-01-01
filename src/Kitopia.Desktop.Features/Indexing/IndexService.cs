using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services;
using Pinyin.NET;
using Serilog;

namespace Kitopia.Desktop.Features.Indexing;

/// <summary>
/// The process-wide owner of lexical, text semantic, and image semantic indexes.
/// It starts from source entries and uses index.db; legacy search-rag.db is intentionally ignored.
/// </summary>
public sealed class IndexService : IIndexService, IDisposable
{
    private const int PinyinResultLimit = 100;
    private const int ParallelManagedSearchThreshold = 1024;
    private const int ImageInferenceBatchSize = 8;
    private const int CjkRangeStart = '\u4E00';
    private const int CjkRangeLength = '\u9FA5' - '\u4E00' + 1;
    private const uint AsciiLettersMask = 0x03FFFFFFu;
    private const uint HasDigitFlag = 1u << 30;
    private const uint ComplexCharsFlag = 1u << 31;
    private static readonly ILogger Logger = LogManager.Logger.ForContext<IndexService>();
    internal static readonly StringComparer EntryKeyComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    // Windows file systems are case-insensitive. Keeping file keys case-sensitive causes
    // Everything to produce a second entry when it changes the casing of a returned path.
    private readonly Dictionary<string, IndexedEntry> _entries = new(EntryKeyComparer);
    private readonly object _entriesLock = new();
    private long _entriesVersion;
    private long _explicitKeysVersion = -1;
    private HashSet<string>? _explicitKeysSnapshot;
    private readonly IndexVectorStore _store = new();
    private static readonly Lazy<PinyinProcessor> ManagedPinyinProcessor = new(() => new PinyinProcessor());
    private static readonly CjkPinyinData?[] CjkPinyinTable = new CjkPinyinData?[CjkRangeLength];
    private static readonly CjkPinyinData EmptyCjkPinyinData = new([], 0, 0);
    private IndexVectorStore? _managedFilesStore;
    private long _managedFilesVersion = -1;
    private CandidateSnapshot? _managedFilesSnapshot;
    private Task<CandidateSnapshot>? _managedFilesLoadTask;
    private IndexVectorStore? _managedFilesLoadStore;
    private long _managedFilesLoadVersion = -1;
    private readonly CancellationTokenSource _disposeCancellation = new();
    private int _disposed;
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    private readonly SemaphoreSlim _pinyinBuildGate = new(1, 1);
    private CandidateSnapshot? _explicitPinyinSnapshot;
    private int _pinyinRebuildVersion;
    private Task? _pinyinRebuild;
    private Task _vectorCleanup = Task.CompletedTask;
    private Task? _statusPublisher;
    private bool _statusDirty;
    internal Task StatusPublication { get { lock (_entriesLock) return _statusPublisher ?? Task.CompletedTask; } }
    private Lazy<EmbeddingGemmaEmbeddingService?>? _embeddingService;
    private IndexStatusSnapshot _status = IndexStatusSnapshot.Empty;
    private readonly object _operationStateLock = new();
    private CancellationTokenSource? _activeOperationCancellation;
    private CancellationTokenSource? _activeStepCancellation;
    private TaskCompletionSource<bool>? _resumeSignal;
    private bool _isPaused;
    private bool _isForegroundPaused;

    public event EventHandler<IndexStatusSnapshot>? StatusChanged;

    bool ISearchEntryIndex.TryAdd(SearchEntry entry) => TryAdd(entry);

    public IndexStatusSnapshot GetStatus() => Volatile.Read(ref _status);

    public void PauseIndexing() => SetPauseState(true, foreground: false);

    public void ResumeIndexing() => SetPauseState(false, foreground: false);

    public void SetForegroundPause(bool paused) => SetPauseState(paused, foreground: true);

    public void CancelIndexing()
    {
        CancellationTokenSource? cancellation;
        lock (_operationStateLock)
        {
            cancellation = _activeOperationCancellation;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The operation completed while the cancellation request was being issued.
        }
        SetPauseState(false, foreground: false);
    }

    private void SetPauseState(bool paused, bool foreground)
    {
        TaskCompletionSource<bool>? resumeSignal = null;
        CancellationTokenSource? stepCancellation = null;
        bool effectivePause;
        lock (_operationStateLock)
        {
            if (foreground)
            {
                if (_isForegroundPaused == paused) return;
                _isForegroundPaused = paused;
            }
            else
            {
                if (_isPaused == paused || (paused && _activeOperationCancellation is null)) return;
                _isPaused = paused;
            }

            effectivePause = _isPaused || _isForegroundPaused;
            if (effectivePause && _resumeSignal is null)
            {
                _resumeSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                stepCancellation = _activeStepCancellation;
            }
            else if (!effectivePause && _resumeSignal is not null)
            {
                resumeSignal = _resumeSignal;
                _resumeSignal = null;
            }
        }

        try { stepCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        resumeSignal?.TrySetResult(true);
        if (paused && !foreground)
            _ = Task.Run(ReleaseIndexingSessionsAsync);
        if (GetStatus().IsRebuilding)
        {
            UpdateStatus(status => status with { IsPaused = effectivePause, UpdatedAt = DateTimeOffset.UtcNow });
        }
    }

    public bool TryAdd(SearchEntry entry, IndexSource source = IndexSource.Application)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.OnlyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.DisplayName);
        if (IsIgnoredPath(entry.OnlyKey))
        {
            return false;
        }

        var changed = false;
        lock (_entriesLock)
        {
            if (_entries.TryGetValue(entry.OnlyKey, out var existing)
                && existing.Entry.Equals(entry)
                && existing.Source == source)
            {
                return false;
            }

            _entries[entry.OnlyKey] = new IndexedEntry(entry, source);
            _entriesVersion++;
            changed = true;
        }

        if (changed)
        {
            PublishStatus();
        }

        return changed;
    }

    public bool TryRemove(string onlyKey)
    {
        IndexedEntry? removedEntry = null;
        lock (_entriesLock)
        {
            if (_entries.Remove(onlyKey, out var existing))
            {
                removedEntry = existing;
                _entriesVersion++;
            }
        }

        if (removedEntry is null) return false;
        DeleteVectorsInBackground([onlyKey]);
        RebuildPinyinSearcher();
        PublishStatus();
        return true;
    }

    public async Task RemoveIgnoredEntriesAsync(CancellationToken cancellationToken = default)
    {
        var ignoredPaths = GetIgnoredPathSnapshot();
        RemoveWhere((path, _) => IsIgnoredPath(path, ignoredPaths));
        if (ignoredPaths.Count == 0)
        {
            return;
        }

        await _rebuildGate.WaitAsync(cancellationToken);
        try
        {
            await _store.RemoveMatchingPathsAsync(
                path => IsIgnoredPath(path, ignoredPaths), cancellationToken);
        }
        finally
        {
            _rebuildGate.Release();
        }

        PublishStatus();
    }

    public bool TryGetValue(string onlyKey, out SearchEntry entry)
    {
        entry = default;
        if (IsIgnoredPath(onlyKey)) return false;
        if (TryGetExplicitEntry(onlyKey, out entry)) return true;
        return TryGetFileFingerprint(onlyKey) is not null && _store.ContainsManagedFilePath(onlyKey)
               && TryCreateFileEntry(onlyKey, out entry);
    }

    private bool TryGetExplicitEntry(string onlyKey, out SearchEntry entry)
    {
        lock (_entriesLock)
        {
            if (_entries.TryGetValue(onlyKey, out var indexed))
            {
                entry = indexed.Entry;
                return true;
            }
        }
        entry = default;
        return false;
    }

    public bool ContainsKey(string onlyKey)
    {
        if (IsIgnoredPath(onlyKey))
        {
            return false;
        }

        lock (_entriesLock)
        {
            return _entries.ContainsKey(onlyKey);
        }
    }

    public int RemoveWhere(Func<string, SearchEntry, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        List<string> keys;
        lock (_entriesLock)
        {
            keys = _entries
                .Where(pair => predicate(pair.Key, pair.Value.Entry))
                .Select(pair => pair.Key)
                .ToList();
        }

        if (keys.Count == 0) return 0;
        lock (_entriesLock)
        {
            foreach (var key in keys)
            {
                if (_entries.Remove(key))
                {
                    _entriesVersion++;
                }
            }
        }

        DeleteVectorsInBackground(keys);
        RebuildPinyinSearcher();
        PublishStatus();

        return keys.Count;
    }

    public async Task<IReadOnlyList<string>> SynchronizeApplicationsAsync(IEnumerable<SearchEntry> entries,
        CancellationToken cancellationToken = default)
    {
        // Never change the entry generation between a rebuild's snapshot and its atomic publication.
        await _rebuildGate.WaitAsync(cancellationToken);
        try { return PublishApplications(entries); }
        finally { _rebuildGate.Release(); }
    }

    private List<string> PublishApplications(IEnumerable<SearchEntry> entries)
    {
        var semanticChanges = new List<string>();
        var ignoredPaths = GetIgnoredPathSnapshot();
        var incomingByKey = new Dictionary<string, SearchEntry>(EntryKeyComparer);
        foreach (var entry in entries)
        {
            if (IsIgnoredPath(entry.OnlyKey, ignoredPaths))
            {
                continue;
            }

            incomingByKey[entry.OnlyKey] = entry;
        }

        List<string> removed;
        var changed = false;
        lock (_entriesLock)
        {
            removed = _entries.Where(pair => pair.Value.Source == IndexSource.Application && !incomingByKey.ContainsKey(pair.Key))
                .Select(pair => pair.Key)
                .ToList();
            foreach (var key in removed)
            {
                _entries.Remove(key);
                changed = true;
            }

            foreach (var (key, entry) in incomingByKey)
            {
                // An application refresh does not own plugin or explicitly registered file keys.
                if (_entries.TryGetValue(key, out var existing)
                    && (existing.Source != IndexSource.Application || existing.Entry.Equals(entry)))
                {
                    continue;
                }

                if (existing is null || CreateTextContent(existing.Entry) != CreateTextContent(entry))
                    semanticChanges.Add(key);
                _entries[key] = new IndexedEntry(entry, IndexSource.Application);
                changed = true;
            }

            if (changed)
            {
                _entriesVersion++;
            }
        }

        if (removed.Count > 0)
        {
            DeleteVectorsInBackground(removed);
        }

        if (changed)
        {
            RebuildPinyinSearcher();
            PublishStatus();
        }
        return semanticChanges;
    }

    public async Task<bool> SynchronizeFilesAsync(
        IEnumerable<string> paths,
        IndexSource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        // Reconciliation is another manifest publisher, just like a settled watcher batch.
        bool changed;
        await _rebuildGate.WaitAsync(cancellationToken);
        try
        {
            var ignoredPaths = GetIgnoredPathSnapshot();
            HashSet<string> protectedKeys;
            lock (_entriesLock)
            {
                protectedKeys = _entries.Keys
                    .Where(path => !IsIgnoredPath(path, ignoredPaths))
                    .ToHashSet(EntryKeyComparer);
            }

            changed = await _store.SynchronizeFileSourceAsync(
                source,
                paths.Where(path => !IsIgnoredPath(path, ignoredPaths)),
                protectedKeys,
                cancellationToken);
        }
        finally { _rebuildGate.Release(); }
        if (changed)
        {
            PublishStatus();
        }

        await WarmManagedFilesAsync(cancellationToken);

        return changed;
    }

    public async Task ApplyFileChangesAsync(IReadOnlyCollection<string> upserts, IReadOnlyCollection<string> deleted,
        CancellationToken cancellationToken, IReadOnlyCollection<string>? excluded = null)
    {
        var removed = new HashSet<string>(EntryKeyComparer);
        // Defer manifest changes while a manual rebuild is staging its replacement generation.
        await _rebuildGate.WaitAsync(cancellationToken);
        try
        {
            var version = _store.ManagedFileSourceVersion;
            if (await _store.ApplyFileChangesAsync(upserts, deleted, cancellationToken, removed, excluded))
            {
                UpdateManagedSnapshot(version, upserts, removed);
                PublishStatus();
            }
        }
        finally { _rebuildGate.Release(); }

        try
        {
            if (upserts.Count > 0 && ConfigManger.Config?.enableSemanticSearch == true)
                await RunIndexingAsync(IndexRebuildScope.Files, false, cancellationToken, upserts);
        }
        finally
        {
            // A rename can reuse the old chunks by hash. Retire them only after the new path was processed.
            if (removed.Count > 0) DeleteVectorsInBackground(removed);
        }
    }

    private void UpdateManagedSnapshot(long previousVersion, IReadOnlyCollection<string> upserts,
        HashSet<string> removed)
    {
        CandidateSnapshot current;
        var version = previousVersion + 1;
        lock (_entriesLock)
        {
            // A concurrent full scan owns publication if it advanced the manifest as well.
            if (_managedFilesSnapshot is null || !ReferenceEquals(_managedFilesStore, _store) ||
                _managedFilesVersion != previousVersion || _store.ManagedFileSourceVersion != version) return;
            current = _managedFilesSnapshot;
        }

        var additions = upserts.ToHashSet(EntryKeyComparer);
        bool Touched(string path) => removed.Contains(path) || additions.Contains(path);
        var count = current.Count - current.Paths.Count(Touched) + additions.Count;
        var documents = current.Documents;
        var images = current.Images;
        var candidates = new SearchCandidate[count];
        var paths = new string[count];
        var next = 0;
        for (var i = 0; i < current.Count; i++)
        {
            if (Touched(current.Paths[i]))
            {
                if (IsSupportedDocument(Path.GetExtension(current.Paths[i].AsSpan()))) documents--;
                else if (HasSupportedImageExtension(current.Paths[i])) images--;
                continue;
            }
            paths[next] = current.Paths[i];
            candidates[next++] = current.Candidates[i];
        }
        foreach (var path in additions)
        {
            var name = ManagedFileDisplayName(path);
            if (name.Span.IsWhiteSpace()) return;
            paths[next] = path;
            candidates[next++] = BuildSearchCandidate(name);
            if (IsSupportedDocument(Path.GetExtension(path.AsSpan()))) documents++;
            else if (HasSupportedImageExtension(path)) images++;
        }
        lock (_entriesLock)
        {
            if (_store.ManagedFileSourceVersion != version) return;
            _managedFilesSnapshot = new CandidateSnapshot(candidates, paths, documents: documents, images: images);
            _managedFilesVersion = version;
        }
    }

    public void RebuildPinyinSearcher()
    {
        lock (_entriesLock)
        {
            if (_disposed != 0) return;
            Interlocked.Increment(ref _pinyinRebuildVersion);
            if (_pinyinRebuild is { IsCompleted: false }) return;
            var token = _disposeCancellation.Token;
            _pinyinRebuild = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var targetVersion = Volatile.Read(ref _pinyinRebuildVersion);
                        await BuildPinyinSearcherAsync(targetVersion, token);
                        lock (_entriesLock)
                        {
                            if (_pinyinRebuildVersion != targetVersion) continue;
                            _pinyinRebuild = null;
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) { Logger.Warning(error, "Pinyin index rebuild failed."); }
            });
        }
    }

    public Task RebuildPinyinSearcherAsync(CancellationToken cancellationToken = default)
    {
        var version = Interlocked.Increment(ref _pinyinRebuildVersion);
        return BuildPinyinSearcherAsync(version, cancellationToken);
    }

    private async Task BuildPinyinSearcherAsync(int version, CancellationToken cancellationToken)
    {
        await _pinyinBuildGate.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Managed files are loaded separately from index.db so frequent application/window
                // refreshes do not rescan or duplicate managed file metadata.
                SearchEntry[] explicitEntries;
                lock (_entriesLock)
                {
                    explicitEntries = new SearchEntry[_entries.Count];
                    var next = 0;
                    foreach (var indexed in _entries.Values)
                    {
                        explicitEntries[next++] = indexed.Entry;
                    }
                }

                var candidates = new SearchCandidate[explicitEntries.Length];
                var paths = new string[explicitEntries.Length];
                for (var index = 0; index < explicitEntries.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ref readonly var entry = ref explicitEntries[index];
                    candidates[index] = BuildSearchCandidate(entry.DisplayName.AsMemory());
                    paths[index] = entry.OnlyKey;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _pinyinRebuildVersion) == version)
                {
                    Volatile.Write(
                        ref _explicitPinyinSnapshot,
                        new CandidateSnapshot(candidates, paths, explicitEntries));
                }
            }, cancellationToken);
        }
        finally
        {
            _pinyinBuildGate.Release();
        }
    }

    public IReadOnlyList<KeyValuePair<string, SearchEntry>> GetEntriesSnapshot()
    {
        var ignoredPaths = GetIgnoredPathSnapshot();
        lock (_entriesLock)
        {
            return _entries
                .Where(pair => !IsIgnoredPath(pair.Key, ignoredPaths))
                .Select(pair => new KeyValuePair<string, SearchEntry>(pair.Key, pair.Value.Entry))
                .ToList();
        }
    }

    public IReadOnlyList<SearchIndexResult> SearchPinyin(
        string query,
        int maximumResults,
        CancellationToken cancellationToken,
        IReadOnlyList<SearchEntry>? transientEntries = null)
    {
        if (string.IsNullOrWhiteSpace(query) || maximumResults <= 0) return [];
        cancellationToken.ThrowIfCancellationRequested();
        return SearchPinyinResults(query, maximumResults, cancellationToken, transientEntries);
    }

    /// <summary>
    /// Matches transient labels with the same pinyin rules used by the persistent search index.
    /// </summary>
    public static bool MatchesPinyinText(string text, string query) =>
        !string.IsNullOrWhiteSpace(query) && MatchesPinyinText(text, CreateQueryContext(query));

    internal static Func<string, bool> CreatePinyinMatcher(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return static _ => false;
        var context = CreateQueryContext(query);
        return text => MatchesPinyinText(text, in context);
    }

    private static bool MatchesPinyinText(string text, in QueryContext queryContext)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var candidate = BuildSearchCandidate(text.AsMemory());
        return MatchesPrefilter(in candidate, in queryContext)
               && TryMatchPinyin(candidate.DisplayName, in queryContext, candidate.HasComplexChars,
                   null, double.NegativeInfinity, out _);
    }

    public async Task<IReadOnlyList<SearchIndexResult>> SearchAsync(
        string query,
        int maximumResults,
        CancellationToken cancellationToken,
        IReadOnlyList<SearchIndexResult>? pinyinResults = null)
    {
        if (string.IsNullOrWhiteSpace(query) || maximumResults <= 0) return [];
        cancellationToken.ThrowIfCancellationRequested();
        pinyinResults ??= SearchPinyinResults(query, PinyinResultLimit, cancellationToken);
        var semanticResults = ConfigManger.Config?.enableSemanticSearch == true &&
                              SearchIndex.ShouldSearchSemantically(query, pinyinResults.Count)
            ? await SearchSemanticAsync(query, maximumResults, cancellationToken)
            : [];
        return MergeSearchResults(pinyinResults, semanticResults, maximumResults, cancellationToken);
    }

    internal IReadOnlyList<SearchIndexResult> MergeSearchResults(
        IReadOnlyList<SearchIndexResult> pinyinResults,
        IReadOnlyList<VectorMatch>[] semanticResults,
        int maximumResults,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A prepared lexical result can predate both this call and an ignore change during inference.
        var ignoredPaths = GetIgnoredPathSnapshot();
        var merged = new Dictionary<string, SearchIndexResult>(EntryKeyComparer);
        for (var index = 0; index < pinyinResults.Count; index++)
        {
            var result = pinyinResults[index];
            if (IsIgnoredPath(result.Source.OnlyKey, ignoredPaths)) continue;
            merged[result.Source.OnlyKey] = result with { Weight = 1d / (60 + index + 1) };
        }

        if (semanticResults.Length != 0)
        {
            var groups = semanticResults.SelectMany(matches => matches.Select((match, rank) => (match, rank)))
                .GroupBy(hit => hit.match.Key, EntryKeyComparer)
                .Where(group => !IsIgnoredPath(group.Key, ignoredPaths)).ToArray();
            var explicitKeys = GetExplicitKeysSnapshot();
            var paths = groups.Select(group => group.Key).Where(key => !explicitKeys.Contains(key)).ToArray();
            var managed = _store.ReadManagedFileMatches(paths, cancellationToken);
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Resolve live entries after the manifest read: a shortcut may have been renamed during the query.
                if (!TryGetExplicitEntry(group.Key, out var entry)
                    && (!managed.Contains(group.Key) || TryGetFileFingerprint(group.Key) is null
                        || !TryCreateFileEntry(group.Key, out entry))) continue;

                var score = -1d;
                int? contentChunkIndex = null;
                string? fingerprint = null;
                foreach (var (match, rank) in group)
                {
                    if (match.EntryFingerprint is not null
                        && match.EntryFingerprint != (fingerprint ??= EntryFingerprint(entry))) continue;
                    var contribution = Math.Max(0d, match.Score) / (60 + rank + 1);
                    if (contribution > score) contentChunkIndex = match.ContentChunkIndex;
                    score = Math.Max(score, contribution);
                }
                if (score < 0) continue;
                merged[group.Key] = merged.TryGetValue(group.Key, out var existing)
                    ? existing with { Weight = existing.Weight + score, SemanticContentChunkIndex = contentChunkIndex }
                    : new SearchIndexResult(entry, score, null, contentChunkIndex);
            }
        }

        return merged.Values.OrderByDescending(result => result.Weight).Take(maximumResults).ToList();
    }

    private IReadOnlyList<SearchIndexResult> SearchPinyinResults(
        string query,
        int maximumResults,
        CancellationToken cancellationToken,
        IReadOnlyList<SearchEntry>? transientEntries = null)
    {
        var ignoredPaths = GetIgnoredPathSnapshot();
        var candidateLimit = maximumResults > int.MaxValue / 4
            ? int.MaxValue
            : maximumResults * 4;
        var queryContext = CreateQueryContext(query);
        // On a complete rank tie the UI reuses the transient item, including its display name.
        var merged = new PriorityQueue<(CandidateSnapshot Snapshot, int CandidateIndex), (MatchPriority Rank, bool Transient)>();
        var explicitKeys = GetExplicitKeysSnapshot();

        if (transientEntries is { Count: > 0 })
        {
            var candidates = new SearchCandidate[transientEntries.Count];
            var paths = new string[transientEntries.Count];
            var entries = new SearchEntry[transientEntries.Count];
            for (var index = 0; index < transientEntries.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = transientEntries[index];
                candidates[index] = BuildSearchCandidate(entry.DisplayName.AsMemory());
                paths[index] = entry.OnlyKey;
                entries[index] = entry;
            }
            SearchCandidates(
                new CandidateSnapshot(candidates, paths, entries),
                queryContext,
                explicitKeys: null,
                [],
                merged,
                candidateLimit,
                double.NegativeInfinity,
                cancellationToken);
        }

        var explicitSnapshot = Volatile.Read(ref _explicitPinyinSnapshot);
        if (explicitSnapshot is { Count: > 0 })
        {
            SearchCandidates(
                explicitSnapshot,
                queryContext,
                explicitKeys,
                ignoredPaths,
                merged,
                candidateLimit,
                double.NegativeInfinity,
                cancellationToken);
        }

        var initialMinWeight = merged.Count >= candidateLimit && merged.TryPeek(out _, out var worstExplicit)
            ? worstExplicit.Rank.Weight
            : double.NegativeInfinity;

        try
        {
            var managedSnapshot = GetManagedFilesSnapshot(cancellationToken);
            if (managedSnapshot.Count > 0)
            {
                SearchCandidates(
                    managedSnapshot,
                    queryContext,
                    explicitKeys,
                    ignoredPaths,
                    merged,
                    candidateLimit,
                    initialMinWeight,
                    cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A temporary database/read failure must not make the interactive search fail. The
            // application/plugin snapshot collected above is still a valid result set.
            Logger.Debug(exception, "Managed-file pinyin search could not read index.db.");
        }

        if (merged.Count == 0)
        {
            return [];
        }

        // The min-heap already orders the matches. Keep only their locations, best first.
        var rankedCount = merged.Count;
        var ranked = new (CandidateSnapshot Snapshot, int CandidateIndex)[rankedCount];
        for (var i = rankedCount - 1; i >= 0; i--) ranked[i] = merged.Dequeue();

        var results = new List<SearchIndexResult>(Math.Min(maximumResults, rankedCount));
        var seenKeys = new HashSet<string>(Math.Min(maximumResults, rankedCount), EntryKeyComparer);
        var checkedUntil = 0;
        for (var i = 0; i < rankedCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ref readonly var match = ref ranked[i];
            if (i >= checkedUntil && match.Snapshot.ExplicitEntries is null)
            {
                // Probe only the next result budget. Never cache existence across queries or
                // touch lower-ranked paths when explicit results already fill the page.
                var batch = Math.Min(Math.Min(maximumResults - results.Count, rankedCount - i), 128);
                checkedUntil = i + batch;
                if (batch >= 16)
                {
                    Parallel.For(i, checkedUntil, new ParallelOptions
                    {
                        CancellationToken = cancellationToken, MaxDegreeOfParallelism = 8
                    }, CheckFile);
                }
                else
                {
                    for (var j = i; j < checkedUntil; j++) CheckFile(j);
                }
            }
            if (match.CandidateIndex < 0) continue;
            var path = match.Snapshot.Paths[match.CandidateIndex];
            SearchEntry entry;
            if (match.Snapshot.ExplicitEntries is { } explicitEntries)
            {
                entry = explicitEntries[match.CandidateIndex];
            }
            else if (!TryCreateFileEntry(path, out entry))
            {
                continue;
            }

            if (!seenKeys.Add(path)) continue;
            var charMatchResults = CreateCharMatches(
                entry.DisplayName,
                in queryContext,
                match.Snapshot.Candidates[match.CandidateIndex].HasComplexChars);
            results.Add(new SearchIndexResult(
                entry,
                1d / (60 + results.Count + 1),
                charMatchResults));
            if (results.Count == maximumResults)
            {
                break;
            }
        }

        return results;

        void CheckFile(int index)
        {
            ref var item = ref ranked[index];
            if (item.Snapshot.ExplicitEntries is null && !File.Exists(item.Snapshot.Paths[item.CandidateIndex]))
                item.CandidateIndex = -1;
        }
    }

    private HashSet<string> GetExplicitKeysSnapshot()
    {
        lock (_entriesLock)
        {
            if (_explicitKeysSnapshot is not null && _explicitKeysVersion == _entriesVersion)
            {
                return _explicitKeysSnapshot;
            }

            var keys = new HashSet<string>(_entries.Keys, EntryKeyComparer);
            _explicitKeysSnapshot = keys;
            _explicitKeysVersion = _entriesVersion;
            return keys;
        }
    }

    private static void SearchCandidates(
        CandidateSnapshot snapshot,
        QueryContext query,
        IReadOnlySet<string>? explicitKeys,
        IReadOnlyList<string> ignoredPaths,
        PriorityQueue<(CandidateSnapshot, int), (MatchPriority, bool)> merged,
        int candidateLimit,
        double initialMinWeight,
        CancellationToken cancellationToken)
    {
        if (snapshot.Count <= ParallelManagedSearchThreshold)
        {
            var localMatches = new PriorityQueue<int, MatchPriority>();
            ScanCandidateRange(
                snapshot,
                0,
                snapshot.Count,
                in query,
                explicitKeys,
                ignoredPaths,
                candidateLimit,
                initialMinWeight,
                localMatches,
                cancellationToken);
            MergeCandidateMatches(snapshot, localMatches, merged, candidateLimit, explicitKeys is null);
            return;
        }

        var partitions = new List<PriorityQueue<int, MatchPriority>>();
        Parallel.ForEach(
            Partitioner.Create(0, snapshot.Count),
            new ParallelOptions { CancellationToken = cancellationToken },
            static () => new PriorityQueue<int, MatchPriority>(),
            (range, _, localMatches) =>
            {
                ScanCandidateRange(
                    snapshot,
                    range.Item1,
                    range.Item2,
                    in query,
                    explicitKeys,
                    ignoredPaths,
                    candidateLimit,
                    initialMinWeight,
                    localMatches,
                    cancellationToken);
                return localMatches;
            },
            localMatches =>
            {
                if (localMatches.Count == 0)
                {
                    return;
                }

                lock (partitions)
                {
                    partitions.Add(localMatches);
                }
            });

        foreach (var partition in partitions)
        {
            MergeCandidateMatches(snapshot, partition, merged, candidateLimit, explicitKeys is null);
        }
    }

    private static void ScanCandidateRange(
        CandidateSnapshot snapshot,
        int startInclusive,
        int endExclusive,
        in QueryContext query,
        IReadOnlySet<string>? explicitKeys,
        IReadOnlyList<string> ignoredPaths,
        int candidateLimit,
        double initialMinWeight,
        PriorityQueue<int, MatchPriority> localMatches,
        CancellationToken cancellationToken)
    {
        var candidates = snapshot.Candidates;
        var paths = snapshot.Paths;
        for (var index = startInclusive; index < endExclusive; index++)
        {
            if (((index - startInclusive) & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            ref readonly var candidate = ref candidates[index];
            if (!MatchesPrefilter(in candidate, in query))
            {
                continue;
            }

            var localMinWeight = localMatches.Count >= candidateLimit && localMatches.TryPeek(out _, out var worstMatch)
                ? worstMatch.Weight
                : double.NegativeInfinity;
            var minWeight = Math.Max(initialMinWeight, localMinWeight);
            if (!TryMatchPinyin(
                    candidate.DisplayName,
                    in query,
                    candidate.HasComplexChars,
                    null,
                    minWeight,
                    out var weight))
            {
                continue;
            }

            var path = paths[index];
            if ((explicitKeys is not null && explicitKeys.Contains(path) != (snapshot.ExplicitEntries is not null))
                || IsIgnoredPath(path, ignoredPaths))
            {
                continue;
            }

            var priority = new MatchPriority(weight, path);
            if (localMatches.Count < candidateLimit)
            {
                // Sparse queries need no large arrays. Dense ones grow directly to the normal budget.
                if (localMatches.Count == 16) localMatches.EnsureCapacity(Math.Min(candidateLimit, PinyinResultLimit * 4));
                localMatches.Enqueue(index, priority);
            }
            else localMatches.EnqueueDequeue(index, priority);
        }
    }

    private static void MergeCandidateMatches(
        CandidateSnapshot snapshot,
        PriorityQueue<int, MatchPriority> partition,
        PriorityQueue<(CandidateSnapshot, int), (MatchPriority, bool)> merged,
        int candidateLimit,
        bool transient)
    {
        merged.EnsureCapacity(merged.Count + Math.Min(candidateLimit - merged.Count, partition.Count));
        foreach (var (index, priority) in partition.UnorderedItems)
        {
            if (merged.Count < candidateLimit) merged.Enqueue((snapshot, index), (priority, transient));
            else merged.EnqueueDequeue((snapshot, index), (priority, transient));
        }
    }

    private bool TryGetOrStartManagedFilesSnapshot(
        out CandidateSnapshot? snapshot,
        out Task<CandidateSnapshot>? loadTask)
    {
        var store = _store;
        var version = store.ManagedFileSourceVersion;
        lock (_entriesLock)
        {
            if (_managedFilesSnapshot is not null
                && ReferenceEquals(_managedFilesStore, store)
                && _managedFilesVersion == version)
            {
                snapshot = _managedFilesSnapshot;
                loadTask = null;
                return true;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                snapshot = null;
                loadTask = null;
                return false;
            }

            snapshot = null;
            loadTask = GetOrStartManagedFilesLoadTaskLocked(store, version);
            return false;
        }
    }

    private Task<CandidateSnapshot> GetOrStartManagedFilesLoadTaskLocked(IndexVectorStore store, long version)
    {
        if (_managedFilesLoadTask is not null
            && ReferenceEquals(_managedFilesLoadStore, store)
            && _managedFilesLoadVersion == version)
        {
            return _managedFilesLoadTask;
        }

        _managedFilesLoadStore = store;
        _managedFilesLoadVersion = version;
        var disposeToken = _disposeCancellation.Token;
        _managedFilesLoadTask = Task.Run(
            () => BuildManagedFilesSnapshot(store, version, disposeToken),
            CancellationToken.None);
        return _managedFilesLoadTask;
    }

    private CandidateSnapshot GetManagedFilesSnapshot(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetOrStartManagedFilesSnapshot(out var snapshot, out var loadTask))
        {
            return snapshot!;
        }

        return loadTask is null
            ? CandidateSnapshot.Empty
            : loadTask.WaitAsync(cancellationToken).GetAwaiter().GetResult();
    }

    public async Task WarmManagedFilesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetOrStartManagedFilesSnapshot(out _, out var loadTask) || loadTask is null)
        {
            return;
        }

        try { await loadTask.WaitAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Logger.Debug(error, "Could not warm managed-file pinyin snapshot.");
        }
    }

    private CandidateSnapshot BuildManagedFilesSnapshot(
        IndexVectorStore store,
        long version,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var paths = store.ReadManagedFilePathsSnapshot(cancellationToken);
            var count = paths.Count;
            if (count == 0)
            {
                lock (_entriesLock)
                {
                    if (ReferenceEquals(_store, store) && store.ManagedFileSourceVersion == version)
                    {
                        _managedFilesStore = store;
                        _managedFilesVersion = version;
                        _managedFilesSnapshot = CandidateSnapshot.Empty;
                    }
                }

                return CandidateSnapshot.Empty;
            }

            var candidates = new SearchCandidate[count];
            var candidatePaths = new string[count];
            if (count >= 16_384)
            {
                Parallel.ForEach(Partitioner.Create(0, count, 2048), new ParallelOptions
                {
                    CancellationToken = cancellationToken, MaxDegreeOfParallelism = 4
                }, range =>
                {
                    for (var i = range.Item1; i < range.Item2; i++)
                        candidates[i] = BuildSearchCandidate(ManagedFileDisplayName(paths[i]));
                });
            }
            var validCount = 0;
            var documents = 0;
            var images = 0;
            for (var index = 0; index < count; index++)
            {
                if ((index & 255) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var path = paths[index];
                var candidate = count >= 16_384 ? candidates[index] : BuildSearchCandidate(ManagedFileDisplayName(path));
                if (!candidate.DisplayName.IsWhiteSpace())
                {
                    candidates[validCount] = candidate;
                    candidatePaths[validCount] = path;
                    if (IsSupportedDocument(Path.GetExtension(path.AsSpan()))) documents++;
                    else if (HasSupportedImageExtension(path)) images++;
                    validCount++;
                }
            }

            if (validCount != count)
            {
                Array.Resize(ref candidates, validCount);
                Array.Resize(ref candidatePaths, validCount);
            }

            var snapshot = validCount == 0
                ? CandidateSnapshot.Empty
                : new CandidateSnapshot(candidates, candidatePaths, documents: documents, images: images);
            lock (_entriesLock)
            {
                if (ReferenceEquals(_store, store) && store.ManagedFileSourceVersion == version)
                {
                    _managedFilesStore = store;
                    _managedFilesVersion = version;
                    _managedFilesSnapshot = snapshot;
                }
            }

            return snapshot;
        }
        finally
        {
            lock (_entriesLock)
            {
                if (ReferenceEquals(_managedFilesLoadStore, store) && _managedFilesLoadVersion == version)
                {
                    _managedFilesLoadTask = null;
                }
            }
        }
    }

    internal readonly record struct PinyinSearchItem<T>(T Source, SearchCandidate Candidate);

    internal static PinyinSearchItem<T>[] CreatePinyinSearchItems<T>(
        IReadOnlyList<T> items,
        Func<T, string> textSelector)
    {
        var searchItems = new PinyinSearchItem<T>[items.Count];
        var count = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var text = textSelector(item);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            searchItems[count++] = new PinyinSearchItem<T>(item, BuildSearchCandidate(text.AsMemory()));
        }

        if (count != searchItems.Length)
        {
            Array.Resize(ref searchItems, count);
        }

        return searchItems;
    }

    internal static List<T> SearchPinyinItems<T>(
        PinyinSearchItem<T>[] items,
        string query)
    {
        if (items.Length == 0 || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var queryContext = CreateQueryContext(query);
        var matches = new List<(T Source, double Weight, int Length)>();
        for (var i = 0; i < items.Length; i++)
        {
            var candidate = items[i].Candidate;
            if (!MatchesPrefilter(in candidate, in queryContext)
                || !TryMatchPinyin(
                    candidate.DisplayName,
                    in queryContext,
                    candidate.HasComplexChars,
                    null,
                    double.NegativeInfinity,
                    out var weight))
            {
                continue;
            }

            matches.Add((items[i].Source, weight, candidate.DisplayName.Length));
        }

        matches.Sort(static (left, right) =>
        {
            var weightComparison = right.Weight.CompareTo(left.Weight);
            return weightComparison != 0
                ? weightComparison
                : left.Length.CompareTo(right.Length);
        });

        var results = new List<T>(matches.Count);
        for (var i = 0; i < matches.Count; i++)
        {
            results.Add(matches[i].Source);
        }

        return results;
    }

    private static SearchCandidate BuildSearchCandidate(ReadOnlyMemory<char> displayName)
    {
        uint letterMask = 0;
        uint startLetterMask = 0;
        foreach (var ch in displayName.Span)
        {
            if (ch is >= 'a' and <= 'z')
            {
                var bit = 1u << (ch - 'a');
                letterMask |= bit;
                startLetterMask |= bit;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                var bit = 1u << (ch - 'A');
                letterMask |= bit;
                startLetterMask |= bit;
            }
            else if (ch is >= '0' and <= '9')
            {
                letterMask |= HasDigitFlag;
            }
            else if (IsChineseChar(ch))
            {
                var pinyin = GetCjkPinyinData(ch);
                letterMask |= ComplexCharsFlag | pinyin.FullMask;
                startLetterMask |= pinyin.FirstMask;
            }
            else if (ch > 127)
            {
                letterMask |= AsciiLettersMask | ComplexCharsFlag;
                startLetterMask |= AsciiLettersMask;
            }
        }

        return new SearchCandidate(displayName, letterMask, startLetterMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CjkPinyinData GetCjkPinyinData(char ch)
    {
        var index = (uint)(ch - CjkRangeStart);
        if (index >= (uint)CjkPinyinTable.Length)
        {
            return EmptyCjkPinyinData;
        }

        var cached = Volatile.Read(ref CjkPinyinTable[index]);
        if (cached is not null)
        {
            return cached;
        }

        var loaded = LoadCjkPinyinData(ch);
        Volatile.Write(ref CjkPinyinTable[index], loaded);
        return loaded;
    }

    private static CjkPinyinData LoadCjkPinyinData(char ch)
    {
        var pinyin = ManagedPinyinProcessor.Value.GetPinyin(ch.ToString());
        if (pinyin.Keys is null || pinyin.Keys.Count == 0)
        {
            return EmptyCjkPinyinData;
        }

        uint fullMask = 0;
        uint firstMask = 0;
        List<string>? syllables = null;
        foreach (var entry in pinyin.Keys)
        {
            foreach (var syllable in entry)
            {
                if (string.IsNullOrEmpty(syllable))
                {
                    continue;
                }

                var hasAsciiPinyin = false;
                var first = syllable[0];
                if (first is >= 'a' and <= 'z')
                {
                    firstMask |= 1u << (first - 'a');
                }
                else if (first is >= 'A' and <= 'Z')
                {
                    firstMask |= 1u << (first - 'A');
                }

                foreach (var letter in syllable)
                {
                    if (letter is >= 'a' and <= 'z')
                    {
                        fullMask |= 1u << (letter - 'a');
                        hasAsciiPinyin = true;
                    }
                    else if (letter is >= 'A' and <= 'Z')
                    {
                        fullMask |= 1u << (letter - 'A');
                        hasAsciiPinyin = true;
                    }
                    else if (letter is >= '0' and <= '9')
                    {
                        fullMask |= HasDigitFlag;
                    }
                }

                if (hasAsciiPinyin)
                {
                    syllables ??= new List<string>(entry.Count);
                    syllables.Add(syllable);
                }
            }
        }

        return syllables is null
            ? EmptyCjkPinyinData
            : new CjkPinyinData(syllables.ToArray(), fullMask, firstMask);
    }

    private static QueryContext CreateQueryContext(string query)
    {
        var keywords = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        uint letterMask = 0;
        uint startMask = 0;
        var hasNonLowerAscii = false;
        var count = keywords.Length;
        var suffixes = count > 1 ? new (int Chars, double Deduction)[count] : [];

        for (var i = 0; i < count; i++)
        {
            var keyword = keywords[i];
            var first = keyword[0];
            if (first is >= 'a' and <= 'z')
            {
                startMask |= 1u << (first - 'a');
            }

            foreach (var ch in keyword)
            {
                if (ch is >= 'a' and <= 'z')
                {
                    letterMask |= 1u << (ch - 'a');
                }
                else
                {
                    hasNonLowerAscii = true;
                    if (ch is >= '0' and <= '9')
                    {
                        letterMask |= HasDigitFlag;
                    }
                    else if (ch > 127)
                    {
                        letterMask |= ComplexCharsFlag;
                    }
                }
            }
        }

        var suffixChars = 0;
        double suffixDeductions = 0;
        for (var i = suffixes.Length - 1; i >= 0; i--)
        {
            var length = keywords[i].Length;
            suffixChars += length;
            suffixDeductions += length * (double)(count - i);
            suffixes[i] = (suffixChars, suffixDeductions);
        }

        var isSingleLowerAsciiChar = count == 1
                                     && keywords[0].Length == 1
                                     && keywords[0][0] is >= 'a' and <= 'z';
        return new QueryContext(
            keywords,
            letterMask,
            startMask,
            hasNonLowerAscii,
            isSingleLowerAsciiChar,
            suffixes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesPrefilter(in SearchCandidate candidate, in QueryContext query)
    {
        if ((candidate.LetterMaskAndFlags & query.LetterMask) != query.LetterMask
            || (candidate.StartLetterMask & query.StartMask) != query.StartMask)
        {
            return false;
        }

        if (!candidate.HasComplexChars)
        {
            return query.IsSingleLowerAsciiChar
                   || MatchesKeywordsInOrderIgnoreCase(candidate.DisplayName, query.Keywords);
        }

        if (!query.HasNonLowerAscii)
        {
            return true;
        }

        var searchIndex = 0;
        foreach (var keyword in query.Keywords)
        {
            foreach (var ch in keyword)
            {
                if (ch is >= 'a' and <= 'z')
                {
                    continue;
                }

                var foundIndex = IndexOfIgnoreCase(candidate.DisplayName, ch, searchIndex);
                if (foundIndex < 0)
                {
                    return false;
                }

                searchIndex = foundIndex + 1;
            }
        }

        return true;
    }

    private static bool[]? CreateCharMatches(string displayName, in QueryContext query, bool hasComplexChars)
    {
        if (displayName.Length == 0 || query.Keywords.Length == 0)
        {
            return null;
        }

        var highlights = new bool[displayName.Length];
        return TryMatchPinyin(displayName, in query, hasComplexChars, highlights, double.NegativeInfinity, out _)
            ? highlights
            : null;
    }

    private static bool TryMatchPinyin(
        ReadOnlySpan<char> text,
        in QueryContext query,
        bool hasComplexChars,
        bool[]? charMatchResults,
        double minWeight,
        out double weight)
    {
        weight = 0;
        var globalCharIndex = 0;
        var keywords = query.Keywords;

        for (var keywordIndex = 0; keywordIndex < keywords.Length; keywordIndex++)
        {
            var keyword = keywords[keywordIndex];
            var remainingKeywords = keywords.Length - keywordIndex;
            var maxStartExclusive = hasComplexChars
                ? text.Length - remainingKeywords + 1
                : text.Length - (keywords.Length == 1 ? keyword.Length : query.Suffixes[keywordIndex].Chars) + 1;
            var remainingDeduction = hasComplexChars
                ? remainingKeywords * (remainingKeywords + 1) * 0.5d
                : keywords.Length == 1 ? keyword.Length : query.Suffixes[keywordIndex].Deduction;
            var deadJumpStart = int.MaxValue;
            var deadJumpEnd = -1;
            var matched = false;
            for (var startPos = globalCharIndex; startPos < maxStartExclusive; startPos++)
            {
                if (minWeight > double.NegativeInfinity
                    && weight + remainingKeywords * (1000d - startPos) - remainingDeduction < minWeight)
                {
                    break;
                }

                if (IsPinyinMatchSequence(
                        text,
                        startPos,
                        keyword,
                        charMatchResults,
                        ref deadJumpStart,
                        ref deadJumpEnd,
                        out var scanEndPos))
                {
                    weight += 1000 - scanEndPos;
                    globalCharIndex = scanEndPos;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                if (charMatchResults is not null)
                {
                    Array.Clear(charMatchResults);
                }

                return false;
            }
        }

        return true;
    }

    private static bool IsPinyinMatchSequence(
        ReadOnlySpan<char> text,
        int startPos,
        string keyword,
        bool[]? charMatchResults,
        ref int deadJumpStart,
        ref int deadJumpEnd,
        out int scanEndPos)
    {
        scanEndPos = startPos;
        var kIdx = 0;
        var sIdx = startPos;
        var gapStart = -1;
        var firstK0Jump = -1;
        var lastK0Pos = -1;

        while (kIdx < keyword.Length && sIdx < text.Length)
        {
            var currentChar = text[sIdx];
            if (IsPinyinSearcherSplitChar(currentChar))
            {
                if (keyword[kIdx] != currentChar)
                {
                    if (gapStart < 0)
                    {
                        gapStart = sIdx;
                    }

                    sIdx++;
                    if (kIdx == 0 && firstK0Jump >= 0)
                    {
                        lastK0Pos = sIdx;
                    }

                    continue;
                }
            }

            if (IsChineseChar(currentChar))
            {
                var bestMatchLen = 0;
                var fullPinyins = GetCjkPinyinData(currentChar).Full;
                if (fullPinyins is { Length: > 0 })
                {
                    for (var i = 0; i < fullPinyins.Length; i++)
                    {
                        var syllable = fullPinyins[i];
                        var len = 0;
                        var maxLen = Math.Min(keyword.Length - kIdx, syllable.Length);
                        while (len < maxLen && keyword[kIdx + len] == syllable[len])
                        {
                            len++;
                        }

                        if (len > bestMatchLen)
                        {
                            bestMatchLen = len;
                        }
                    }
                }

                if (bestMatchLen > 0)
                {
                    MarkMatchedIndex(charMatchResults, ref gapStart, sIdx);
                    kIdx += bestMatchLen;
                    sIdx++;
                    continue;
                }

                // The Han range accepted by IsChineseChar has no case mappings.
                if (currentChar == keyword[kIdx])
                {
                    MarkMatchedIndex(charMatchResults, ref gapStart, sIdx);
                    kIdx++;
                    sIdx++;
                    continue;
                }

                break;
            }

            if (ToLowerAsciiOrInvariant(currentChar) == keyword[kIdx])
            {
                MarkMatchedIndex(charMatchResults, ref gapStart, sIdx);
                kIdx++;
                sIdx++;
                continue;
            }

            var tokenEnd = FindNonCjkTokenEnd(text, sIdx);
            if (tokenEnd <= sIdx)
            {
                break;
            }

            if (kIdx == 0)
            {
                if (tokenEnd >= deadJumpStart && tokenEnd <= deadJumpEnd)
                {
                    lastK0Pos = deadJumpEnd;
                    break;
                }

                if (firstK0Jump < 0)
                {
                    firstK0Jump = tokenEnd;
                }

                lastK0Pos = tokenEnd;
            }

            gapStart = -1;
            sIdx = tokenEnd;
        }

        if (kIdx >= keyword.Length)
        {
            scanEndPos = sIdx;
            return true;
        }

        if (firstK0Jump >= 0)
        {
            deadJumpStart = firstK0Jump;
            deadJumpEnd = lastK0Pos;
        }

        if (charMatchResults is not null && sIdx > startPos)
        {
            Array.Clear(charMatchResults, startPos, sIdx - startPos);
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkMatchedIndex(bool[]? charMatchResults, ref int gapStart, int index)
    {
        if (charMatchResults is not null)
        {
            if (gapStart >= 0)
            {
                for (var gapIndex = gapStart; gapIndex < index; gapIndex++)
                {
                    charMatchResults[gapIndex] = true;
                }
            }

            charMatchResults[index] = true;
        }

        gapStart = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsChineseChar(char ch) => ch is >= '\u4E00' and <= '\u9FA5';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char ToLowerAsciiOrInvariant(char ch) =>
        ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : (ch > 127 ? char.ToLowerInvariant(ch) : ch);

    private static int FindNonCjkTokenEnd(ReadOnlySpan<char> text, int start)
    {
        if (IsPinyinProcessorSplitChar(text[start]))
        {
            return start + 1;
        }

        var end = start + 1;
        while (end < text.Length)
        {
            var ch = text[end];
            if (IsChineseChar(ch) || IsPinyinProcessorSplitChar(ch) || ch is >= 'A' and <= 'Z')
            {
                break;
            }

            end++;
        }

        return end;
    }

    private static bool IsPinyinSearcherSplitChar(char ch) => ch == '`' || IsPinyinProcessorSplitChar(ch);

    private static bool IsPinyinProcessorSplitChar(char ch) => ch switch
    {
        ' ' or '_' or '-' or '.' or ',' or '!' or '@' or '#' or '$' or '%' or '^' or '&' or '*' or '(' or ')' or
        '+' or '=' or '[' or ']' or '{' or '}' or '\\' or '|' or ';' or ':' or '"' or '\'' or '<' or '>' or '?' or
        '/' or '~' => true,
        _ => false
    };

    private static bool MatchesKeywordsInOrderIgnoreCase(ReadOnlySpan<char> displayName, string[] keywords)
    {
        var index = 0;
        foreach (var keyword in keywords)
        {
            foreach (var ch in keyword)
            {
                if (ch > 127)
                {
                    return false;
                }

                var found = IndexOfIgnoreCase(displayName, ch, index);
                if (found < 0)
                {
                    return false;
                }

                index = found + 1;
            }
        }

        return true;
    }

    private static int IndexOfIgnoreCase(ReadOnlySpan<char> text, char lowerChar, int startIndex)
    {
        var upperAscii = lowerChar is >= 'a' and <= 'z' ? (char)(lowerChar - 32) : lowerChar;
        for (var i = startIndex; i < text.Length; i++)
        {
            var current = text[i];
            if (current == lowerChar || current == upperAscii || (current > 127 && char.ToLowerInvariant(current) == lowerChar))
            {
                return i;
            }
        }

        return -1;
    }

    public Task IndexIncrementalAsync(IndexRebuildScope scope, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? deferredFiles = null) =>
        RunIndexingAsync(scope, rebuild: false, cancellationToken, deferredFiles: deferredFiles);

    public Task IndexApplicationChangesAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken) =>
        RunIndexingAsync(IndexRebuildScope.Documents, false, cancellationToken, applicationKeys: keys);

    public Task RebuildAsync(IndexRebuildScope scope, CancellationToken cancellationToken = default) =>
        RunIndexingAsync(scope, rebuild: true, cancellationToken);

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await _rebuildGate.WaitAsync(cancellationToken);
        var operationCancellation = BeginOperation(cancellationToken);
        try
        {
            var operationToken = operationCancellation.Token;
            UpdateStatus(status => status with
            {
                IsRebuilding = true,
                IsPaused = IsPauseRequested,
                UpdatedAt = DateTimeOffset.UtcNow,
                FailedImages = 0,
                ProcessingImages = 0,
                TotalFileItems = 0,
                CompletedFileItems = 0,
                CurrentOperation = "lang.kitopia.clearing_file_index",
                CurrentItem = null,
                LastError = null
            });
            await WaitIfPausedAsync(operationToken);
            await RunPausableStepAsync(_store.ResetAsync, operationToken);
        }
        catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
        {
            Logger.Information("Index reset was cancelled.");
        }
        catch (Exception exception)
        {
            UpdateStatus(status => status with { LastError = exception.Message, UpdatedAt = DateTimeOffset.UtcNow });
            throw;
        }
        finally
        {
            FinishOperation(operationCancellation);
            UpdateStatus(status => status with
            {
                IsRebuilding = false,
                IsPaused = false,
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentOperation = null,
                CurrentItem = null
            });
            _rebuildGate.Release();
            PublishStatus();
        }
    }

    private async Task RunIndexingAsync(
        IndexRebuildScope scope,
        bool rebuild,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? changedPaths = null,
        IReadOnlyCollection<string>? applicationKeys = null,
        IReadOnlySet<string>? deferredFiles = null)
    {
        await _rebuildGate.WaitAsync(cancellationToken);
        var indexDocuments = scope is IndexRebuildScope.All or IndexRebuildScope.Documents or IndexRebuildScope.Files;
        var indexImages = scope is IndexRebuildScope.All or IndexRebuildScope.Images or IndexRebuildScope.Files;
        var operationCancellation = BeginOperation(cancellationToken);
        try
        {
            var operationToken = operationCancellation.Token;
            UpdateStatus(status => status with
            {
                IsRebuilding = true,
                IsPaused = IsPauseRequested,
                UpdatedAt = DateTimeOffset.UtcNow,
                TotalFileItems = 0,
                CompletedFileItems = 0,
                CurrentOperation = rebuild ? "lang.kitopia.preparing_to_rebuild_indexes" : "lang.kitopia.preparing_to_update_indexes",
                CurrentItem = null,
                LastError = null
            });

            if (scope is IndexRebuildScope.All or IndexRebuildScope.Pinyin)
            {
                await WaitIfPausedAsync(operationToken);
                UpdateStatus(status => status with { CurrentOperation = "lang.kitopia.rebuilding_pinyin_index", CurrentItem = null, UpdatedAt = DateTimeOffset.UtcNow });
                await RunPausableStepAsync(RebuildPinyinSearcherAsync, operationToken);
            }

            if (!indexDocuments && !indexImages) return;
            if (ConfigManger.Config?.enableSemanticSearch != true) return;
            if (!await _store.IsVectorAvailableAsync(operationToken))
            {
                UpdateStatus(status => status with { LastError = IndexVectorStore.VectorUnavailableMessage, UpdatedAt = DateTimeOffset.UtcNow });
                return;
            }
            if (!TryGetEmbeddingService(out _))
            {
                UpdateStatus(status => status with { LastError = "lang.kitopia.semantic_model_missing", UpdatedAt = DateTimeOffset.UtcNow });
                return;
            }

            if (applicationKeys is not null)
            {
                var applications = new List<IndexedEntry>(applicationKeys.Count);
                var ignoredPaths = GetIgnoredPathSnapshot();
                foreach (var key in applicationKeys)
                {
                    if (IsIgnoredPath(key, ignoredPaths) || (IsSupportedDocument(Path.GetExtension(key.AsSpan())) &&
                        await _store.ContainsManagedFilePathAsync(key, operationToken))) continue;
                    lock (_entriesLock)
                    {
                        if (_entries.TryGetValue(key, out var item) && item.Source == IndexSource.Application)
                            applications.Add(item);
                    }
                }
                UpdateStatus(status => status with { CurrentOperation = "lang.kitopia.updating_app_and_plugin_text_index", UpdatedAt = DateTimeOffset.UtcNow });
                await IndexGenericTextEntriesAsync(applications, null, operationToken);
                return;
            }

            // Incremental work commits per file. A rebuild publishes all requested channels together.
            var sourceVersion = _store.ManagedFileSourceVersion;
            var entriesVersion = Volatile.Read(ref _entriesVersion);
            var ignored = rebuild ? GetIgnoredPathSnapshot() : null;
            await using var staging = rebuild ? await _store.BeginRebuildAsync(operationToken) : null;
            var (documentPaths, complete) = await IndexFileVectorsAsync(indexDocuments, indexImages, staging, operationToken, changedPaths, deferredFiles);
            if (changedPaths is not null || (rebuild && !complete)) return;
            if (indexDocuments)
            {
                await WaitIfPausedAsync(operationToken);
                UpdateStatus(status => status with { CurrentOperation = "lang.kitopia.updating_app_and_plugin_text_index", CurrentItem = null, UpdatedAt = DateTimeOffset.UtcNow });
                var entries = GetGenericTextEntriesSnapshot(documentPaths);
                if (!await IndexGenericTextEntriesAsync(entries, staging, operationToken)) return;
            }

            if (staging is not null)
            {
                bool CanCommit() => ConfigManger.Config?.enableSemanticSearch == true
                                    && sourceVersion == _store.ManagedFileSourceVersion
                                    && entriesVersion == Volatile.Read(ref _entriesVersion)
                                    && ignored!.SequenceEqual(GetIgnoredPathSnapshot(), EntryKeyComparer);
                await RunPausableStepAsync(token => staging.CommitAsync(scope, CanCommit, token),
                    operationToken, semantic: true);
            }
        }
        catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
        {
            Logger.Information("Index operation {Scope} was cancelled.", scope);
        }
        catch (Exception exception)
        {
            UpdateStatus(status => status with { LastError = exception.Message, UpdatedAt = DateTimeOffset.UtcNow });
            throw;
        }
        finally
        {
            if (indexDocuments || indexImages)
            {
                await ReleaseIndexingSessionsAsync();
            }

            FinishOperation(operationCancellation);
            UpdateStatus(status => status with
            {
                IsRebuilding = false,
                IsPaused = false,
                CurrentOperation = null,
                CurrentItem = null,
                UpdatedAt = DateTimeOffset.UtcNow,
                ProcessingImages = 0
            });
            _rebuildGate.Release();
            PublishStatus();
        }
    }

    private CancellationTokenSource BeginOperation(CancellationToken cancellationToken)
    {
        var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_operationStateLock)
        {
            _activeOperationCancellation = operationCancellation;
        }

        return operationCancellation;
    }

    private void FinishOperation(CancellationTokenSource operationCancellation)
    {
        TaskCompletionSource<bool>? resumeSignal;
        lock (_operationStateLock)
        {
            if (ReferenceEquals(_activeOperationCancellation, operationCancellation))
            {
                _activeOperationCancellation = null;
            }

            _isPaused = false;
            _activeStepCancellation = null;
            resumeSignal = _isForegroundPaused ? null : _resumeSignal;
            if (!_isForegroundPaused) _resumeSignal = null;
        }

        resumeSignal?.TrySetResult(true);
        operationCancellation.Dispose();
    }

    private bool IsPauseRequested
    {
        get
        {
            lock (_operationStateLock) return _isPaused || _isForegroundPaused;
        }
    }

    private async Task WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? resumeTask;
            lock (_operationStateLock)
            {
                if (!_isPaused && !_isForegroundPaused)
                {
                    break;
                }

                resumeTask = _resumeSignal!.Task;
            }

            await resumeTask.WaitAsync(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    internal async Task<bool> RunPausableStepAsync(Func<CancellationToken, Task> step,
        CancellationToken operationToken, bool semantic = false)
    {
        while (true)
        {
            await WaitIfPausedAsync(operationToken);
            using var stepCancellation = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
            bool pauseRequested;
            lock (_operationStateLock)
            {
                _activeStepCancellation = stepCancellation;
                pauseRequested = _isPaused || _isForegroundPaused;
            }

            try
            {
                if (pauseRequested) stepCancellation.Cancel();
                stepCancellation.Token.ThrowIfCancellationRequested();
                // Settings can change while paused. Recheck before every attempt, including destructive rebuild steps.
                if (semantic && ConfigManger.Config?.enableSemanticSearch != true) return false;
                await step(stepCancellation.Token);
                stepCancellation.Token.ThrowIfCancellationRequested();
                return true;
            }
            catch (OperationCanceledException) when (!operationToken.IsCancellationRequested
                                                    && stepCancellation.IsCancellationRequested)
            {
                // The current step is retried after the pause; completed writes are idempotent.
            }
            finally
            {
                lock (_operationStateLock)
                {
                    if (ReferenceEquals(_activeStepCancellation, stepCancellation))
                        _activeStepCancellation = null;
                }
            }
        }
    }

    private async Task<FileIndexState?> PrepareImageIndexAsync(
        string fullPath,
        bool force,
        bool verifyContent,
        CancellationToken cancellationToken,
        (FileIndexState? State, bool HasVector)? lookup = null)
    {
        if (!TryGetEmbeddingService(out var imageEmbeddingService))
        {
            throw new InvalidOperationException("EmbeddingGemma 2 Q4 model files are unavailable.");
        }

        var fingerprint = TryGetFileFingerprint(fullPath)
                          ?? throw new FileNotFoundException("Image file was not found.", fullPath);
        var existing = lookup.HasValue ? lookup.Value.State : force ? null
            : await _store.GetFileStateAsync(fullPath, IndexFileKind.Image, cancellationToken);
        var imageIsCurrent = lookup?.HasVector ?? (existing is not null && await _store.HasImageVectorAsync(
            fullPath, imageEmbeddingService.ModelId, cancellationToken));
        var metadataMatches = !verifyContent && FileStateMatches(existing, fingerprint);
        if (!force && metadataMatches && imageIsCurrent)
        {
            return null;
        }

        var contentHash = metadataMatches
            ? existing!.ContentHash
            : await TryComputeFileContentHashAsync(fullPath, cancellationToken)
              ?? throw new IOException($"Unable to hash image '{fullPath}'.");
        var contentMatches = existing is not null
                             && string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal);
        var state = new FileIndexState(fullPath, IndexFileKind.Image, fingerprint.Length,
            fingerprint.LastWriteUtcTicks, contentHash, false, null);
        if (force || !imageIsCurrent || !contentMatches) return state;

        await _store.UpsertFileStateAsync(state, cancellationToken);
        return null;
    }

    private async Task<HashSet<string>> IndexImageVectorBatchAsync(
        IReadOnlyList<FileIndexState> items,
        IndexVectorStore.Rebuild? staging,
        CancellationToken cancellationToken)
    {
        if (!TryGetEmbeddingService(out var embeddingService))
        {
            throw new InvalidOperationException("EmbeddingGemma 2 Q4 model files are unavailable.");
        }

        Task SaveImageAsync(FileIndexState item, EmbeddingVector vector) => staging is null
            ? _store.UpsertImageAsync(item.Path, item.ImageFingerprint, embeddingService.ModelId, vector, cancellationToken, item)
            : staging.StageAsync(item.Path, embeddingService.ModelId, [vector], null, item, cancellationToken);

        var failed = new HashSet<string>(EntryKeyComparer);
        var pending = new List<FileIndexState>(items.Count);
        foreach (var item in items)
        {
            try
            {
                var copied = staging is null && await _store.TryCopyImageVectorForContentHashAsync(
                    item,
                    embeddingService.ModelId,
                    cancellationToken);
                if (!copied)
                {
                    pending.Add(item);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Logger.Warning(exception, "Failed to reuse image vector for {ImagePath}.", item.Path);
                failed.Add(item.Path);
            }
        }

        if (pending.Count == 0)
        {
            return failed;
        }

        // Equal images in the same batch have no persisted source yet, especially during rebuilds.
        var paths = new List<string>(pending.Count);
        var vectorByHash = new Dictionary<string, int>(pending.Count, StringComparer.Ordinal);
        Dictionary<string, string>? sharedImageHashes = null;
        foreach (var item in pending)
        {
            if (vectorByHash.TryAdd(item.ContentHash, paths.Count)) paths.Add(item.Path);
            else
            {
                sharedImageHashes ??= new Dictionary<string, string>(EntryKeyComparer);
                sharedImageHashes[paths[vectorByHash[item.ContentHash]]] = item.ContentHash;
            }
        }

        IReadOnlyList<EmbeddingVector> vectors;
        try
        {
            vectors = await embeddingService.EmbedImagesAsync(paths, cancellationToken, sharedImageHashes);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.Warning(
                exception,
                "Failed to embed image vector batch for {ImageCount} images: {ImagePaths}.",
                paths.Count,
                paths);

            foreach (var item in pending)
            {
                try
                {
                    // A representative may have changed since preparation. Retry independently with fresh states.
                    var current = sharedImageHashes is null ? item : await PrepareImageIndexAsync(
                        item.Path, staging is not null, verifyContent: true, cancellationToken);
                    if (current is null) continue;
                    var vector = (await embeddingService.EmbedImagesAsync([current.Path], cancellationToken))[0];
                    await SaveImageAsync(current, vector);
                }
                catch (Exception itemException) when (itemException is not OperationCanceledException)
                {
                    Logger.Warning(itemException, "Failed to index image vector for {ImagePath}.", item.Path);
                    failed.Add(item.Path);
                }
            }

            return failed;
        }

        foreach (var item in pending)
        {
            try
            {
                await SaveImageAsync(item, vectors[vectorByHash[item.ContentHash]]);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Logger.Warning(exception, "Failed to persist image vector for {ImagePath}.", item.Path);
                failed.Add(item.Path);
            }
        }

        return failed;
    }

    private async Task<(List<string> DocumentPaths, bool Complete)> IndexFileVectorsAsync(
        bool indexDocuments, bool indexImages, IndexVectorStore.Rebuild? staging, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? changedPaths, IReadOnlySet<string>? deferredFiles)
    {
        UpdateStatus(status => status with
        {
            CurrentOperation = "lang.kitopia.counting_files_to_index",
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentItem = null,
            TotalFileItems = 0,
            CompletedFileItems = 0
        });
        var documentPaths = new List<string>();
        var imagePaths = new List<string>();
        var complete = true;
        await foreach (var item in EnumerateIndexableFilePathsAsync(indexDocuments, indexImages, changedPaths, cancellationToken))
        {
            if (deferredFiles?.Contains(item.Path) == true) continue;
            await WaitIfPausedAsync(cancellationToken);
            if (item.Kind == IndexFileKind.Document) documentPaths.Add(item.Path);
            else imagePaths.Add(item.Path);
        }

        UpdateStatus(status => status with
        {
            CurrentOperation = "lang.kitopia.indexing_files",
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentItem = null,
            TotalFileItems = documentPaths.Count + imagePaths.Count,
            CompletedFileItems = 0
        });
        var completedFileItems = 0;

        void PublishCompleted(string? scanOperation = null)
        {
            UpdateStatus(status => status with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentOperation = scanOperation ?? status.CurrentOperation,
                CurrentItem = scanOperation is null ? status.CurrentItem : null,
                ProcessingImages = scanOperation is null ? status.ProcessingImages : 0,
                CompletedFileItems = completedFileItems,
                TotalFileItems = Math.Max(status.TotalFileItems, completedFileItems)
            });
        }

        if (!TryGetEmbeddingService(out var embeddingService)) return (documentPaths, false);

        // _rebuildGate serializes publication and cleanup. Only prefetch the normal incremental pass;
        // rebuilds, watcher hints and retries need their own checks. Never hold the store gate over I/O.
        async IAsyncEnumerable<(string Path, (FileIndexState? State, bool HasVector)? Lookup)> WithStatesAsync(
            List<string> paths, IndexFileKind kind)
        {
            (FileIndexState? State, bool HasVector)[] page = [];
            var start = 0;
            var pending = 0;
            var lastProgress = Environment.TickCount64;
            var scanOperation = kind == IndexFileKind.Document
                ? "lang.kitopia.indexing_documents" : "lang.kitopia.preparing_image_index";
            try
            {
                for (var i = 0; i < paths.Count; i++)
                {
                    await WaitIfPausedAsync(cancellationToken);
                    if (staging is null && changedPaths is null && i == start + page.Length)
                    {
                        page = await _store.ReadFileStatesAsync(paths, i, kind, embeddingService.ModelId, cancellationToken);
                        start = i;
                    }
                    // No work to cancel or retry for a current file. Keep the first and last
                    // item visible and flush skipped progress before any real work or exit.
                    if (i > 0 && i < paths.Count - 1 && page.Length != 0
                        && page[i - start] is { HasVector: true, State: { } state }
                        && ConfigManger.Config?.enableSemanticSearch == true
                        && TryGetFileFingerprint(paths[i]) is { } file && FileStateMatches(state, file))
                    {
                        completedFileItems++;
                        if (++pending < 64 && Environment.TickCount64 - lastProgress < 100) continue;
                        pending = 0;
                        lastProgress = Environment.TickCount64;
                        PublishCompleted(scanOperation);
                        continue;
                    }
                    if (pending != 0)
                    {
                        pending = 0;
                        PublishCompleted(scanOperation);
                        await WaitIfPausedAsync(cancellationToken);
                    }
                    yield return (paths[i], page.Length == 0 ? null : page[i - start]);
                }
            }
            finally
            {
                if (pending != 0) PublishCompleted(scanOperation);
            }
        }

        if (indexDocuments)
        {
            await foreach (var (path, lookup) in WithStatesAsync(documentPaths, IndexFileKind.Document))
            {
                UpdateStatus(status => status with
                {
                    UpdatedAt = DateTimeOffset.UtcNow,
                    CurrentOperation = "lang.kitopia.indexing_documents",
                    CurrentItem = path
                });
                var prefetched = lookup;
                if (!await RunPausableStepAsync(async token =>
                {
                    var current = prefetched;
                    prefetched = null;
                    if (!await IndexDocumentVectorAsync(path, staging, embeddingService, changedPaths is not null, token, current))
                        complete = false;
                }, cancellationToken, semantic: true)) return (documentPaths, false);

                completedFileItems++;
                PublishCompleted();
            }
        }

        if (!indexImages) return (documentPaths, complete);

        var batch = new List<FileIndexState>(ImageInferenceBatchSize);
        await foreach (var (path, lookup) in WithStatesAsync(imagePaths, IndexFileKind.Image))
        {
            UpdateStatus(status => status with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentOperation = "lang.kitopia.preparing_image_index",
                ProcessingImages = 0,
                CurrentItem = path
            });
            try
            {
                FileIndexState? workItem = null;
                var prefetched = lookup;
                if (!await RunPausableStepAsync(async token =>
                {
                    var current = prefetched;
                    prefetched = null;
                    workItem = await PrepareImageIndexAsync(path, staging is not null, changedPaths is not null, token, current);
                }, cancellationToken, semantic: true)) return (documentPaths, false);
                if (workItem is null)
                {
                    completedFileItems++;
                    PublishCompleted();
                    continue;
                }

                batch.Add(workItem);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                complete = false;
                Logger.Warning(exception, "Failed to index image {ImagePath}.", path);
                UpdateStatus(status => status with { FailedImages = status.FailedImages + 1, LastError = exception.Message, UpdatedAt = DateTimeOffset.UtcNow });
                continue;
            }

            if (batch.Count == ImageInferenceBatchSize && !await FlushImageBatchAsync()) return (documentPaths, false);
        }

        if (batch.Count > 0 && !await FlushImageBatchAsync()) return (documentPaths, false);
        UpdateStatus(status => status with { ProcessingImages = 0, CurrentItem = null, UpdatedAt = DateTimeOffset.UtcNow });
        return (documentPaths, complete);

        async Task<bool> FlushImageBatchAsync()
        {
            await WaitIfPausedAsync(cancellationToken);
            UpdateStatus(status => status with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                ProcessingImages = batch.Count,
                CurrentOperation = "lang.kitopia.indexing_image_embeddings",
                CurrentItem = null
            });
            HashSet<string>? failedVectorItems = null;
            try
            {
                if (!await RunPausableStepAsync(async token =>
                {
                    failedVectorItems = await IndexImageVectorBatchAsync(batch, staging, token);
                }, cancellationToken, semantic: true)) return false;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Logger.Warning(exception, "Failed to run the image vector batch.");
                failedVectorItems = null;
            }

            foreach (var item in batch)
            {
                await WaitIfPausedAsync(cancellationToken);
                UpdateStatus(status => status with
                {
                    UpdatedAt = DateTimeOffset.UtcNow,
                    CurrentOperation = "lang.kitopia.updating_image_index",
                    CurrentItem = item.Path
                });
                if (failedVectorItems is null || failedVectorItems.Contains(item.Path))
                {
                    complete = false;
                    UpdateStatus(status => status with
                    {
                        UpdatedAt = DateTimeOffset.UtcNow,
                        FailedImages = status.FailedImages + 1,
                        LastError = "图片向量处理失败"
                    });
                }

                completedFileItems++;
                PublishCompleted();
            }

            // A paused step retries the same batch; only reuse it after all results are accounted for.
            batch.Clear();
            return true;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCancellation.Cancel();
        Task workers;
        lock (_entriesLock)
        {
            workers = Task.WhenAll(_managedFilesLoadTask ?? Task.CompletedTask, _statusPublisher ?? Task.CompletedTask,
                _pinyinRebuild ?? Task.CompletedTask, _vectorCleanup);
        }
        try
        {
            if (!workers.Wait(TimeSpan.FromSeconds(5))) Logger.Warning("Index workers are still draining after disposal.");
        }
        catch (AggregateException error) when (error.InnerExceptions.All(e => e is OperationCanceledException)) { }
        catch (AggregateException error) { Logger.Debug(error, "Index workers stopped with an error."); }

        _disposeCancellation.Dispose();
        if (_embeddingService is { IsValueCreated: true } initialized)
            initialized.Value?.Dispose();
        _rebuildGate.Dispose();
        _pinyinBuildGate.Dispose();
    }

    private async Task ReleaseIndexingSessionsAsync()
    {
        try
        {
            if (_embeddingService is { IsValueCreated: true, Value: { } embeddingService })
                await embeddingService.ReleaseSessionsAsync();
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to release ONNX sessions after indexing.");
        }
    }

    private async Task<IReadOnlyList<VectorMatch>[]> SearchSemanticAsync(string query, int maximumResults, CancellationToken cancellationToken)
    {
        try
        {
            if (!await _store.IsVectorAvailableAsync(cancellationToken)
                || ConfigManger.Config?.enableSemanticSearch != true
                || !TryGetEmbeddingService(out var embeddingService)) return [];
            var vector = (await embeddingService.EmbedAsync(
                [EmbeddingGemmaEmbeddingService.QueryInstruction + query],
                EmbeddingGemmaEmbeddingService.QueryMaximumTokens,
                cancellationToken))[0];
            if (ConfigManger.Config?.enableSemanticSearch != true) return [];
            var tasks = new[]
            {
                _store.SearchTextAsync(embeddingService.ModelId, vector, maximumResults, cancellationToken),
                _store.SearchImagesAsync(embeddingService.ModelId, vector, maximumResults, cancellationToken)
            };
            return await Task.WhenAll(tasks);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.Warning(exception, "EmbeddingGemma semantic query failed.");
            return [];
        }
    }

    private async Task<bool> IndexGenericTextEntriesAsync(
        List<IndexedEntry> entries, IndexVectorStore.Rebuild? staging, CancellationToken cancellationToken)
    {
        if (ConfigManger.Config?.enableSemanticSearch != true) return false;
        if (!TryGetEmbeddingService(out var embeddingService)) return false;
        const int batchSize = IndexVectorStore.EntryBatchSize;
        for (var start = 0; start < entries.Count; start += batchSize)
        {
            if (!await RunPausableStepAsync(async token =>
            {
                var count = Math.Min(batchSize, entries.Count - start);
                var pending = new (string Key, string Fingerprint)[count];
                for (var i = 0; i < count; i++)
                {
                    var item = entries[start + i].Entry;
                    pending[i] = (item.OnlyKey, EntryFingerprint(item));
                }
                var current = staging is null
                    ? await _store.ReadEntryMatchesAsync(pending, embeddingService.ModelId, token) : null;
                List<string>? contents = null;
                for (var i = 0; i < count; i++)
                {
                    if (current?[i] == true) continue;
                    var item = entries[start + i].Entry;
                    contents ??= new List<string>(count);
                    if (contents.Count != i) pending[contents.Count] = pending[i];
                    contents.Add(EmbeddingGemmaEmbeddingService.FormatDocument(CreateTextContent(item), item.DisplayName));
                }

                if (contents is null) return;
                var vectors = await embeddingService.EmbedAsync(
                    contents, EmbeddingGemmaEmbeddingService.MetadataMaximumTokens, token);
                for (var index = 0; index < contents.Count; index++)
                {
                    var (key, fingerprint) = pending[index];
                    if (staging is null)
                        await _store.UpsertTextAsync(key, embeddingService.ModelId, vectors[index], token, entryFingerprint: fingerprint);
                    else
                        await staging.StageAsync(key, embeddingService.ModelId, [vectors[index]], TextContentKind.Entry, null, token, fingerprint);
                }
            }, cancellationToken, semantic: true)) return false;
        }
        return true;
    }

    private async Task<bool> IndexDocumentVectorAsync(
        string path,
        IndexVectorStore.Rebuild? staging,
        EmbeddingGemmaEmbeddingService embeddingService,
        bool verifyContent,
        CancellationToken cancellationToken,
        (FileIndexState? State, bool HasVector)? lookup)
    {
        var force = staging is not null;
        try
        {
            if (TryGetFileFingerprint(path) is not { } file) return false;
            var state = lookup.HasValue ? lookup.Value.State
                : await _store.GetFileStateAsync(path, IndexFileKind.Document, cancellationToken);
            // Rebuilds must still protect an old vector with a missing fingerprint on extraction failure.
            var vectorExists = lookup?.HasVector ?? ((force || state is not null)
                               && await _store.HasTextVectorAsync(path, embeddingService.ModelId, cancellationToken));
            // A watcher can report a same-size replacement with the original timestamp preserved.
            var metadataMatches = !force && !verifyContent && FileStateMatches(state, file);
            if (metadataMatches && vectorExists) return true;
            var contentHash = metadataMatches
                ? state!.ContentHash
                : await TryComputeFileContentHashAsync(path, cancellationToken)
                  ?? throw new IOException($"Unable to hash document '{path}'.");
            var contentMatches = state is not null
                                 && string.Equals(state.ContentHash, contentHash, StringComparison.Ordinal);
            var nextState = new FileIndexState(path, IndexFileKind.Document, file.Length, file.LastWriteUtcTicks, contentHash, false, null);
            if (!force && contentMatches && vectorExists)
            {
                await _store.UpsertFileStateAsync(nextState, cancellationToken);
                return true;
            }

            var copied = !force && await _store.TryCopyDocumentTextForContentHashAsync(
                nextState,
                embeddingService.ModelId,
                cancellationToken);
            if (!copied)
            {
                IReadOnlyList<EmbeddingVector> contentVectors = [];
                if (DocumentTextExtractor.TryCreateSource(path, out var source))
                {
                    try
                    {
                        contentVectors = await EmbedDocumentAsync(
                            source with { ContentHash = contentHash },
                            embeddingService,
                            cancellationToken);
                    }
                    catch (Exception exception)
                        when ((!force || (state is null && !vectorExists))
                              && DocumentTextExtractor.IsRecoverableDocumentFormatException(exception))
                    {
                        Logger.Debug(
                            "Could not extract document content for {DocumentPath}; indexing file metadata instead. {ExceptionType}: {ExceptionMessage}",
                            path,
                            exception.GetType().Name,
                            exception.Message);
                    }
                }

                var kind = TextContentKind.Document;
                if (contentVectors.Count == 0)
                {
                    kind = TextContentKind.Entry;
                    contentVectors = await embeddingService.EmbedAsync(
                        [EmbeddingGemmaEmbeddingService.FormatDocument(CreateFileTextContent(path), Path.GetFileName(path))],
                        EmbeddingGemmaEmbeddingService.MetadataMaximumTokens, cancellationToken);
                }
                if (staging is null)
                    await _store.UpsertTextChunksAsync(path, embeddingService.ModelId, contentVectors, cancellationToken, kind, nextState);
                else
                    await staging.StageAsync(path, embeddingService.ModelId, contentVectors, kind, nextState, cancellationToken);
            }
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.Warning(exception, "Failed to index document content for {DocumentPath}.", path);
            UpdateStatus(status => status with { LastError = exception.Message, UpdatedAt = DateTimeOffset.UtcNow });
            return false;
        }
    }

    private static async Task<IReadOnlyList<EmbeddingVector>> EmbedDocumentAsync(
        DocumentContentSource source,
        EmbeddingGemmaEmbeddingService embeddingService,
        CancellationToken cancellationToken)
    {
        var vectors = new List<EmbeddingVector>();
        var chunks = new List<string>(32);
        var title = Path.GetFileName(source.Path);
        await foreach (var chunk in DocumentTextExtractor.ExtractChunksAsync(
                           source,
                           embeddingService.CreateDocumentCounter(title),
                           cancellationToken, formatChunk: text => EmbeddingGemmaEmbeddingService.FormatDocument(text, title)))
        {
            chunks.Add(chunk);
            if (chunks.Count < 32) continue;
            vectors.AddRange(await embeddingService.EmbedAsync(
                chunks, EmbeddingGemmaEmbeddingService.IndexingMaximumTokens, cancellationToken));
            chunks.Clear();
        }

        if (chunks.Count > 0)
        {
            vectors.AddRange(await embeddingService.EmbedAsync(
                chunks, EmbeddingGemmaEmbeddingService.IndexingMaximumTokens, cancellationToken));
        }

        return vectors;
    }

    private bool TryGetEmbeddingService([NotNullWhen(true)] out EmbeddingGemmaEmbeddingService? service)
    {
        var initialization = LazyInitializer.EnsureInitialized(ref _embeddingService,
            () => new Lazy<EmbeddingGemmaEmbeddingService?>(
                () => EmbeddingGemmaEmbeddingService.TryCreate(out var created) ? created : null));
        service = initialization.Value;
        if (service is not null) return true;

        // Missing model files can become available after a download; retry on the next request.
        Interlocked.CompareExchange(ref _embeddingService, null, initialization);
        return false;
    }

    private void PublishStatus()
    {
        lock (_entriesLock)
        {
            if (_disposed != 0) return;
            if (_statusPublisher is not null)
            {
                _statusDirty = true;
                return;
            }
            var token = _disposeCancellation.Token;
            _statusPublisher = Task.Run(() => PublishCountsAsync(token));
        }
    }

    private async Task PublishCountsAsync(CancellationToken token)
    {
        while (true)
        {
            try
            {
                var vectors = await _store.GetCountsAsync(token);
                var (total, applications, documents, images) = await GetEntryCountsAsync(token);
                token.ThrowIfCancellationRequested();
                UpdateStatus(status => status with
                {
                    UpdatedAt = DateTimeOffset.UtcNow,
                    TotalEntries = total, ApplicationEntries = applications,
                    DocumentEntries = documents, ImageEntries = images,
                    TextVectorEntries = vectors.TextVectors, ImageVectorEntries = vectors.ImageVectors
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Logger.Debug(exception, "Unified index status could not read index.db yet.");
            }

            lock (_entriesLock)
            {
                if (!_statusDirty || token.IsCancellationRequested)
                {
                    _statusPublisher = null;
                    return;
                }
                _statusDirty = false;
            }
        }
    }

    private void UpdateStatus(Func<IndexStatusSnapshot, IndexStatusSnapshot> update)
    {
        IndexStatusSnapshot current;
        IndexStatusSnapshot next;
        do
        {
            current = GetStatus();
            next = update(current);
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _status, next, current), current));

        StatusChanged?.Invoke(this, next);
    }

    private async Task<(int Total, int Applications, int Documents, int Images)> GetEntryCountsAsync(
        CancellationToken cancellationToken)
    {
        // Don't rescan the entire file manifest for a single shortcut or file edit.
        CandidateSnapshot? snapshot;
        lock (_entriesLock)
        {
            snapshot = ReferenceEquals(_managedFilesStore, _store) && _managedFilesVersion == _store.ManagedFileSourceVersion
                ? _managedFilesSnapshot : null;
        }
        var managed = snapshot is null ? await _store.GetManagedFileCountsAsync(cancellationToken)
            : (Total: snapshot.Count, snapshot.Documents, snapshot.Images);
        var explicitFiles = new List<IndexedEntry>();
        var ignoredPaths = GetIgnoredPathSnapshot();
        var applications = 0;
        lock (_entriesLock)
        {
            foreach (var indexed in _entries.Values)
            {
                if (IsIgnoredPath(indexed.Entry.OnlyKey, ignoredPaths))
                {
                    continue;
                }

                if (indexed.Source is IndexSource.Application or IndexSource.Plugin)
                {
                    applications++;
                    continue;
                }

                explicitFiles.Add(indexed);
            }
        }
        var explicitDocuments = 0;
        var explicitImages = 0;
        foreach (var indexed in explicitFiles)
        {
            var path = indexed.Entry.OnlyKey;
            if (await _store.ContainsManagedFilePathAsync(path, cancellationToken)) continue;
            if (indexed.Source == IndexSource.Image && HasSupportedImageExtension(path)) explicitImages++;
            else if (indexed.Source is IndexSource.Document or IndexSource.Manual && IsSupportedDocument(Path.GetExtension(path.AsSpan())))
                explicitDocuments++;
        }
        return (applications + managed.Total + explicitDocuments + explicitImages, applications,
            managed.Documents + explicitDocuments, managed.Images + explicitImages);
    }

    private async IAsyncEnumerable<(string Path, IndexFileKind Kind)> EnumerateIndexableFilePathsAsync(
        bool includeDocuments,
        bool includeImages,
        IReadOnlyCollection<string>? changedPaths,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var ignoredPaths = GetIgnoredPathSnapshot();
        var paths = changedPaths is null ? _store.EnumerateManagedFilePathsAsync(cancellationToken)
            : changedPaths.ToAsyncEnumerable();
        await foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsIgnoredPath(path, ignoredPaths) || (changedPaths is not null &&
                !await _store.ContainsManagedFilePathAsync(path, cancellationToken)))
            {
                continue;
            }

            if (includeDocuments && IsSupportedDocument(Path.GetExtension(path.AsSpan())))
            {
                yield return (path, IndexFileKind.Document);
            }
            else if (includeImages && HasSupportedImageExtension(path))
            {
                yield return (path, IndexFileKind.Image);
            }
        }

        if (changedPaths is not null) yield break;
        List<IndexedEntry> explicitFileEntries;
        lock (_entriesLock)
        {
            explicitFileEntries = _entries.Values
                .Where(indexed => indexed.Source is IndexSource.Document or IndexSource.Image or IndexSource.Manual)
                .ToList();
        }

        foreach (var indexed in explicitFileEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = indexed.Entry.OnlyKey;
            if (IsIgnoredPath(path, ignoredPaths))
            {
                continue;
            }

            var isManagedFile = await _store.ContainsManagedFilePathAsync(path, cancellationToken);
            if (includeImages
                && indexed.Source == IndexSource.Image
                && HasSupportedImageExtension(path)
                && !isManagedFile)
            {
                yield return (path, IndexFileKind.Image);
            }
            else if (includeDocuments
                     && indexed.Source is IndexSource.Document or IndexSource.Manual
                     && !HasSupportedImageExtension(path)
                     && (!isManagedFile || !IsSupportedDocument(Path.GetExtension(path.AsSpan())))
                     && TryGetFileFingerprint(path) is not null)
            {
                yield return (path, IndexFileKind.Document);
            }
        }
    }

    private List<IndexedEntry> GetGenericTextEntriesSnapshot(List<string> documentPaths)
    {
        var ignoredPaths = GetIgnoredPathSnapshot();
        List<IndexedEntry> entries;
        HashSet<string>? explicitKeys;
        lock (_entriesLock)
        {
            if (_entries.Count == 0) return [];
            explicitKeys = documentPaths.Count == 0 ? null : GetExplicitKeysSnapshot();
            // Keep immutable entry references, not a second dictionary of large SearchEntry values.
            entries = new List<IndexedEntry>(_entries.Values);
        }
        // Preserve document precedence even after failed extraction, outside the interactive lock.
        HashSet<string>? overlaps = null;
        if (explicitKeys is not null)
            foreach (var path in documentPaths)
                if (explicitKeys.Contains(path)) (overlaps ??= new HashSet<string>(EntryKeyComparer)).Add(path);
        entries.RemoveAll(indexed => indexed.Source == IndexSource.Image
            || overlaps?.Contains(indexed.Entry.OnlyKey) == true
            || IsIgnoredPath(indexed.Entry.OnlyKey, ignoredPaths)
            || (indexed.Source is IndexSource.Document or IndexSource.Manual or IndexSource.EverythingManaged
                && TryGetFileFingerprint(indexed.Entry.OnlyKey) is not null));
        return entries;
    }

    private static FileFingerprint? TryGetFileFingerprint(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileFingerprint(info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception exception) when (exception is IOException
                                         or UnauthorizedAccessException
                                         or NotSupportedException
                                         or ArgumentException
                                         or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static async Task<string?> TryComputeFileContentHashAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                64 * 1024,
                useAsync: true);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException
                                         or UnauthorizedAccessException
                                         or NotSupportedException
                                         or ArgumentException
                                         or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool FileStateMatches(FileIndexState? state, FileFingerprint fingerprint) =>
        state is not null
        && state.Length == fingerprint.Length
        && state.LastWriteUtcTicks == fingerprint.LastWriteUtcTicks;

    internal static bool ShouldAutomaticallyIndexFile(string path) =>
        ShouldAutomaticallyIndexFile(
            path,
            enforceAllowedFileExtensions: true,
            ignoredPaths: GetIgnoredPathSnapshot());

    internal static bool ShouldAutomaticallyIndexEverythingFile(string path) =>
        ShouldAutomaticallyIndexFile(
            path,
            enforceAllowedFileExtensions: false,
            ignoredPaths: GetIgnoredPathSnapshot());

    internal static bool ShouldAutomaticallyIndexFile(
        string path,
        bool enforceAllowedFileExtensions,
        IReadOnlyList<string> ignoredPaths,
        KitopiaConfig? config = null)
    {
        config ??= ConfigManger.Config;
        try
        {
            if (IsIgnoredPath(path, ignoredPaths))
            {
                return false;
            }

            if (IsAppleDoublePath(path))
            {
                return false;
            }

            var fileName = Path.GetFileName(path.AsSpan());
            if (fileName.StartsWith("$") || fileName.StartsWith("~$", StringComparison.Ordinal))
            {
                return false;
            }

            if (enforceAllowedFileExtensions && !IsAllowedFileExtension(path, config))
            {
                return false;
            }

            var directory = Path.GetDirectoryName(path.AsSpan());
            foreach (var range in directory.SplitAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]))
            {
                var segment = directory[range];
                if (!segment.IsEmpty && (segment[0] == '$' || IsTransientDirectoryName(segment, config)))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsAllowedFileExtension(string path, KitopiaConfig? config)
    {
        var extension = Path.GetExtension(path.AsSpan());
        IEnumerable<string> configuredExtensions = config?.allowedFileExtensions ?? KitopiaConfig.DefaultAllowedFileExtensions;
        foreach (var configuredExtension in configuredExtensions)
        {
            if (string.IsNullOrWhiteSpace(configuredExtension))
            {
                continue;
            }

            var normalized = configuredExtension.AsSpan().Trim();
            if (normalized is "*")
            {
                return true;
            }

            if (extension.IsEmpty)
            {
                continue;
            }

            if (normalized.StartsWith("*.", StringComparison.Ordinal))
            {
                normalized = normalized[1..];
            }
            var candidate = normalized[0] == '.' ? extension : extension[1..];
            if (candidate.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTransientDirectoryName(ReadOnlySpan<char> name, KitopiaConfig? config)
    {
        IReadOnlyList<string> names = config?.transientDirectoryNames ?? KitopiaConfig.DefaultTransientDirectoryNames;
        for (var i = 0; i < names.Count; i++)
            if (name.Equals(names[i].AsSpan().Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static IReadOnlyList<string> GetIgnoredPathSnapshot(KitopiaConfig? kitopiaConfig = null)
    {
        kitopiaConfig ??= ConfigManger.Config;
        if (kitopiaConfig?.ignoreItems is null || kitopiaConfig.ignoreItems.Count == 0)
        {
            return [];
        }

        var ignoredPaths = new List<string>();
        foreach (var item in kitopiaConfig.ignoreItems)
        {
            if (string.IsNullOrWhiteSpace(item)
                || !TryNormalizePath(item, out var normalizedPath)
                || ignoredPaths.Contains(normalizedPath, EntryKeyComparer))
            {
                continue;
            }

            ignoredPaths.Add(normalizedPath);
        }

        return ignoredPaths;
    }

    internal static bool IsIgnoredPath(string path) =>
        IsIgnoredPath(path, GetIgnoredPathSnapshot());

    internal static bool IsIgnoredPath(string path, IReadOnlyList<string> ignoredPaths)
    {
        if (ignoredPaths.Count == 0 || !TryNormalizePath(path, out var normalizedPath))
        {
            return false;
        }

        for (var index = 0; index < ignoredPaths.Count; index++)
        {
            if (IsSameOrDescendantPath(normalizedPath, ignoredPaths[index]))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryNormalizePath(string path, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return !string.IsNullOrWhiteSpace(normalizedPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static bool IsSameOrDescendantPath(string path, string root)
    {
        if (EntryKeyComparer.Equals(path, root))
        {
            return true;
        }

        if (root.Length == 0 || path.Length <= root.Length || !path.StartsWith(root, PathComparison))
        {
            return false;
        }

        var lastRootChar = root[^1];
        if (lastRootChar == Path.DirectorySeparatorChar || lastRootChar == Path.AltDirectorySeparatorChar)
        {
            return true;
        }

        var separator = path[root.Length];
        return separator == Path.DirectorySeparatorChar || separator == Path.AltDirectorySeparatorChar;
    }

    private static bool TryCreateFileEntry(string path, out SearchEntry entry)
    {
        entry = default;
        try
        {
            var extension = Path.GetExtension(path.AsSpan());
            const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
            var fileType = extension.Equals(".pdf", ignoreCase) ? PluginCore.FileType.PDF文档
                : extension.Equals(".doc", ignoreCase) || extension.Equals(".docx", ignoreCase) ? PluginCore.FileType.Word文档
                : extension.Equals(".xls", ignoreCase) || extension.Equals(".xlsx", ignoreCase) ? PluginCore.FileType.Excel文档
                : extension.Equals(".ppt", ignoreCase) || extension.Equals(".pptx", ignoreCase) ? PluginCore.FileType.PPT文档
                : IsSupportedImage(extension) ? PluginCore.FileType.图像 : PluginCore.FileType.文件;
            entry = new SearchEntry
            {
                DisplayName = Path.GetFileNameWithoutExtension(path),
                OnlyKey = path,
                FileType = fileType
            };
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // The snapshot already owns the full path. Keep a slice until a result is materialized.
    private static ReadOnlyMemory<char> ManagedFileDisplayName(string path)
    {
        var file = Path.GetFileName(path.AsSpan());
        return path.AsMemory(path.Length - file.Length, Path.GetFileNameWithoutExtension(file).Length);
    }

    private static string EntryFingerprint(SearchEntry entry)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> buffer = stackalloc byte[512];
        // Match CreateTextContent without materializing the string for unchanged entries.
        if (Utf8.TryWrite(buffer, $"{entry.DisplayName}\n{entry.FileType}\n{entry.OnlyKey}", out var length))
            SHA256.HashData(buffer[..length], hash);
        else
            SHA256.HashData(Encoding.UTF8.GetBytes(CreateTextContent(entry)), hash);
        return Convert.ToHexString(hash);
    }

    private static string CreateTextContent(SearchEntry entry) => $"{entry.DisplayName}\n{entry.FileType}\n{entry.OnlyKey}";

    private static string CreateFileTextContent(string path) =>
        string.Join('\n', Path.GetFileNameWithoutExtension(path), Path.GetExtension(path), path);

    private static bool HasSupportedImageExtension(string path) =>
        !IsAppleDoublePath(path)
        && IsSupportedImage(Path.GetExtension(path.AsSpan()));

    private static bool IsSupportedImage(ReadOnlySpan<char> extension) =>
        extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase);

    private static bool IsAppleDoublePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var remaining = path.AsSpan().TrimEnd([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (Path.GetFileName(remaining).StartsWith("._", StringComparison.Ordinal)) return true;
        foreach (var range in remaining.SplitAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]))
            if (remaining[range].Equals("__MACOSX", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsSupportedDocument(ReadOnlySpan<char> extension) =>
        extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".doc", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".docx", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase);

    private void DeleteVectorsInBackground(IEnumerable<string> paths)
    {
        lock (_entriesLock)
        {
            if (_disposed != 0) return;
            var token = _disposeCancellation.Token;
            var previous = _vectorCleanup;
            _vectorCleanup = Task.Run(async () =>
            {
                await previous;
                try { await _rebuildGate.WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                try
                {
                    foreach (var key in paths)
                    {
                        lock (_entriesLock)
                        {
                            if (token.IsCancellationRequested) return;
                            if (_entries.ContainsKey(key)) continue;
                            // Do not let an explicit re-add or a file rebuild race the manifest check and deletion.
                            try { _store.DeleteIfUnreferenced(key, token); }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                            catch (Exception error) { Logger.Warning(error, "Failed to delete stale vector for {OnlyKey}.", key); }
                        }
                    }
                }
                finally { _rebuildGate.Release(); }
            });
        }
    }

    private sealed record IndexedEntry(SearchEntry Entry, IndexSource Source);
    private readonly record struct FileFingerprint(long Length, long LastWriteUtcTicks);
    private sealed class CjkPinyinData(string[] full, uint fullMask, uint firstMask)
    {
        public string[] Full { get; } = full;
        public uint FullMask { get; } = fullMask;
        public uint FirstMask { get; } = firstMask;
    }

    internal readonly record struct SearchCandidate(
        ReadOnlyMemory<char> Name,
        uint LetterMaskAndFlags,
        uint StartLetterMask)
    {
        public ReadOnlySpan<char> DisplayName => Name.Span;
        public bool HasComplexChars => (LetterMaskAndFlags & ComplexCharsFlag) != 0;
    }

    private sealed class CandidateSnapshot(
        SearchCandidate[] candidates,
        string[] paths,
        SearchEntry[]? explicitEntries = null, int documents = 0, int images = 0)
    {
        public int Documents { get; } = documents;
        public int Images { get; } = images;
        public static readonly CandidateSnapshot Empty = new([], []);

        public SearchCandidate[] Candidates { get; } = candidates;
        public string[] Paths { get; } = paths;
        public SearchEntry[]? ExplicitEntries { get; } = explicitEntries;
        public int Count => Candidates.Length;
    }

    private readonly record struct QueryContext(
        string[] Keywords,
        uint LetterMask,
        uint StartMask,
        bool HasNonLowerAscii,
        bool IsSingleLowerAsciiChar,
        (int Chars, double Deduction)[] Suffixes);

    private readonly record struct MatchPriority(double Weight, string Path) : IComparable<MatchPriority>
    {
        public int CompareTo(MatchPriority other)
        {
            var comparison = Weight.CompareTo(other.Weight);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = other.Path.Length.CompareTo(Path.Length);
            if (comparison != 0)
            {
                return comparison;
            }

            return EntryKeyComparer.Compare(other.Path, Path);
        }
    }
}
