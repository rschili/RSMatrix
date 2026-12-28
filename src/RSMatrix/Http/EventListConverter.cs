using System.Text.Json;
using System.Text.Json.Serialization;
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
            var start = reader;
            JsonException? error = null;
            try
            {
                var item = JsonSerializer.Deserialize<T>(ref reader, options);
                if (IsUsable(item))
                {
                    events.Add(item!);
                    continue;
                }
            }
            catch (JsonException ex)
            {
                error = ex;
            }

            // Read the original value only when deserialization or envelope validation failed.
            using var document = JsonDocument.ParseValue(ref start);
            reader = start;
            ReportInvalidEvent(document.RootElement, error);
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

    private void ReportInvalidEvent(JsonElement item, JsonException? error)
    {
        var search = typeof(T) == typeof(SearchResultItem);
        var roomEvent = typeof(T) == typeof(RoomEvent) || search;
        var value = search ? Field(item, "result") : item;
        var id = Field(value, "event_id");
        var timestamp = Field(value, "origin_server_ts");
        var sender = Field(value, "sender");
        var stateKey = Field(value, "state_key");
        var type = Field(value, "type");
        var content = Field(value, "content");
        var reason = value.ValueKind != JsonValueKind.Object ? (search ? "Search result needs a result object." : "Expected an event object.")
            : !HasText(type) ? "Event needs a non-empty type string."
            : roomEvent && !HasText(id) ? "Room event needs a non-empty event_id string."
            : (roomEvent || typeof(T) == typeof(StrippedStateEvent)) && !HasText(sender) ? "Event needs a non-empty sender string."
            : roomEvent && (timestamp.ValueKind != JsonValueKind.Number || !timestamp.TryGetInt64(out _)) ? "Room event needs an integer origin_server_ts."
            : (typeof(T) == typeof(StrippedStateEvent) || typeof(T) == typeof(StrippedChildStateEvent)) && stateKey.ValueKind != JsonValueKind.String ? "Stripped state event needs a state_key string."
            : content.ValueKind != JsonValueKind.Object ? "Event needs a content object."
            : "Could not deserialize the event envelope.";
        client.ReportMalformedEvent(reason, IssueDetails.FromJson(item), eventId: roomEvent && HasText(id) ? id.GetString() : null, exception: error);

        static JsonElement Field(JsonElement obj, string name)
            => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field) ? field : default;
        static bool HasText(JsonElement field) => field.ValueKind == JsonValueKind.String && !field.ValueEquals("");
    }

    public override void Write(Utf8JsonWriter writer, List<T> value, JsonSerializerOptions options)
        => throw new NotSupportedException();
}
