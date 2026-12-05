using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class PinnedMessagesTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Server = new("@server:example.org", "Server");
    private static readonly DateTimeOffset Noon = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly ChatRoomInfo General = new("!general:example.org", "General", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo NoticesRoom = new("!notices:example.org", "Server Notices", IsEncrypted: false, IsDirect: false)
    {
        IsServerNoticeRoom = true,
    };

    private static ChatMessage Message(string roomId, string eventId, string body, ChatMessageKind kind = ChatMessageKind.Text,
        bool isDeleted = false, string? threadRootId = null, ChatServerNotice? serverNotice = null)
        => new(roomId, eventId, kind == ChatMessageKind.ServerNotice ? Server : Alice, Noon, kind,
            isDeleted ? "" : body, isDeleted ? MessageDocument.Empty : PlainTextParser.Parse(body),
            IsEncrypted: false, ThreadRootId: threadRootId, IsDeleted: isDeleted, ServerNotice: serverNotice);

    private sealed class PinnedSession : TestChatSession
    {
        public Dictionary<(string RoomId, string EventId), ChatMessage> Messages { get; } = [];
        public List<(string RoomId, string EventId)> Pinned { get; } = [];
        public List<(string RoomId, string EventId)> Unpinned { get; } = [];
        public List<(string RoomId, string EventId)> JumpedTo { get; } = [];

        public override Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => Task.FromResult(Messages.GetValueOrDefault((roomId, eventId)));

        public override Task PinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        {
            Pinned.Add((roomId, eventId));
            return Task.CompletedTask;
        }

        public override Task UnpinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        {
            Unpinned.Add((roomId, eventId));
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<ChatMessage>> LoadMessagesAroundAsync(string roomId, string eventId, int limit,
            CancellationToken cancellationToken)
        {
            JumpedTo.Add((roomId, eventId));
            return Task.FromResult<IReadOnlyList<ChatMessage>>(
                Messages.TryGetValue((roomId, eventId), out var message) ? [message] : []);
        }
    }

    [Test]
    public async Task OpeningPopup_LoadsPinnedMessagesNewestFirst_AndSkipsUnreadable()
    {
        var session = new PinnedSession();
        session.Messages[(General.RoomId, "$first")] = Message(General.RoomId, "$first", "First pin");
        session.Messages[(General.RoomId, "$second")] = Message(General.RoomId, "$second", "Second pin");
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(General with { PinnedMessageIds = ["$first", "$missing", "$second"] }, null));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.PinnedMessages.ToggleCommand.Execute(null);
        await WaitUntil(() => !chat.PinnedMessages.IsLoading);

        await Assert.That(chat.PinnedMessages.IsOpen).IsTrue();
        await Assert.That(chat.PinnedMessages.Items.Select(i => i.EventId).ToList())
            .IsEquivalentTo(["$second", "$first"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.Rooms.Single().PinnedCount).IsEqualTo(3);
    }

    [Test]
    public async Task DeletedPins_ShowOnlyForUsersWhoCanUnpin()
    {
        var session = new PinnedSession();
        session.Messages[(General.RoomId, "$gone")] = Message(General.RoomId, "$gone", "", isDeleted: true);
        var noPinPermission = ChatRoomPermissions.All with { PinMessages = false };
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(General with { PinnedMessageIds = ["$gone"], Permissions = noPinPermission }, null));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.PinnedMessages.ToggleCommand.Execute(null);
        await WaitUntil(() => !chat.PinnedMessages.IsLoading);
        await Assert.That(chat.PinnedMessages.Items).IsEmpty();
        await Assert.That(chat.PinnedMessages.IsEmpty).IsTrue();

        chat.Apply(new RoomUpdated(General with { PinnedMessageIds = ["$gone"], Permissions = ChatRoomPermissions.All }));
        await WaitUntil(() => !chat.PinnedMessages.IsLoading && chat.PinnedMessages.Items.Count == 1);
        await Assert.That(chat.PinnedMessages.Items.Single().IsDeleted).IsTrue();
        await Assert.That(chat.PinnedMessages.Items.Single().CanUnpin).IsTrue();
    }

    [Test]
    public async Task JumpToPinnedMessage_ClosesPopup_AndJumpsToThreadRootForReplies()
    {
        var session = new PinnedSession();
        session.Messages[(General.RoomId, "$root")] = Message(General.RoomId, "$root", "Root");
        session.Messages[(General.RoomId, "$reply")] = Message(General.RoomId, "$reply", "In thread", threadRootId: "$root");
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(General with { PinnedMessageIds = ["$reply"] }, null));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.PinnedMessages.ToggleCommand.Execute(null);
        await WaitUntil(() => !chat.PinnedMessages.IsLoading);
        chat.PinnedMessages.JumpToCommand.Execute(chat.PinnedMessages.Items.Single());
        await WaitUntil(() => session.JumpedTo.Count == 1);

        await Assert.That(chat.PinnedMessages.IsOpen).IsFalse();
        await Assert.That(session.JumpedTo.Single()).IsEqualTo((General.RoomId, "$root"));
    }

    [Test]
    public async Task UnpinCommand_CallsSession_AndRoomUpdateRefreshesOpenPopup()
    {
        var session = new PinnedSession();
        session.Messages[(General.RoomId, "$m1")] = Message(General.RoomId, "$m1", "Keep");
        session.Messages[(General.RoomId, "$m2")] = Message(General.RoomId, "$m2", "Remove");
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(General with { PinnedMessageIds = ["$m1", "$m2"] }, null));
        chat.SelectedConversation = chat.Rooms.Single();

        chat.PinnedMessages.ToggleCommand.Execute(null);
        await WaitUntil(() => !chat.PinnedMessages.IsLoading);
        await chat.PinnedMessages.UnpinCommand.ExecuteAsync(chat.PinnedMessages.Items[0]);

        await Assert.That(session.Unpinned).IsEquivalentTo([(General.RoomId, "$m2")]);

        chat.Apply(new RoomUpdated(General with { PinnedMessageIds = ["$m1"] }));
        await WaitUntil(() => !chat.PinnedMessages.IsLoading && chat.PinnedMessages.Items.Count == 1);
        await Assert.That(chat.PinnedMessages.Items.Single().EventId).IsEqualTo("$m1");
    }

    [Test]
    public async Task SwitchingRooms_ClosesPinnedPopup()
    {
        var session = new PinnedSession();
        var other = new ChatRoomInfo("!other:example.org", "Other", IsEncrypted: false, IsDirect: false);
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(General, null));
        chat.Apply(new RoomJoined(other, null));

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == General.RoomId);
        chat.PinnedMessages.ToggleCommand.Execute(null);
        await Assert.That(chat.PinnedMessages.IsOpen).IsTrue();

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == other.RoomId);
        await Assert.That(chat.PinnedMessages.IsOpen).IsFalse();
    }

    [Test]
    public async Task CanPin_ChecksPermission_AndAllowsUnpinningDeletedPinnedMessages()
    {
        var session = new PinnedSession();
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(General with { PinnedMessageIds = ["$deletedPin"] }, null));
        var room = chat.Rooms.Single();

        var normal = new MessageViewModel(Message(General.RoomId, "$m1", "Hi"), session.CurrentUser.UserId);
        var deletedUnpinned = new MessageViewModel(Message(General.RoomId, "$m2", "", isDeleted: true), session.CurrentUser.UserId);
        var deletedPinned = new MessageViewModel(Message(General.RoomId, "$deletedPin", "", isDeleted: true), session.CurrentUser.UserId);

        await Assert.That(room.CanPin(normal)).IsTrue();
        await Assert.That(room.CanPin(deletedUnpinned)).IsFalse();
        await Assert.That(room.CanPin(deletedPinned)).IsTrue();

        chat.Apply(new RoomUpdated(General with
        {
            PinnedMessageIds = ["$deletedPin"],
            Permissions = ChatRoomPermissions.All with { PinMessages = false },
        }));
        await Assert.That(room.CanPin(normal)).IsFalse();
    }

    [Test]
    public async Task ServerNotices_ShowInBannerAcrossRooms_AndStayOutOfNormalPinsPopup()
    {
        var session = new PinnedSession();
        var activeNotice = Message(NoticesRoom.RoomId, "$n1", "Monthly active user limit reached.", ChatMessageKind.ServerNotice,
            serverNotice: new ChatServerNotice("m.server_notice.usage_limit_reached", "monthly_active_user", "mailto:admin@example.org"));
        var regularPin = Message(NoticesRoom.RoomId, "$m1", "Regular pinned note");
        session.Messages[(NoticesRoom.RoomId, "$n1")] = activeNotice;
        session.Messages[(NoticesRoom.RoomId, "$m1")] = regularPin;

        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(General, null));
        chat.Apply(new RoomJoined(NoticesRoom with { PinnedMessageIds = ["$m1", "$n1"] }, null));
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == General.RoomId);

        await WaitUntil(() => chat.ServerNotices.Count == 1);

        var banner = chat.ServerNotices.Single();
        await Assert.That(banner.Text).IsEqualTo("Monthly active user limit reached.");
        await Assert.That(banner.AdminContact).IsEqualTo("mailto:admin@example.org");
        await Assert.That(banner.ShowOpenRoom).IsTrue();

        // Opening the server notices room hides "Open room", and its pins popup only shows the regular pinned message.
        chat.OpenServerNoticeRoomCommand.Execute(banner);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(NoticesRoom.RoomId);
        await Assert.That(chat.ServerNotices.Single().ShowOpenRoom).IsFalse();

        var noticesRoom = chat.Rooms.Single(r => r.RoomId == NoticesRoom.RoomId);
        await Assert.That(noticesRoom.PinnedCount).IsEqualTo(1);

        chat.PinnedMessages.ToggleCommand.Execute(null);
        await WaitUntil(() => !chat.PinnedMessages.IsLoading);
        await Assert.That(chat.PinnedMessages.Items.Select(i => i.EventId).ToList()).IsEquivalentTo(["$m1"]);

        // Dismissing hides the banner for this session; a newly pinned notice still appears.
        chat.DismissServerNoticeCommand.Execute(banner);
        await Assert.That(chat.ServerNotices).IsEmpty();

        session.Messages[(NoticesRoom.RoomId, "$n2")] = Message(NoticesRoom.RoomId, "$n2", "Maintenance tonight.", ChatMessageKind.ServerNotice);
        chat.Apply(new RoomUpdated(NoticesRoom with { PinnedMessageIds = ["$m1", "$n1", "$n2"] }));
        await WaitUntil(() => chat.ServerNotices.Count == 1);
        await Assert.That(chat.ServerNotices.Single().EventId).IsEqualTo("$n2");

        // Unpinning all notices clears the banner.
        chat.Apply(new RoomUpdated(NoticesRoom with { PinnedMessageIds = ["$m1"] }));
        await WaitUntil(() => chat.ServerNotices.Count == 0);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(15);
        await Assert.That(condition()).IsTrue();
    }
}
