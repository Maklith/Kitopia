using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.lists")]
public sealed class TextListNodes
{
    private static IEnumerable<string> Enumerate(IReadOnlyList<string> items, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    private static StringComparer Comparer(bool ignoreCase) =>
        ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    [ScenarioMethod("lang.kitopiaex.utility.list_merge", "left=lang.kitopiaex.utility.left_list",
        "right=lang.kitopiaex.utility.right_list", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.items", Id = "list.merge")]
    public static IReadOnlyList<string> Merge(IReadOnlyList<string> left, IReadOnlyList<string> right,
        CancellationToken ct = default) => Enumerate(left, ct).Concat(Enumerate(right, ct)).ToArray();

    [ScenarioMethod("lang.kitopiaex.utility.list_distinct", "items=lang.kitopiaex.utility.items",
        "ignoreCase=lang.kitopiaex.utility.ignore_case", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.items", Id = "list.distinct")]
    public static IReadOnlyList<string> Distinct(IReadOnlyList<string> items, [SelfInput] bool ignoreCase = false,
        CancellationToken ct = default) => Enumerate(items, ct).Distinct(Comparer(ignoreCase)).ToArray();

    [ScenarioMethod("lang.kitopiaex.utility.list_sort", "items=lang.kitopiaex.utility.items",
        "mode=lang.kitopiaex.utility.list_sort_mode", "descending=lang.kitopiaex.batch_rename.sort_descending",
        "ignoreCase=lang.kitopiaex.utility.ignore_case", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.items", Id = "list.sort")]
    public static IReadOnlyList<string> Sort(IReadOnlyList<string> items, [SelfInput] string mode = "natural",
        [SelfInput] bool descending = false, [SelfInput] bool ignoreCase = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var source = Enumerate(items, ct);
        var sortMode = mode.Trim().ToLowerInvariant();
        IEnumerable<string> ordered;
        if (sortMode is "number" or "numeric")
        {
            // Parse during enumeration: sorting alone can skip the key selector for a single item.
            var numbers = source.Select(item => (Text: item, Value: decimal.Parse(item, NumberStyles.Float, CultureInfo.InvariantCulture)));
            ordered = (descending ? numbers.OrderByDescending(n => n.Value) : numbers.OrderBy(n => n.Value)).Select(n => n.Text);
        }
        else
        {
            var comparer = sortMode switch
            {
                "natural" => StringComparer.Create(CultureInfo.InvariantCulture,
                    CompareOptions.NumericOrdering | (ignoreCase ? CompareOptions.IgnoreCase : CompareOptions.None)),
                "text" => Comparer(ignoreCase),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            ordered = descending ? source.OrderDescending(comparer) : source.Order(comparer);
        }
        var result = ordered.ToArray();
        ct.ThrowIfCancellationRequested();
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.list_contains", "items=lang.kitopiaex.utility.items",
        "item=lang.kitopiaex.utility.item", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.result", Id = "list.contains")]
    public static bool Contains(IReadOnlyList<string> items, [SelfInput] string item = "",
        [SelfInput] bool ignoreCase = false, CancellationToken ct = default) => IndexOf(items, item, ignoreCase, ct) >= 0;

    [ScenarioMethod("lang.kitopiaex.utility.list_index_of", "items=lang.kitopiaex.utility.items",
        "item=lang.kitopiaex.utility.item", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.match_index", Id = "list.index-of")]
    public static int IndexOf(IReadOnlyList<string> items, [SelfInput] string item = "",
        [SelfInput] bool ignoreCase = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var comparer = Comparer(ignoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (comparer.Equals(items[i], item)) return i;
        }
        return -1;
    }

    [ScenarioMethod("lang.kitopiaex.utility.list_slice", "items=lang.kitopiaex.utility.items",
        "start=lang.kitopiaex.utility.index", "length=lang.kitopiaex.utility.list_length",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.items", Id = "list.slice")]
    public static IReadOnlyList<string> Slice(IReadOnlyList<string> items, [SelfInput] int start = 0,
        [SelfInput] int length = -1, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(length, -1);
        if (start >= items.Count) return [];
        var result = new string[length == -1 ? items.Count - start : Math.Min(length, items.Count - start)];
        for (var i = 0; i < result.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            result[i] = items[start + i];
        }
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.list_first", "items=lang.kitopiaex.utility.items",
        "fallback=lang.kitopiaex.utility.fallback", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.item", Id = "list.first")]
    public static string First(IReadOnlyList<string> items, [SelfInput] string fallback = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return items.Count == 0 ? fallback : items[0];
    }

    [ScenarioMethod("lang.kitopiaex.utility.list_last", "items=lang.kitopiaex.utility.items",
        "fallback=lang.kitopiaex.utility.fallback", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.item", Id = "list.last")]
    public static string Last(IReadOnlyList<string> items, [SelfInput] string fallback = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return items.Count == 0 ? fallback : items[^1];
    }

    [ScenarioMethod("lang.kitopiaex.utility.list_reverse", "items=lang.kitopiaex.utility.items",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.items", Id = "list.reverse")]
    public static IReadOnlyList<string> Reverse(IReadOnlyList<string> items, CancellationToken ct = default) =>
        Enumerate(items, ct).Reverse().ToArray();

    [ScenarioMethod("lang.kitopiaex.utility.list_chunk", "items=lang.kitopiaex.utility.items",
        "size=lang.kitopiaex.utility.chunk_size", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.json_groups", Id = "list.chunk")]
    public static IReadOnlyList<string> Chunk(IReadOnlyList<string> items, [SelfInput] int size = 10,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        // ForEach exposes a string per iteration. json.parse-array restores each group without delimiter loss.
        return Enumerate(items, ct).Chunk(size).Select(group => ToJsonArray(group, ct)).ToArray();
    }

    [ScenarioMethod("lang.kitopiaex.utility.list_except", "left=lang.kitopiaex.utility.left_list",
        "right=lang.kitopiaex.utility.right_list", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.items", Id = "list.except")]
    public static IReadOnlyList<string> Except(IReadOnlyList<string> left, IReadOnlyList<string> right,
        [SelfInput] bool ignoreCase = false, CancellationToken ct = default) =>
        Enumerate(left, ct).Except(Enumerate(right, ct), Comparer(ignoreCase)).ToArray();

    [ScenarioMethod("lang.kitopiaex.utility.list_intersect", "left=lang.kitopiaex.utility.left_list",
        "right=lang.kitopiaex.utility.right_list", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.items", Id = "list.intersect")]
    public static IReadOnlyList<string> Intersect(IReadOnlyList<string> left, IReadOnlyList<string> right,
        [SelfInput] bool ignoreCase = false, CancellationToken ct = default) =>
        Enumerate(left, ct).Intersect(Enumerate(right, ct), Comparer(ignoreCase)).ToArray();

    [ScenarioMethod("lang.kitopiaex.utility.list_sample", "items=lang.kitopiaex.utility.items",
        "count=lang.kitopiaex.utility.size", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.items", Id = "list.sample")]
    public static IReadOnlyList<string> Sample(IReadOnlyList<string> items, [SelfInput] int count = 1,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Enumerate(items, ct).Shuffle().Take(Math.Min(count, items.Count)).ToArray();
    }

    [ScenarioMethod("lang.kitopiaex.utility.list_json", "items=lang.kitopiaex.utility.items",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.json_text", Id = "list.to-json-array")]
    public static string ToJsonArray(IReadOnlyList<string> items, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(items);
        ct.ThrowIfCancellationRequested();
        return json;
    }
}
