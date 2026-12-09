using Kitopia.Feature.DeviceCommunication.Discovery;

namespace Kitopia.Feature.DeviceCommunication.Transport;

public interface IBluetoothNearbyTransport
{
    BluetoothDiscoveryStatus Status => BluetoothDiscoveryStatus.Searching;

    // The receive callback returns an authenticated receipt to send on the same connection, or null.
    Task StartAsync(
        Func<DiscoveryInfo?> getLocalAnnouncement,
        Func<DiscoveryInfo, bool> onPeerDiscovered,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<byte[]?>> onTextMessageReceived,
        CancellationToken cancellationToken);

    Task StopAsync();

    Task SendTextMessageAsync(
        string deviceId,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken);
}

public sealed class BluetoothAdvertisingUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public interface IBluetoothTextChatService
{
    bool IsEnabled => false;
    BluetoothDiscoveryStatus Status => BluetoothDiscoveryStatus.Unsupported;
    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync();
    Task SendTextAsync(string deviceId, string text, CancellationToken cancellationToken = default);
}
