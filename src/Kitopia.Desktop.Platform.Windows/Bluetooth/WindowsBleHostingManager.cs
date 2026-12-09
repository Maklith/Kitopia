using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Hosting;
using Windows.ApplicationModel;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Security.Authorization.AppCapabilityAccess;
using Windows.Storage.Streams;
using IPeripheral = Shiny.BluetoothLE.Hosting.IPeripheral;

namespace Kitopia.Desktop.Platform.Windows.Bluetooth;

/// <summary>
/// Hosts Shiny 6.6 GATT services using connectable WinRT service-provider advertising.
/// Register this instead of Shiny's Windows IBleHostingManager implementation.
/// </summary>
public sealed class WindowsBleHostingManager : IBleHostingManager, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Service> _services = new();
    private readonly ILogger _logger;
    private BluetoothAdapter? _adapter;
    private Radio? _radio;
    private AccessState _access = AccessState.Unknown;
    private bool _advertisingRequested;
    private long _advertisingGeneration;
    private bool _disposed;

    public WindowsBleHostingManager(ILogger<WindowsBleHostingManager>? logger = null)
    {
        _logger = logger ?? NullLogger<WindowsBleHostingManager>.Instance;
    }

    public AccessState AdvertisingAccessStatus => CurrentAccess;
    public AccessState GattAccessStatus => CurrentAccess;

    private AccessState CurrentAccess
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _access == AccessState.Available && _radio?.State != RadioState.On
                    ? AccessState.Disabled
                    : _access;
            }
        }
    }

    public bool IsAdvertising
    {
        get
        {
            lock (_gate)
                return _services.Count > 0 && _services.Values.All(x => x.IsAdvertising);
        }
    }

    public IReadOnlyList<IGattService> Services
    {
        get
        {
            lock (_gate)
                return _services.Values.Cast<IGattService>().ToArray();
        }
    }

    /// <remarks>Call from the UI thread when Windows may need to display a permission prompt.</remarks>
    public async Task<AccessState> RequestAccess(bool advertise = true, bool connect = true)
    {
        if (!advertise && !connect)
            throw new ArgumentException("At least one BLE hosting operation must be requested.");

        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);

        var access = AccessState.Available;
        BluetoothAdapter? adapter = null;
        Radio? radio = null;
        try
        {
            // Full-trust unpackaged apps have no package capabilities to declare.
            var packaged = true;
            try { _ = Package.Current.Id; }
            catch (InvalidOperationException) { packaged = false; }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80073D54))
            { packaged = false; }

            if (packaged)
            {
                access = (await AppCapability.Create("bluetooth").RequestAccessAsync()) switch
                {
                    AppCapabilityAccessStatus.Allowed => AccessState.Available,
                    AppCapabilityAccessStatus.NotDeclaredByApp => AccessState.NotSetup,
                    AppCapabilityAccessStatus.DeniedByUser => AccessState.Denied,
                    AppCapabilityAccessStatus.DeniedBySystem => AccessState.Restricted,
                    _ => AccessState.Unknown
                };
            }

            if (access == AccessState.Available)
            {
                adapter = await BluetoothAdapter.GetDefaultAsync();
                if (adapter == null || !adapter.IsLowEnergySupported ||
                    !adapter.IsCentralRoleSupported || !adapter.IsPeripheralRoleSupported)
                {
                    access = AccessState.NotSupported;
                }
                else
                {
                    radio = await adapter.GetRadioAsync();
                    if (radio == null || radio.State != RadioState.On)
                        access = AccessState.Disabled;
                }
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Windows denied Bluetooth hosting access");
            access = AccessState.Denied;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _adapter = adapter;
            _radio = radio;
            _access = access;
        }
        return access;
    }

    public async Task<IGattService> AddService(string uuid, bool primary, Action<IGattServiceBuilder> serviceBuilder)
    {
        ArgumentNullException.ThrowIfNull(serviceBuilder);
        var id = Guid.Parse(uuid);
        if (!primary)
            throw new NotSupportedException("WinRT GattServiceProvider only creates primary services.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_advertisingRequested)
                throw new InvalidOperationException("Stop advertising before adding services.");
            if (_services.ContainsKey(id))
                throw new ArgumentException("The GATT service is already registered.", nameof(uuid));
        }

        var service = new Service(id, _logger);
        try
        {
            serviceBuilder(service);
            await service.Build();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_advertisingRequested)
                    throw new InvalidOperationException("Advertising started while the service was being built.");
                _services.Add(id, service);
            }
            return service;
        }
        catch
        {
            service.Dispose();
            throw;
        }
    }

    public async Task StartAdvertising(AdvertisementOptions? options = null)
    {
        options ??= new AdvertisementOptions();
        // Service-provider advertisements are composed by Windows, not a raw advertisement publisher.
        if (!options.IsConnectable || options.IncludeTxPower || options.ManufacturerData != null ||
            options.ServiceData.Count != 0)
            throw new NotSupportedException("Only connectable GATT service advertising is supported.");
        if (!string.IsNullOrEmpty(options.LocalName))
            throw new NotSupportedException("WinRT GATT service advertising uses the system Bluetooth name, not a custom local name.");

        var access = await RequestAccess();
        if (access != AccessState.Available)
            throw new InvalidOperationException($"Bluetooth hosting is unavailable: {access}.");

        Task[] starts;
        long generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_advertisingRequested)
                throw new InvalidOperationException("Advertising is already starting or running.");
            if (_services.Count == 0)
                throw new InvalidOperationException("Add a GATT service before advertising.");
            if (options.ServiceUuids.Any(x => !_services.ContainsKey(Guid.Parse(x))))
                throw new ArgumentException("Every advertised UUID must identify a hosted service.", nameof(options));

            _advertisingRequested = true;
            generation = ++_advertisingGeneration;
            starts = _services.Values.Select(x => x.StartAdvertising()).ToArray();
        }
        try
        {
            // The Windows stack can recover from a transient Aborted/Success after more than 15 seconds.
            await Task.WhenAll(starts).WaitAsync(TimeSpan.FromSeconds(30));
            DeviceCommunicationDiagnostics.Info("Bluetooth", "Windows GATT advertising reached a started state.");
        }
        catch
        {
            lock (_gate)
            {
                if (generation == _advertisingGeneration)
                    StopAdvertisingCore();
            }
            throw;
        }
    }

    public void StopAdvertising()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopAdvertisingCore();
        }
    }

    private void StopAdvertisingCore()
    {
        ++_advertisingGeneration;
        _advertisingRequested = false;
        foreach (var service in _services.Values)
            service.StopAdvertising();
    }

    public void RemoveService(string serviceUuid)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_services.Remove(Guid.Parse(serviceUuid), out var service))
                service.Dispose();
            if (_services.Count == 0)
                StopAdvertisingCore();
        }
    }

    public void ClearServices()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopAdvertisingCore();
            foreach (var service in _services.Values)
                service.Dispose();
            _services.Clear();
        }
    }

    public Task<L2CapInstance> OpenL2Cap(bool secure, Action<L2CapChannel> onOpen)
        => throw new NotSupportedException("WinRT does not expose BLE L2CAP hosting.");

    public Task AdvertiseBeacon(Guid uuid, ushort major, ushort minor, sbyte? txpower = null)
        => throw new NotSupportedException("This GATT service adapter does not publish iBeacon advertisements.");

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            StopAdvertisingCore();
            foreach (var service in _services.Values)
                service.Dispose();
            _services.Clear();
            _adapter = null;
            _radio = null;
        }
    }

    internal static void ApplyAdvertisingStatus(
        TaskCompletionSource? start,
        string serviceUuid,
        GattServiceProviderAdvertisementStatus status,
        BluetoothError error)
    {
        switch (status)
        {
            case GattServiceProviderAdvertisementStatus.Started:
            case GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData:
                start?.TrySetResult();
                break;
            case GattServiceProviderAdvertisementStatus.Aborted when error == BluetoothError.Success:
                // Windows can report Aborted/Success before Started; keep the bounded startup wait active.
                break;
            case GattServiceProviderAdvertisementStatus.Aborted when error == BluetoothError.ResourceInUse:
                start?.TrySetException(new BluetoothAdvertisingUnavailableException(
                    $"GATT advertising unavailable for {serviceUuid}: {error}."));
                break;
            case GattServiceProviderAdvertisementStatus.Aborted:
                start?.TrySetException(new InvalidOperationException(
                    $"GATT advertising aborted for {serviceUuid}: {error}."));
                break;
            case GattServiceProviderAdvertisementStatus.Stopped:
                start?.TrySetCanceled();
                break;
        }
    }

    private sealed class Service(Guid id, ILogger logger) : IGattService, IGattServiceBuilder, IDisposable
    {
        private readonly List<Characteristic> _characteristics = new();
        private GattServiceProvider? _provider;
        private TaskCompletionSource? _start;
        private bool _built;
        private bool _disposed;

        public string Uuid => id.ToString();
        public bool Primary => true;
        public IReadOnlyList<IGattCharacteristic> Characteristics => _characteristics.Cast<IGattCharacteristic>().ToArray();
        public bool IsAdvertising => _provider?.AdvertisementStatus is GattServiceProviderAdvertisementStatus.Started
            or GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData;

        public IGattCharacteristic AddCharacteristic(string uuid, Action<IGattCharacteristicBuilder> characteristicBuilder)
        {
            ArgumentNullException.ThrowIfNull(characteristicBuilder);
            if (_built || _disposed)
                throw new InvalidOperationException("The service builder is no longer active.");
            var characteristicId = Guid.Parse(uuid);
            if (_characteristics.Any(x => Guid.Parse(x.Uuid) == characteristicId))
                throw new ArgumentException("The characteristic is already registered.", nameof(uuid));
            var characteristic = new Characteristic(characteristicId, logger);
            characteristicBuilder(characteristic);
            _characteristics.Add(characteristic);
            return characteristic;
        }

        public async Task Build()
        {
            _built = true;
            var result = await GattServiceProvider.CreateAsync(id);
            if (result.Error != BluetoothError.Success || result.ServiceProvider == null)
                throw new InvalidOperationException($"Cannot create GATT service {Uuid}: {result.Error}.");
            _provider = result.ServiceProvider;
            _provider.AdvertisementStatusChanged += OnAdvertisementStatusChanged;
            foreach (var characteristic in _characteristics)
                await characteristic.Build(_provider);
        }

        public Task StartAdvertising()
        {
            _start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _provider!.StartAdvertising(new GattServiceProviderAdvertisingParameters
                {
                    IsConnectable = true,
                    IsDiscoverable = true
                });
                if (IsAdvertising)
                    _start.TrySetResult();
            }
            catch (Exception ex) { _start.TrySetException(ex); }
            return _start.Task;
        }

        private void OnAdvertisementStatusChanged(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs args)
        {
            if (args.Status == GattServiceProviderAdvertisementStatus.Aborted)
            {
                DeviceCommunicationDiagnostics.Warning("Bluetooth", $"GATT advertising aborted ({args.Error}).");
                logger.LogWarning("GATT advertising aborted for {ServiceUuid}: {Error}", Uuid, args.Error);
            }

            WindowsBleHostingManager.ApplyAdvertisingStatus(_start, Uuid, args.Status, args.Error);
        }

        public void StopAdvertising()
        {
            var stopRequested = IsAdvertising || _start is { Task.IsCompleted: false };
            _start?.TrySetCanceled();
            if (!stopRequested) return;
            try { _provider?.StopAdvertising(); }
            catch (InvalidOperationException error) when (error.HResult == unchecked((int)0x8000000E))
            {
                // WinRT can reject StopAdvertising as already inactive before its status property catches up.
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            StopAdvertising();
            if (_provider != null)
                _provider.AdvertisementStatusChanged -= OnAdvertisementStatusChanged;
            foreach (var characteristic in _characteristics)
                characteristic.Dispose();
            _provider = null;
        }
    }

    private sealed class Characteristic(Guid id, ILogger logger) : IGattCharacteristic, IGattCharacteristicBuilder, IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<GattSession, Central> _centrals = new();
        private GattLocalCharacteristic? _native;
        private GattCharacteristicProperties _properties;
        private GattProtectionLevel _readProtection = GattProtectionLevel.Plain;
        private GattProtectionLevel _writeProtection = GattProtectionLevel.Plain;
        private Func<ReadRequest, Task<GattResult>>? _onRead;
        private Func<WriteRequest, Task>? _onWrite;
        private Func<CharacteristicSubscription, Task>? _onSubscribe;
        private bool _built;
        private bool _disposed;

        public string Uuid => id.ToString();
        public CharacteristicProperties Properties => (CharacteristicProperties)(int)_properties;
        public IReadOnlyList<IPeripheral> SubscribedCentrals
        {
            get
            {
                lock (_gate)
                    return _centrals.Values.Where(x => x.Subscriber is not null).Cast<IPeripheral>().ToArray();
            }
        }

        private void CheckBuilder()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_built)
                throw new InvalidOperationException("The characteristic builder is no longer active.");
        }

        public IGattCharacteristicBuilder SetRead(Func<ReadRequest, Task<GattResult>> request, bool encrypted = false)
        {
            CheckBuilder();
            ArgumentNullException.ThrowIfNull(request);
            _onRead = request;
            _properties |= GattCharacteristicProperties.Read;
            _readProtection = encrypted ? GattProtectionLevel.EncryptionRequired : GattProtectionLevel.Plain;
            return this;
        }

        public IGattCharacteristicBuilder SetWrite(Func<WriteRequest, Task> request, WriteOptions options = WriteOptions.Write)
        {
            CheckBuilder();
            ArgumentNullException.ThrowIfNull(request);
            // Shiny 6.6 assigns 0,1,2,3 to these [Flags] values. HasFlag(Write) is always true.
            var properties = options switch
            {
                WriteOptions.Write => GattCharacteristicProperties.Write,
                WriteOptions.WriteWithoutResponse => GattCharacteristicProperties.WriteWithoutResponse,
                WriteOptions.EncryptionRequired => GattCharacteristicProperties.Write,
                _ => throw new NotSupportedException("Signed writes and ambiguous Shiny 6.6 write-option combinations are unsupported.")
            };
            _onWrite = request;
            _properties &= ~(GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse);
            _properties |= properties;
            _writeProtection = options == WriteOptions.EncryptionRequired
                ? GattProtectionLevel.EncryptionRequired : GattProtectionLevel.Plain;
            return this;
        }

        public IGattCharacteristicBuilder SetNotification(Func<CharacteristicSubscription, Task>? onSubscribe = null,
            NotificationOptions options = NotificationOptions.Notify)
        {
            CheckBuilder();
            _properties &= ~(GattCharacteristicProperties.Notify | GattCharacteristicProperties.Indicate);
            _properties |= options switch
            {
                NotificationOptions.Notify => GattCharacteristicProperties.Notify,
                NotificationOptions.Indicate => GattCharacteristicProperties.Indicate,
                _ => throw new NotSupportedException("WinRT cannot express encrypted notifications with Shiny 6.6 notification options.")
            };
            _onSubscribe = onSubscribe;
            return this;
        }

        public async Task Build(GattServiceProvider provider)
        {
            _built = true;
            var result = await provider.Service.CreateCharacteristicAsync(id, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = _properties,
                ReadProtectionLevel = _readProtection,
                WriteProtectionLevel = _writeProtection
            });
            if (result.Error != BluetoothError.Success || result.Characteristic == null)
                throw new InvalidOperationException($"Cannot create GATT characteristic {Uuid}: {result.Error}.");
            _native = result.Characteristic;
            if (_onRead != null) _native.ReadRequested += OnReadRequested;
            if (_onWrite != null) _native.WriteRequested += OnWriteRequested;
            _native.SubscribedClientsChanged += OnSubscribedClientsChanged;
        }

        private Central? FindRequestCentral(GattSession session)
        {
            lock (_gate)
            {
                if (_disposed || session.SessionStatus == GattSessionStatus.Closed) return null;
                if (_centrals.TryGetValue(session, out var exact)) return exact;

                // WinRT can report different native sessions for requests and subscriptions on one link.
                // Capture the sole active subscription for this device before awaiting the request.
                var deviceId = session.DeviceId.Id;
                Central? match = null;
                foreach (var central in _centrals.Values)
                {
                    if (central.Session.SessionStatus == GattSessionStatus.Closed ||
                        !string.Equals(central.Session.DeviceId.Id, deviceId, StringComparison.Ordinal)) continue;
                    if (match is not null) return null;
                    match = central;
                }
                return match;
            }
        }

        private async void OnSessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
        {
            if (args.Status != GattSessionStatus.Closed)
                return;
            try
            {
                Central? removed = null;
                lock (_gate)
                {
                    if (_centrals.Remove(sender, out var central))
                    {
                        central.Session.SessionStatusChanged -= OnSessionStatusChanged;
                        if (central.Subscriber is not null) removed = central;
                    }
                }
                if (removed != null && _onSubscribe != null)
                    await _onSubscribe(new CharacteristicSubscription(this, removed, false));
            }
            catch (Exception ex) { logger.LogWarning(ex, "GATT disconnect handler failed for {CharacteristicUuid}", Uuid); }
        }

        private async void OnReadRequested(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            GattReadRequest? request = null;
            try
            {
                request = await args.GetRequestAsync();
                if (request == null) return;
                var session = args.Session;
                if (session.SessionStatus == GattSessionStatus.Closed)
                {
                    request.RespondWithProtocolError(0x0E);
                    return;
                }
                var central = FindRequestCentral(session) ?? new Central(session);
                var result = await _onRead!(new ReadRequest(this, central, checked((int)request.Offset)));
                if (result.Status == GattState.Success)
                {
                    using var writer = new DataWriter();
                    writer.WriteBytes(result.Data ?? Array.Empty<byte>());
                    request.RespondWithValue(writer.DetachBuffer());
                }
                else request.RespondWithProtocolError(ProtocolError(result.Status));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "GATT read failed for {CharacteristicUuid}", Uuid);
                try { request?.RespondWithProtocolError(0x0E); }
                catch (Exception responseError) { logger.LogDebug(responseError, "GATT read request has already ended"); }
            }
            finally { deferral.Complete(); }
        }

        private async void OnWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            GattWriteRequest? request = null;
            var responseState = 0;
            var replyNeeded = false;
            try
            {
                var session = args.Session;
                var central = FindRequestCentral(session);
                request = await args.GetRequestAsync();
                if (request == null) return;
                replyNeeded = request.Option == GattWriteOption.WriteWithResponse;
                if (session.SessionStatus == GattSessionStatus.Closed)
                {
                    logger.LogDebug("Rejected GATT write on a closed WinRT request session for {CharacteristicUuid}", Uuid);
                    return;
                }
                // Do not re-resolve after the await: the peer may have subscribed on another connection.
                lock (_gate)
                {
                    if (_disposed || (central is null
                            ? (_properties & (GattCharacteristicProperties.Notify | GattCharacteristicProperties.Indicate)) != 0
                            : !_centrals.TryGetValue(central.Session, out var current) || !ReferenceEquals(central, current)))
                    {
                        logger.LogDebug("Rejected GATT write without a matching current subscription for {CharacteristicUuid}; subscriptions={SubscriptionCount}", Uuid, _centrals.Count);
                        return;
                    }
                }
                using var reader = DataReader.FromBuffer(request.Value);
                var data = new byte[request.Value.Length];
                reader.ReadBytes(data);
                await _onWrite!(new WriteRequest(this, central ?? new Central(session), data, checked((int)request.Offset), replyNeeded,
                    state =>
                    {
                        if (Interlocked.CompareExchange(ref responseState, 1, 0) != 0)
                            throw new InvalidOperationException("The GATT write response has already been completed.");
                        if (!replyNeeded) return;
                        if (state == GattState.Success) request.Respond();
                        else request.RespondWithProtocolError(ProtocolError(state));
                    }));
            }
            catch (Exception ex) { logger.LogWarning(ex, "GATT write failed for {CharacteristicUuid}", Uuid); }
            finally
            {
                // A forgotten Respond is an application error, never an implicit successful write.
                if (Interlocked.CompareExchange(ref responseState, 1, 0) == 0 && replyNeeded)
                {
                    try { request?.RespondWithProtocolError(0x0E); }
                    catch (Exception ex) { logger.LogDebug(ex, "GATT write request has already ended"); }
                }
                deferral.Complete();
            }
        }

        private static byte ProtocolError(GattState state)
            => state is > GattState.Success and < (GattState)256 ? (byte)state : (byte)0x0E;

        private async void OnSubscribedClientsChanged(GattLocalCharacteristic sender, object args)
        {
            try
            {
                List<CharacteristicSubscription> changes = new();
                lock (_gate)
                {
                    if (_disposed) return;
                    var clients = sender.SubscribedClients;
                    var current = new HashSet<GattSession>();
                    foreach (var client in clients)
                    {
                        var session = client.Session;
                        if (session.SessionStatus == GattSessionStatus.Closed) continue;
                        current.Add(session);
                        if (_centrals.TryGetValue(session, out var central))
                        {
                            central.Subscriber = client;
                            continue;
                        }
                        central = new Central(session) { Subscriber = client };
                        session.SessionStatusChanged += OnSessionStatusChanged;
                        if (session.SessionStatus == GattSessionStatus.Closed)
                        {
                            session.SessionStatusChanged -= OnSessionStatusChanged;
                            continue;
                        }
                        _centrals.Add(session, central);
                        changes.Add(new CharacteristicSubscription(this, central, true));
                    }
                    foreach (var central in _centrals.Values.Where(x => x.Subscriber is not null && !current.Contains(x.Session)).ToArray())
                    {
                        _centrals.Remove(central.Session);
                        central.Session.SessionStatusChanged -= OnSessionStatusChanged;
                        changes.Add(new CharacteristicSubscription(this, central, false));
                    }
                }
                if (_onSubscribe == null) return;
                foreach (var change in changes)
                {
                    try { await _onSubscribe(change); }
                    catch (Exception ex) { logger.LogWarning(ex, "GATT subscription handler failed for {CharacteristicUuid}", Uuid); }
                }
            }
            catch (Exception ex) { logger.LogWarning(ex, "Cannot refresh GATT subscribers for {CharacteristicUuid}", Uuid); }
        }

        public Task Notify(byte[] data, params IPeripheral[] centrals)
            => Notify(data, CancellationToken.None, centrals);

        public async Task Notify(byte[] data, CancellationToken cancellationToken, params IPeripheral[] centrals)
        {
            ArgumentNullException.ThrowIfNull(data);
            ArgumentNullException.ThrowIfNull(centrals);
            GattLocalCharacteristic native;
            GattSubscribedClient[] targets;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                native = _native ?? throw new InvalidOperationException("The characteristic has not been built.");
                if ((_properties & (GattCharacteristicProperties.Notify | GattCharacteristicProperties.Indicate)) == 0)
                    throw new InvalidOperationException("Notifications have not been configured.");
                // Use the subscriber captured for this connection, never resolve a stale target by device ID alone.
                targets = centrals.Length == 0 ? _centrals.Values.Select(x => x.Subscriber).OfType<GattSubscribedClient>().ToArray()
                    : centrals.Select(central => central is Central source &&
                    _centrals.TryGetValue(source.Session, out var current) && ReferenceEquals(source, current) &&
                    source.Subscriber is { } target ? target :
                    throw new InvalidOperationException("The requested GATT subscription is closed.")).Distinct().ToArray();
            }
            if (targets.Any(x => data.Length > x.Session.MaxPduSize - 3))
                throw new ArgumentException("The notification exceeds the central's MTU; use Shiny NotifyMessage for framed messages.", nameof(data));
            cancellationToken.ThrowIfCancellationRequested();
            using var writer = new DataWriter();
            writer.WriteBytes(data);
            var buffer = writer.DetachBuffer();
            foreach (var target in targets)
            {
                var result = await native.NotifyValueAsync(buffer, target).AsTask(cancellationToken);
                if (result.Status != GattCommunicationStatus.Success)
                    throw new InvalidOperationException($"Notification to {target.Session.DeviceId.Id} failed: {result.Status}.");
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (_native != null)
                {
                    _native.ReadRequested -= OnReadRequested;
                    _native.WriteRequested -= OnWriteRequested;
                    _native.SubscribedClientsChanged -= OnSubscribedClientsChanged;
                }
                foreach (var central in _centrals.Values)
                    central.Session.SessionStatusChanged -= OnSessionStatusChanged;
                _centrals.Clear();
                _native = null;
            }
        }
    }

    private sealed class Central(GattSession session) : IPeripheral
    {
        public GattSession Session { get; } = session;
        public GattSubscribedClient? Subscriber { get; set; }
        // The shared transport correlates writes and subscriptions by this connection ID, not by remote device ID.
        public string Uuid { get; } = Guid.NewGuid().ToString();
        public int Mtu => Math.Max(BleMessageFraming.MinimumPayload, Session.MaxPduSize - 3);
        public object? Context { get; set; }
    }
}
