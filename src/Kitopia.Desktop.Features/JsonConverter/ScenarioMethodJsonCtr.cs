using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace Kitopia.Desktop.Features.JsonConverter;

public class ScenarioMethodJsonCtr : JsonConverter<ScenarioMethod>
{
    public override ScenarioMethod Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var scenario = JsonSerializer.Deserialize<ScenarioMethod>(ref reader, options)!;
        if (scenario.IsFromPlugin)
        {
            var pluginIntegration = ServiceManager.Services
                .GetRequiredService<ICustomScenarioPluginIntegration>();
            var pluginSign = scenario.PluginInfo!.ToPlgString();
            if (!pluginIntegration.IsPluginEnabled(pluginSign))
            {
                if (pluginIntegration.IsPluginInstalled(pluginSign))
                    throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.插件未启用,
                        pluginSign, null);
                throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.插件未找到,
                    pluginSign, null);
            }

            scenario.ServiceProvider = pluginIntegration.GetServiceProvider(pluginSign);
            var stableId = scenario.MethodId ?? scenario.Attribute?.Id;
            scenario.Method = pluginIntegration.GetMethodInfo(pluginSign, scenario._methodAbsolutelyName, stableId);
            if (string.IsNullOrWhiteSpace(stableId))
            {
                var attributes = scenario.Method.GetCustomAttributes<ScenarioMethodAttribute>().ToArray();
                var legacyId = ScenarioMethod.GetMethodId(scenario.Attribute);
                var match = attributes.SingleOrDefault(item => ScenarioMethod.GetMethodId(item) == legacyId)
                    ?? (attributes.Length == 1 ? attributes[0] : null);
                if (match is null)
                    throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.方法未找到,
                        pluginSign, scenario._methodAbsolutelyName);
                stableId = ScenarioMethod.GetMethodId(match);
            }
            scenario.MethodId = stableId;
        }

        else if (scenario.Type == ScenarioMethodType.PluginMethod)
        {
            var host = scenario.MethodId?.StartsWith("host.", StringComparison.Ordinal) == true
                ? typeof(HostScenarioNodes) : typeof(DeviceScenarioNodes);
            return DeviceScenarioNodes.CreateMethods(ServiceManager.Services, host)
                .SingleOrDefault(method => method.MethodId == scenario.MethodId)
                ?? throw new JsonException($"Unknown host scenario method: {scenario.MethodId}");
        }

        return scenario;
    }

    public override void Write(Utf8JsonWriter writer, ScenarioMethod value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }
}
