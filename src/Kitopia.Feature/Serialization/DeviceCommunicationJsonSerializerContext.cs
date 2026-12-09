using System.Text.Json.Serialization;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Protocol;
using Kitopia.Feature.DeviceCommunication.Security;

namespace Kitopia.Feature.DeviceCommunication.Serialization;

[JsonSerializable(typeof(DataEnvelope))]
[JsonSerializable(typeof(DiscoveryInfo))]
[JsonSerializable(typeof(BluetoothTextMessagePacket))]
public partial class DeviceCommunicationJsonSerializerContext : JsonSerializerContext
{
}
