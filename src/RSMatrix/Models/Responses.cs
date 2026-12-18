using System.Text.Json;
using System.Text.Json.Serialization;

namespace RSMatrix.Models;
internal class MatrixErrorResponse
{
    [JsonPropertyName("errcode")]
    public required string ErrorCode { get; set; }

    [JsonPropertyName("error")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("retry_after_ms")]
    public long? RetryAfterMs { get; set; }

    [JsonPropertyName("soft_logout")]
    public bool SoftLogout { get; set; }
}


internal class WellKnownUriResponse
{
    [JsonPropertyName("m.homeserver")]
    public required HomeServer HomeServer { get; set; }

    [JsonPropertyName("m.identity_server")]
    public IdentityServer? IdentityServer { get; set; }
}

internal class HomeServer
{
    [JsonPropertyName("base_url")]
    public required string BaseUrl { get; set; }
}
internal class IdentityServer
{
    [JsonPropertyName("base_url")]
    public required string BaseUrl { get; set; }
}

internal class SpecVersionsResponse
{
    [JsonPropertyName("unstable_features")]
    public Dictionary<string, bool>? UnstableFeatures { get; set; }

    [JsonPropertyName("versions")]
    public required List<string> Versions { get; set; }
}

internal class AuthFlowsResponse
{
    [JsonPropertyName("flows")]
    public required List<AuthFlow> Flows { get; set; }

    [JsonPropertyName("session")]
    public string? Session { get; set; }
}

internal class AuthFlow
{
    [JsonPropertyName("type")]
    public required string Type { get; set; }
}

internal class LoginResponse
{
    [JsonPropertyName("user_id")]
    public required string UserId { get; set; }
    [JsonPropertyName("access_token")]
    public required string AccessToken { get; set; }
    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_in_ms")]
    public long? ExpiresInMs { get; set; }
    [JsonPropertyName("device_id")]
    public required string DeviceId { get; set; }
    [JsonPropertyName("well_known")]
    public WellKnownUriResponse? WellKnown { get; set; }
}

internal class RefreshResponse
{
    [JsonPropertyName("access_token")]
    public required string AccessToken { get; set; }
    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_in_ms")]
    public long? ExpiresInMs { get; set; }
}

internal class WhoAmIResponse
{
    [JsonPropertyName("user_id")]
    public required string UserId { get; set; }
    [JsonPropertyName("device_id")]
    public string? DeviceId { get; set; }
}

internal class CapabilitiesResponse
{
    [JsonPropertyName("capabilities")]
    public required Capabilities Capabilities { get; set; }
}

internal class Capabilities
{
    [JsonPropertyName("m.change_password")]
    public BooleanCapability? ChangePassword { get; set; }

    [JsonPropertyName("m.set_displayname")]
    public BooleanCapability? SetDisplayName { get; set; }

    [JsonPropertyName("m.3pid_changes")]
    public BooleanCapability? ThreePidChanges { get; set; }

    [JsonPropertyName("m.room_versions")]
    public RoomVersionsCapability? RoomVersions { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProps { get; set; }
}

internal class BooleanCapability
{
    [JsonPropertyName("enabled")]
    public required bool Enabled { get; set; }
}

internal class RoomVersionsCapability
{
    [JsonPropertyName("available")]
    public required Dictionary<string, string> Available { get; set; }

    [JsonPropertyName("default")]
    public required string Default { get; set; }
}

/// <summary>
/// This is the response after posting a new filter
/// </summary>
internal class FilterResponse
{
    [JsonPropertyName("filter_id")]
    public required string FilterId { get; set; }
}

internal class SyncResponse
{
    [JsonPropertyName("next_batch")]
    public required string NextBatch { get; set; }

    [JsonPropertyName("account_data")]
    public BasicEventList? AccountData { get; set; }

    /// <summary>
    /// The updates to the presence status of other users.
    /// </summary>
    [JsonPropertyName("presence")]
    public BasicEventList? Presence { get; set; }

    /// <summary>
    /// Updates to rooms.
    /// </summary>
    [JsonPropertyName("rooms")]
    public SyncRooms? Rooms { get; set; }

    /// <summary>
    /// Users whose devices changed, or with whom we no longer share an encrypted room.
    /// Only present on incremental syncs.
    /// </summary>
    [JsonPropertyName("device_lists")]
    public DeviceLists? DeviceLists { get; set; }

    /// <summary>
    /// For each key algorithm, the number of unclaimed one-time keys the server holds for this device.
    /// </summary>
    [JsonPropertyName("device_one_time_keys_count")]
    public Dictionary<string, int>? DeviceOneTimeKeysCount { get; set; }

    /// <summary>
    /// Key algorithms for which this device has an unused fallback key on the server.
    /// </summary>
    [JsonPropertyName("device_unused_fallback_key_types")]
    public List<string>? DeviceUnusedFallbackKeyTypes { get; set; }

    /// <summary>
    /// Send-to-device messages for this device.
    /// </summary>
    [JsonPropertyName("to_device")]
    public BasicEventList? ToDevice { get; set; }
}

internal class DeviceLists
{
    [JsonPropertyName("changed")]
    public List<string>? Changed { get; set; }

    [JsonPropertyName("left")]
    public List<string>? Left { get; set; }
}

internal class BasicEventList
{
    [JsonPropertyName("events")]
    public List<BasicEvent>? Events { get; set; }
}


internal class RoomEventList
{
    [JsonPropertyName("events")]
    public List<RoomEvent>? Events { get; set; }
}

internal class SyncTimeline
{
    [JsonPropertyName("events")]
    public List<RoomEvent>? Events { get; set; }

    [JsonPropertyName("limited")]
    public bool? Limited { get; set; }

    [JsonPropertyName("prev_batch")]
    public string? PrevBatch { get; set; }
}

internal class SyncRooms
{
    [JsonPropertyName("invite")]
    public Dictionary<string, SyncInvitedRoom>? Invites { get; set; }

    [JsonPropertyName("join")]
    public Dictionary<string, SyncJoinedRoom>? Joined { get; set; }

    [JsonPropertyName("knock")]
    public Dictionary<string, SyncKnockedRoom>? Knocks { get; set; }

    [JsonPropertyName("leave")]
    public Dictionary<string, JsonElement>? Leaves { get; set; }
}

internal class SyncInvitedRoom
{
    [JsonPropertyName("invite_state")]
    public InviteState? InviteState { get; set; }
}

internal class SyncKnockedRoom
{
    [JsonPropertyName("knock_state")]
    public InviteState? KnockState { get; set; }
}

internal class InviteState
{
    [JsonPropertyName("events")]
    public List<StrippedStateEvent>? Events { get; set; }
}

internal class StrippedStateEvent
{
    [JsonPropertyName("type")]
    public required string Type { get; set; }

    [JsonPropertyName("state_key")]
    public required string StateKey { get; set; }

    [JsonPropertyName("content")]
    public required JsonElement Content { get; set; }

    [JsonPropertyName("sender")]
    public required string Sender { get; set; }
}

internal class RoomIdResponse
{
    [JsonPropertyName("room_id")]
    public required string RoomId { get; set; }
}

internal class RoomMessagesResponse
{
    [JsonPropertyName("start")]
    public required string Start { get; set; }

    [JsonPropertyName("end")]
    public string? End { get; set; }

    [JsonPropertyName("chunk")]
    public required List<RoomEvent> Chunk { get; set; }

    [JsonPropertyName("state")]
    public List<RoomEvent>? State { get; set; }
}

internal class RelationsResponse
{
    [JsonPropertyName("chunk")]
    public required List<RoomEvent> Chunk { get; set; }

    /// <summary>A token for the next, older page. Absent on the last page.</summary>
    [JsonPropertyName("next_batch")]
    public string? NextBatch { get; set; }

    [JsonPropertyName("prev_batch")]
    public string? PrevBatch { get; set; }
}

internal class RoomMembersResponse
{
    [JsonPropertyName("chunk")]
    public List<RoomEvent>? Chunk { get; set; }
}

internal class EventContextResponse
{
    /// <summary>A token to page backwards from the event with /messages.</summary>
    [JsonPropertyName("start")]
    public string? Start { get; set; }

    [JsonPropertyName("end")]
    public string? End { get; set; }

    [JsonPropertyName("event")]
    public RoomEvent? Event { get; set; }

    [JsonPropertyName("events_before")]
    public List<RoomEvent>? EventsBefore { get; set; }

    [JsonPropertyName("events_after")]
    public List<RoomEvent>? EventsAfter { get; set; }

    [JsonPropertyName("state")]
    public List<RoomEvent>? State { get; set; }
}

internal class SyncJoinedRoom
{
    [JsonPropertyName("summary")]
    public RoomSummary? Summary { get; set; }

    [JsonPropertyName("account_data")]
    public BasicEventList? AccountData { get; set; }

    [JsonPropertyName("ephemeral")]
    public BasicEventList? Ephemeral { get; set; }

    [JsonPropertyName("state")]
    public RoomEventList? State { get; set; }

    [JsonPropertyName("timeline")]
    public SyncTimeline? Timeline { get; set; }

    [JsonPropertyName("unread_notifications")]
    public UnreadNotifications? UnreadNotifications { get; set; }

    [JsonPropertyName("unread_thread_notifications")]
    public Dictionary<string, UnreadNotifications>? UnreadThreadNotifications { get; set; }
}

internal class RoomSummary
{
    [JsonPropertyName("m.heroes")]
    public List<string>? Heroes { get; set; }

    [JsonPropertyName("m.invited_member_count")]
    public int? InvitedMemberCount { get; set; }

    [JsonPropertyName("m.joined_member_count")]
    public int? JoinedMemberCount { get; set; }
}

internal class UnreadNotifications
{
    [JsonPropertyName("highlight_count")]
    public int? HighlightCount { get; set; }
    [JsonPropertyName("notification_count")]
    public int? NotificationCount { get; set; }
}

internal class PresenceResponse
{
    [JsonPropertyName("currently_active")]
    public bool? CurrentlyActive { get; set; }

    [JsonPropertyName("last_active_ago")]
    public long? LastActiveAgo { get; set; }

    [JsonPropertyName("presence")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Presence Presence { get; set; }

    [JsonPropertyName("status_msg")]
    public string? StatusMessage { get; set; }
}

internal class ProfileResponse
{
    [JsonPropertyName("displayname")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("avatar_url")]
    public string? AvatarUrl { get; set; }
}

internal class UploadResponse
{
    [JsonPropertyName("content_uri")]
    public string? ContentUri { get; set; }
}

internal class MediaConfigResponse
{
    [JsonPropertyName("m.upload.size")]
    public long? UploadSize { get; set; }
}

internal class EventIdResponse
{
    [JsonPropertyName("event_id")]
    public required string EventId { get; set; }
}

internal class DevicesResponse
{
    [JsonPropertyName("devices")]
    public List<DeviceResponse> Devices { get; set; } = [];
}

internal class DeviceResponse
{
    [JsonPropertyName("device_id")]
    public required string DeviceId { get; set; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("last_seen_ip")]
    public string? LastSeenIp { get; set; }

    [JsonPropertyName("last_seen_ts")]
    public long? LastSeenTs { get; set; }
}

internal class SearchResponse
{
    [JsonPropertyName("search_categories")]
    public SearchResultCategories? Categories { get; set; }
}

internal class SearchResultCategories
{
    [JsonPropertyName("room_events")]
    public RoomEventsSearchResults? RoomEvents { get; set; }
}

internal class RoomEventsSearchResults
{
    [JsonPropertyName("count")]
    public int? Count { get; set; }

    [JsonPropertyName("highlights")]
    public List<string>? Highlights { get; set; }

    [JsonPropertyName("results")]
    public List<SearchResultItem>? Results { get; set; }

    [JsonPropertyName("next_batch")]
    public string? NextBatch { get; set; }
}

internal class SearchResultItem
{
    [JsonPropertyName("rank")]
    public double? Rank { get; set; }

    [JsonPropertyName("result")]
    public RoomEvent? Result { get; set; }
}

internal class PublicRoomsResponse
{
    [JsonPropertyName("chunk")]
    public List<PublicRoomsChunk>? Chunk { get; set; }

    [JsonPropertyName("next_batch")]
    public string? NextBatch { get; set; }

    [JsonPropertyName("prev_batch")]
    public string? PrevBatch { get; set; }

    [JsonPropertyName("total_room_count_estimate")]
    public int? TotalRoomCountEstimate { get; set; }
}

internal class PublicRoomsChunk
{
    [JsonPropertyName("room_id")]
    public string? RoomId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("topic")]
    public string? Topic { get; set; }

    [JsonPropertyName("avatar_url")]
    public string? AvatarUrl { get; set; }

    [JsonPropertyName("canonical_alias")]
    public string? CanonicalAlias { get; set; }

    [JsonPropertyName("num_joined_members")]
    public int NumJoinedMembers { get; set; }

    [JsonPropertyName("world_readable")]
    public bool WorldReadable { get; set; }

    [JsonPropertyName("guest_can_join")]
    public bool GuestCanJoin { get; set; }

    [JsonPropertyName("join_rule")]
    public string? JoinRule { get; set; }

    [JsonPropertyName("room_type")]
    public string? RoomType { get; set; }
}

internal class RoomSummaryResponse : PublicRoomsChunk
{
    [JsonPropertyName("allowed_room_ids")]
    public List<string>? AllowedRoomIds { get; set; }

    [JsonPropertyName("encryption")]
    public string? Encryption { get; set; }

    [JsonPropertyName("membership")]
    public string? Membership { get; set; }

    [JsonPropertyName("room_version")]
    public string? RoomVersion { get; set; }
}

internal class SpaceHierarchyResponse
{
    [JsonPropertyName("rooms")]
    public List<SpaceHierarchyRoomsChunk>? Rooms { get; set; }

    [JsonPropertyName("next_batch")]
    public string? NextBatch { get; set; }
}

internal class SpaceHierarchyRoomsChunk : RoomSummaryResponse
{
    [JsonPropertyName("children_state")]
    public List<StrippedChildStateEvent>? ChildrenState { get; set; }
}

internal class StrippedChildStateEvent
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("state_key")]
    public string? StateKey { get; set; }

    [JsonPropertyName("content")]
    public JsonElement Content { get; set; }

    [JsonPropertyName("origin_server_ts")]
    public long OriginServerTs { get; set; }
}

internal class RoomAliasesResponse
{
    [JsonPropertyName("aliases")]
    public List<string>? Aliases { get; set; }
}

internal class DirectoryVisibilityResponse
{
    [JsonPropertyName("visibility")]
    public string? Visibility { get; set; }
}

internal class UpgradeRoomResponse
{
    [JsonPropertyName("replacement_room")]
    public required string ReplacementRoom { get; set; }
}

internal class ThreadsResponse
{
    [JsonPropertyName("chunk")]
    public List<RoomEvent>? Chunk { get; set; }

    [JsonPropertyName("next_batch")]
    public string? NextBatch { get; set; }
}

internal class ThreePidsResponse
{
    [JsonPropertyName("threepids")]
    public List<ThreePidEntry>? ThreePids { get; set; }
}

internal class ThreePidEntry
{
    [JsonPropertyName("medium")]
    public required string Medium { get; set; }

    [JsonPropertyName("address")]
    public required string Address { get; set; }

    [JsonPropertyName("validated_at")]
    public long ValidatedAt { get; set; }

    [JsonPropertyName("added_at")]
    public long AddedAt { get; set; }
}

internal class RequestTokenResponse
{
    [JsonPropertyName("sid")]
    public required string Sid { get; set; }

    [JsonPropertyName("submit_url")]
    public string? SubmitUrl { get; set; }
}

internal class SubmitTokenResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }
}

internal class WellKnownSupportResponse
{
    [JsonPropertyName("contacts")]
    public List<WellKnownSupportContact>? Contacts { get; set; }

    [JsonPropertyName("support_page")]
    public string? SupportPage { get; set; }
}

internal class WellKnownSupportContact
{
    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("matrix_id")]
    public string? MatrixId { get; set; }

    [JsonPropertyName("email_address")]
    public string? EmailAddress { get; set; }
}
