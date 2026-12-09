using System.Text.Json.Serialization;
using Kitopia.Feature.DeviceCommunication.Discovery;

namespace Kitopia.Bluetooth;

internal sealed record BluetoothGattMessage(int Kind, Guid RequestId, DiscoveryInfo? Announcement = null, byte[]? Payload = null);

[JsonSerializable(typeof(BluetoothGattMessage))]
internal partial class BluetoothGattJsonContext : JsonSerializerContext;
