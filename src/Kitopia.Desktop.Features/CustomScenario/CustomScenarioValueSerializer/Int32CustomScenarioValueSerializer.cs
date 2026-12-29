using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.CustomScenarioValueSerializer;

public class Int32CustomScenarioValueSerializer : ICustomScenarioValueSerializer
{
    public string Serialize<T>(T value)
    {
        if (value is null) return 0.ToString();
        return value.ToString() ?? throw new InvalidCastException();
    }

    public object? Deserialize(string? value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return int.Parse(value);
    }
}