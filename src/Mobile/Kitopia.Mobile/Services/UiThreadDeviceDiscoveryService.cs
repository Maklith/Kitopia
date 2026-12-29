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

        foreach (var device in _deviceMap.Keys.ToArray())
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
                foreach (var device in _deviceMap.Keys.ToArray())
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
        _ = e;
        if (sender is not DiscoveredDevice device) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_deviceMap.TryGetValue(device, out var mirroredDevice))
                CopyDevice(device, mirroredDevice);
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

    private static void CopyDevice(DiscoveredDevice source, DiscoveredDevice destination)
    {
        destination.Id = source.Id;
        destination.Name = source.Name;
        destination.CustomName = source.CustomName;
        destination.Ipv4Address = source.Ipv4Address;
        destination.Ipv6Address = source.Ipv6Address;
        destination.TcpPort = source.TcpPort;
        destination.OperatingSystem = source.OperatingSystem;
        destination.DiscoveryProtocolVersion = source.DiscoveryProtocolVersion;
        destination.LastSeen = source.LastSeen;
        destination.HasBluetooth = source.HasBluetooth;
        destination.BluetoothLastSeenUtc = source.BluetoothLastSeenUtc;
    }
}
