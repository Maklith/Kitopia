using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kitopia.Desktop.Features.QuickMenu;

[JsonConverter(typeof(QuickMenuActionJsonConverter))]
public sealed record QuickMenuAction(string ActionId)
{
    public static readonly QuickMenuAction FilePreview = new("kitopia/mouse-quick");
    public static readonly QuickMenuAction FileLocksmith = new("kitopia/file-locksmith");
    public static readonly QuickMenuAction LanFileShare = new("kitopia/lan-file-share");
}

internal sealed class QuickMenuActionJsonConverter : JsonConverter<QuickMenuAction>
{
    public override QuickMenuAction Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.RootElement;
        if ((value.TryGetProperty("ActionId", out var idProperty) || value.TryGetProperty("actionId", out idProperty)) &&
            idProperty.GetString() is { } actionId && !string.IsNullOrWhiteSpace(actionId))
            return new QuickMenuAction(actionId);

        var source = value.TryGetProperty("Source", out var sourceProperty) || value.TryGetProperty("source", out sourceProperty)
            ? sourceProperty.GetString() : null;
        var id = value.TryGetProperty("Id", out idProperty) || value.TryGetProperty("id", out idProperty)
            ? idProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(id))
            throw new JsonException("Quick menu action must contain an ActionId.");

        if (string.Equals(source, "Kitopia", StringComparison.OrdinalIgnoreCase) && id == "screen-capture")
            return new QuickMenuAction("kitopia/screenshot");

        return new QuickMenuAction($"{source.ToLowerInvariant()}/{id}");
    }

    public override void Write(Utf8JsonWriter writer, QuickMenuAction value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString(nameof(QuickMenuAction.ActionId), value.ActionId);
        writer.WriteEndObject();
    }
}
