using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Kitopia.Feature.DeviceCommunication;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Protocol;
using Kitopia.Feature.DeviceCommunication.Transport;
using Kitopia.Mobile.Services;
using Microsoft.Extensions.DependencyInjection;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class BluetoothTransportRoutingTests
{
    [TestMethod]
    public async Task MobileTransport_StaleUiMirror_UsesLiveDiscoveryForRouting()
    {
        var services = new ServiceCollection();
        services.AddMobileCommunicationRuntime();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery();
        var peer = BluetoothDiscoveryTests.CreateAnnouncement();
        Assert.IsTrue(discovery.UpsertBluetoothDevice(peer));
        var bluetooth = new Bluetooth();
        var listener = new Listener();
        services.AddSingleton(discovery);
        services.AddSingleton<IBluetoothTextChatService>(bluetooth);
        services.AddSingleton<ILocalDataListener>(listener);
        using var provider = services.BuildServiceProvider();
        Assert.AreSame(discovery, provider.GetRequiredService<IDeviceDiscoveryService>());
        var mirror = provider.GetRequiredService<UiThreadDeviceDiscoveryService>().Devices.Single();
        mirror.Ipv4Address = IPAddress.Loopback;
        mirror.TcpPort = 53317;
        mirror.HasBluetooth = false;

        var transport = provider.GetRequiredService<DeviceTransportService>();
        await transport.SendTextChatAsync(peer.PublicKey, new DataEnvelope(), "text");
        Assert.AreEqual(1, bluetooth.SendCount);
        Assert.AreEqual(0, listener.SendCount);
        Assert.ThrowsExactly<InvalidOperationException>(() => transport.SendAsync(peer.PublicKey, new DataEnvelope()));
    }

    [TestMethod]
    public async Task SendTextChatAsync_BluetoothOnlyPeer_UsesBluetoothButPayloadSendDoesNot()
    {
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery();
        var peer = BluetoothDiscoveryTests.CreateAnnouncement();
        discovery.UpsertBluetoothDevice(peer);
        var bluetooth = new Bluetooth();
        var listener = new Listener();
        var service = new DeviceTransportService(listener, discovery, bluetooth);
        await service.SendTextChatAsync(peer.PublicKey, new DataEnvelope(), "text");
        Assert.AreEqual(1, bluetooth.SendCount);
        Assert.AreEqual(0, listener.SendCount);
        Assert.ThrowsExactly<InvalidOperationException>(() => service.SendAsync(peer.PublicKey, new DataEnvelope()));
        Assert.AreEqual(1, bluetooth.SendCount, "Files/images must not enter the Bluetooth path.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SendTextChatAsync_WlanPeer_PrefersWlan(bool hasBluetooth)
    {
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery();
        var peer = BluetoothDiscoveryTests.CreateAnnouncement();
        discovery.UpsertBluetoothDevice(peer);
        var device = discovery.Devices.Single();
        device.HasBluetooth = hasBluetooth;
        device.Ipv4Address = IPAddress.Loopback;
        device.TcpPort = 53317;
        var bluetooth = new Bluetooth();
        var listener = new Listener();
        await new DeviceTransportService(listener, discovery, bluetooth)
            .SendTextChatAsync(peer.PublicKey, new DataEnvelope(), "text");
        Assert.AreEqual(1, listener.SendCount);
        Assert.AreEqual(0, bluetooth.SendCount);
    }

    [TestMethod]
    public async Task SendTextChatAsync_WlanConnectionRefused_FallsBackToBluetooth()
    {
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery();
        var peer = BluetoothDiscoveryTests.CreateAnnouncement();
        discovery.UpsertBluetoothDevice(peer);
        var device = discovery.Devices.Single();
        device.Ipv4Address = IPAddress.Loopback;
        device.TcpPort = 53317;
        var bluetooth = new Bluetooth();
        var listener = new Listener { Error = new TcpConnectException(new SocketException((int)SocketError.ConnectionRefused)) };
        await new DeviceTransportService(listener, discovery, bluetooth)
            .SendTextChatAsync(peer.PublicKey, new DataEnvelope(), "text");
        Assert.AreEqual(1, listener.SendCount);
        Assert.AreEqual(1, bluetooth.SendCount);
    }

    [TestMethod]
    public async Task SendTextChatAsync_DualPeer_ExplicitBluetoothUsesOnlyBluetooth()
    {
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery();
        var peer = BluetoothDiscoveryTests.CreateAnnouncement();
        discovery.UpsertBluetoothDevice(peer);
        var device = discovery.Devices.Single();
        device.Ipv4Address = IPAddress.Loopback;
        device.TcpPort = 53317;
        var bluetooth = new Bluetooth();
        var listener = new Listener();

        await new DeviceTransportService(listener, discovery, bluetooth).SendTextChatAsync(
            peer.PublicKey,
            new DataEnvelope(),
            "text",
            transportPreference: ChatTransportPreference.Bluetooth);

        Assert.AreEqual(0, listener.SendCount);
        Assert.AreEqual(1, bluetooth.SendCount);
    }

    [TestMethod]
    public async Task SendTextChatAsync_DualPeer_ExplicitLocalNetworkDoesNotFallback()
    {
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery();
        var peer = BluetoothDiscoveryTests.CreateAnnouncement();
        discovery.UpsertBluetoothDevice(peer);
        var device = discovery.Devices.Single();
        device.Ipv4Address = IPAddress.Loopback;
        device.TcpPort = 53317;
        var bluetooth = new Bluetooth();
        var connectError = new TcpConnectException(new SocketException((int)SocketError.ConnectionRefused));
        var listener = new Listener { Error = connectError };

        var actual = await Assert.ThrowsExactlyAsync<TcpConnectException>(() =>
            new DeviceTransportService(listener, discovery, bluetooth).SendTextChatAsync(
                peer.PublicKey,
                new DataEnvelope(),
                "text",
                transportPreference: ChatTransportPreference.LocalNetwork));

        Assert.AreSame(connectError, actual);
        Assert.AreEqual(1, listener.SendCount);
        Assert.AreEqual(0, bluetooth.SendCount);
    }

    [TestMethod]
    public async Task SendTextChatAsync_WlanAuthenticationOrAmbiguousWriteFailure_DoesNotDowngrade()
    {
        foreach (var error in new Exception[]
        {
            new AuthenticationException("identity mismatch"),
            new IOException("write interrupted"),
            new SocketException((int)SocketError.ConnectionReset)
        })
        {
            using var discovery = BluetoothDiscoveryTests.CreateDiscovery();
            var peer = BluetoothDiscoveryTests.CreateAnnouncement();
            discovery.UpsertBluetoothDevice(peer);
            var device = discovery.Devices.Single();
            device.Ipv4Address = IPAddress.Loopback;
            device.TcpPort = 53317;
            var bluetooth = new Bluetooth();
            var service = new DeviceTransportService(new Listener { Error = error, ReadBeforeFailure = error is not AuthenticationException }, discovery, bluetooth);
            try
            {
                await service.SendTextChatAsync(peer.PublicKey, new DataEnvelope(), "text");
                Assert.Fail("WLAN failure must propagate.");
            }
            catch (Exception actual) when (ReferenceEquals(actual, error)) { }
            Assert.AreEqual(0, bluetooth.SendCount);
        }
    }

    private sealed class Bluetooth : IBluetoothTextChatService
    {
        public int SendCount { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task SendTextAsync(string deviceId, string text, CancellationToken cancellationToken = default)
        {
            SendCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class Listener : ILocalDataListener
    {
        public int TcpPort => 0;
        public int SendCount { get; private set; }
        public Exception? Error { get; init; }
        public bool ReadBeforeFailure { get; init; }
        public Task StartListeningAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopListeningAsync() => Task.CompletedTask;
        public async Task SendAsync(LocalDataTransportProtocol protocol, PipeReader payloadReader, IPEndPoint remoteEndPoint,
            string? remoteIdentityPublicKey = null, CancellationToken token = default)
        {
            SendCount++;
            if (Error is not null && !ReadBeforeFailure) throw Error;
            await payloadReader.CopyToAsync(Stream.Null, token);
            if (Error is not null) throw Error;
        }
    }
}
