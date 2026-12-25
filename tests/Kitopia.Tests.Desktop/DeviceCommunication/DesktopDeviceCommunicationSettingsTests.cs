using Kitopia.Desktop.Abstractions;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Services;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class DesktopDeviceCommunicationSettingsTests
{
    [TestMethod]
    public void EnableLegacyCompatibility_UpdatesNotifiesAndSavesOnce()
    {
        var configService = new RecordingConfigService();
        var settings = new DesktopDeviceCommunicationSettings(configService, new PlatformInfo());
        var changes = new List<string>();
        configService.Config.ConfigChanged += (_, args) => changes.Add(args.Name);

        settings.EnableLegacyCompatibility();
        settings.EnableLegacyCompatibility();

        Assert.IsTrue(settings.CanEnableLegacyDeviceCompatibility);
        Assert.IsTrue(settings.EnableLegacyDeviceCompatibility);
        Assert.IsTrue(configService.Config.enableLegacyDeviceCompatibility);
        CollectionAssert.AreEqual(new[] { nameof(KitopiaConfig.enableLegacyDeviceCompatibility) }, changes);
        CollectionAssert.AreEqual(new[] { "KitopiaConfig" }, configService.SavedKeys);
    }

    [TestMethod]
    public void SetBluetoothNearbyDiscoveryEnabled_UpdatesNotifiesAndSavesOnlyChanges()
    {
        var configService = new RecordingConfigService();
        var settings = new DesktopDeviceCommunicationSettings(configService, new PlatformInfo());
        var changes = new List<string>();
        configService.Config.ConfigChanged += (_, args) => changes.Add(args.Name);
        Assert.IsFalse(settings.EnableBluetoothNearbyDiscovery);
        settings.SetBluetoothNearbyDiscoveryEnabled(true);
        settings.SetBluetoothNearbyDiscoveryEnabled(true);
        settings.SetBluetoothNearbyDiscoveryEnabled(false);
        Assert.IsFalse(settings.EnableBluetoothNearbyDiscovery);
        CollectionAssert.AreEqual(new[]
        {
            nameof(KitopiaConfig.enableBluetoothNearbyDiscovery), nameof(KitopiaConfig.enableBluetoothNearbyDiscovery)
        }, changes);
        CollectionAssert.AreEqual(new[] { "KitopiaConfig", "KitopiaConfig" }, configService.SavedKeys);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SetBluetoothNearbyDiscoveryEnabled_FailedSave_RollsBackAndRetryPersists(bool initial)
    {
        var configService = new RecordingConfigService();
        configService.Config.enableBluetoothNearbyDiscovery = initial;
        var settings = new DesktopDeviceCommunicationSettings(configService, new PlatformInfo());
        var changes = new List<string>();
        configService.Config.ConfigChanged += (_, args) => changes.Add(args.Name);
        configService.FailSave = true;
        Assert.ThrowsExactly<IOException>(() => settings.SetBluetoothNearbyDiscoveryEnabled(!initial));
        Assert.AreEqual(initial, settings.EnableBluetoothNearbyDiscovery);
        Assert.AreEqual(0, changes.Count, "A failed save must not report a successful change.");
        configService.FailSave = false;
        settings.SetBluetoothNearbyDiscoveryEnabled(!initial);
        Assert.AreEqual(!initial, settings.EnableBluetoothNearbyDiscovery);
        Assert.AreEqual(2, configService.SavedKeys.Count, "Retry must attempt persistence again.");
        Assert.AreEqual(1, changes.Count);
    }

    private sealed class RecordingConfigService : IConfigService
    {
        public KitopiaConfig Config { get; } = new();
        public List<string> SavedKeys { get; } = [];
        public bool FailSave { get; set; }
        public void Save(string key)
        {
            SavedKeys.Add(key);
            if (FailSave) throw new IOException("Settings storage unavailable.");
        }
    }

    private sealed class PlatformInfo : IDesktopPlatformInfo
    {
        public string OperatingSystemName => "Windows";
    }
}
