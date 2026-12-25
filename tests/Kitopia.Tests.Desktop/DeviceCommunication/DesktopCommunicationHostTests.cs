using System.Reflection;
using Kitopia.Desktop.Services;
using Kitopia.Feature.DeviceCommunication;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Transport;
#if WINDOWS
using Kitopia.Bluetooth;
using Kitopia.Desktop.Platform.Windows.Bluetooth;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Hosting;
#endif
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
[DoNotParallelize]
public sealed class DesktopCommunicationHostTests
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

    [TestMethod]
    public void Diagnostics_DesktopLogger_PreservesLevelsSourceMessagesAndExceptions()
    {
        var sink = new CollectingSink();
        using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var previousDiagnostics = DeviceCommunicationDiagnostics.Current;
        try
        {
            DeviceCommunicationDiagnostics.Current = new DesktopDeviceCommunicationDiagnostics(logger);
            const string message = "Received discovery payload: {peer}";
            var exception = new InvalidOperationException("Discovery socket failed.");

            DeviceCommunicationDiagnostics.Debug("DiscoveryService", message);
            DeviceCommunicationDiagnostics.Info("DiscoveryService", message);
            DeviceCommunicationDiagnostics.Warning("DiscoveryService", message);
            DeviceCommunicationDiagnostics.Error("DiscoveryService", message, exception);
            DeviceCommunicationDiagnostics.Error("TcpLocalDataListener", message);

            CollectionAssert.AreEqual(new[]
            {
                LogEventLevel.Debug, LogEventLevel.Information, LogEventLevel.Warning, LogEventLevel.Error, LogEventLevel.Error
            }, sink.Events.Select(entry => entry.Level).ToArray());
            for (var index = 0; index < sink.Events.Count; index++)
            {
                var entry = sink.Events[index];
                Assert.AreEqual(message, entry.RenderMessage());
                Assert.AreEqual(index == 4 ? "TcpLocalDataListener" : "DiscoveryService",
                    ((ScalarValue)entry.Properties[Constants.SourceContextPropertyName]).Value);
                Assert.AreSame(index == 3 ? exception : null, entry.Exception);
            }
        }
        finally
        {
            DeviceCommunicationDiagnostics.Current = previousDiagnostics;
        }
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
