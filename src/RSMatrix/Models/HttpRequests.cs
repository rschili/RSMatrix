using System.Text.Json;
using System.Text.Json.Serialization;

namespace RSMatrix.Models;

internal class Identifier
{
    [JsonPropertyName("type")]
    public required string Type { get; set; }

    [JsonPropertyName("user")]
    public string? User { get; set; }
}

internal class LoginRequest
{
    [JsonPropertyName("identifier")]
    public required Identifier Identifier { get; set; }

    [JsonPropertyName("initial_device_display_name")]
    public string? InitialDeviceDisplayName { get; set; }

    [JsonPropertyName("device_id")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("password")]
    public string? Password { get; set; }

    [JsonPropertyName("type")]
    public required string Type { get; set; }

    [JsonPropertyName("refresh_token")]
    public bool? RefreshToken { get; set; }
}

internal class SyncParameters
{
    [JsonPropertyName("filter")]
    public string? Filter { get; set; }

    /// <summary>
    /// A point in time to continue a sync from.
    /// This should be the next_batch token returned by an earlier call to this endpoint.
    /// </summary>
    [JsonPropertyName("since")]
    public string? Since { get; set; }

    [JsonPropertyName("set_presence")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Presence SetPresence { get; set; } = Presence.Online;

    /// <summary>
    /// The maximum time to wait, in milliseconds, before returning this request.
    /// </summary>
    [JsonPropertyName("timeout")]
    public int Timeout { get; set; }

    public IEnumerable<KeyValuePair<string, string>> GetAsParameters()
    {
        yield return KeyValuePair.Create("set_presence", SetPresence.ToString().ToLowerInvariant());
        if (Timeout > 0) yield return KeyValuePair.Create("timeout", Timeout.ToString());
        if (!string.IsNullOrWhiteSpace(Filter)) yield return KeyValuePair.Create("filter", Filter);
        if (!string.IsNullOrWhiteSpace(Since)) yield return KeyValuePair.Create("since", Since);
    }
}

internal class ReceiptRequest
{
    [JsonPropertyName("thread_id")]
    public string? ThreadId { get; set; }
}

internal class ReadMarkerRequest
{
    [JsonPropertyName("m.read")]
    public string? Read { get; set; }

    [JsonPropertyName("m.fully_read")]
    public string? FullyRead { get; set; }

    [JsonPropertyName("m.read.private")]
    public string? ReadPrivate { get; set; }
}

internal class TypingRequest
{
    [JsonPropertyName("typing")]
    public required bool Typing { get; set; }

    [JsonPropertyName("timeout")]
    public uint? Timeout { get; set; }
}

internal class RedactionRequest
{
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

/// <summary>The body of joining or leaving a room.</summary>
internal class MembershipChangeRequest
{
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

internal class MessagesParameters
{
    public string? From { get; set; }
    public string? To { get; set; }
    public required string Dir { get; set; }
    public int? Limit { get; set; }
    public string? Filter { get; set; }

    public IEnumerable<KeyValuePair<string, string>> GetAsParameters()
    {
        yield return KeyValuePair.Create("dir", Dir);
        if (!string.IsNullOrWhiteSpace(From)) yield return KeyValuePair.Create("from", From);
        if (!string.IsNullOrWhiteSpace(To)) yield return KeyValuePair.Create("to", To);
        if (Limit.HasValue) yield return KeyValuePair.Create("limit", Limit.Value.ToString());
        if (!string.IsNullOrWhiteSpace(Filter)) yield return KeyValuePair.Create("filter", Filter);
    }
}

internal class SearchRequest
{
    [JsonPropertyName("search_categories")]
    public required SearchCategories Categories { get; set; }
}

internal class SearchCategories
{
    [JsonPropertyName("room_events")]
    public required RoomEventsCriteria RoomEvents { get; set; }
}

internal class RoomEventsCriteria
{
    [JsonPropertyName("search_term")]
    public required string SearchTerm { get; set; }

    [JsonPropertyName("keys")]
    public List<string>? Keys { get; set; }

    [JsonPropertyName("order_by")]
    public string? OrderBy { get; set; }

    [JsonPropertyName("filter")]
    public SearchFilter? Filter { get; set; }
}

internal class SearchFilter
{
    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("rooms")]
    public List<string>? Rooms { get; set; }
}
