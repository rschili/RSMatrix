using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using static RSMatrix.Desktop.Tests.DesktopTestContext;
using RoomNotificationMode = RSMatrix.Models.RoomNotificationMode;

namespace RSMatrix.Desktop.Tests;

public class ReadStateTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TestRoom Lounge = new("!lounge:example.org", "Lounge");
    private static readonly TestRoom Builds = new("!builds:example.org", "Builds");
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

    [Test]
    public async Task Rooms_Show_The_Server_Counts_Except_The_Open_Room()
    {
        await using var chat = CreateChat();
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);

        chat.UpdateRoom(Lounge with { NotificationCount = 3, MentionCount = 1, HasUnread = true });
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        await Assert.That((lounge.UnreadCount, lounge.HasUnread, lounge.HasMention)).IsEqualTo((3, true, true));

        chat.UpdateRoom(Lounge with { HasUnread = true });
        await Assert.That((lounge.HasBadge, lounge.HasUnread, lounge.HasMention)).IsEqualTo((false, true, false));

        chat.SelectedConversation = lounge;
        await Assert.That((lounge.HasBadge, lounge.HasUnread)).IsEqualTo((false, false));

        chat.UpdateRoom(Lounge with { NotificationCount = 1 });
        await Assert.That(lounge.HasBadge).IsFalse();
        chat.IsWindowActive = false;
        await Assert.That(lounge.HasBadge).IsTrue();
    }

    [Test]
    public async Task The_Open_Room_Is_Marked_As_Read_While_Its_Newest_Message_Is_Seen()
    {
        await using var chat = CreateChat();
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        var state = lounge.Model.ReadState;
        Receive(chat, "$1");
        chat.SelectedConversation = lounge;
        await Assert.That(state.ReceiptEventId).IsEqualTo("$1");
        Receive(chat, "$2");
        await Assert.That(state.ReceiptEventId).IsEqualTo("$2");

        lounge.IsAtNewest = false;
        Receive(chat, "$3");
        await Assert.That(state.ReceiptEventId).IsEqualTo("$2");
        lounge.IsAtNewest = true;
        await Assert.That(state.ReceiptEventId).IsEqualTo("$3");

        chat.IsWindowActive = false;
        Receive(chat, "$4");
        await Assert.That(state.ReceiptEventId).IsEqualTo("$3");
        chat.IsWindowActive = true;
        await Assert.That(state.ReceiptEventId).IsEqualTo("$4");
    }

    [Test]
    public async Task An_Open_Thread_Neither_Marks_The_Room_Nor_Counts_Its_Own_Replies()
    {
        await using var chat = CreateChat();
        chat.SetConnection(ConnectionState.Online);
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        chat.Receive(Lounge, Message(chat, Lounge, "$root", "root"));
        var thread = lounge.GetOrCreateThread("$root");
        chat.SelectedConversation = thread;
        Receive(chat, "$unseen");

        chat.Receive(Lounge, Message(chat, Lounge, "$r1", "reply", threadRootId: "$root"));
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsNull();
        await Assert.That(thread.HasBadge).IsFalse();

        chat.SelectedConversation = lounge;
        chat.Receive(Lounge, Message(chat, Lounge, "$r2", "another reply", threadRootId: "$root"));
        await Assert.That((thread.UnreadCount, thread.HasUnread)).IsEqualTo((1, true));
        await Assert.That(chat.JoinedRoomsGroup.HasUnread).IsTrue();

        chat.SelectedConversation = thread;
        await Assert.That((thread.UnreadCount, thread.HasUnread)).IsEqualTo((0, false));
        await Assert.That(chat.JoinedRoomsGroup.HasUnread).IsFalse();
    }

    [Test]
    public async Task Leaving_A_Room_Scrolled_Up_Marks_It_As_Read_Up_To_The_Newest_Message_Seen()
    {
        await using var chat = CreateChat();
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        var builds = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);
        var state = lounge.Model.ReadState;
        chat.SelectedConversation = lounge;
        lounge.IsAtNewest = false;
        foreach (var id in new[] { "$1", "$2", "$3" })
            Receive(chat, id);
        MessageViewModel Find(string id) => lounge.Timeline.Messages.Find(id)!;
        lounge.ReportSeen(Find("$2"));
        lounge.ReportSeen(Find("$1"));
        chat.SelectedConversation = builds;
        await Assert.That(state.ReceiptEventId).IsEqualTo("$2");

        chat.SelectedConversation = lounge;
        chat.IsWindowActive = false;
        lounge.ReportSeen(Find("$3"));
        chat.IsWindowActive = true;
        chat.SelectedConversation = builds;
        await Assert.That(state.ReceiptEventId).IsEqualTo("$2");

        chat.SelectedConversation = lounge;
        lounge.ReportSeen(Find("$3"));
        chat.IsWindowActive = false;
        await Assert.That(state.ReceiptEventId).IsEqualTo("$3");
    }

    [Test]
    public async Task Messages_From_Others_Below_Are_Counted_Until_The_Reader_Is_Back_At_The_Newest()
    {
        await using var chat = CreateChat();
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        chat.SelectedConversation = lounge;

        chat.Receive(Lounge, Message(chat, Lounge, "$1", "seen right away"));
        await Assert.That(lounge.NewBelowCount).IsEqualTo(0);

        lounge.IsAtNewest = false;
        chat.Receive(Lounge, Message(chat, Lounge, "$2", "two"));
        chat.Receive(Lounge, Message(chat, Lounge, "$3", "three"));
        chat.Receive(Lounge, Message(chat, Lounge, "$4", "mine", sender: chat.CurrentUser));
        await Assert.That(lounge.NewBelowCount).IsEqualTo(2);

        lounge.IsAtNewest = true;
        await Assert.That(lounge.HasNewBelow).IsFalse();
    }

    [Test]
    public async Task The_New_Line_Is_Placed_When_The_User_Comes_To_The_Room_And_Stays_While_They_Read()
    {
        await using var chat = CreateChat();
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        var builds = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);
        Receive(chat, "$1");
        lounge.Model.ReadState.SetReceipt("$1");
        Receive(chat, "$2");
        Receive(chat, "$3");
        chat.SelectedConversation = lounge;
        await Assert.That(lounge.Timeline.FirstUnreadEventId).IsEqualTo("$2");

        // Read now, so coming back to the window with nothing new keeps the line.
        chat.IsWindowActive = false;
        chat.IsWindowActive = true;
        await Assert.That(lounge.Timeline.FirstUnreadEventId).IsEqualTo("$2");

        chat.IsWindowActive = false;
        Receive(chat, "$4");
        chat.IsWindowActive = true;
        await Assert.That(lounge.Timeline.FirstUnreadEventId).IsEqualTo("$4");

        chat.SelectedConversation = builds;
        chat.SelectedConversation = lounge;
        await Assert.That(lounge.Timeline.FirstUnreadEventId).IsNull();
    }

    [Test]
    public async Task With_The_Setting_A_Room_Opens_At_Its_First_Unread_Message_And_Stays_Unread_Until_Seen()
    {
        using var session = new DesktopTestContext();
        for (var i = 1; i <= 100; i++)
            session.Client.CacheMessage(Lounge, $"${i}", $"message {i}");
        await using var chat = CreateChat(session);
        chat.OpenRoomsAtFirstUnread = true;
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        lounge.Model.ReadState.Add("$40", isOwn: false, isMessage: true, isThreadReply: false);
        lounge.Model.ReadState.Add("$100", isOwn: false, isMessage: true, isThreadReply: false);

        chat.SelectedConversation = lounge;
        await Wait.UntilAsync(() => !lounge.IsOpening);

        await Assert.That(lounge.OpenAt?.EventId).IsEqualTo("$40");
        await Assert.That(lounge.IsAtNewest).IsFalse();
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsNull();

        // The view scrolled to the newest message.
        lounge.IsAtNewest = true;
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsEqualTo("$100");
    }

    [Test]
    public async Task A_First_Unread_Message_Too_Far_Back_Opens_The_Room_At_The_Newest_Message()
    {
        using var session = new DesktopTestContext();
        for (var i = 1; i <= 1000; i++)
            session.Client.CacheMessage(Lounge, $"${i}", $"message {i}");
        await using var chat = CreateChat(session);
        chat.OpenRoomsAtFirstUnread = true;
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        lounge.Model.ReadState.Add("$2", isOwn: false, isMessage: true, isThreadReply: false);
        lounge.Model.ReadState.Add("$1000", isOwn: false, isMessage: true, isThreadReply: false);

        chat.SelectedConversation = lounge;
        await Wait.UntilAsync(() => !lounge.IsOpening);

        await Assert.That(lounge.OpenAt).IsNull();
        await Assert.That(lounge.Timeline.MessageCount).IsBetween(1, 999);
        await Assert.That(lounge.HasMoreHistory).IsTrue();
        await Assert.That(lounge.Timeline.LastMessage?.EventId).IsEqualTo("$1000");
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsEqualTo("$1000");
    }

    [Test]
    public async Task Only_Alerting_Messages_Flag_The_Background_Account()
    {
        await using var chat = CreateChat();
        chat.PlaySound = false;
        chat.SetConnection(ConnectionState.Online);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        chat.Receive(Lounge, Message(chat, Lounge, "$1", "seen"));
        chat.IsWindowActive = false;
        chat.Receive(Lounge, Message(chat, Lounge, "$2", "mine", sender: new ChatUser("@me:example.org", "Me")));
        await Assert.That(chat.HasMessagesWhileAway).IsFalse();

        // A default group room message without a mention stays quiet in the title bar too.
        chat.Receive(Builds, Message(chat, Builds, "$3", "quiet"));
        await Assert.That(chat.HasMessagesWhileAway).IsFalse();

        // A room set to All messages (or a direct chat / mention) marks the title bar even when sound is off.
        chat.UpdateRoom(Builds with { NotificationMode = RoomNotificationMode.AllMessages });
        chat.Receive(Builds, Message(chat, Builds, "$4", "elsewhere"));
        await Assert.That(chat.HasMessagesWhileAway).IsTrue();

        chat.IsWindowActive = true;
        await Assert.That(chat.HasMessagesWhileAway).IsFalse();
    }

    [Test]
    public async Task Activating_The_Window_Clears_The_Alert_While_The_Security_Screen_Covers_The_Chat()
    {
        await using var chat = CreateChat();
        chat.SetConnection(ConnectionState.Online);
        chat.UpdateRoom(Builds with { NotificationMode = RoomNotificationMode.AllMessages });
        chat.ApplyEncryption(Models.EncryptionState.DeviceNotVerified, Models.KeyBackupState.None);
        chat.IsWindowActive = false;
        chat.Receive(Builds, Message(chat, Builds, "$1", "elsewhere"));
        await Assert.That(chat.HasMessagesWhileAway).IsTrue();

        chat.IsWindowActive = true;
        await Assert.That(chat.SecurityScreen).IsNotNull();
        await Assert.That(chat.HasMessagesWhileAway).IsFalse();
    }

    [Test]
    public async Task MarkAsRead_Menu_Clears_Rooms_Threads_And_Spaces_And_Muted_Rooms_Do_Not_Light_Up_Space_Dot()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        var dm = new TestRoom("!dm:example.org", "Alice", IsDirect: true, NotificationCount: 1, HasUnread: true);
        var muted = new TestRoom("!muted:example.org", "Muted", HasUnread: true)
        {
            NotificationMode = RoomNotificationMode.Mute,
        };
        chat.Join(Lounge);
        chat.Join(Builds with { NotificationCount = 1, HasUnread = true });
        chat.Join(muted);
        chat.Join(dm with { IsFavourite = true });
        var loose = new TestRoom("!loose:example.org", "Loose", HasUnread: true);
        chat.Join(loose with { IsFavourite = true });
        chat.ApplySpaces([chat.Space("!space:example.org", "Space", [Builds.RoomId, muted.RoomId])]);
        chat.SetConnection(ConnectionState.Online);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        var rooms = chat.OpenRoomsGroup;
        var space = chat.SidebarEntries.Select(e => e.Item).OfType<RoomGroupViewModel>().Single(g => g.IsSpace);
        var buildsRoom = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);
        var mutedRoom = chat.Rooms.Single(r => r.RoomId == muted.RoomId);

        await Assert.That(rooms.HasUnread).IsTrue();
        await Assert.That(rooms.CanMarkAsRead).IsTrue();
        await Assert.That(space.HasUnread).IsTrue();
        await Assert.That(buildsRoom.CanMarkAsRead).IsTrue();
        await Assert.That(mutedRoom.CanMarkAsRead).IsTrue();

        await rooms.MarkAsReadCommand.ExecuteAsync(null);
        await chat.ApplyPendingUpdatesAsync();
        await Assert.That(session.Context.Room(dm.RoomId).HasUnread).IsFalse();
        await Assert.That(session.Context.Room(loose.RoomId).HasUnread).IsFalse();
        await Assert.That(rooms.HasUnread).IsFalse();
        await Assert.That(rooms.CanMarkAsRead).IsFalse();
        await Assert.That(space.HasUnread).IsTrue();
        await Assert.That(buildsRoom.Model.HasUnread).IsTrue();
        await Assert.That(mutedRoom.Model.HasUnread).IsTrue();

        // Marking Builds as read leaves only the muted room unread in the space.
        chat.Receive(Builds, Message(chat, Builds, "$t1", "root"));
        chat.Receive(Builds, Message(chat, Builds, "$t2", "reply", threadRootId: "$t1"));
        await buildsRoom.MarkAsReadCommand.ExecuteAsync(null);
        await Assert.That(buildsRoom.Model.HasUnread).IsFalse();
        await Assert.That(buildsRoom.GetOrCreateThread("$t1").HasUnread).IsFalse();

        chat.UpdateRoom(Builds with { NotificationCount = 0, HasUnread = false });
        await Assert.That(space.HasUnread).IsFalse();
        await Assert.That(space.CanMarkAsRead).IsTrue();

        await space.MarkAsReadCommand.ExecuteAsync(null);
        await Assert.That(mutedRoom.Model.HasUnread).IsFalse();
    }

    [Test]
    public async Task Collapsed_Groups_Count_A_Favourite_Room_And_Its_Threads_Once_Across_Branches()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var shared = Builds with { IsFavourite = true, IsDirect = true };
        chat.Join(shared);
        const string root = "!root:example.org", child = "!child:example.org";
        chat.ApplySpaces([
            chat.Space(root, "Root", [shared.RoomId], subspaces: [child]),
            chat.Space(child, "Child", [shared.RoomId], parentSpaces: [root]),
        ]);
        var space = chat.SidebarEntries.Select(e => e.Item).OfType<RoomGroupViewModel>().Single(g => g.SpaceId == root);
        space.ToggleCollapseCommand.Execute(null);
        chat.JoinedRoomsGroup.ToggleCollapseCommand.Execute(null);
        chat.UpdateRoom(shared with
        {
            HasUnread = true, NotificationCount = 3,
            ThreadUnreadCounts = new Dictionary<string, Models.UnreadCount> { ["$root"] = new(2, 0) },
        });
        await Assert.That(chat.JoinedRoomsGroup.UnreadRoomCount).IsEqualTo(1);
        await Assert.That(chat.JoinedRoomsGroup.ShowCollapsedUnreadDot).IsFalse();
        await Assert.That(chat.OpenRoomsGroup.UnreadRoomCount).IsEqualTo(1);
        await Assert.That(space.UnreadRoomCount).IsEqualTo(1);
        await Assert.That(space.ShowCollapsedUnreadDot).IsFalse();

        chat.UpdateRoom(shared with { IsFavourite = false, HasUnread = true, MentionCount = 1 });
        await Assert.That(space.ShowCollapsedUnreadDot).IsFalse();
        chat.SidebarEntries.Single(e => e.IsOpenRoom).CloseRoomCommand.Execute(null);
        await Assert.That(space.ShowCollapsedUnreadDot).IsTrue();
        await Assert.That(space.HasHiddenMention).IsTrue();

        var model = chat.Rooms.Single().Model;
        model.ReadState.MainMentionCount = 0;
        chat.ApplyRoomChange(model, Models.RoomChange.Unread);
        await Assert.That(space.HasHiddenMention).IsFalse();
        await Assert.That(space.ShowCollapsedUnreadDot).IsTrue();

        chat.UpdateRoom(shared);
        await Assert.That(chat.JoinedRoomsGroup.ShowCollapsedUnreadDot).IsFalse();
        await Assert.That(space.CanMarkAsRead).IsFalse();
    }

    [Test]
    public async Task Marking_Rooms_Read_Sends_A_Receipt_For_An_Unopened_Thread_In_The_Current_Room()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Lounge with
        {
            ThreadUnreadCounts = new Dictionary<string, Models.UnreadCount> { ["$root"] = new(1, 0) },
        });
        chat.SetConnection(ConnectionState.Online);
        var rooms = chat.JoinedRoomsGroup;
        await Assert.That(rooms.HasUnread).IsTrue();
        await Assert.That(rooms.CanMarkAsRead).IsTrue();

        session.RespondOnce("/m.thread", new { chunk = new[] { TextEvent("$reply", "Hi", "$root") } });
        await rooms.MarkAsReadCommand.ExecuteAsync(null);
        await chat.ApplyPendingUpdatesAsync();

        await Assert.That(session.Context.Room(Lounge.RoomId).ReadState.GetThreadReceipt("$root")).IsEqualTo("$reply");
        await Assert.That(rooms.HasUnread).IsFalse();
        await Assert.That(rooms.CanMarkAsRead).IsFalse();
    }

    [Test]
    public async Task Opening_Startup_Room_Holds_MarkAsRead_Until_Async_Unread_Lookup_Places_New_Line()
    {
        using var session = new DesktopTestContext();
        var lookup = session.DelayResponse("/event/$unread");
        var refocus = session.DelayResponse("/event/$unread");
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon) { RoomIdToOpenAtStart = Lounge.RoomId };
        chat.Join(Lounge with { HasUnread = true });
        chat.Receive(Lounge, Message(chat, Lounge, "$unread", "Unread"));
        chat.SetConnection(ConnectionState.Online);

        var lounge = chat.Rooms.Single();
        await Assert.That(chat.SelectedConversation).IsEqualTo(lounge);
        // Must not mark read while the async unread lookup is still running.
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsNull();

        // Even if the window deactivates and activates while the lookup is in flight, the room still isn't marked read early.
        chat.IsWindowActive = false;
        chat.IsWindowActive = true;
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsNull();

        lookup.SetResult(Json(TextEvent("$unread", "Unread")));
        await Assert.That(lounge.IsOpening).IsTrue();
        refocus.SetResult(Json(TextEvent("$unread", "Unread")));
        await Wait.UntilAsync(() => !lounge.IsOpening);
        await Assert.That(lounge.Timeline.Items.OfType<UnreadLineViewModel>().Count()).IsEqualTo(1);
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsEqualTo("$unread");
    }

    [Test]
    public async Task Starting_In_Background_Waits_For_Activation_Before_Opening_And_Marking_Read()
    {
        using var session = new DesktopTestContext();
        var history = session.DelayResponse("/messages");
        session.RespondOnce("/event/$unread", TextEvent("$unread", "First unread"));
        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon)
        {
            IsWindowActive = false,
            OpenRoomsAtFirstUnread = true,
            RoomIdToOpenAtStart = Lounge.RoomId,
        };
        chat.Join(Lounge with { HasUnread = true, NotificationCount = 2 });
        chat.SetConnection(ConnectionState.Online);

        var lounge = chat.Rooms.Single();
        await Assert.That(chat.SelectedConversation).IsEqualTo(lounge);
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsNull();
        await Assert.That(lounge.HasUnread).IsTrue();

        chat.IsWindowActive = true;
        await Assert.That(lounge.IsOpening).IsTrue();
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsNull();
        history.SetResult(Json(new { start = "latest", chunk = new[] { TextEvent("$21", "Newer"), TextEvent("$unread", "First unread") } }));
        await Wait.UntilAsync(() => !lounge.IsOpening);

        await Assert.That(lounge.OpenAt?.EventId).IsEqualTo("$unread");
        await Assert.That(lounge.Timeline.FirstUnreadEventId).IsEqualTo("$unread");
        await Assert.That(lounge.Model.ReadState.ReceiptEventId).IsNull();
    }

    private static ChatViewModel CreateChat(DesktopTestContext? session = null)
    {
        var chat = new ChatViewModel((session ?? new DesktopTestContext()).Client, _ => { }, getNow: () => Noon);
        chat.Join(Lounge);
        chat.Join(Builds);
        return chat;
    }

    private static void Receive(ChatViewModel chat, string id)
    {
        chat.Client.CacheMessage(Lounge, id, id);
        chat.Client.KnownRooms[Lounge.RoomId].ReadState.Add(id, isOwn: false, isMessage: true, isThreadReply: false);
        chat.Receive(Lounge, Message(chat, Lounge, id, id));
    }

    private static Models.Message Message(ChatViewModel chat, TestRoom room, string eventId, string body,
        ChatUser? sender = null, string? threadRootId = null)
        => chat.Message(room, eventId, sender ?? Alice, body, Noon, threadRootId: threadRootId);
}
