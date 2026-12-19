using System.Globalization;
using System.Numerics;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.CustomScenarioValueSerializer;

public sealed class BigIntegerCustomScenarioValueSerializer : ICustomScenarioValueSerializer
{
    public string Serialize<T>(T value) => value is BigInteger number
        ? number.ToString(CultureInfo.InvariantCulture) : throw new InvalidCastException();

    public object Deserialize(string? value) => BigInteger.Parse(value!, CultureInfo.InvariantCulture);
}
