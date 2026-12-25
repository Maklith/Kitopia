using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.text")]
public sealed class TextNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.substring", "text=lang.kitopiaex.text", "start=lang.kitopiaex.utility.index",
        "length=lang.kitopiaex.utility.slice_length", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "text.substring")]
    public string Substring([SelfInput] string text = "", [SelfInput] int start = 0,
        [SelfInput] int length = -1, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(length, -1);
        var characters = new StringInfo(text);
        var remaining = characters.LengthInTextElements - start;
        if (remaining <= 0 || length == 0) return "";
        return characters.SubstringByTextElements(start, length == -1 ? remaining : Math.Min(length, remaining));
    }

    [ScenarioMethod("lang.kitopiaex.utility.concat", "left=lang.kitopiaex.utility.left", "right=lang.kitopiaex.utility.right",
        "separator=lang.kitopiaex.text_separator", "return=lang.kitopiaex.text", Id = "text.concat")]
    public string Concat([SelfInput] string left = "", [SelfInput] string right = "", [SelfInput] string separator = "", CancellationToken ct = default) =>
        left + separator + right;

    [ScenarioMethod("lang.kitopiaex.utility.is_blank", "text=lang.kitopiaex.text",
        "return=lang.kitopiaex.utility.result", Id = "text.is-blank")]
    public bool IsBlank([SelfInput] string text = "", CancellationToken ct = default) => string.IsNullOrWhiteSpace(text);

    [ScenarioMethod("lang.kitopiaex.utility.trim", "text=lang.kitopiaex.text", "return=lang.kitopiaex.text", Id = "text.trim")]
    public string Trim([SelfInput] string text = "", CancellationToken ct = default) => text.Trim();

    [ScenarioMethod("lang.kitopiaex.utility.replace", "text=lang.kitopiaex.text", "find=lang.kitopiaex.batch_rename.find",
        "replacement=lang.kitopiaex.batch_rename.replace", "return=lang.kitopiaex.text", Id = "text.replace")]
    public string Replace([SelfInput] string text = "", [SelfInput] string find = " ", [SelfInput] string replacement = "", CancellationToken ct = default) =>
        text.Replace(find, replacement, StringComparison.Ordinal);

    [ScenarioMethod("lang.kitopiaex.utility.contains", "text=lang.kitopiaex.text", "find=lang.kitopiaex.batch_rename.find",
        "ignoreCase=lang.kitopiaex.utility.ignore_case", "return=lang.kitopiaex.utility.result", Id = "text.contains")]
    public bool Contains([SelfInput] string text = "", [SelfInput] string find = "", [SelfInput] bool ignoreCase = false, CancellationToken ct = default) =>
        text.Contains(find, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [ScenarioMethod("lang.kitopiaex.utility.split", "text=lang.kitopiaex.text", "separator=lang.kitopiaex.text_separator",
        "return=lang.kitopiaex.utility.items", Id = "text.split")]
    public IReadOnlyList<string> Split([SelfInput] string text = "", [SelfInput] string separator = "\n", CancellationToken ct = default) =>
        (separator == "\n" ? text.ReplaceLineEndings("\n") : text).Split(separator, StringSplitOptions.None);
}

[ScenarioMethodCategory("lang.kitopiaex.utility.regex")]
public sealed class RegexNodes
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    [ScenarioMethod("lang.kitopiaex.utility.captures", "text=lang.kitopiaex.text", "pattern=lang.kitopiaex.utility.pattern",
        "group=lang.kitopiaex.utility.group", "return=lang.kitopiaex.utility.items", Id = "regex.captures")]
    public IReadOnlyList<string> Captures([SelfInput] string text = "", [SelfInput] string pattern = @"(\d+)",
        [SelfInput] string group = "1", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var regex = new Regex(pattern, RegexOptions.CultureInvariant, Timeout);
        var number = int.TryParse(group, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? index : regex.GroupNumberFromName(group);
        if (!regex.GetGroupNumbers().Contains(number)) throw new ArgumentException(nameof(group));
        var result = new List<string>();
        foreach (Match match in regex.Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            foreach (Capture capture in match.Groups[number].Captures) result.Add(capture.Value);
        }
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.is_match", "text=lang.kitopiaex.text", "pattern=lang.kitopiaex.utility.pattern",
        "return=lang.kitopiaex.utility.result", Id = "regex.is-match")]
    public bool IsMatch([SelfInput] string text = "", [SelfInput] string pattern = @"\d+", CancellationToken ct = default) =>
        Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, Timeout);

    [ScenarioMethod("lang.kitopiaex.utility.matches", "text=lang.kitopiaex.text", "pattern=lang.kitopiaex.utility.pattern",
        "return=lang.kitopiaex.utility.items", Id = "regex.matches")]
    public IReadOnlyList<string> Matches([SelfInput] string text = "", [SelfInput] string pattern = @"\d+", CancellationToken ct = default) =>
        Regex.Matches(text, pattern, RegexOptions.CultureInvariant, Timeout).Select(match => match.Value).ToArray();

    [ScenarioMethod("lang.kitopiaex.utility.regex_replace", "text=lang.kitopiaex.text", "pattern=lang.kitopiaex.utility.pattern",
        "replacement=lang.kitopiaex.batch_rename.replace", "return=lang.kitopiaex.text", Id = "regex.replace")]
    public string Replace([SelfInput] string text = "", [SelfInput] string pattern = @"\s+", [SelfInput] string replacement = " ", CancellationToken ct = default) =>
        Regex.Replace(text, pattern, replacement, RegexOptions.CultureInvariant, Timeout);
}

[ScenarioMethodCategory("lang.kitopiaex.utility.lists")]
public sealed class ListNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.single", "item=lang.kitopiaex.utility.item",
        "return=lang.kitopiaex.utility.items", Id = "list.single")]
    public IReadOnlyList<string> Single([SelfInput] string item = "", CancellationToken ct = default) => [item];

    [ScenarioMethod("lang.kitopiaex.utility.at", "items=lang.kitopiaex.utility.items", "index=lang.kitopiaex.utility.index",
        "fallback=lang.kitopiaex.utility.fallback", "return=lang.kitopiaex.utility.item", Id = "list.at")]
    public string At(IReadOnlyList<string> items, [SelfInput] int index = 0, [SelfInput] string fallback = "", CancellationToken ct = default) =>
        index >= 0 && index < items.Count ? items[index] : fallback;

    [ScenarioMethod("lang.kitopiaex.utility.count", "items=lang.kitopiaex.utility.items",
        "return=lang.kitopiaex.utility.size", Id = "list.count")]
    public int Count(IReadOnlyList<string> items, CancellationToken ct = default) => items.Count;

    [ScenarioMethod("lang.kitopiaex.utility.join", "items=lang.kitopiaex.utility.items",
        "separator=lang.kitopiaex.text_separator", "return=lang.kitopiaex.text", Id = "list.join")]
    public string Join(IReadOnlyList<string> items, [SelfInput] string separator = "\n", CancellationToken ct = default) => string.Join(separator, items);
}

[ScenarioMethodCategory("lang.kitopiaex.utility.json")]
public sealed class JsonNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.array", "json=lang.kitopiaex.utility.json_text",
        "return=lang.kitopiaex.utility.items", Id = "json.parse-array")]
    public IReadOnlyList<string> ParseArray([SelfInput] string json = "[]", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array) throw new JsonException(Lang.Get("lang.kitopiaex.utility.array_required"));
        var items = new List<string>(root.GetArrayLength());
        foreach (var item in root.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            items.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText());
        }
        return items;
    }

    [ScenarioMethod("lang.kitopiaex.utility.json_path", "json=lang.kitopiaex.utility.json_text",
        "pathExpression=lang.kitopiaex.utility.expression", "fallback=lang.kitopiaex.utility.fallback",
        "return=lang.kitopiaex.text", Id = "json.path")]
    public string PathValue([SelfInput] string json = "{}", [SelfInput] string pathExpression = "$.items[0]",
        [SelfInput] string fallback = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(pathExpression);
        using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(json))
            { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
        var root = JToken.Load(reader);
        if (reader.Read()) throw new JsonException();
        var value = root.SelectToken(pathExpression, new JsonSelectSettings { RegexMatchTimeout = TimeSpan.FromSeconds(1) });
        return value?.Type switch
        {
            null or JTokenType.Null => fallback,
            JTokenType.String => (string)value!,
            _ => value.ToString(Newtonsoft.Json.Formatting.None)
        };
    }

    [ScenarioMethod("lang.kitopiaex.utility.parse", "json=lang.kitopiaex.utility.json_text",
        "return=lang.kitopiaex.utility.dictionary", Id = "json.parse")]
    public Dictionary<string, object?> Parse([SelfInput] string json = "{}", CancellationToken ct = default) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json) ?? throw new JsonException(Lang.Get("lang.kitopiaex.utility.object_required"));

    [ScenarioMethod("lang.kitopiaex.utility.serialize", "dictionary=lang.kitopiaex.utility.dictionary",
        "return=lang.kitopiaex.utility.json_text", Id = "json.serialize")]
    public string Serialize(Dictionary<string, object?> dictionary, CancellationToken ct = default) => JsonSerializer.Serialize(dictionary);

    [ScenarioMethod("lang.kitopiaex.utility.get", "dictionary=lang.kitopiaex.utility.dictionary", "key=lang.kitopiaex.utility.key",
        "fallback=lang.kitopiaex.utility.fallback", "return=lang.kitopiaex.text", Id = "dictionary.get-text")]
    public string GetText(Dictionary<string, object?> dictionary, [SelfInput] string key = "text", [SelfInput] string fallback = "", CancellationToken ct = default) =>
        dictionary.GetValueOrDefault(key) switch
        {
            null => fallback,
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } value => value.GetString()!,
            JsonElement value => value.GetRawText(),
            var value => JsonSerializer.Serialize(value)
        };

    [ScenarioMethod("lang.kitopiaex.utility.set", "dictionary=lang.kitopiaex.utility.dictionary", "key=lang.kitopiaex.utility.key",
        "value=lang.kitopiaex.utility.value", "return=lang.kitopiaex.utility.dictionary", Id = "dictionary.set")]
    public Dictionary<string, object?> Set(Dictionary<string, object?> dictionary, object value, [SelfInput] string key = "text", CancellationToken ct = default) =>
        new(dictionary, dictionary.Comparer) { [key] = value };
}

[ScenarioMethodCategory("lang.kitopiaex.utility.logic")]
public sealed class LogicNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.from_integer", "value=lang.kitopiaex.utility.value",
        "return=lang.kitopiaex.utility.value", Id = "math.from-integer")]
    public double FromInteger([SelfInput] int value = 0, CancellationToken ct = default) => value;

    [ScenarioMethod("lang.kitopiaex.utility.number", "text=lang.kitopiaex.text", "return=lang.kitopiaex.utility.value", Id = "math.parse")]
    public double ParseNumber([SelfInput] string text = "0", CancellationToken ct = default) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    [ScenarioMethod("lang.kitopiaex.utility.calculate", "left=lang.kitopiaex.utility.left", "right=lang.kitopiaex.utility.right",
        "operation=lang.kitopiaex.utility.operator", "return=lang.kitopiaex.utility.result", Id = "math.calculate")]
    public double Calculate([SelfInput] double left = 0, [SelfInput] double right = 0, [SelfInput] string operation = "+", CancellationToken ct = default) =>
        operation.Trim() switch
        {
            "+" => left + right,
            "-" => left - right,
            "*" => left * right,
            "/" or "%" when right == 0 => throw new DivideByZeroException(),
            "/" => left / right,
            "%" => left % right,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

    [ScenarioMethod("lang.kitopiaex.utility.compare", "left=lang.kitopiaex.utility.left", "right=lang.kitopiaex.utility.right",
        "operation=lang.kitopiaex.utility.operator", "return=lang.kitopiaex.utility.result", Id = "math.compare")]
    public bool Compare([SelfInput] double left = 0, [SelfInput] double right = 0, [SelfInput] string operation = ">", CancellationToken ct = default) =>
        operation.Trim() switch
        {
            "=" or "==" => left == right,
            "!=" => left != right,
            ">" => left > right,
            ">=" => left >= right,
            "<" => left < right,
            "<=" => left <= right,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

    [ScenarioMethod("lang.kitopiaex.utility.boolean", "left=lang.kitopiaex.utility.left", "right=lang.kitopiaex.utility.right",
        "operation=lang.kitopiaex.utility.operator", "return=lang.kitopiaex.utility.result", Id = "logic.boolean")]
    public bool Boolean([SelfInput] bool left = false, [SelfInput] bool right = false, [SelfInput] string operation = "AND", CancellationToken ct = default) =>
        operation.Trim().ToUpperInvariant() switch
        {
            "AND" => left && right,
            "OR" => left || right,
            "XOR" => left ^ right,
            "NOT" => !left,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

    [ScenarioMethod("lang.kitopiaex.utility.format_number", "value=lang.kitopiaex.utility.value", "format=lang.kitopiaex.utility.format",
        "return=lang.kitopiaex.text", Id = "math.format")]
    public string FormatNumber([SelfInput] double value = 0, [SelfInput] string format = "G", CancellationToken ct = default) =>
        value.ToString(format, CultureInfo.InvariantCulture);
}

[ScenarioMethodCategory("lang.kitopiaex.utility.time")]
public sealed class DateTimeNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.date_difference", "start=lang.kitopiaex.utility.start_date",
        "end=lang.kitopiaex.utility.end_date", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.elapsed_seconds", Id = "time.difference")]
    public double Difference([SelfInput, Required] string start = "", [SelfInput, Required] string end = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var from = DateTimeOffset.Parse(start, CultureInfo.InvariantCulture);
        var to = DateTimeOffset.Parse(end, CultureInfo.InvariantCulture);
        return (to - from).TotalSeconds;
    }

    [ScenarioMethod("lang.kitopiaex.utility.now", "utc=lang.kitopiaex.utility.utc", "format=lang.kitopiaex.utility.format",
        "return=lang.kitopiaex.utility.date", Id = "time.now")]
    public string Now([SelfInput] bool utc = false, [SelfInput] string format = "O", CancellationToken ct = default) =>
        (utc ? DateTimeOffset.UtcNow : DateTimeOffset.Now).ToString(format, CultureInfo.InvariantCulture);

    [ScenarioMethod("lang.kitopiaex.utility.date_offset", "date=lang.kitopiaex.utility.date", "days=lang.kitopiaex.utility.days",
        "format=lang.kitopiaex.utility.format", "return=lang.kitopiaex.utility.date", Id = "time.offset")]
    public string OffsetDate([SelfInput] string date = "", [SelfInput] double days = 0, [SelfInput] string format = "yyyy-MM-dd", CancellationToken ct = default)
    {
        var start = string.IsNullOrWhiteSpace(date) ? DateTimeOffset.Now : DateTimeOffset.Parse(date, CultureInfo.InvariantCulture);
        return start.AddDays(days).ToString(format, CultureInfo.InvariantCulture);
    }

    [ScenarioMethod("lang.kitopiaex.utility.delay", "milliseconds=lang.kitopiaex.utility.milliseconds",
        "ct=lang.kitopiaex.utility.cancellation", Id = "time.delay")]
    public Task Delay([SelfInput] int milliseconds = 1000, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        return Task.Delay(milliseconds, ct);
    }
}

[ScenarioMethodCategory("lang.kitopiaex.utility.files")]
public sealed class FileNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.combine", "directory=lang.kitopiaex.utility.directory", "name=lang.kitopiaex.utility.filename",
        "return=lang.kitopiaex.utility.path", Id = "path.combine")]
    public string Combine([SelfInput] string directory = "", [SelfInput] string name = "", CancellationToken ct = default) => Path.Combine(directory, name);

    [ScenarioMethod("lang.kitopiaex.utility.basename", "path=lang.kitopiaex.utility.path", "extension=lang.kitopiaex.utility.extension",
        "return=lang.kitopiaex.utility.filename", Id = "path.filename")]
    public string FileName([SelfInput] string path = "", [SelfInput] bool extension = true, CancellationToken ct = default) =>
        extension ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);

    [ScenarioMethod("lang.kitopiaex.utility.get_extension", "path=lang.kitopiaex.utility.path",
        "return=lang.kitopiaex.utility.file_extension", Id = "path.extension")]
    public string Extension([SelfInput] string path = "", CancellationToken ct = default) => Path.GetExtension(path);

    [ScenarioMethod("lang.kitopiaex.utility.change_extension", "path=lang.kitopiaex.utility.path",
        "extension=lang.kitopiaex.utility.file_extension", "return=lang.kitopiaex.utility.path", Id = "path.change-extension")]
    public string ChangeExtension([SelfInput] string path = "", [SelfInput] string extension = ".txt", CancellationToken ct = default)
    {
        if (extension.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.name_only"), nameof(extension));
        return Path.ChangeExtension(path, extension.Length == 0 ? null : extension);
    }

    [ScenarioMethod("lang.kitopiaex.utility.create_folder", "directory=lang.kitopiaex.utility.directory",
        "return=lang.kitopiaex.utility.directory", Id = "path.create-directory")]
    public string CreateDirectory([SelfInput, Required] string directory = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Directory.CreateDirectory(directory).FullName;
    }

    [ScenarioMethod("lang.kitopiaex.utility.reveal", "path=lang.kitopiaex.utility.path", Id = "path.reveal")]
    public void Reveal([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        var folder = Directory.Exists(fullPath);
        if (!folder && !File.Exists(fullPath))
            throw new FileNotFoundException(Lang.Get("lang.kitopiaex.utility.path_unavailable"), fullPath);
        Kitopia.ISearchItemTool.OpenFolder(new SearchViewItem
        {
            OnlyKey = fullPath, ItemDisplayName = Path.GetFileName(fullPath),
            FileType = folder ? FileType.文件夹 : FileType.文件
        });
    }

    [ScenarioMethod("lang.kitopiaex.utility.parent", "path=lang.kitopiaex.utility.path",
        "return=lang.kitopiaex.utility.directory", Id = "path.directory")]
    public string DirectoryName([SelfInput] string path = "", CancellationToken ct = default) => Path.GetDirectoryName(path) ?? "";

    [ScenarioMethod("lang.kitopiaex.utility.exists", "path=lang.kitopiaex.utility.path",
        "return=lang.kitopiaex.utility.result", Id = "path.exists")]
    public bool Exists([SelfInput] string path = "", CancellationToken ct = default) => Path.Exists(path);

    [ScenarioMethod("lang.kitopiaex.utility.list_files", "directory=lang.kitopiaex.utility.directory", "pattern=lang.kitopiaex.utility.glob",
        "return=lang.kitopiaex.utility.paths", Id = "file.list")]
    public IReadOnlyList<string> ListFiles([SelfInput, Required] string directory = "", [SelfInput] string pattern = "*", CancellationToken ct = default) =>
        Directory.EnumerateFiles(directory, pattern).Order(StringComparer.Ordinal).ToArray();

    [ScenarioMethod("lang.kitopiaex.utility.read", "path=lang.kitopiaex.utility.path", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "file.read-text")]
    public Task<string> ReadText([SelfInput, Required] string path = "", CancellationToken ct = default) => File.ReadAllTextAsync(path, ct);

    [ScenarioMethod("lang.kitopiaex.utility.write", "path=lang.kitopiaex.utility.destination", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.saved_path", Id = "file.create-text")]
    public async Task<string> CreateText([SelfInput, Required] string path = "", [SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var destination = Path.GetFullPath(path);
        await using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
        return destination;
    }

    [ScenarioMethod("lang.kitopiaex.utility.copy", "source=lang.kitopiaex.utility.source", "destination=lang.kitopiaex.utility.destination",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.saved_path", Id = "file.copy-new")]
    public async Task<string> Copy([SelfInput, Required] string source = "", [SelfInput, Required] string destination = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.GetFullPath(destination);
        await using var input = File.OpenRead(source);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
        return path;
    }
}

[ScenarioMethodCategory("lang.kitopiaex.utility.interaction")]
public sealed class InteractionNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.clipboard_text", "return=lang.kitopiaex.text", Id = "clipboard.read-text")]
    public string ClipboardText(CancellationToken ct = default) => Kitopia.ServiceProvider.GetRequiredService<IClipboardService>().GetText() ?? "";

    [ScenarioMethod("lang.kitopiaex.utility.clipboard_files", "return=lang.kitopiaex.utility.paths", Id = "clipboard.read-files")]
    public IReadOnlyList<string> ClipboardFiles(CancellationToken ct = default) => Kitopia.ServiceProvider.GetRequiredService<IClipboardService>().GetFiles();

    [ScenarioMethod("lang.kitopiaex.utility.notify", "text=lang.kitopiaex.text", "title=lang.kitopiaex.utility.title",
        "ct=lang.kitopiaex.utility.cancellation", Id = "interaction.notify")]
    public Task Notify([SelfInput] string text = "", [SelfInput] string title = "Kitopia", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Kitopia.ServiceProvider.GetRequiredService<PluginCore.Notifications.INotificationService>().NotifyAsync(title, text);
    }

    [ScenarioMethod("lang.kitopiaex.utility.prompt", "title=lang.kitopiaex.utility.title", "initial=lang.kitopiaex.utility.initial",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.text", Id = "interaction.prompt")]
    public async Task<string> Prompt([SelfInput] string title = "Kitopia", [SelfInput] string initial = "", CancellationToken ct = default)
    {
        var result = await DialogNodes.ShowTextAsync(title, "", initial, 0, ct).ConfigureAwait(false);
        return result.Confirmed ? result.Text : throw new TaskCanceledException();
    }

    [AutoUnbox]
    public sealed record PathResult([property: AutoUnboxProperty] string Path)
    {
        [AutoUnboxProperty] public bool Confirmed => !string.IsNullOrWhiteSpace(Path);
    }

    [AutoUnbox]
    public sealed record PathsResult([property: AutoUnboxProperty] IReadOnlyList<string> Paths)
    {
        [AutoUnboxProperty] public bool Confirmed => Paths.Count > 0;
    }

    [ScenarioMethod("lang.kitopiaex.utility.pick_file", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.path", "Path=lang.kitopiaex.utility.path", "Confirmed=lang.kitopiaex.dialog.confirmed",
        Id = "interaction.pick-file")]
    public async Task<PathResult> PickFile(CancellationToken ct = default) =>
        new((await PickFiles(false, ct).ConfigureAwait(false)).Paths.FirstOrDefault() ?? "");

    [ScenarioMethod("lang.kitopiaex.utility.pick_save_path", "fileName=lang.kitopiaex.utility.filename",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.save_path", "Path=lang.kitopiaex.save_path",
        "Confirmed=lang.kitopiaex.dialog.confirmed", Id = "interaction.pick-save-path")]
    public Task<PathResult> PickSavePath([SelfInput] string fileName = "", CancellationToken ct = default) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (DesktopInteractionNodes.ActiveWindow()?.StorageProvider is not { CanSave: true } storage)
                throw new NotSupportedException(Lang.Get("lang.kitopiaex.utility.picker_unavailable"));
            using var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Lang.Get("lang.kitopiaex.utility.pick_save_path"),
                SuggestedFileName = string.IsNullOrWhiteSpace(fileName) ? null : Path.GetFileName(fileName)
            });
            ct.ThrowIfCancellationRequested();
            return new PathResult(file?.TryGetLocalPath() ?? "");
        });

    [ScenarioMethod("lang.kitopiaex.utility.pick", "multiple=lang.kitopiaex.utility.multiple", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.paths", "Paths=lang.kitopiaex.utility.paths", "Confirmed=lang.kitopiaex.dialog.confirmed",
        Id = "interaction.pick-files")]
    public Task<PathsResult> PickFiles([SelfInput] bool multiple = true, CancellationToken ct = default) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (DesktopInteractionNodes.ActiveWindow()?.StorageProvider is not { CanOpen: true } storage)
                throw new NotSupportedException(Lang.Get("lang.kitopiaex.utility.picker_unavailable"));
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Lang.Get(multiple ? "lang.kitopiaex.utility.pick" : "lang.kitopiaex.utility.pick_file"), AllowMultiple = multiple
            });
            try
            {
                ct.ThrowIfCancellationRequested();
                return new PathsResult(files.Select(file => file.TryGetLocalPath()).OfType<string>()
                    .Where(path => !string.IsNullOrWhiteSpace(path)).ToArray());
            }
            finally
            {
                foreach (var file in files) file.Dispose();
            }
        });
}

[ScenarioMethodCategory("lang.kitopiaex.utility.windows")]
public sealed class WindowNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.find_window", "title=lang.kitopiaex.utility.title",
        "return=lang.kitopiaex.utility.window", Id = "window.find")]
    public nint Find([SelfInput, Required] string title = "", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return Kitopia.ServiceProvider.GetRequiredService<IWindowTool>().GetAllWindows()
            .FirstOrDefault(window => window.Title?.Contains(title, StringComparison.OrdinalIgnoreCase) == true).Hwnd;
    }

    [ScenarioMethod("lang.kitopiaex.utility.window_title", "handle=lang.kitopiaex.utility.window",
        "return=lang.kitopiaex.utility.title", Id = "window.title")]
    public string Title(nint handle, CancellationToken ct = default) => Kitopia.ServiceProvider.GetRequiredService<IWindowTool>().GetAllWindows()
        .FirstOrDefault(window => window.Hwnd == handle).Title ?? "";

    [ScenarioMethod("lang.kitopiaex.utility.activate", "handle=lang.kitopiaex.utility.window", Id = "window.activate")]
    public void Activate(nint handle, CancellationToken ct = default)
    {
        if (handle == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.window_required"), nameof(handle));
        Kitopia.ServiceProvider.GetRequiredService<IWindowTool>().SetForegroundWindow(handle);
    }

    [ScenarioMethod("lang.kitopiaex.utility.pin", "handle=lang.kitopiaex.utility.window",
        "topmost=lang.kitopiaex.utility.topmost", Id = "window.topmost")]
    public void SetTopmost(nint handle, [SelfInput] bool topmost = true, CancellationToken ct = default)
    {
        if (handle == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.window_required"), nameof(handle));
        Kitopia.ServiceProvider.GetRequiredService<IWindowTool>().SetWindowTopMost(handle, topmost);
    }
}
