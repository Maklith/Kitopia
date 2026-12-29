using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.CustomScenarioValueSerializer;

public class DoubleCustomScenarioValueSerializer : ICustomScenarioValueSerializer
{
    public string Serialize<T>(T value)
    {
        if (value is null) return 0.ToString();
        return value.ToString() ?? throw new InvalidCastException();
    }

    public object? Deserialize(string? value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return double.Parse(value);
    }
}