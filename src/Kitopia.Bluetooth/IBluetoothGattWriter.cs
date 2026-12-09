namespace Kitopia.Bluetooth;

public interface IBluetoothGattWriter : IDisposable
{
    int PayloadSize { get; }
    Task WriteAsync(byte[] fragment, CancellationToken cancellationToken);
}
