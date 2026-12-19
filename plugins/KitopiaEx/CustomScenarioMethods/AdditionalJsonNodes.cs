using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Newtonsoft.Json.Linq;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.json")]
public sealed class AdditionalJsonNodes
{
    private const string Json = "json=lang.kitopiaex.utility.json_text";
    private const string DictionaryInput = "dictionary=lang.kitopiaex.utility.dictionary";
    private const string Cancellation = "ct=lang.kitopiaex.utility.cancellation";
    private const string Items = "return=lang.kitopiaex.utility.items";

    [ScenarioMethod("lang.kitopiaex.utility.json_valid", Json, Cancellation,
        "return=lang.kitopiaex.utility.result", Id = "json.is-valid")]
    public static bool IsValid([SelfInput] string json = "{}", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var document = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.json_path_values", Json, "pathExpression=lang.kitopiaex.utility.expression",
        Cancellation, Items, Id = "json.path-values")]
    public static IReadOnlyList<string> PathValues([SelfInput] string json = "{}",
        [SelfInput] string pathExpression = "$.items[*]", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(pathExpression);
        using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(json))
            { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
        var root = JToken.Load(reader);
        if (reader.Read()) throw new JsonException();
        var values = new List<string>();
        var settings = new JsonSelectSettings { RegexMatchTimeout = TimeSpan.FromSeconds(1) };
        foreach (var match in root.SelectTokens(pathExpression, settings))
        {
            ct.ThrowIfCancellationRequested();
            values.Add(match.Type == JTokenType.String ? (string)match! : match.ToString(Newtonsoft.Json.Formatting.None));
        }
        return values;
    }

    [ScenarioMethod("lang.kitopiaex.utility.json_set_path", Json, "pathExpression=lang.kitopiaex.utility.write_path",
        "value=lang.kitopiaex.utility.value", "asJson=lang.kitopiaex.utility.as_json", Cancellation,
        "return=lang.kitopiaex.utility.json_text", Id = "json.set-path")]
    public static string SetPath([SelfInput] string json = "{}", [SelfInput] string pathExpression = "$.text",
        [SelfInput] string value = "", [SelfInput] bool asJson = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var root = JsonNode.Parse(json);
        var replacement = asJson ? JsonNode.Parse(value) : JsonValue.Create(value);
        if (pathExpression == "$") return replacement?.ToJsonString() ?? "null";
        if (!pathExpression.StartsWith('$')) throw InvalidPath();

        var remaining = pathExpression.AsSpan(1);
        var current = root;
        var depth = 0;
        while (!remaining.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            // Do not construct a chain deeper than the default JSON reader can consume.
            if (++depth > 64) throw InvalidPath();
            if (remaining[0] == '.' && current is JsonObject obj)
            {
                remaining = remaining[1..];
                var end = remaining.IndexOfAny('.', '[');
                if (end < 0) end = remaining.Length;
                var key = remaining[..end].ToString();
                if (string.IsNullOrWhiteSpace(key) || key.AsSpan().IndexOfAny('*', ']', '?') >= 0) throw InvalidPath();
                remaining = remaining[end..];
                if (remaining.IsEmpty) obj[key] = replacement;
                else if (!obj.ContainsKey(key)) obj[key] = remaining[0] == '[' ? new JsonArray() : new JsonObject();
                current = obj[key];
            }
            else if (remaining[0] == '[' && current is JsonArray array)
            {
                var end = remaining.IndexOf(']');
                if (end < 2 || !int.TryParse(remaining[1..end], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || index > array.Count) throw InvalidPath();
                remaining = remaining[(end + 1)..];
                if (index == array.Count)
                    array.Add(remaining.IsEmpty ? replacement : remaining[0] == '[' ? new JsonArray() : new JsonObject());
                else if (remaining.IsEmpty) array[index] = replacement;
                current = array[index];
            }
            else throw InvalidPath();
        }
        return root!.ToJsonString();

        static ArgumentException InvalidPath() => new(Lang.Get("lang.kitopiaex.utility.invalid_write_path"), nameof(pathExpression));
    }

    [ScenarioMethod("lang.kitopiaex.utility.dictionary_keys", DictionaryInput, Cancellation, Items, Id = "dictionary.keys")]
    public static IReadOnlyList<string> Keys(Dictionary<string, object?> dictionary, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return [.. dictionary.Keys];
    }

    [ScenarioMethod("lang.kitopiaex.utility.dictionary_values", DictionaryInput, Cancellation, Items, Id = "dictionary.values")]
    public static IReadOnlyList<string> Values(Dictionary<string, object?> dictionary, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var json = new JsonNodes();
        var values = new List<string>(dictionary.Count);
        foreach (var key in dictionary.Keys)
        {
            ct.ThrowIfCancellationRequested();
            values.Add(json.GetText(dictionary, key, "null", ct));
        }
        return values;
    }

    [ScenarioMethod("lang.kitopiaex.utility.dictionary_contains", DictionaryInput, "key=lang.kitopiaex.utility.key",
        Cancellation, "return=lang.kitopiaex.utility.result", Id = "dictionary.contains-key")]
    public static bool ContainsKey(Dictionary<string, object?> dictionary, [SelfInput] string key = "text", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return dictionary.ContainsKey(key);
    }

    [ScenarioMethod("lang.kitopiaex.utility.dictionary_remove", DictionaryInput, "key=lang.kitopiaex.utility.key",
        Cancellation, "return=lang.kitopiaex.utility.dictionary", Id = "dictionary.remove")]
    public static Dictionary<string, object?> Remove(Dictionary<string, object?> dictionary, [SelfInput] string key = "text",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new Dictionary<string, object?>(dictionary, dictionary.Comparer);
        result.Remove(key);
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.dictionary_merge", DictionaryInput, "overrides=lang.kitopiaex.utility.overrides",
        Cancellation, "return=lang.kitopiaex.utility.dictionary", Id = "dictionary.merge")]
    public static Dictionary<string, object?> Merge(Dictionary<string, object?> dictionary, Dictionary<string, object?> overrides,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new Dictionary<string, object?>(dictionary, dictionary.Comparer);
        foreach (var entry in overrides)
        {
            ct.ThrowIfCancellationRequested();
            result[entry.Key] = entry.Value;
        }
        return result;
    }
}
