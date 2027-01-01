using System.Reflection;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Config;
using Microsoft.Data.Sqlite;
using PluginCore;
using PluginCore.Config;

namespace KitopiaTest.Indexing;

[TestClass]
[DoNotParallelize]
public sealed class IndexServiceTests
{
    private Dictionary<string, ConfigBase>? _originalConfigs;

    [TestInitialize]
    public void Initialize()
    {
        _originalConfigs = ConfigManger.Configs;
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig" }
        };
    }

    [TestCleanup]
    public void Cleanup()
    {
        ConfigManger.Configs = _originalConfigs!;
    }

    [TestMethod]
    public async Task Synchronize_ApplicationChanges_ProtectPluginKeysAndSkipIdenticalRefreshes()
    {
        using var index = new IndexService();
        var plugin = new SearchEntry { DisplayName = "Plugin", OnlyKey = "plugin:item" };
        var application = new SearchEntry { DisplayName = "Calculator", OnlyKey = "app:calc" };
        index.TryAdd(plugin, IndexSource.Plugin);
        var added = await index.SynchronizeApplicationsAsync([application, plugin with { DisplayName = "Collision" }]);
        CollectionAssert.AreEqual(new[] { application.OnlyKey }, added.ToArray());
        var version = typeof(IndexService).GetField("_pinyinRebuildVersion", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var published = (int)version.GetValue(index)!;
        Assert.IsEmpty(await index.SynchronizeApplicationsAsync([application]));
        Assert.AreEqual(published, version.GetValue(index));
        var renamed = await index.SynchronizeApplicationsAsync([application with { DisplayName = "Updated", Arguments = "--new" }]);
        CollectionAssert.AreEqual(new[] { application.OnlyKey }, renamed.ToArray());
        Assert.AreEqual(published + 1, version.GetValue(index));
        Assert.IsTrue(index.TryGetValue(application.OnlyKey, out var changed));
        Assert.AreEqual("--new", changed.Arguments);
        Assert.IsEmpty(await index.SynchronizeApplicationsAsync([changed with { Arguments = "--other", IconPath = "other.ico" }]));
        await index.SynchronizeApplicationsAsync([]);
        Assert.IsFalse(index.ContainsKey(application.OnlyKey));
        Assert.IsTrue(index.TryGetValue(plugin.OnlyKey, out var kept));
        Assert.AreEqual(plugin, kept);
        await index.StatusPublication;
    }

    [TestMethod]
    public async Task ApplicationRefresh_WaitsForStagedRebuildAndHonorsCancellation()
    {
        using var index = new IndexService();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        index.SetForegroundPause(true);
        var rebuild = index.RebuildAsync(IndexRebuildScope.All, timeout.Token);
        var entry = new SearchEntry { OnlyKey = "app:late", DisplayName = "Late" };
        var refresh = index.SynchronizeApplicationsAsync([entry], timeout.Token);
        try
        {
            Assert.IsTrue(index.GetStatus().IsRebuilding);
            Assert.IsFalse(refresh.IsCompleted);
            Assert.IsFalse(index.ContainsKey(entry.OnlyKey));
            using var cancellation = new CancellationTokenSource();
            var canceled = index.SynchronizeApplicationsAsync([], cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => canceled);
        }
        finally
        {
            index.SetForegroundPause(false);
            await Task.WhenAll(rebuild, refresh).WaitAsync(timeout.Token);
        }
        Assert.IsTrue(index.ContainsKey(entry.OnlyKey));
    }

    [TestMethod]
    public async Task FileChanges_WarmSnapshotReflectsNewAndDeletedFilesWithoutReindexingApplications()
    {
        var directory = Directory.CreateTempSubdirectory("kitopia-live-files-").FullName;
        var index = new IndexService();
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        ConfigManger.Config.enableSemanticSearch = false;
        try
        {
            var first = Path.Combine(directory, "coffee.md");
            var second = Path.Combine(directory, "tea.jpg");
            var moved = Path.Combine(directory, "morning.md");
            await File.WriteAllTextAsync(first, "initial");
            await File.WriteAllTextAsync(second, "test");
            await index.SynchronizeFilesAsync([first], IndexSource.Manual);
            File.Move(first, moved);
            await index.ApplyFileChangesAsync([moved, second], [first], CancellationToken.None);
            await index.StatusPublication;
            Assert.AreEqual(2, index.GetStatus().TotalEntries);
            Assert.AreEqual(1, index.GetStatus().DocumentEntries);
            Assert.AreEqual(1, index.GetStatus().ImageEntries);
            var version = store.ManagedFileSourceVersion;
            await File.WriteAllTextAsync(moved, "changed");
            await index.ApplyFileChangesAsync([moved], [], CancellationToken.None);
            Assert.AreEqual(version, store.ManagedFileSourceVersion);
            await File.WriteAllTextAsync(first, "no longer in manifest");
            var gate = (SemaphoreSlim)typeof(IndexVectorStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await gate.WaitAsync(timeout.Token);
            try
            {
                Assert.IsEmpty(index.SearchPinyin("coffee", 10, timeout.Token));
                Assert.AreEqual(moved, index.SearchPinyin("morning", 10, timeout.Token).Single().Source.OnlyKey);
                Assert.AreEqual(second, index.SearchPinyin("tea", 10, timeout.Token).Single().Source.OnlyKey);
            }
            finally { gate.Release(); }
        }
        finally { await DisposeAndDeleteAsync(index, directory); }
    }

    [TestMethod]
    public async Task TryGetValue_UsesCommittedManifestWhileVectorGateAndWriteTransactionAreBusy()
    {
        var directory = Directory.CreateTempSubdirectory("kitopia-pin-").FullName;
        var db = Path.Combine(directory, "index.db");
        var store = new IndexVectorStore(db);
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        try
        {
            var path = Path.Combine(directory, "pinned.MD");
            await File.WriteAllTextAsync(path, "pinned");
            // Simulate a persisted manifest, with the reader's first vector operation still pending.
            await new IndexVectorStore(db).SynchronizeFileSourceAsync(IndexSource.Manual, [path], new HashSet<string>(), CancellationToken.None);
            var gate = (SemaphoreSlim)typeof(IndexVectorStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
            await using var dbWriter = new SqliteConnection($"Data Source={db};Cache=Shared");
            await dbWriter.OpenAsync();
            using var transaction = dbWriter.BeginTransaction();
            using var command = dbWriter.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM index_file_sources;";
            await command.ExecuteNonQueryAsync();
            await gate.WaitAsync();
            try
            {
                Assert.IsTrue(await Task.Run(() => index.TryGetValue(path, out var entry) && entry.OnlyKey == path)
                    .WaitAsync(TimeSpan.FromSeconds(3)));
                var matches = await Task.Run(() => store.ReadManagedFileMatches([path], CancellationToken.None))
                    .WaitAsync(TimeSpan.FromSeconds(3));
                Assert.IsTrue(matches.Contains(path));
            }
            finally { gate.Release(); }
            transaction.Commit();
            Assert.IsFalse(index.TryGetValue(path, out _));
            Assert.IsEmpty(store.ReadManagedFileMatches([path], CancellationToken.None));
        }
        finally { await DisposeAndDeleteAsync(index, directory); }
    }

    [TestMethod]
    public async Task Dispose_CancelsAndDrainsPendingStatusReadsWhileStoreIsBusy()
    {
        using var index = new IndexService();
        var store = (IndexVectorStore)typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(index)!;
        var gate = (SemaphoreSlim)typeof(IndexVectorStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        await gate.WaitAsync();
        try
        {
            Assert.IsTrue(index.TryAdd(new SearchEntry { OnlyKey = "app:status", DisplayName = "Status", FileType = FileType.应用程序 }));
            var pending = index.StatusPublication;
            Assert.IsFalse(pending.IsCompleted);
            index.Dispose();
            Assert.IsTrue(pending.IsCompletedSuccessfully);
        }
        finally { gate.Release(); }
    }

    [TestMethod]
    public void Dispose_DrainsQueuedRemovalsAndPinyinRebuildBeforeDisposingGates()
    {
        using var index = new IndexService();
        T Field<T>(string name) => (T)typeof(IndexService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(index)!;
        Assert.IsTrue(Field<SemaphoreSlim>("_rebuildGate").Wait(0));
        Assert.IsTrue(Field<SemaphoreSlim>("_pinyinBuildGate").Wait(0));
        foreach (var key in new[] { "app:first", "app:second" })
            Assert.IsTrue(index.TryAdd(new SearchEntry { OnlyKey = key, DisplayName = key, FileType = FileType.应用程序 }));
        Assert.IsTrue(index.TryRemove("app:first"));
        var first = Field<Task>("_vectorCleanup");
        Assert.IsTrue(index.TryRemove("app:second"));
        var second = Field<Task>("_vectorCleanup");
        var pinyin = Field<Task>("_pinyinRebuild");
        Assert.IsFalse(first.IsCompleted || second.IsCompleted || pinyin.IsCompleted);
        index.Dispose();
        Assert.IsTrue(first.IsCompletedSuccessfully && second.IsCompletedSuccessfully && pinyin.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task RebuildFiles_WithoutSemanticPlugin_PreservesVectorsAndReportsDownloadGuidance()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-missing-semantic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        try
        {
            Assert.IsFalse(EmbeddingGemmaModelPackage.IsComplete());
            await store.UpsertTextChunksAsync("document.txt", "test-model", [new(EmbeddingGemmaEmbeddingService.VectorDimensions)], CancellationToken.None);
            await store.UpsertImageAsync("image.png", "fingerprint", "test-model", new(EmbeddingGemmaEmbeddingService.VectorDimensions), CancellationToken.None);
            await index.RebuildAsync(IndexRebuildScope.Files);
            var status = index.GetStatus();
            Assert.IsFalse(status.IsRebuilding);
            Assert.AreEqual("lang.kitopia.semantic_model_missing", status.LastError);
            Assert.AreEqual(0, status.FailedImages);
            Assert.AreEqual((1, 1), await store.GetCountsAsync(CancellationToken.None));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("disable")]
    [DataRow("document-error")]
    [DataRow("image-error")]
    public async Task RebuildFiles_InterruptedAfterPreflight_KeepsPreviousSearchableVectors(string interruption)
    {
        ConfigManger.Config.enableSemanticSearch = true;
        var directory = Directory.CreateTempSubdirectory("kitopia-rebuild-").FullName;
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        var token = CancellationToken.None;
        try
        {
            var model = await ConfigureTokenizerAsync(index, store, directory);
            var document = Path.Combine(directory, "report.txt");
            var image = Path.Combine(directory, "photo.png");
            var path = interruption == "image-error" ? image : document;
            await using var locked = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await store.SynchronizeFileSourceAsync(IndexSource.Manual, [path], new HashSet<string>(), token);
            var vector = new EmbeddingVector(EmbeddingGemmaEmbeddingService.VectorDimensions);
            vector.Values[0] = 1;
            var state = new FileIndexState(document, IndexFileKind.Document, 1, 2, "old", false, null);
            await store.UpsertTextChunksAsync(document, model, [vector, vector], token, state: state);
            await store.UpsertImageAsync(image, "1:2", model, vector, token);
            var reachedScan = false;
            void Interrupt(object? sender, IndexStatusSnapshot status)
            {
                if (status.CurrentOperation != "lang.kitopia.counting_files_to_index") return;
                reachedScan = true;
                if (interruption == "cancel") index.CancelIndexing();
                if (interruption == "disable") ConfigManger.Config.enableSemanticSearch = false;
            }

            index.StatusChanged += Interrupt;
            await index.RebuildAsync(IndexRebuildScope.Files);
            index.StatusChanged -= Interrupt;
            Assert.IsTrue(reachedScan);
            Assert.IsFalse(index.GetStatus().IsRebuilding);
            if (interruption is "document-error" or "image-error") Assert.IsNotNull(index.GetStatus().LastError);
            Assert.AreEqual((2, 1), await store.GetCountsAsync(token));
            Assert.AreEqual(state, await store.GetFileStateAsync(document, IndexFileKind.Document, token));
            Assert.AreEqual(document, (await store.SearchTextAsync(model, vector, 1, token)).Single().Key);
            Assert.AreEqual(image, (await store.SearchImagesAsync(model, vector, 1, token)).Single().Key);

            // Once discovery confirms removal, a complete empty pass must also prune the orphan
            // from the other channel. Nothing from the interrupted scan may protect it.
            ConfigManger.Config.enableSemanticSearch = true;
            await store.SynchronizeFileSourceAsync(IndexSource.Manual, [], new HashSet<string>(), token);
            await index.RebuildAsync(IndexRebuildScope.Files);
            Assert.AreEqual((0, 0), await store.GetCountsAsync(token));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(true, 0)]
    [DataRow(false, 65)]
    public async Task IndexIncrementalAsync_ImagesFlushBeforePreparingNextBatchAndRecheckTail(bool disableAtTail, int currentAfterBatch)
    {
        ConfigManger.Config.enableSemanticSearch = true;
        var directory = Directory.CreateTempSubdirectory("kitopia-image-batches-").FullName;
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        var token = CancellationToken.None;
        try
        {
            var model = await ConfigureTokenizerAsync(index, store, directory);
            // One current image supplies a reusable vector for nine new paths without running inference.
            var paths = Enumerable.Range(0, 10 + currentAfterBatch).Select(i => Path.Combine(directory, $"{i:D3}.png")).ToArray();
            byte[] content = [1, 2, 3];
            foreach (var path in paths) await File.WriteAllBytesAsync(path, content);
            await store.SynchronizeFileSourceAsync(IndexSource.Manual, paths, new HashSet<string>(), token);
            var source = new FileIndexState(paths[0], IndexFileKind.Image, content.Length,
                File.GetLastWriteTimeUtc(paths[0]).Ticks, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)), false, null);
            var vector = new EmbeddingVector(EmbeddingGemmaEmbeddingService.VectorDimensions);
            vector.Values[0] = 1;
            await store.UpsertImageAsync(source.Path, source.ImageFingerprint, model, vector, token, source);
            foreach (var path in paths.Skip(9).Take(currentAfterBatch))
            {
                var state = source with { Path = path, LastWriteUtcTicks = File.GetLastWriteTimeUtc(path).Ticks };
                await store.UpsertImageAsync(path, state.ImageFingerprint, model, vector, token, state);
            }

            IndexStatusSnapshot? skipped = null;
            var prepared = new HashSet<string>(IndexService.EntryKeyComparer);
            var batches = new List<(int Prepared, int Processing)>();
            void Observe(object? sender, IndexStatusSnapshot status)
            {
                if (status.CompletedFileItems > 9) skipped ??= status;
                if (status.CurrentOperation == "lang.kitopia.preparing_image_index" && status.CurrentItem is { } path
                    && !IndexService.EntryKeyComparer.Equals(path, source.Path)) prepared.Add(path);
                if (status.CurrentOperation != "lang.kitopia.indexing_image_embeddings") return;
                batches.Add((prepared.Count, status.ProcessingImages));
                if (disableAtTail && batches.Count == 2) ConfigManger.Config.enableSemanticSearch = false;
            }

            index.StatusChanged += Observe;
            await index.IndexIncrementalAsync(IndexRebuildScope.Images, token);
            index.StatusChanged -= Observe;

            if (currentAfterBatch > 0)
            {
                Assert.IsNotNull(skipped);
                Assert.AreEqual("lang.kitopia.preparing_image_index", skipped.CurrentOperation);
                Assert.AreEqual(0, skipped.ProcessingImages);
                Assert.IsNull(skipped.CurrentItem);
            }
            CollectionAssert.AreEqual(new[] { (8, 8), (9, 1) }, batches.ToArray());
            var status = index.GetStatus();
            Assert.AreEqual(paths.Length, status.TotalFileItems);
            Assert.AreEqual(disableAtTail ? 9 : paths.Length, status.CompletedFileItems);
            Assert.AreEqual(0, status.ProcessingImages);
            Assert.AreEqual(0, status.FailedImages);
            Assert.IsNull(status.LastError);
            Assert.AreEqual((0, disableAtTail ? 9 : paths.Length), await store.GetCountsAsync(token));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndexIncrementalAsync_FileChangesAfterPageRead_RechecksDiskBeforeSkipping(bool image)
    {
        ConfigManger.Config.enableSemanticSearch = true;
        var directory = Directory.CreateTempSubdirectory("kitopia-index-prefetch-").FullName;
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        var token = CancellationToken.None;
        try
        {
            var model = await ConfigureTokenizerAsync(index, store, directory);
            var name = image ? "sample.png" : "sample.md";
            var source = Path.Combine(directory, name);
            var target = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "copy")).FullName, name);
            var kind = image ? IndexFileKind.Image : IndexFileKind.Document;
            byte[] replacement = [1, 2, 3, 4];
            await File.WriteAllBytesAsync(source, replacement);
            await File.WriteAllBytesAsync(target, [0]);
            await store.SynchronizeFileSourceAsync(IndexSource.Manual, [source, target], new HashSet<string>(), token);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(replacement));
            foreach (var path in new[] { source, target })
            {
                var file = new FileInfo(path);
                var state = new FileIndexState(path, kind, file.Length, file.LastWriteTimeUtc.Ticks,
                    path == source ? hash : "previous", false, null);
                var vector = new EmbeddingVector(768);
                vector.Values[0] = path == source ? 1 : -1;
                if (image) await store.UpsertImageAsync(path, state.ImageFingerprint, model, vector, token, state);
                else await store.UpsertTextChunksAsync(path, model, [vector], token, state: state);
            }
            void ChangeTarget(object? sender, IndexStatusSnapshot status)
            {
                if (status.CurrentItem != target) return;
                index.StatusChanged -= ChangeTarget;
                File.WriteAllBytes(target, replacement);
            }
            index.StatusChanged += ChangeTarget;
            await index.IndexIncrementalAsync(image ? IndexRebuildScope.Images : IndexRebuildScope.Documents, token);
            Assert.AreEqual(hash, (await store.GetFileStateAsync(target, kind, token))?.ContentHash);
            Assert.AreEqual(2, index.GetStatus().CompletedFileItems);
            Assert.IsNull(index.GetStatus().LastError);
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    public async Task IndexIncrementalAsync_UnchangedFilesAndStampedApplications_CoalesceProgressAndSkipInference()
    {
        ConfigManger.Config.enableSemanticSearch = true;
        var directory = Directory.CreateTempSubdirectory("kitopia-progress-").FullName;
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        var token = CancellationToken.None;
        try
        {
            var model = await ConfigureTokenizerAsync(index, store, directory);
            var vector = new EmbeddingVector(768);
            vector.Values[0] = 1;
            var paths = Enumerable.Range(0, 135).Select(i => Path.Combine(directory, $"{i:D3}.MD")).ToArray();
            await store.SynchronizeFileSourceAsync(IndexSource.Manual, paths, new HashSet<string>(), token);
            foreach (var path in paths)
            {
                await File.WriteAllTextAsync(path, "x");
                var info = new FileInfo(path);
                var state = new FileIndexState(path, IndexFileKind.Document, info.Length, info.LastWriteTimeUtc.Ticks, "hash", false, null);
                await store.UpsertTextChunksAsync(path, model, [vector], token, state: state);
            }
            var apps = Enumerable.Range(0, 33).Select(i => new SearchEntry
            {
                OnlyKey = $"app:{i}", DisplayName = i == 32 ? new string('长', 500) : $"工具 {i}", FileType = FileType.应用程序
            }).ToArray();
            foreach (var app in apps)
            {
                var content = string.Join('\n', app.DisplayName, app.FileType, app.OnlyKey);
                var stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
                await store.UpsertTextAsync(app.OnlyKey, model, vector, token, entryFingerprint: stamp);
            }
            await index.SynchronizeApplicationsAsync(apps);
            await index.StatusPublication;
            var notifications = 0;
            index.StatusChanged += (_, _) => Interlocked.Increment(ref notifications);
            await index.IndexIncrementalAsync(IndexRebuildScope.Documents, token);
            await index.StatusPublication;
            var status = index.GetStatus();
            Assert.IsNull(status.LastError);
            Assert.AreEqual(paths.Length, status.CompletedFileItems);
            Assert.AreEqual(paths.Length + apps.Length, status.TextVectorEntries);
            Assert.IsTrue(notifications < paths.Length);
            Assert.IsFalse(status.IsRebuilding);
            Assert.IsNull(status.CurrentItem);

            var stoppedAt = 0;
            void StopAfterProgress(object? sender, IndexStatusSnapshot progress)
            {
                if (progress.CurrentOperation != "lang.kitopia.indexing_documents" || progress.CompletedFileItems < 2) return;
                index.StatusChanged -= StopAfterProgress;
                stoppedAt = progress.CompletedFileItems;
                index.CancelIndexing();
            }
            index.StatusChanged += StopAfterProgress;
            await index.IndexIncrementalAsync(IndexRebuildScope.Documents, token);
            Assert.IsTrue(stoppedAt >= 2 && stoppedAt < paths.Length);
            Assert.AreEqual(stoppedAt, index.GetStatus().CompletedFileItems);
            Assert.IsFalse(index.GetStatus().IsRebuilding);
        }
        finally { await DisposeAndDeleteAsync(index, directory); }
    }

    private static async Task<string> ConfigureTokenizerAsync(IndexService index, IndexVectorStore store, string directory)
    {
        await File.WriteAllTextAsync(Path.Combine(directory, "tokenizer.json"), """
            {"version":"1.0","model":{"type":"WordLevel","vocab":{"[UNK]":0},"unk_token":"[UNK]"}}
            """);
        var embedding = new Lazy<EmbeddingGemmaEmbeddingService?>(() => new EmbeddingGemmaEmbeddingService(directory));
        typeof(IndexService).GetField("_embeddingService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, embedding);
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        return embedding.Value!.ModelId;
    }

    [TestMethod]
    public void MatchesPinyinText_UsesIndexRulesForTransientActionAndWindowLabels()
    {
        Assert.IsTrue(IndexService.MatchesPinyinText("置顶任意窗口", "zd"));
        Assert.IsTrue(IndexService.MatchesPinyinText("编辑窗口", "bjck"));
        Assert.IsTrue(IndexService.MatchesPinyinText("Editor - first", "EDITOR"));
        Assert.IsFalse(IndexService.MatchesPinyinText("设备聊天", "d"));
        Assert.IsFalse(IndexService.MatchesPinyinText("置顶任意窗口", " "));
    }

    [TestMethod]
    public void CreatePinyinMatcher_InterleavedQueries_KeepIndependentKeywordsAndPinyinRules()
    {
        var windows = IndexService.CreatePinyinMatcher("BJCK");
        var reports = IndexService.CreatePinyinMatcher("  EDITOR  report ");
        Assert.IsTrue(windows("编辑窗口"));
        Assert.IsTrue(reports("Editor - Report"));
        Assert.IsFalse(windows("Editor - Report"));
        Assert.IsFalse(reports("Report - Editor"));
        Assert.IsTrue(windows("编辑窗口"));
        Assert.IsFalse(IndexService.CreatePinyinMatcher(" \t ")("编辑窗口"));
        Assert.IsFalse(IndexService.CreatePinyinMatcher(null)("Editor"));
    }

    [TestMethod]
    public async Task SearchPinyin_TransientEntries_AreRankedWithIndexedEntriesWithoutPersistence()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-transient-pinyin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(index, new IndexVectorStore(Path.Combine(directory, "index.db")));
        const string windowKey = "kitopiaex/window-switcher/44";
        try
        {
            index.TryAdd(new SearchEntry
            {
                OnlyKey = "app:xeditor",
                DisplayName = "XEditor",
                FileType = FileType.应用程序
            });
            await index.RebuildPinyinSearcherAsync();

            var results = index.SearchPinyin("editor", 100, CancellationToken.None,
                [new SearchEntry
                {
                    OnlyKey = windowKey,
                    DisplayName = "Editor",
                    FileType = FileType.窗口
                }]);

            Assert.AreEqual(windowKey, results[0].Source.OnlyKey,
                "The exact transient match should be ranked with, not prepended to, indexed results.");
            Assert.IsFalse(index.SearchPinyin("editor", 100, CancellationToken.None)
                .Any(result => result.Source.OnlyKey == windowKey));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }
    [TestMethod]
    public async Task SearchPinyin_EverythingApplication_AppearsAfterOrdinaryIndexBuild()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-ordinary-search-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(index, new IndexVectorStore(Path.Combine(directory, "index.db")));
        try
        {
            index.TryAdd(new SearchEntry { OnlyKey = @"C:\Apps\Everything.exe", DisplayName = "Everything", FileType = FileType.应用程序 });
            Assert.IsFalse(index.SearchPinyin("every", 100, CancellationToken.None)
                .Any(result => result.Source.DisplayName == "Everything"));
            await index.RebuildPinyinSearcherAsync();
            var results = index.SearchPinyin("every", 100, CancellationToken.None);
            Assert.IsTrue(results.Any(result => result.Source.DisplayName == "Everything"));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    public async Task SearchPinyin_WarmedSnapshot_RechecksMissingAndRecreatedFilesInRankOrder()
    {
        var directory = Directory.CreateTempSubdirectory("kitopia-ranked-").FullName;
        var index = new IndexService();
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        try
        {
            var paths = Enumerable.Range(0, 80).Select(i => Path.Combine(directory, $"测试Écho{i:D3}.txt")).ToArray();
            foreach (var path in paths.Skip(20)) File.WriteAllText(path, "");
            await index.SynchronizeFilesAsync(paths, IndexSource.Manual);
            await index.WarmManagedFilesAsync(default);
            string[] Query() => index.SearchPinyin("测试écho", 32, default).Select(hit => hit.Source.OnlyKey).ToArray();
            CollectionAssert.AreEqual(paths[20..52], Query());
            File.Delete(paths[21]);
            File.WriteAllText(paths[0], "");
            CollectionAssert.AreEqual(new[] { paths[0], paths[20] }.Concat(paths[22..52]).ToArray(), Query());
        }
        finally { await DisposeAndDeleteAsync(index, directory); }
    }

    [TestMethod]
    public async Task SearchPinyin_ManagedFiles_MatchesChinesePinyinAndAsciiAndInvalidatesOnSync()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-managed-pinyin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var chineseFile = Path.Combine(directory, "测试报告.docx");
        var asciiFile = Path.Combine(directory, "AnnualReport.pdf");
        var ignoredWord = Path.Combine(directory, "UnrelatedNote.txt");
        await File.WriteAllTextAsync(chineseFile, "cn");
        await File.WriteAllTextAsync(asciiFile, "en");
        await File.WriteAllTextAsync(ignoredWord, "skip");

        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        try
        {
            await index.SynchronizeFilesAsync([chineseFile, asciiFile, ignoredWord], IndexSource.EverythingManaged, CancellationToken.None);

            var pinyinFull = index.SearchPinyin("ceshi", 100, CancellationToken.None);
            Assert.AreEqual(1, pinyinFull.Count);
            Assert.AreEqual(chineseFile, pinyinFull[0].Source.OnlyKey);
            Assert.IsNotNull(pinyinFull[0].CharMatchResults);

            var pinyinInitials = index.SearchPinyin("csbg", 100, CancellationToken.None);
            Assert.AreEqual(1, pinyinInitials.Count);
            Assert.AreEqual(chineseFile, pinyinInitials[0].Source.OnlyKey);

            // Second search reuses the cached managed-file snapshot even while the store write gate is held.
            var gate = (SemaphoreSlim)typeof(IndexVectorStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                var asciiMatches = index.SearchPinyin("anrep", 100, CancellationToken.None);
                Assert.AreEqual(1, asciiMatches.Count);
                Assert.AreEqual(asciiFile, asciiMatches[0].Source.OnlyKey);
            }
            finally
            {
                gate.Release();
            }

            await index.SynchronizeFilesAsync([], IndexSource.EverythingManaged, CancellationToken.None);
            Assert.IsEmpty(index.SearchPinyin("ceshi", 100, CancellationToken.None));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    public async Task SearchPinyin_ExplicitEntries_SingleCharCutoffAndImmediateRemovalWorkCleanly()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-explicit-pinyin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        try
        {
            for (var i = 0; i < 1100; i++)
            {
                var name = i < 30 ? $"A_Top_{i:D2}" : $"zzzz_tail_{i:D4}_a";
                index.TryAdd(new SearchEntry { OnlyKey = $"app:{i}", DisplayName = name, FileType = FileType.应用程序 });
            }
            index.TryAdd(new SearchEntry { OnlyKey = "app:cn", DisplayName = "测试应用", FileType = FileType.应用程序 });

            await index.RebuildPinyinSearcherAsync();

            var singleChar = index.SearchPinyin("a", 5, CancellationToken.None);
            Assert.AreEqual(5, singleChar.Count);
            Assert.IsTrue(singleChar.All(item => item.Source.DisplayName.StartsWith("A_Top_", StringComparison.Ordinal)));

            var cn = index.SearchPinyin("csyy", 5, CancellationToken.None);
            Assert.AreEqual(1, cn.Count);
            Assert.AreEqual("app:cn", cn[0].Source.OnlyKey);
            CollectionAssert.AreEqual(new[] { true, true, true, true }, cn[0].CharMatchResults);

            Assert.IsTrue(index.TryRemove("app:0"));
            var afterRemove = index.SearchPinyin("a", 5, CancellationToken.None);
            Assert.IsFalse(afterRemove.Any(item => item.Source.OnlyKey == "app:0"));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SearchPinyin_EqualKeyAndScore_UseTransientNameAndHighlight(bool missingManagedFile)
    {
        var directory = Directory.CreateTempSubdirectory("kitopia-transient-pinyin-").FullName;
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(index, new IndexVectorStore(Path.Combine(directory, "index.db")));
        try
        {
            var key = Path.Combine(directory, "Archive.txt");
            if (missingManagedFile)
                await index.SynchronizeFilesAsync([key], IndexSource.EverythingManaged, CancellationToken.None);
            else
                index.TryAdd(new SearchEntry { OnlyKey = key, DisplayName = "Archive" });
            await index.RebuildPinyinSearcherAsync();
            var transient = new SearchEntry { OnlyKey = key, DisplayName = "A" };
            var hit = index.SearchPinyin("a", 1, CancellationToken.None, [transient]).Single();
            Assert.AreEqual("A", hit.Source.DisplayName);
            CollectionAssert.AreEqual(new[] { true }, hit.CharMatchResults);
            if (missingManagedFile)
            {
                // A higher-ranked stale path must not consume the key before it can be resolved.
                var fallback = transient with { DisplayName = "ba" };
                var valid = index.SearchPinyin("a", 1, CancellationToken.None, [fallback]).Single();
                Assert.AreEqual("ba", valid.Source.DisplayName);
                CollectionAssert.AreEqual(new[] { false, true }, valid.CharMatchResults);
            }
        }
        finally { await DisposeAndDeleteAsync(index, directory); }
    }

    [TestMethod]
    public async Task SearchPinyin_DenseParallelTies_KeepBestKeysAcrossSnapshots()
    {
        var directory = Directory.CreateTempSubdirectory("kitopia-dense-pinyin-").FullName;
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(index, new IndexVectorStore(Path.Combine(directory, "index.db")));
        try
        {
            var transient = Enumerable.Range(0, 4096).Reverse().Select(i => new SearchEntry
                { OnlyKey = $"key:{i:D4}", DisplayName = "Archive" }).ToArray();
            index.TryAdd(new SearchEntry { OnlyKey = "app", DisplayName = "Archive" });
            await index.RebuildPinyinSearcherAsync();
            foreach (var limit in new[] { 1, 10, 100, int.MaxValue })
            {
                var hits = index.SearchPinyin("a", limit, CancellationToken.None, transient);
                var expected = transient.Reverse().Select(item => item.OnlyKey).Prepend("app").Take(limit).ToArray();
                CollectionAssert.AreEqual(expected, hits.Select(hit => hit.Source.OnlyKey).ToArray());
            }
        }
        finally { await DisposeAndDeleteAsync(index, directory); }
    }

    [TestMethod]
    public async Task SearchPinyin_ManagedFiles_ParallelEquivalenceWithPinyinSearcher_AndHighlightMask()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-managed-parallel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var realFiles = new[]
        {
            Path.Combine(directory, "银行流水_v2-final.xlsx"),
            Path.Combine(directory, "my_app-v2.0.pdf"),
            Path.Combine(directory, "设计规范文档.md"),
            Path.Combine(directory, "AnnualReport2026.docx")
        };
        foreach (var path in realFiles)
        {
            await File.WriteAllTextAsync(path, "sample");
        }

        // > 1024 managed entries exercises the parallel partition scan path.
        var allPaths = new List<string>(1500);
        allPaths.AddRange(realFiles);
        for (var i = 0; i < 1496; i++)
        {
            allPaths.Add(Path.Combine(directory, $"unrelated_item_{i}.txt"));
        }

        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        try
        {
            await index.SynchronizeFilesAsync(allPaths, IndexSource.EverythingManaged, CancellationToken.None);
            var referenceSearcher = new Pinyin.NET.PinyinSearcher<string>(
                realFiles,
                path => Path.GetFileNameWithoutExtension(path));

            foreach (var query in new[] { "yhls", "hangls", "shej", "my v2", "anrep", "银行 v2" })
            {
                var actual = index.SearchPinyin(query, 100, CancellationToken.None);
                var expected = referenceSearcher.Search(query, 100, CancellationToken.None);
                CollectionAssert.AreEquivalent(
                    expected.Select(e => e.Source).ToArray(),
                    actual.Select(a => a.Source.OnlyKey).ToArray(),
                    $"Query '{query}' mismatched reference PinyinSearcher.");
                foreach (var item in actual)
                {
                    var expectedMatch = expected.Single(e => e.Source == item.Source.OnlyKey);
                    CollectionAssert.AreEqual(expectedMatch.CharMatchResults, item.CharMatchResults,
                        $"Highlight mask mismatch for '{query}' on '{item.Source.DisplayName}'.");
                }
            }

            Assert.IsEmpty(index.SearchPinyin("zzzz_nomatch", 100, CancellationToken.None));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    public async Task SearchPinyin_EquivalenceWithPinyinSearcher_ComplexQueriesCutoffAndIgnoreFilter()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-pinyin-diff-{Guid.NewGuid():N}");
        var ignoredDir = Path.Combine(directory, "ignored_dir");
        var lateIgnoredDir = Path.Combine(directory, "late_ignored_dir");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(ignoredDir);
        Directory.CreateDirectory(lateIgnoredDir);

        var realManagedFiles = new[]
        {
            Path.Combine(directory, "alpha_beta_gamma_delta_epsilon_zeta_eta_theta_iota_kappa_lambda_mu_nu_xi_omicron_pi_rho_sigma_tau_upsilon_phi_chi_psi_omega_end.txt"),
            Path.Combine(directory, "veryLongCamelCaseIdentifierWithoutExpectedSubstringTokenAnywhereInTheMiddleTail.txt"),
            Path.Combine(directory, "foo`bar_baz.txt"),
            Path.Combine(directory, "MySuperAppV2Release.txt"),
            Path.Combine(directory, "项目_Report2026-v3_最终版.docx"),
            Path.Combine(directory, "银行123测试.txt"),
            Path.Combine(directory, "测试报告2026.pdf"),
            Path.Combine(directory, "cccccc_a_match.txt")
        };
        var ignoredManagedFile = Path.Combine(ignoredDir, "MySuperAppV2Ignored.txt");
        var lateIgnoredManagedFile = Path.Combine(lateIgnoredDir, "MySuperAppV2LateIgnored.txt");
        foreach (var path in realManagedFiles.Concat([ignoredManagedFile, lateIgnoredManagedFile]))
        {
            await File.WriteAllTextAsync(path, "sample");
        }

        var allManagedPaths = new List<string>(1150);
        allManagedPaths.AddRange(realManagedFiles);
        allManagedPaths.Add(ignoredManagedFile);
        allManagedPaths.Add(lateIgnoredManagedFile);
        for (var i = 0; i < 1100; i++)
        {
            allManagedPaths.Add(Path.Combine(directory, $"tail_alpha_beta_{i:D4}_x.txt"));
        }

        ConfigManger.Config.ignoreItems.Add(ignoredDir);

        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        try
        {
            var explicitDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["app:cn1"] = "支付宝账单2026",
                ["app:long"] = "veryLongExplicitNameWithoutToken_matchHere",
                ["app:q0"] = "q0",
                ["app:q1"] = "xq1",
                ["app:q2"] = "xxq2",
                ["app:q3"] = "xxxq3",
                ["app:q4"] = "xxxxq4",
                ["app:q5"] = "xxxxx_q5_tail"
            };
            foreach (var (key, displayName) in explicitDisplayNames)
            {
                index.TryAdd(new SearchEntry { OnlyKey = key, DisplayName = displayName, FileType = FileType.应用程序 });
            }

            var lateIgnoredExplicitKey = Path.Combine(lateIgnoredDir, "LateIgnoredApp.exe");
            index.TryAdd(new SearchEntry { OnlyKey = lateIgnoredExplicitKey, DisplayName = "MySuperAppV2ExplicitIgnored", FileType = FileType.应用程序 });
            await index.RebuildPinyinSearcherAsync();

            await index.SynchronizeFilesAsync(allManagedPaths, IndexSource.EverythingManaged, CancellationToken.None);

            // Add lateIgnoredDir after syncing to exercise runtime ignore filtering during SearchPinyin.
            ConfigManger.Config.ignoreItems.Add(lateIgnoredDir);

            var referenceItems = new Dictionary<string, string>(explicitDisplayNames, StringComparer.OrdinalIgnoreCase);
            foreach (var path in realManagedFiles)
            {
                referenceItems[path] = Path.GetFileNameWithoutExtension(path);
            }

            var referenceSearcher = new Pinyin.NET.PinyinSearcher<string>(
                referenceItems.Keys,
                key => referenceItems[key]);

            foreach (var query in new[]
                     {
                         "alpha omega",
                         "long tail",
                         "here",
                         "foobar",
                         "mysuv2",
                         "xm2026",
                         "v3 zzb",
                         "zfbzd 2026",
                         "支付宝 2026",
                         "yh 123",
                         "银行 123",
                         "csbg 2026",
                         "z",
                         "zzzz_nomatch"
                     })
            {
                var actual = index.SearchPinyin(query, 100, CancellationToken.None);
                var expected = referenceSearcher.Search(query, 100, CancellationToken.None);
                CollectionAssert.AreEquivalent(
                    expected.Select(e => e.Source).ToArray(),
                    actual.Select(a => a.Source.OnlyKey).ToArray(),
                    $"Query '{query}' mismatched reference PinyinSearcher.");
                Assert.IsFalse(actual.Any(item =>
                    item.Source.OnlyKey.Equals(ignoredManagedFile, StringComparison.OrdinalIgnoreCase)
                    || item.Source.OnlyKey.Equals(lateIgnoredManagedFile, StringComparison.OrdinalIgnoreCase)
                    || item.Source.OnlyKey.Equals(lateIgnoredExplicitKey, StringComparison.OrdinalIgnoreCase)),
                    $"Ignored entry appeared for query '{query}'.");
                foreach (var item in actual)
                {
                    var expectedMatch = expected.Single(e => e.Source == item.Source.OnlyKey);
                    CollectionAssert.AreEqual(expectedMatch.CharMatchResults, item.CharMatchResults,
                        $"Highlight mask mismatch for '{query}' on '{item.Source.DisplayName}'.");
                }
            }

            var cutoff = index.SearchPinyin("q", 5, CancellationToken.None);
            CollectionAssert.AreEqual(
                new[] { "app:q0", "app:q1", "app:q2", "app:q3", "app:q4" },
                cutoff.Select(result => result.Source.OnlyKey).ToArray());
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    public async Task SynchronizeFilesAsync_YieldsGateBetweenBatches_WarmsSnapshot_AndSingleFlightSurvivesCallerCancellation()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-singleflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var managedFile = Path.Combine(directory, "ManagedBatchTarget.txt");
        await File.WriteAllTextAsync(managedFile, "content");

        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index1 = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index1, store);
        IndexService? index2 = null;
        try
        {
            index1.TryAdd(new SearchEntry { OnlyKey = "app:explicit", DisplayName = "ExplicitApp", FileType = FileType.应用程序 });
            await index1.RebuildPinyinSearcherAsync();

            var batchFlushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            IEnumerable<string> SlowManagedPaths()
            {
                yield return managedFile;
                for (var i = 0; i < 259; i++)
                {
                    if (i == 258)
                    {
                        batchFlushed.TrySetResult();
                        allowFinish.Task.GetAwaiter().GetResult();
                    }

                    yield return Path.Combine(directory, $"batch_placeholder_{i:D3}.txt");
                }
            }

            var syncTask = Task.Run(() =>
                index1.SynchronizeFilesAsync(SlowManagedPaths(), IndexSource.EverythingManaged, CancellationToken.None));
            await batchFlushed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrent search must not deadlock behind SynchronizeFilesAsync while enumerating.
            var explicitResults = await Task.Run(() => index1.SearchPinyin("explicit", 10, CancellationToken.None))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(explicitResults.Any(r => r.Source.OnlyKey == "app:explicit"));

            allowFinish.SetResult();
            Assert.IsTrue(await syncTask.WaitAsync(TimeSpan.FromSeconds(5)));

            // SynchronizeFilesAsync warmed _managedFilesSnapshot, so searching succeeds with _gate held.
            var gate = (SemaphoreSlim)typeof(IndexVectorStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                var warmed = index1.SearchPinyin("mbtarget", 10, CancellationToken.None);
                Assert.AreEqual(1, warmed.Count);
                Assert.AreEqual(managedFile, warmed[0].Source.OnlyKey);
            }
            finally
            {
                gate.Release();
            }

            // Cold single-flight load on index2: canceling caller 1 must not abort caller 2.
            index2 = new IndexService();
            typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index2, store);
            var loadTaskField = typeof(IndexService).GetField("_managedFilesLoadTask", BindingFlags.Instance | BindingFlags.NonPublic)!;

            await gate.WaitAsync(CancellationToken.None);
            var gateReleased = false;
            try
            {
                using var cts1 = new CancellationTokenSource();
                using var cts2 = new CancellationTokenSource();
                var search1 = Task.Run(() => index2.SearchPinyin("mbtarget", 10, cts1.Token));

                var deadline = DateTime.UtcNow.AddSeconds(5);
                Task? sharedLoad = null;
                while (sharedLoad is null && DateTime.UtcNow < deadline)
                {
                    sharedLoad = (Task?)loadTaskField.GetValue(index2);
                    if (sharedLoad is null) await Task.Delay(10);
                }
                Assert.IsNotNull(sharedLoad);

                var search2 = Task.Run(() => index2.SearchPinyin("mbtarget", 10, cts2.Token));
                await Task.Delay(50);
                Assert.AreSame(sharedLoad, loadTaskField.GetValue(index2));

                cts1.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(async () => await search1.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.IsFalse(search2.IsCompleted);

                gate.Release();
                gateReleased = true;

                var caller2Results = await search2.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(1, caller2Results.Count);
                Assert.AreEqual(managedFile, caller2Results[0].Source.OnlyKey);
            }
            finally
            {
                if (!gateReleased)
                {
                    gate.Release();
                }
            }
        }
        finally
        {
            index2?.Dispose();
            await DisposeAndDeleteAsync(index1, directory);
        }
    }

    private static async Task DisposeAndDeleteAsync(IndexService index, string directory)
    {
        try { await index.StatusPublication.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { index.Dispose(); }
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task SemanticUnavailable_QueryAndRebuild_DoNotInitializeEmbedding(bool enabled, bool missingExtension)
    {
        ConfigManger.Config.enableSemanticSearch = enabled;
        var directory = Directory.CreateTempSubdirectory("kitopia-lexical-only-").FullName;
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"),
            missingExtension ? Path.Combine(directory, "missing-vec0") : null);
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        var embedding = new Lazy<EmbeddingGemmaEmbeddingService?>(() => null);
        typeof(IndexService).GetField("_embeddingService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, embedding);
        try
        {
            var path = Path.Combine(directory, "coffee.png");
            await File.WriteAllTextAsync(path, "fixture");
            await index.SynchronizeFilesAsync([path], IndexSource.Manual);
            var results = await index.SearchAsync("coffee", 10, CancellationToken.None);
            Assert.AreEqual(path, results.Single().Source.OnlyKey);
            await index.RebuildAsync(IndexRebuildScope.Files);
            Assert.IsFalse(embedding.IsValueCreated);
            if (missingExtension) StringAssert.Contains(index.GetStatus().LastError!, "sqlite-vec");
            else Assert.IsNull(index.GetStatus().LastError);
            Assert.IsTrue(store.ContainsManagedFilePath(path));
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    [DataRow(10)]
    [DataRow(4097)]
    public async Task MergeSearchResults_StoredVectors_OnlyDocumentWinnersCarryChunks(int limit)
    {
        var directory = Directory.CreateTempSubdirectory("kitopia-chunk-results-").FullName;
        var store = new IndexVectorStore(Path.Combine(directory, "index.db"));
        var index = new IndexService();
        typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(index, store);
        var token = CancellationToken.None;
        try
        {
            var report = Path.Combine(directory, "quarterly.md");
            var first = Path.Combine(directory, "notes.txt");
            var fallback = Path.Combine(directory, "empty.pdf");
            var image = Path.Combine(directory, "photo.png");
            var ignored = Path.Combine(directory, "ignored.txt");
            var orphan = Path.Combine(directory, "orphan.txt");
            var missing = Path.Combine(directory, "missing.txt");
            foreach (var path in new[] { report, first, fallback, image, ignored, orphan })
                await File.WriteAllTextAsync(path, "fixture");
            await store.SynchronizeFileSourceAsync(IndexSource.Manual,
                [report, first, fallback, image, ignored, missing], new HashSet<string>(), token);
            index.TryAdd(new SearchEntry { OnlyKey = "app:old", DisplayName = "Renamed" }, IndexSource.Application);
            var query = new EmbeddingVector(768);
            query.Values[0] = 1;
            var other = new EmbeddingVector(768);
            other.Values[0] = 0.8f;
            other.Values[1] = 0.6f;
            await store.UpsertTextChunksAsync(report, "eg2", [other, query, other], token);
            await store.UpsertTextChunksAsync(first, "eg2", [other], token);
            await store.UpsertTextChunksAsync(fallback, "eg2", [other], token, TextContentKind.Entry);
            await store.UpsertImageAsync(image, "1:2", "eg2", query, token);
            await store.UpsertTextAsync("app:old", "eg2", other, token, entryFingerprint: "stale");
            foreach (var path in new[] { ignored, orphan, missing })
                await store.UpsertTextChunksAsync(path, "eg2", [other], token);

            var lexical = index.SearchPinyin("quarterly", limit, token);
            Assert.IsNull(lexical.Single().SemanticContentChunkIndex);
            var textHits = await store.SearchTextAsync("eg2", query, limit, token);
            var imageHits = await store.SearchImagesAsync("eg2", query, limit, token);
            ConfigManger.Config.ignoreItems.Add(ignored);
            var results = index.MergeSearchResults(lexical, [textHits, imageHits], limit, token);

            Assert.HasCount(4, results);
            Assert.AreEqual(report, results[0].Source.OnlyKey);
            Assert.AreEqual(2d / 61, results[0].Weight, 1e-6);
            Assert.AreSame(lexical[0].CharMatchResults, results[0].CharMatchResults);
            Assert.AreEqual(1, results[0].SemanticContentChunkIndex);
            Assert.AreEqual(0, results.Single(r => r.Source.OnlyKey == first).SemanticContentChunkIndex);
            Assert.IsNull(results.Single(r => r.Source.OnlyKey == fallback).SemanticContentChunkIndex);
            Assert.IsNull(results.Single(r => r.Source.OnlyKey == image).SemanticContentChunkIndex);
        }
        finally
        {
            await DisposeAndDeleteAsync(index, directory);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SearchAsync_PreparedResults_FilterPathsIgnoredBeforeOrDuringQuery(bool duringQuery)
    {
        using var index = new IndexService();
        ConfigManger.Config.enableSemanticSearch = duringQuery;
        var store = (IndexVectorStore)typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(index)!;
        var gate = (SemaphoreSlim)typeof(IndexVectorStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        var directory = Path.Combine(Path.GetTempPath(), "reports");
        SearchIndexResult[] lexical = [
            new(new SearchEntry { OnlyKey = Path.Combine(directory, "report.txt"), DisplayName = "report" }, 1, null),
            new(new SearchEntry { OnlyKey = "visible.txt", DisplayName = "report" }, 1, null)
        ];
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (!duringQuery) ConfigManger.Config.ignoreItems.Add(directory);
        await gate.WaitAsync(cancellation.Token);
        Task<IReadOnlyList<SearchIndexResult>> search;
        try
        {
            search = index.SearchAsync("report", 1, cancellation.Token, lexical);
            if (duringQuery)
            {
                Assert.IsFalse(search.IsCompleted);
                ConfigManger.Config.ignoreItems.Add(directory);
                ConfigManger.Config.enableSemanticSearch = false;
            }
        }
        finally { gate.Release(); }
        Assert.AreEqual(lexical[1].Source.OnlyKey, (await search.WaitAsync(cancellation.Token)).Single().Source.OnlyKey);
    }

    [TestMethod]
    public async Task SearchAsync_PreparedLexicalResults_DoesNotRepeatFileDatabaseScan()
    {
        using var index = new IndexService();
        var store = (IndexVectorStore)typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(index)!;
        var gate = (SemaphoreSlim)typeof(IndexVectorStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        IReadOnlyList<SearchIndexResult> lexicalResults = Enumerable.Range(0, 10).Select(number =>
            new SearchIndexResult(new SearchEntry
            {
                OnlyKey = $"report{number}.txt", DisplayName = $"Report {number}", FileType = FileType.文件
            }, 1d / (61 + number), null)).ToArray();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await gate.WaitAsync(cancellation.Token);
        try
        {
            var results = await index.SearchAsync("report", 100, cancellation.Token, lexicalResults)
                .WaitAsync(cancellation.Token);
            CollectionAssert.AreEqual(lexicalResults.ToArray(), results.ToArray());
        }
        finally
        {
            gate.Release();
        }
    }

    [TestMethod]
    public async Task GetEntriesSnapshot_EmbeddingInitializationInProgress_DoesNotHoldApplicationIndexLock()
    {
        using var index = new IndexService();
        using var resume = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var field = typeof(IndexService).GetField("_embeddingService", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(index, new Lazy<EmbeddingGemmaEmbeddingService?>(() =>
        {
            started.SetResult();
            resume.Wait(cancellation.Token);
            return null;
        }));
        var initialize = Task.Run(() =>
        {
            object?[] arguments = [null];
            return (bool)typeof(IndexService).GetMethod("TryGetEmbeddingService", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(index, arguments)!;
        });
        try
        {
            await started.Task.WaitAsync(cancellation.Token);
            var results = await Task.Run(index.GetEntriesSnapshot).WaitAsync(cancellation.Token);
            Assert.HasCount(0, results);
            Assert.IsFalse(initialize.IsCompleted);
        }
        finally
        {
            resume.Set();
            Assert.IsFalse(await initialize.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.IsNull(field.GetValue(index), "An unavailable model must be retried after it is downloaded.");
    }

    [TestMethod]
    public void ShouldAutomaticallyIndexFile_DefaultNamesExcludeMinecraftAssets()
    {
        var path = Path.Combine("root", ".minecraft", "assets", "readme.md");

        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(path));
        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexEverythingFile(path));
        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(
            Path.Combine("root", "assets", "readme.md")));
    }

    [TestMethod]
    public void ShouldAutomaticallyIndexFile_IgnoresConfiguredPathAndDescendants()
    {
        var ignoredRoot = Path.Combine(
            Path.GetPathRoot(Environment.CurrentDirectory) ?? Environment.CurrentDirectory,
            "KitopiaIgnoredDirectory");
        ConfigManger.Config.ignoreItems.Add(ignoredRoot + Path.DirectorySeparatorChar);

        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(
            Path.Combine(ignoredRoot, "child", "report.pdf")));
        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexEverythingFile(
            Path.Combine(ignoredRoot, "child", "report.txt")));
        Assert.IsTrue(IndexService.ShouldAutomaticallyIndexFile(
            ignoredRoot + "2" + Path.DirectorySeparatorChar + "report.pdf"));

        if (OperatingSystem.IsWindows())
        {
            Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(
                Path.Combine(ignoredRoot.ToUpperInvariant(), "child", "report.pdf")));
        }
    }

    [TestMethod]
    public void ShouldAutomaticallyIndexFile_DefaultExtensionsExcludeUnwantedFiles()
    {
        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(Path.Combine("root", "program.exe")));
        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(Path.Combine("root", "state.dat")));
        Assert.IsTrue(IndexService.ShouldAutomaticallyIndexFile(Path.Combine("root", "manual.pdf")));
    }

    [TestMethod]
    public void ShouldAutomaticallyIndexFile_UsesConfiguredNames()
    {
        ConfigManger.Config.transientDirectoryNames.Clear();
        ConfigManger.Config.transientDirectoryNames.Add("generated");

        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(
            Path.Combine("root", "generated", "file.pdf")));
        Assert.IsTrue(IndexService.ShouldAutomaticallyIndexFile(
            Path.Combine("root", "cache", "file.pdf")));
    }

    [TestMethod]
    public void ShouldAutomaticallyIndexFile_UsesConfiguredExtensions()
    {
        ConfigManger.Config.allowedFileExtensions.Clear();
        ConfigManger.Config.allowedFileExtensions.Add("*.txt");

        Assert.IsTrue(IndexService.ShouldAutomaticallyIndexFile(Path.Combine("root", "notes.txt")));
        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(Path.Combine("root", "notes.pdf")));
    }

    [TestMethod]
    public void ShouldAutomaticallyIndexEverythingFile_IgnoresAllowedExtensions()
    {
        ConfigManger.Config.allowedFileExtensions.Clear();
        ConfigManger.Config.allowedFileExtensions.Add("*.pdf");

        Assert.IsFalse(IndexService.ShouldAutomaticallyIndexFile(Path.Combine("root", "notes.txt")));
        Assert.IsTrue(IndexService.ShouldAutomaticallyIndexEverythingFile(Path.Combine("root", "notes.txt")));
    }

    [TestMethod]
    [DataRow(false, false, 2)]
    [DataRow(true, true, 2)]
    [DataRow(true, false, 1)]
    public async Task RunPausableStepAsync_ForegroundPause_RetriesOnlyEnabledSteps(
        bool semantic, bool enabledOnResume, int expectedAttempts)
    {
        ConfigManger.Config.enableSemanticSearch = true;
        using var index = new IndexService();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var operation = index.RunPausableStepAsync(async token =>
        {
            if (Interlocked.Increment(ref attempts) > 1) return;
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }
        }, CancellationToken.None, semantic);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        index.SetForegroundPause(true);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(operation.IsCompleted);

        ConfigManger.Config.enableSemanticSearch = enabledOnResume;
        index.SetForegroundPause(false);
        Assert.AreEqual(!semantic || enabledOnResume, await operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(expectedAttempts, attempts);
    }

    [TestMethod]
    public async Task RunPausableStepAsync_PausedBeforeStart_WaitsForResume()
    {
        using var index = new IndexService();
        index.SetForegroundPause(true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = index.RunPausableStepAsync(_ =>
        {
            started.SetResult();
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.IsFalse(started.Task.IsCompleted);
        index.SetForegroundPause(false);
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(started.Task.IsCompleted);
    }

    [TestMethod]
    public async Task PauseIndexing_AlreadyForegroundPaused_WaitsForManualResume()
    {
        using var index = new IndexService();
        using var operationCancellation = new CancellationTokenSource();
        typeof(IndexService).GetField("_activeOperationCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(index, operationCancellation);
        index.SetForegroundPause(true);
        var started = false;
        var operation = index.RunPausableStepAsync(_ =>
        {
            started = true;
            return Task.CompletedTask;
        }, operationCancellation.Token);

        index.PauseIndexing();
        index.SetForegroundPause(false);
        Assert.IsFalse(started);
        index.ResumeIndexing();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(started);
    }
}
