using System.Buffers;
using System.Diagnostics;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Config;
using Microsoft.Data.Sqlite;
using PluginCore.Config;

namespace KitopiaBenchmark;

internal static class SemanticIndexProbe
{
    public static async Task RunAsync()
    {
        using var service = new EmbeddingGemmaEmbeddingService(Path.GetFullPath("plugins/KitopiaSemanticSearch/EmbeddingGemma2"));
        var directory = Directory.CreateTempSubdirectory("kitopia-semantic-");
        var originalConfigs = ConfigManger.Configs;
        ConfigManger.Configs = new Dictionary<string, ConfigBase> { ["KitopiaConfig"] = new KitopiaConfig() };
        try
        {
            const string title = "notes.md";
            var path = Path.Combine(directory.FullName, title);
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("Apples grow in orchards. 中文文档索引检索内容。\n", 800)));
            if (!DocumentTextExtractor.TryCreateSource(path, out var source)) throw new InvalidDataException(path);
            await MeasureAsync("document", async () =>
            {
                var count = 0;
                await foreach (var chunk in DocumentTextExtractor.ExtractChunksAsync(source,
                                   text => service.MeasureDocument(text, title), CancellationToken.None,
                                   formatChunk: text => EmbeddingGemmaEmbeddingService.FormatDocument(text, title)))
                    count += service.EncodeInput(chunk, 1024).Length;
                return count;
            });

            const string image = "tests/Kitopia.Tests.Desktop/Search/EmbeddingGemmaReference/downsample.png";
            await MeasureAsync("image x8", () =>
            {
                var count = 0;
                using var pixels = MemoryPool<float>.Shared.Rent(EmbeddingGemmaImageProcessor.PixelCount);
                using var positions = MemoryPool<long>.Shared.Rent(EmbeddingGemmaImageProcessor.PositionCount);
                for (var i = 0; i < 8; i++)
                    count += EmbeddingGemmaImageProcessor.Process(image,
                        pixels.Memory.Span[..EmbeddingGemmaImageProcessor.PixelCount],
                        positions.Memory.Span[..EmbeddingGemmaImageProcessor.PositionCount]);
                return Task.FromResult(count);
            });

            var store = new IndexVectorStore(Path.Combine(directory.FullName, "index.db"));
            var vector = new EmbeddingVector(EmbeddingGemmaEmbeddingService.VectorDimensions);
            vector.Values[0] = 1;
            var chunks = Enumerable.Repeat(vector, 1024).ToArray();
            await MeasureAsync("replace 1024", async () =>
            {
                await store.UpsertTextChunksAsync(path, service.ModelId, chunks, CancellationToken.None);
                return chunks.Length;
            });
            var matches = await store.SearchTextAsync(service.ModelId, vector, 1, CancellationToken.None);
            if (matches.Count != 1 || matches[0].Key != path) throw new InvalidDataException("Missing document hit.");
        }
        finally
        {
            ConfigManger.Configs = originalConfigs;
            SqliteConnection.ClearAllPools();
            directory.Delete(true);
        }
    }

    private static async Task MeasureAsync(string name, Func<Task<int>> run)
    {
        var expected = await run();
        using var process = Process.GetCurrentProcess();
        var elapsed = new double[7];
        var allocations = new long[elapsed.Length];
        var cpu = process.TotalProcessorTime;
        for (var i = 0; i < elapsed.Length; i++)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            if (await run() != expected) throw new InvalidDataException($"Inconsistent {name} result.");
            elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocations[i] = GC.GetTotalAllocatedBytes(true) - before;
        }
        var meanCpu = (process.TotalProcessorTime - cpu).TotalMilliseconds / elapsed.Length;
        Array.Sort(elapsed);
        Array.Sort(allocations);
        Console.WriteLine($"{name}: result={expected}, median={elapsed[3]:F2} ms, CPU mean={meanCpu:F2} ms, allocated median={allocations[3]:N0} bytes");
    }
}
