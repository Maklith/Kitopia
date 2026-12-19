using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.text")]
public sealed class TextProcessingNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.text_length", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.character_count", Id = "text.length")]
    public static int Length([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return new StringInfo(text).LengthInTextElements;
    }

    [ScenarioMethod("lang.kitopiaex.utility.upper", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.text", Id = "text.upper")]
    public static string Upper([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return text.ToUpperInvariant();
    }

    [ScenarioMethod("lang.kitopiaex.utility.lower", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.text", Id = "text.lower")]
    public static string Lower([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return text.ToLowerInvariant();
    }

    [ScenarioMethod("lang.kitopiaex.utility.starts_with", "text=lang.kitopiaex.text",
        "prefix=lang.kitopiaex.batch_rename.prefix", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.result", Id = "text.starts-with")]
    public static bool StartsWith([SelfInput] string text = "", [SelfInput] string prefix = "",
        [SelfInput] bool ignoreCase = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return text.StartsWith(prefix, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [ScenarioMethod("lang.kitopiaex.utility.ends_with", "text=lang.kitopiaex.text",
        "suffix=lang.kitopiaex.batch_rename.suffix", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.result", Id = "text.ends-with")]
    public static bool EndsWith([SelfInput] string text = "", [SelfInput] string suffix = "",
        [SelfInput] bool ignoreCase = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return text.EndsWith(suffix, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [ScenarioMethod("lang.kitopiaex.utility.text_index_of", "text=lang.kitopiaex.text",
        "find=lang.kitopiaex.batch_rename.find", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.match_index", Id = "text.index-of")]
    public static int IndexOf([SelfInput] string text = "", [SelfInput] string find = "",
        [SelfInput] bool ignoreCase = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (find.Length == 0) return 0;
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var starts = StringInfo.ParseCombiningCharacters(text);
        // Only return spans that text.substring can reproduce using text-element indexes.
        for (var i = text.IndexOf(find, comparison); i >= 0; i = text.IndexOf(find, i + 1, comparison))
        {
            ct.ThrowIfCancellationRequested();
            var index = Array.BinarySearch(starts, i);
            var end = i + find.Length;
            if (index >= 0 && (end == text.Length || Array.BinarySearch(starts, end) >= 0)) return index;
        }
        return -1;
    }

    [ScenarioMethod("lang.kitopiaex.utility.between", "text=lang.kitopiaex.text",
        "start=lang.kitopiaex.utility.start_marker", "end=lang.kitopiaex.utility.end_marker",
        "fallback=lang.kitopiaex.utility.fallback", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.text", Id = "text.between")]
    public static string Between([SelfInput] string text = "", [SelfInput] string start = "[",
        [SelfInput] string end = "]", [SelfInput] string fallback = "", [SelfInput] bool ignoreCase = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(start);
        ArgumentException.ThrowIfNullOrEmpty(end);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var from = text.IndexOf(start, comparison);
        if (from < 0) return fallback;
        from += start.Length;
        var to = text.IndexOf(end, from, comparison);
        return to < 0 ? fallback : text[from..to];
    }

    [ScenarioMethod("lang.kitopiaex.utility.remove_blank_lines", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.text", Id = "text.remove-blank-lines")]
    public static string RemoveBlankLines([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new StringBuilder();
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            ct.ThrowIfCancellationRequested();
            if (line.IsWhiteSpace()) continue;
            if (result.Length > 0) result.Append('\n');
            result.Append(line);
        }
        return result.ToString();
    }

    [ScenarioMethod("lang.kitopiaex.utility.collapse_whitespace", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.text", Id = "text.collapse-whitespace")]
    public static string CollapseWhitespace([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return new RegexNodes().Replace(text.Trim(), @"\s+", " ", ct);
    }

    [ScenarioMethod("lang.kitopiaex.utility.pad", "text=lang.kitopiaex.text",
        "width=lang.kitopiaex.utility.pad_width", "padding=lang.kitopiaex.utility.pad_character",
        "right=lang.kitopiaex.utility.pad_right", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "text.pad")]
    public static string Pad([SelfInput] string text = "", [SelfInput] int width = 4,
        [SelfInput] string padding = "0", [SelfInput] bool right = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        if (Length(padding, ct) != 1) throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.pad_invalid"), nameof(padding));
        var count = width - Length(text, ct);
        if (count <= 0) return text;
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)count * padding.Length, 1_000_000L, nameof(width));
        return new StringBuilder(text).Insert(right ? text.Length : 0, padding, count).ToString();
    }

    [ScenarioMethod("lang.kitopiaex.utility.named_template", "values=lang.kitopiaex.utility.dictionary",
        "template=lang.kitopiaex.utility.text_template", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "text.named-template")]
    public static string NamedTemplate(Dictionary<string, object?> values, [SelfInput] string template = "{name}",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var json = new JsonNodes();
        return Regex.Replace(template, @"\{([^{}]+)\}", match =>
        {
            ct.ThrowIfCancellationRequested();
            return json.GetText(values, match.Groups[1].Value, match.Value, ct);
        }, RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    }

    [ScenarioMethod("lang.kitopiaex.utility.name_template", "path=lang.kitopiaex.utility.path",
        "template=lang.kitopiaex.compression.output_name_format", "index=lang.kitopiaex.utility.sequence_number",
        "width=lang.kitopiaex.opencv.width", "height=lang.kitopiaex.opencv.height", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.filename", Id = "text.filename-template")]
    public static string FileNameTemplate([SelfInput, Required] string path = "",
        [SelfInput] string template = "{name}_{index:000}", [SelfInput] int index = 1,
        [SelfInput] int width = 0, [SelfInput] int height = 0, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var extension = Path.GetExtension(path);
        return OutputFileName.FormatImage(template, path, index, width, height, extension) + extension;
    }

    [ScenarioMethod("lang.kitopiaex.utility.extract_urls", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.url_list", Id = "text.extract-urls")]
    public static IReadOnlyList<string> ExtractUrls([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new List<string>();
        foreach (Match match in Regex.Matches(text, @"https?://[^\s<>""'“”‘’，。！？；、（）【】]+",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1)))
        {
            ct.ThrowIfCancellationRequested();
            var candidate = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', '}');
            // Keep balanced parentheses in paths and closing brackets on IPv6 hosts.
            if (candidate.EndsWith(')') && candidate.AsSpan().Count(')') > candidate.AsSpan().Count('(') ||
                candidate.EndsWith(']') && candidate.AsSpan().Count(']') > candidate.AsSpan().Count('['))
                candidate = candidate[..^1];
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var url) && url.Host.Length != 0 && url.UserInfo.Length == 0)
                result.Add(candidate);
        }
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.extract_numbers", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.number_list", Id = "text.extract-numbers")]
    public static IReadOnlyList<string> ExtractNumbers([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return new RegexNodes().Captures(text, @"[+-]?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?", "0", ct);
    }
}
