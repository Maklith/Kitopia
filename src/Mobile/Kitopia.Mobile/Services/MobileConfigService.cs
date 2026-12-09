using System.Text.Json;

namespace Kitopia.Mobile.Services;

public sealed class MobileConfigService
{
    private static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kitopia");

    private static string FilePath => Path.Combine(DataDirectory, "mobile_custom_names.json");
    private static string BluetoothOptInPath => Path.Combine(DataDirectory, "bluetooth-nearby-enabled");

    public bool EnableBluetoothNearbyDiscovery => File.Exists(BluetoothOptInPath);

    public void SetBluetoothNearbyDiscoveryEnabled(bool enabled)
    {
        if (enabled)
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(BluetoothOptInPath, string.Empty);
        }
        else
        {
            if (Directory.Exists(DataDirectory)) File.Delete(BluetoothOptInPath);
        }
    }

    public string? GetCustomName(string deviceId)
    {
        var names = LoadAll();
        return names.TryGetValue(deviceId, out var name) ? name : null;
    }

    public void SetCustomName(string deviceId, string name)
    {
        var names = LoadAll();
        names[deviceId] = name;
        SaveAll(names);
    }

    public void RemoveCustomName(string deviceId)
    {
        var names = LoadAll();
        names.Remove(deviceId);
        SaveAll(names);
    }

    private static Dictionary<string, string> LoadAll()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize(
                           File.ReadAllText(FilePath),
                           MobilePersistenceJsonSerializerContext.Default.StringDictionary)
                       ?? new Dictionary<string, string>();
            }
        }
        catch { }
        return new Dictionary<string, string>();
    }

    private static void SaveAll(Dictionary<string, string> names)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(
            FilePath,
            JsonSerializer.Serialize(
                names,
                MobilePersistenceJsonSerializerContext.Default.StringDictionary));
    }
}
