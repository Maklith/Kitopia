using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Security;
using Kitopia.Feature.DeviceCommunication.Transport;
using Shiny;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Hosting;
using Central = Shiny.BluetoothLE.IPeripheral;
using HostedCentral = Shiny.BluetoothLE.Hosting.IPeripheral;

namespace Kitopia.Bluetooth;

public sealed class ShinyBluetoothNearbyTransport(IBleManager manager, IBleHostingManager hosting,
    TimeProvider? timeProvider = null,
    Func<Central, CancellationToken, Task<IBluetoothGattWriter>>? openGattWriter = null)
    : IBluetoothNearbyTransport
{
    public const string ServiceUuid = "00008457-0000-1000-8000-00805f9b34fb";
    public const string MessageUuid = "e38b7eb5-0f44-46f1-a8fd-ff154f46bc48";
    private const int MaximumPeers = 16;
    private const int MaximumWireBytes = 96 * 1024;
    // ATT attributes are limited to 512 bytes even when the negotiated MTU allows a larger PDU.
    private const int MaximumAttributeBytes = 512;
    private const int PreferredAttMtu = MaximumAttributeBytes + 3; // ATT opcode and attribute handle.
    private const int Hello = 1;
    private const int HelloReply = 2;
    private const int Text = 3;
    private static readonly TimeSpan ScanCandidateLifetime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] ConnectionRetryDelays =
        [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)];
    private static readonly TimeSpan RetryHistoryLifetime = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    // BlueZ broadcasts each fragment on the characteristic even when a target central is supplied.
    private readonly SemaphoreSlim _hostSendGate = new(1, 1);
    private CancellationTokenSource? _lifetime;
    private Task[] _workers = [];
    private IDisposable? _scan;
    private IGattCharacteristic? _characteristic;
    private Func<DiscoveryInfo?>? _getAnnouncement;
    private Func<DiscoveryInfo, bool>? _onPeer;
    private Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<byte[]?>>? _onText;
    private Channel<(Central Peripheral, long SeenAt)>? _scans;
    private Channel<(Peer Peer, byte[] Bytes)>? _incoming;
    private volatile BluetoothDiscoveryStatus _status = BluetoothDiscoveryStatus.Stopped;

    public BluetoothDiscoveryStatus Status => _status;

    public async Task StartAsync(Func<DiscoveryInfo?> getLocalAnnouncement,
        Func<DiscoveryInfo, bool> onPeerDiscovered,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<byte[]?>> onTextMessageReceived,
        CancellationToken cancellationToken)
    {
        if (_lifetime is not null) return;
        _getAnnouncement = getLocalAnnouncement;
        _onPeer = onPeerDiscovered;
        _onText = onTextMessageReceived;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _lifetime.Token;
        var scans = Channel.CreateBounded<(Central, long)>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        _scans = scans;
        _incoming = Channel.CreateBounded<(Peer, byte[])>(32);
        try
        {
            var access = await manager.RequestAccessAsync().WaitAsync(token);
            DeviceCommunicationDiagnostics.Info("Bluetooth", $"Bluetooth scanning access: {access}.");
            if (access != AccessState.Available)
                throw new InvalidOperationException($"Bluetooth scanning unavailable: {access}.");
            var hostAccess = await hosting.RequestAccess().WaitAsync(token);
            DeviceCommunicationDiagnostics.Info("Bluetooth", $"Bluetooth hosting access: {hostAccess}.");
            if (hostAccess != AccessState.Available)
                throw new InvalidOperationException($"Bluetooth peripheral role unavailable: {hostAccess}.");

            DeviceCommunicationDiagnostics.Info("Bluetooth", $"Registering GATT service {ServiceUuid}.");
            await hosting.AddService(ServiceUuid, true, service =>
            {
                _characteristic = service.AddCharacteristic(MessageUuid, builder => builder
                    .SetNotification(subscription =>
                    {
                        var key = "host:" + subscription.Peripheral.Uuid;
                        if (!subscription.IsSubscribing && _peers.TryGetValue(key, out var peer) &&
                            ReferenceEquals(peer.Host, subscription.Peripheral)) DisconnectPeer(peer);
                        return Task.CompletedTask;
                    })
                    .SetWrite(async request =>
                    {
                        // Use the host's connection ID. Shiny can supply different wrappers for a write and a subscription.
                        var key = "host:" + request.Peripheral.Uuid;
                        var central = _characteristic?.SubscribedCentrals.FirstOrDefault(x => x.Uuid == request.Peripheral.Uuid);
                        if (_peers.TryGetValue(key, out var peer) && central is not null && !ReferenceEquals(peer.Host, central))
                        {
                            DisconnectPeer(peer);
                            peer = null;
                        }
                        if (request.Offset != 0 || central is null || peer is null && _peers.Count >= MaximumPeers)
                        {
                            DeviceCommunicationDiagnostics.Debug("Bluetooth",
                                $"Rejected GATT write: offset={request.Offset}, subscribed={central is not null}, peers={_peers.Count}.");
                            if (request.IsReplyNeeded) request.Respond(GattState.Failure);
                            return;
                        }
                        peer ??= _peers.GetOrAdd(key,
                            _ => new Peer(key, null, central));
                        BleMessageFrameResult result;
                        byte[]? message;
                        lock (peer.Reassembler)
                            result = peer.Reassembler.Push(request.Data, out message);
                        var valid = result is BleMessageFrameResult.Partial or BleMessageFrameResult.Complete;
                        if (!valid)
                            DeviceCommunicationDiagnostics.Debug("Bluetooth", $"Rejected GATT frame: {result}, bytes={request.Data.Length}.");
                        if (request.IsReplyNeeded) request.Respond(valid ? GattState.Success : GattState.Failure);
                        if (result == BleMessageFrameResult.Complete)
                            await _incoming.Writer.WriteAsync((peer, message!), token);
                    }));
            }).WaitAsync(token);
            _workers = [ScanLoopAsync(token), ReceiveLoopAsync(token), RefreshLoopAsync(token)];
            DeviceCommunicationDiagnostics.Info("Bluetooth", "Starting Bluetooth advertising.");
            try
            {
                await hosting.StartAdvertising(new AdvertisementOptions(null, ServiceUuid)).WaitAsync(token);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is TimeoutException or BluetoothAdvertisingUnavailableException)
            {
                // An outgoing GATT connection is bidirectional even when local advertising is unavailable.
                DeviceCommunicationDiagnostics.Warning("Bluetooth",
                    $"Advertising unavailable ({error.GetType().Name}, HRESULT 0x{error.HResult:X8}); continuing with central discovery. Peers must advertise.");
            }
            _status = BluetoothDiscoveryStatus.Searching;
            DeviceCommunicationDiagnostics.Info("Bluetooth", "Starting Bluetooth scan.");
            _scan = manager.Scan(new ScanConfig(ServiceUuid)).Subscribe(
                scan =>
                {
                    if (!_peers.ContainsKey("client:" + scan.Peripheral.Uuid))
                        scans.Writer.TryWrite((scan.Peripheral, _time.GetTimestamp()));
                },
                error =>
                {
                    _status = BluetoothDiscoveryStatus.Unavailable;
                    DeviceCommunicationDiagnostics.Warning("Bluetooth",
                        $"Scan stopped ({error.GetType().Name}, HRESULT 0x{error.HResult:X8}).");
                });
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        var lifetime = _lifetime;
        if (lifetime is null) return;
        _lifetime = null;
        await lifetime.CancelAsync();
        _scan?.Dispose();
        _scan = null;
        try { hosting.StopAdvertising(); }
        catch (Exception error) { DeviceCommunicationDiagnostics.Warning("Bluetooth",
            $"Stop advertising failed ({error.GetType().Name}, HRESULT 0x{error.HResult:X8})."); }
        try { await Task.WhenAll(_workers); }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var peer in _peers.Values) RemovePeer(peer);
            _peers.Clear();
            hosting.RemoveService(ServiceUuid);
            _characteristic = null;
            _workers = [];
            _status = BluetoothDiscoveryStatus.Stopped;
            lifetime.Dispose();
        }
    }

    public async Task SendTextMessageAsync(string deviceId, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.IsEmpty || payload.Length > BluetoothTextMessageCodec.MaximumPacketBytes)
            throw new ArgumentOutOfRangeException(nameof(payload));
        if (_lifetime is null) throw new InvalidOperationException("Bluetooth is not running.");
        Peer? peer = null;
        foreach (var connected in _peers.Values)
        {
            if (!string.Equals(connected.DeviceId, deviceId, StringComparison.Ordinal)) continue;
            if (connected.Host is not { } host)
            {
                peer = connected;
                continue;
            }
            // An authenticated incoming connection already supports sending in both directions.
            if (_characteristic?.SubscribedCentrals.Any(central => ReferenceEquals(central, host)) != true) continue;
            peer = connected;
            break;
        }
        if (peer is null) throw new InvalidOperationException("Bluetooth peer is not connected.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await SendAsync(peer, new BluetoothGattMessage(Text, Guid.NewGuid(), Payload: payload.ToArray()), timeout.Token);
    }

    private async Task ScanLoopAsync(CancellationToken token)
    {
        var lastAttempts = new Dictionary<string, (long EndedAt, int Failures)>(StringComparer.Ordinal);
        await foreach (var (peripheral, seenAt) in _scans!.Reader.ReadAllAsync(token))
        {
            var now = _time.GetTimestamp();
            if (_time.GetElapsedTime(seenAt, now) > ScanCandidateLifetime) continue;
            var key = "client:" + peripheral.Uuid;
            // Windows can queue several results wrapping the same native device. CancelConnection releases it.
            // Require a fresh advertisement after the previous attempt's cooldown, never retry its queued wrappers.
            if (lastAttempts.TryGetValue(key, out var lastAttempt) && lastAttempt.Failures > 0 &&
                _time.GetElapsedTime(lastAttempt.EndedAt, seenAt) < ConnectionRetryDelays[lastAttempt.Failures - 1]) continue;
            if (_peers.ContainsKey(key) || _peers.Count >= MaximumPeers) continue;
            foreach (var attempt in lastAttempts.Where(attempt =>
                         _time.GetElapsedTime(attempt.Value.EndedAt, now) >= RetryHistoryLifetime).ToArray())
                lastAttempts.Remove(attempt.Key);
            var peer = new Peer(key, peripheral, null);
            if (!_peers.TryAdd(key, peer)) continue;
            var stage = "connect";
            var setupOutcome = new TaskCompletionSource<Exception?>();
            try
            {
                await peripheral.ConnectAsync(new ConnectionConfig(false), token, TimeSpan.FromSeconds(10));
                if (peripheral.CanRequestMtu())
                {
                    // At the default MTU, even a short signed chat packet takes over a hundred acknowledged writes.
                    // Negotiate before subscribing so the MTU exchange cannot race our first GATT write.
                    stage = "negotiate MTU";
                    // Shiny may reuse a peripheral across connections, including its previous MTU.
                    peer.NegotiatedPayloadSize = BleMessageFraming.MinimumPayload;
                    try
                    {
                        var payloadSize = await peripheral.TryRequestMtuAsync(PreferredAttMtu, cancelToken: token);
                        peer.NegotiatedPayloadSize = payloadSize;
                        DeviceCommunicationDiagnostics.Debug("Bluetooth", $"GATT negotiated payload size: {payloadSize} bytes.");
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && error is TimeoutException or BleException)
                    {
                        DeviceCommunicationDiagnostics.Debug("Bluetooth",
                            $"GATT MTU negotiation failed ({error.GetType().Name}); using default payload size: {BleMessageFraming.MinimumPayload} bytes.");
                    }
                }
                if (openGattWriter is not null)
                {
                    stage = "open GATT writer";
                    using var writerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    writerTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var writer = await openGattWriter(peripheral, writerTimeout.Token);
                    peer.Writer = writer;
                    if (!_peers.TryGetValue(key, out var active) || !ReferenceEquals(peer, active))
                    {
                        Interlocked.Exchange(ref peer.Writer, null)?.Dispose();
                        throw new IOException("Bluetooth connection closed while opening its GATT writer.");
                    }
                    DeviceCommunicationDiagnostics.Debug("Bluetooth",
                        $"GATT writer ready on {key}, payload size: {writer.PayloadSize} bytes.");
                }
                // Install disconnect handling before notification callbacks can close this peer.
                peer.Status.Disposable = peripheral.WhenStatusChanged().Where(state => state == ConnectionState.Disconnected)
                    .Subscribe(_ => DisconnectPeer(peer));
                if (!_peers.TryGetValue(key, out var connected) || !ReferenceEquals(peer, connected))
                    throw new IOException("Bluetooth connection closed before notification setup.");
                stage = "subscribe";
                var subscription = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (peripheral.WhenCharacteristicSubscriptionChanged(ServiceUuid, MessageUuid)
                    .Where(info => info.IsNotifying).FirstAsync().Subscribe(
                        _ => subscription.TrySetResult(null), error => subscription.TrySetResult(error)))
                {
                    peer.Notifications.Disposable = peripheral.NotifyCharacteristicMessages(ServiceUuid, MessageUuid,
                            maxMessageBytes: MaximumWireBytes)
                        .Subscribe(bytes =>
                        {
                            if (!_incoming!.Writer.TryWrite((peer, bytes))) DisconnectPeer(peer);
                        }, error =>
                        {
                            // During setup the scan loop reports the error, even if readiness was already signaled.
                            if (setupOutcome.TrySetResult(error)) subscription.TrySetResult(error);
                            else if (setupOutcome.Task.Result is null)
                                DeviceCommunicationDiagnostics.Debug("Bluetooth",
                                    $"Notification stream failed on {key} ({error.GetType().Name}, HRESULT 0x{error.HResult:X8}): {error.Message}");
                            DisconnectPeer(peer);
                        });
                    if (await subscription.Task.WaitAsync(TimeSpan.FromSeconds(5), _time, token) is { } error)
                        ExceptionDispatchInfo.Throw(error);
                }
                if (!_peers.TryGetValue(key, out connected) || !ReferenceEquals(peer, connected))
                    throw new IOException("Bluetooth connection closed during notification setup.");
                stage = "send hello";
                await SendHelloAsync(peer, Hello, token);
                if (!setupOutcome.TrySetResult(null) && setupOutcome.Task.Result is { } notificationError)
                    ExceptionDispatchInfo.Throw(notificationError);
                peer.InitialHelloSent = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                setupOutcome.TrySetResult(error);
                error = setupOutcome.Task.Result ?? error;
                DisconnectPeer(peer);
                if (!(stage == "connect" && error is BleException { InnerException: OperationCanceledException }))
                    DeviceCommunicationDiagnostics.Debug("Bluetooth",
                        $"GATT {stage} failed on {key} ({error.GetType().Name}, HRESULT 0x{error.HResult:X8}): {error.Message}" +
                        (error is BleOperationException operation ? $" (GATT status 0x{operation.GattStatusCode:X2})" : string.Empty));
            }
            finally
            {
                var failures = peer.InitialHelloSent ? 0 : Math.Min(
                    lastAttempts.GetValueOrDefault(key).Failures + 1, ConnectionRetryDelays.Length);
                lastAttempts[key] = (_time.GetTimestamp(), failures);
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        await foreach (var (peer, bytes) in _incoming!.Reader.ReadAllAsync(token))
        {
            if (!_peers.TryGetValue(peer.Key, out var active) || !ReferenceEquals(peer, active)) continue;
            var operation = "decode";
            try
            {
                if (bytes.Length > MaximumWireBytes) continue;
                var message = JsonSerializer.Deserialize(bytes, BluetoothGattJsonContext.Default.BluetoothGattMessage);
                if (message is null) continue;
                switch (message.Kind)
                {
                    case Hello:
                    case HelloReply:
                        if (message.Announcement is not { } announcement ||
                            peer.Host is not null && _characteristic?.SubscribedCentrals.Any(x => ReferenceEquals(x, peer.Host)) != true ||
                            peer.DeviceId is not null && !string.Equals(peer.DeviceId, announcement.PublicKey, StringComparison.Ordinal)) continue;
                        if (message.Kind == Hello)
                        {
                            operation = "reply to hello";
                            try { await SendHelloAsync(peer, HelloReply, token); }
                            catch
                            {
                                DisconnectPeer(peer);
                                throw;
                            }
                        }
                        if (!_onPeer!(announcement)) continue;
                        peer.DeviceId = announcement.PublicKey;
                        peer.LastSeenUtc = DateTime.UtcNow;
                        break;
                    case Text:
                        if (peer.DeviceId is null || message.Payload is not { Length: > 0 and <= BluetoothTextMessageCodec.MaximumPacketBytes } ||
                            !BluetoothTextMessageCodec.TryGetSenderPublicKey(message.Payload, out var sender) ||
                            !string.Equals(sender, peer.DeviceId, StringComparison.Ordinal))
                        {
                            DeviceCommunicationDiagnostics.Debug("Bluetooth",
                                $"Rejected text frame {message.RequestId:N}: no matching authenticated GATT peer.");
                            continue;
                        }
                        operation = "receive text or receipt";
                        DeviceCommunicationDiagnostics.Debug("Bluetooth",
                            $"Received text frame {message.RequestId:N} on {(peer.Client is null ? "host" : "client")} connection.");
                        var receipt = await _onText!(message.Payload, token);
                        if (receipt is not null)
                        {
                            operation = "send receipt";
                            await SendAsync(peer, new BluetoothGattMessage(Text, Guid.NewGuid(), Payload: receipt), token);
                        }
                        break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                DeviceCommunicationDiagnostics.Debug("Bluetooth",
                    $"Bluetooth {operation} failed on the {(peer.Client is null ? "host" : "client")} connection " +
                    $"({error.GetType().Name}, HRESULT 0x{error.HResult:X8})." +
                    (operation is "reply to hello" or "send receipt" ? $" {error.Message}" : string.Empty));
            }
        }
    }

    private async Task RefreshLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(8));
        while (await timer.WaitForNextTickAsync(token))
        {
            await Task.WhenAll(_peers.Values.Select(peer => RefreshPeerAsync(peer, token)));
        }
    }

    private async Task RefreshPeerAsync(Peer peer, CancellationToken token)
    {
        if (DateTime.UtcNow - peer.LastSeenUtc > TimeSpan.FromSeconds(30))
        {
            DisconnectPeer(peer);
            return;
        }
        // Only the initiator refreshes the connection. The host responds on that same link.
        if (peer.Client is null || !peer.InitialHelloSent) return;
        try { await SendHelloAsync(peer, Hello, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { DisconnectPeer(peer); }
    }

    private Task SendHelloAsync(Peer peer, int kind, CancellationToken token)
    {
        var announcement = _getAnnouncement!();
        return announcement is null ? Task.CompletedTask
            : SendAsync(peer, new BluetoothGattMessage(kind, Guid.Empty, announcement), token);
    }

    private async Task SendAsync(Peer peer, BluetoothGattMessage message, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, BluetoothGattJsonContext.Default.BluetoothGattMessage);
        if (bytes.Length > MaximumWireBytes) throw new InvalidOperationException("Bluetooth message exceeds wire limit.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        token = timeout.Token;
        var sendGate = peer.Client is null ? _hostSendGate : peer.SendGate;
        var sentFragments = 0;
        IBluetoothGattWriter? writer = null;
        await sendGate.WaitAsync(token);
        try
        {
            if (!_peers.TryGetValue(peer.Key, out var active) || !ReferenceEquals(peer, active))
                throw new IOException("Bluetooth connection is closed.");
            if (peer.Client is { } client)
            {
                writer = peer.Writer;
                if (openGattWriter is not null && writer is null)
                    throw new IOException("Bluetooth connection has no active GATT writer.");
                var payloadSize = writer?.PayloadSize ?? peer.NegotiatedPayloadSize ?? client.Mtu;
                foreach (var fragment in BleMessageFraming.Encode(bytes, Math.Min(payloadSize, MaximumAttributeBytes)))
                {
                    if (writer is null)
                        await client.WriteCharacteristicAsync(ServiceUuid, MessageUuid, fragment, true, token);
                    else
                        await writer.WriteAsync(fragment, token);
                    sentFragments++;
                }
            }
            else if (_characteristic is { } characteristic && peer.Host is { } host &&
                     characteristic.SubscribedCentrals.Any(central => ReferenceEquals(central, host)))
            {
                foreach (var fragment in BleMessageFraming.Encode(bytes, Math.Min(host.Mtu, MaximumAttributeBytes)))
                {
                    token.ThrowIfCancellationRequested();
                    await characteristic.Notify(fragment, token, host);
                    sentFragments++;
                }
            }
            else throw new IOException("Bluetooth connection is closed.");
            if (message.Kind == Hello && !peer.FirstHelloLogged)
            {
                peer.FirstHelloLogged = true;
                DeviceCommunicationDiagnostics.Debug("Bluetooth",
                    $"Sent GATT hello kind={message.Kind} on {peer.Key}, bytes={bytes.Length}, fragments={sentFragments}.");
            }
            else if (message.Kind == HelloReply && !peer.FirstHelloReplyLogged)
            {
                peer.FirstHelloReplyLogged = true;
                DeviceCommunicationDiagnostics.Debug("Bluetooth",
                    $"Sent GATT hello kind={message.Kind} on {peer.Key}, bytes={bytes.Length}, fragments={sentFragments}.");
            }
            if (message.Kind == Text)
                DeviceCommunicationDiagnostics.Debug("Bluetooth",
                    $"Sent text frame {message.RequestId:N} on {(peer.Client is null ? "host" : "client")} connection, bytes={bytes.Length}.");
        }
        catch (Exception error)
        {
            DeviceCommunicationDiagnostics.Debug("Bluetooth",
                $"GATT send kind={message.Kind} failed on {peer.Key} after {sentFragments} fragments, bytes={bytes.Length} " +
                $"({error.GetType().Name}, HRESULT 0x{error.HResult:X8}).");
            if (writer is not null)
            {
                // A failed write may leave a partially reassembled message on the remote peer.
                try { DisconnectPeer(peer); }
                catch (Exception cleanupError)
                {
                    DeviceCommunicationDiagnostics.Debug("Bluetooth", $"Failed to close GATT connection {peer.Key}: {cleanupError.Message}");
                }
            }
            throw;
        }
        finally { sendGate.Release(); }
    }

    private void DisconnectPeer(Peer peer)
    {
        if (_peers.TryRemove(new KeyValuePair<string, Peer>(peer.Key, peer))) RemovePeer(peer);
    }

    private void RemovePeer(Peer peer)
    {
        peer.Status.Dispose();
        peer.Notifications.Dispose();
        try { Interlocked.Exchange(ref peer.Writer, null)?.Dispose(); }
        finally { peer.Client?.CancelConnection(); }
    }

    private sealed class Peer(string key, Central? client, HostedCentral? host)
    {
        public string Key { get; } = key;
        public Central? Client { get; } = client;
        public HostedCentral? Host { get; } = host;
        public IBluetoothGattWriter? Writer;
        public int? NegotiatedPayloadSize { get; set; }
        public volatile bool InitialHelloSent;
        public bool FirstHelloLogged { get; set; }
        public bool FirstHelloReplyLogged { get; set; }
        public string? DeviceId { get; set; }
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public BleMessageReassembler Reassembler { get; } = new(MaximumWireBytes);
        public SemaphoreSlim SendGate { get; } = new(1, 1);
        // Removal can run before a synchronous Subscribe call has returned its disposable.
        public SingleAssignmentDisposable Notifications { get; } = new();
        public SingleAssignmentDisposable Status { get; } = new();
    }
}
