using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Text.Json;
using Kitopia.Bluetooth;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Transport;
using Shiny;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Hosting;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class BluetoothStartupTests
{
    [TestMethod]
    [DataRow("timeout")]
    [DataRow("unavailable")]
    public async Task StartAsync_AdvertisingUnavailable_ContinuesScanningAndSupportsRestart(string failure)
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        var central = (AdapterProxy)(object)manager;
        var peripheral = (AdapterProxy)(object)host;
        peripheral.AdvertisingError = failure == "timeout" ? new TimeoutException()
            : new BluetoothAdvertisingUnavailableException("Advertising resources are in use.");
        var transport = new ShinyBluetoothNearbyTransport(manager, host);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                await transport.StartAsync(() => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
                Assert.AreEqual(BluetoothDiscoveryStatus.Searching, transport.Status);
                Assert.AreEqual(attempt, central.ScanStarts);
                const string expectedServiceUuid = "00008457-0000-1000-8000-00805f9b34fb";
                CollectionAssert.AreEqual(new[] { expectedServiceUuid }, central.ScanServices!);
                CollectionAssert.AreEqual(central.ScanServices!, peripheral.AdvertisedServices!);
                Assert.AreEqual(expectedServiceUuid, peripheral.RegisteredService);
                Assert.IsFalse(host.IsAdvertising, "Scanning must not falsely report successful advertising.");
                await transport.StopAsync();
                Assert.AreEqual(BluetoothDiscoveryStatus.Stopped, transport.Status);
                Assert.AreEqual(attempt, central.ScanDisposals);
                Assert.AreEqual(attempt, peripheral.RemovedServices);
                Assert.AreEqual(peripheral.RegisteredService, peripheral.RemovedService);
            }
        }
        finally { await transport.StopAsync(); }
    }

    [TestMethod]
    [DataRow("state")]
    [DataRow("permission")]
    public async Task StartAsync_NonRecoverableAdvertisingFailure_DoesNotStartScanning(string failure)
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        var central = (AdapterProxy)(object)manager;
        ((AdapterProxy)(object)host).AdvertisingError = failure == "state"
            ? new InvalidOperationException("Invalid advertising state.")
            : new UnauthorizedAccessException("Advertising access denied.");
        var transport = new ShinyBluetoothNearbyTransport(manager, host);

        if (failure == "state")
            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.StartAsync(
                () => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), CancellationToken.None));
        else
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => transport.StartAsync(
                () => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), CancellationToken.None));

        Assert.AreEqual(0, central.ScanStarts);
        Assert.AreEqual(BluetoothDiscoveryStatus.Stopped, transport.Status);
    }

    [TestMethod]
    public async Task StartAsync_AdvertisingCancelled_DoesNotStartScanning()
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        ((AdapterProxy)(object)host).AdvertisingError = new OperationCanceledException();
        var transport = new ShinyBluetoothNearbyTransport(manager, host);
        await Assert.ThrowsAsync<OperationCanceledException>(() => transport.StartAsync(
            () => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), CancellationToken.None));
        Assert.AreEqual(0, ((AdapterProxy)(object)manager).ScanStarts);
        Assert.AreEqual(BluetoothDiscoveryStatus.Stopped, transport.Status);
    }

    [TestMethod]
    [DataRow("scan")]
    [DataRow("host")]
    [DataRow("registration")]
    public async Task StartAsync_AccessOrRegistrationFails_DoesNotStartScanning(string failure)
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        if (failure == "scan") ((AdapterProxy)(object)manager).Access = AccessState.Denied;
        if (failure == "host") ((AdapterProxy)(object)host).Access = AccessState.Denied;
        if (failure == "registration") ((AdapterProxy)(object)host).RegistrationError = new InvalidOperationException();
        var transport = new ShinyBluetoothNearbyTransport(manager, host);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.StartAsync(
            () => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), CancellationToken.None));
        Assert.AreEqual(0, ((AdapterProxy)(object)manager).ScanStarts);
        Assert.AreEqual(BluetoothDiscoveryStatus.Stopped, transport.Status);
    }

    [TestMethod]
    public async Task StartAsync_LifetimeCancelledDuringAdvertisingTimeout_DoesNotFallBack()
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        using var lifetime = new CancellationTokenSource();
        var peripheral = (AdapterProxy)(object)host;
        peripheral.AdvertisingError = new TimeoutException();
        peripheral.CancelOnAdvertising = lifetime;
        var transport = new ShinyBluetoothNearbyTransport(manager, host);
        await Assert.ThrowsAsync<TimeoutException>(() => transport.StartAsync(
            () => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), lifetime.Token));
        Assert.AreEqual(0, ((AdapterProxy)(object)manager).ScanStarts);
        Assert.AreEqual(BluetoothDiscoveryStatus.Stopped, transport.Status);
    }

    [TestMethod]
    public async Task StartAsync_UnsupportedAdvertisingConfiguration_DoesNotHideFailure()
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        ((AdapterProxy)(object)host).AdvertisingError = new NotSupportedException();
        var transport = new ShinyBluetoothNearbyTransport(manager, host);
        await Assert.ThrowsAsync<NotSupportedException>(() => transport.StartAsync(
            () => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), CancellationToken.None));
        Assert.AreEqual(0, ((AdapterProxy)(object)manager).ScanStarts);
        Assert.AreEqual(BluetoothDiscoveryStatus.Stopped, transport.Status);
    }

    [TestMethod]
    public async Task HostedWrite_RejectsDelayedWriteAndCloseFromPreviousSubscription()
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        var peripheral = (AdapterProxy)(object)host;
        var characteristic = DispatchProxy.Create<IGattCharacteristic, AdapterProxy>();
        peripheral.Characteristic = characteristic;
        var callbacks = (AdapterProxy)(object)characteristic;
        var previous = new HostedCentral("connection-1");
        var current = new HostedCentral("connection-2");
        var transport = new ShinyBluetoothNearbyTransport(manager, host);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(() => null, _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
        try
        {
            // The host supplies distinct IDs for two connections from the same physical device.
            callbacks.Subscribers = [previous];
            var fragments = BleMessageFraming.Encode(new byte[64], 20).ToArray();
            async Task<GattState?> Write(HostedCentral source, byte[] fragment)
            {
                GattState? result = null;
                // Shiny Android projects an independent IPeripheral wrapper for the write callback.
                await callbacks.Write!(new WriteRequest(characteristic, new HostedCentral(source.Uuid), fragment, 0,
                    true, state => result = state));
                return result;
            }

            Assert.AreEqual(GattState.Success, await Write(previous, fragments[0]));
            callbacks.Subscribers = [current];
            await callbacks.Subscription!(new CharacteristicSubscription(characteristic, current, true));
            Assert.AreEqual(GattState.Success, await Write(current, fragments[0]));
            Assert.AreEqual(GattState.Failure, await Write(previous, fragments[1]));
            await callbacks.Subscription(new CharacteristicSubscription(characteristic, previous, false));
            // The old close must not remove the new reassembler mid-message.
            foreach (var fragment in fragments.Skip(1))
                Assert.AreEqual(GattState.Success, await Write(current, fragment));
        }
        finally { await transport.StopAsync(); }
    }

    [TestMethod]
    [DataRow(514, 512)]
    [DataRow(97, 97)]
    [DataRow(0, 20)]
    [DataRow(-1, 20)]
    public async Task CentralHello_NegotiatesBeforeSubscribing_UsesGrantedPayloadOrDefault(int granted, int fragmentSize)
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        using var scanResults = new Subject<ScanResult>();
        ((AdapterProxy)(object)manager).ScanResults = scanResults;
        var peripheral = DispatchProxy.Create<ICanRequestMtu, MtuPeripheralProxy>();
        var connection = (MtuPeripheralProxy)(object)peripheral;
        var negotiation = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Negotiation = negotiation.Task;
        var transport = new ShinyBluetoothNearbyTransport(manager, host);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(() => new DiscoveryInfo { Name = new string('x', 700) },
            _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
        try
        {
            scanResults.OnNext(new ScanResult(peripheral, -60, null!));
            Assert.AreEqual(515, await connection.MtuRequested.Task.WaitAsync(deadline.Token));
            Assert.IsFalse(connection.NotificationSubscribed.Task.IsCompleted, "Subscription must wait for the MTU result.");
            if (granted > 0) negotiation.SetResult(granted);
            else negotiation.SetException(granted == 0 ? new BleException("Negotiation rejected.") : new TimeoutException());
            await connection.HelloWritten.Task.WaitAsync(deadline.Token);
            Assert.IsTrue(await connection.NotificationSubscribed.Task.WaitAsync(deadline.Token));
            Assert.AreEqual(fragmentSize, connection.FirstWriteSize);
        }
        finally { await transport.StopAsync(); }
    }

    [TestMethod]
    [DataRow(20, 20)]
    [DataRow(97, 97)]
    [DataRow(514, 512)]
    public async Task CentralHello_PlatformWriter_UsesSessionPayloadAndDisposesAfterStop(int payloadSize, int fragmentSize)
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        using var scanResults = new Subject<ScanResult>();
        ((AdapterProxy)(object)manager).ScanResults = scanResults;
        var peripheral = DispatchProxy.Create<ICanRequestMtu, MtuPeripheralProxy>();
        var connection = (MtuPeripheralProxy)(object)peripheral;
        connection.Negotiation = Task.FromResult(20);
        var writer = new RecordingGattWriter(payloadSize);
        var opens = 0;
        var transport = new ShinyBluetoothNearbyTransport(manager, host, openGattWriter: (device, token) =>
        {
            Assert.AreSame(peripheral, device);
            Assert.IsFalse(connection.NotificationSubscribed.Task.IsCompleted, "The writer must be ready before notifications can trigger a reply.");
            token.ThrowIfCancellationRequested();
            opens++;
            return Task.FromResult<IBluetoothGattWriter>(writer);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(() => new DiscoveryInfo { Name = new string('x', 700) },
            _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
        try
        {
            scanResults.OnNext(new ScanResult(peripheral, -60, null!));
            await writer.HelloWritten.Task.WaitAsync(deadline.Token);
            Assert.AreEqual(fragmentSize, writer.Fragments[0].Length);
            Assert.IsTrue(writer.Fragments.All(fragment => fragment.Length <= fragmentSize));
            Assert.IsTrue(writer.Fragments.Count > 1);
            Assert.AreEqual(0, connection.WriteAttempts, "Platform writes must reuse the connection's writer.");
            Assert.AreEqual(1, opens);
            Assert.AreEqual(0, writer.Disposals);
        }
        finally { await transport.StopAsync(); }
        Assert.AreEqual(1, writer.Disposals);
        Assert.IsTrue(connection.Cancelled.Task.IsCompleted);
    }

    [TestMethod]
    [DataRow("open")]
    [DataRow("write")]
    public async Task CentralHello_PlatformWriterFails_CancelsConnectionAndDisposesWriter(string failure)
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        using var scanResults = new Subject<ScanResult>();
        ((AdapterProxy)(object)manager).ScanResults = scanResults;
        var peripheral = DispatchProxy.Create<ICanRequestMtu, MtuPeripheralProxy>();
        var connection = (MtuPeripheralProxy)(object)peripheral;
        connection.Negotiation = Task.FromResult(20);
        var writer = new RecordingGattWriter(97) { WriteError = new IOException("GATT write failed.") };
        var transport = new ShinyBluetoothNearbyTransport(manager, host, openGattWriter: (_, _) =>
            failure == "open"
                ? Task.FromException<IBluetoothGattWriter>(new IOException("GATT writer discovery failed."))
                : Task.FromResult<IBluetoothGattWriter>(writer));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(() => new DiscoveryInfo { Name = "Local device" },
            _ => true, (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
        try
        {
            scanResults.OnNext(new ScanResult(peripheral, -60, null!));
            await connection.Cancelled.Task.WaitAsync(deadline.Token);
            Assert.AreEqual(0, connection.WriteAttempts);
            Assert.AreEqual(failure == "open" ? 0 : 1, writer.Disposals);
        }
        finally { await transport.StopAsync(); }
        Assert.AreEqual(failure == "open" ? 0 : 1, writer.Disposals);
    }

    [TestMethod]
    public async Task CentralText_PlatformWriteFails_DisconnectsAuthenticatedPeerAndPreservesError()
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        using var scanResults = new Subject<ScanResult>();
        ((AdapterProxy)(object)manager).ScanResults = scanResults;
        var peripheral = DispatchProxy.Create<ICanRequestMtu, MtuPeripheralProxy>();
        var connection = (MtuPeripheralProxy)(object)peripheral;
        connection.Negotiation = Task.FromResult(20);
        using var notifications = new Subject<BleCharacteristicResult>();
        connection.Notifications = notifications;
        var writer = new RecordingGattWriter(97);
        var transport = new ShinyBluetoothNearbyTransport(manager, host,
            openGattWriter: (_, _) => Task.FromResult<IBluetoothGattWriter>(writer));
        var repliesReceived = 0;
        var authenticated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(() => new DiscoveryInfo { Name = "Local device" }, _ =>
        {
            // The second reply proves the receive worker finished recording the first reply's identity.
            if (++repliesReceived == 2) authenticated.TrySetResult();
            return true;
        }, (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
        try
        {
            scanResults.OnNext(new ScanResult(peripheral, -60, null!));
            await writer.HelloWritten.Task.WaitAsync(deadline.Token);
            var helloReply = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Kind = 2,
                RequestId = Guid.Empty,
                Announcement = new DiscoveryInfo { Name = "Remote device", PublicKey = "remote-key" }
            });
            for (var index = 0; index < 2; index++)
                foreach (var fragment in BleMessageFraming.Encode(helloReply, 97))
                    notifications.OnNext(new BleCharacteristicResult(MtuPeripheralProxy.Characteristic,
                        BleCharacteristicEvent.Notification, fragment));
            await authenticated.Task.WaitAsync(deadline.Token);

            var failure = new IOException("GATT write failed.");
            writer.WriteError = failure;
            var error = await Assert.ThrowsExactlyAsync<IOException>(() =>
                transport.SendTextMessageAsync("remote-key", new byte[] { 1 }, deadline.Token));
            Assert.AreSame(failure, error);
            Assert.IsTrue(connection.Cancelled.Task.IsCompleted);
            Assert.AreEqual(1, writer.Disposals);
            Assert.AreEqual(0, connection.WriteAttempts);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                transport.SendTextMessageAsync("remote-key", new byte[] { 1 }, deadline.Token));
        }
        finally { await transport.StopAsync(); }
        Assert.AreEqual(1, writer.Disposals);
    }

    [TestMethod]
    public async Task CentralHello_NotificationFailsBeforeReady_ClosesWithoutWaitingForSubscriptionTimeout()
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        using var scanResults = new Subject<ScanResult>();
        ((AdapterProxy)(object)manager).ScanResults = scanResults;
        var peripheral = DispatchProxy.Create<ICanRequestMtu, MtuPeripheralProxy>();
        var connection = (MtuPeripheralProxy)(object)peripheral;
        connection.Negotiation = Task.FromResult(20);
        var statusDisposed = false;
        connection.StatusChanges = Observable.Create<ConnectionState>(_ =>
            Disposable.Create(() => statusDisposed = true));
        var subscriptionChanges = new Subject<BleCharacteristicInfo>();
        connection.SubscriptionChanges = subscriptionChanges;
        connection.Notifications = Observable.Throw<BleCharacteristicResult>(new BleException("Notification setup failed."));
        var writer = new RecordingGattWriter(97);
        var nextWriter = new RecordingGattWriter(97);
        var transport = new ShinyBluetoothNearbyTransport(manager, host,
            openGattWriter: (device, _) => Task.FromResult<IBluetoothGattWriter>(
                ReferenceEquals(device, peripheral) ? writer : nextWriter));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(() => new DiscoveryInfo { Name = "Local device" }, _ => true,
            (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
        try
        {
            scanResults.OnNext(new ScanResult(peripheral, -60, null!));
            await connection.Cancelled.Task.WaitAsync(deadline.Token);
            Assert.AreEqual(1, connection.CancelCount);
            Assert.IsTrue(statusDisposed);
            Assert.IsEmpty(writer.Fragments);
            Assert.AreEqual(1, writer.Disposals);
        }
        finally { await transport.StopAsync(); }
    }

    [TestMethod]
    public async Task CentralHello_FailedAttemptsRequireFreshScansAndBackOff()
    {
        var manager = DispatchProxy.Create<IBleManager, AdapterProxy>();
        var host = DispatchProxy.Create<IBleHostingManager, AdapterProxy>();
        using var scanResults = new Subject<ScanResult>();
        ((AdapterProxy)(object)manager).ScanResults = scanResults;
        var time = new ScanClock();
        var transport = new ShinyBluetoothNearbyTransport(manager, host, time);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failing = CreatePeripheral("peer");
        var failedConnection = (MtuPeripheralProxy)(object)failing;
        var negotiation = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        failedConnection.Negotiation = negotiation.Task;
        failedConnection.WriteError = new BleException("Handshake write failed.");
        await transport.StartAsync(() => new DiscoveryInfo { Name = "Local device" }, _ => true,
            (_, _) => ValueTask.FromResult<byte[]?>(null), deadline.Token);
        try
        {
            Scan(failing);
            await failedConnection.MtuRequested.Task.WaitAsync(deadline.Token);
            for (var index = 0; index < 8; index++) Scan(failing);
            negotiation.SetResult(514);
            await ScanWitnessAsync("first-witness");
            Assert.AreEqual(1, failedConnection.WriteAttempts);

            time.Advance(TimeSpan.FromSeconds(14));
            var early = CreatePeripheral("peer");
            Scan(early);
            await ScanWitnessAsync("second-witness");
            Assert.IsFalse(((MtuPeripheralProxy)(object)early).MtuRequested.Task.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(1));
            var blocker = CreatePeripheral("slow-peer");
            var blockedConnection = (MtuPeripheralProxy)(object)blocker;
            var blockedNegotiation = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            blockedConnection.Negotiation = blockedNegotiation.Task;
            Scan(blocker);
            await blockedConnection.MtuRequested.Task.WaitAsync(deadline.Token);
            var stale = CreatePeripheral("peer");
            Scan(stale);
            time.Advance(TimeSpan.FromSeconds(6));
            blockedNegotiation.SetResult(514);
            await ScanWitnessAsync("third-witness");
            Assert.IsFalse(((MtuPeripheralProxy)(object)stale).MtuRequested.Task.IsCompleted);

            var secondFailure = CreatePeripheral("peer");
            var secondConnection = (MtuPeripheralProxy)(object)secondFailure;
            secondConnection.WriteError = failedConnection.WriteError;
            Scan(secondFailure);
            await ScanWitnessAsync("fourth-witness");
            Assert.AreEqual(1, secondConnection.WriteAttempts);

            time.Advance(TimeSpan.FromSeconds(29));
            var beforeBackoff = CreatePeripheral("peer");
            Scan(beforeBackoff);
            await ScanWitnessAsync("fifth-witness");
            Assert.IsFalse(((MtuPeripheralProxy)(object)beforeBackoff).MtuRequested.Task.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(30));
            var thirdFailure = CreatePeripheral("peer");
            ((MtuPeripheralProxy)(object)thirdFailure).WriteError = failedConnection.WriteError;
            Scan(thirdFailure);
            await ScanWitnessAsync("seventh-witness");

            time.Advance(TimeSpan.FromSeconds(59));
            var thirdEarly = CreatePeripheral("peer");
            Scan(thirdEarly);
            await ScanWitnessAsync("eighth-witness");
            Assert.IsFalse(((MtuPeripheralProxy)(object)thirdEarly).MtuRequested.Task.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(1));
            var fourthFailure = CreatePeripheral("peer");
            ((MtuPeripheralProxy)(object)fourthFailure).WriteError = failedConnection.WriteError;
            Scan(fourthFailure);
            await ((MtuPeripheralProxy)(object)fourthFailure).Cancelled.Task.WaitAsync(deadline.Token);

            time.Advance(TimeSpan.FromSeconds(119));
            var fourthEarly = CreatePeripheral("peer");
            Scan(fourthEarly);
            await ScanWitnessAsync("tenth-witness");
            Assert.IsFalse(((MtuPeripheralProxy)(object)fourthEarly).MtuRequested.Task.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(1));
            var fresh = CreatePeripheral("peer");
            var freshConnection = (MtuPeripheralProxy)(object)fresh;
            var disconnected = new Subject<ConnectionState>();
            freshConnection.StatusChanges = disconnected;
            Scan(fresh);
            await freshConnection.HelloWritten.Task.WaitAsync(deadline.Token);
            disconnected.OnNext(ConnectionState.Disconnected);

            var afterSuccess = CreatePeripheral("peer");
            var afterSuccessConnection = (MtuPeripheralProxy)(object)afterSuccess;
            afterSuccessConnection.WriteError = failedConnection.WriteError;
            Scan(afterSuccess);
            await afterSuccessConnection.Cancelled.Task.WaitAsync(deadline.Token);

            time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
            var afterHistoryExpires = CreatePeripheral("peer");
            var expiredConnection = (MtuPeripheralProxy)(object)afterHistoryExpires;
            expiredConnection.WriteError = failedConnection.WriteError;
            Scan(afterHistoryExpires);
            await expiredConnection.Cancelled.Task.WaitAsync(deadline.Token);

            time.Advance(TimeSpan.FromSeconds(14));
            var afterExpiryEarly = CreatePeripheral("peer");
            Scan(afterExpiryEarly);
            await ScanWitnessAsync("ninth-witness");
            Assert.IsFalse(((MtuPeripheralProxy)(object)afterExpiryEarly).MtuRequested.Task.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(1));
            var afterExpiry = CreatePeripheral("peer");
            ((MtuPeripheralProxy)(object)afterExpiry).Notifications = Observable.Never<BleCharacteristicResult>();
            Scan(afterExpiry);
            await ((MtuPeripheralProxy)(object)afterExpiry).MtuRequested.Task.WaitAsync(deadline.Token);
        }
        finally { await transport.StopAsync(); }

        void Scan(Shiny.BluetoothLE.IPeripheral peripheral) => scanResults.OnNext(new ScanResult(peripheral, -60, null!));

        async Task ScanWitnessAsync(string id)
        {
            var witness = CreatePeripheral(id);
            Scan(witness);
            // The scan worker processes candidates in order, so this proves it drained earlier scans.
            await ((MtuPeripheralProxy)(object)witness).HelloWritten.Task.WaitAsync(deadline.Token);
        }

        static Shiny.BluetoothLE.IPeripheral CreatePeripheral(string id)
        {
            var peripheral = DispatchProxy.Create<ICanRequestMtu, MtuPeripheralProxy>();
            var connection = (MtuPeripheralProxy)(object)peripheral;
            connection.Id = id;
            connection.Negotiation = Task.FromResult(514);
            return peripheral;
        }
    }

    private sealed class RecordingGattWriter(int payloadSize) : IBluetoothGattWriter
    {
        private readonly BleMessageReassembler _hello = new();
        public int PayloadSize => payloadSize;
        public List<byte[]> Fragments { get; } = [];
        public TaskCompletionSource HelloWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IOException? WriteError;
        public int Disposals;

        public Task WriteAsync(byte[] fragment, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (WriteError is not null) return Task.FromException(WriteError);
            Fragments.Add(fragment);
            if (_hello.Push(fragment, out _) == BleMessageFrameResult.Complete) HelloWritten.TrySetResult();
            return Task.CompletedTask;
        }

        public void Dispose() => Disposals++;
    }

    private sealed class ScanClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
    }

    private class MtuPeripheralProxy : DispatchProxy
    {
        public static readonly BleCharacteristicInfo Characteristic = new(
            new BleServiceInfo(ShinyBluetoothNearbyTransport.ServiceUuid), ShinyBluetoothNearbyTransport.MessageUuid,
            true, CharacteristicProperties.Write | CharacteristicProperties.Notify);
        private readonly BleMessageReassembler _hello = new();
        public TaskCompletionSource HelloWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> MtuRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> NotificationSubscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CancelCount;
        public Task<int> Negotiation = null!;
        public IObservable<ConnectionState>? StatusChanges;
        public IObservable<BleCharacteristicInfo>? SubscriptionChanges;
        public IObservable<BleCharacteristicResult>? Notifications;
        public string Id = "central-peer";
        public BleException? WriteError;
        public int WriteAttempts;
        public int FirstWriteSize;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Uuid": return Id;
                case "get_Mtu": return 514; // Shiny's cached payload from an earlier connection.
                case "get_Status": return ConnectionState.Connected;
                case "WhenStatusChanged": return StatusChanges ?? Observable.Never<ConnectionState>();
                case "CancelConnection":
                    CancelCount++;
                    Cancelled.TrySetResult();
                    return null;
                case "RequestMtu":
                    MtuRequested.TrySetResult((int)args![0]!);
                    return Observable.FromAsync(() => Negotiation);
                case "WhenCharacteristicSubscriptionChanged":
                    NotificationSubscribed.TrySetResult(Negotiation.IsCompleted);
                    return SubscriptionChanges ?? Observable.Return(Characteristic);
                case "NotifyCharacteristic": return Notifications ?? Observable.Never<BleCharacteristicResult>();
                case "WriteCharacteristic":
                    WriteAttempts++;
                    if (WriteError is not null) return Observable.Throw<BleCharacteristicResult>(WriteError);
                    var data = (byte[])args![2]!;
                    if (FirstWriteSize == 0) FirstWriteSize = data.Length;
                    if (_hello.Push(data, out _) == BleMessageFrameResult.Complete) HelloWritten.TrySetResult();
                    return Observable.Return(new BleCharacteristicResult(Characteristic, BleCharacteristicEvent.Write, data));
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    private sealed class HostedCentral(string uuid) : Shiny.BluetoothLE.Hosting.IPeripheral
    {
        public string Uuid { get; } = uuid;
        public int Mtu => 20;
        public object? Context { get; set; }
    }

    private class AdapterProxy : DispatchProxy
    {
        public AccessState Access = AccessState.Available;
        public Exception? AdvertisingError;
        public Exception? RegistrationError;
        public CancellationTokenSource? CancelOnAdvertising;
        public int ScanStarts;
        public int ScanDisposals;
        public int RemovedServices;
        public string[]? ScanServices;
        public IObservable<ScanResult>? ScanResults;
        public string[]? AdvertisedServices;
        public string? RegisteredService;
        public string? RemovedService;
        public IGattCharacteristic? Characteristic;
        public Func<WriteRequest, Task>? Write;
        public Func<CharacteristicSubscription, Task>? Subscription;
        public IReadOnlyList<Shiny.BluetoothLE.Hosting.IPeripheral> Subscribers = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "RequestAccess":
                    return args!.Length == 0
                        ? Observable.Return(Access)
                        : Task.FromResult(Access);
                case "get_CurrentAccess":
                    return Access;
                case "get_IsAdvertising":
                    return false;
                case "AddService":
                    RegisteredService = (string)args![0]!;
                    if (RegistrationError is not null) return Task.FromException<IGattService>(RegistrationError);
                    if (Characteristic is not null)
                    {
                        var service = DispatchProxy.Create<IGattServiceBuilder, AdapterProxy>();
                        ((AdapterProxy)(object)service).Characteristic = Characteristic;
                        ((Action<IGattServiceBuilder>)args[2]!)(service);
                    }
                    return Task.FromResult<IGattService>(null!);
                case "AddCharacteristic":
                    var builder = DispatchProxy.Create<IGattCharacteristicBuilder, AdapterProxy>();
                    ((AdapterProxy)(object)builder).Characteristic = Characteristic;
                    ((Action<IGattCharacteristicBuilder>)args![1]!)(builder);
                    return Characteristic;
                case "SetNotification":
                    ((AdapterProxy)(object)Characteristic!).Subscription = (Func<CharacteristicSubscription, Task>)args![0]!;
                    return this;
                case "SetWrite":
                    ((AdapterProxy)(object)Characteristic!).Write = (Func<WriteRequest, Task>)args![0]!;
                    return this;
                case "get_SubscribedCentrals":
                    return Subscribers;
                case "StartAdvertising":
                    AdvertisedServices = ((AdvertisementOptions)args![0]!).ServiceUuids.ToArray();
                    CancelOnAdvertising?.Cancel();
                    return AdvertisingError is null ? Task.CompletedTask : Task.FromException(AdvertisingError);
                case "Scan":
                    ScanServices = ((ScanConfig)args![0]!).ServiceUuids;
                    return Observable.Create<ScanResult>(observer =>
                    {
                        ScanStarts++;
                        var subscription = ScanResults?.Subscribe(observer);
                        return Disposable.Create(() =>
                        {
                            subscription?.Dispose();
                            ScanDisposals++;
                        });
                    });
                case "StopAdvertising":
                    return null;
                case "RemoveService":
                    RemovedService = (string)args![0]!;
                    RemovedServices++;
                    return null;
                default:
                    throw new NotSupportedException(method.Name);
            }
        }
    }
}
