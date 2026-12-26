using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

internal sealed record TestRoom(string RoomId, string Name, bool IsEncrypted = false, bool IsDirect = false,
    int NotificationCount = 0, int MentionCount = 0, bool HasUnread = false, int JoinedMemberCount = 0, int InvitedMemberCount = 0)
{
    public string? Topic { get; init; }
    public string? AvatarUrl { get; init; }
    public string? Alias { get; init; }
    public string RoomVersion { get; init; } = "1";
    public bool IsUpgraded { get; init; }
    public bool IsFavourite { get; init; }
    public bool IsServerNoticeRoom { get; init; }
    public RoomPowerLevels? PowerLevels { get; init; }
    public bool CanInvite { get; init; } = true;
    public IReadOnlyList<string> RestrictedEvents { get; init; } = [];
    public IReadOnlyList<string> PinnedMessageIds { get; init; } = [];
    public IReadOnlyList<ChatUser> Members { get; init; } = [];
    public JoinRule JoinRule { get; init; } = JoinRule.Invite;
    public HistoryVisibility HistoryVisibility { get; init; }
    public RoomNotificationMode NotificationMode { get; init; }
    public RoomNotificationMode DefaultNotificationMode { get; init; } = RoomNotificationMode.AllMessages;
    public IReadOnlyDictionary<string, UnreadCount>? ThreadUnreadCounts { get; init; }

    internal Room Apply(ChatViewModel chat)
    {
        var session = (TestChatSession)chat.Session;
        var room = session.Context.Room(RoomId);
        room.IsJoined = true;
        room.Name = Name;
        room.Topic = Topic;
        room.AvatarUrl = AvatarUrl;
        room.CanonicalAlias = Alias == null ? null : RoomAlias.Parse(Alias);
        room.IsDirect = IsDirect;
        room.HasEncryptionState = IsEncrypted;
        room.HasFavouriteTag = IsFavourite;
        room.IsServerNoticeRoom = IsServerNoticeRoom;
        room.ReplacementRoomId = IsUpgraded ? Models.RoomId.Parse("!replacement:example.org") : null;
        room.JoinedMemberCount = JoinedMemberCount;
        room.InvitedMemberCount = InvitedMemberCount;
        room.UsersMap = room.UsersMap.Clear();
        foreach (var member in Members)
        {
            var user = room.Client.GetOrAddUser(UserId.Parse(member.UserId));
            user.EncryptionNotice = session.GetUserEncryption(member.UserId)?.Notice is { } notice
                ? new UserEncryptionNotice(notice.Kind == ChatUserEncryptionNoticeKind.VerifiedIdentityChanged
                    ? UserEncryptionNoticeKind.VerifiedIdentityChanged : UserEncryptionNoticeKind.IdentityChanged, notice.Message)
                : null;
            var joined = room.Client.GetOrAddUser(user, room);
            joined.Membership = Membership.Join;
            joined.RoomName = member.DisplayName;
            joined.AvatarUrl = member.AvatarUrl;
        }

        room.ReadState.Clear();
        room.ReadState.MainNotificationCount = NotificationCount;
        room.ReadState.MainMentionCount = MentionCount;
        if (HasUnread)
            room.ReadState.Add("$unread", isOwn: false, isMessage: true, isThreadReply: false);
        room.ReadState.SetThreadUnreadCounts(ThreadUnreadCounts?.ToDictionary(pair => pair.Key, pair => new UnreadNotifications
        {
            NotificationCount = pair.Value.NotificationCount,
            HighlightCount = pair.Value.MentionCount,
        }));
        if (room.NotificationMode != NotificationMode || room.DefaultNotificationMode != DefaultNotificationMode)
            SetPushRules(room);

        if (PowerLevels?.Creators.SingleOrDefault() is { } creator)
            SetState("m.room.create", new { room_version = "12" }, creator.Full);
        else
            SetState("m.room.create", new { room_version = RoomVersion });
        SetState("m.room.power_levels", PowerLevels != null ? PowerLevels.ToContent() : new
        {
            users = new Dictionary<string, int> { [room.Client.CurrentUser.UserId.Full] = 50 },
            events = RestrictedEvents.ToDictionary(type => type, _ => 100),
            invite = CanInvite ? 0 : 100,
        });
        SetState("m.room.join_rules", new { join_rule = JoinRuleHelper.ToProtocolValue(JoinRule) });
        SetState("m.room.history_visibility", new { history_visibility = JsonNamingPolicy.SnakeCaseLower.ConvertName(HistoryVisibility.ToString()) });
        SetState("m.room.pinned_events", new { pinned = PinnedMessageIds });
        return room;

        void SetState(string type, object content, string? sender = null)
        {
            var state = new RoomStateEvent(new RoomEvent
            {
                Type = type, StateKey = "", EventId = "$" + type, Sender = sender ?? room.Client.CurrentUser.UserId.Full,
                OriginServerTs = 0, Content = JsonSerializer.SerializeToElement(content),
            });
            room.StateEventsMap = room.StateEventsMap.SetItem((type, ""), state);
        }
    }

    private void SetPushRules(Room room)
    {
        var modes = room.Client.Rooms.ToDictionary(r => r.RoomId.Full, r => r.NotificationMode);
        modes[RoomId] = NotificationMode;
        room.Client.PushRules = PushRules.Read(JsonSerializer.SerializeToElement(new
        {
            global = new
            {
                room = modes.Where(p => p.Value is RoomNotificationMode.AllMessages or RoomNotificationMode.MentionsOnly)
                    .Select(p => new { rule_id = p.Key, actions = p.Value == RoomNotificationMode.AllMessages ? new[] { "notify" } : [] }),
                @override = modes.Where(p => p.Value == RoomNotificationMode.Mute).Select(p => new
                {
                    rule_id = p.Key,
                    conditions = new[] { new { kind = "event_match", key = "room_id", pattern = p.Key } },
                }),
                underride = new[]
                {
                    new { rule_id = ".m.rule.message", actions = DefaultNotificationMode == RoomNotificationMode.AllMessages ? new[] { "notify" } : [] },
                },
            },
        }));
    }
}

internal static class TestRoomExtensions
{
    public static void Join(this ChatViewModel chat, TestRoom room, ChatMessage? latest = null)
        => chat.Apply(new RoomJoined(room.Apply(chat), latest == null ? null : latest with { RoomId = room.RoomId }));

    public static void UpdateRoom(this ChatViewModel chat, TestRoom room)
        => chat.Apply(new RoomUpdated(room.Apply(chat)));

    public static void Receive(this ChatViewModel chat, TestRoom room, ChatMessage message)
    {
        if (!chat.Rooms.Any(r => r.RoomId == room.RoomId))
            chat.Join(room);
        chat.Apply(new MessageReceived(message with { RoomId = room.RoomId }));
    }

    public static ChatSpaceInfo Space(this ChatViewModel chat, string id, string name, IReadOnlyList<string> rooms,
        IReadOnlyList<string>? subspaces = null, IReadOnlyList<string>? parentSpaces = null)
    {
        var space = new TestRoom(id, name).Apply(chat);
        space.IsSpace = true;
        return new ChatSpaceInfo(space, rooms, subspaces ?? [], parentSpaces ?? []);
    }
}
