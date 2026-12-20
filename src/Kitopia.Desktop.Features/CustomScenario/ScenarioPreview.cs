using System.Collections;
using System.Numerics;
using System.Text.Json;
using Kitopia.Feature.Localization;
using OpenCvSharp;
using PluginCore;

namespace Kitopia.Desktop.Features.CustomScenario;

public sealed record ScenarioPreview(string Summary, byte[]? Thumbnail = null)
{
    public string Detail { get; init; } = Summary;
    public string? Caption { get; init; }
    public string? CopyText { get; init; }
    // CopyText can also be a formatted collection or a plugin's description, not original text.
    internal bool IsText { get; init; }
    public Avalonia.Media.Color? Swatch { get; init; }
    public string Display => Caption != null && (Detail.Contains('\n') || HasImage) ? Caption : Summary;
    public bool CanCopy => CopyText != null;
    public bool HasImage => Thumbnail != null;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // Both debug surfaces use the same bounded snapshot. Never expose the raw object to a binding.
    internal static ScenarioPreview Inspect(object? value, ScenarioPreview? published, bool reveal, Func<object, bool> isProtected)
    {
        const string mask = "••••";
        if (value is null) return new("null");
        if (isProtected(value) || value is string && !reveal) return new(mask);
        if (value is Mat or ScreenCaptureResult)
        {
            var image = value is ScreenCaptureResult capture ? capture.Source : (Mat)value;
            if (published?.Thumbnail == null && (image == null || image.IsDisposed))
                return new(Lang.Get("lang.kitopia.editor.debug_released"));
            var snapshot = published ?? Create(value) ?? new("—");
            if (reveal && value is ScreenCaptureResult && CustomScenarioGlobe.ToolTipConverters.TryGetValue(value.GetType(), out var describe))
            {
                var info = describe(value);
                if (!string.IsNullOrEmpty(info) && !isProtected(info)) return snapshot with { Caption = info };
            }
            return snapshot;
        }
        var type = value.GetType();
        if (value is string text)
        {
            var detail = text;
            var caption = Lang.Format("lang.kitopia.editor.debug_characters", text.Length);
            if (text.Length is > 1 and <= 32768 && text[0] is '{' or '[')
            {
                try
                {
                    using var json = JsonDocument.Parse(text);
                    var root = json.RootElement;
                    caption = Lang.Format("lang.kitopia.editor.debug_json", root.ValueKind == JsonValueKind.Array
                        ? root.GetArrayLength() : root.EnumerateObject().Count());
                    detail = JsonSerializer.Serialize(root, Indented);
                }
                catch (JsonException) { }
            }
            var formatted = published ?? Create(text);
            var summary = text.Length == 0 ? "\"\"" : formatted?.Summary ?? "—";
            if (text.Length == 0) detail = summary;
            if (text.Length < 500 && Path.IsPathFullyQualified(text) && !text.StartsWith(@"\") && !text.StartsWith("//"))
            {
                detail = summary;
                if (Path.GetFileName(Path.TrimEndingDirectorySeparator(text)) is { Length: > 0 } name) summary = name;
            }
            var color = text.Length is 7 or 9 && text[0] == '#' && Avalonia.Media.Color.TryParse(text, out var parsed)
                ? parsed : (Avalonia.Media.Color?)null;
            return new(summary) { IsText = true, CopyText = text, Swatch = color, Caption = caption, Detail = color is { } c
                ? $"{text} · ARGB({c.A}, {c.R}, {c.G}, {c.B})" : detail };
        }
        if (value is Avalonia.Media.Color swatch)
            return new(swatch.ToString()) { Swatch = swatch, CopyText = swatch.ToString(),
                Detail = $"{swatch} · ARGB({swatch.A}, {swatch.R}, {swatch.G}, {swatch.B})" };
        if (value is bool or byte or sbyte or short or ushort or int or uint or long or ulong or nint or nuint or float or double
            or decimal or BigInteger or DateTime or DateTimeOffset or TimeSpan or Enum)
        {
            var full = value switch
            {
                DateTime date => date.ToString("O"), DateTimeOffset date => date.ToString("O"),
                _ => value.ToString()!
            };
            return new((published ?? Create(value))?.Summary ?? "—")
            {
                Detail = full, CopyText = full,
                Caption = value is BigInteger ? Lang.Format("lang.kitopia.editor.debug_digits", full.TrimStart('-').Length) : null,
                Swatch = value is bool flag ? flag ? Avalonia.Media.Colors.MediumSeaGreen : Avalonia.Media.Colors.IndianRed : null
            };
        }
        if (CustomScenarioGlobe.ToolTipConverters.ContainsKey(type))
        {
            if (!reveal) return new(mask);
            var converted = published ?? Create(value);
            return converted == null || isProtected(converted.Summary) ? new(mask) : converted with
            {
                Caption = value is Array results ? Lang.Format("lang.kitopia.editor.debug_items", results.Length) : null,
                CopyText = converted.Detail
            };
        }
        // Only index materialized BCL containers. Never run a plugin enumerator or traverse a cycle.
        if (value is IDictionary map && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) &&
            type.GenericTypeArguments[0] == typeof(string))
        {
            var rows = new List<string>();
            foreach (DictionaryEntry entry in map)
            {
                rows.Add($"{Item(entry.Key)}: {Item(entry.Value)}");
                if (rows.Count == 6) break;
            }
            return Collection(map.Count, rows, "{}");
        }
        if (value is IList items && (value is Array { Rank: 1 } array && array.GetLowerBound(0) == 0 ||
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)))
        {
            var count = items.Count;
            var rows = Enumerable.Range(0, Math.Min(6, count)).Select(i => $"[{i}] {Item(items[i])}");
            return Collection(count, rows, "[]");
        }
        if (value is JsonElement element && reveal) return new(Item(element));
        return new($"<{type.Name}>");

        string Item(object? item)
        {
            if (item is JsonElement json)
            {
                if (json.ValueKind is JsonValueKind.Array or JsonValueKind.Object) return $"<{json.ValueKind}>";
                item = ScenarioMethodNode.ConvertJsonValue(json);
            }
            if (item != null && isProtected(item)) return mask;
            if (item is string s) return !reveal ? mask : s.Length == 0 ? "\"\"" : s.Length > 120 ? s[..120] + "…" : s;
            return item switch
            {
                null => "null",
                bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or BigInteger
                    or DateTime or DateTimeOffset or TimeSpan or Enum => Create(item)?.Summary ?? "—",
                _ => $"<{item.GetType().Name}>"
            };
        }

        static ScenarioPreview Collection(int count, IEnumerable<string> rows, string empty)
        {
            if (count == 0) return new(empty) { CopyText = empty };
            var detail = string.Join('\n', rows);
            if (count > 6) detail += "\n" + Lang.Format("lang.kitopia.editor.debug_more", count - 6);
            return new(Lang.Format("lang.kitopia.editor.debug_items", count)) { Detail = detail, CopyText = detail };
        }
    }

    internal static ScenarioPreview? Create(object? value)
    {
        if (value is null) return null;
        try
        {
            if (value is ScreenCaptureResult capture) value = capture.Source;
            if (value is null) return null;
            if (value is Mat image)
            {
                if (image.IsDisposed || image.Empty()) return null;
                var scale = Math.Min(1d, 256d / Math.Max(image.Width, image.Height));
                var size = new Size(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
                using var small = new Mat();
                if (scale < 1) Cv2.Resize(image, small, size, 0, 0, InterpolationFlags.Linear);
                var pixels = scale < 1 ? small : image;
                var format = image.Channels() switch { 1 => "Gray", 3 => "BGR", 4 => "BGRA", _ => "" };
                Cv2.ImEncode(".png", pixels, out var bytes);
                return new($"{image.Width} × {image.Height} · {format} {image.Type()}", bytes);
            }
            var summary = value switch
            {
                string text => FormatText(text),
                _ when CustomScenarioGlobe.ToolTipConverters.TryGetValue(value.GetType(), out var converter) => converter(value),
                IReadOnlyList<string> items when value is string[] || value.GetType() == typeof(List<string>) =>
                    $"[{items.Count}]\n" + string.Join("\n", items.Take(6).Select(FormatText)),
                IEnumerable => $"<{value.GetType().Name}>",
                _ => value.ToString() ?? ""
            };
            return new(summary.Length <= 500 ? summary : summary[..500] + "…");
        }
        catch (Exception ex)
        {
            // A preview failure must never change the outcome of a scenario.
            Serilog.Log.Debug(ex, "Scenario preview unavailable");
            return null;
        }
    }

    private static string FormatText(string text)
    {
        if (text.Length > 500) return text[..500] + "…";
        if (Path.IsPathFullyQualified(text) && !text.StartsWith(@"\") && !text.StartsWith("//") && File.Exists(text))
            return $"{text} · {new FileInfo(text).Length:N0} B";
        return text;
    }
}
