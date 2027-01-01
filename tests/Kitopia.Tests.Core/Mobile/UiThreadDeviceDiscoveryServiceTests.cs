using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Mobile.Services;
using ObservableCollections;

namespace KitopiaTest.Mobile;

[TestClass]
public sealed class UiThreadDeviceDiscoveryServiceTests
{
    [TestMethod]
    public void Constructor_MirrorsDiscoveredDeviceOperatingSystemAndProtocolVersion()
    {
        using var innerService = new FakeDiscoveryService();
        var source = new DiscoveredDevice
        {
            Id = "desktop-1",
            Name = "Desktop",
            CustomName = "Home",
            OperatingSystem = "Windows",
            DiscoveryProtocolVersion = new Version(0, 1),
            Ipv4Address = System.Net.IPAddress.Loopback,
            Ipv6Address = System.Net.IPAddress.IPv6Loopback,
            TcpPort = 53317,
            HasBluetooth = true,
            LastSeen = DateTime.UtcNow,
            BluetoothLastSeenUtc = DateTime.UtcNow.AddSeconds(-1)
        };
        innerService.AddDevice(source);

        using var service = new UiThreadDeviceDiscoveryService(innerService);

        var mirror = service.Devices.Single();
        Assert.AreNotSame(source, mirror);
        Assert.AreEqual(source.Id, mirror.Id);
        Assert.AreEqual(source.DisplayName, mirror.DisplayName);
        Assert.AreEqual("Windows", mirror.OperatingSystem);
        Assert.AreEqual(new Version(0, 1), mirror.DiscoveryProtocolVersion);
        Assert.AreEqual(source.Ipv4Address, mirror.Ipv4Address);
        Assert.AreEqual(source.Ipv6Address, mirror.Ipv6Address);
        Assert.AreEqual(source.TcpPort, mirror.TcpPort);
        Assert.IsTrue(mirror.HasBluetooth);
        Assert.AreEqual(source.LastSeen, mirror.LastSeen);
        Assert.AreEqual(source.BluetoothLastSeenUtc, mirror.BluetoothLastSeenUtc);
    }

    private sealed class FakeDiscoveryService : IDeviceDiscoveryService
    {
        private readonly ObservableList<DiscoveredDevice> _source = [];
        private readonly ISynchronizedView<DiscoveredDevice, DiscoveredDevice> _view;

        public FakeDiscoveryService()
        {
            _view = _source.CreateView(device => device);
            Devices = _view.ToNotifyCollectionChanged();
        }

        public NotifyCollectionChangedSynchronizedViewList<DiscoveredDevice> Devices { get; }

        public void AddDevice(DiscoveredDevice device)
        {
            _source.Add(device);
        }

        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public void Dispose()
        {
            Devices.Dispose();
            _view.Dispose();
        }
    }
}
