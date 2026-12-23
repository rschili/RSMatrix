using System.Text.Json;
using System.Text.Json.Serialization;

namespace RSMatrix.Desktop.Storage;

/// <summary>Skip individual unreadable colors without losing the rest of the settings.</summary>
internal sealed class UserColorsConverter : JsonConverter<Dictionary<string, string>>
{
    public override Dictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var entries = JsonElement.ParseValue(ref reader);
        Dictionary<string, string> colors = [];
        if (entries.ValueKind != JsonValueKind.Object)
            return colors;
        foreach (var entry in entries.EnumerateObject())
        {
            var value = entry.Value;
            // The two-color picker saved one shade for each brightness.
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("Light", out var light))
                value = light;
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 7 } color &&
                color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit))
                colors[entry.Name] = color;
        }
        return colors;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}
