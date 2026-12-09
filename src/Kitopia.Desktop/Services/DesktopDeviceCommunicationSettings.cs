using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Abstractions;
using Kitopia.Feature.DeviceCommunication.Discovery;

namespace Kitopia.Desktop.Services;

public sealed class DesktopDeviceCommunicationSettings : IDeviceCommunicationSettings
{
    private readonly IConfigService _configService;
    private readonly IDesktopPlatformInfo _desktopPlatformInfo;

    public DesktopDeviceCommunicationSettings(
        IConfigService configService,
        IDesktopPlatformInfo desktopPlatformInfo)
    {
        _configService = configService;
        _desktopPlatformInfo = desktopPlatformInfo;
    }

    public string BroadcastName => _configService.Config.deviceBroadcastName;

    public string OperatingSystemName => _desktopPlatformInfo.OperatingSystemName;

    public bool EnableBluetoothNearbyDiscovery => _configService.Config.enableBluetoothNearbyDiscovery;

    public void SetBluetoothNearbyDiscoveryEnabled(bool enabled)
    {
        var config = _configService.Config;
        if (config.enableBluetoothNearbyDiscovery == enabled) return;
        config.enableBluetoothNearbyDiscovery = enabled;
        try
        {
            _configService.Save("KitopiaConfig");
        }
        catch
        {
            config.enableBluetoothNearbyDiscovery = !enabled;
            throw;
        }
        config.OnConfigChanged(this, nameof(config.enableBluetoothNearbyDiscovery), enabled);
    }

    public bool EnableLegacyDeviceCompatibility => _configService.Config.enableLegacyDeviceCompatibility;

    public bool CanEnableLegacyDeviceCompatibility => true;

    public void EnableLegacyCompatibility()
    {
        var config = _configService.Config;
        if (config.enableLegacyDeviceCompatibility) return;
        config.enableLegacyDeviceCompatibility = true;
        config.OnConfigChanged(this, nameof(config.enableLegacyDeviceCompatibility), true);
        _configService.Save("KitopiaConfig");
    }

    public string? GetCustomName(string publicKey)
    {
        _configService.Config.deviceCustomNames ??= new();
        return _configService.Config.deviceCustomNames.TryGetValue(publicKey, out var name) ? name : null;
    }

    public void SetCustomName(string publicKey, string name)
    {
        _configService.Config.deviceCustomNames ??= new();
        _configService.Config.deviceCustomNames[publicKey] = name;
        _configService.Save("KitopiaConfig");
    }

    public void RemoveCustomName(string publicKey)
    {
        _configService.Config.deviceCustomNames ??= new();
        _configService.Config.deviceCustomNames.Remove(publicKey);
        _configService.Save("KitopiaConfig");
    }
}
