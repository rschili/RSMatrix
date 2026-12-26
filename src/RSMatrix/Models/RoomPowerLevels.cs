using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RSMatrix.Models;

/// <summary>
/// A room's power levels from m.room.power_levels, with the spec's defaults filled in. Each member has a level, and
/// each action needs a minimum level. To change them, save an edited copy through <see cref="Room.SetPowerLevelsAsync"/>:
/// <code>await room.SetPowerLevelsAsync(room.PowerLevels with { Invite = 50 });</code>
/// </summary>
public sealed record RoomPowerLevels
{
    /// <summary>Levels of the users listed by ID. Everyone else has <see cref="UsersDefault"/>.</summary>
    public ImmutableDictionary<MatrixId, long> Users { get; init; } = ImmutableDictionary<MatrixId, long>.Empty;
    public long UsersDefault { get; init; }
    /// <summary>The level to send messages, reactions and other events that aren't state.</summary>
    public long EventsDefault { get; init; }
    /// <summary>The level to change room settings (state events).</summary>
    public long StateDefault { get; init; } = 50;
    /// <summary>Levels for single event types, overriding <see cref="EventsDefault"/> and <see cref="StateDefault"/>.</summary>
    public ImmutableDictionary<string, long> Events { get; init; } = ImmutableDictionary<string, long>.Empty.WithComparers(StringComparer.Ordinal);
    public long Invite { get; init; }
    public long Kick { get; init; } = 50;
    public long Ban { get; init; } = 50;
    /// <summary>The level to delete messages of other users.</summary>
    public long Redact { get; init; } = 50;
    /// <summary>The level to notify everyone in the room with @room.</summary>
    public long RoomNotification { get; init; } = 50;

    /// <summary>
    /// The room's creators in room version 12 and later. They aren't listed in <see cref="Users"/>, rank above every
    /// level, and nobody can change that. Empty in older rooms, where creators are ordinary users.
    /// </summary>
    public ImmutableHashSet<MatrixId> Creators { get; internal init; } = ImmutableHashSet<MatrixId>.Empty;

    /// <summary>The event's content, so saving keeps fields this type doesn't hold.</summary>
    internal JsonElement? Content { get; init; }

    /// <summary>The user's level. Creators get <see cref="long.MaxValue"/>, above any level a room can set.</summary>
    public long GetLevel(MatrixId userId)
    {
        ArgumentNullException.ThrowIfNull(userId);
        if (Creators.Contains(userId))
            return long.MaxValue;
        return Users.TryGetValue(userId, out var level) ? level : UsersDefault;
    }

    /// <summary>
    /// The user's role, named as the spec suggests: admins may change power levels, moderators may change room
    /// settings (<see cref="StateDefault"/>).
    /// </summary>
    public RoomRole GetRole(MatrixId userId)
    {
        ArgumentNullException.ThrowIfNull(userId);
        if (Creators.Contains(userId))
            return RoomRole.Creator;
        var level = GetLevel(userId);
        if (level >= GetRequiredLevel("m.room.power_levels", isState: true))
            return RoomRole.Admin;
        return level >= StateDefault ? RoomRole.Moderator : RoomRole.User;
    }

    /// <summary>
    /// The configured power level for sending this event type. Without an explicit level, state events use
    /// <see cref="StateDefault"/> and other events use <see cref="EventsDefault"/>.
    /// </summary>
    public long GetRequiredLevel(string eventType, bool isState)
        => Events.TryGetValue(eventType, out var level) ? level : isState ? StateDefault : EventsDefault;

    internal bool CanSendState(MatrixId userId, string eventType)
        => GetLevel(userId) >= GetRequiredLevel(eventType, isState: true);

    /// <param name="isEncrypted">Messages and reactions in encrypted rooms are sent as m.room.encrypted, so that type's level counts.</param>
    internal RoomPermissions GetPermissions(MatrixId userId, bool isEncrypted)
    {
        var level = GetLevel(userId);
        bool May(string eventType, bool isState = false) => level >= GetRequiredLevel(eventType, isState);
        return new RoomPermissions
        {
            SendMessages = May(isEncrypted ? "m.room.encrypted" : "m.room.message"),
            SendReactions = May(isEncrypted ? "m.room.encrypted" : "m.reaction"),
            Invite = level >= Invite,
            DeleteOthersMessages = level >= Redact && May("m.room.redaction"),
            EnableEncryption = May("m.room.encryption", isState: true),
            ChangePowerLevels = May("m.room.power_levels", isState: true),
            ChangeHistoryVisibility = May("m.room.history_visibility", isState: true),
            ChangeJoinRules = May("m.room.join_rules", isState: true),
            PinMessages = May("m.room.pinned_events", isState: true),
            ChangeName = May("m.room.name", isState: true),
            ChangeTopic = May("m.room.topic", isState: true),
            ChangeAvatar = May("m.room.avatar", isState: true),
            ChangeCanonicalAlias = May("m.room.canonical_alias", isState: true),
            Upgrade = May("m.room.tombstone", isState: true),
            ManageSpaceChildren = May("m.space.child", isState: true),
            PowerLevels = this,
            OwnLevel = level,
        };
    }

    /// <summary>
    /// Reads the levels from the room's state. Without a power levels event, the creator has 100 in rooms before
    /// version 12. Values that aren't integers fall back to the defaults; rooms before version 10 may hold them as strings.
    /// </summary>
    internal static RoomPowerLevels Read(RoomStateEvent? powerLevels, RoomStateEvent? create)
    {
        var creators = ReadCreators(create);
        if (powerLevels == null)
        {
            if (creators.IsEmpty && create != null && UserId.TryParse(LegacyCreator(create), out var creatorId) && creatorId != null)
                return new RoomPowerLevels { Users = ImmutableDictionary<MatrixId, long>.Empty.Add(creatorId, 100) };
            return new RoomPowerLevels { Creators = creators };
        }

        var content = powerLevels.Content;
        var defaults = new RoomPowerLevels();
        long Level(string name, long fallback) => content.TryGetProperty(name, out var value) && ReadLevel(value) is { } level ? level : fallback;
        var notifications = content.TryGetProperty("notifications", out var n) && n.ValueKind == JsonValueKind.Object ? n : (JsonElement?)null;
        return new RoomPowerLevels
        {
            Users = ReadUserLevels(content, "users").RemoveRange(creators),
            UsersDefault = Level("users_default", defaults.UsersDefault),
            EventsDefault = Level("events_default", defaults.EventsDefault),
            StateDefault = Level("state_default", defaults.StateDefault),
            Events = ReadLevels(content, "events"),
            Invite = Level("invite", defaults.Invite),
            Kick = Level("kick", defaults.Kick),
            Ban = Level("ban", defaults.Ban),
            Redact = Level("redact", defaults.Redact),
            RoomNotification = notifications is { } room && room.TryGetProperty("room", out var value) && ReadLevel(value) is { } level
                ? level : defaults.RoomNotification,
            Creators = creators,
            Content = content,
        };
    }

    /// <summary>The content to send, starting from the event's content so fields this type doesn't hold stay.</summary>
    internal JsonObject ToContent()
    {
        var content = Content is { ValueKind: JsonValueKind.Object } existing ? JsonObject.Create(existing)! : [];
        content["users"] = new JsonObject(Users.OrderBy(pair => pair.Key.Full, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key.Full, (JsonNode?)pair.Value)));
        content["users_default"] = UsersDefault;
        content["events_default"] = EventsDefault;
        content["state_default"] = StateDefault;
        content["events"] = new JsonObject(Events.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
        content["invite"] = Invite;
        content["kick"] = Kick;
        content["ban"] = Ban;
        content["redact"] = Redact;
        if (content["notifications"] is JsonObject notifications)
            notifications["room"] = RoomNotification;
        else
            content["notifications"] = new JsonObject { ["room"] = RoomNotification };
        return content;
    }

    private static ImmutableDictionary<MatrixId, long> ReadUserLevels(JsonElement content, string name)
    {
        var levels = ImmutableDictionary.CreateBuilder<MatrixId, long>();
        if (content.TryGetProperty(name, out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in map.EnumerateObject())
            {
                if (UserId.TryParse(entry.Name, out var userId) && userId != null && ReadLevel(entry.Value) is { } level)
                    levels[userId] = level;
            }
        }
        return levels.ToImmutable();
    }

    private static ImmutableDictionary<string, long> ReadLevels(JsonElement content, string name)
    {
        var levels = ImmutableDictionary.CreateBuilder<string, long>(StringComparer.Ordinal);
        if (content.TryGetProperty(name, out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in map.EnumerateObject())
            {
                if (ReadLevel(entry.Value) is { } level)
                    levels[entry.Name] = level;
            }
        }
        return levels.ToImmutable();
    }

    private static long? ReadLevel(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out var level) => level,
        JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var level) => level,
        _ => null,
    };

    /// <summary>The sender of the create event and its additional_creators, in room version 12 and later.</summary>
    private static ImmutableHashSet<MatrixId> ReadCreators(RoomStateEvent? create)
    {
        var creators = ImmutableHashSet.CreateBuilder<MatrixId>();
        if (create == null || !HasCreatorsAboveLevels(create.Content))
            return creators.ToImmutable();
        if (UserId.TryParse(create.Sender, out var sender) && sender != null)
            creators.Add(sender);
        if (create.Content.TryGetProperty("additional_creators", out var additional) && additional.ValueKind == JsonValueKind.Array)
        {
            foreach (var userId in additional.EnumerateArray())
            {
                if (userId.ValueKind == JsonValueKind.String && UserId.TryParse(userId.GetString(), out var parsed) && parsed != null)
                    creators.Add(parsed);
            }
        }
        return creators.ToImmutable();
    }

    private static bool HasCreatorsAboveLevels(JsonElement createContent)
        => createContent.TryGetProperty("room_version", out var version) && version.ValueKind == JsonValueKind.String &&
            int.TryParse(version.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 12;

    /// <summary>The creator before room version 12: the content's creator field until version 10, the sender since 11.</summary>
    private static string LegacyCreator(RoomStateEvent create)
        => create.Content.TryGetProperty("creator", out var creator) && creator.ValueKind == JsonValueKind.String ? creator.GetString()! : create.Sender;

    public bool Equals(RoomPowerLevels? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;
        return UsersDefault == other.UsersDefault
            && EventsDefault == other.EventsDefault
            && StateDefault == other.StateDefault
            && Invite == other.Invite
            && Kick == other.Kick
            && Ban == other.Ban
            && Redact == other.Redact
            && RoomNotification == other.RoomNotification
            && DictionariesEqual(Users, other.Users)
            && DictionariesEqual(Events, other.Events)
            && SetsEqual(Creators, other.Creators);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(UsersDefault);
        hash.Add(EventsDefault);
        hash.Add(StateDefault);
        hash.Add(Invite);
        hash.Add(Kick);
        hash.Add(Ban);
        hash.Add(Redact);
        hash.Add(RoomNotification);
        hash.Add(HashDictionary(Users));
        hash.Add(HashDictionary(Events));
        hash.Add(HashSet(Creators));
        return hash.ToHashCode();
    }

    private static bool DictionariesEqual<TKey, TValue>(ImmutableDictionary<TKey, TValue>? left, ImmutableDictionary<TKey, TValue>? right)
        where TKey : notnull
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left == null || right == null || left.Count != right.Count)
            return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var otherValue) || !EqualityComparer<TValue>.Default.Equals(value, otherValue))
                return false;
        }
        return true;
    }

    private static bool SetsEqual(ImmutableHashSet<MatrixId>? left, ImmutableHashSet<MatrixId>? right)
        => ReferenceEquals(left, right) || (left != null && right != null && left.Count == right.Count && left.SetEquals(right));

    private static int HashDictionary<TKey, TValue>(ImmutableDictionary<TKey, TValue>? dictionary) where TKey : notnull
    {
        if (dictionary == null)
            return 0;
        var combined = dictionary.Count;
        foreach (var (key, value) in dictionary)
            combined ^= HashCode.Combine(key, value);
        return combined;
    }

    private static int HashSet(ImmutableHashSet<MatrixId>? set)
    {
        if (set == null)
            return 0;
        var combined = set.Count;
        foreach (var item in set)
            combined ^= item.GetHashCode();
        return combined;
    }
}

/// <summary>Names for ranges of power levels, as the spec suggests. In order, so roles can be compared.</summary>
public enum RoomRole
{
    User,
    /// <summary>May change room settings (<see cref="RoomPowerLevels.StateDefault"/>).</summary>
    Moderator,
    /// <summary>May change power levels.</summary>
    Admin,
    /// <summary>Created the room, in room version 12 and later. Ranks above everyone and can't be demoted.</summary>
    Creator,
}

/// <summary>
/// What a user may do in a room under its power levels. Apps use it to hide what the user may not do. Actions on
/// other members also depend on their level: only people with a lower level can be kicked or banned.
/// </summary>
public sealed record RoomPermissions
{
    internal RoomPermissions() { }

    public bool SendMessages { get; init; }
    public bool SendReactions { get; init; }
    public bool Invite { get; init; }
    public bool DeleteOthersMessages { get; init; }
    public bool EnableEncryption { get; init; }
    public bool ChangePowerLevels { get; init; }
    public bool ChangeHistoryVisibility { get; init; }
    public bool ChangeJoinRules { get; init; }
    public bool PinMessages { get; init; }
    public bool ChangeName { get; init; }
    public bool ChangeTopic { get; init; }
    public bool ChangeAvatar { get; init; }
    public bool ChangeCanonicalAlias { get; init; }
    public bool Upgrade { get; init; }
    public bool ManageSpaceChildren { get; init; }

    internal RoomPowerLevels PowerLevels { get; init; } = new();
    internal long OwnLevel { get; init; }

    /// <summary>Whether the user may remove this member from the room, or withdraw their invite.</summary>
    public bool CanKick(MatrixId userId) => OwnLevel >= PowerLevels.Kick && Outranks(userId);

    /// <summary>Whether the user may ban this person. Works for people outside the room too.</summary>
    public bool CanBan(MatrixId userId) => OwnLevel >= PowerLevels.Ban && Outranks(userId);

    /// <summary>Whether the user may lift this person's ban, which takes the kick and the ban level.</summary>
    public bool CanUnban(MatrixId userId) => CanKick(userId) && OwnLevel >= PowerLevels.Ban;

    private bool Outranks(MatrixId userId)
    {
        ArgumentNullException.ThrowIfNull(userId);
        return PowerLevels.GetLevel(userId) < OwnLevel;
    }
}
