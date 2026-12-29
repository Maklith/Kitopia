using Kitopia.Mobile.Services;
using Kitopia.Bluetooth;
using Kitopia.Feature.DeviceCommunication.Transport;
using Microsoft.Extensions.DependencyInjection;
using Shiny;
using UIKit;

namespace Kitopia.Mobile;

public sealed class IosPlatformRuntimeFeatures : IMobilePlatformRuntimeFeatures
{
    public string DefaultDeviceName => ResolveDefaultDeviceName();
    public string OperatingSystemName => "iOS";

    // Device builds have no approved com.apple.developer.networking.multicast entitlement.
    public bool SupportsMulticastDiscovery => ObjCRuntime.Runtime.Arch == ObjCRuntime.Arch.SIMULATOR;

    public IServiceProvider BuildServices(IServiceCollection services)
    {
        services.AddLogging();
        services.AddBluetoothLE();
        services.AddBluetoothLeHosting();
        services.AddSingleton<IBluetoothNearbyTransport, ShinyBluetoothNearbyTransport>();
        services.AddSingleton<IBluetoothTextChatService, BluetoothTextChatService>();
        var host = Shiny.HostBuilder.Create(services).Build();
        host.Run();
        return host.Services;
    }

    public IMobileCommunicationRuntime WrapCommunicationRuntime(IMobileCommunicationRuntime innerRuntime)
    {
        return innerRuntime;
    }

    private static string ResolveDefaultDeviceName()
    {
        var device = UIDevice.CurrentDevice;
        if (!string.IsNullOrWhiteSpace(device.Name))
        {
            return device.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(device.Model)
            ? DefaultMobilePlatformRuntimeFeatures.Instance.DefaultDeviceName
            : device.Model.Trim();
    }
}
