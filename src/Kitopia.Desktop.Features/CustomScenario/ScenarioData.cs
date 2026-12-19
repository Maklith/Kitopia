using System.Collections;
using System.Numerics;
using System.Text.Json;
using Kitopia.Feature.Localization;
using PluginCore;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

internal static class ScenarioData
{
    // Preserve exact element types (including value types); never silently coerce a heterogeneous list.
    internal static Array ToArray(List<object?> values, Type? element = null)
    {
        element ??= values.FirstOrDefault()?.GetType() ?? typeof(object);
        if (element == typeof(object) || values.Any(value => !element.IsInstanceOfType(value))) return values.ToArray();
        var result = Array.CreateInstance(element, values.Count);
        for (var i = 0; i < values.Count; i++) result.SetValue(values[i], i);
        return result;
    }

    internal static Type? ElementType(Type type) => type.IsArray ? type.GetElementType() : type.GetInterfaces().Append(type)
        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))?.GetGenericArguments()[0];

    // A retained list or record keeps its images alive across iterations. Plugin containers may be cyclic.
    internal static IEnumerable<OpenCvSharp.Mat> Images(object? value)
    {
        if (value is ScreenCaptureResult { Source: { } source }) yield return source;
        else if (value is OpenCvSharp.Mat mat) yield return mat;
        else if (value is IEnumerable and not string)
        {
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<object>();
            pending.Push(value);
            while (pending.TryPop(out var item))
            {
                if (!visited.Add(item)) continue;
                var children = item switch
                {
                    IDictionary map => map.Values,
                    IList list => list,
                    IEnumerable list when ElementType(item.GetType()) != null => list,
                    _ => null
                };
                if (children == null) continue;
                foreach (var child in children)
                {
                    if (child is ScreenCaptureResult { Source: { } image }) yield return image;
                    else if (child is OpenCvSharp.Mat native) yield return native;
                    else if (child is IEnumerable and not string) pending.Push(child);
                }
            }
        }
    }

    internal static Dictionary<string, Type> Schema(string schema)
    {
        var types = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var field in schema.Split(',', StringSplitOptions.TrimEntries))
        {
            var pair = field.Split(':', StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair[0].Length == 0 || !types.TryAdd(pair[0], pair[1] switch
                {
                    "int" or "int32" => typeof(int), "string" => typeof(string), "double" => typeof(double),
                    "bool" or "boolean" => typeof(bool), "bigint" => typeof(BigInteger),
                    "list" => typeof(IEnumerable), "record" => typeof(Dictionary<string, object?>),
                    _ => throw new FormatException(Lang.Get("lang.kitopia.flow.invalidSchema"))
                })) throw new FormatException(Lang.Get("lang.kitopia.flow.invalidSchema"));
        }
        return types;
    }

    internal static object? Read(object? value) => value is JsonElement json ? ScenarioMethodNode.ConvertJsonValue(json) : value;

    internal static Dictionary<string, object?> Record(Dictionary<string, object?> dictionary, string schema)
    {
        var record = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, type) in Schema(schema))
        {
            var value = Read(dictionary.GetValueOrDefault(name));
            if (type == typeof(double) && value is int or long) value = Convert.ToDouble(value);
            if (type == typeof(BigInteger) && value is int or long) value = new BigInteger(Convert.ToInt64(value));
            if (!type.IsInstanceOfType(value) || type == typeof(IEnumerable) && ElementType(value!.GetType()) == null)
                throw new InvalidOperationException(Lang.Format("lang.kitopia.flow.invalidField", name));
            record.Add(name, value);
        }
        return record;
    }
}
