using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.CustomScenarioValueSerializer;

public class BoolCustomScenarioValueSerializer : ICustomScenarioValueSerializer
{
    public string Serialize<T>(T value)
    {
        if (value is null) return false.ToString();

        return value.ToString() ?? throw new InvalidCastException();
    }

    public object? Deserialize(string? value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return bool.Parse(value);
    }
}