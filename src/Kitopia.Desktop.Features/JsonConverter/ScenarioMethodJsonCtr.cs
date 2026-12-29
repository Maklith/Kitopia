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
        var scenario = JsonSerializer.Deserialize<ScenarioMethod>(ref reader, options) ?? throw new JsonException();
        if (scenario.Type != ScenarioMethodType.PluginMethod)
        {
            if (scenario.IsFromPlugin) throw new JsonException($"Unexpected plugin for {scenario.Type}");
            return scenario;
        }

        var stableId = scenario.MethodId ?? scenario.Attribute?.Id;
        var pluginSign = scenario.PluginInfo?.ToPlgString() ?? "Kitopia";
        ScenarioMethodAttribute current;
        if (scenario.IsFromPlugin)
        {
            if (string.IsNullOrWhiteSpace(scenario.PluginInfo!.ToPlgString())) throw new JsonException("PluginInfo.NameSign");
            var pluginIntegration = ServiceManager.RequiredServices
                .GetRequiredService<ICustomScenarioPluginIntegration>();
            if (!pluginIntegration.IsPluginEnabled(pluginSign))
            {
                if (pluginIntegration.IsPluginInstalled(pluginSign))
                    throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.插件未启用,
                        pluginSign, null);
                throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.插件未找到,
                    pluginSign, null);
            }

            scenario.Method = pluginIntegration.GetMethodInfo(pluginSign, scenario._methodAbsolutelyName ?? "", stableId);
            var attributes = scenario.Method.GetCustomAttributes<ScenarioMethodAttribute>().ToArray();
            var matches = attributes.Where(attribute => stableId is not null
                ? ScenarioMethod.MatchesId(attribute, stableId)
                : attributes.Length == 1 || attribute.Name == scenario.Attribute?.Name ||
                  scenario.Attribute?.Name is { } name && ScenarioMethod.MatchesId(attribute, name)).ToArray();
            if (matches.Length != 1)
                throw new CustomScenarioLoadFromJsonException(CustomScenarioLoadFromJsonFailedType.方法未找到,
                    pluginSign, stableId ?? scenario._methodAbsolutelyName);
            current = matches[0];
            scenario.ServiceProvider = pluginIntegration.GetServiceProvider(pluginSign);
        }
        else
        {
            stableId ??= scenario._methodAbsolutelyName;
            var services = ServiceManager.RequiredServices;
            var host = DeviceScenarioNodes.CreateMethods(services)
                .Concat(DeviceScenarioNodes.CreateMethods(services, typeof(HostScenarioNodes)))
                .SingleOrDefault(method => stableId is not null && ScenarioMethod.MatchesId(method.Attribute, stableId))
                ?? throw new JsonException($"Unknown host scenario method: {stableId}");
            scenario.Method = host.Method;
            scenario.ServiceProvider = host.ServiceProvider;
            current = host.Attribute ?? throw new JsonException(nameof(ScenarioMethod.Attribute));
        }

        scenario.MethodId = ScenarioMethod.GetMethodId(current);
        scenario.PreviousAttribute = scenario.Attribute;
        scenario.Attribute = current;
        return scenario;
    }

    public override void Write(Utf8JsonWriter writer, ScenarioMethod value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }
}
