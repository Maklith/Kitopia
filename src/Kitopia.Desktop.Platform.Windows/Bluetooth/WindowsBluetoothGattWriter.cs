using System.Runtime.InteropServices.WindowsRuntime;
using Kitopia.Bluetooth;
using Shiny.BluetoothLE;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace Kitopia.Desktop.Platform.Windows.Bluetooth;

internal sealed class WindowsBluetoothGattWriter(GattDeviceService service, GattCharacteristic characteristic)
    : IBluetoothGattWriter
{
    // Windows negotiates MTU itself. Shiny's Windows peripheral reports a fixed 20-byte payload.
    public int PayloadSize => service.Session.MaxPduSize - 3;

    public static async Task<IBluetoothGattWriter> OpenAsync(IPeripheral peripheral, CancellationToken cancellationToken)
    {
        var device = peripheral.GetNativeObject<BluetoothLEDevice>()
            ?? throw new IOException("The Windows Bluetooth device is unavailable.");
        var services = await device.GetGattServicesForUuidAsync(
                Guid.Parse(ShinyBluetoothNearbyTransport.ServiceUuid), BluetoothCacheMode.Uncached)
            .AsTask(cancellationToken).ConfigureAwait(false);
        if (services.Status != GattCommunicationStatus.Success)
            throw new IOException($"GATT writer service discovery failed with status {services.Status}.");
        var service = services.Services.FirstOrDefault();
        foreach (var extra in services.Services.Skip(1)) extra.Dispose();
        if (service is null) throw new IOException("The Bluetooth message service was not found.");
        try
        {
            var characteristics = await service.GetCharacteristicsForUuidAsync(
                    Guid.Parse(ShinyBluetoothNearbyTransport.MessageUuid), BluetoothCacheMode.Uncached)
                .AsTask(cancellationToken).ConfigureAwait(false);
            if (characteristics.Status != GattCommunicationStatus.Success)
                throw new IOException($"GATT writer characteristic discovery failed with status {characteristics.Status}.");
            var characteristic = characteristics.Characteristics.FirstOrDefault()
                ?? throw new IOException("The Bluetooth message characteristic was not found.");
            return new WindowsBluetoothGattWriter(service, characteristic);
        }
        catch
        {
            service.Dispose();
            throw;
        }
    }

    public async Task WriteAsync(byte[] fragment, CancellationToken cancellationToken)
    {
        // Keep the characteristic for this connection instead of rediscovering it for every fragment.
        var result = await characteristic.WriteValueWithResultAsync(fragment.AsBuffer(), GattWriteOption.WriteWithResponse)
            .AsTask(cancellationToken).ConfigureAwait(false);
        if (result.Status != GattCommunicationStatus.Success)
            throw new IOException($"GATT write failed with status {result.Status}, ATT error {result.ProtocolError?.ToString("X2") ?? "none"}.");
    }

    public void Dispose() => service.Dispose();
}
