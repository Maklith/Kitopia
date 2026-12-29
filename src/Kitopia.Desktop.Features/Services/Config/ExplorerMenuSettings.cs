using System.Text.Json;
using System.Text.Json.Nodes;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using PluginCore;
using SkiaSharp;

namespace Kitopia.Desktop.Features.Services.Config;

public sealed class ExplorerMenuSettings(IExplorerContextMenuConfiger menu, string? localState, Action installCompanion)
{
    private readonly string? _path = localState is null ? null : Path.Combine(localState, "ContextMenuSettings.json");

    public bool IsInstalled => _path is not null;
    public Action InstallCompanion { get; } = installCompanion;

    public sealed record Entry(string Title, string Key, bool Visible, string DefaultIcon, string? CustomIcon);

    public IReadOnlyList<Entry> Load()
    {
        var settings = ReadSettings();
        var visibility = settings["Visibility"]?.AsObject();
        var icons = settings["Icons"]?.AsObject();
        // Generated arguments contain the stable action ID, unlike a translated or renamed title.
        return menu.GetAllMenuItems().Where(item => !string.IsNullOrWhiteSpace(item.Title))
            .Select(item =>
            {
                var key = string.IsNullOrEmpty(item.Arguments) ? item.Title : item.Arguments;
                return new Entry(item.Title, key, visibility?[item.Title]?.GetValue<bool>() ?? true,
                    item.Icon, CustomIconPath(icons?[key]));
            }).DistinctBy(entry => entry.Key).ToArray();
    }

    private string? CustomIconPath(JsonNode? value) =>
        value is JsonValue json && json.TryGetValue<string>(out var name) && Guid.TryParseExact(name, "N", out var id)
            ? Path.Combine(localState!, "MenuIcons", $"{id:N}.ico") : null;

    public string? SetIcon(string key, string? source)
    {
        if (_path is null) throw new InvalidOperationException();
        var settings = ReadSettings();
        settings["Icons"] ??= new JsonObject();
        var icons = settings["Icons"]!.AsObject();
        var previous = CustomIconPath(icons[key]);
        string? path = null;
        if (source is null) icons.Remove(key);
        else
        {
            // Explorer caches by path. Publish a new file before switching the settings pointer.
            icons[key] = Guid.NewGuid().ToString("N");
            path = CustomIconPath(icons[key]);
            WriteIcon(source, path!);
        }
        try { Save(settings); }
        catch
        {
            if (path is not null) File.Delete(path);
            throw;
        }
        if (previous is not null) RemoveUnusedIcon(previous);
        return path;
    }

    private static void RemoveUnusedIcon(string path)
    {
        // Explorer may still hold the old file. Cleanup must not undo a committed change.
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static readonly string ScenarioIconFolder = Path.Combine(KitopiaPaths.AppRoot, "ScenarioMenuIcons");

    internal static string? ScenarioIcon(string uuid)
    {
        if (string.IsNullOrWhiteSpace(uuid) || uuid.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        try
        {
            var source = KitopiaPaths.GetCustomScenarioIconPath(uuid);
            if (!File.Exists(source)) return null;
            var path = Path.Combine(ScenarioIconFolder, $"{uuid}.{File.GetLastWriteTimeUtc(source).Ticks}.ico");
            if (!File.Exists(path)) WriteIcon(source, path);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    internal static void RemoveSupersededScenarioIcons(IEnumerable<ContextMenuItem> published)
    {
        // Registration is incremental at startup. Prune only scenarios present in this successful export.
        var current = published.Where(item => Path.GetDirectoryName(item.Icon) == ScenarioIconFolder)
            .ToDictionary(item => Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(item.Icon)), item => item.Icon);
        if (current.Count == 0) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(ScenarioIconFolder, "*.ico"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (current.TryGetValue(Path.GetFileNameWithoutExtension(name), out var active) && active != file &&
                    long.TryParse(Path.GetExtension(name).TrimStart('.'), out _)) RemoveUnusedIcon(file);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void WriteIcon(string source, string path)
    {
        using var input = File.OpenRead(source);
        using var codec = SKCodec.Create(input);
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > 32_000_000)
            throw new InvalidDataException(Lang.Get("lang.kitopia.explorer_menu.invalid_icon"));
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) throw new InvalidDataException(Lang.Get("lang.kitopia.explorer_menu.invalid_icon"));
        const int size = 128;
        using var square = new SKBitmap(size, size);
        using var canvas = new SKCanvas(square);
        canvas.Clear(SKColors.Transparent);
        var scale = (float)size / Math.Max(bitmap.Width, bitmap.Height);
        var width = bitmap.Width * scale;
        var height = bitmap.Height * scale;
        using var image = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(image, SKRect.Create((size - width) / 2, (size - height) / 2, width, height),
            new SKSamplingOptions(SKFilterMode.Linear));
        using var png = square.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try
        {
            // One PNG-backed ICO entry. The classic menu requests SIIGBF_ICONONLY, not a thumbnail.
            using (var writer = new BinaryWriter(File.Create(temporary)))
            {
                writer.Write(new byte[] { 0, 0, 1, 0, 1, 0, size, size, 0, 0, 1, 0, 32, 0 });
                writer.Write((int)png.Size);
                writer.Write(22);
                writer.Write(png.AsSpan());
            }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    public void SetVisible(string title, bool visible)
    {
        if (_path is null) throw new InvalidOperationException();
        var settings = ReadSettings();
        settings["Visibility"] ??= new JsonObject();
        settings["Visibility"]![title] = visible;
        Save(settings);
    }

    private void Save(JsonObject settings)
    {
        if (_path is null || localState is null) throw new InvalidOperationException();
        settings["ExternalConfigPath"] = KitopiaPaths.GetConfigFilePath("KitopiaContextMenu");
        Directory.CreateDirectory(localState);
        var temporary = _path + ".tmp";
        try
        {
            File.WriteAllText(temporary, settings.ToJsonString());
            File.Move(temporary, _path, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private JsonObject ReadSettings() => File.Exists(_path)
        ? JsonNode.Parse(File.ReadAllText(_path))?.AsObject() ?? throw new JsonException()
        : new JsonObject();
}
