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
    public static JoinRule Parse(string? value, JoinRule fallback = JoinRule.Invite) => value switch
    {
        "public" => JoinRule.Public,
        "invite" => JoinRule.Invite,
        "knock" => JoinRule.Knock,
        "restricted" => JoinRule.Restricted,
        "knock_restricted" => JoinRule.KnockRestricted,
        _ => fallback,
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
/// Information about a room before joining it, from <see cref="MatrixClient.GetRoomPreviewAsync"/> or the public room
/// directory (<see cref="MatrixClient.GetPublicRoomsAsync"/>).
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
        => FromChunk(response, defaultJoinRule: JoinRule.Invite, isEncrypted: !string.IsNullOrEmpty(response.Encryption),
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
        => FromChunk(chunk, defaultJoinRule: JoinRule.Public, isEncrypted: null, membership: null, allowedRoomIds: null);

    private static RoomPreview? FromChunk(PublicRoomsChunk chunk, JoinRule defaultJoinRule, bool? isEncrypted,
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
            joinRule: JoinRuleHelper.Parse(chunk.JoinRule, defaultJoinRule),
            roomType: string.IsNullOrWhiteSpace(chunk.RoomType) ? null : chunk.RoomType,
            isWorldReadable: chunk.WorldReadable,
            isEncrypted: isEncrypted,
            membership: membership is { } m && Enum.IsDefined(m) ? m : null,
            allowedRoomIds: allowed);
    }

    public override string ToString() => $"{DisplayName} ({RoomId.Full})";
}

/// <summary>Which kinds of rooms to list from the public room directory.</summary>
public enum PublicRoomKind
{
    All,
    /// <summary>Ordinary chat rooms (without a room type).</summary>
    Rooms,
    Spaces,
}

/// <summary>
/// One page of a server's public room directory. <see cref="GetNextAsync"/> loads the next page.
/// </summary>
public sealed class PublicRoomsPage
{
    private readonly MatrixClient _client;
    private readonly string? _searchTerm;
    private readonly string? _server;
    private readonly PublicRoomKind _kind;
    private readonly int _limit;
    private readonly string? _nextBatch;

    private PublicRoomsPage(MatrixClient client, string? searchTerm, string? server, PublicRoomKind kind, int limit,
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
    public Task<PublicRoomsPage> GetNextAsync(CancellationToken cancellationToken = default)
        => _nextBatch == null
            ? throw new InvalidOperationException("There are no more rooms.")
            : LoadAsync(_client, _searchTerm, _server, _kind, _limit, _nextBatch, cancellationToken);

    internal static Task<PublicRoomsPage> LoadAsync(MatrixClient client, string? searchTerm, string? server, PublicRoomKind kind,
        int limit, string? since, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return FetchAsync(client, searchTerm, server, kind, limit, since, cancellationToken);
    }

    private static async Task<PublicRoomsPage> FetchAsync(MatrixClient client, string? searchTerm, string? server, PublicRoomKind kind,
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
        if (kind == PublicRoomKind.Rooms)
        {
            filter ??= new JsonObject();
            filter["room_types"] = new JsonArray((JsonNode?)null);
        }
        else if (kind == PublicRoomKind.Spaces)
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
        return new PublicRoomsPage(client, searchTerm, server, kind, limit, next, rooms, response.TotalRoomCountEstimate);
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
