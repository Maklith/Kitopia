
namespace ContextMenuDll;

public class ContextMenuSettings
{
    public string ExternalConfigPath { get; set; } = string.Empty;
    public Dictionary<string, bool> Visibility { get; set; } = new();
    public Dictionary<string, string> Icons { get; set; } = new();

    public void Apply(ContextMenuConfig config, string localFolder)
    {
        config.Items.RemoveAll(item => Visibility.TryGetValue(item.Title, out var visible) && !visible);
        foreach (var item in config.Items)
        {
            var key = string.IsNullOrEmpty(item.Arguments) ? item.Title : item.Arguments;
            if (Icons is null || !Icons.TryGetValue(key, out var name) || !Guid.TryParseExact(name, "N", out var id))
                continue;
            var path = Path.Combine(localFolder, "MenuIcons", $"{id:N}.ico");
            if (File.Exists(path)) item.Icon = path;
        }
    }
}
