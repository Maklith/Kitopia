using System.Reflection;
using Kitopia.Feature.DeviceCommunication;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Transport;
using Kitopia.Desktop.Services;
#if WINDOWS
using Kitopia.Bluetooth;
using Kitopia.Desktop.Platform.Windows.Bluetooth;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Hosting;
#endif
using Microsoft.Extensions.DependencyInjection;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
[DoNotParallelize]
public sealed class DesktopCommunicationRuntimeRegistrationTests
{
    [TestMethod]
    public async Task ConfigureServices_ResolvesSharedRuntimeWithoutCoreMessageBridge()
    {
        var programType = typeof(Kitopia.Desktop.App).Assembly.GetType("Kitopia.Desktop.Program");
        var configureServices = programType?.GetMethod(
            "ConfigureServices",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.IsNotNull(configureServices);
        var previousDiagnostics = DeviceCommunicationDiagnostics.Current;
        try
        {
            await using var serviceProvider = (ServiceProvider)configureServices.Invoke(null, null)!;
            Assert.IsInstanceOfType<DesktopDeviceCommunicationDiagnostics>(DeviceCommunicationDiagnostics.Current);

            Assert.IsInstanceOfType<MessageAppService>(
                serviceProvider.GetRequiredService<IMessageAppService>());
            Assert.IsInstanceOfType<LocalDataListenerHost>(
                serviceProvider.GetRequiredService<ILocalDataListener>());
            Assert.IsInstanceOfType<DesktopIncomingMessageSink>(
                serviceProvider.GetRequiredService<IIncomingMessageSink>());
            Assert.IsInstanceOfType<DeviceCommunicationRuntime>(
                serviceProvider.GetRequiredService<IDeviceCommunicationRuntime>());
            Assert.IsInstanceOfType<DesktopChatAttachmentStore>(
                serviceProvider.GetRequiredService<IChatAttachmentStore>());
            Assert.IsInstanceOfType<DesktopChatNotificationSink>(
                serviceProvider.GetRequiredService<IChatNotificationSink>());
            Assert.IsInstanceOfType<DesktopChatClipboardService>(
                serviceProvider.GetRequiredService<IChatClipboardService>());
            Assert.IsInstanceOfType<DesktopChatPlatformService>(
                serviceProvider.GetRequiredService<IChatPlatformService>());
#if WINDOWS
            Assert.IsInstanceOfType<ShinyBluetoothNearbyTransport>(
                serviceProvider.GetRequiredService<IBluetoothNearbyTransport>());
            Assert.IsInstanceOfType<BluetoothTextChatService>(
                serviceProvider.GetRequiredService<IBluetoothTextChatService>());
            var hosting = serviceProvider.GetRequiredService<IBleHostingManager>();
            Assert.IsInstanceOfType<WindowsBleHostingManager>(hosting);
            Assert.IsFalse(hosting.IsAdvertising, "Building the main app's DI graph must not start advertising.");
            Assert.IsNotNull(serviceProvider.GetRequiredService<IBleManager>());
#endif
        }
        finally
        {
            DeviceCommunicationDiagnostics.Current = previousDiagnostics;
        }
    }
}
