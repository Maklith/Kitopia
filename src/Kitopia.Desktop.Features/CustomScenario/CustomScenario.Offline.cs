using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class CustomScenario
{
    // Never expose the wire document to the live graph, value converters or action registry.
    [JsonIgnore] internal JsonObject? OfflineDocument { get; set; }
    [JsonIgnore] public bool IsOffline => OfflineDocument != null;
}
