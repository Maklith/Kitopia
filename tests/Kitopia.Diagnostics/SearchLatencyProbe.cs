using System.Diagnostics;
using System.Reflection;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services.Config;
using Microsoft.Data.Sqlite;
using PluginCore;
using PluginCore.Config;

namespace KitopiaBenchmark;

internal static class SearchLatencyProbe
{
    public static async Task RunAsync(string[] args)
    {
        const int iterations = 40;
        var originalConfigs = ConfigManger.Configs;
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-search-latency-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig()
        };
        try
        {
            Console.WriteLine($"Runtime: {Environment.Version}; CPUs: {Environment.ProcessorCount}; iterations: {iterations}");
            Console.WriteLine("Synthetic index data; no UI, icons or semantic inference. Native enumeration runs only with --windows.");
            Console.WriteLine("1000 applications, 100 transient windows; 100 real matching files plus nonmatching manifest paths.");
            Console.WriteLine("Index-status work settles before timing; allocations are process-wide, including parallel workers and runtime noise.");
            Console.WriteLine("scenario,query,p50_ms,p95_ms,max_ms,allocated_KiB_per_op,result_count");
            foreach (var managedCount in new[] { 0, 10_000, 100_000 })
            {
                var scenarioDirectory = Path.Combine(directory, managedCount.ToString());
                Directory.CreateDirectory(scenarioDirectory);
                var index = new IndexService();
                typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(index, new IndexVectorStore(Path.Combine(scenarioDirectory, "index.db")));
                try
                {
                    for (var i = 0; i < 1000; i++)
                    {
                        index.TryAdd(new SearchEntry
                        {
                            OnlyKey = $"app:{i}",
                            DisplayName = i % 20 == 0 ? $"Editor 编辑器 {i}" : $"应用程序 Tool {i}",
                            FileType = FileType.应用程序
                        });
                    }
                    await index.RebuildPinyinSearcherAsync();
                    if (managedCount > 0)
                    {
                        var paths = new string[managedCount];
                        for (var i = 0; i < managedCount; i++)
                        {
                            paths[i] = Path.Combine(scenarioDirectory, i < 100
                                ? $"测试报告 AnnualReport {i:D6}.txt"
                                : $"历史资料 Archive {i:D6}.txt");
                            if (i < 100) await File.WriteAllTextAsync(paths[i], "probe");
                        }
                        await index.SynchronizeFilesAsync(paths, IndexSource.EverythingManaged);
                        // SynchronizeFilesAsync warms this snapshot. Reset only the cache to measure startup's first read.
                        typeof(IndexService).GetField("_managedFilesSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .SetValue(index, null);
                    }

                    await WaitForStatusAsync(index);
                    var transient = Enumerable.Range(0, 100).Select(i => new SearchEntry
                    {
                        OnlyKey = $"window:{i}", DisplayName = $"Editor 编辑窗口 {i}", FileType = FileType.窗口
                    }).ToArray();
                    Measure($"managed={managedCount};cold", "editor", 1,
                        () => index.SearchPinyin("editor", 100, CancellationToken.None, transient).Count);
                    foreach (var query in new[] { "d", "editor", "bjck", "report", "csbg", "archive", "lszl", "zzzz_nomatch" })
                    {
                        for (var i = 0; i < 5; i++) index.SearchPinyin(query, 100, CancellationToken.None, transient);
                        Measure($"managed={managedCount};warm", query, iterations,
                            () => index.SearchPinyin(query, 100, CancellationToken.None, transient).Count);
                    }
                }
                finally
                {
                    try
                    {
                        await WaitForStatusAsync(index);
                    }
                    finally
                    {
                        index.Dispose();
                    }
                }
            }

            if (args.Contains("--windows", StringComparer.OrdinalIgnoreCase) && OperatingSystem.IsWindows())
            {
                var windowTool = new Kitopia.Desktop.Platform.Windows.WindowToolServiceWindow();
                Measure("native-windows;first-enumeration", "all", 1,
                    () => windowTool.GetAllWindows().Count());
                Measure("native-windows;repeat-enumeration", "all", iterations,
                    () => windowTool.GetAllWindows().Count());
            }

            var labels = Enumerable.Range(0, 1000).Select(i => $"Editor 编辑窗口 {i}").ToArray();
            var preparedLabels = IndexService.CreatePinyinSearchItems(labels, text => text);
            foreach (var query in new[] { "editor", "bjck", "zzzz_nomatch" })
            {
                for (var i = 0; i < 5; i++)
                {
                    foreach (var label in labels) IndexService.MatchesPinyinText(label, query);
                    IndexService.SearchPinyinItems(preparedLabels, query);
                }
                Measure("1000-labels;per-label-query-context", query, iterations,
                    () => labels.Count(label => IndexService.MatchesPinyinText(label, query)));
                Measure("1000-labels;batch-rebuild-and-sort", query, iterations,
                    () => IndexService.SearchPinyinItems(IndexService.CreatePinyinSearchItems(labels, text => text), query).Count);
                Measure("1000-labels;cached-batch-and-sort", query, iterations,
                    () => IndexService.SearchPinyinItems(preparedLabels, query).Count);
            }
        }
        finally
        {
            ConfigManger.Configs = originalConfigs;
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task WaitForStatusAsync(IndexService index)
    {
        // Reuse the isolation boundary used by IndexServiceTests before clearing SQLite pools.
        var queuedField = typeof(IndexService).GetField("_statusPublishQueued", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((int)queuedField.GetValue(index)! != 0)
            await Task.Delay(10, timeout.Token);
    }

    private static void Measure(string scenario, string query, int iterations, Func<int> operation)
    {
        var samples = new double[iterations];
        var resultCount = 0;
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        for (var i = 0; i < iterations; i++)
        {
            var start = Stopwatch.GetTimestamp();
            resultCount = operation();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant(
            $"{scenario},{query},{samples[(iterations - 1) / 2]:F3},{samples[(int)Math.Ceiling(iterations * 0.95) - 1]:F3},{samples[^1]:F3},{allocatedBytes / (1024d * iterations):F1},{resultCount}"));
    }
}
