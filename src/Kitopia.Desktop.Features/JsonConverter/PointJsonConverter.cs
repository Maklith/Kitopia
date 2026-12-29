using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;

namespace Kitopia.Desktop.Features.JsonConverter;

public class PointJsonConverter : JsonConverter<Point>
{
    public override Point Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return Point.Parse(reader.GetString() ?? throw new JsonException());
    }

    public override void Write(Utf8JsonWriter writer, Point value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}