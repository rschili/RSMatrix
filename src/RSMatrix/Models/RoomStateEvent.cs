using System.Text.Json;

namespace RSMatrix.Models;

/// <summary>
/// An immutable snapshot of an observed room state event. Content is untrusted JSON;
/// callers must validate fields before using them, including for known event types.
/// </summary>
public sealed class RoomStateEvent
{
    public string Type { get; }
    public string StateKey { get; }
    public string EventId { get; }
    public string Sender { get; }
    public DateTimeOffset Timestamp { get; }
    public JsonElement Content { get; }

    internal RoomStateEvent(RoomEvent source)
    {
        Type = source.Type;
        StateKey = source.StateKey!;
        EventId = source.EventId;
        Sender = source.Sender;
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(source.OriginServerTs);
        // Retain the content independently of the response's JSON document lifetime.
        Content = source.Content!.Value.Clone();
    }

    internal RoomStateEvent(RoomStateEvent source, JsonElement redactedContent)
    {
        Type = source.Type;
        StateKey = source.StateKey;
        EventId = source.EventId;
        Sender = source.Sender;
        Timestamp = source.Timestamp;
        Content = redactedContent;
    }
}
