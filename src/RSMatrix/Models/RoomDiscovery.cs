using System.Text.Json;
using System.Text.Json.Nodes;
using RSMatrix.Http;

namespace RSMatrix.Models;

/// <summary>Who can join a room, from m.room.join_rules.</summary>
public enum JoinRule
{
    /// <summary>A user must be invited to join. Also used for join rules RSMatrix doesn't know.</summary>
    Invite,
    /// <summary>Anyone can join without an invite.</summary>
    Public,
    /// <summary>A user can ask to join (knock) and wait for a moderator to invite them.</summary>
    Knock,
    /// <summary>Members of the rooms listed in the join rules can join; everyone else needs an invite.</summary>
    Restricted,
    /// <summary>Members of the allowed rooms can join; everyone else can ask to join (knock).</summary>
    KnockRestricted,
}

internal static class JoinRuleHelper
{
    public static JoinRule Parse(string? value) => value switch
    {
        "public" => JoinRule.Public,
        "invite" => JoinRule.Invite,
        "knock" => JoinRule.Knock,
        "restricted" => JoinRule.Restricted,
        "knock_restricted" => JoinRule.KnockRestricted,
        _ => JoinRule.Invite,
    };

    public static string ToProtocolValue(JoinRule joinRule) => joinRule switch
    {
        JoinRule.Public => "public",
        JoinRule.Invite => "invite",
        JoinRule.Knock => "knock",
        JoinRule.Restricted => "restricted",
        JoinRule.KnockRestricted => "knock_restricted",
        _ => throw new ArgumentOutOfRangeException(nameof(joinRule)),
    };
}

/// <summary>
/// Information about a room before joining it, from <see cref="MatrixClient.GetRoomPreviewAsync"/>,
/// <see cref="MatrixClient.BrowseRoomDirectoryAsync"/> or <see cref="MatrixClient.BrowseSpaceAsync"/>.
/// </summary>
public sealed class RoomPreview
{
    internal RoomPreview(MatrixId roomId, string? name, string? topic, string? avatarUrl, MatrixId? canonicalAlias,
        int memberCount, JoinRule joinRule, string? roomType, bool isWorldReadable, bool? isEncrypted,
        Membership? membership, IReadOnlyList<MatrixId> allowedRoomIds)
    {
        RoomId = roomId;
        Name = name;
        Topic = topic;
        AvatarUrl = avatarUrl;
        CanonicalAlias = canonicalAlias;
        MemberCount = memberCount;
        JoinRule = joinRule;
        RoomType = roomType;
        IsWorldReadable = isWorldReadable;
        IsEncrypted = isEncrypted;
        Membership = membership;
        AllowedRoomIds = allowedRoomIds;
        DisplayName = name ?? canonicalAlias?.Full ?? roomId.Full;
    }

    public MatrixId RoomId { get; }

    /// <summary>The name to show: the room's name, else its canonical alias, else its room ID.</summary>
    public string DisplayName { get; }
    public string? Name { get; }
    public string? Topic { get; }
    /// <summary>The room's avatar as an mxc:// URI.</summary>
    public string? AvatarUrl { get; }
    public MatrixId? CanonicalAlias { get; }
    public int MemberCount { get; }
    public JoinRule JoinRule { get; }
    /// <summary>The room's type from m.room.create (like "m.space"), or null for an ordinary room.</summary>
    public string? RoomType { get; }
    public bool IsSpace => RoomType == "m.space";
    /// <summary>Whether anyone can read the room's history without joining.</summary>
    public bool IsWorldReadable { get; }

    /// <summary>
    /// Whether the room is encrypted. Set by <see cref="MatrixClient.GetRoomPreviewAsync"/>; null in public room
    /// directory results, where servers don't report encryption.
    /// </summary>
    public bool? IsEncrypted { get; }

    /// <summary>
    /// The current user's membership in the room, if the server reported it in <see cref="MatrixClient.GetRoomPreviewAsync"/>;
    /// null in public room directory results or when the user has never been in the room.
    /// </summary>
    public Membership? Membership { get; }

    /// <summary>
    /// For <see cref="JoinRule.Restricted"/> and <see cref="JoinRule.KnockRestricted"/> rooms, the rooms whose members
    /// may join directly. Empty otherwise or in directory results.
    /// </summary>
    public IReadOnlyList<MatrixId> AllowedRoomIds { get; }

    internal static RoomPreview? FromSummary(RoomSummaryResponse response)
        => FromChunk(response, isEncrypted: !string.IsNullOrEmpty(response.Encryption),
            membership: ParseMembership(response.Membership), allowedRoomIds: response.AllowedRoomIds);

    private static Membership? ParseMembership(string? value) => value switch
    {
        "invite" => Models.Membership.Invite,
        "join" => Models.Membership.Join,
        "knock" => Models.Membership.Knock,
        "leave" => Models.Membership.Leave,
        "ban" => Models.Membership.Ban,
        _ => null,
    };

    internal static RoomPreview? FromDirectoryEntry(PublicRoomsChunk chunk)
        => FromChunk(chunk, isEncrypted: null, membership: null, allowedRoomIds: null);

    private static RoomPreview? FromChunk(PublicRoomsChunk chunk, bool? isEncrypted,
        Membership? membership, List<string>? allowedRoomIds)
    {
        if (!Models.RoomId.TryParse(chunk.RoomId, out var roomId) || roomId == null)
            return null;
        MatrixId? alias = null;
        if (!string.IsNullOrWhiteSpace(chunk.CanonicalAlias))
            RoomAlias.TryParse(chunk.CanonicalAlias, out alias);
        List<MatrixId> allowed = [];
        foreach (var id in allowedRoomIds ?? [])
        {
            if (Models.RoomId.TryParse(id, out var parsed) && parsed != null)
                allowed.Add(parsed);
        }
        return new RoomPreview(
            roomId: roomId,
            name: string.IsNullOrWhiteSpace(chunk.Name) ? null : chunk.Name,
            topic: string.IsNullOrWhiteSpace(chunk.Topic) ? null : chunk.Topic,
            avatarUrl: string.IsNullOrWhiteSpace(chunk.AvatarUrl) ? null : chunk.AvatarUrl,
            canonicalAlias: alias,
            memberCount: chunk.NumJoinedMembers,
            // Summaries and directory entries default to public, unlike missing m.room.join_rules state.
            joinRule: chunk.JoinRule == null ? JoinRule.Public : JoinRuleHelper.Parse(chunk.JoinRule),
            roomType: string.IsNullOrWhiteSpace(chunk.RoomType) ? null : chunk.RoomType,
            isWorldReadable: chunk.WorldReadable,
            isEncrypted: isEncrypted,
            membership: membership is { } m && Enum.IsDefined(m) ? m : null,
            allowedRoomIds: allowed);
    }

    public override string ToString() => $"{DisplayName} ({RoomId.Full})";
}

/// <summary>Which kinds of rooms to list when browsing a server's room directory.</summary>
public enum RoomDirectoryKind
{
    All,
    /// <summary>Ordinary chat rooms (without a room type).</summary>
    Rooms,
    Spaces,
}

/// <summary>
/// One page of a server's room directory, from <see cref="MatrixClient.BrowseRoomDirectoryAsync"/>.
/// <see cref="GetNextAsync"/> loads the next page.
/// </summary>
public sealed class RoomDirectoryPage
{
    private readonly MatrixClient _client;
    private readonly string? _searchTerm;
    private readonly string? _server;
    private readonly RoomDirectoryKind _kind;
    private readonly int _limit;
    private readonly string? _nextBatch;

    private RoomDirectoryPage(MatrixClient client, string? searchTerm, string? server, RoomDirectoryKind kind, int limit,
        string? nextBatch, IReadOnlyList<RoomPreview> rooms, int? totalEstimate)
    {
        _client = client;
        _searchTerm = searchTerm;
        _server = server;
        _kind = kind;
        _limit = limit;
        _nextBatch = nextBatch;
        Rooms = rooms;
        TotalEstimate = totalEstimate;
    }

    public IReadOnlyList<RoomPreview> Rooms { get; }

    /// <summary>About how many rooms match in total, if the server gave an estimate.</summary>
    public int? TotalEstimate { get; }

    public bool HasMore => _nextBatch != null;

    /// <summary>Loads the next page. Throws <see cref="InvalidOperationException"/> without <see cref="HasMore"/>.</summary>
    public Task<RoomDirectoryPage> GetNextAsync(CancellationToken cancellationToken = default)
        => _nextBatch == null
            ? throw new InvalidOperationException("There are no more rooms.")
            : LoadAsync(_client, _searchTerm, _server, _kind, _limit, _nextBatch, cancellationToken);

    internal static Task<RoomDirectoryPage> LoadAsync(MatrixClient client, string? searchTerm, string? server, RoomDirectoryKind kind,
        int limit, string? since, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return FetchAsync(client, searchTerm, server, kind, limit, since, cancellationToken);
    }

    private static async Task<RoomDirectoryPage> FetchAsync(MatrixClient client, string? searchTerm, string? server, RoomDirectoryKind kind,
        int limit, string? since, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["limit"] = limit };
        if (since != null)
            body["since"] = since;
        JsonObject? filter = null;
        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            filter ??= new JsonObject();
            filter["generic_search_term"] = searchTerm;
        }
        if (kind == RoomDirectoryKind.Rooms)
        {
            filter ??= new JsonObject();
            filter["room_types"] = new JsonArray((JsonNode?)null);
        }
        else if (kind == RoomDirectoryKind.Spaces)
        {
            filter ??= new JsonObject();
            filter["room_types"] = new JsonArray("m.space");
        }
        if (filter != null)
            body["filter"] = filter;

        var response = await MatrixHelper.PostPublicRoomsAsync(client.HttpClientParameters, body, server, cancellationToken)
            .ConfigureAwait(false);
        var rooms = (response.Chunk ?? [])
            .Select(RoomPreview.FromDirectoryEntry)
            .OfType<RoomPreview>()
            .ToList();
        var next = rooms.Count > 0 && !string.IsNullOrEmpty(response.NextBatch) ? response.NextBatch : null;
        return new RoomDirectoryPage(client, searchTerm, server, kind, limit, next, rooms, response.TotalRoomCountEstimate);
    }
}

/// <summary>
/// A room or subspace listed in a space, returned by <see cref="MatrixClient.BrowseSpaceAsync"/> or
/// <see cref="Room.BrowseSpaceAsync"/>. Covers rooms the user hasn't joined yet as well as joined ones.
/// </summary>
public sealed class SpaceDirectoryEntry
{
    private readonly MatrixClient _client;

    internal SpaceDirectoryEntry(MatrixClient client, RoomPreview room, MatrixId parentSpaceId, bool isSuggested,
        IReadOnlyList<string> via)
    {
        _client = client;
        Room = room;
        ParentSpaceId = parentSpaceId;
        IsSuggested = isSuggested;
        Via = via;
    }

    public RoomPreview Room { get; }

    /// <summary>The space or subspace that directly lists this entry.</summary>
    public MatrixId ParentSpaceId { get; }

    /// <summary>Whether the parent space marks this room as suggested for new members.</summary>
    public bool IsSuggested { get; }

    /// <summary>Servers the parent space recommends joining through.</summary>
    public IReadOnlyList<string> Via { get; }

    /// <summary>Whether the current user is already in this room or space.</summary>
    public bool IsJoined => (_client.KnownRooms.TryGetValue(Room.RoomId.Full, out var known) && known.IsJoined)
        || Room.Membership == Membership.Join;

    /// <summary>
    /// The room that continues this one after an upgrade, or null. Available when this room was synced in the current
    /// session (joined, or left during this session) and has an m.room.tombstone. Stays null when the room wasn't
    /// upgraded, or when this client has no synced state for it (such as an unjoined room, since the space hierarchy
    /// API omits tombstones).
    /// </summary>
    public MatrixId? ReplacementRoomId
        => _client.KnownRooms.TryGetValue(Room.RoomId.Full, out var known) ? known.ReplacementRoomId : null;

    /// <summary>
    /// Whether this room was upgraded and the current user is joined to its replacement
    /// (<see cref="Models.Room.IsReplaced"/>). True only when this room was synced in the current session with a
    /// tombstone and the user is joined to the replacement room whose m.room.create names this one as predecessor;
    /// false otherwise, including for rooms this client hasn't synced.
    /// </summary>
    public bool IsReplaced
        => _client.KnownRooms.TryGetValue(Room.RoomId.Full, out var known) && known.IsReplaced;

    /// <summary>Joins this room or subspace through its <see cref="Via"/> servers and returns it once synced.</summary>
    public Task<Room> JoinAsync(CancellationToken cancellationToken = default)
        => _client.JoinAndWaitAsync(Room.RoomId, Via, cancellationToken);

    public override string ToString() => Room.ToString();
}

/// <summary>
/// One page of rooms and subspaces listed in a space on the server, from <see cref="MatrixClient.BrowseSpaceAsync"/> or
/// <see cref="Room.BrowseSpaceAsync"/>. Use <see cref="Room.ChildRooms"/> and <see cref="Room.Subspaces"/> for rooms
/// the user is already in. <see cref="GetNextAsync"/> loads the next page.
/// </summary>
public sealed class SpaceDirectoryPage
{
    private sealed record ChildLink(MatrixId ParentSpaceId, bool IsSuggested, IReadOnlyList<string> Via);

    private readonly MatrixClient _client;
    private readonly MatrixId _spaceId;
    private readonly int? _maxDepth;
    private readonly bool _suggestedOnly;
    private readonly int _limit;
    private readonly string? _nextBatch;
    private readonly Dictionary<string, ChildLink> _links;

    private SpaceDirectoryPage(MatrixClient client, MatrixId spaceId, int? maxDepth, bool suggestedOnly, int limit,
        string? nextBatch, IReadOnlyList<SpaceDirectoryEntry> rooms, Dictionary<string, ChildLink> links)
    {
        _client = client;
        _spaceId = spaceId;
        _maxDepth = maxDepth;
        _suggestedOnly = suggestedOnly;
        _limit = limit;
        _nextBatch = nextBatch;
        Rooms = rooms;
        _links = links;
    }

    /// <summary>Rooms and subspaces inside the space on this page, without the browsed root space itself.</summary>
    public IReadOnlyList<SpaceDirectoryEntry> Rooms { get; }

    public bool HasMore => _nextBatch != null;

    /// <summary>Loads the next page. Throws <see cref="InvalidOperationException"/> without <see cref="HasMore"/>.</summary>
    public Task<SpaceDirectoryPage> GetNextAsync(CancellationToken cancellationToken = default)
        => _nextBatch == null
            ? throw new InvalidOperationException("There are no more rooms.")
            : FetchAsync(_client, _spaceId, _maxDepth, _suggestedOnly, _limit, _nextBatch, _links, cancellationToken);

    internal static Task<SpaceDirectoryPage> LoadAsync(MatrixClient client, MatrixId spaceId, int? maxDepth,
        bool suggestedOnly, int limit, CancellationToken cancellationToken)
    {
        MatrixId.RequireKind(spaceId, IdKind.Room);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (maxDepth < 0)
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "Depth cannot be negative.");
        return FetchAsync(client, spaceId, maxDepth, suggestedOnly, limit, from: null,
            new Dictionary<string, ChildLink>(StringComparer.Ordinal), cancellationToken);
    }

    private static async Task<SpaceDirectoryPage> FetchAsync(MatrixClient client, MatrixId spaceId, int? maxDepth,
        bool suggestedOnly, int limit, string? from, Dictionary<string, ChildLink> inheritedLinks,
        CancellationToken cancellationToken)
    {
        var response = await MatrixHelper.GetSpaceHierarchyAsync(client.HttpClientParameters, spaceId, maxDepth,
            suggestedOnly, limit, from, cancellationToken).ConfigureAwait(false);
        var links = new Dictionary<string, ChildLink>(inheritedLinks, StringComparer.Ordinal);
        var entries = new List<SpaceDirectoryEntry>();
        foreach (var chunk in response.Rooms ?? [])
        {
            var preview = RoomPreview.FromSummary(chunk);
            if (preview == null)
                continue;
            RecordChildLinks(preview.RoomId, chunk.ChildrenState, links);
            if (preview.RoomId.Equals(spaceId))
                continue;
            var link = links.GetValueOrDefault(preview.RoomId.Full);
            entries.Add(new SpaceDirectoryEntry(client, preview, link?.ParentSpaceId ?? spaceId,
                link?.IsSuggested ?? false, link?.Via ?? []));
        }
        var next = response.Rooms is { Count: > 0 } && !string.IsNullOrEmpty(response.NextBatch) ? response.NextBatch : null;
        return new SpaceDirectoryPage(client, spaceId, maxDepth, suggestedOnly, limit, next, entries, links);
    }

    private static void RecordChildLinks(MatrixId parentSpaceId, List<StrippedChildStateEvent>? childrenState,
        Dictionary<string, ChildLink> links)
    {
        if (childrenState == null)
            return;
        foreach (var ev in childrenState)
        {
            if (ev?.Type != "m.space.child" || string.IsNullOrEmpty(ev.StateKey) || ev.Content.ValueKind != JsonValueKind.Object)
                continue;
            var via = ReadVia(ev.Content);
            if (via.Count == 0)
                continue;
            var suggested = ev.Content.TryGetProperty("suggested", out var suggestedValue)
                && suggestedValue.ValueKind == JsonValueKind.True;
            links[ev.StateKey] = new ChildLink(parentSpaceId, suggested, via);
        }
    }

    internal static List<string> ReadVia(JsonElement content)
    {
        var result = new List<string>();
        if (!content.TryGetProperty("via", out var via) || via.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var server in via.EnumerateArray())
        {
            if (server.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(server.GetString()))
                result.Add(server.GetString()!);
        }
        return result;
    }
}

/// <summary>
/// A room the current user knocked on and is waiting to be invited to. Listed in <see cref="MatrixClient.KnockedRooms"/>;
/// details come from the stripped state the server sends in the sync's knock section.
/// </summary>
public sealed class KnockedRoom
{
    private readonly MatrixClient _client;

    internal KnockedRoom(MatrixClient client, MatrixId roomId, string? name, string? topic, string? avatarUrl,
        MatrixId? canonicalAlias, bool isEncrypted, bool isSpace)
    {
        _client = client;
        RoomId = roomId;
        Name = name;
        Topic = topic;
        AvatarUrl = avatarUrl;
        CanonicalAlias = canonicalAlias;
        IsEncrypted = isEncrypted;
        IsSpace = isSpace;
        DisplayName = name ?? canonicalAlias?.Full ?? roomId.Full;
    }

    public MatrixId RoomId { get; }

    /// <summary>The name to show: the room's name, else its canonical alias, else its room ID.</summary>
    public string DisplayName { get; }
    public string? Name { get; }
    public string? Topic { get; }
    /// <summary>The room's avatar as an mxc:// URI.</summary>
    public string? AvatarUrl { get; }
    public MatrixId? CanonicalAlias { get; }
    public bool IsEncrypted { get; }
    public bool IsSpace { get; }

    /// <summary>Withdraws the knock and returns once the sync removed it from <see cref="MatrixClient.KnockedRooms"/>.</summary>
    public async Task WithdrawAsync(CancellationToken cancellationToken = default)
    {
        await MatrixHelper.PostLeaveRoomAsync(_client.HttpClientParameters, RoomId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await _client.WaitForSyncAsync(() => !_client.KnockedRoomsById.ContainsKey(RoomId.Full), cancellationToken)
            .ConfigureAwait(false);
    }

    internal bool HasSameInfoAs(KnockedRoom other)
        => DisplayName == other.DisplayName && Name == other.Name && Topic == other.Topic && AvatarUrl == other.AvatarUrl
            && Equals(CanonicalAlias, other.CanonicalAlias) && IsEncrypted == other.IsEncrypted && IsSpace == other.IsSpace;

    public override string ToString() => $"Knocked on {DisplayName} ({RoomId.Full})";
}
