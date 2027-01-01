using System.Runtime.InteropServices;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Config;
using Microsoft.Data.Sqlite;

namespace KitopiaTest.Indexing;

[TestClass]
[DoNotParallelize] // Cleanup clears process-wide SQLite pools before deleting the test database.
public sealed class IndexVectorStoreTests
{
    private static readonly IReadOnlySet<string> NoProtectedKeys = new HashSet<string>();
    private string _directory = null!;
    private IndexVectorStore _store = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"kitopia-index-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _store = new IndexVectorStore(Path.Combine(_directory, "index.db"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("win-arm64", null)]
    [DataRow("win-x64", "vec0.dll")]
    [DataRow("linux-x64", "vec0.so")]
    [DataRow("linux-arm64", "vec0.so")]
    [DataRow("osx-x64", "vec0.dylib")]
    [DataRow("osx-arm64", "vec0.dylib")]
    public void ResolveVectorExtension_UsesOnlyPackagedArchitectures(string rid, string? expected)
    {
        Assert.AreEqual(expected, Path.GetFileName(IndexVectorStore.ResolveVectorExtension(rid)));
    }

    [TestMethod]
    public async Task MissingVectorExtension_ManifestAndCleanupRemainAvailable()
    {
        var token = CancellationToken.None;
        _store = new IndexVectorStore(Path.Combine(_directory, "index.db"), Path.Combine(_directory, "missing-vec0"));
        var document = Path.Combine(_directory, "report.md");
        var image = Path.Combine(_directory, "photo.png");
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [document, image], NoProtectedKeys, token);
        Assert.IsFalse(await _store.IsVectorAvailableAsync(token));
        Assert.AreEqual((2, 1, 1), await _store.GetManagedFileCountsAsync(token));
        Assert.AreEqual((0, 0), await _store.GetCountsAsync(token));
        Assert.IsTrue(_store.ContainsManagedFilePath(document));
        CollectionAssert.AreEquivalent(new[] { document, image }, _store.ReadManagedFilePathsSnapshot(token));
        Assert.IsEmpty(await _store.SearchImagesAsync("model", new(768), 10, token));
        await Assert.ThrowsExactlyAsync<PlatformNotSupportedException>(() =>
            _store.UpsertTextAsync(document, "model", new(768), token));
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [image], NoProtectedKeys, token);
        CollectionAssert.AreEqual(new[] { image }, await ReadPathsAsync());
        await _store.RemoveMatchingPathsAsync(path => path == image, token);
        Assert.IsEmpty(await ReadPathsAsync());
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [image], NoProtectedKeys, token);
        await _store.ResetAsync(token);
        Assert.IsEmpty(await ReadPathsAsync());
    }

    [TestMethod]
    public async Task ReadManagedFileMatches_MultiplePages_UsesActiveGenerationAndOriginalRequestPaths()
    {
        var token = CancellationToken.None;
        var paths = Enumerable.Range(0, 513).Select(i => Path.Combine(_directory, $"file-{i}.md")).ToArray();
        Assert.IsEmpty(_store.ReadManagedFileMatches(paths, token));
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [paths[0], paths[1], paths[^1]], NoProtectedKeys, token);
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE index_file_sources SET scan_generation = scan_generation - 1 WHERE path = $path;";
            command.Parameters.AddWithValue("$path", paths[1]);
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync());
        }

        paths[0] = Path.Combine(_directory, "FILE-0.md");
        var matches = _store.ReadManagedFileMatches(paths, token);
        string[] expected = OperatingSystem.IsWindows() ? [paths[0], paths[^1]] : [paths[^1]];
        CollectionAssert.AreEquivalent(expected, matches.ToArray());
        Assert.ThrowsExactly<OperationCanceledException>(() => _store.ReadManagedFileMatches(paths, new CancellationToken(true)));
    }

    [TestMethod]
    public async Task ManagedFileDiscovery_MissingRootAfterStagedBatch_PreservesPreviousGeneration()
    {
        var token = CancellationToken.None;
        var existing = Path.Combine(_directory, "existing.txt");
        var readable = Directory.CreateDirectory(Path.Combine(_directory, "readable")).FullName;
        for (var i = 0; i < 260; i++) File.WriteAllText(Path.Combine(readable, $"{i}.md"), "");
        var config = new KitopiaConfig
        {
            managedIndexDirectories = [readable, Path.Combine(_directory, "offline")],
            transientDirectoryNames = [], allowedFileExtensions = ["*"]
        };
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [existing], NoProtectedKeys, token);
        var version = _store.ManagedFileSourceVersion;
        await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(() => _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, ManagedFileDiscovery.Enumerate(config, token), NoProtectedKeys, token));
        Assert.AreEqual(version, _store.ManagedFileSourceVersion);
        CollectionAssert.AreEqual(new[] { existing }, await ReadPathsAsync());
    }

    [TestMethod]
    [DataRow("chunks")]
    [DataRow("fallback")]
    [DataRow("image")]
    [DataRow("copy-document")]
    [DataRow("copy-image")]
    public async Task VectorReplacement_FingerprintWriteFails_RollsBackVectorAndState(string operation)
    {
        var token = CancellationToken.None;
        var image = operation.EndsWith("image", StringComparison.Ordinal);
        var kind = image ? IndexFileKind.Image : IndexFileKind.Document;
        var old = new FileIndexState(Path.Combine(_directory, "file"), kind, 1, 1, "old", false, null);
        var next = old with { Length = 2, LastWriteUtcTicks = 3, ContentHash = "next" };
        var source = next with { Path = Path.Combine(_directory, "source", "file") };
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        if (image)
        {
            await _store.UpsertImageAsync(old.Path, old.ImageFingerprint, "old", vector, token, old);
            await _store.UpsertImageAsync(source.Path, source.ImageFingerprint, "new", vector, token, source);
        }
        else
        {
            await _store.UpsertTextChunksAsync(old.Path, "old", [vector, vector], token, state: old);
            await _store.UpsertTextChunksAsync(source.Path, "new", [vector], token, state: source);
        }
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}"))
        {
            await db.OpenAsync();
            await ExecuteAsync(db, """
                CREATE TRIGGER reject_fingerprint BEFORE INSERT ON index_file_states
                BEGIN SELECT RAISE(ABORT, 'fingerprint rejected'); END;
                """);
        }
        var error = await Assert.ThrowsExactlyAsync<SqliteException>(() => operation switch
        {
            "chunks" => _store.UpsertTextChunksAsync(next.Path, "new", [vector], token, state: next),
            "fallback" => _store.UpsertTextAsync(next.Path, "new", vector, token, next),
            "image" => _store.UpsertImageAsync(next.Path, next.ImageFingerprint, "new", vector, token, next),
            "copy-document" => _store.TryCopyDocumentTextForContentHashAsync(next, "new", token),
            _ => _store.TryCopyImageVectorForContentHashAsync(next, "new", token)
        });
        StringAssert.Contains(error.Message, "fingerprint rejected");
        Assert.AreEqual(old, await _store.GetFileStateAsync(old.Path, kind, token));
        Assert.AreEqual(image ? (0, 2) : (3, 0), await _store.GetCountsAsync(token));
        Assert.IsTrue(image ? await _store.IsCurrentImageAsync(old.Path, old.ImageFingerprint, "old", token)
            : await _store.HasTextVectorAsync(old.Path, "old", token));
        var matches = image ? await _store.SearchImagesAsync("old", vector, 1, token)
            : await _store.SearchTextAsync("old", vector, 1, token);
        Assert.AreEqual(old.Path, matches.Single().Key);
    }

    [TestMethod]
    [DataRow("sql")]
    [DataRow("cancel")]
    [DataRow("source-changed")]
    public async Task RebuildCleanup_InterruptedBeforeCommit_RollsBackBothChannelsAndStates(string fault)
    {
        var token = CancellationToken.None;
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        var document = new FileIndexState("report.txt", IndexFileKind.Document, 1, 2, "doc", false, null);
        var image = new FileIndexState("photo.png", IndexFileKind.Image, 3, 4, "img", false, null);
        await _store.UpsertTextChunksAsync(document.Path, "old", [vector, vector], token, state: document);
        await _store.UpsertTextAsync("plugin", "old", vector, token);
        await _store.UpsertTextChunksAsync(image.Path, "ocr", [vector], token, TextContentKind.ImageOcr);
        await _store.UpsertImageAsync(image.Path, image.ImageFingerprint, "old", vector, token, image);
        await using var generation = await _store.BeginRebuildAsync(token);
        await generation.StageAsync(document.Path, "new", [vector], TextContentKind.Document, document with { ContentHash = "next" }, token);
        await generation.StageAsync(image.Path, "new", [vector], null, image, token);
        Assert.IsFalse(await _store.HasTextVectorAsync(document.Path, "new", token));
        Assert.IsFalse(await _store.HasImageVectorAsync(image.Path, "new", token));
        if (fault == "sql")
        {
            await using var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}");
            await db.OpenAsync();
            await ExecuteAsync(db, """
                CREATE TRIGGER reject_cleanup BEFORE INSERT ON index_file_states WHEN NEW.path = 'photo.png'
                BEGIN SELECT RAISE(ABORT, 'cleanup rejected'); END;
                """);
            var error = await Assert.ThrowsExactlyAsync<SqliteException>(() => generation.CommitAsync(IndexRebuildScope.All, () => true, token));
            StringAssert.Contains(error.Message, "cleanup rejected");
            await ExecuteAsync(db, "DROP TRIGGER reject_cleanup;");
        }
        else
        {
            using var cancellation = new CancellationTokenSource();
            var checks = 0;
            bool CanCommit()
            {
                if (++checks == 1) return true;
                if (fault == "cancel") cancellation.Cancel();
                return fault != "source-changed";
            }
            var cleanup = generation.CommitAsync(IndexRebuildScope.Files, CanCommit, cancellation.Token);
            if (fault == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => cleanup);
            else await cleanup;
            Assert.AreEqual(2, checks);
        }

        await AssertStoredTextVectorsAsync(4);
        Assert.AreEqual(document, await _store.GetFileStateAsync(document.Path, document.Kind, token));
        Assert.AreEqual(image, await _store.GetFileStateAsync(image.Path, image.Kind, token));
        Assert.AreEqual(image.Path, (await _store.SearchImagesAsync("old", vector, 1, token)).Single().Key);
        Assert.AreEqual(image.Path, (await _store.SearchTextAsync("ocr", vector, 1, token)).Single().Key);
        CollectionAssert.AreEquivalent(new[] { document.Path, "plugin" },
            (await _store.SearchTextAsync("old", vector, 10, token)).Select(match => match.Key).ToArray());

        await _store.ClearAsync(IndexRebuildScope.Files, token);
        await AssertStoredTextVectorsAsync(0);
        Assert.IsEmpty(await _store.SearchImagesAsync("old", vector, 1, token));
        Assert.IsNull(await _store.GetFileStateAsync(document.Path, document.Kind, token));
        Assert.IsNull(await _store.GetFileStateAsync(image.Path, image.Kind, token));
    }

    [TestMethod]
    public async Task Rebuild_InvalidChunkDimension_RollsBackPublicationAndFingerprint()
    {
        var token = CancellationToken.None;
        var old = new FileIndexState("report.txt", IndexFileKind.Document, 1, 2, "old", false, null);
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        await _store.UpsertTextChunksAsync(old.Path, "old", [vector], token, state: old);
        await using var rebuild = await _store.BeginRebuildAsync(token);
        await rebuild.StageAsync(old.Path, "new", [vector, new(769)], TextContentKind.Document,
            old with { ContentHash = "next" }, token);
        await Assert.ThrowsAsync<SqliteException>(() => rebuild.CommitAsync(IndexRebuildScope.Documents, () => true, token));
        Assert.AreEqual(old, await _store.GetFileStateAsync(old.Path, old.Kind, token));
        await AssertStoredTextVectorsAsync(1);
        Assert.AreEqual(old.Path, (await _store.SearchTextAsync("old", vector, 1, token)).Single().Key);
    }

    [TestMethod]
    public async Task RebuildCleanup_StagingFailsAfterBatch_AllowsQueriesAndIgnoresPartialKeysOnRetry()
    {
        var token = CancellationToken.None;
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        await _store.UpsertTextAsync("removed", "old", vector, token);
        await _store.UpsertTextAsync("retained", "old", vector, token);
        await using (var partial = await _store.BeginRebuildAsync(token))
        {
            for (var i = 0; i < 257; i++)
                await partial.StageAsync($"temporary-{i}", "new", [vector], TextContentKind.Entry, null, token);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.HasCount(2, await _store.SearchTextAsync("old", vector, 10, deadline.Token));
            Assert.IsEmpty(await _store.SearchTextAsync("new", vector, 10, deadline.Token));
            deadline.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => partial.CommitAsync(IndexRebuildScope.Documents, () => true, deadline.Token));
        }
        await AssertStoredTextVectorsAsync(2);
        await using var retry = await _store.BeginRebuildAsync(token);
        await retry.StageAsync("retained", "old", [vector], TextContentKind.Entry, null, token);
        await retry.CommitAsync(IndexRebuildScope.Documents, () => true, token);
        await AssertStoredTextVectorsAsync(1);
        Assert.AreEqual("retained", (await _store.SearchTextAsync("old", vector, 10, token)).Single().Key);
    }

    [TestMethod]
    public async Task RebuildCleanup_ScopedPass_KeepsFallbackAndNewModelChunksAndRemovesOnlyStaleData()
    {
        var token = CancellationToken.None;
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        var fallback = new FileIndexState("fallback.doc", IndexFileKind.Document, 1, 2, "doc", false, null);
        var image = new FileIndexState("photo.png", IndexFileKind.Image, 3, 4, "img", false, null);
        await _store.UpsertTextAsync(fallback.Path, "new", vector, token, fallback);
        await _store.UpsertTextChunksAsync("report", "old", [vector, vector, vector], token);
        await _store.UpsertTextChunksAsync("report", "new", [vector, vector], token);
        await _store.UpsertTextAsync("plugin", "new", vector, token);
        await _store.UpsertTextAsync("removed", "old", vector, token);
        await _store.UpsertTextChunksAsync(image.Path, "ocr", [vector], token, TextContentKind.ImageOcr);
        await _store.UpsertImageAsync(image.Path, image.ImageFingerprint, "new", vector, token, image);
        await _store.UpsertImageAsync("removed.png", "0:0", "old", vector, token);

        await using var documents = await _store.BeginRebuildAsync(token);
        await documents.StageAsync(fallback.Path, "new", [vector], TextContentKind.Entry, fallback, token);
        await documents.StageAsync("report", "new", [vector, vector, vector], TextContentKind.Document, null, token);
        await documents.StageAsync("report", "new", [vector, vector], TextContentKind.Document, null, token);
        await documents.StageAsync("plugin", "new", [vector], TextContentKind.Entry, null, token);
        await documents.CommitAsync(IndexRebuildScope.Documents, () => true, token);
        Assert.AreEqual((5, 2), await _store.GetCountsAsync(token));
        Assert.IsEmpty(await _store.SearchTextAsync("old", vector, 10, token));
        Assert.AreEqual(fallback, await _store.GetFileStateAsync(fallback.Path, fallback.Kind, token));
        Assert.IsTrue(await _store.HasTextVectorAsync(image.Path, "ocr", token));
        await using var images = await _store.BeginRebuildAsync(token);
        await images.StageAsync(image.Path, "new", [vector], null, image, token);
        await images.CommitAsync(IndexRebuildScope.Images, () => true, token);
        await AssertStoredTextVectorsAsync(4);
        Assert.IsEmpty(await _store.SearchTextAsync("ocr", vector, 10, token));
        Assert.IsEmpty(await _store.SearchImagesAsync("old", vector, 10, token));
        Assert.AreEqual(image.Path, (await _store.SearchImagesAsync("new", vector, 10, token)).Single().Key);
        Assert.AreEqual(image, await _store.GetFileStateAsync(image.Path, image.Kind, token));
        CollectionAssert.AreEquivalent(new[] { fallback.Path, "report", "plugin" },
            (await _store.SearchTextAsync("new", vector, 10, token)).Select(match => match.Key).ToArray());
    }

    [TestMethod]
    public async Task ApplyFileChangesAsync_FirstBatchAndReopen_KeepActivePathsAndVersionNoOps()
    {
        var token = CancellationToken.None;
        var database = Path.Combine(_directory, "index.db");
        var missing = Path.Combine(_directory, "missing-vec0");
        _store = new IndexVectorStore(database, missing);
        var first = Path.Combine(_directory, "first.txt");
        var second = Path.Combine(_directory, "second.png");
        Assert.IsFalse(await _store.ApplyFileChangesAsync([], [first], token));
        Assert.AreEqual(0L, _store.ManagedFileSourceVersion);
        Assert.IsTrue(await _store.ApplyFileChangesAsync([first, first], [], token));
        Assert.AreEqual(1L, _store.ManagedFileSourceVersion);
        CollectionAssert.AreEqual(new[] { first }, _store.ReadManagedFilePathsSnapshot(token));

        _store = new IndexVectorStore(database, missing);
        Assert.IsTrue(await _store.ApplyFileChangesAsync([second], [], token));
        Assert.IsFalse(await _store.ApplyFileChangesAsync([first, second], [first], token));
        Assert.IsFalse(await _store.ApplyFileChangesAsync([], [], token));
        Assert.AreEqual(1L, _store.ManagedFileSourceVersion);
        Assert.AreEqual((2, 1, 1), await _store.GetManagedFileCountsAsync(token));
        CollectionAssert.AreEquivalent(new[] { first, second }, _store.ReadManagedFilePathsSnapshot(token));
        Assert.IsFalse(await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [first, second], NoProtectedKeys, token));
    }

    [TestMethod]
    public async Task ApplyFileChangesAsync_ReplacementWinsAndDeletionOnlyRemovesWatchedSources()
    {
        var token = CancellationToken.None;
        var removed = Path.Combine(_directory, "removed.txt");
        var replaced = Path.Combine(_directory, "replaced.txt");
        var shared = Path.Combine(_directory, "shared.txt");
        var added = Path.Combine(_directory, "added.txt");
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [removed, replaced, shared], NoProtectedKeys, token);
        await _store.SynchronizeFileSourceAsync(IndexSource.EverythingManaged, [removed, replaced, shared], NoProtectedKeys, token);
        await _store.SynchronizeFileSourceAsync(IndexSource.Document, [shared], NoProtectedKeys, token);
        var version = _store.ManagedFileSourceVersion;
        var deleted = new[] { removed, replaced, shared };
        if (OperatingSystem.IsWindows()) deleted = deleted.Select(path => path.ToUpperInvariant()).ToArray();

        var lostMembership = new HashSet<string>();
        Assert.IsTrue(await _store.ApplyFileChangesAsync([replaced, added], deleted, token, lostMembership));
        CollectionAssert.AreEqual(new[] { deleted[0] }, lostMembership.ToArray());
        Assert.AreEqual(version + 1, _store.ManagedFileSourceVersion);
        Assert.IsFalse(await _store.ApplyFileChangesAsync([replaced, added], deleted, token));
        Assert.AreEqual(version + 1, _store.ManagedFileSourceVersion);
        CollectionAssert.AreEquivalent(new[] { replaced, shared, added }, await ReadPathsAsync());
        Assert.IsFalse(await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [replaced, added], NoProtectedKeys, token));
        Assert.IsFalse(await _store.SynchronizeFileSourceAsync(IndexSource.EverythingManaged, [replaced], NoProtectedKeys, token));
        Assert.IsFalse(await _store.SynchronizeFileSourceAsync(IndexSource.Document, [shared], NoProtectedKeys, token));
    }

    [TestMethod]
    public async Task ApplyFileChangesAsync_ExcludedPathsOnlyLoseManualMembership()
    {
        var token = CancellationToken.None;
        var manual = Path.Combine(_directory, "manual.md");
        var shared = Path.Combine(_directory, "shared.md");
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [manual, shared], NoProtectedKeys, token);
        await _store.SynchronizeFileSourceAsync(IndexSource.EverythingManaged, [shared], NoProtectedKeys, token);
        var removed = new HashSet<string>();
        Assert.IsTrue(await _store.ApplyFileChangesAsync([], [], token, removed, [manual, shared]));
        CollectionAssert.AreEqual(new[] { manual }, removed.ToArray());
        CollectionAssert.AreEqual(new[] { shared }, await ReadPathsAsync());
        Assert.IsFalse(await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [], NoProtectedKeys, token));
        Assert.IsFalse(await _store.SynchronizeFileSourceAsync(IndexSource.EverythingManaged, [shared], NoProtectedKeys, token));
    }

    [TestMethod]
    public async Task ApplyFileChangesAsync_MovedDocument_PreservesChunksAndFingerprintUntilCleanup()
    {
        var token = CancellationToken.None;
        var old = new FileIndexState(Path.Combine(_directory, "report.txt"), IndexFileKind.Document, 1, 2, "hash", false, null);
        var moved = old with { Path = Path.Combine(_directory, "moved", "report.txt") };
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [old.Path], NoProtectedKeys, token);
        await _store.UpsertTextChunksAsync(old.Path, "eg2", [new(768), new(768)], token, state: old);

        Assert.IsTrue(await _store.ApplyFileChangesAsync([moved.Path], [old.Path], token));
        Assert.IsFalse(_store.ContainsManagedFilePath(old.Path));
        Assert.AreEqual(old, await _store.GetFileStateAsync(old.Path, old.Kind, token));
        Assert.IsTrue(await _store.TryCopyDocumentTextForContentHashAsync(moved, "eg2", token));
        _store.DeleteIfUnreferenced(old.Path, token);
        Assert.IsNull(await _store.GetFileStateAsync(old.Path, old.Kind, token));
        Assert.AreEqual(moved, await _store.GetFileStateAsync(moved.Path, moved.Kind, token));
        await AssertStoredTextVectorsAsync(2);
    }

    [TestMethod]
    public async Task ApplyFileChangesAsync_InsertFails_RollsBackDeletionAndVersion()
    {
        var token = CancellationToken.None;
        var old = Path.Combine(_directory, "old.txt");
        var added = Path.Combine(_directory, "added.txt");
        await _store.SynchronizeFileSourceAsync(IndexSource.EverythingManaged, [old], NoProtectedKeys, token);
        var version = _store.ManagedFileSourceVersion;
        await using var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}");
        await db.OpenAsync();
        await ExecuteAsync(db, """
            CREATE TRIGGER reject_source BEFORE INSERT ON index_file_sources
            BEGIN SELECT RAISE(ABORT, 'source rejected'); END;
            """);
        var error = await Assert.ThrowsExactlyAsync<SqliteException>(() => _store.ApplyFileChangesAsync([added], [old], token));
        StringAssert.Contains(error.Message, "source rejected");
        Assert.AreEqual(version, _store.ManagedFileSourceVersion);
        CollectionAssert.AreEqual(new[] { old }, _store.ReadManagedFilePathsSnapshot(token));
    }

    [TestMethod]
    public async Task ApplyFileChangesAsync_DuringScan_WaitsForPublicationAndHonorsCancellation()
    {
        var token = CancellationToken.None;
        using var cancellation = new CancellationTokenSource();
        var scanned = Path.Combine(_directory, "scanned.txt");
        var added = Path.Combine(_directory, "added.txt");
        Task<bool>? pending = null;
        Task<bool>? canceled = null;
        IEnumerable<string> Scan()
        {
            yield return scanned;
            pending = _store.ApplyFileChangesAsync([added], [], token);
            canceled = _store.ApplyFileChangesAsync([], [scanned], cancellation.Token);
            Assert.IsFalse(pending.IsCompleted);
            cancellation.Cancel();
        }

        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, Scan(), NoProtectedKeys, token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => canceled!);
        Assert.IsTrue(await pending!);
        Assert.AreEqual(2L, _store.ManagedFileSourceVersion);
        CollectionAssert.AreEquivalent(new[] { scanned, added }, _store.ReadManagedFilePathsSnapshot(token));
    }

    [TestMethod]
    public async Task SynchronizeFileSourceAsync_StreamsChangesAndDeletesOnlyRemovedPaths()
    {
        var first = Path.Combine(_directory, "first.txt");
        var shared = Path.Combine(_directory, "shared.txt");
        var second = Path.Combine(_directory, "second.txt");

        Assert.IsTrue(await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, [first, shared, first], NoProtectedKeys, CancellationToken.None));
        Assert.IsTrue(await _store.SynchronizeFileSourceAsync(
            IndexSource.EverythingManaged, [shared, second], NoProtectedKeys, CancellationToken.None));
        Assert.IsFalse(await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, [first, shared], NoProtectedKeys, CancellationToken.None));

        Assert.IsTrue(await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, [first], NoProtectedKeys, CancellationToken.None));
        var paths = await ReadPathsAsync();

        CollectionAssert.AreEquivalent(new[] { first, shared, second }, paths);
    }

    [TestMethod]
    public async Task SynchronizeFileSourceAsync_KeepsPreviousManifestWhenEnumerationFails()
    {
        var existing = Path.Combine(_directory, "existing.txt");
        var partial = Path.Combine(_directory, "partial.txt");
        Assert.IsTrue(await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, [existing], NoProtectedKeys, CancellationToken.None));

        await Assert.ThrowsExactlyAsync<IOException>(async () =>
            await _store.SynchronizeFileSourceAsync(
                IndexSource.Manual, ThrowAfterFirst(partial), NoProtectedKeys, CancellationToken.None));

        CollectionAssert.AreEquivalent(new[] { existing }, await ReadPathsAsync());
    }

    [TestMethod]
    public async Task SynchronizeFileSourceAsync_RemovedPathDeletesFileVectorsOcrAndState()
    {
        var document = Path.Combine(_directory, "document.txt");
        var image = Path.Combine(_directory, "image.png");
        const string textModel = "text-model";
        const string imageModel = "image-model";

        await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual,
            [document, image],
            NoProtectedKeys,
            CancellationToken.None);
        await _store.UpsertTextChunksAsync(document, textModel, [new(768), new(768)], CancellationToken.None);
        await _store.UpsertTextChunksAsync(image, textModel, [new(768)], CancellationToken.None, TextContentKind.ImageOcr);
        await _store.UpsertImageAsync(image, "1:1", imageModel, new(768), CancellationToken.None);
        await _store.UpsertFileStateAsync(
            new FileIndexState(document, IndexFileKind.Document, 1, 1, "document", false, null),
            CancellationToken.None);
        await _store.UpsertFileStateAsync(
            new FileIndexState(image, IndexFileKind.Image, 1, 1, "image", true, textModel),
            CancellationToken.None);

        Assert.IsTrue(await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual,
            [],
            NoProtectedKeys,
            CancellationToken.None));

        Assert.AreEqual((0, 0), await _store.GetCountsAsync(CancellationToken.None));
        Assert.IsNull(await _store.GetFileStateAsync(document, IndexFileKind.Document, CancellationToken.None));
        Assert.IsNull(await _store.GetFileStateAsync(image, IndexFileKind.Image, CancellationToken.None));
    }

    [TestMethod]
    public async Task SynchronizeFileSourceAsync_RemovedPathDeletesFallbackEntryVector()
    {
        var document = Path.Combine(_directory, "unreadable.pdf");
        const string model = "text-model";
        await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, [document], NoProtectedKeys, CancellationToken.None);
        await _store.UpsertTextAsync(document, model, new(768), CancellationToken.None);

        await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, [], NoProtectedKeys, CancellationToken.None);

        Assert.AreEqual((0, 0), await _store.GetCountsAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task RemoveMatchingPathsAsync_DeletesIgnoredFilesAcrossSourcesAndKeepsSibling()
    {
        var ignoredRoot = Path.Combine(_directory, "nt_qq");
        var ignoredDocument = Path.Combine(ignoredRoot, "report.txt");
        var ignoredImage = Path.Combine(ignoredRoot, "image.png");
        var sibling = Path.Combine(_directory, "nt_qq2", "report.txt");
        await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual, [ignoredDocument, sibling], NoProtectedKeys, CancellationToken.None);
        await _store.SynchronizeFileSourceAsync(
            IndexSource.EverythingManaged, [ignoredDocument, ignoredImage], NoProtectedKeys, CancellationToken.None);
        await _store.UpsertTextChunksAsync(ignoredDocument, "text-model", [new(768), new(768)], CancellationToken.None);
        await _store.UpsertImageAsync(ignoredImage, "1:1", "image-model", new(768), CancellationToken.None);
        await _store.UpsertTextChunksAsync(sibling, "text-model", [new(768)], CancellationToken.None);
        await _store.UpsertFileStateAsync(
            new FileIndexState(ignoredDocument, IndexFileKind.Document, 1, 1, "ignored", false, null),
            CancellationToken.None);

        await _store.RemoveMatchingPathsAsync(
            path => IndexService.IsIgnoredPath(path, [ignoredRoot]), CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { sibling }, await ReadPathsAsync());
        Assert.AreEqual((1, 0), await _store.GetCountsAsync(CancellationToken.None));
        Assert.IsNull(await _store.GetFileStateAsync(
            ignoredDocument, IndexFileKind.Document, CancellationToken.None));
    }

    [TestMethod]
    public async Task ResetAsync_DeletesPersistentFileIndexData()
    {
        var document = Path.Combine(_directory, "document.txt");
        var image = Path.Combine(_directory, "image.png");
        const string textModel = "text-model";
        const string imageModel = "image-model";
        await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual,
            [document, image],
            NoProtectedKeys,
            CancellationToken.None);
        await _store.UpsertTextChunksAsync(document, textModel, [new(768), new(768)], CancellationToken.None);
        await _store.UpsertImageAsync(image, "1:1", imageModel, new(768), CancellationToken.None);
        await _store.UpsertFileStateAsync(
            new FileIndexState(document, IndexFileKind.Document, 1, 1, "document", false, null),
            CancellationToken.None);

        await _store.ResetAsync(CancellationToken.None);

        CollectionAssert.AreEqual(Array.Empty<string>(), await ReadPathsAsync());
        Assert.AreEqual((0, 0), await _store.GetCountsAsync(CancellationToken.None));
        Assert.IsNull(await _store.GetFileStateAsync(document, IndexFileKind.Document, CancellationToken.None));
        Assert.IsTrue(await _store.SynchronizeFileSourceAsync(
            IndexSource.Manual,
            [document],
            NoProtectedKeys,
            CancellationToken.None));
    }

    [TestMethod]
    [DataRow("eg2")]
    [DataRow("paddleocr-v6-small|eg2")]
    public async Task OpeningDatabase_RemovesLegacyOcrChunksAndPreservesOtherIndexes(string ocrModel)
    {
        var image = Path.Combine(_directory, "image.png");
        var document = Path.Combine(_directory, "document.txt");
        var query = new EmbeddingVector(768);
        query.Values[0] = 1;
        var documentVector = new EmbeddingVector(768);
        documentVector.Values[1] = 1;
        var entryVector = new EmbeddingVector(768);
        entryVector.Values[0] = -1;
        var imageState = new FileIndexState(image, IndexFileKind.Image, 10, 20, "image-hash", true, ocrModel);
        var documentState = new FileIndexState(document, IndexFileKind.Document, 30, 40, "document-hash", false, null);
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [document, image], NoProtectedKeys, CancellationToken.None);
        await _store.UpsertTextChunksAsync(document, "eg2", [documentVector, entryVector], CancellationToken.None);
        await _store.UpsertTextAsync("application", "eg2", entryVector, CancellationToken.None);
        await _store.UpsertTextChunksAsync(image, "eg2", [query, query, query], CancellationToken.None, TextContentKind.ImageOcr);
        await _store.UpsertTextChunksAsync("unmanaged-image", "older-model", [query], CancellationToken.None, TextContentKind.ImageOcr);
        await _store.UpsertImageAsync(image, "10:20", "eg2", query, CancellationToken.None);
        await _store.UpsertFileStateAsync(imageState, CancellationToken.None);
        await _store.UpsertFileStateAsync(documentState, CancellationToken.None);

        _store = new IndexVectorStore(Path.Combine(_directory, "index.db"));

        Assert.AreEqual((3, 1), await _store.GetCountsAsync(CancellationToken.None));
        Assert.IsFalse(await _store.HasTextVectorAsync(image, "eg2", CancellationToken.None));
        Assert.IsFalse(await _store.HasTextVectorAsync("unmanaged-image", "older-model", CancellationToken.None));
        Assert.IsTrue(await _store.IsCurrentImageAsync(image, "10:20", "eg2", CancellationToken.None));
        Assert.AreEqual(imageState with { OcrCompleted = false, OcrModelId = null },
            await _store.GetFileStateAsync(image, IndexFileKind.Image, CancellationToken.None));
        Assert.AreEqual(documentState, await _store.GetFileStateAsync(document, IndexFileKind.Document, CancellationToken.None));
        CollectionAssert.AreEquivalent(new[] { document, image }, await ReadPathsAsync());
        var matches = await _store.SearchTextAsync("eg2", query, 10, CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { document, "application" }, matches.Select(match => match.Key).ToArray());
        Assert.AreEqual(document, matches[0].Key);
        _store = new IndexVectorStore(Path.Combine(_directory, "index.db"));
        await AssertStoredTextVectorsAsync(3);
        Assert.AreEqual((3, 1), await _store.GetCountsAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task OpeningLegacyDatabase_MigratesPathPrimaryKeysToNoCase()
    {
        var image = Path.Combine(_directory, "Screen.PNG");
        var alternateCasing = Path.Combine(_directory, "screen.png");
        const string model = "text-model";
        const string hash = "image-hash";
        await _store.UpsertTextAsync(image, model, new(768), CancellationToken.None);
        await _store.UpsertFileStateAsync(
            new FileIndexState(image, IndexFileKind.Image, 1, 1, hash, true, model),
            CancellationToken.None);
        await ReplacePathTablesWithLegacyDefinitionsAsync();

        var migrated = new IndexVectorStore(Path.Combine(_directory, "index.db"));

        Assert.IsNotNull(await migrated.GetFileStateAsync(alternateCasing, IndexFileKind.Image, CancellationToken.None));
        Assert.IsTrue(await migrated.HasTextVectorAsync(alternateCasing, model, CancellationToken.None));
        await AssertNoCasePrimaryKeyAsync("index_text_metadata");
        await AssertNoCasePrimaryKeyAsync("index_file_states");
    }

    [TestMethod]
    public async Task OpeningOldVectorDimensions_RebuildsVectorsAndPreservesFileSourcesAndStates()
    {
        var document = Path.Combine(_directory, "report.txt");
        var image = Path.Combine(_directory, "image.png");
        var state = new FileIndexState(document, IndexFileKind.Document, 123, 456, "hash", false, null);
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [document, image], NoProtectedKeys, CancellationToken.None);
        await _store.UpsertFileStateAsync(state, CancellationToken.None);
        await _store.UpsertTextAsync(document, "old", new(768), CancellationToken.None);
        await _store.UpsertImageAsync(image, "1:1", "old", new(768), CancellationToken.None);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}"))
        {
            await connection.OpenAsync();
            connection.EnableExtensions(true);
            connection.LoadExtension(IndexVectorStore.ResolveVectorExtension(RuntimeInformation.RuntimeIdentifier)!);
            connection.EnableExtensions(false);
            await ExecuteAsync(connection, """
                DROP TABLE index_text_vectors;
                DROP TABLE index_image_vectors;
                CREATE VIRTUAL TABLE index_text_vectors USING vec0(embedding float[512] distance_metric=cosine, model_id TEXT PARTITION KEY);
                CREATE VIRTUAL TABLE index_image_vectors USING vec0(embedding float[1024] distance_metric=cosine, model_id TEXT PARTITION KEY);
                INSERT INTO index_text_vectors(rowid, embedding, model_id) VALUES(1, zeroblob(2048), 'old');
                INSERT INTO index_image_vectors(rowid, embedding, model_id) VALUES(1, zeroblob(4096), 'old');
                UPDATE index_text_metadata SET dimensions = 512;
                UPDATE index_image_metadata SET dimensions = 1024;
                """);
        }
        _store = new IndexVectorStore(Path.Combine(_directory, "index.db"));
        Assert.AreEqual((0, 0), await _store.GetCountsAsync(CancellationToken.None));
        await AssertLookupIndexesAsync();
        CollectionAssert.AreEquivalent(new[] { document, image }, await ReadPathsAsync());
        Assert.AreEqual(state, await _store.GetFileStateAsync(document, IndexFileKind.Document, CancellationToken.None));
        Assert.IsFalse(await _store.HasTextVectorAsync(document, "old", CancellationToken.None));
        Assert.IsFalse(await _store.HasImageVectorAsync(image, "old", CancellationToken.None));
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        await _store.UpsertTextChunksAsync(document, "eg2", [vector], CancellationToken.None);
        await _store.UpsertImageAsync(image, "1:1", "eg2", vector, CancellationToken.None);
        Assert.AreEqual(document, (await _store.SearchTextAsync("eg2", vector, 10, CancellationToken.None))[0].Key);
        Assert.AreEqual(image, (await _store.SearchImagesAsync("eg2", vector, 10, CancellationToken.None))[0].Key);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadFileStatesAsync_PreservesPageOrderKindAndModelWithoutDuplicatingChunks(bool image)
    {
        var token = CancellationToken.None;
        var kind = image ? IndexFileKind.Image : IndexFileKind.Document;
        var paths = Enumerable.Range(0, 515).Select(i => $"file-{i}").ToArray();
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        var state = new FileIndexState(paths[511], kind, 123, 456, "hash", false, null);
        if (image) await _store.UpsertImageAsync(state.Path, state.ImageFingerprint, "model", vector, token, state);
        else await _store.UpsertTextChunksAsync(state.Path, "model", [vector, vector], token, state: state);
        paths[512] = OperatingSystem.IsWindows() ? state.Path.ToUpperInvariant() : state.Path;
        await _store.UpsertFileStateAsync(state with { Path = paths[513] }, token);
        await _store.UpsertFileStateAsync(state with { Path = paths[514], Kind = image ? IndexFileKind.Document : IndexFileKind.Image }, token);
        var first = await _store.ReadFileStatesAsync(paths, 0, kind, "model", token);
        Assert.HasCount(512, first);
        Assert.IsNull(first[510].State);
        Assert.AreEqual((state, true), first[511]);
        var tail = await _store.ReadFileStatesAsync(paths, first.Length, kind, "model", token);
        Assert.HasCount(3, tail);
        Assert.AreEqual((state with { Path = paths[512] }, true), tail[0]);
        Assert.AreSame(paths[512], tail[0].State!.Path);
        Assert.AreEqual((state with { Path = paths[513] }, false), tail[1]);
        Assert.IsNull(tail[2].State);
        Assert.IsFalse((await _store.ReadFileStatesAsync(paths, 512, kind, "old", token))[0].HasVector);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _store.ReadFileStatesAsync(paths, 0, kind, "model", new CancellationToken(true)));
    }

    [TestMethod]
    public async Task TryCopyDocumentTextForContentHashAsync_RequiresTheSameTitle()
    {
        var original = Path.Combine(_directory, "report.txt");
        var renamed = Path.Combine(_directory, "renamed.txt");
        var sameTitle = Path.Combine(_directory, "copy", "report.txt");
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        var otherChunk = new EmbeddingVector(768);
        otherChunk.Values[1] = 1;
        await _store.UpsertTextChunksAsync(original, "eg2", [vector, otherChunk], CancellationToken.None);
        await _store.UpsertFileStateAsync(new FileIndexState(original, IndexFileKind.Document, 1, 1, "hash", false, null), CancellationToken.None);
        var destination = new FileIndexState(sameTitle, IndexFileKind.Document, 1, 2, "hash", false, null);
        Assert.IsFalse(await _store.TryCopyDocumentTextForContentHashAsync(destination with { Path = renamed }, "eg2", CancellationToken.None));
        Assert.IsTrue(await _store.TryCopyDocumentTextForContentHashAsync(destination, "eg2", CancellationToken.None));
        Assert.AreEqual(destination, await _store.GetFileStateAsync(sameTitle, IndexFileKind.Document, CancellationToken.None));
        Assert.IsTrue(await _store.HasTextVectorAsync(sameTitle, "eg2", CancellationToken.None));
        await AssertStoredTextVectorsAsync(4);
        await _store.DeleteAsync(original, CancellationToken.None);
        await AssertStoredTextVectorsAsync(2);
        var matches = await _store.SearchTextAsync("eg2", otherChunk, 10, CancellationToken.None);
        Assert.HasCount(1, matches);
        Assert.AreEqual(sameTitle, matches[0].Key);
        Assert.AreEqual(1d, matches[0].Score, 1e-6);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CopyDocumentChunks_RestoresCacheAndCommitsOnlyCompleteCopies(bool missingSecondRow)
    {
        var token = CancellationToken.None;
        var source = new FileIndexState("src/a.md", IndexFileKind.Document, 1, 2, "source", false, null);
        var old = source with { Path = "dest/a.md", ContentHash = "old" };
        var next = source with { Path = old.Path };
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        await _store.UpsertTextChunksAsync(source.Path, "new", [vector, vector], token, state: source);
        await _store.UpsertTextChunksAsync(old.Path, "old", [vector], token, state: old);
        await using var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")};Cache=Shared");
        await db.OpenAsync();
        if (missingSecondRow)
        {
            await ExecuteAsync(db, "UPDATE index_text_metadata SET vector_rowid=999 WHERE chunk_index=1;");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                _store.TryCopyDocumentTextForContentHashAsync(next, "new", token));
            Assert.AreEqual(old, await _store.GetFileStateAsync(old.Path, old.Kind, token));
            Assert.AreEqual(old.Path, (await _store.SearchTextAsync("old", vector, 1, token)).Single().Key);
            Assert.IsFalse(await _store.HasTextVectorAsync(old.Path, "new", token));
        }
        else
        {
            Assert.IsTrue(await _store.TryCopyDocumentTextForContentHashAsync(next, "new", token));
            Assert.AreEqual(next, await _store.GetFileStateAsync(next.Path, next.Kind, token));
            await AssertStoredTextVectorsAsync(4);
        }
        await using var command = db.CreateCommand();
        command.CommandText = "PRAGMA main.cache_size;";
        Assert.AreEqual(-4096L, await command.ExecuteScalarAsync());
    }

    [TestMethod]
    public async Task TryCopyImageVectorForContentHashAsync_MissingSourceRow_RollsBackDestination()
    {
        var token = CancellationToken.None;
        var source = new FileIndexState("source.png", IndexFileKind.Image, 1, 2, "source", false, null);
        var old = source with { Path = "target.png", ContentHash = "old" };
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        await _store.UpsertImageAsync(source.Path, source.ImageFingerprint, "new", vector, token, source);
        await _store.UpsertImageAsync(old.Path, old.ImageFingerprint, "old", vector, token, old);
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}"))
        {
            await db.OpenAsync();
            await ExecuteAsync(db, "UPDATE index_image_metadata SET vector_rowid = 999 WHERE path = 'source.png';");
        }

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            _store.TryCopyImageVectorForContentHashAsync(source with { Path = old.Path }, "new", token));
        Assert.AreEqual(old, await _store.GetFileStateAsync(old.Path, old.Kind, token));
        Assert.AreEqual(old.Path, (await _store.SearchImagesAsync("old", vector, 1, token)).Single().Key);
    }

    [TestMethod]
    public async Task SearchTextAsync_UsesTheBestChunkAndReturnsDistinctFiles()
    {
        var document = Path.Combine(_directory, "long.txt");
        var sibling = Path.Combine(_directory, "other.txt");
        var query = new EmbeddingVector(768);
        query.Values[0] = 1;
        var opposite = new EmbeddingVector(768);
        opposite.Values[0] = -1;
        var other = new EmbeddingVector(768);
        other.Values[0] = 0.8f;
        other.Values[1] = 0.6f;
        await _store.UpsertTextChunksAsync(document, "eg2", [opposite, query, query, query], CancellationToken.None);
        await _store.UpsertTextChunksAsync(sibling, "eg2", [other], CancellationToken.None);
        await _store.UpsertTextAsync("another-model", "old", query, CancellationToken.None);

        var matches = await _store.SearchTextAsync("eg2", query, 2, CancellationToken.None);

        Assert.HasCount(2, matches);
        Assert.AreEqual(document, matches[0].Key);
        Assert.AreEqual(1d, matches[0].Score, 1e-6);
        Assert.IsTrue(matches[0].ContentChunkIndex is 1 or 2 or 3);
        Assert.AreEqual(sibling, matches[1].Key);
        Assert.AreEqual(0.8d, matches[1].Score, 1e-6);
        Assert.AreEqual(0, matches[1].ContentChunkIndex);
    }

    [TestMethod]
    public async Task ReadEntryMatchesAsync_UsesOriginalPositionsModelAndStamp()
    {
        var token = CancellationToken.None;
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        await _store.UpsertTextAsync("app", "model", vector, token, entryFingerprint: "current");
        await _store.UpsertTextAsync("legacy", "model", vector, token);
        (string Key, string Fingerprint)[] entries = [("app", "old"), ("app", "current"), ("missing", "current"),
            ("legacy", "current"), ("APP", "current"), ("app", "current")];
        CollectionAssert.AreEqual(new[] { false, true, false, false, OperatingSystem.IsWindows(), true },
            await _store.ReadEntryMatchesAsync(entries, "model", token));
        Assert.IsFalse((await _store.ReadEntryMatchesAsync(entries, "old", token)).Any(match => match));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _store.ReadEntryMatchesAsync(entries, "model", new CancellationToken(true)));
    }

    [TestMethod]
    public async Task SearchTextAsync_SecondWindowTieAndRepeatedDocument_PreserveExactOrder()
    {
        var token = CancellationToken.None;
        var query = new EmbeddingVector(768);
        query.Values[0] = 1;
        var tied = new EmbeddingVector(768);
        tied.Values[0] = 2;
        tied.Values[1] = 3;
        await _store.UpsertTextChunksAsync("first", "eg2", Enumerable.Repeat(query, 4096).ToArray(), token);
        Assert.AreEqual("first", (await _store.SearchTextAsync("eg2", query, 3, token)).Single().Key);
        await _store.UpsertTextChunksAsync("z", "eg2", Enumerable.Repeat(tied, 4097).ToArray(), token);
        await _store.UpsertTextAsync("a", "eg2", tied, token, entryFingerprint: "stamp");
        var worse = new EmbeddingVector(768);
        worse.Values[0] = -1;
        await _store.UpsertTextChunksAsync("b", "eg2", [worse, tied, worse], token);
        var exact = await _store.SearchTextAsync("eg2", query, 4097, token);
        Assert.AreEqual(1, exact[2].ContentChunkIndex);
        foreach (var limit in new[] { 2, 3, 4, 5 })
        {
            var hits = await _store.SearchTextAsync("eg2", query, limit, token);
            CollectionAssert.AreEqual(exact.Take(limit).Select(x => x.Key).ToArray(), hits.Select(x => x.Key).ToArray());
            Assert.AreEqual("a", hits[1].Key);
            Assert.AreEqual("stamp", hits[1].EntryFingerprint);
            Assert.IsNull(hits[1].ContentChunkIndex);
            Assert.AreEqual(exact[1].Score, hits[1].Score, 1e-6);
            if (limit >= 3) Assert.AreEqual(1, hits[2].ContentChunkIndex);
        }
    }

    [TestMethod]
    [DataRow(32)]
    [DataRow(3500)]
    [DataRow(3998)]
    [DataRow(4096)]
    public async Task SearchTextAsync_CrowdedTop100_RanksDistinctFilesAndPreservesStamps(int duplicates)
    {
        var token = CancellationToken.None;
        var query = new EmbeddingVector(768);
        query.Values[0] = 1;
        await _store.UpsertTextChunksAsync("dominant", "eg2", Enumerable.Repeat(query, duplicates).ToArray(), token);
        for (var i = 0; i < 101; i++)
        {
            var vector = new EmbeddingVector(768);
            vector.Values[0] = 1;
            vector.Values[1] = i + 1;
            await _store.UpsertTextAsync($"key-{i}", "eg2", vector, token, entryFingerprint: $"stamp-{i}");
        }
        var hits = await _store.SearchTextAsync("eg2", query, 100, token);
        Assert.HasCount(100, hits);
        Assert.AreEqual("dominant", hits[0].Key);
        for (var i = 1; i < hits.Count; i++)
        {
            Assert.AreEqual($"key-{i - 1}", hits[i].Key);
            Assert.AreEqual($"stamp-{i - 1}", hits[i].EntryFingerprint);
            Assert.IsTrue(hits[i - 1].Score > hits[i].Score);
        }
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(4097)]
    public async Task SearchTextAsync_UnicodeAliases_FillsDistinctResultsWithPlatformComparer(int limit)
    {
        var token = CancellationToken.None;
        var query = new EmbeddingVector(768);
        query.Values[0] = 1;
        var other = new EmbeddingVector(768);
        other.Values[1] = 1;
        await _store.UpsertTextAsync("É.txt", "eg2", query, token);
        await _store.UpsertTextAsync("é.txt", "eg2", query, token);
        await _store.UpsertTextAsync("other", "eg2", other, token);
        var matches = await _store.SearchTextAsync("eg2", query, limit, token);
        Assert.HasCount(OperatingSystem.IsWindows() ? 2 : Math.Min(3, limit), matches);
        if (OperatingSystem.IsWindows() || limit > 2) Assert.AreEqual("other", matches[^1].Key);
        else Assert.AreEqual(1d, matches[^1].Score, 1e-6);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(4096)]
    public async Task SearchTextAsync_UnmappedCandidate_DoesNotHideOtherFiles(int chunks)
    {
        var token = CancellationToken.None;
        var query = new EmbeddingVector(768);
        query.Values[0] = 1;
        var other = new EmbeddingVector(768);
        other.Values[1] = 1;
        await _store.UpsertTextChunksAsync("first", "eg2", Enumerable.Repeat(query, chunks).ToArray(), token);
        await _store.UpsertTextAsync("other", "eg2", other, token, entryFingerprint: "stamp");
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}"))
        {
            await db.OpenAsync();
            await ExecuteAsync(db, "DELETE FROM index_text_metadata WHERE key = 'first' AND chunk_index = 0;");
        }

        var limit = chunks == 1 ? 1 : 2;
        var hits = await _store.SearchTextAsync("eg2", query, limit, token);
        Assert.HasCount(limit, hits);
        if (limit == 2) Assert.AreEqual("first", hits[0].Key);
        Assert.AreEqual("other", hits[^1].Key);
        Assert.AreEqual("stamp", hits[^1].EntryFingerprint);
    }

    [TestMethod]
    public async Task SearchTextAsync_ChunksExceedingCandidateBudget_DoesNotHideOtherFiles()
    {
        var query = new EmbeddingVector(768);
        query.Values[0] = 1;
        var other = new EmbeddingVector(768);
        other.Values[1] = 1;
        var worse = new EmbeddingVector(768);
        worse.Values[0] = -1;
        await _store.UpsertTextChunksAsync("long", "eg2", Enumerable.Repeat(query, 4097).ToArray(), CancellationToken.None);
        await _store.UpsertTextChunksAsync("other", "eg2", [worse, other, worse], CancellationToken.None);
        var matches = await _store.SearchTextAsync("eg2", query, 2, CancellationToken.None);
        Assert.HasCount(2, matches);
        Assert.AreEqual("long", matches[0].Key);
        Assert.AreEqual("other", matches[1].Key);
        Assert.AreEqual(1, matches[1].ContentChunkIndex);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WritingChunks_DirectBlobPreservesEachChunkAndRowMapping(bool rebuild)
    {
        var token = CancellationToken.None;
        EmbeddingVector[] vectors = [new(768), new(768), new(768)];
        vectors[0].Values[0] = 1;
        vectors[1].Values[767] = -1;
        vectors[2].Values[2] = 0.5f;
        if (rebuild)
        {
            await using var generation = await _store.BeginRebuildAsync(token);
            await generation.StageAsync("document", "eg2", vectors, TextContentKind.Document, null, token);
            await generation.CommitAsync(IndexRebuildScope.Documents, () => true, token);
        }
        else
        {
            await _store.UpsertTextChunksAsync("document", "eg2", vectors, token);
        }

        await using var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}");
        await db.OpenAsync();
        db.EnableExtensions(true);
        db.LoadExtension(IndexVectorStore.ResolveVectorExtension(RuntimeInformation.RuntimeIdentifier)!);
        db.EnableExtensions(false);
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT m.chunk_index, v.embedding FROM index_text_metadata m
            JOIN index_text_vectors v ON v.rowid = m.vector_rowid
            WHERE m.key = 'document' ORDER BY m.chunk_index;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        for (var i = 0; i < vectors.Length; i++)
        {
            Assert.IsTrue(await reader.ReadAsync());
            Assert.AreEqual(i, reader.GetInt32(0));
            CollectionAssert.AreEqual(vectors[i].Bytes, (byte[])reader[1]);
        }
        Assert.IsFalse(await reader.ReadAsync());
    }

    [TestMethod]
    public async Task UpsertTextChunksAsync_ShorterDocument_ReplacesAllOldChunks()
    {
        var first = new EmbeddingVector(768);
        first.Values[0] = 1;
        var last = new EmbeddingVector(768);
        last.Values[1] = 1;
        await _store.UpsertTextChunksAsync("document", "eg2", [first, last, last], CancellationToken.None);
        await _store.UpsertTextChunksAsync("document", "eg2", [first], CancellationToken.None);

        await AssertStoredTextVectorsAsync(1);
        var matches = await _store.SearchTextAsync("eg2", last, 10, CancellationToken.None);
        Assert.HasCount(1, matches);
        Assert.AreEqual(0d, matches[0].Score, 1e-6);
    }

    [TestMethod]
    public async Task UpsertTextChunksAsync_FailedReplacement_RollsBackEveryChunk()
    {
        var vector = new EmbeddingVector(768);
        vector.Values[0] = 1;
        await _store.UpsertTextChunksAsync("document", "eg2", [vector, vector], CancellationToken.None);

        await Assert.ThrowsAsync<SqliteException>(() => _store.UpsertTextChunksAsync(
            "document", "replacement", [vector, new(3)], CancellationToken.None));

        await AssertStoredTextVectorsAsync(2);
        Assert.IsTrue(await _store.HasTextVectorAsync("document", "eg2", CancellationToken.None));
        Assert.IsFalse(await _store.HasTextVectorAsync("document", "replacement", CancellationToken.None));
    }

    [TestMethod]
    [DataRow("delete")]
    [DataRow("unreferenced")]
    [DataRow("documents")]
    [DataRow("all")]
    [DataRow("source")]
    [DataRow("ignored")]
    [DataRow("reset")]
    public async Task RemovingDocument_DeletesEveryChunkAndVector(string operation)
    {
        var document = Path.Combine(_directory, "document.txt");
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [document], NoProtectedKeys, CancellationToken.None);
        await _store.UpsertTextChunksAsync(document, "eg2", [new(768), new(768)], CancellationToken.None);
        switch (operation)
        {
            case "delete":
                await _store.DeleteAsync(document, CancellationToken.None);
                break;
            case "unreferenced":
                await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [], new HashSet<string> { document }, CancellationToken.None);
                _store.DeleteIfUnreferenced(document);
                break;
            case "documents":
                await _store.ClearAsync(IndexRebuildScope.Documents, CancellationToken.None);
                break;
            case "all":
                await _store.ClearAsync(IndexRebuildScope.All, CancellationToken.None);
                break;
            case "source":
                await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [], NoProtectedKeys, CancellationToken.None);
                break;
            case "ignored":
                await _store.RemoveMatchingPathsAsync(path => path == document, CancellationToken.None);
                break;
            case "reset":
                await _store.ResetAsync(CancellationToken.None);
                break;
        }
        await AssertStoredTextVectorsAsync(0);
    }

    [TestMethod]
    public async Task UpsertTextAsync_MetadataFallback_RemovesDocumentChunks()
    {
        await _store.UpsertTextChunksAsync("document", "eg2", [new(768), new(768)], CancellationToken.None);
        await _store.UpsertTextAsync("document", "eg2", new(768), CancellationToken.None);
        await AssertStoredTextVectorsAsync(1);
    }

    [TestMethod]
    public async Task OpeningAveragedDocumentSchema_ReindexesDocumentsAndPreservesOtherData()
    {
        var document = Path.Combine(_directory, "report.txt");
        var image = Path.Combine(_directory, "image.png");
        var state = new FileIndexState(document, IndexFileKind.Document, 123, 456, "hash", false, null);
        await _store.SynchronizeFileSourceAsync(IndexSource.Manual, [document, image], NoProtectedKeys, CancellationToken.None);
        await _store.UpsertTextChunksAsync(document, "eg2", [new(768)], CancellationToken.None);
        await _store.UpsertTextAsync("application", "eg2", new(768), CancellationToken.None);
        await _store.UpsertTextChunksAsync(image, "eg2", [new(768)], CancellationToken.None, TextContentKind.ImageOcr);
        await _store.UpsertImageAsync(image, "1:1", "eg2", new(768), CancellationToken.None);
        await _store.UpsertFileStateAsync(state, CancellationToken.None);
        await ReplacePathTablesWithLegacyDefinitionsAsync();
        _store = new IndexVectorStore(Path.Combine(_directory, "index.db"));

        Assert.IsFalse(await _store.HasTextVectorAsync(document, "eg2", CancellationToken.None));
        await AssertLookupIndexesAsync();
        Assert.IsTrue(await _store.HasTextVectorAsync("application", "eg2", CancellationToken.None));
        Assert.IsFalse(await _store.HasTextVectorAsync(image, "eg2", CancellationToken.None));
        Assert.IsTrue(await _store.HasImageVectorAsync(image, "eg2", CancellationToken.None));
        Assert.AreEqual(state, await _store.GetFileStateAsync(document, IndexFileKind.Document, CancellationToken.None));
        CollectionAssert.AreEquivalent(new[] { document, image }, await ReadPathsAsync());
        await AssertStoredTextVectorsAsync(1);
        await _store.UpsertTextChunksAsync(document, "eg2", [new(768), new(768)], CancellationToken.None);
        _store = new IndexVectorStore(Path.Combine(_directory, "index.db"));
        await AssertStoredTextVectorsAsync(3);
    }

    private async Task AssertLookupIndexesAsync()
    {
        await using var db = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT COUNT(DISTINCT s.tbl_name)
            FROM sqlite_master s JOIN pragma_index_info(s.name) i
            WHERE s.type = 'index' AND i.seqno = 0 AND (
                (s.tbl_name IN ('index_text_metadata', 'index_image_metadata') AND i.name = 'vector_rowid')
                OR (s.tbl_name = 'index_file_states' AND i.name = 'content_hash'));
            """;
        Assert.AreEqual(3L, (long)(await command.ExecuteScalarAsync())!);
    }

    private async Task AssertStoredTextVectorsAsync(int expected)
    {
        Assert.AreEqual(expected, (await _store.GetCountsAsync(CancellationToken.None)).TextVectors);
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}");
        await connection.OpenAsync();
        connection.EnableExtensions(true);
        connection.LoadExtension(IndexVectorStore.ResolveVectorExtension(RuntimeInformation.RuntimeIdentifier)!);
        connection.EnableExtensions(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM index_text_vectors;";
        Assert.AreEqual(expected, Convert.ToInt32(await command.ExecuteScalarAsync()));
    }

    private async Task<string[]> ReadPathsAsync()
    {
        var paths = new List<string>();
        await foreach (var path in _store.EnumerateManagedFilePathsAsync())
        {
            paths.Add(path);
        }

        return paths.ToArray();
    }

    private static IEnumerable<string> ThrowAfterFirst(string path)
    {
        yield return path;
        throw new IOException("Simulated discovery failure.");
    }

    private async Task ReplacePathTablesWithLegacyDefinitionsAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}");
        await connection.OpenAsync();
        await ExecuteAsync(connection, """
            ALTER TABLE index_text_metadata RENAME TO index_text_metadata_current;
            CREATE TABLE index_text_metadata (
                key TEXT NOT NULL PRIMARY KEY,
                model_id TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                vector_rowid INTEGER NOT NULL,
                content_kind INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL
            );
            INSERT INTO index_text_metadata
            SELECT key, model_id, dimensions, vector_rowid, content_kind, updated_at
            FROM index_text_metadata_current;
            DROP TABLE index_text_metadata_current;
            ALTER TABLE index_file_states RENAME TO index_file_states_current;
            CREATE TABLE index_file_states (
                path TEXT NOT NULL PRIMARY KEY,
                file_kind INTEGER NOT NULL,
                length INTEGER NOT NULL,
                last_write_utc_ticks INTEGER NOT NULL,
                content_hash TEXT NOT NULL,
                ocr_completed INTEGER NOT NULL DEFAULT 0,
                ocr_model_id TEXT NULL,
                updated_at INTEGER NOT NULL
            );
            INSERT INTO index_file_states SELECT * FROM index_file_states_current;
            DROP TABLE index_file_states_current;
            """);
    }

    private async Task AssertNoCasePrimaryKeyAsync(string table)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "index.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $table;";
        command.Parameters.AddWithValue("$table", table);
        var definition = (string)(await command.ExecuteScalarAsync() ?? string.Empty);
        StringAssert.Contains(definition, "COLLATE NOCASE", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
