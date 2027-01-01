using System.Text.Json;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Identity;
using Kitopia.Feature.DeviceCommunication.Messages;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Security;
using Kitopia.Feature.DeviceCommunication.Serialization;
using Kitopia.Feature.DeviceCommunication.Transport;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class BluetoothTextChatServiceTests
{
    [TestMethod]
    public async Task SendTextAsync_EncryptedAuthenticatedReceipt_CompletesAndPublishesOnce()
    {
        var sender = BluetoothTextMessageCodecTests.CreateIdentity();
        var recipient = BluetoothTextMessageCodecTests.CreateIdentity();
        using var senderDiscovery = BluetoothDiscoveryTests.CreateDiscovery(sender);
        using var recipientDiscovery = BluetoothDiscoveryTests.CreateDiscovery(recipient);
        var senderTransport = new Transport();
        var recipientTransport = new Transport();
        senderTransport.Other = recipientTransport;
        recipientTransport.Other = senderTransport;
        var senderSink = new Sink();
        var recipientSink = new Sink();
        var senderService = new BluetoothTextChatService(senderTransport, senderDiscovery,
            new BluetoothDiscoveryTests.IdentityStore(sender), senderSink);
        var recipientService = new BluetoothTextChatService(recipientTransport, recipientDiscovery,
            new BluetoothDiscoveryTests.IdentityStore(recipient), recipientSink);
        await senderService.StartAsync();
        await recipientService.StartAsync();
        senderDiscovery.UpsertBluetoothDevice(BluetoothDiscoveryTests.CreateAnnouncement(recipient));
        recipientDiscovery.UpsertBluetoothDevice(BluetoothDiscoveryTests.CreateAnnouncement(sender));
        try
        {
            await senderService.SendTextAsync(recipient.PublicKey, "nearby text");
            Assert.AreEqual("nearby text", ((TextChatMessage)recipientSink.Messages.Single()).Text);
            Assert.AreEqual(0, senderSink.Messages.Count);
            Assert.IsNotNull(senderTransport.LastPayload);
            var repeatedReceipt = await recipientTransport.Receive!(senderTransport.LastPayload, CancellationToken.None);
            Assert.IsNull(repeatedReceipt);
            Assert.AreEqual(1, recipientSink.Messages.Count);
            await recipientService.StopAsync();
            await recipientService.StartAsync();
            recipientDiscovery.UpsertBluetoothDevice(BluetoothDiscoveryTests.CreateAnnouncement(sender));
            await recipientTransport.Receive!(senderTransport.LastPayload, CancellationToken.None);
            Assert.AreEqual(1, recipientSink.Messages.Count, "Replay cache must survive a transport restart.");
        }
        finally
        {
            await senderService.StopAsync();
            await recipientService.StopAsync();
        }
    }

    [TestMethod]
    public async Task Receive_UnknownOrInvalidPacket_DoesNotPublishOrReserveMessageId()
    {
        var sender = BluetoothTextMessageCodecTests.CreateIdentity();
        var recipient = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery(recipient);
        var transport = new Transport();
        var sink = new Sink();
        var service = new BluetoothTextChatService(transport, discovery,
            new BluetoothDiscoveryTests.IdentityStore(recipient), sink);
        await service.StartAsync();
        try
        {
            var receive = transport.Receive!;
            var payload = BluetoothTextMessageCodec.Encrypt("nearby", sender, recipient.PublicKey);
            Assert.IsNull(await receive(payload, CancellationToken.None));
            discovery.UpsertBluetoothDevice(BluetoothDiscoveryTests.CreateAnnouncement(sender));
            var context = DeviceCommunicationJsonSerializerContext.Default.BluetoothTextMessagePacket;
            var packet = JsonSerializer.Deserialize(payload, context)!;
            Assert.IsNull(await receive(payload.AsMemory(0, payload.Length - 1), CancellationToken.None));
            Assert.IsNull(await receive(JsonSerializer.SerializeToUtf8Bytes(packet with { Version = 0 }, context),
                CancellationToken.None));
            packet.Signature[0] ^= 1;
            Assert.IsNull(await receive(JsonSerializer.SerializeToUtf8Bytes(packet, context), CancellationToken.None));
            Assert.AreEqual(0, sink.PublishAttempts);
            Assert.IsNotNull(await receive(payload, CancellationToken.None));
            Assert.AreEqual("nearby", ((TextChatMessage)sink.Messages.Single()).Text);
        }
        finally { await service.StopAsync(); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Receive_PublishCanceledOrFailed_SameIdCanRetryOnce(bool cancel)
    {
        var sender = BluetoothTextMessageCodecTests.CreateIdentity();
        var recipient = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery(recipient);
        var transport = new Transport();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { PublishGate = blocked.Task };
        var service = new BluetoothTextChatService(transport, discovery,
            new BluetoothDiscoveryTests.IdentityStore(recipient), sink);
        await service.StartAsync();
        try
        {
            discovery.UpsertBluetoothDevice(BluetoothDiscoveryTests.CreateAnnouncement(sender));
            var receive = transport.Receive!;
            var id = Guid.NewGuid();
            var payload = BluetoothTextMessageCodec.Encrypt("retry", sender, recipient.PublicKey, messageId: id);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var first = receive(payload, cancellation.Token).AsTask();
            Assert.IsFalse(first.IsCompleted);
            Assert.IsNull(await receive(payload, cancellation.Token));
            Assert.AreEqual(1, sink.PublishAttempts);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => first);
            }
            else
            {
                blocked.SetException(new InvalidOperationException("Publish failed."));
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first);
            }

            Assert.AreEqual(0, sink.Messages.Count);
            sink.PublishGate = Task.CompletedTask;
            var receipt = await receive(payload, CancellationToken.None);
            Assert.IsNotNull(receipt);
            Assert.IsTrue(BluetoothTextMessageCodec.TryDecrypt(receipt, sender, recipient.PublicKey,
                out _, out _, out var receiptFor));
            Assert.AreEqual(id, receiptFor);
            Assert.IsNull(await receive(payload, CancellationToken.None));
            Assert.AreEqual(2, sink.PublishAttempts);
            Assert.AreEqual("retry", ((TextChatMessage)sink.Messages.Single()).Text);
        }
        finally { await service.StopAsync(); }
    }

    [TestMethod]
    public async Task SendTextAsync_UnauthenticatedDeliveryDoesNotSucceed_RespectsCancellation()
    {
        var sender = BluetoothTextMessageCodecTests.CreateIdentity();
        var recipient = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery(sender);
        var transport = new Transport();
        var service = new BluetoothTextChatService(transport, discovery,
            new BluetoothDiscoveryTests.IdentityStore(sender), new Sink());
        await service.StartAsync();
        discovery.UpsertBluetoothDevice(BluetoothDiscoveryTests.CreateAnnouncement(recipient));
        try
        {
            using var cancellation = new CancellationTokenSource();
            var sending = service.SendTextAsync(recipient.PublicKey, "no receiver", cancellation.Token);
            Assert.IsFalse(sending.IsCompleted, "A successful native write is not an authenticated delivery receipt.");
            cancellation.Cancel();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => sending);
        }
        finally { await service.StopAsync(); }
    }

    [TestMethod]
    public async Task StartAsync_SettingsLoadedAfterConstruction_UsesPersistedOptIn()
    {
        var identity = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery(identity);
        var transport = new Transport();
        var settings = new Settings { Loaded = false };
        var service = new BluetoothTextChatService(transport, discovery,
            new BluetoothDiscoveryTests.IdentityStore(identity), new Sink(), settings);
        settings.Loaded = true;
        settings.SetBluetoothNearbyDiscoveryEnabled(true);
        await service.StartAsync();
        try
        {
            Assert.IsTrue(service.IsEnabled);
            Assert.AreEqual(1, transport.Starts);
        }
        finally { await service.StopAsync(); }
    }

    [TestMethod]
    public async Task SetEnabledAsync_DisabledAtStartup_StopsDiscoveryAndPersistsAcrossRestart()
    {
        var local = BluetoothTextMessageCodecTests.CreateIdentity();
        var remote = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery(local);
        var transport = new Transport();
        var settings = new Settings();
        var resolutions = 0;
        var service = new BluetoothTextChatService(() =>
        {
            resolutions++;
            return transport;
        }, discovery, new BluetoothDiscoveryTests.IdentityStore(local), new Sink(), settings);
        await service.StartAsync();
        Assert.AreEqual(0, transport.Starts);
        Assert.AreEqual(BluetoothDiscoveryStatus.Disabled, service.Status);
        Assert.AreEqual(0, resolutions);
        try
        {
            await service.SetEnabledAsync(true);
            Assert.IsTrue(settings.EnableBluetoothNearbyDiscovery);
            Assert.AreEqual(1, transport.Starts);
            discovery.UpsertBluetoothDevice(BluetoothDiscoveryTests.CreateAnnouncement(remote));
            Assert.AreEqual(1, discovery.Devices.Count);
            await service.SetEnabledAsync(false);
            Assert.IsFalse(settings.EnableBluetoothNearbyDiscovery);
            Assert.AreEqual(1, transport.Stops);
            Assert.AreEqual(0, discovery.Devices.Count);
            await service.StopAsync();
            await service.StartAsync();
            Assert.AreEqual(1, transport.Starts, "Host restart must respect the saved disabled setting.");
            Assert.AreEqual(1, resolutions);
        }
        finally { await service.StopAsync(); }
    }

    [TestMethod]
    public async Task Enable_AdapterResolutionFailureCanRetryWithoutStoppingAnUnownedAdapter()
    {
        var identity = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery(identity);
        var transport = new Transport();
        var attempts = 0;
        var service = new BluetoothTextChatService(
            () => ++attempts == 1 ? throw new InvalidOperationException("Unavailable") : transport,
            discovery, new BluetoothDiscoveryTests.IdentityStore(identity), new Sink(), new Settings());
        await service.StartAsync();
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.SetEnabledAsync(true));
            Assert.AreEqual(BluetoothDiscoveryStatus.Unavailable, service.Status);
            Assert.AreEqual(0, transport.Stops);
            await service.SetEnabledAsync(true);
            Assert.AreEqual(1, transport.Starts);
        }
        finally { await service.StopAsync(); }
        Assert.AreEqual(1, transport.Stops);
    }

    [TestMethod]
    public async Task SetEnabledAsync_FailedStart_ShowsUnavailableAndCanRetry()
    {
        var identity = BluetoothTextMessageCodecTests.CreateIdentity();
        using var discovery = BluetoothDiscoveryTests.CreateDiscovery(identity);
        var transport = new Transport { FailStart = true };
        var settings = new Settings();
        var service = new BluetoothTextChatService(transport, discovery,
            new BluetoothDiscoveryTests.IdentityStore(identity), new Sink(), settings);
        await service.StartAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.SetEnabledAsync(true));
        Assert.AreEqual(BluetoothDiscoveryStatus.Unavailable, service.Status);
        Assert.IsTrue(service.IsEnabled);
        await service.SetEnabledAsync(false);
        transport.FailStart = false;
        await service.SetEnabledAsync(true);
        Assert.AreEqual(BluetoothDiscoveryStatus.Searching, service.Status);
        await service.StopAsync();
        await service.StartAsync();
        Assert.AreEqual(BluetoothDiscoveryStatus.Searching, service.Status);
        await service.StopAsync();
    }

    private sealed class Settings : IDeviceCommunicationSettings
    {
        private bool _enabled;
        public bool Loaded { get; set; } = true;
        public string BroadcastName => "Test";
        public bool EnableBluetoothNearbyDiscovery => Loaded ? _enabled
            : throw new InvalidOperationException("Settings are not loaded yet.");
        public void SetBluetoothNearbyDiscoveryEnabled(bool enabled) => _enabled = enabled;
        public string? GetCustomName(string publicKey) => null;
        public void SetCustomName(string publicKey, string name) { }
        public void RemoveCustomName(string publicKey) { }
    }

    private sealed class Sink : IIncomingMessageSink
    {
        public List<AppMessage> Messages { get; } = [];
        public Task PublishGate { get; set; } = Task.CompletedTask;
        public int PublishAttempts { get; private set; }
        public async ValueTask PublishAsync(AppMessage message, CancellationToken cancellationToken = default)
        {
            PublishAttempts++;
            await PublishGate.WaitAsync(cancellationToken);
            Messages.Add(message);
        }
        public ValueTask PublishEventAsync(DeviceMessageEvent messageEvent, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class Transport : IBluetoothNearbyTransport
    {
        public Transport? Other { get; set; }
        public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<byte[]?>>? Receive { get; private set; }
        public byte[]? LastPayload { get; private set; }
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool FailStart { get; set; }
        public Task StartAsync(Func<DiscoveryInfo?> getLocalAnnouncement, Func<DiscoveryInfo, bool> onPeerDiscovered,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<byte[]?>> onTextMessageReceived, CancellationToken cancellationToken)
        {
            Starts++;
            if (FailStart) throw new InvalidOperationException("Adapter unavailable.");
            Receive = onTextMessageReceived;
            return Task.CompletedTask;
        }
        public Task StopAsync()
        {
            Stops++;
            return Task.CompletedTask;
        }
        public async Task SendTextMessageAsync(string deviceId, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            LastPayload = payload.ToArray();
            if (Other?.Receive is not { } receive) return;
            var receipt = await receive(payload, cancellationToken);
            if (receipt is not null && Receive is { } complete)
                Assert.IsNull(await complete(receipt, cancellationToken));
        }
    }
}
