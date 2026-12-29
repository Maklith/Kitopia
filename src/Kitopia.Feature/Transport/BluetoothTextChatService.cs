using System.Collections.Concurrent;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Identity;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Security;

namespace Kitopia.Feature.DeviceCommunication.Transport;

public sealed class BluetoothTextChatService : IBluetoothTextChatService
{
    private const string LogCategory = "BluetoothTextChat";
    private static readonly TimeSpan ReplayLifetime = TimeSpan.FromMinutes(10);
    private const int MaximumRememberedMessages = 2048;

    private readonly Func<IBluetoothNearbyTransport> _resolveTransport;
    private IBluetoothNearbyTransport? _transport;
    private readonly DeviceDiscoveryService _discoveryService;
    private readonly IDeviceIdentityStore _identityStore;
    private readonly IIncomingMessageSink _incomingMessageSink;
    private readonly IDeviceCommunicationSettings? _settings;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _replaySync = new();
    // A null timestamp reserves the ID until the pending publish succeeds or fails.
    private readonly Dictionary<(string SenderId, Guid MessageId), DateTimeOffset?> _receivedMessages = [];
    private readonly ConcurrentDictionary<Guid, (string DeviceId, TaskCompletionSource Completion)> _pending = new();
    private CancellationTokenSource? _lifetime;
    private CancellationToken _lifetimeToken = new(true);
    private bool _active;
    private bool _enabled;
    private BluetoothDiscoveryStatus _status = BluetoothDiscoveryStatus.Stopped;

    public bool IsEnabled => _enabled;
    public BluetoothDiscoveryStatus Status => !_enabled ? BluetoothDiscoveryStatus.Disabled
        : _transport?.Status ?? _status;

    public BluetoothTextChatService(
        IBluetoothNearbyTransport transport,
        DeviceDiscoveryService discoveryService,
        IDeviceIdentityStore identityStore,
        IIncomingMessageSink incomingMessageSink,
        IDeviceCommunicationSettings? settings = null)
        : this(() => transport, discoveryService, identityStore, incomingMessageSink, settings) { }

    public BluetoothTextChatService(
        Func<IBluetoothNearbyTransport> resolveTransport,
        DeviceDiscoveryService discoveryService,
        IDeviceIdentityStore identityStore,
        IIncomingMessageSink incomingMessageSink,
        IDeviceCommunicationSettings? settings = null)
    {
        _resolveTransport = resolveTransport;
        _discoveryService = discoveryService;
        _identityStore = identityStore;
        _incomingMessageSink = incomingMessageSink;
        _settings = settings;
        _enabled = settings is null;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Desktop configuration is loaded after the service graph is constructed.
            _enabled = _settings?.EnableBluetoothNearbyDiscovery ?? _enabled;
            _active = true;
            if (_enabled) await StartCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _settings?.SetBluetoothNearbyDiscoveryEnabled(enabled);
            _enabled = enabled;
            if (!enabled) await StopCoreAsync().ConfigureAwait(false);
            else if (_active) await StartCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (_transport is not null) return;
        _status = BluetoothDiscoveryStatus.Starting;
        IBluetoothNearbyTransport? transport = null;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _lifetimeToken = _lifetime.Token;
        try
        {
            transport = _resolveTransport();
            await transport.StartAsync(
                GetLocalAnnouncement,
                _discoveryService.UpsertBluetoothDevice,
                HandleTextMessageAsync,
                _lifetime.Token).ConfigureAwait(false);
            _transport = transport;
        }
        catch
        {
            _status = BluetoothDiscoveryStatus.Unavailable;
            try
            {
                if (transport is not null) await transport.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                _discoveryService.ClearBluetoothDevices();
                _lifetime.Dispose();
                _lifetime = null;
            }
            throw;
        }
        DeviceCommunicationDiagnostics.Info(LogCategory, "Bluetooth nearby chat started.");
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _active = false;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (_transport is not { } transport)
        {
            _status = BluetoothDiscoveryStatus.Stopped;
            return;
        }
        await _lifetime!.CancelAsync().ConfigureAwait(false);
        try
        {
            await transport.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _discoveryService.ClearBluetoothDevices();
            _transport = null;
            _status = BluetoothDiscoveryStatus.Stopped;
            _lifetime.Dispose();
            _lifetime = null;
        }
        DeviceCommunicationDiagnostics.Info(LogCategory, "Bluetooth nearby chat stopped.");
    }

    public async Task SendTextAsync(
        string deviceId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (_transport is not { } transport)
        {
            throw new InvalidOperationException("Bluetooth nearby chat is not running.");
        }

        var device = _discoveryService.Devices.FirstOrDefault(item =>
            string.Equals(item.Id, deviceId, StringComparison.Ordinal));
        if (device is null || !device.HasBluetooth)
        {
            throw new InvalidOperationException("Target device is not currently available over Bluetooth.");
        }

        if (!_identityStore.TryGetIdentity(out var identity))
        {
            throw new InvalidOperationException("Local device identity is not initialized.");
        }

        if (_pending.Count >= 32) throw new InvalidOperationException("Too many Bluetooth messages awaiting delivery.");
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetimeToken = _lifetimeToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        _pending[id] = (device.Id, completion);
        try
        {
            var payload = BluetoothTextMessageCodec.Encrypt(text, identity, device.Id, messageId: id);
            await transport.SendTextMessageAsync(device.Id, payload, timeout.Token).ConfigureAwait(false);
            await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !lifetimeToken.IsCancellationRequested)
        {
            throw new TimeoutException("Bluetooth recipient did not acknowledge the message.");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private DiscoveryInfo? GetLocalAnnouncement()
    {
        return _discoveryService.TryCreateLocalAnnouncement(out var announcement)
            ? announcement
            : null;
    }

    private async ValueTask<byte[]?> HandleTextMessageAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        if (!BluetoothTextMessageCodec.TryGetSenderPublicKey(payload.Span, out var senderPublicKey) ||
            !_identityStore.TryGetIdentity(out var localIdentity))
        {
            return null;
        }

        var device = _discoveryService.Devices.FirstOrDefault(item =>
            item.HasBluetooth && string.Equals(item.Id, senderPublicKey, StringComparison.Ordinal));
        if (device is null ||
            !BluetoothTextMessageCodec.TryDecrypt(
                payload.Span,
                localIdentity,
                device.Id,
                out var text,
                out var messageId,
                out var receiptFor))
        {
            DeviceCommunicationDiagnostics.Debug(LogCategory, "Rejected an unauthenticated Bluetooth chat message.");
            return null;
        }

        if (receiptFor != Guid.Empty)
        {
            if (_pending.TryGetValue(receiptFor, out var pending) &&
                string.Equals(pending.DeviceId, device.Id, StringComparison.Ordinal))
                pending.Completion.TrySetResult();
            return null;
        }

        var key = (device.Id, messageId);
        if (!TryReserveMessage(key, DateTimeOffset.UtcNow))
        {
            DeviceCommunicationDiagnostics.Debug(LogCategory, "Ignored a repeated Bluetooth chat message.");
            return null;
        }

        try
        {
            await _incomingMessageSink.PublishAsync(
                new TextChatMessage(device.Id, text),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_replaySync) _receivedMessages.Remove(key);
            throw;
        }

        lock (_replaySync) _receivedMessages[key] = DateTimeOffset.UtcNow;
        return BluetoothTextMessageCodec.Encrypt("receipt", localIdentity, device.Id, receiptFor: messageId);
    }

    private bool TryReserveMessage((string SenderId, Guid MessageId) key, DateTimeOffset now)
    {
        lock (_replaySync)
        {
            foreach (var (id, publishedAt) in _receivedMessages)
            {
                if (publishedAt is { } completed && now - completed > ReplayLifetime)
                    _receivedMessages.Remove(id);
            }

            return _receivedMessages.Count < MaximumRememberedMessages && _receivedMessages.TryAdd(key, null);
        }
    }
}
