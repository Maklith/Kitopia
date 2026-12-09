using Kitopia.Desktop.Platform.Windows.Bluetooth;
using Kitopia.Feature.DeviceCommunication.Transport;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class WindowsBleHostingManagerTests
{
    [TestMethod]
    public async Task Aborted_ResourceInUse_CompletesWithRecoverableUnavailableException()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WindowsBleHostingManager.ApplyAdvertisingStatus(start, "service", GattServiceProviderAdvertisementStatus.Aborted,
            BluetoothError.ResourceInUse);

        Assert.IsTrue(start.Task.IsCompleted, "ResourceInUse must complete the advertising startup task.");
        await Assert.ThrowsAsync<BluetoothAdvertisingUnavailableException>(() => start.Task);
    }

    [TestMethod]
    [DataRow(BluetoothError.OtherError)]
    [DataRow(BluetoothError.NotSupported)]
    public async Task Aborted_OtherErrors_CompleteWithFatalException(BluetoothError error)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WindowsBleHostingManager.ApplyAdvertisingStatus(start, "service", GattServiceProviderAdvertisementStatus.Aborted, error);

        Assert.IsTrue(start.Task.IsCompleted, $"{error} must complete the advertising startup task.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => start.Task);
    }

    [TestMethod]
    public async Task Aborted_Success_LeavesStartupPendingUntilAdvertisingStarts()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WindowsBleHostingManager.ApplyAdvertisingStatus(start, "service", GattServiceProviderAdvertisementStatus.Aborted,
            BluetoothError.Success);

        Assert.IsFalse(start.Task.IsCompleted);

        WindowsBleHostingManager.ApplyAdvertisingStatus(start, "service", GattServiceProviderAdvertisementStatus.Started,
            BluetoothError.Success);
        await start.Task.WaitAsync(TimeSpan.FromSeconds(1));
    }
}
