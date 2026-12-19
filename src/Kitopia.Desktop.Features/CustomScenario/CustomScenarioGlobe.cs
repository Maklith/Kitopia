using System.Numerics;
using Kitopia.Desktop.Features.CustomScenario.CustomScenarioValueSerializer;
using Kitopia.Desktop.Features.Utils;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.CustomScenario;

public static class CustomScenarioGlobe
{
    public static readonly Dictionary<string, string> TypeNames = new()
    {
        { typeof(string).FullName!, "lang.kitopia.string" },
        { typeof(bool).FullName!, "lang.kitopia.boolean_type" },
        { typeof(int).FullName!, "lang.kitopia.types.integer" },
        { typeof(BigInteger).FullName!, "lang.kitopia.types.big_integer" },
        { typeof(double).FullName!, "lang.kitopia.decimal" },
        { typeof(System.Collections.IEnumerable).FullName!, "lang.kitopia.flow.items" },
        { typeof(object).FullName!, "lang.kitopia.any" },
        { typeof(ScreenCaptureResult).FullName!, "lang.kitopia.capture_data" },
        { typeof(Mat).FullName!, "lang.kitopia.image_data" },
        { typeof(IReadOnlyList<string>).FullName!, "lang.kitopia.scenario_input_file_paths" },
        { typeof(nint).FullName!, "lang.kitopia.scenario_input_window_handle" },
        { typeof(InputData[]).FullName!, "lang.kitopia.scenario_input_search_items" },
        { typeof(NodeConnectorClass).FullName!, "lang.kitopia.node_type" }
    };

    public static readonly ObservableDictionary<string, CustomScenarioTriggerInfo> Triggers = new()
    {
        { "Kitopia_SoftwareStarted", new CustomScenarioTriggerInfo { Name = "lang.kitopia.when_kitopia_starts" } },
        {
            "Kitopia_SoftwareShutdown",
            new CustomScenarioTriggerInfo { Name = "lang.kitopia.when_kitopia_exits", Description = "lang.kitopia.this_trigger_does_not_enter_tick" }
        }
    };

    internal static bool IsValidTrigger(string trigger) => ScenarioSchedule.IsReserved(trigger)
        ? ScenarioSchedule.TryParse(trigger, out _)
        : ScenarioExternalTrigger.IsReserved(trigger)
            ? ScenarioExternalTrigger.TryParse(trigger, out _)
            : !string.IsNullOrWhiteSpace(trigger) && Triggers.ContainsKey(trigger);

    public static Dictionary<Type, Func<object, string>> ToolTipConverters = new();

    public static Dictionary<Type, ICustomScenarioValueSerializer> JsonConverters = new()
    {
        { typeof(bool), new BoolCustomScenarioValueSerializer() },
        { typeof(NodeConnectorClass), new NodeConnectorClassCustomScenarioValueSerializer() },
        { typeof(int), new Int32CustomScenarioValueSerializer() },
        { typeof(BigInteger), new BigIntegerCustomScenarioValueSerializer() },
        { typeof(double), new DoubleCustomScenarioValueSerializer() },
        { typeof(Dictionary<string, object?>), new ActionInputDictionaryCustomScenarioValueSerializer() }
    };

    public static IEnumerable<CustomScenarioValueTuple> GetValueTypes(bool forInput)
    {
        IEnumerable<Type> types = JsonConverters.Keys.Prepend(typeof(string));
        if (forInput)
            types = types.Where(type => type != typeof(BigInteger)).Concat([typeof(ScreenCaptureResult), typeof(IReadOnlyList<string>),
                typeof(nint), typeof(InputData[])]);

        foreach (var type in types.Distinct())
        {
            if (type == typeof(NodeConnectorClass) || type == typeof(Dictionary<string, object?>)) continue;
            yield return new CustomScenarioValueTuple { Type = type, Value = GetTypeNameKey(type.FullName!) };
        }
    }

    public static readonly Dictionary<string, Type> _baseType = new()
    {
        { "字符串", typeof(string) },
        { "布尔", typeof(bool) },
        { "整型", typeof(int) },
        { "任意精度整数", typeof(BigInteger) },
        { "双精度浮点数", typeof(double) }
    };

    public static string GetTypeNameKey(string key)
    {
        if (TypeNames.TryGetValue(key, out var n)) return n;

        return key;
    }
}
