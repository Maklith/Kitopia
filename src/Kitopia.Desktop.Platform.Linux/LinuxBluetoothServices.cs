using Kitopia.Bluetooth;
using Kitopia.Feature.DeviceCommunication.Transport;
using Microsoft.Extensions.DependencyInjection;
using Shiny;
using Shiny.Infrastructure;

namespace Kitopia.Desktop.Platform.Linux;

public static class LinuxBluetoothServices
{
    public static IServiceProvider BuildWithLinuxBluetooth(this IServiceCollection services)
    {
        services.AddLogging();
        services.AddShinyCoreServices();
        services.AddLinuxBluetoothLE();
        services.AddBluetoothLeHosting();
        services.AddSingleton<IBluetoothNearbyTransport, ShinyBluetoothNearbyTransport>();
        services.AddSingleton<IBluetoothTextChatService, BluetoothTextChatService>();
        var host = Shiny.HostBuilder.Create(services).Build();
        host.Run();
        return host.Services;
    }
}
