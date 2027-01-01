using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using Microsoft.Data.Sqlite;

namespace Kitopia.Desktop.Features.Indexing;

/// <summary>
/// New, independent sqlite-vec database for the unified index. It deliberately does not
/// open, read, or migrate the legacy search-rag.db database.
/// </summary>
internal sealed class IndexVectorStore
{
    private const string TextVectorTable = "index_text_vectors";
    private const string TextMetadataTable = "index_text_metadata";
    private const string ImageVectorTable = "index_image_vectors";
    private const string ImageMetadataTable = "index_image_metadata";
    private const string FileStateTable = "index_file_states";
    private const string FileSourceTable = "index_file_sources";
    private const string FileSourceScanTable = "index_file_source_scans";
    private const string FileSourceStagingTable = "index_file_source_staging";
    private const int FileSourceBatchSize = 256;
    private const int FileSourceReadBatchSize = 512;
    private const int MaximumVectorCandidates = 4096;
    private const string VectorPageCache = "PRAGMA main.cache_size = -4096;";
    private static readonly StringComparer FilePathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static string FilePathCollation => OperatingSystem.IsWindows() ? " COLLATE NOCASE" : string.Empty;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _fileSourceSyncGate = new(1, 1);
    private readonly string _connectionString;
    private readonly string _manifestReader;
    private static readonly string[] PathParameters = Enumerable.Range(0, FileSourceReadBatchSize).Select(i => $"$p{i}").ToArray();
    internal const int EntryBatchSize = 32;
    private static readonly string DocumentPageQuery = FileStateQuery(IndexFileKind.Document, FileSourceReadBatchSize);
    private static readonly string ImagePageQuery = FileStateQuery(IndexFileKind.Image, FileSourceReadBatchSize);
    private static readonly string EntryBatchQuery = EntryMatchesQuery(EntryBatchSize);
    private volatile bool _initialized;
    private volatile bool _vectorAvailable = true;
    private readonly string? _vectorExtensionPath;
    internal static string VectorUnavailableMessage =>
        $"sqlite-vec ({RuntimeInformation.RuntimeIdentifier}): {Lang.Get("lang.kitopia.this_feature_is_unavailable_on_this_platform")}";
    private long _fileSourceGeneration;
    private long _fileSourceResetGeneration;
    private long _managedFileSourceVersion;

    internal long ManagedFileSourceVersion => Volatile.Read(ref _managedFileSourceVersion);

    internal static string? ResolveVectorExtension(string rid)
    {
        var file = rid switch
        {
            "win-x64" => "vec0.dll",
            "linux-x64" or "linux-arm64" => "vec0.so",
            "osx-x64" or "osx-arm64" => "vec0.dylib",
            _ => null
        };
        if (file is null) return null;
        var packaged = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", file);
        return File.Exists(packaged) ? packaged : Path.Combine(AppContext.BaseDirectory, file);
    }

    public IndexVectorStore(string? databasePath = null, string? vectorExtensionPath = null)
    {
        _vectorExtensionPath = vectorExtensionPath ?? ResolveVectorExtension(RuntimeInformation.RuntimeIdentifier);
        databasePath ??= Path.Combine(KitopiaPaths.AppRoot, "index.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        _manifestReader = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString();
    }

    internal async Task<bool> IsVectorAvailableAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return _vectorAvailable;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            return _vectorAvailable;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> SynchronizeFileSourceAsync(
        IndexSource source,
        IEnumerable<string> paths,
        IReadOnlySet<string> protectedKeys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(protectedKeys);
        ValidateFileSource(source);

        await _fileSourceSyncGate.WaitAsync(cancellationToken);
        try
        {
            long startResetGeneration;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                startResetGeneration = Volatile.Read(ref _fileSourceResetGeneration);
                await using var connection = await OpenAsync(cancellationToken, loadVector: false);
                await ClearFileSourceStagingAsync(connection, source, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }

            var batch = new List<string>(FileSourceBatchSize);
            var batchKeys = new HashSet<string>(FilePathComparer);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                string normalizedPath;
                try
                {
                    normalizedPath = Path.GetFullPath(path);
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (!batchKeys.Add(normalizedPath))
                {
                    continue;
                }

                batch.Add(normalizedPath);
                if (batch.Count < FileSourceBatchSize)
                {
                    continue;
                }

                await _gate.WaitAsync(cancellationToken);
                try
                {
                    if (Volatile.Read(ref _fileSourceResetGeneration) != startResetGeneration)
                    {
                        return false;
                    }

                    await using var connection = await OpenAsync(cancellationToken, loadVector: false);
                    await InsertFileSourceStagingBatchAsync(connection, source, batch, cancellationToken);
                }
                finally
                {
                    _gate.Release();
                }

                batch.Clear();
                batchKeys.Clear();
            }

            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (Volatile.Read(ref _fileSourceResetGeneration) != startResetGeneration)
                {
                    return false;
                }

                await using var connection = await OpenAsync(cancellationToken, loadVector: true);
                if (batch.Count > 0)
                {
                    await InsertFileSourceStagingBatchAsync(connection, source, batch, cancellationToken);
                }

                var changed = await CompleteFileSourceScanAsync(
                    connection,
                    source,
                    NextFileSourceGeneration(),
                    protectedKeys,
                    cancellationToken);
                if (changed)
                {
                    Interlocked.Increment(ref _managedFileSourceVersion);
                }

                return changed;
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            _fileSourceSyncGate.Release();
        }
    }

    private long NextFileSourceGeneration() =>
        _fileSourceGeneration = Math.Max(DateTime.UtcNow.Ticks, _fileSourceGeneration + 1);

    internal async Task<bool> ApplyFileChangesAsync(
        IReadOnlyCollection<string> upserts,
        IReadOnlyCollection<string> deleted,
        CancellationToken cancellationToken,
        HashSet<string>? removedPaths = null,
        IReadOnlyCollection<string>? excluded = null)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(deleted);
        cancellationToken.ThrowIfCancellationRequested();
        if (upserts.Count == 0 && deleted.Count == 0 && excluded is not { Count: > 0 }) return false;

        var resetGeneration = Volatile.Read(ref _fileSourceResetGeneration);
        await _fileSourceSyncGate.WaitAsync(cancellationToken);
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (resetGeneration != Volatile.Read(ref _fileSourceResetGeneration)) return false;

                await using var connection = await OpenAsync(cancellationToken, loadVector: false);
                using var transaction = connection.BeginTransaction();
                var changed = false;
                if (deleted.Count > 0 || excluded is { Count: > 0 })
                {
                    await using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = $"""
                        DELETE FROM {FileSourceTable}
                        WHERE (source = {(int)IndexSource.Manual} OR ($missing AND source = {(int)IndexSource.EverythingManaged}))
                          AND path = $path{FilePathCollation}
                          AND scan_generation = (SELECT generation FROM {FileSourceScanTable}
                                                 WHERE source = {FileSourceTable}.source);
                        """;
                    var missing = delete.Parameters.Add("$missing", SqliteType.Integer);
                    var pathParameter = delete.Parameters.Add("$path", SqliteType.Text);
                    await using var remaining = connection.CreateCommand();
                    remaining.Transaction = transaction;
                    remaining.CommandText = ManagedPathQuery;
                    var remainingPath = remaining.Parameters.Add("$path", SqliteType.Text);
                    // A link excluded by manual discovery may still have an independent Everything source.
                    var exclusions = excluded?.ToHashSet(FilePathComparer);
                    foreach (var path in deleted.Concat(excluded ?? []).Except(upserts, FilePathComparer))
                    {
                        missing.Value = exclusions?.Contains(path) != true;
                        pathParameter.Value = path;
                        if (await delete.ExecuteNonQueryAsync(cancellationToken) == 0) continue;
                        changed = true;
                        if (removedPaths is null) continue;
                        remainingPath.Value = path;
                        if (await remaining.ExecuteScalarAsync(cancellationToken) is null) removedPaths.Add(path);
                    }
                }

                if (upserts.Count > 0)
                {
                    await using var upsert = connection.CreateCommand();
                    upsert.Transaction = transaction;
                    upsert.Parameters.AddWithValue("$source", (int)IndexSource.Manual);
                    upsert.CommandText = $"SELECT generation FROM {FileSourceScanTable} WHERE source = $source;";
                    if (await upsert.ExecuteScalarAsync(cancellationToken) is not long generation)
                    {
                        generation = NextFileSourceGeneration();
                        await ExecuteInTransactionAsync(connection, transaction,
                            $"INSERT INTO {FileSourceScanTable}(source, generation) VALUES($source, $generation);",
                            cancellationToken, ("$source", (int)IndexSource.Manual), ("$generation", generation));
                    }

                    upsert.CommandText = $"""
                        INSERT INTO {FileSourceTable}(source, path, scan_generation) VALUES($source, $path, $generation)
                        ON CONFLICT(source, path) DO UPDATE SET scan_generation = excluded.scan_generation, path = excluded.path
                        WHERE scan_generation <> excluded.scan_generation OR path COLLATE BINARY <> excluded.path;
                        """;
                    upsert.Parameters.AddWithValue("$generation", generation);
                    var pathParameter = upsert.Parameters.Add("$path", SqliteType.Text);
                    foreach (var path in upserts)
                    {
                        pathParameter.Value = path;
                        changed |= await upsert.ExecuteNonQueryAsync(cancellationToken) > 0;
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                if (changed) Interlocked.Increment(ref _managedFileSourceVersion);
                return changed;
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            _fileSourceSyncGate.Release();
        }
    }

    public async IAsyncEnumerable<string> EnumerateManagedFilePathsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string? lastPath = null;
        while (true)
        {
            var batch = await ReadManagedFilePathBatchAsync(lastPath, cancellationToken);

            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var path in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return path;
            }

            lastPath = batch[^1];
        }
    }

    public IEnumerable<string> EnumerateManagedFilePaths(CancellationToken cancellationToken)
    {
        string? lastPath = null;
        while (true)
        {
            var batch = ReadManagedFilePathBatchAsync(lastPath, cancellationToken)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var path in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return path;
            }

            lastPath = batch[^1];
        }
    }

    internal List<string> ReadManagedFilePathsSnapshot(CancellationToken cancellationToken)
    {
        _gate.Wait(cancellationToken);
        try
        {
            using var connection = OpenAsync(cancellationToken, loadVector: false).GetAwaiter().GetResult();
            long activeSourceCount;
            using (var countCommand = connection.CreateCommand())
            {
                countCommand.CommandText = $"SELECT COUNT(*) FROM {FileSourceScanTable};";
                activeSourceCount = Convert.ToInt64(countCommand.ExecuteScalar());
            }

            if (activeSourceCount == 0)
            {
                return [];
            }

            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT file.path
                FROM {FileSourceTable} AS file
                INNER JOIN {FileSourceScanTable} AS scan
                    ON scan.source = file.source
                   AND scan.generation = file.scan_generation;
                """;
            var paths = new List<string>();
            var seen = activeSourceCount > 1 ? new HashSet<string>(FilePathComparer) : null;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = reader.GetString(0);
                if (seen is null || seen.Add(path))
                {
                    paths.Add(path);
                }
            }

            return paths;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<string>> ReadManagedFilePathBatchAsync(
        string? lastPath,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT file.path
                FROM {FileSourceTable} AS file
                INNER JOIN {FileSourceScanTable} AS scan
                    ON scan.source = file.source
                   AND scan.generation = file.scan_generation
                {(lastPath is null ? "" : $"WHERE file.path > $lastPath{FilePathCollation}")}
                GROUP BY file.path{FilePathCollation}
                ORDER BY file.path{FilePathCollation}
                LIMIT {FileSourceReadBatchSize};
                """;
            if (lastPath is not null) command.Parameters.AddWithValue("$lastPath", lastPath);
            var batch = new List<string>(FileSourceReadBatchSize);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                batch.Add(reader.GetString(0));
            }

            return batch;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static readonly string ManagedPathQuery = ManagedPathLookup("$path");
    private static readonly string RequestedPathLookup = ManagedPathLookup("requested.path");

    private static string ManagedPathLookup(string pathExpression) => $"""
        SELECT 1 FROM {FileSourceTable} AS file
        INNER JOIN {FileSourceScanTable} AS scan
            ON scan.source = file.source AND scan.generation = file.scan_generation
        WHERE file.path = {pathExpression}{FilePathCollation}
        LIMIT 1
        """;

    public async Task<bool> ContainsManagedFilePathAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            await using var command = connection.CreateCommand();
            command.CommandText = ManagedPathQuery;
            command.Parameters.AddWithValue("$path", path);
            return await command.ExecuteScalarAsync(cancellationToken) is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool ContainsManagedFilePath(string path)
    {
        try
        {
            // History and pins only need the committed manifest. Never initialize vec0 or
            // wait on the writer gate from the UI thread, even on the first lookup.
            using var connection = new SqliteConnection(_manifestReader);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = ManagedPathQuery;
            command.Parameters.AddWithValue("$path", path);
            return command.ExecuteScalar() is not null;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    internal HashSet<string> ReadManagedFileMatches(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var matches = new HashSet<string>(FilePathComparer);
        if (paths.Count == 0) return matches;
        try
        {
            // Same private, committed manifest as history and pins. Only multi-page reads need
            // an explicit read transaction to keep a single generation across statements.
            using var connection = new SqliteConnection(_manifestReader);
            connection.Open();
            using var transaction = paths.Count > FileSourceReadBatchSize ? connection.BeginTransaction(deferred: true) : null;
            for (var start = 0; start < paths.Count; start += FileSourceReadBatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(paths.Count - start, FileSourceReadBatchSize);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"""
                    WITH requested(idx, path) AS (VALUES {RequestedPaths(count)})
                    SELECT idx FROM requested WHERE EXISTS ({RequestedPathLookup});
                    """;
                for (var i = 0; i < count; i++)
                    command.Parameters.AddWithValue(PathParameters[i], paths[start + i]);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    matches.Add(paths[start + reader.GetInt32(0)]);
                }
            }
            transaction?.Commit();
        }
        catch (SqliteException)
        {
            // A missing or unreadable manifest is a miss, not permission to use orphan vectors.
            matches.Clear();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return matches;
    }

    public async Task<(int Total, int Documents, int Images)> GetManagedFileCountsAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT
                    COUNT(*),
                    COALESCE(SUM(CASE WHEN lower(path) LIKE '%.txt'
                                           OR lower(path) LIKE '%.md'
                                           OR lower(path) LIKE '%.pdf'
                                           OR lower(path) LIKE '%.doc'
                                           OR lower(path) LIKE '%.docx'
                                           OR lower(path) LIKE '%.xls'
                                           OR lower(path) LIKE '%.xlsx'
                                           OR lower(path) LIKE '%.ppt'
                                           OR lower(path) LIKE '%.pptx' THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN lower(path) LIKE '%.jpg'
                                           OR lower(path) LIKE '%.jpeg'
                                           OR lower(path) LIKE '%.png'
                                           OR lower(path) LIKE '%.bmp'
                                           OR lower(path) LIKE '%.webp' THEN 1 ELSE 0 END), 0)
                FROM (
                    SELECT file.path
                    FROM {FileSourceTable} AS file
                    INNER JOIN {FileSourceScanTable} AS scan
                        ON scan.source = file.source
                       AND scan.generation = file.scan_generation
                    GROUP BY file.path{FilePathCollation}
                );
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? (Convert.ToInt32(reader.GetValue(0)), Convert.ToInt32(reader.GetValue(1)), Convert.ToInt32(reader.GetValue(2)))
                : (0, 0, 0);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task UpsertTextAsync(string key, string modelId, EmbeddingVector vector, CancellationToken cancellationToken,
        FileIndexState? state = null, string? entryFingerprint = null) =>
        UpsertVectorAsync(TextVectorTable, TextMetadataTable, key, entryFingerprint, modelId, vector, TextContentKind.Entry, cancellationToken, state);

    public async Task UpsertTextChunksAsync(
        string key, string modelId, IReadOnlyList<EmbeddingVector> vectors, CancellationToken cancellationToken,
        TextContentKind contentKind = TextContentKind.Document, FileIndexState? state = null)
    {
        ArgumentNullException.ThrowIfNull(vectors);
        ArgumentOutOfRangeException.ThrowIfZero(vectors.Count);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, requireVector: true);
            using var transaction = connection.BeginTransaction();
            await DeleteMappedVectorAsync(connection, transaction, TextVectorTable, TextMetadataTable, "key", key, cancellationToken);
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            // All previous chunks were removed above. Capture the vec0 row id before any other insert.
            insert.CommandText = $"""
                INSERT INTO {TextVectorTable}(model_id, embedding) VALUES($modelId, $vector);
                INSERT INTO {TextMetadataTable}(key, chunk_index, model_id, dimensions, vector_rowid, content_kind, updated_at)
                VALUES($key, $chunk, $modelId, {EmbeddingGemmaEmbeddingService.VectorDimensions}, last_insert_rowid(), $kind, unixepoch());
                """;
            insert.Parameters.AddWithValue("$modelId", modelId);
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$kind", (int)contentKind);
            var chunk = insert.Parameters.Add("$chunk", SqliteType.Integer);
            var embedding = insert.Parameters.Add("$vector", SqliteType.Blob);
            if (vectors.Count > 1) insert.Prepare();
            for (var i = 0; i < vectors.Count; i++)
            {
                chunk.Value = i;
                embedding.Value = vectors[i].Bytes;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            if (state is not null) await WriteFileStateAsync(connection, transaction, state, cancellationToken);
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task UpsertImageAsync(
        string path,
        string fingerprint,
        string modelId,
        EmbeddingVector vector,
        CancellationToken cancellationToken,
        FileIndexState? state = null) =>
        UpsertVectorAsync(ImageVectorTable, ImageMetadataTable, path, fingerprint, modelId, vector, null, cancellationToken, state);

    private static string RequestedPaths(int count) =>
        string.Join(',', PathParameters.Take(count).Select((name, i) => $"({i},{name})"));

    private static string FileStateQuery(IndexFileKind kind, int count)
    {
        var (table, key) = kind == IndexFileKind.Document ? (TextMetadataTable, "key") : (ImageMetadataTable, "path");
        return $"""
            WITH requested(idx, path) AS (VALUES {RequestedPaths(count)})
            SELECT r.idx, s.length, s.last_write_utc_ticks, s.content_hash, s.ocr_completed, s.ocr_model_id,
                   EXISTS (SELECT 1 FROM {table} m WHERE m.{key} = r.path AND m.model_id = $model)
            FROM requested r JOIN {FileStateTable} s ON s.path = r.path AND s.file_kind = $kind;
            """;
    }

    internal async Task<(FileIndexState? State, bool HasVector)[]> ReadFileStatesAsync(
        IReadOnlyList<string> paths, int start, IndexFileKind kind, string modelId, CancellationToken cancellationToken)
    {
        var count = Math.Min(FileSourceReadBatchSize, paths.Count - start);
        var page = new (FileIndexState? State, bool HasVector)[count];
        if (count == 0) return page;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            await using var command = connection.CreateCommand();
            // Keep the original path strings and order, including aliases under SQLite's path collation.
            command.CommandText = count != FileSourceReadBatchSize ? FileStateQuery(kind, count)
                : kind == IndexFileKind.Document ? DocumentPageQuery : ImagePageQuery;
            for (var i = 0; i < count; i++)
                command.Parameters.AddWithValue(PathParameters[i], paths[start + i]);
            command.Parameters.AddWithValue("$kind", (int)kind);
            command.Parameters.AddWithValue("$model", modelId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var i = reader.GetInt32(0);
                page[i] = (new FileIndexState(paths[start + i], kind, reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetString(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetString(5)),
                    _vectorAvailable && reader.GetBoolean(6));
            }
            return page;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<FileIndexState?> GetFileStateAsync(
        string path,
        IndexFileKind kind,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT length, last_write_utc_ticks, content_hash, ocr_completed, ocr_model_id
                FROM {FileStateTable}
                WHERE path = $path AND file_kind = $kind;
                """;
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$kind", (int)kind);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return new FileIndexState(
                path,
                kind,
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.IsDBNull(4) ? null : reader.GetString(4));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertFileStateAsync(FileIndexState state, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            await WriteFileStateAsync(connection, null, state, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task WriteFileStateAsync(SqliteConnection connection, SqliteTransaction? transaction,
        FileIndexState state, CancellationToken cancellationToken, bool staging = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
                INSERT INTO {(staging ? "temp.index_rebuild_states" : FileStateTable)}(
                    path, file_kind, length, last_write_utc_ticks, content_hash, ocr_completed, ocr_model_id, updated_at)
                VALUES($path, $kind, $length, $lastWriteUtcTicks, $contentHash, $ocrCompleted, $ocrModelId, unixepoch())
                ON CONFLICT(path) DO UPDATE SET
                    file_kind = excluded.file_kind,
                    length = excluded.length,
                    last_write_utc_ticks = excluded.last_write_utc_ticks,
                    content_hash = excluded.content_hash,
                    ocr_completed = excluded.ocr_completed,
                    ocr_model_id = excluded.ocr_model_id,
                    updated_at = excluded.updated_at;
                """;
        command.Parameters.AddWithValue("$path", state.Path);
        command.Parameters.AddWithValue("$kind", (int)state.Kind);
        command.Parameters.AddWithValue("$length", state.Length);
        command.Parameters.AddWithValue("$lastWriteUtcTicks", state.LastWriteUtcTicks);
        command.Parameters.AddWithValue("$contentHash", state.ContentHash);
        command.Parameters.AddWithValue("$ocrCompleted", state.OcrCompleted ? 1 : 0);
        command.Parameters.AddWithValue("$ocrModelId", (object?)state.OcrModelId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<bool> HasTextVectorAsync(string key, string modelId, CancellationToken cancellationToken,
        string? entryFingerprint = null) =>
        HasVectorAsync(TextMetadataTable, "key", key, modelId, cancellationToken, entryFingerprint);

    private static string EntryMatchesQuery(int count)
    {
        var values = string.Join(',', Enumerable.Range(0, count)
            .Select(i => $"({i},{PathParameters[2 * i]},{PathParameters[2 * i + 1]})"));
        return $"""
            WITH requested(idx, key, stamp) AS (VALUES {values})
            SELECT idx FROM requested r WHERE EXISTS (
                SELECT 1 FROM {TextMetadataTable} m
                WHERE m.key = r.key AND m.model_id = $model AND m.entry_fingerprint = r.stamp);
            """;
    }

    internal async Task<bool[]> ReadEntryMatchesAsync(
        IReadOnlyList<(string Key, string Fingerprint)> entries, string modelId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(entries.Count, EntryBatchSize);
        var current = new bool[entries.Count];
        if (entries.Count == 0) return current;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            if (!_vectorAvailable) return current;
            using var command = connection.CreateCommand();
            command.CommandText = entries.Count == EntryBatchSize ? EntryBatchQuery : EntryMatchesQuery(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                command.Parameters.AddWithValue(PathParameters[2 * i], entries[i].Key);
                command.Parameters.AddWithValue(PathParameters[2 * i + 1], entries[i].Fingerprint);
            }
            command.Parameters.AddWithValue("$model", modelId);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) current[reader.GetInt32(0)] = true;
            return current;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<bool> HasImageVectorAsync(string path, string modelId, CancellationToken cancellationToken) =>
        HasVectorAsync(ImageMetadataTable, "path", path, modelId, cancellationToken);

    public Task<IReadOnlyList<VectorMatch>> SearchImagesAsync(
        string modelId,
        EmbeddingVector query,
        int maximumResults,
        CancellationToken cancellationToken) =>
        SearchAsync(ImageVectorTable, ImageMetadataTable, "path", modelId, query, maximumResults, cancellationToken);

    public Task<IReadOnlyList<VectorMatch>> SearchTextAsync(
        string modelId,
        EmbeddingVector query,
        int maximumResults,
        CancellationToken cancellationToken) =>
        SearchAsync(TextVectorTable, TextMetadataTable, "key", modelId, query, maximumResults, cancellationToken);

    public async Task<bool> IsCurrentImageAsync(
        string path,
        string fingerprint,
        string modelId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            if (!_vectorAvailable) return false;
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT 1 FROM {ImageMetadataTable}
                WHERE path = $path AND fingerprint = $fingerprint AND model_id = $modelId;
                """;
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$fingerprint", fingerprint);
            command.Parameters.AddWithValue("$modelId", modelId);
            return await command.ExecuteScalarAsync(cancellationToken) is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> HasVectorAsync(
        string metadataTable,
        string keyColumn,
        string key,
        string modelId,
        CancellationToken cancellationToken,
        string? entryFingerprint = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            if (!_vectorAvailable) return false;
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT 1 FROM {metadataTable} WHERE {keyColumn} = $key AND model_id = $modelId";
            if (entryFingerprint is not null)
            {
                command.CommandText += " AND entry_fingerprint = $fingerprint";
                command.Parameters.AddWithValue("$fingerprint", entryFingerprint);
            }
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$modelId", modelId);
            return await command.ExecuteScalarAsync(cancellationToken) is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TryCopyDocumentTextForContentHashAsync(
        FileIndexState destination, string modelId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, requireVector: true);
            return await TryCopyTextVectorForContentHashCoreAsync(connection, destination, modelId, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<bool> TryCopyTextVectorForContentHashCoreAsync(
        SqliteConnection connection, FileIndexState destination, string modelId, CancellationToken cancellationToken)
    {
        var destinationKey = destination.Path;
        using var transaction = connection.BeginTransaction();
        string? sourceKey = null;
        await using (var source = connection.CreateCommand())
        {
            source.Transaction = transaction;
            source.CommandText = $"""
                SELECT DISTINCT metadata.key
                FROM {FileStateTable} AS state
                INNER JOIN {TextMetadataTable} AS metadata ON metadata.key = state.path
                INNER JOIN {TextVectorTable} AS vector ON vector.rowid = metadata.vector_rowid
                WHERE state.content_hash = $contentHash
                  AND metadata.model_id = $modelId
                  AND vector.model_id = $modelId
                  AND metadata.content_kind = {(int)TextContentKind.Document}
                  AND metadata.key <> $destinationKey
                """;
            source.Parameters.AddWithValue("$contentHash", destination.ContentHash);
            source.Parameters.AddWithValue("$modelId", modelId);
            source.Parameters.AddWithValue("$destinationKey", destinationKey);
            await using var reader = await source.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // Titled documents with the same body can have different embeddings.
                var candidate = reader.GetString(0);
                if (!Path.GetFileName(candidate.AsSpan()).SequenceEqual(Path.GetFileName(destinationKey.AsSpan()))) continue;
                sourceKey = candidate;
                break;
            }
        }

        if (sourceKey is null)
        {
            return false;
        }

        await DeleteMappedVectorAsync(
            connection,
            transaction,
            TextVectorTable,
            TextMetadataTable,
            "key",
            destinationKey,
            cancellationToken);
        var sourceChunks = new List<(long RowId, int ChunkIndex)>();
        await using (var source = connection.CreateCommand())
        {
            source.Transaction = transaction;
            source.CommandText = $"""
                SELECT vector_rowid, chunk_index FROM {TextMetadataTable}
                WHERE key = $key AND model_id = $modelId AND content_kind = {(int)TextContentKind.Document}
                ORDER BY chunk_index;
                """;
            source.Parameters.AddWithValue("$key", sourceKey);
            source.Parameters.AddWithValue("$modelId", modelId);
            await using var reader = await source.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                sourceChunks.Add((reader.GetInt64(0), reader.GetInt32(1)));
        }
        // A cross-chunk copy alternates reads and writes between two 3 MiB vec0 chunks.
        // Restore the regular budget even if the caller cancels or a source row is missing.
        var expandCache = sourceChunks.Count > 1;
        try
        {
            if (expandCache)
                await ExecuteInTransactionAsync(connection, transaction, "PRAGMA main.cache_size = -8192;", cancellationToken);
            await using var copy = connection.CreateCommand();
            copy.Transaction = transaction;
            copy.CommandText = $"""
                INSERT INTO {TextVectorTable}(model_id, embedding)
                SELECT $modelId, embedding FROM {TextVectorTable} WHERE rowid = $rowId AND model_id = $modelId;
                INSERT INTO {TextMetadataTable}(key, chunk_index, model_id, dimensions, vector_rowid, content_kind, updated_at)
                SELECT $key, $chunk, $modelId, {EmbeddingGemmaEmbeddingService.VectorDimensions}, last_insert_rowid(),
                       {(int)TextContentKind.Document}, unixepoch() WHERE changes() = 1;
                """;
            copy.Parameters.AddWithValue("$modelId", modelId);
            copy.Parameters.AddWithValue("$key", destinationKey);
            var row = copy.Parameters.Add("$rowId", SqliteType.Integer);
            var chunk = copy.Parameters.Add("$chunk", SqliteType.Integer);
            if (expandCache) copy.Prepare();
            foreach (var (rowId, chunkIndex) in sourceChunks)
            {
                row.Value = rowId;
                chunk.Value = chunkIndex;
                if (await copy.ExecuteNonQueryAsync(cancellationToken) != 2)
                    throw new InvalidOperationException("The source vector no longer exists.");
            }
        }
        finally
        {
            if (expandCache)
                await ExecuteInTransactionAsync(connection, transaction, VectorPageCache, CancellationToken.None);
        }
        await WriteFileStateAsync(connection, transaction, destination, cancellationToken);
        transaction.Commit();
        return true;
    }

    public async Task<bool> TryCopyImageVectorForContentHashAsync(
        FileIndexState destination, string modelId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, requireVector: true);
            using var transaction = connection.BeginTransaction();
            var destinationPath = destination.Path;
            long? sourceRowId;
            await using (var source = connection.CreateCommand())
            {
                source.Transaction = transaction;
                source.CommandText = $"""
                    SELECT metadata.vector_rowid
                    FROM {FileStateTable} AS state
                    INNER JOIN {ImageMetadataTable} AS metadata ON metadata.path = state.path
                    WHERE state.file_kind = $kind
                      AND state.content_hash = $contentHash
                      AND metadata.model_id = $modelId
                      AND metadata.path <> $destinationPath
                    LIMIT 1;
                    """;
                source.Parameters.AddWithValue("$kind", (int)IndexFileKind.Image);
                source.Parameters.AddWithValue("$contentHash", destination.ContentHash);
                source.Parameters.AddWithValue("$modelId", modelId);
                source.Parameters.AddWithValue("$destinationPath", destinationPath);
                sourceRowId = await source.ExecuteScalarAsync(cancellationToken) is { } value && value is not DBNull
                    ? Convert.ToInt64(value)
                    : null;
            }

            if (sourceRowId is null)
            {
                return false;
            }

            await DeleteMappedVectorAsync(
                connection,
                transaction,
                ImageVectorTable,
                ImageMetadataTable,
                "path",
                destinationPath,
                cancellationToken);
            var vectorRowId = await CopyVectorAsync(
                connection,
                transaction,
                ImageVectorTable,
                modelId,
                sourceRowId.Value,
                cancellationToken);
            await UpsertMetadataAsync(
                connection,
                transaction,
                ImageMetadataTable,
                "path",
                destinationPath,
                destination.ImageFingerprint,
                modelId,
                EmbeddingGemmaEmbeddingService.VectorDimensions,
                vectorRowId,
                null,
                cancellationToken);
            await WriteFileStateAsync(connection, transaction, destination, cancellationToken);
            transaction.Commit();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            if (_vectorAvailable)
            {
                await DeleteMappedVectorAsync(connection, transaction, TextVectorTable, TextMetadataTable, "key", key, cancellationToken);
                await DeleteMappedVectorAsync(connection, transaction, ImageVectorTable, ImageMetadataTable, "path", key, cancellationToken);
            }
            else
            {
                await ExecuteInTransactionAsync(connection, transaction,
                    $"DELETE FROM {TextMetadataTable} WHERE key = $key; DELETE FROM {ImageMetadataTable} WHERE path = $key;",
                    cancellationToken, ("$key", key));
            }
            await using var stateDelete = connection.CreateCommand();
            stateDelete.Transaction = transaction;
            stateDelete.CommandText = $"DELETE FROM {FileStateTable} WHERE path = $path;";
            stateDelete.Parameters.AddWithValue("$path", key);
            await stateDelete.ExecuteNonQueryAsync(cancellationToken);
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void DeleteIfUnreferenced(string key, CancellationToken cancellationToken = default)
    {
        _gate.Wait(cancellationToken);
        try
        {
            using var connection = OpenAsync(cancellationToken).GetAwaiter().GetResult();
            using var transaction = connection.BeginTransaction();
            using (var managed = connection.CreateCommand())
            {
                managed.Transaction = transaction;
                managed.CommandText = ManagedPathQuery;
                managed.Parameters.AddWithValue("$path", key);
                if (managed.ExecuteScalar() is not null)
                {
                    transaction.Rollback();
                    return;
                }
            }

            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = (_vectorAvailable ? $"""
                DELETE FROM {TextVectorTable}
                WHERE rowid IN (SELECT vector_rowid FROM {TextMetadataTable} WHERE key = $key);
                DELETE FROM {ImageVectorTable}
                WHERE rowid IN (SELECT vector_rowid FROM {ImageMetadataTable} WHERE path = $key);
                """ : "") + $"""
                DELETE FROM {TextMetadataTable} WHERE key = $key;
                DELETE FROM {ImageMetadataTable} WHERE path = $key;
                DELETE FROM {FileStateTable} WHERE path = $key;
                """;
            delete.Parameters.AddWithValue("$key", key);
            delete.ExecuteNonQuery();
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(IndexRebuildScope scope, CancellationToken cancellationToken)
    {
        await using var empty = await BeginRebuildAsync(cancellationToken);
        await empty.CommitAsync(scope, static () => true, cancellationToken);
    }

    internal async Task<Rebuild> BeginRebuildAsync(CancellationToken cancellationToken)
    {
        if (!await IsVectorAvailableAsync(cancellationToken)) throw new PlatformNotSupportedException(VectorUnavailableMessage);
        // A private connection owns the scratch tables. No main-database transaction spans inference.
        var connection = await OpenAsync(cancellationToken, requireVector: true, pooling: false);
        try
        {
            await ExecuteAsync(connection, $"""
                CREATE TEMP TABLE index_rebuild_vectors(
                    key TEXT NOT NULL{FilePathCollation}, chunk_index INTEGER NOT NULL,
                    model_id TEXT NOT NULL, embedding BLOB NOT NULL, content_kind INTEGER, fingerprint TEXT,
                    channel INTEGER NOT NULL, PRIMARY KEY(key, chunk_index, channel)
                );
                CREATE TEMP TABLE index_rebuild_states AS SELECT * FROM {FileStateTable} WHERE 0;
                CREATE UNIQUE INDEX temp.rebuild_path ON index_rebuild_states(path);
                """, cancellationToken);
            return new Rebuild(this, connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal sealed class Rebuild(IndexVectorStore store, SqliteConnection connection) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => connection.DisposeAsync();

        internal async Task StageAsync(string key, string modelId, IReadOnlyList<EmbeddingVector> vectors,
            TextContentKind? kind, FileIndexState? state, CancellationToken token, string? entryFingerprint = null)
        {
            ArgumentOutOfRangeException.ThrowIfZero(vectors.Count);
            var channel = kind is null ? 1 : 0;
            using var transaction = connection.BeginTransaction(deferred: true);
            // A foreground pause can retry an entire batch, including a shorter document.
            await ExecuteInTransactionAsync(connection, transaction,
                "DELETE FROM temp.index_rebuild_vectors WHERE key = $key AND channel = $channel;",
                token, ("$key", key), ("$channel", channel));
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO temp.index_rebuild_vectors(key, chunk_index, model_id, embedding, content_kind, fingerprint, channel)
                VALUES ($key, $chunk, $model, $embedding, $kind, $fingerprint, $channel);
                """;
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$model", modelId);
            insert.Parameters.AddWithValue("$kind", kind is null ? DBNull.Value : (int)kind);
            insert.Parameters.AddWithValue("$fingerprint", (object?)(kind is null ? state?.ImageFingerprint : entryFingerprint) ?? DBNull.Value);
            insert.Parameters.AddWithValue("$channel", channel);
            var chunk = insert.Parameters.Add("$chunk", SqliteType.Integer);
            var embedding = insert.Parameters.Add("$embedding", SqliteType.Blob);
            if (vectors.Count > 1) insert.Prepare();
            for (var i = 0; i < vectors.Count; i++)
            {
                chunk.Value = i;
                embedding.Value = vectors[i].Bytes;
                await insert.ExecuteNonQueryAsync(token);
            }
            if (state is not null) await WriteFileStateAsync(connection, transaction, state, token, staging: true);
            transaction.Commit();
        }

        internal async Task CommitAsync(IndexRebuildScope scope, Func<bool> canCommit, CancellationToken token)
        {
            var documents = scope is IndexRebuildScope.All or IndexRebuildScope.Files or IndexRebuildScope.Documents;
            var images = scope is IndexRebuildScope.All or IndexRebuildScope.Files or IndexRebuildScope.Images;
            if (!documents && !images) return;
            await store._gate.WaitAsync(token);
            try
            {
                if (!canCommit()) return;
                using var transaction = connection.BeginTransaction();
                if (images)
                {
                    await DeleteMappedVectorsAsync(connection, transaction, ImageVectorTable, ImageMetadataTable, "1", token);
                    await DeleteMappedVectorsAsync(connection, transaction, TextVectorTable, TextMetadataTable,
                        $"content_kind = {(int)TextContentKind.ImageOcr}", token);
                    await ExecuteInTransactionAsync(connection, transaction, $"""
                        DELETE FROM {FileStateTable} WHERE file_kind = {(int)IndexFileKind.Image};
                        INSERT INTO {ImageVectorTable}(rowid, model_id, embedding)
                            SELECT rowid, model_id, embedding FROM temp.index_rebuild_vectors WHERE channel = 1;
                        INSERT INTO {ImageMetadataTable}(path, fingerprint, model_id, dimensions, vector_rowid, updated_at)
                            SELECT key, fingerprint, model_id, length(embedding)/4, rowid, unixepoch()
                            FROM temp.index_rebuild_vectors WHERE channel = 1;
                        """, token);
                }
                if (documents)
                {
                    await DeleteMappedVectorsAsync(connection, transaction, TextVectorTable, TextMetadataTable,
                        $"content_kind IN ({(int)TextContentKind.Entry}, {(int)TextContentKind.Document})", token);
                    // A documents-only rebuild must not reuse a surviving OCR row id.
                    await ExecuteInTransactionAsync(connection, transaction, $"""
                        DELETE FROM {FileStateTable} WHERE file_kind = {(int)IndexFileKind.Document};
                        CREATE TEMP TABLE index_rebuild_offset AS SELECT coalesce(max(vector_rowid), 0) AS base FROM {TextMetadataTable};
                        INSERT INTO {TextVectorTable}(rowid, model_id, embedding)
                            SELECT v.rowid + base, model_id, embedding FROM temp.index_rebuild_vectors v, temp.index_rebuild_offset WHERE channel = 0;
                        INSERT INTO {TextMetadataTable}(key, chunk_index, model_id, dimensions, vector_rowid, content_kind, entry_fingerprint, updated_at)
                            SELECT key, chunk_index, model_id, length(embedding)/4, v.rowid + base, content_kind, fingerprint, unixepoch()
                            FROM temp.index_rebuild_vectors v, temp.index_rebuild_offset WHERE channel = 0;
                        DROP TABLE temp.index_rebuild_offset;
                        """, token);
                }
                await ExecuteInTransactionAsync(connection, transaction, $"""
                    INSERT INTO {FileStateTable} SELECT * FROM temp.index_rebuild_states
                    WHERE ($documents AND file_kind = {(int)IndexFileKind.Document}) OR ($images AND file_kind = {(int)IndexFileKind.Image});
                    """, token, ("$documents", documents), ("$images", images));
                if (!canCommit()) return;
                token.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            finally { store._gate.Release(); }
        }
    }

    public async Task RemoveMatchingPathsAsync(Func<string, bool> matches, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(matches);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            var matchingPaths = new List<string>();
            await using (var paths = connection.CreateCommand())
            {
                paths.CommandText = $"""
                    SELECT path FROM {FileSourceTable}
                    UNION SELECT path FROM {FileSourceStagingTable}
                    UNION SELECT key FROM {TextMetadataTable}
                    UNION SELECT path FROM {ImageMetadataTable}
                    UNION SELECT path FROM {FileStateTable};
                    """;
                await using var reader = await paths.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = reader.GetString(0);
                    if (matches(path))
                    {
                        matchingPaths.Add(path);
                    }
                }
            }

            if (matchingPaths.Count == 0)
            {
                return;
            }

            using var transaction = connection.BeginTransaction();
            await ExecuteInTransactionAsync(connection, transaction,
                $"CREATE TEMP TABLE IF NOT EXISTS index_ignored_paths(path TEXT{FilePathCollation} PRIMARY KEY); DELETE FROM index_ignored_paths;",
                cancellationToken);
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT OR IGNORE INTO index_ignored_paths(path) VALUES($path);";
                var pathParameter = insert.Parameters.Add("$path", SqliteType.Text);
                foreach (var path in matchingPaths)
                {
                    pathParameter.Value = path;
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            if (_vectorAvailable)
            {
                await ExecuteInTransactionAsync(connection, transaction, $"""
                    DELETE FROM {TextVectorTable}
                    WHERE rowid IN (SELECT vector_rowid FROM {TextMetadataTable}
                                    WHERE key{FilePathCollation} IN (SELECT path FROM index_ignored_paths));
                    DELETE FROM {ImageVectorTable}
                    WHERE rowid IN (SELECT vector_rowid FROM {ImageMetadataTable}
                                    WHERE path{FilePathCollation} IN (SELECT path FROM index_ignored_paths));
                    """, cancellationToken);
            }
            await ExecuteInTransactionAsync(connection, transaction, $"""
                DELETE FROM {TextMetadataTable}
                WHERE key{FilePathCollation} IN (SELECT path FROM index_ignored_paths);
                DELETE FROM {ImageMetadataTable}
                WHERE path{FilePathCollation} IN (SELECT path FROM index_ignored_paths);
                DELETE FROM {FileStateTable}
                WHERE path{FilePathCollation} IN (SELECT path FROM index_ignored_paths);
                DELETE FROM {FileSourceTable}
                WHERE path{FilePathCollation} IN (SELECT path FROM index_ignored_paths);
                DELETE FROM {FileSourceStagingTable}
                WHERE path{FilePathCollation} IN (SELECT path FROM index_ignored_paths);
                """, cancellationToken);
            transaction.Commit();
            Interlocked.Increment(ref _managedFileSourceVersion);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            if (_vectorAvailable)
                await ExecuteInTransactionAsync(connection, transaction,
                    $"DELETE FROM {TextVectorTable}; DELETE FROM {ImageVectorTable};", cancellationToken);
            await ExecuteInTransactionAsync(connection, transaction, $"""
                DELETE FROM {TextMetadataTable};
                DELETE FROM {ImageMetadataTable};
                DELETE FROM {FileStateTable};
                DELETE FROM {FileSourceStagingTable};
                DELETE FROM {FileSourceScanTable};
                DELETE FROM {FileSourceTable};
                """, cancellationToken);
            transaction.Commit();
            _fileSourceGeneration = 0;
            Interlocked.Increment(ref _fileSourceResetGeneration);
            Interlocked.Increment(ref _managedFileSourceVersion);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(int TextVectors, int ImageVectors)> GetCountsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, loadVector: false);
            if (!_vectorAvailable) return (0, 0);
            return (
                await CountAsync(connection, TextMetadataTable, cancellationToken),
                await CountAsync(connection, ImageMetadataTable, cancellationToken));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UpsertVectorAsync(
        string vectorTable,
        string metadataTable,
        string key,
        string? fingerprint,
        string modelId,
        EmbeddingVector vector,
        TextContentKind? textContentKind,
        CancellationToken cancellationToken,
        FileIndexState? state)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken, requireVector: true);
            using var transaction = connection.BeginTransaction();
            var keyColumn = metadataTable == ImageMetadataTable ? "path" : "key";
            await DeleteMappedVectorAsync(connection, transaction, vectorTable, metadataTable, keyColumn, key, cancellationToken);
            var vectorRowId = await InsertVectorAsync(connection, transaction, vectorTable, modelId, vector, cancellationToken);
            await UpsertMetadataAsync(
                connection,
                transaction,
                metadataTable,
                keyColumn,
                key,
                fingerprint,
                modelId,
                vector.Values.Length,
                vectorRowId,
                textContentKind,
                cancellationToken);
            if (state is not null) await WriteFileStateAsync(connection, transaction, state, cancellationToken);
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<VectorMatch>> SearchAsync(
        string vectorTable,
        string metadataTable,
        string keyColumn,
        string modelId,
        EmbeddingVector query,
        int maximumResults,
        CancellationToken cancellationToken)
    {
        if (maximumResults <= 0) return [];
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            if (!_vectorAvailable) return [];
            await using var command = connection.CreateCommand();
            var text = metadataTable == TextMetadataTable;
            var fingerprint = text ? "metadata.entry_fingerprint" : "NULL";
            // With a single MIN, SQLite takes the bare metadata columns from a minimum-distance row.
            var contentChunk = text
                ? $"CASE WHEN metadata.content_kind = {(int)TextContentKind.Document} THEN metadata.chunk_index END"
                : "NULL";
            command.Parameters.Add("$queryVector", SqliteType.Blob).Value = query.Bytes;
            command.Parameters.AddWithValue("$modelId", modelId);
            command.Parameters.AddWithValue("$dimensions", query.Values.Length);
            double boundaryDistance = 0;
            var matches = new List<VectorMatch>();
            var keys = new HashSet<string>(FilePathComparer);
            if (maximumResults <= MaximumVectorCandidates)
            {
                // Every MATCH scans the partition. Budget for duplicate chunks up front, using
                // the covering (key, chunk_index) index; images already have one row per file.
                var candidates = maximumResults;
                if (text && maximumResults > 1 && maximumResults < MaximumVectorCandidates)
                {
                    command.CommandText = $"""
                        SELECT COUNT(*) FROM (SELECT 1 FROM {TextMetadataTable}
                            WHERE chunk_index > 0 LIMIT {MaximumVectorCandidates - maximumResults});
                        """;
                    candidates += Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                }
                command.Parameters.AddWithValue("$candidates", candidates);
                command.CommandText = $"""
                    SELECT metadata.{keyColumn}, MIN(vectors.distance) AS distance, {fingerprint}, COUNT(*), {contentChunk}
                    FROM {vectorTable} AS vectors
                    LEFT JOIN {metadataTable} AS metadata ON metadata.vector_rowid = vectors.rowid
                      AND metadata.dimensions = $dimensions AND metadata.model_id = $modelId
                    WHERE vectors.embedding MATCH $queryVector AND k = $candidates
                      AND vectors.model_id = $modelId
                    GROUP BY metadata.{keyColumn}
                    ORDER BY distance, metadata.{keyColumn};
                    """;
                var rows = await ReadMatchesAsync();
                if (matches.Count == maximumResults || rows < candidates) return matches;
            }

            StringBuilder? exclude = null;
            if (matches.Count > 0)
            {
                // vec0 caps k, and SQLite NOCASE covers fewer aliases than OrdinalIgnoreCase.
                // The best chunk of every returned key is final. Score only the remaining keys.
                exclude = new StringBuilder($"AND metadata.{keyColumn} NOT IN (");
                for (var i = 0; i < matches.Count; i++)
                {
                    if (i != 0) exclude.Append(',');
                    var parameter = $"$skip{i}";
                    exclude.Append(parameter);
                    command.Parameters.AddWithValue(parameter, matches[i].Key);
                }
                exclude.Append(')');
            }
            var boundaryOnly = false;
            if (text && maximumResults <= MaximumVectorCandidates && matches.Count > 0)
            {
                // A dominant document filled the first window. Restrict one more KNN scan to
                // mapped rows of the remaining keys instead of fetching every embedding by rowid.
                cancellationToken.ThrowIfCancellationRequested();
                // Compute the cutoff before grouping: a competing MAX in the group could select
                // the worst chunk's metadata instead of the winner's.
                command.CommandText = $"""
                    WITH candidates AS (
                        SELECT metadata.key, vectors.distance, metadata.entry_fingerprint,
                               {contentChunk} AS content_chunk, MAX(vectors.distance) OVER () AS boundary
                        FROM {vectorTable} AS vectors
                        CROSS JOIN {metadataTable} AS metadata ON metadata.vector_rowid = vectors.rowid
                        WHERE vectors.embedding MATCH $queryVector AND k = {MaximumVectorCandidates}
                          AND vectors.model_id = $modelId AND vectors.rowid IN (
                              SELECT metadata.vector_rowid FROM {metadataTable} AS metadata
                              WHERE metadata.model_id = $modelId AND metadata.dimensions = $dimensions {exclude})
                          AND metadata.model_id = $modelId AND metadata.dimensions = $dimensions {exclude}
                    )
                    SELECT key, MIN(distance) AS best_distance, entry_fingerprint, COUNT(*), content_chunk, boundary
                    FROM candidates GROUP BY key ORDER BY best_distance, key;
                    """;
                var firstCount = matches.Count;
                var rows = await ReadMatchesAsync(filtered: true);
                if (matches.Count < maximumResults && rows < MaximumVectorCandidates) return matches;
                var floor = 1d - boundaryDistance;
                if (matches.Count == maximumResults)
                {
                    if (matches[^1].Score > floor) return matches;
                    // A tie may straddle k. All strictly better keys are known. Stream equal
                    // distances in key order via the metadata primary key, stopping at TopK.
                    command.Parameters.AddWithValue("$boundary", boundaryDistance);
                    boundaryOnly = true;
                }
                while (matches.Count > firstCount && matches[^1].Score == floor)
                {
                    keys.Remove(matches[^1].Key);
                    matches.RemoveAt(matches.Count - 1);
                }
            }
            command.CommandText = $"""
                SELECT metadata.{keyColumn}, MIN(vec_distance_cosine(vectors.embedding, $queryVector)) AS distance,
                       {fingerprint}, COUNT(*), {contentChunk}
                FROM {metadataTable} AS metadata
                CROSS JOIN {vectorTable} AS vectors ON vectors.rowid = metadata.vector_rowid
                WHERE vectors.model_id = $modelId AND metadata.model_id = $modelId
                  AND metadata.dimensions = $dimensions {exclude}
                GROUP BY metadata.{keyColumn}
                {(boundaryOnly ? "HAVING MIN(vec_distance_cosine(vectors.embedding, $queryVector)) = $boundary" : "")}
                ORDER BY {(boundaryOnly ? "" : "distance, ")}metadata.{keyColumn};
                """;
            await ReadMatchesAsync();
            return matches;

            async Task<int> ReadMatchesAsync(bool filtered = false)
            {
                var rows = 0;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (matches.Count < maximumResults && await reader.ReadAsync(cancellationToken))
                {
                    // Unmapped vec0 hits consume k too. Count them before skipping the NULL group.
                    if (filtered && rows == 0) boundaryDistance = reader.GetDouble(5);
                    rows += reader.GetInt32(3);
                    if (reader.IsDBNull(0)) continue;
                    var key = reader.GetString(0);
                    if (keys.Add(key))
                        matches.Add(new VectorMatch(key, 1d - reader.GetDouble(1),
                            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(4) ? null : reader.GetInt32(4)));
                }
                return rows;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task EnsureVectorDimensionsAsync(
        SqliteConnection connection, string vectorTable, string metadataTable, CancellationToken cancellationToken)
    {
        await using var schema = connection.CreateCommand();
        schema.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $table;";
        schema.Parameters.AddWithValue("$table", vectorTable);
        if (await schema.ExecuteScalarAsync(cancellationToken) is not string definition
            || Regex.IsMatch(definition, $@"embedding\s+float\s*\[\s*{EmbeddingGemmaEmbeddingService.VectorDimensions}\s*\]",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return;

        // Only derived vectors are invalidated; managed file sources and content hashes survive.
        using var transaction = connection.BeginTransaction();
        await using var reset = connection.CreateCommand();
        reset.Transaction = transaction;
        reset.CommandText = $"DROP TABLE {vectorTable}; DROP TABLE IF EXISTS {metadataTable};";
        await reset.ExecuteNonQueryAsync(cancellationToken);
        transaction.Commit();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken, bool loadVector = true,
        bool requireVector = false, bool pooling = true)
    {
        var connection = new SqliteConnection(pooling ? _connectionString :
            new SqliteConnectionStringBuilder(_connectionString) { Pooling = false }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (_vectorAvailable && (loadVector || !_initialized))
            {
                try
                {
                    if (!File.Exists(_vectorExtensionPath)) throw new DllNotFoundException(_vectorExtensionPath);
                    connection.EnableExtensions(true);
                    connection.LoadExtension(_vectorExtensionPath);
                }
                catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or SqliteException or NotSupportedException)
                {
                    _vectorAvailable = false;
                    LogManager.Logger.Warning(error, "sqlite-vec unavailable on {Rid}; retaining the lexical file index.", RuntimeInformation.RuntimeIdentifier);
                    // Without vec0 we can invalidate mappings but cannot touch virtual tables.
                    await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS index_pending_vector_cleanup(id INTEGER);", cancellationToken);
                }
                finally
                {
                    connection.EnableExtensions(false);
                }
            }
            if (requireVector && !_vectorAvailable) throw new PlatformNotSupportedException(VectorUnavailableMessage);
            // One vec0 chunk holds 1024 × 768 floats (3 MiB). The default ~2 MiB page cache
            // evicts pages of the active chunk on every insert/delete. Leave room for its metadata too.
            if (requireVector || (!_initialized && _vectorAvailable))
                await ExecuteAsync(connection, VectorPageCache, cancellationToken);
            if (!_initialized)
            {
                await ExecuteAsync(connection, "PRAGMA journal_mode = WAL;", cancellationToken);
                if (_vectorAvailable)
                {
                    await EnsureVectorDimensionsAsync(connection, TextVectorTable, TextMetadataTable, cancellationToken);
                    await EnsureVectorDimensionsAsync(connection, ImageVectorTable, ImageMetadataTable, cancellationToken);
                    await ExecuteAsync(connection, $"CREATE VIRTUAL TABLE IF NOT EXISTS {TextVectorTable} USING vec0(embedding float[{EmbeddingGemmaEmbeddingService.VectorDimensions}] distance_metric=cosine, model_id TEXT PARTITION KEY);", cancellationToken);
                    await ExecuteAsync(connection, $"CREATE VIRTUAL TABLE IF NOT EXISTS {ImageVectorTable} USING vec0(embedding float[{EmbeddingGemmaEmbeddingService.VectorDimensions}] distance_metric=cosine, model_id TEXT PARTITION KEY);", cancellationToken);
                }
                await ExecuteAsync(connection, $"""
                    CREATE TABLE IF NOT EXISTS {TextMetadataTable} (
                        key TEXT NOT NULL{FilePathCollation},
                        chunk_index INTEGER NOT NULL DEFAULT 0,
                        model_id TEXT NOT NULL,
                        dimensions INTEGER NOT NULL,
                        vector_rowid INTEGER NOT NULL,
                        content_kind INTEGER NOT NULL DEFAULT 0,
                        updated_at INTEGER NOT NULL,
                        PRIMARY KEY(key, chunk_index)
                    );
                    """, cancellationToken);
                await EnsureTextColumnAsync(connection, "content_kind", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
                if (_vectorAvailable) await EnsureTextChunksAsync(connection, cancellationToken);
                await ExecuteAsync(connection, $"""
                    CREATE TABLE IF NOT EXISTS {ImageMetadataTable} (
                        path TEXT NOT NULL PRIMARY KEY{FilePathCollation},
                        fingerprint TEXT NOT NULL,
                        model_id TEXT NOT NULL,
                        dimensions INTEGER NOT NULL,
                        vector_rowid INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    """, cancellationToken);
                await ExecuteAsync(connection, $"""
                    CREATE TABLE IF NOT EXISTS {FileStateTable} (
                        path TEXT NOT NULL PRIMARY KEY{FilePathCollation},
                        file_kind INTEGER NOT NULL,
                        length INTEGER NOT NULL,
                        last_write_utc_ticks INTEGER NOT NULL,
                        content_hash TEXT NOT NULL,
                        ocr_completed INTEGER NOT NULL DEFAULT 0,
                        ocr_model_id TEXT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    """, cancellationToken);
                await ExecuteAsync(connection, $"""
                    CREATE TABLE IF NOT EXISTS {FileSourceTable} (
                        source INTEGER NOT NULL,
                        path TEXT NOT NULL{FilePathCollation},
                        scan_generation INTEGER NOT NULL,
                        PRIMARY KEY(source, path)
                    );
                    """, cancellationToken);
                await ExecuteAsync(connection, $"""
                    CREATE TABLE IF NOT EXISTS {FileSourceScanTable} (
                        source INTEGER NOT NULL PRIMARY KEY,
                        generation INTEGER NOT NULL
                    );
                    """, cancellationToken);
                await ExecuteAsync(connection, $"""
                    CREATE TABLE IF NOT EXISTS {FileSourceStagingTable} (
                        source INTEGER NOT NULL,
                        path TEXT NOT NULL{FilePathCollation},
                        PRIMARY KEY(source, path)
                    );
                    """, cancellationToken);
                await ExecuteAsync(connection,
                    $"CREATE INDEX IF NOT EXISTS idx_{FileSourceTable}_path ON {FileSourceTable}(path);",
                    cancellationToken);
                if (OperatingSystem.IsWindows())
                {
                    if (_vectorAvailable)
                    {
                        await EnsureCaseInsensitiveTableAsync(connection, TextMetadataTable, cancellationToken);
                        await EnsureCaseInsensitiveTableAsync(connection, ImageMetadataTable, cancellationToken);
                    }
                    await EnsureCaseInsensitiveTableAsync(connection, FileStateTable, cancellationToken);
                }
                // Older chunk/collation migrations recreate the metadata table. Add the optional stamp last.
                await EnsureTextColumnAsync(connection, "entry_fingerprint", "TEXT", cancellationToken);
                // Table replacements above also drop the old lookup indexes.
                await ExecuteAsync(connection, $"""
                    CREATE INDEX IF NOT EXISTS idx_{TextMetadataTable}_vector_rowid ON {TextMetadataTable}(vector_rowid);
                    CREATE INDEX IF NOT EXISTS idx_{ImageMetadataTable}_vector_rowid ON {ImageMetadataTable}(vector_rowid);
                    CREATE INDEX IF NOT EXISTS idx_{FileStateTable}_content_hash ON {FileStateTable}(content_hash);
                    """, cancellationToken);
                // OCR is no longer indexed; retain the image/document vectors and file fingerprints.
                if (_vectorAvailable)
                {
                    using (var transaction = connection.BeginTransaction())
                    {
                        await DeleteMappedVectorsAsync(connection, transaction, TextVectorTable, TextMetadataTable,
                            $"content_kind = {(int)TextContentKind.ImageOcr}", cancellationToken);
                        transaction.Commit();
                    }
                    await using var pending = connection.CreateCommand();
                    pending.CommandText = "SELECT 1 FROM sqlite_master WHERE name = 'index_pending_vector_cleanup';";
                    if (await pending.ExecuteScalarAsync(cancellationToken) is not null)
                    {
                        await ExecuteAsync(connection, $"""
                            DELETE FROM {TextVectorTable} WHERE rowid NOT IN (SELECT vector_rowid FROM {TextMetadataTable});
                            DELETE FROM {ImageVectorTable} WHERE rowid NOT IN (SELECT vector_rowid FROM {ImageMetadataTable});
                            DROP TABLE index_pending_vector_cleanup;
                            """, cancellationToken);
                    }
                }
                await ExecuteAsync(connection, $"""
                    UPDATE {FileStateTable} SET ocr_completed = 0, ocr_model_id = NULL
                    WHERE ocr_completed <> 0 OR ocr_model_id IS NOT NULL;
                    """, cancellationToken);
                _initialized = true;
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static void ValidateFileSource(IndexSource source)
    {
        if (source is not (IndexSource.Document or IndexSource.Image or IndexSource.Manual or IndexSource.EverythingManaged))
        {
            throw new ArgumentOutOfRangeException(nameof(source), "Only managed file sources are file-backed.");
        }
    }

    private static async Task ClearFileSourceStagingAsync(
        SqliteConnection connection,
        IndexSource source,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {FileSourceStagingTable} WHERE source = $source;";
        command.Parameters.AddWithValue("$source", (int)source);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertFileSourceStagingBatchAsync(
        SqliteConnection connection,
        IndexSource source,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var values = new StringBuilder(paths.Count * 16);
        for (var index = 0; index < paths.Count; index++)
        {
            if (index > 0)
            {
                values.Append(',');
            }

            values.Append($"($source, $path{index})");
            command.Parameters.AddWithValue($"$path{index}", paths[index]);
        }

        command.CommandText = $"""
            INSERT OR IGNORE INTO {FileSourceStagingTable}(source, path)
            VALUES {values}
            """;
        command.Parameters.AddWithValue("$source", (int)source);
        await command.ExecuteNonQueryAsync(cancellationToken);
        transaction.Commit();
    }

    private async Task<bool> CompleteFileSourceScanAsync(
        SqliteConnection connection,
        IndexSource source,
        long generation,
        IReadOnlySet<string> protectedKeys,
        CancellationToken cancellationToken)
    {
        using var transaction = connection.BeginTransaction();
        var changed = await HasFileSourceChangesAsync(connection, transaction, source, cancellationToken);
        if (!changed)
        {
            await ExecuteInTransactionAsync(connection, transaction,
                $"DELETE FROM {FileSourceStagingTable} WHERE source = $source;",
                cancellationToken,
                ("$source", (int)source));
            await ExecuteInTransactionAsync(connection, transaction, $"""
                DELETE FROM {FileSourceTable}
                WHERE source = $source
                  AND NOT EXISTS (
                      SELECT 1 FROM {FileSourceScanTable} AS scan
                      WHERE scan.source = {FileSourceTable}.source
                        AND scan.generation = {FileSourceTable}.scan_generation);
                """, cancellationToken, ("$source", (int)source));
            transaction.Commit();
            return false;
        }

        await ExecuteInTransactionAsync(connection, transaction,
            $"CREATE TEMP TABLE IF NOT EXISTS index_stale_file_paths(path TEXT{FilePathCollation} PRIMARY KEY);",
            cancellationToken);
        await ExecuteInTransactionAsync(connection, transaction,
            "DELETE FROM index_stale_file_paths;", cancellationToken);

        await using (var stale = connection.CreateCommand())
        {
            stale.Transaction = transaction;
            stale.CommandText = $"""
                INSERT OR IGNORE INTO index_stale_file_paths(path)
                SELECT current.path
                FROM {FileSourceTable} AS current
                INNER JOIN {FileSourceScanTable} AS scan
                    ON scan.source = current.source
                   AND scan.generation = current.scan_generation
                WHERE current.source = $source
                  AND NOT EXISTS (
                      SELECT 1
                      FROM {FileSourceStagingTable} AS incoming
                      WHERE incoming.source = $source
                        AND incoming.path = current.path{FilePathCollation});
                """;
            stale.Parameters.AddWithValue("$source", (int)source);
            await stale.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertProtectedKeysAsync(connection, transaction, protectedKeys, cancellationToken);

        await using (var replaceSource = connection.CreateCommand())
        {
            replaceSource.Transaction = transaction;
            replaceSource.CommandText = $"""
                DELETE FROM {FileSourceTable} WHERE source = $source;
                INSERT INTO {FileSourceTable}(source, path, scan_generation)
                SELECT $source, path, $generation
                FROM {FileSourceStagingTable}
                WHERE source = $source;
                """;
            replaceSource.Parameters.AddWithValue("$source", (int)source);
            replaceSource.Parameters.AddWithValue("$generation", generation);
            await replaceSource.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var scan = connection.CreateCommand())
        {
            scan.Transaction = transaction;
            scan.CommandText = $"""
                INSERT INTO {FileSourceScanTable}(source, generation)
                VALUES($source, $generation)
                ON CONFLICT(source) DO UPDATE SET generation = excluded.generation;
                """;
            scan.Parameters.AddWithValue("$source", (int)source);
            scan.Parameters.AddWithValue("$generation", generation);
            await scan.ExecuteNonQueryAsync(cancellationToken);
        }

        await ExecuteInTransactionAsync(connection, transaction,
            $"DELETE FROM {FileSourceStagingTable} WHERE source = $source;",
            cancellationToken,
            ("$source", (int)source));

        // Remove only vectors belonging to paths that disappeared from every managed source.
        // Explicit application entries are protected so removing a file source cannot erase a
        // vector that is still intentionally searchable through the application index.
        if (_vectorAvailable) await ExecuteInTransactionAsync(connection, transaction, $"""
            DELETE FROM {TextVectorTable}
            WHERE rowid IN (
                SELECT metadata.vector_rowid
                FROM {TextMetadataTable} AS metadata
                INNER JOIN index_stale_file_paths AS stale ON stale.path = metadata.key{FilePathCollation}
                WHERE metadata.content_kind IN ({(int)TextContentKind.Entry}, {(int)TextContentKind.Document}, {(int)TextContentKind.ImageOcr})
                  AND NOT EXISTS (
                      SELECT 1 FROM {FileSourceTable} AS active
                      INNER JOIN {FileSourceScanTable} AS active_scan
                          ON active_scan.source = active.source
                         AND active_scan.generation = active.scan_generation
                      WHERE active.path = metadata.key{FilePathCollation})
                  AND NOT EXISTS (
                      SELECT 1 FROM index_protected_file_paths AS protected
                      WHERE protected.path = metadata.key{FilePathCollation})
            );
            """, cancellationToken);
        await ExecuteInTransactionAsync(connection, transaction, $"""
            DELETE FROM {TextMetadataTable}
            WHERE content_kind IN ({(int)TextContentKind.Entry}, {(int)TextContentKind.Document}, {(int)TextContentKind.ImageOcr})
              AND key IN (SELECT path FROM index_stale_file_paths)
              AND NOT EXISTS (
                  SELECT 1 FROM {FileSourceTable} AS active
                  INNER JOIN {FileSourceScanTable} AS active_scan
                      ON active_scan.source = active.source
                     AND active_scan.generation = active.scan_generation
                  WHERE active.path = {TextMetadataTable}.key{FilePathCollation})
              AND NOT EXISTS (
                  SELECT 1 FROM index_protected_file_paths AS protected
                  WHERE protected.path = {TextMetadataTable}.key{FilePathCollation});
            """, cancellationToken);
        if (_vectorAvailable) await ExecuteInTransactionAsync(connection, transaction, $"""
            DELETE FROM {ImageVectorTable}
            WHERE rowid IN (
                SELECT metadata.vector_rowid
                FROM {ImageMetadataTable} AS metadata
                INNER JOIN index_stale_file_paths AS stale ON stale.path = metadata.path{FilePathCollation}
                WHERE NOT EXISTS (
                          SELECT 1 FROM {FileSourceTable} AS active
                          INNER JOIN {FileSourceScanTable} AS active_scan
                              ON active_scan.source = active.source
                             AND active_scan.generation = active.scan_generation
                           WHERE active.path = metadata.path{FilePathCollation})
                  AND NOT EXISTS (
                          SELECT 1 FROM index_protected_file_paths AS protected
                           WHERE protected.path = metadata.path{FilePathCollation})
            );
            """, cancellationToken);
        await ExecuteInTransactionAsync(connection, transaction, $"""
            DELETE FROM {ImageMetadataTable}
            WHERE path IN (SELECT path FROM index_stale_file_paths)
              AND NOT EXISTS (
                  SELECT 1 FROM {FileSourceTable} AS active
                  INNER JOIN {FileSourceScanTable} AS active_scan
                      ON active_scan.source = active.source
                     AND active_scan.generation = active.scan_generation
                   WHERE active.path = {ImageMetadataTable}.path{FilePathCollation})
              AND NOT EXISTS (
                  SELECT 1 FROM index_protected_file_paths AS protected
                   WHERE protected.path = {ImageMetadataTable}.path{FilePathCollation});
            DELETE FROM {FileStateTable}
            WHERE path IN (SELECT path FROM index_stale_file_paths)
              AND NOT EXISTS (
                  SELECT 1 FROM {FileSourceTable} AS active
                  INNER JOIN {FileSourceScanTable} AS active_scan
                      ON active_scan.source = active.source
                     AND active_scan.generation = active.scan_generation
                   WHERE active.path = {FileStateTable}.path{FilePathCollation})
              AND NOT EXISTS (
                  SELECT 1 FROM index_protected_file_paths AS protected
                   WHERE protected.path = {FileStateTable}.path{FilePathCollation});
            """, cancellationToken);

        transaction.Commit();
        return true;
    }

    private static async Task<bool> HasFileSourceChangesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IndexSource source,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT
            EXISTS(
                SELECT 1
                FROM {FileSourceTable} AS current
                INNER JOIN {FileSourceScanTable} AS scan
                    ON scan.source = current.source
                   AND scan.generation = current.scan_generation
                WHERE current.source = $source
                  AND NOT EXISTS (
                      SELECT 1
                      FROM {FileSourceStagingTable} AS incoming
                      WHERE incoming.source = $source
                        AND incoming.path = current.path{FilePathCollation})
            )
            OR EXISTS(
                SELECT 1
                FROM {FileSourceStagingTable} AS incoming
                WHERE incoming.source = $source
                  AND NOT EXISTS (
                      SELECT 1
                      FROM {FileSourceTable} AS current
                      INNER JOIN {FileSourceScanTable} AS scan
                          ON scan.source = current.source
                         AND scan.generation = current.scan_generation
                      WHERE current.source = $source
                        AND current.path = incoming.path{FilePathCollation})
            );
            """;
        command.Parameters.AddWithValue("$source", (int)source);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private static async Task InsertProtectedKeysAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<string> protectedKeys,
        CancellationToken cancellationToken)
    {
        await ExecuteInTransactionAsync(connection, transaction, $"""
            CREATE TEMP TABLE IF NOT EXISTS index_protected_file_paths(path TEXT{FilePathCollation} PRIMARY KEY);
            DELETE FROM temp.index_protected_file_paths;
            """, cancellationToken);
        foreach (var batch in protectedKeys.Where(key => !string.IsNullOrWhiteSpace(key)).Chunk(FileSourceBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await InsertProtectedKeyBatchAsync(connection, transaction, batch, cancellationToken);
        }
    }

    private static async Task InsertProtectedKeyBatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var values = new StringBuilder(keys.Count * 8);
        for (var index = 0; index < keys.Count; index++)
        {
            if (index > 0)
            {
                values.Append(',');
            }

            values.Append($"($key{index})");
            command.Parameters.AddWithValue($"$key{index}", keys[index]);
        }

        command.CommandText = $"INSERT OR IGNORE INTO temp.index_protected_file_paths(path) VALUES {values};";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecuteInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> InsertVectorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string vectorTable,
        string modelId,
        EmbeddingVector vector,
        CancellationToken cancellationToken)
    {
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"INSERT INTO {vectorTable}(model_id, embedding) VALUES($modelId, $vector);";
            command.Parameters.AddWithValue("$modelId", modelId);
            command.Parameters.Add("$vector", SqliteType.Blob).Value = vector.Bytes;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var rowIdCommand = connection.CreateCommand();
        rowIdCommand.Transaction = transaction;
        rowIdCommand.CommandText = "SELECT last_insert_rowid();";
        return Convert.ToInt64(await rowIdCommand.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<long> CopyVectorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string vectorTable,
        string modelId,
        long sourceRowId,
        CancellationToken cancellationToken)
    {
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = $"""
                INSERT INTO {vectorTable}(model_id, embedding)
                SELECT $modelId, embedding FROM {vectorTable} WHERE rowid = $rowId;
                """;
            insert.Parameters.AddWithValue("$modelId", modelId);
            insert.Parameters.AddWithValue("$rowId", sourceRowId);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("The source vector no longer exists.");
        }

        await using var rowIdCommand = connection.CreateCommand();
        rowIdCommand.Transaction = transaction;
        rowIdCommand.CommandText = "SELECT last_insert_rowid();";
        return Convert.ToInt64(await rowIdCommand.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task UpsertMetadataAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string metadataTable,
        string keyColumn,
        string key,
        string? fingerprint,
        string modelId,
        int dimensions,
        long vectorRowId,
        TextContentKind? textContentKind,
        CancellationToken cancellationToken,
        int chunkIndex = 0)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (metadataTable == ImageMetadataTable)
        {
            command.CommandText = $"""
                INSERT INTO {metadataTable}(path, fingerprint, model_id, dimensions, vector_rowid, updated_at)
                VALUES($key, $fingerprint, $modelId, $dimensions, $vectorRowId, unixepoch())
                ON CONFLICT(path) DO UPDATE SET
                    fingerprint = excluded.fingerprint,
                    model_id = excluded.model_id,
                    dimensions = excluded.dimensions,
                    vector_rowid = excluded.vector_rowid,
                    updated_at = excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$fingerprint", fingerprint ?? string.Empty);
        }
        else
        {
            command.CommandText = $"""
                INSERT INTO {metadataTable}(key, chunk_index, model_id, dimensions, vector_rowid, content_kind, entry_fingerprint, updated_at)
                VALUES($key, $chunkIndex, $modelId, $dimensions, $vectorRowId, $contentKind, $fingerprint, unixepoch())
                ON CONFLICT(key, chunk_index) DO UPDATE SET
                    model_id = excluded.model_id,
                    dimensions = excluded.dimensions,
                    vector_rowid = excluded.vector_rowid,
                    content_kind = excluded.content_kind,
                    entry_fingerprint = excluded.entry_fingerprint,
                    updated_at = excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$fingerprint", (object?)fingerprint ?? DBNull.Value);
            command.Parameters.AddWithValue("$contentKind", (int)(textContentKind ?? TextContentKind.Entry));
            command.Parameters.AddWithValue("$chunkIndex", chunkIndex);
        }

        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$modelId", modelId);
        command.Parameters.AddWithValue("$dimensions", dimensions);
        command.Parameters.AddWithValue("$vectorRowId", vectorRowId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static Task DeleteMappedVectorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string vectorTable,
        string metadataTable,
        string keyColumn,
        string key,
        CancellationToken cancellationToken) =>
        DeleteMappedVectorsAsync(connection, transaction, vectorTable, metadataTable,
            $"{keyColumn} = $key", cancellationToken, ("$key", key));

    private static Task DeleteMappedVectorsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string vectorTable, string metadataTable,
        string predicate, CancellationToken cancellationToken, params (string Name, object Value)[] parameters) =>
        ExecuteInTransactionAsync(connection, transaction, $"""
            DELETE FROM {vectorTable}
            WHERE rowid IN (SELECT vector_rowid FROM {metadataTable} WHERE {predicate});
            DELETE FROM {metadataTable} WHERE {predicate};
            """, cancellationToken, parameters);

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureTextColumnAsync(SqliteConnection connection, string column, string declaration,
        CancellationToken cancellationToken)
    {
        var exists = false;
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({TextMetadataTable});";
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) continue;
                exists = true;
                break;
            }
        }

        if (exists) return;
        await ExecuteAsync(connection,
            $"ALTER TABLE {TextMetadataTable} ADD COLUMN {column} {declaration};",
            cancellationToken);
    }

    private static async Task EnsureTextChunksAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using (var schema = connection.CreateCommand())
        {
            schema.CommandText = $"PRAGMA table_info({TextMetadataTable});";
            await using var reader = await schema.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (reader.GetString(1) == "chunk_index") return;
        }

        // Averaged document vectors cannot be recovered as individual chunks.
        // Preserve entry/OCR vectors, file sources and fingerprints for reindexing.
        using var transaction = connection.BeginTransaction();
        await ExecuteInTransactionAsync(connection, transaction, $"""
            CREATE TABLE index_text_metadata_chunks (
                key TEXT NOT NULL{FilePathCollation},
                chunk_index INTEGER NOT NULL DEFAULT 0,
                model_id TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                vector_rowid INTEGER NOT NULL,
                content_kind INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY(key, chunk_index)
            );
            INSERT OR REPLACE INTO index_text_metadata_chunks
                (key, model_id, dimensions, vector_rowid, content_kind, updated_at)
            SELECT key, model_id, dimensions, vector_rowid, content_kind, updated_at
            FROM {TextMetadataTable}
            WHERE content_kind <> {(int)TextContentKind.Document}
            ORDER BY updated_at, rowid;
            DELETE FROM {TextVectorTable}
            WHERE rowid NOT IN (SELECT vector_rowid FROM index_text_metadata_chunks);
            DROP TABLE {TextMetadataTable};
            ALTER TABLE index_text_metadata_chunks RENAME TO {TextMetadataTable};
            """, cancellationToken);
        transaction.Commit();
    }

    private static async Task EnsureCaseInsensitiveTableAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        string? definition;
        await using (var definitionCommand = connection.CreateCommand())
        {
            definitionCommand.CommandText = """
                SELECT sql
                FROM sqlite_master
                WHERE type = 'table' AND name = $table;
                """;
            definitionCommand.Parameters.AddWithValue("$table", table);
            definition = await definitionCommand.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (definition?.Contains("COLLATE NOCASE", StringComparison.OrdinalIgnoreCase) == true)
        {
            return;
        }

        var temporaryTable = $"{table}_case_migration";
        using var transaction = connection.BeginTransaction();
        await ExecuteInTransactionAsync(connection, transaction, $"DROP TABLE IF EXISTS {temporaryTable};", cancellationToken);

        var createTable = table switch
        {
            TextMetadataTable => $"""
                CREATE TABLE {temporaryTable} (
                    key TEXT NOT NULL COLLATE NOCASE,
                    chunk_index INTEGER NOT NULL DEFAULT 0,
                    model_id TEXT NOT NULL,
                    dimensions INTEGER NOT NULL,
                    vector_rowid INTEGER NOT NULL,
                    content_kind INTEGER NOT NULL DEFAULT 0,
                    updated_at INTEGER NOT NULL,
                    PRIMARY KEY(key, chunk_index)
                );
                """,
            ImageMetadataTable => $"""
                CREATE TABLE {temporaryTable} (
                    path TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
                    fingerprint TEXT NOT NULL,
                    model_id TEXT NOT NULL,
                    dimensions INTEGER NOT NULL,
                    vector_rowid INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL
                );
                """,
            FileStateTable => $"""
                CREATE TABLE {temporaryTable} (
                    path TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
                    file_kind INTEGER NOT NULL,
                    length INTEGER NOT NULL,
                    last_write_utc_ticks INTEGER NOT NULL,
                    content_hash TEXT NOT NULL,
                    ocr_completed INTEGER NOT NULL DEFAULT 0,
                    ocr_model_id TEXT NULL,
                    updated_at INTEGER NOT NULL
                );
                """,
            _ => throw new ArgumentException($"Unsupported case migration table '{table}'.", nameof(table))
        };
        await ExecuteInTransactionAsync(connection, transaction, createTable, cancellationToken);

        var columns = table switch
        {
            TextMetadataTable => "key, chunk_index, model_id, dimensions, vector_rowid, content_kind, updated_at",
            ImageMetadataTable => "path, fingerprint, model_id, dimensions, vector_rowid, updated_at",
            FileStateTable => "path, file_kind, length, last_write_utc_ticks, content_hash, ocr_completed, ocr_model_id, updated_at",
            _ => throw new ArgumentException($"Unsupported case migration table '{table}'.", nameof(table))
        };
        await ExecuteInTransactionAsync(
            connection,
            transaction,
            $"INSERT OR REPLACE INTO {temporaryTable}({columns}) SELECT {columns} FROM {table} ORDER BY updated_at, rowid;",
            cancellationToken);

        if (table == TextMetadataTable)
        {
            await ExecuteInTransactionAsync(connection, transaction,
                $"DELETE FROM {TextVectorTable} WHERE rowid NOT IN (SELECT vector_rowid FROM {temporaryTable});",
                cancellationToken);
        }
        else if (table == ImageMetadataTable)
        {
            await ExecuteInTransactionAsync(connection, transaction,
                $"DELETE FROM {ImageVectorTable} WHERE rowid NOT IN (SELECT vector_rowid FROM {temporaryTable});",
                cancellationToken);
        }

        await ExecuteInTransactionAsync(connection, transaction, $"DROP TABLE {table};", cancellationToken);
        await ExecuteInTransactionAsync(connection, transaction, $"ALTER TABLE {temporaryTable} RENAME TO {table};", cancellationToken);
        transaction.Commit();
    }

    private static async Task<int> CountAsync(SqliteConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }
}

internal sealed record VectorMatch(string Key, double Score, string? EntryFingerprint = null, int? ContentChunkIndex = null);

internal sealed record FileIndexState(
    string Path,
    IndexFileKind Kind,
    long Length,
    long LastWriteUtcTicks,
    string ContentHash,
    bool OcrCompleted,
    string? OcrModelId)
{
    internal string ImageFingerprint => $"{Length}:{LastWriteUtcTicks}";
}

internal enum IndexFileKind
{
    Document = 1,
    Image = 2
}

internal enum TextContentKind
{
    Entry = 0,
    ImageOcr = 1,
    Document = 2
}
