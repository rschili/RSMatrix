using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using RSMatrix.Models;

namespace RSMatrix.Http;

/// <summary>Keep a bad event from invalidating the whole response. The array and enclosing response still have to parse.</summary>
internal sealed class EventListConverter<T>(MatrixClient client) : JsonConverter<List<T>> where T : class
{
    public override List<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException();

        List<T> events = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            T? item;
            try
            {
                item = JsonSerializer.Deserialize<T>(ref reader, options);
            }
            catch (JsonException ex)
            {
                // Deserialize restores the reader to the start of the value on failure.
                client.ReportMalformedEvent(exception: ex);
                if (client.Logger.IsEnabled(LogLevel.Debug))
                {
                    using var document = JsonDocument.ParseValue(ref reader);
                    LogShape(document.RootElement);
                }
                else
                    reader.Skip();
                continue;
            }

            if (IsUsable(item))
                events.Add(item!);
            else
                client.ReportMalformedEvent(eventId: (item as RoomEvent)?.EventId);
        }
        return events;
    }

    // Required JSON fields can still be null. Check the envelope before it changes any room or account state.
    private static bool IsUsable(T? item) => item switch
    {
        null => false,
        RoomEvent e => IsUsableRoomEvent(e),
        BasicEvent e => !string.IsNullOrEmpty(e.Type) && e.Content is { ValueKind: JsonValueKind.Object },
        StrippedStateEvent e => !string.IsNullOrEmpty(e.Type) && e.StateKey != null && !string.IsNullOrEmpty(e.Sender)
            && e.Content.ValueKind == JsonValueKind.Object,
        SearchResultItem e => e.Result != null && IsUsableRoomEvent(e.Result),
        StrippedChildStateEvent e => !string.IsNullOrEmpty(e.Type) && e.StateKey != null && e.Content.ValueKind == JsonValueKind.Object,
        _ => true
    };

    private static bool IsUsableRoomEvent(RoomEvent e) => !string.IsNullOrEmpty(e.EventId) && !string.IsNullOrEmpty(e.Type)
        && !string.IsNullOrEmpty(e.Sender) && e.Content is { ValueKind: JsonValueKind.Object };

    private void LogShape(JsonElement value)
    {
        JsonValueKind Kind(string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
            ? field.ValueKind : JsonValueKind.Undefined;
        client.Logger.LogDebug("Invalid event: {Kind}, type: {EventType}, sender: {Sender}, event_id: {Id}, origin_server_ts: {Timestamp}, state_key: {StateKey}, content: {Content}.",
            value.ValueKind, Kind("type"), Kind("sender"), Kind("event_id"), Kind("origin_server_ts"), Kind("state_key"), Kind("content"));
    }

    public override void Write(Utf8JsonWriter writer, List<T> value, JsonSerializerOptions options)
        => throw new NotSupportedException();
}
