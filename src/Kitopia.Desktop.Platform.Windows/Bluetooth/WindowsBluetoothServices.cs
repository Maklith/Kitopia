using Kitopia.Bluetooth;
using Kitopia.Feature.DeviceCommunication.Transport;
using Microsoft.Extensions.DependencyInjection;
using Shiny;
using Shiny.BluetoothLE.Hosting;

namespace Kitopia.Desktop.Platform.Windows.Bluetooth;

public static class WindowsBluetoothServices
{
    public static IServiceProvider BuildWithWindowsBluetooth(this IServiceCollection services)
    {
        services.AddSingleton<Func<Shiny.BluetoothLE.IPeripheral, CancellationToken, Task<IBluetoothGattWriter>>>(
            _ => WindowsBluetoothGattWriter.OpenAsync);
        services.AddLogging();
        services.AddBluetoothLE();
        services.AddSingleton<IBleHostingManager, WindowsBleHostingManager>();
        services.AddSingleton<IBluetoothNearbyTransport, ShinyBluetoothNearbyTransport>();
        services.AddSingleton<IBluetoothTextChatService, BluetoothTextChatService>();
        var host = Shiny.HostBuilder.Create(services).Build();
        host.Run();
        return host.Services;
    }
}
