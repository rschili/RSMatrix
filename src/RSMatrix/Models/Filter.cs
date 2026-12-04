using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace RSMatrix.Models;

/// <summary>A sync filter, uploaded once per session. Its ID goes with every sync.</summary>
internal class Filter
{
    [JsonPropertyName("account_data")]
    public EventFilter? AccountData { get; set; }

    [JsonPropertyName("event_fields")]
    public List<string>? EventFields { get; set; }

    [JsonPropertyName("event_format")]
    public string? EventFormat { get; set; } = "client";

    [JsonPropertyName("presence")]
    public EventFilter? Presence { get; set; }

    [JsonPropertyName("room")]
    public RoomFilter? Room { get; set; }
}

internal class EventFilter
{
    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("not_senders")]
    public List<string>? NotSenders { get; set; }

    [JsonPropertyName("not_types")]
    public List<string>? NotTypes { get; set; }

    [JsonPropertyName("senders")]
    public List<string>? Senders { get; set; }

    [JsonPropertyName("types")]
    public List<string>? Types { get; set; }
}

internal class RoomFilter
{
    [JsonPropertyName("account_data")]
    public RoomEventFilter? AccountData { get; set; }

    [JsonPropertyName("ephemeral")]
    public RoomEventFilter? Ephemeral { get; set; }

    [JsonPropertyName("include_leave")]
    public bool? IncludeLeave { get; set; } = false;

    [JsonPropertyName("not_rooms")]
    public List<string>? NotRooms { get; set; }

    [JsonPropertyName("rooms")]
    public List<string>? Rooms { get; set; }

    [JsonPropertyName("state")]
    public StateFilter? State { get; set; }

    [JsonPropertyName("timeline")]
    public RoomEventFilter? Timeline { get; set; }
}

internal class RoomEventFilter
{
    [JsonPropertyName("contains_url")]
    public bool? ContainsUrl { get; set; }

    [JsonPropertyName("include_redundant_members")]
    public bool? IncludeRedundantMembers { get; set; }

    [JsonPropertyName("lazy_load_members")]
    public bool? LazyLoadMembers { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("not_rooms")]
    public List<string>? NotRooms { get; set; }

    [JsonPropertyName("not_senders")]
    public List<string>? NotSenders { get; set; }

    [JsonPropertyName("not_types")]
    public List<string>? NotTypes { get; set; }

    [JsonPropertyName("rooms")]
    public List<string>? Rooms { get; set; }

    [JsonPropertyName("senders")]
    public List<string>? Senders { get; set; }

    [JsonPropertyName("types")]
    public List<string>? Types { get; set; }

    [JsonPropertyName("unread_thread_notifications")]
    public bool? UnreadThreadNotifications { get; set; }
}

internal class StateFilter
{
    [JsonPropertyName("contains_url")]
    public bool? ContainsUrl { get; set; }

    [JsonPropertyName("include_redundant_members")]
    public bool? IncludeRedundantMembers { get; set; }

    [JsonPropertyName("lazy_load_members")]
    public bool? LazyLoadMembers { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("not_rooms")]
    public List<string>? NotRooms { get; set; }

    [JsonPropertyName("not_senders")]
    public List<string>? NotSenders { get; set; }

    [JsonPropertyName("not_types")]
    public List<string>? NotTypes { get; set; }

    [JsonPropertyName("rooms")]
    public List<string>? Rooms { get; set; }

    [JsonPropertyName("senders")]
    public List<string>? Senders { get; set; }

    [JsonPropertyName("types")]
    public List<string>? Types { get; set; }

    [JsonPropertyName("unread_thread_notifications")]
    public bool? UnreadThreadNotifications { get; set; }
}

