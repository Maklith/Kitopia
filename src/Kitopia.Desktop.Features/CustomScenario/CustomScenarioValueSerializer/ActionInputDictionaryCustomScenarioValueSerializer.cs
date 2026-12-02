using System.Text.Json;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.CustomScenarioValueSerializer;

public sealed class ActionInputDictionaryCustomScenarioValueSerializer : ICustomScenarioValueSerializer
{
    public string Serialize<T>(T value) => value is string json ? json : JsonSerializer.Serialize(value);

    public object? Deserialize(string? value) => value ?? "{}";
}
