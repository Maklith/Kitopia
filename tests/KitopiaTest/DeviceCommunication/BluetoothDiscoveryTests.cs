using System.Net;
using System.Reflection;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Identity;
using Kitopia.Feature.DeviceCommunication.Transport;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class BluetoothDiscoveryTests
{
    [TestMethod]
    public void UpsertBluetoothDevice_ValidAnnouncementWithoutWlan_AddsTextOnlyDevice()
    {
        using var discovery = CreateDiscovery();
        var announcement = CreateAnnouncement();
        Assert.IsTrue(discovery.UpsertBluetoothDevice(announcement));
        var device = discovery.Devices.Single();
        Assert.AreEqual(announcement.PublicKey, device.Id);
        Assert.IsTrue(device.HasBluetooth);
        Assert.IsFalse(device.HasIpv4);
        Assert.IsFalse(device.HasIpv6);
        Assert.AreEqual(0, device.TcpPort);
        Assert.AreEqual("Nearby phone", device.Name);
        Assert.IsTrue(device.BluetoothLastSeenUtc > DateTime.UtcNow.AddSeconds(-5));
    }

    [TestMethod]
    public void UpsertBluetoothDevice_TamperedExpiredOrSelfAnnouncement_Rejects()
    {
        var local = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = CreateDiscovery(local);
        var tampered = CreateAnnouncement();
        tampered.Name = "tampered";
        Assert.IsFalse(discovery.UpsertBluetoothDevice(tampered));
        Assert.IsFalse(discovery.UpsertBluetoothDevice(CreateAnnouncement(timestamp: DateTimeOffset.UtcNow.AddMinutes(-2))));
        Assert.IsFalse(discovery.UpsertBluetoothDevice(CreateAnnouncement(local)));
        Assert.AreEqual(0, discovery.Devices.Count);
    }

    [TestMethod]
    public void UpsertBluetoothDevice_SameWlanIdentity_MergesWithoutTrustingBluetoothIpOrPort()
    {
        using var discovery = CreateDiscovery();
        var peer = BluetoothTextMessageCodecTests.CreateIdentity();
        var announcement = CreateAnnouncement(peer);
        typeof(DeviceDiscoveryService).GetMethod("UpsertAuthenticatedDevice", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(discovery, [announcement, IPAddress.Loopback]);
        var original = discovery.Devices.Single();
        var tcpPort = original.TcpPort;
        announcement = CreateAnnouncement(peer, tcpPort: 32000);

        Assert.IsTrue(discovery.UpsertBluetoothDevice(announcement));
        Assert.AreSame(original, discovery.Devices.Single());
        Assert.IsTrue(original.HasBluetooth);
        Assert.AreEqual(IPAddress.Loopback, original.Ipv4Address);
        Assert.AreEqual(tcpPort, original.TcpPort);

        discovery.ClearBluetoothDevices();
        Assert.IsFalse(original.HasBluetooth);
        Assert.AreSame(original, discovery.Devices.Single());
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, false)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    [DataRow(false, false, true)]
    public void CleanupDiscoveredRoutes_ExpiresEachRouteIndependently(bool lanAlive, bool bluetoothAlive, bool background)
    {
        using var discovery = CreateDiscovery();
        discovery.SetBackgroundMode(background);
        var announcement = CreateAnnouncement();
        var upsertLan = typeof(DeviceDiscoveryService).GetMethod("UpsertAuthenticatedDevice",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        upsertLan.Invoke(discovery, [announcement, IPAddress.Loopback]);
        Assert.IsTrue(discovery.UpsertBluetoothDevice(announcement));
        var device = discovery.Devices.Single();
        // Evaluate the cleanup at a future instant, refreshing only the route that is still alive.
        var staleAge = TimeSpan.FromSeconds(background ? 100 : 40);
        var cleanupAt = DateTime.UtcNow.Add(lanAlive ? TimeSpan.FromSeconds(20) : staleAge);
        device.BluetoothLastSeenUtc = bluetoothAlive ? cleanupAt : cleanupAt - staleAge;
        device.LastSeen = cleanupAt;

        typeof(DeviceDiscoveryService).GetMethod("CleanupDiscoveredRoutes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(discovery, [cleanupAt]);

        Assert.AreEqual(bluetoothAlive, device.HasBluetooth);
        Assert.AreEqual(lanAlive, device.HasIpv4);
        Assert.IsFalse(device.HasIpv6);
        Assert.AreEqual(lanAlive ? 53317 : 0, device.TcpPort);
        if (lanAlive || bluetoothAlive)
            Assert.AreSame(device, discovery.Devices.Single());
        else
            Assert.AreEqual(0, discovery.Devices.Count);
    }

    [TestMethod]
    public void ClearBluetoothDevices_BluetoothOnlyPeer_RemovesIt()
    {
        using var discovery = CreateDiscovery();
        discovery.UpsertBluetoothDevice(CreateAnnouncement());
        discovery.ClearBluetoothDevices();
        Assert.AreEqual(0, discovery.Devices.Count);
    }

    [TestMethod]
    public void TryCreateLocalAnnouncement_NoWlanListener_StillProducesSignedAnnouncement()
    {
        using var discovery = CreateDiscovery();
        Assert.IsTrue(discovery.TryCreateLocalAnnouncement(out var announcement));
        Assert.AreEqual(0, announcement.TcpPort);
        Assert.IsTrue(DeviceDiscoverySignature.VerifyAnnouncement(announcement, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    internal static DeviceDiscoveryService CreateDiscovery(DeviceIdentity? identity = null) =>
        new(new Settings(), new IdentityStore(identity ?? BluetoothTextMessageCodecTests.CreateIdentity()), new Endpoint());

    internal static DiscoveryInfo CreateAnnouncement(DeviceIdentity? peer = null, DateTimeOffset? timestamp = null, int tcpPort = 53317)
    {
        peer ??= BluetoothTextMessageCodecTests.CreateIdentity();
        var announcement = new DiscoveryInfo
        {
            MessageType = "announce", Version = "0.3", Id = peer.IdHash, PublicKey = peer.PublicKey,
            Name = "Nearby phone", OperatingSystem = "Android", TcpPort = tcpPort,
            TimestampUnixSeconds = (timestamp ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()
        };
        Assert.IsTrue(DeviceDiscoverySignature.TrySign(announcement, peer.PrivateKey, out var signature));
        announcement.Signature = signature;
        return announcement;
    }

    internal sealed class IdentityStore(DeviceIdentity identity) : IDeviceIdentityStore
    {
        public bool TryGetIdentity(out DeviceIdentity value) { value = identity; return true; }
        public DeviceIdentity EnsureIdentity() => identity;
    }

    private sealed class Endpoint : ILocalDataEndpointProvider
    {
        public int TcpPort => 0;
    }

    private sealed class Settings : IDeviceCommunicationSettings
    {
        public string BroadcastName => "This device";
        public string? GetCustomName(string publicKey) => null;
        public void SetCustomName(string publicKey, string name) { }
        public void RemoveCustomName(string publicKey) { }
    }
}
