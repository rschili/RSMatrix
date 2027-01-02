using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using ServerNotice = RSMatrix.Models.ServerNotice;

namespace RSMatrix.Desktop.Tests;

public class PinnedMessagesTests
{
    private static readonly DateTimeOffset Noon = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly TestRoom General = new("!general:example.org", "General");
    private static readonly TestRoom NoticesRoom = new("!notices:example.org", "Server Notices")
    {
        IsServerNoticeRoom = true,
    };

    [Test]
    public async Task OpeningPopup_LoadsPinnedMessagesNewestFirst_AndSkipsUnreadable()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(General, "$first", "First pin");
        session.Client.CacheMessage(General, "$second", "Second pin");
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Join(General with { PinnedMessageIds = ["$first", "$missing", "$second"] });
        chat.SelectedConversation = chat.Rooms.Single();

        chat.MainPane.PinnedMessages.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading);

        await Assert.That(chat.MainPane.PinnedMessages.IsOpen).IsTrue();
        await Assert.That(chat.MainPane.PinnedMessages.Items.Select(i => i.EventId).ToList())
            .IsEquivalentTo(["$second", "$first"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(chat.Rooms.Single().PinnedCount).IsEqualTo(3);
    }

    [Test]
    public async Task PinnedAndTimelineEmotesKeepTheFormattingWithDifferentSenderPrefixes()
    {
        using var session = new DesktopTestContext();
        await session.Context.Process("""
            {"next_batch":"one","rooms":{"join":{"!general:example.org":{"timeline":{"events":[
              {"type":"m.room.message","event_id":"$wave","sender":"@alice:example.org","origin_server_ts":1,
               "content":{"msgtype":"m.emote","body":"waves","format":"org.matrix.custom.html","formatted_body":"<b>waves</b>"}}
            ]}}}}}
            """);
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(General with { PinnedMessageIds = ["$wave"] });
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        chat.MainPane.PinnedMessages.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading && room.Timeline.LastMessage != null);

        var emote = room.Timeline.LastMessage!;
        var sender = emote.Sender.DisplayName;
        MessageInline action = new TextInline("waves", InlineStyle.Bold);
        var timeline = (ParagraphBlock)emote.Content.Blocks.Single();
        var pin = (ParagraphBlock)chat.MainPane.PinnedMessages.Items.Single().Content.Blocks.Single();
        await Assert.That(timeline.Inlines).IsEquivalentTo([new TextInline($"* {sender} ", InlineStyle.Italic), action],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(pin.Inlines).IsEquivalentTo([new TextInline($"{sender} "), action], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task DeletedPins_ShowOnlyForUsersWhoCanUnpin()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(General, "$gone", "", deleted: true);
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Join(General with { PinnedMessageIds = ["$gone"], RestrictedEvents = ["m.room.pinned_events"] });
        chat.SelectedConversation = chat.Rooms.Single();

        chat.MainPane.PinnedMessages.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading);
        await Assert.That(chat.MainPane.PinnedMessages.Items).IsEmpty();
        await Assert.That(chat.MainPane.PinnedMessages.IsEmpty).IsTrue();

        chat.UpdateRoom(General with { PinnedMessageIds = ["$gone"] });
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading && chat.MainPane.PinnedMessages.Items.Count == 1);
        await Assert.That(chat.MainPane.PinnedMessages.Items.Single().IsDeleted).IsTrue();
        await Assert.That(chat.MainPane.PinnedMessages.Items.Single().CanUnpin).IsTrue();
    }

    [Test]
    public async Task JumpToPinnedMessage_ClosesPopup_AndJumpsToThreadRootForReplies()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(General, "$root", "Root");
        session.Client.CacheMessage(General, "$reply", "In thread", threadRootId: "$root");
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Join(General with { PinnedMessageIds = ["$reply"] });
        chat.SelectedConversation = chat.Rooms.Single();

        chat.MainPane.PinnedMessages.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading);
        chat.MainPane.PinnedMessages.JumpToCommand.Execute(chat.MainPane.PinnedMessages.Items.Single());
        var room = chat.Rooms.Single();
        await Wait.UntilAsync(() => room.ScrollTarget != null);

        await Assert.That(chat.MainPane.PinnedMessages.IsOpen).IsFalse();
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$root");
    }

    [Test]
    public async Task UnpinCommand_RemovesOnlyTheSelectedPin_AndRefreshesOpenPopup()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(General, "$m1", "Keep");
        session.Client.CacheMessage(General, "$m2", "Remove");
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Join(General with { PinnedMessageIds = ["$m1", "$m2"] });
        chat.SelectedConversation = chat.Rooms.Single();

        chat.MainPane.PinnedMessages.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading);
        session.Context.Send = session.EchoStateAsync;
        await chat.MainPane.PinnedMessages.UnpinCommand.ExecuteAsync(chat.MainPane.PinnedMessages.Items[0]).WaitAsync(TimeSpan.FromSeconds(5));
        var room = chat.Rooms.Single().Model;
        await Assert.That(room.PinnedMessageIds).IsEquivalentTo(["$m1"]);
        chat.Apply(new Models.RoomChanged(room, Models.RoomChange.PinnedMessages));
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading && chat.MainPane.PinnedMessages.Items.Count == 1);
        await Assert.That(chat.MainPane.PinnedMessages.Items.Single().EventId).IsEqualTo("$m1");
    }

    [Test]
    public async Task SwitchingRooms_ClosesPinnedPopup()
    {
        using var session = new DesktopTestContext();
        var other = new TestRoom("!other:example.org", "Other");
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Join(General);
        chat.Join(other);

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == General.RoomId);
        chat.MainPane.PinnedMessages.ToggleCommand.Execute(null);
        await Assert.That(chat.MainPane.PinnedMessages.IsOpen).IsTrue();

        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == other.RoomId);
        await Assert.That(chat.MainPane.PinnedMessages.IsOpen).IsFalse();
    }

    [Test]
    public async Task CanPin_ChecksPermission_AndAllowsUnpinningDeletedPinnedMessages()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        session.Client.CacheMessage(General, "$m1", "Hi");
        session.Client.CacheMessage(General, "$m2", "", deleted: true);
        session.Client.CacheMessage(General, "$deletedPin", "", deleted: true);
        chat.Join(General with { PinnedMessageIds = ["$deletedPin"] });
        var room = chat.Rooms.Single();
        await room.LoadOlderMessagesCommand.ExecuteAsync(null);
        var normal = room.Timeline.Messages.Find("$m1")!;
        var deletedUnpinned = room.Timeline.Messages.Find("$m2")!;
        var deletedPinned = room.Timeline.Messages.Find("$deletedPin")!;

        await Assert.That(room.CanPin(normal)).IsTrue();
        await Assert.That(room.CanPin(deletedUnpinned)).IsFalse();
        await Assert.That(room.CanPin(deletedPinned)).IsTrue();

        chat.UpdateRoom(General with
        {
            PinnedMessageIds = ["$deletedPin"],
            RestrictedEvents = ["m.room.pinned_events"],
        });
        await Assert.That(room.CanPin(normal)).IsFalse();
    }

    [Test]
    public async Task ServerNotices_ShowInBannerAcrossRooms_AndStayOutOfNormalPinsPopup()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(NoticesRoom, "$n1", "Monthly active user limit reached.",
            notice: new ServerNotice("m.server_notice.usage_limit_reached", "monthly_active_user", "mailto:admin@example.org"));
        session.Client.CacheMessage(NoticesRoom, "$m1", "Regular pinned note");

        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Join(General);
        chat.Join(NoticesRoom with { PinnedMessageIds = ["$m1", "$n1"] });
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == General.RoomId);

        await Wait.UntilAsync(() => chat.MainPane.ServerNotices.Count == 1);

        var banner = chat.MainPane.ServerNotices.Single();
        await Assert.That(banner.Text).IsEqualTo("Monthly active user limit reached.");
        await Assert.That(banner.AdminContact).IsEqualTo("mailto:admin@example.org");
        await Assert.That(banner.ShowOpenRoom).IsTrue();

        // Opening the server notices room hides "Open room", and its pins popup only shows the regular pinned message.
        chat.OpenServerNoticeRoomCommand.Execute(banner);
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(NoticesRoom.RoomId);
        await Assert.That(chat.MainPane.ServerNotices.Single().ShowOpenRoom).IsFalse();

        var noticesRoom = chat.Rooms.Single(r => r.RoomId == NoticesRoom.RoomId);
        await Assert.That(noticesRoom.PinnedCount).IsEqualTo(1);

        chat.MainPane.PinnedMessages.ToggleCommand.Execute(null);
        await Wait.UntilAsync(() => !chat.MainPane.PinnedMessages.IsLoading);
        await Assert.That(chat.MainPane.PinnedMessages.Items.Select(i => i.EventId).ToList()).IsEquivalentTo(["$m1"]);

        // Dismissing hides the banner for this session; a newly pinned notice still appears.
        chat.DismissServerNoticeCommand.Execute(banner);
        await Assert.That(chat.MainPane.ServerNotices).IsEmpty();

        session.Client.CacheMessage(NoticesRoom, "$n2", "Maintenance tonight.", notice: new ServerNotice(null, null, null));
        chat.UpdateRoom(NoticesRoom with { PinnedMessageIds = ["$m1", "$n1", "$n2"] });
        await Wait.UntilAsync(() => chat.MainPane.ServerNotices.Count == 1);
        await Assert.That(chat.MainPane.ServerNotices.Single().EventId).IsEqualTo("$n2");

        // Unpinning all notices clears the banner.
        chat.UpdateRoom(NoticesRoom with { PinnedMessageIds = ["$m1"] });
        await Wait.UntilAsync(() => chat.MainPane.ServerNotices.Count == 0);
    }
}
