using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Identity;
using Kitopia.Feature.DeviceCommunication.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace Kitopia.Bluetooth;

public static class BluetoothServices
{
    public static void AddNearbyBluetoothChat(this IServiceCollection services)
    {
        services.AddSingleton<IBluetoothNearbyTransport, ShinyBluetoothNearbyTransport>();
        // The host owns the adapter; disabled chat must not resolve its native managers.
        services.AddSingleton<IBluetoothTextChatService>(provider => new BluetoothTextChatService(
            provider.GetRequiredService<IBluetoothNearbyTransport>,
            provider.GetRequiredService<DeviceDiscoveryService>(),
            provider.GetRequiredService<IDeviceIdentityStore>(),
            provider.GetRequiredService<IIncomingMessageSink>(),
            provider.GetService<IDeviceCommunicationSettings>()));
    }
}
