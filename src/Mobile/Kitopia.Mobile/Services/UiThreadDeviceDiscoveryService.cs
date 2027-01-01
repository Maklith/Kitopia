using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using Kitopia.Feature.DeviceCommunication.Discovery;
using ObservableCollections;

namespace Kitopia.Mobile.Services;

public sealed class UiThreadDeviceDiscoveryService : IDeviceDiscoveryService
{
    private readonly IDeviceDiscoveryService _innerService;
    private readonly ObservableList<DiscoveredDevice> _uiSource = [];
    private readonly ISynchronizedView<DiscoveredDevice, DiscoveredDevice> _uiView;
    private readonly Dictionary<DiscoveredDevice, DiscoveredDevice> _deviceMap = [];
    private bool _disposed;

    public UiThreadDeviceDiscoveryService(IDeviceDiscoveryService innerService)
    {
        _innerService = innerService;
        _uiView = _uiSource.CreateView(device => device);
        Devices = _uiView.ToNotifyCollectionChanged();

        foreach (var device in _innerService.Devices)
        {
            AddDevice(device);
        }

        ((INotifyCollectionChanged)_innerService.Devices).CollectionChanged += OnDevicesChanged;
    }

    public NotifyCollectionChangedSynchronizedViewList<DiscoveredDevice> Devices { get; }

    public Task StartAsync(CancellationToken token)
    {
        return _innerService.StartAsync(token);
    }

    public Task StopAsync()
    {
        return _innerService.StopAsync();
    }

    public void SetBackgroundMode(bool background)
    {
        _innerService.SetBackgroundMode(background);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ((INotifyCollectionChanged)_innerService.Devices).CollectionChanged -= OnDevicesChanged;

        foreach (var device in _deviceMap.Keys)
        {
            device.PropertyChanged -= OnDevicePropertyChanged;
        }

        _deviceMap.Clear();
        _uiSource.Clear();
        Devices.Dispose();
        _uiView.Dispose();
    }

    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _ = sender;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (e.Action is NotifyCollectionChangedAction.Reset)
            {
                foreach (var device in _deviceMap.Keys)
                {
                    device.PropertyChanged -= OnDevicePropertyChanged;
                }

                _deviceMap.Clear();
                _uiSource.Clear();
                foreach (var device in _innerService.Devices)
                {
                    AddDevice(device);
                }

                return;
            }

            if (e.OldItems is not null)
            {
                foreach (DiscoveredDevice device in e.OldItems)
                {
                    RemoveDevice(device);
                }
            }

            if (e.NewItems is not null)
            {
                foreach (DiscoveredDevice device in e.NewItems)
                {
                    AddDevice(device);
                }
            }
        });
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not DiscoveredDevice device) return;
        // The mirror raises its own derived-property notifications from the underlying setters.
        var property = e.PropertyName;
        if (property is nameof(DiscoveredDevice.DisplayName) or nameof(DiscoveredDevice.ComputerName) or
            nameof(DiscoveredDevice.OperatingSystemDisplayName) or nameof(DiscoveredDevice.HasIpv4) or
            nameof(DiscoveredDevice.HasIpv6) or nameof(DiscoveredDevice.PreferredTransportAddress)) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_deviceMap.TryGetValue(device, out var mirroredDevice))
                CopyDevice(device, mirroredDevice, property);
        });
    }

    private void AddDevice(DiscoveredDevice device)
    {
        if (_deviceMap.ContainsKey(device))
        {
            return;
        }

        var mirroredDevice = new DiscoveredDevice();
        _deviceMap[device] = mirroredDevice;
        device.PropertyChanged += OnDevicePropertyChanged;
        CopyDevice(device, mirroredDevice);
        _uiSource.Add(mirroredDevice);
    }

    private void RemoveDevice(DiscoveredDevice device)
    {
        if (!_deviceMap.Remove(device, out var mirroredDevice))
        {
            return;
        }

        device.PropertyChanged -= OnDevicePropertyChanged;
        _uiSource.Remove(mirroredDevice);
    }

    private static void CopyDevice(DiscoveredDevice source, DiscoveredDevice destination, string? property = null)
    {
        var all = string.IsNullOrEmpty(property);
        if (all || property == nameof(source.Id)) destination.Id = source.Id;
        if (all || property == nameof(source.Name)) destination.Name = source.Name;
        if (all || property == nameof(source.CustomName)) destination.CustomName = source.CustomName;
        if (all || property == nameof(source.Ipv4Address)) destination.Ipv4Address = source.Ipv4Address;
        if (all || property == nameof(source.Ipv6Address)) destination.Ipv6Address = source.Ipv6Address;
        if (all || property == nameof(source.TcpPort)) destination.TcpPort = source.TcpPort;
        if (all || property == nameof(source.OperatingSystem)) destination.OperatingSystem = source.OperatingSystem;
        if (all || property == nameof(source.DiscoveryProtocolVersion)) destination.DiscoveryProtocolVersion = source.DiscoveryProtocolVersion;
        if (all || property == nameof(source.LastSeen)) destination.LastSeen = source.LastSeen;
        if (all || property == nameof(source.HasBluetooth)) destination.HasBluetooth = source.HasBluetooth;
        if (all || property == nameof(source.BluetoothLastSeenUtc)) destination.BluetoothLastSeenUtc = source.BluetoothLastSeenUtc;
    }
}
