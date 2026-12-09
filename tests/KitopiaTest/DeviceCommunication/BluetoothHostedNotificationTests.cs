using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Kitopia.Bluetooth;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Security;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Hosting;
using IPeripheral = Shiny.BluetoothLE.Hosting.IPeripheral;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class BluetoothHostedNotificationTests
{
    [TestMethod]
    public async Task ConcurrentHostedSends_BroadcastFragments_DoNotInterleave()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var transport = new ShinyBluetoothNearbyTransport(null!, null!);
        var characteristic = new BroadcastCharacteristic();
        // Seed connected hosted peers without requiring an OS adapter. Exercise the public send path.
        var type = typeof(ShinyBluetoothNearbyTransport);
        type.GetField("_lifetime", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(transport, lifetime);
        type.GetField("_characteristic", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(transport, characteristic);
        var peers = type.GetField("_peers", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(transport)!;
        var peerType = type.GetNestedType("Peer", BindingFlags.NonPublic)!;
        foreach (var central in characteristic.SubscribedCentrals)
        {
            var peer = Activator.CreateInstance(peerType, "host:" + central.Uuid, null, central)!;
            peerType.GetProperty("DeviceId")!.SetValue(peer, central.Uuid);
            Assert.IsTrue((bool)peers.GetType().GetMethod("TryAdd")!.Invoke(peers, ["host:" + central.Uuid, peer])!);
        }

        var first = transport.SendTextMessageAsync("one", new byte[1024], lifetime.Token);
        await characteristic.FirstFragment.Task.WaitAsync(lifetime.Token);
        var second = transport.SendTextMessageAsync("two", new byte[1024], lifetime.Token);
        var callsWhileFirstFragmentHeld = characteristic.NotifyCalls;
        characteristic.ReleaseFirstFragment.TrySetResult();
        await Task.WhenAll(first, second);
        Assert.AreEqual(1, callsWhileFirstFragmentHeld,
            "A characteristic-wide broadcast stream cannot send another message while its first message is in progress.");
        Assert.AreEqual(2, characteristic.Completed[0]);
        Assert.AreEqual(2, characteristic.Completed[1]);
        Assert.AreEqual(512, characteristic.LargestFragment["one"]);
        Assert.AreEqual(20, characteristic.LargestFragment["two"]);
    }

    [TestMethod]
    public async Task ReceiveLoop_HostHello_RequiresActiveNotificationSubscriptionBeforeDiscovery()
    {
        var announcement = BluetoothDiscoveryTests.CreateAnnouncement();
        var disconnected = await ReceiveHostedHelloAsync(announcement, subscribed: false);
        Assert.AreEqual(0, disconnected.Discovered);
        Assert.IsNull(disconnected.DeviceId);

        var connected = await ReceiveHostedHelloAsync(announcement, subscribed: true);
        Assert.AreEqual(1, connected.Discovered);
        Assert.AreEqual(announcement.PublicKey, connected.DeviceId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReceiveLoop_TextWithTwoConnections_RepliesOnlyOnOriginalSubscription(bool reconnectDuringPublish)
    {
        var identity = BluetoothTextMessageCodecTests.CreateIdentity();
        var receiver = BluetoothTextMessageCodecTests.CreateIdentity();
        var announcement = BluetoothDiscoveryTests.CreateAnnouncement(identity);
        var payload = BluetoothTextMessageCodec.Encrypt("nearby", identity, receiver.PublicKey);
        var receipt = BluetoothTextMessageCodec.Encrypt("receipt", receiver, identity.PublicKey, receiptFor: Guid.NewGuid());
        var result = await ReceiveHostedHelloAsync(announcement, subscribed: true, payload, receipt, reconnectDuringPublish);
        CollectionAssert.AreEqual(reconnectDuringPublish ? new[] { "peer" } : new[] { "peer", "peer" },
            result.NotifiedPeers);
    }

    private static async Task<(int Discovered, string? DeviceId, string[] NotifiedPeers)> ReceiveHostedHelloAsync(
        DiscoveryInfo announcement,
        bool subscribed,
        byte[]? payload = null,
        byte[]? receipt = null,
        bool reconnectDuringPublish = false)
    {
        var transport = new ShinyBluetoothNearbyTransport(null!, null!);
        var type = typeof(ShinyBluetoothNearbyTransport);
        var peerType = type.GetNestedType("Peer", BindingFlags.NonPublic)!;
        const string key = "host:peer";
        var central = new HostedCentral("peer");
        var peer = Activator.CreateInstance(peerType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [key, null, central], null)!;
        var peers = type.GetField("_peers", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(transport)!;
        Assert.IsTrue((bool)peers.GetType().GetMethod("TryAdd")!.Invoke(peers, [key, peer])!);

        var other = new HostedCentral("other", 512);
        var characteristic = new HostedCharacteristic(subscribed ? [central, other] : []);
        if (payload is not null)
        {
            var otherPeer = Activator.CreateInstance(peerType, "host:other", null, other)!;
            peerType.GetProperty("DeviceId")!.SetValue(otherPeer, announcement.PublicKey);
            Assert.IsTrue((bool)peers.GetType().GetMethod("TryAdd")!.Invoke(peers, ["host:other", otherPeer])!);
        }
        var discovered = 0;
        type.GetField("_characteristic", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(transport, characteristic);
        type.GetField("_getAnnouncement", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(transport, new Func<DiscoveryInfo?>(() => payload is null ? null : announcement));
        type.GetField("_onPeer", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(transport, new Func<DiscoveryInfo, bool>(_ => { discovered++; return true; }));
        type.GetField("_onText", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(transport, new Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<byte[]?>>(
                (incoming, _) =>
                {
                    CollectionAssert.AreEqual(payload!, incoming.ToArray());
                    if (reconnectDuringPublish)
                        characteristic.SubscribedCentrals = [new HostedCentral(central.Uuid), other];
                    return ValueTask.FromResult(receipt);
                }));

        var channelField = type.GetField("_incoming", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var itemType = channelField.FieldType.GetGenericArguments()[0];
        var createChannel = typeof(Channel).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == nameof(Channel.CreateBounded) && method.IsGenericMethodDefinition &&
                              method.GetParameters() is [{ ParameterType: var parameterType }] &&
                              parameterType == typeof(BoundedChannelOptions))
            .MakeGenericMethod(itemType);
        var channel = createChannel.Invoke(null, [new BoundedChannelOptions(2)])!;
        channelField.SetValue(transport, channel);
        var writer = channel.GetType().GetProperty("Writer")!.GetValue(channel)!;
        var message = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Kind = 1,
            RequestId = Guid.Empty,
            Announcement = announcement
        });
        var item = Activator.CreateInstance(itemType, peer, message)!;
        Assert.IsTrue((bool)writer.GetType().GetMethod("TryWrite")!.Invoke(writer, [item])!);
        if (payload is not null)
        {
            var text = JsonSerializer.SerializeToUtf8Bytes(new { Kind = 3, RequestId = Guid.Empty, Payload = payload });
            var textItem = Activator.CreateInstance(itemType, peer, text)!;
            Assert.IsTrue((bool)writer.GetType().GetMethod("TryWrite")!.Invoke(writer, [textItem])!);
        }
        writer.GetType().GetMethods().Single(method => method.Name == "TryComplete" && method.GetParameters().Length == 1)
            .Invoke(writer, [null]);

        var receive = (Task)type.GetMethod("ReceiveLoopAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(transport, [CancellationToken.None])!;
        await receive.WaitAsync(TimeSpan.FromSeconds(5));
        return (discovered, (string?)peerType.GetProperty("DeviceId")!.GetValue(peer), characteristic.NotifiedPeers.ToArray());
    }

    private sealed class HostedCentral(string uuid, int mtu = 20) : IPeripheral
    {
        public string Uuid { get; } = uuid;
        public int Mtu { get; } = mtu;
        public object? Context { get; set; }
    }

    private sealed class HostedCharacteristic(IReadOnlyList<IPeripheral> subscribedCentrals) : IGattCharacteristic
    {
        public string Uuid => ShinyBluetoothNearbyTransport.MessageUuid;
        public CharacteristicProperties Properties => CharacteristicProperties.Notify;
        private readonly BleMessageReassembler _receiver = new();
        public IReadOnlyList<IPeripheral> SubscribedCentrals { get; set; } = subscribedCentrals;
        public List<string> NotifiedPeers { get; } = [];
        public Task Notify(byte[] data, params IPeripheral[] centrals) => Notify(data, CancellationToken.None, centrals);
        public Task Notify(byte[] data, CancellationToken cancellationToken, params IPeripheral[] centrals)
        {
            if (_receiver.Push(data, out _) == BleMessageFrameResult.Complete)
                NotifiedPeers.Add(centrals.Single().Uuid);
            return Task.CompletedTask;
        }
    }

    private sealed class BroadcastCharacteristic : IGattCharacteristic
    {
        private readonly BleMessageReassembler[] _receivers = [new(96 * 1024), new(96 * 1024)];
        public string Uuid => ShinyBluetoothNearbyTransport.MessageUuid;
        public CharacteristicProperties Properties => CharacteristicProperties.Notify;
        public IReadOnlyList<IPeripheral> SubscribedCentrals { get; } = [new HostedCentral("one", 514), new HostedCentral("two")];
        public Dictionary<string, int> LargestFragment { get; } = new();
        public TaskCompletionSource FirstFragment { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstFragment { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int NotifyCalls;
        public int[] Completed { get; } = new int[2];
        public Task Notify(byte[] data, params IPeripheral[] centrals) => Notify(data, CancellationToken.None, centrals);
        public async Task Notify(byte[] data, CancellationToken cancellationToken, params IPeripheral[] centrals)
        {
            if (Interlocked.Increment(ref NotifyCalls) == 1)
            {
                FirstFragment.TrySetResult();
                await ReleaseFirstFragment.Task.WaitAsync(cancellationToken);
            }
            var uuid = centrals.Single().Uuid;
            LargestFragment[uuid] = Math.Max(data.Length, LargestFragment.GetValueOrDefault(uuid));
            // Model BlueZ's shared notification dispatcher: every central receives every fragment.
            for (var index = 0; index < _receivers.Length; index++)
                if (_receivers[index].Push(data, out _) == BleMessageFrameResult.Complete) Completed[index]++;
        }
    }
}
