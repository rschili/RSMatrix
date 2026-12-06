using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class ReadStateTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatRoomInfo Lounge = new("!lounge:example.org", "Lounge", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo Builds = new("!builds:example.org", "Builds", IsEncrypted: false, IsDirect: false);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

    [Test]
    public async Task Rooms_Show_The_Server_Counts_Except_The_Open_Room()
    {
        var session = new ReadStateSession();
        await using var chat = CreateChat(session);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);

        chat.Apply(new RoomUpdated(Lounge with { NotificationCount = 3, MentionCount = 1, HasUnread = true }));
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        await Assert.That((lounge.UnreadCount, lounge.HasUnread, lounge.HasMention)).IsEqualTo((3, true, true));

        chat.Apply(new RoomUpdated(Lounge with { HasUnread = true }));
        await Assert.That((lounge.HasBadge, lounge.HasUnread, lounge.HasMention)).IsEqualTo((false, true, false));

        chat.SelectedConversation = lounge;
        await Assert.That((lounge.HasBadge, lounge.HasUnread)).IsEqualTo((false, false));

        chat.IsWindowActive = false;
        await Assert.That(lounge.HasUnread).IsTrue();
    }

    [Test]
    public async Task The_Open_Room_Is_Marked_As_Read_While_Its_Newest_Message_Is_Seen()
    {
        var session = new ReadStateSession();
        await using var chat = CreateChat(session);
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        chat.SelectedConversation = lounge;
        await Assert.That(session.MarkedAsRead).IsEquivalentTo([Lounge.RoomId]);

        chat.Apply(new MessageReceived(Lounge, Message("$1", "one")));
        await Assert.That(session.MarkedAsRead.Count).IsEqualTo(2);

        lounge.IsAtNewest = false;
        chat.Apply(new MessageReceived(Lounge, Message("$2", "two")));
        await Assert.That(session.MarkedAsRead.Count).IsEqualTo(2);
        lounge.IsAtNewest = true;
        await Assert.That(session.MarkedAsRead.Count).IsEqualTo(3);

        chat.IsWindowActive = false;
        chat.Apply(new MessageReceived(Lounge, Message("$3", "three")));
        await Assert.That(session.MarkedAsRead.Count).IsEqualTo(3);
        chat.IsWindowActive = true;
        await Assert.That(session.MarkedAsRead.Count).IsEqualTo(4);

        chat.Apply(new MessageReceived(Builds, Message("$4", "elsewhere") with { RoomId = Builds.RoomId }));
        await Assert.That(session.MarkedAsRead.Count).IsEqualTo(4);
    }

    [Test]
    public async Task An_Open_Thread_Neither_Marks_The_Room_Nor_Counts_Its_Own_Replies()
    {
        var session = new ReadStateSession();
        await using var chat = CreateChat(session);
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        chat.Apply(new MessageReceived(Lounge, Message("$root", "root")));
        var thread = lounge.GetOrCreateThread("$root");
        chat.SelectedConversation = thread;
        session.MarkedAsRead.Clear();

        chat.Apply(new MessageReceived(Lounge, Message("$r1", "reply") with { ThreadRootId = "$root" }));
        await Assert.That(session.MarkedAsRead).IsEmpty();
        await Assert.That(thread.HasBadge).IsFalse();

        chat.SelectedConversation = lounge;
        chat.Apply(new MessageReceived(Lounge, Message("$r2", "another reply") with { ThreadRootId = "$root" }));
        await Assert.That((thread.UnreadCount, thread.HasUnread)).IsEqualTo((1, true));

        chat.SelectedConversation = thread;
        await Assert.That((thread.UnreadCount, thread.HasUnread)).IsEqualTo((0, false));
    }

    [Test]
    public async Task Leaving_A_Room_Scrolled_Up_Marks_It_As_Read_Up_To_The_Newest_Message_Seen()
    {
        var session = new ReadStateSession();
        await using var chat = CreateChat(session);
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        var builds = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);
        foreach (var id in new[] { "$1", "$2", "$3" })
            chat.Apply(new MessageReceived(Lounge, Message(id, id)));
        MessageViewModel Find(string eventId) => lounge.Timeline.Messages.Find(eventId)!;

        chat.SelectedConversation = lounge;
        lounge.IsAtNewest = false;
        session.MarkedAsRead.Clear();
        lounge.ReportSeen(Find("$2"));
        lounge.ReportSeen(Find("$1"));
        chat.SelectedConversation = builds;
        await Assert.That(session.MarkedAsRead).IsEquivalentTo([$"{Lounge.RoomId} up to $2", Builds.RoomId]);

        // Seen while the window was in the background doesn't count.
        chat.SelectedConversation = lounge;
        lounge.IsAtNewest = false;
        session.MarkedAsRead.Clear();
        chat.IsWindowActive = false;
        lounge.ReportSeen(Find("$3"));
        chat.IsWindowActive = true;
        lounge.IsAtNewest = false;
        session.MarkedAsRead.Clear();
        chat.SelectedConversation = builds;
        await Assert.That(session.MarkedAsRead).IsEquivalentTo([Builds.RoomId]);

        // Leaving the window counts as leaving; back at the bottom, the whole room is read already.
        chat.SelectedConversation = lounge;
        lounge.IsAtNewest = false;
        lounge.ReportSeen(Find("$3"));
        session.MarkedAsRead.Clear();
        chat.IsWindowActive = false;
        await Assert.That(session.MarkedAsRead).IsEquivalentTo([$"{Lounge.RoomId} up to $3"]);
    }

    [Test]
    public async Task Messages_From_Others_Below_Are_Counted_Until_The_Reader_Is_Back_At_The_Newest()
    {
        await using var chat = CreateChat(new ReadStateSession());
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        chat.SelectedConversation = lounge;

        chat.Apply(new MessageReceived(Lounge, Message("$1", "seen right away")));
        await Assert.That(lounge.NewBelowCount).IsEqualTo(0);

        lounge.IsAtNewest = false;
        chat.Apply(new MessageReceived(Lounge, Message("$2", "two")));
        chat.Apply(new MessageReceived(Lounge, Message("$3", "three")));
        chat.Apply(new MessageReceived(Lounge, Message("$4", "mine") with { Sender = chat.CurrentUser }));
        await Assert.That(lounge.NewBelowCount).IsEqualTo(2);

        lounge.IsAtNewest = true;
        await Assert.That(lounge.HasNewBelow).IsFalse();
    }

    [Test]
    public async Task The_New_Line_Is_Placed_When_The_User_Comes_To_The_Room_And_Stays_While_They_Read()
    {
        var session = new ReadStateSession();
        await using var chat = CreateChat(session);
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);
        var builds = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);
        foreach (var id in new[] { "$1", "$2", "$3" })
            chat.Apply(new MessageReceived(Lounge, Message(id, id)));
        string? LineAbove()
        {
            var index = lounge.Timeline.Items.IndexOf(lounge.Timeline.Items.OfType<UnreadLineViewModel>().SingleOrDefault()!);
            return index < 0 ? null : ((MessageViewModel)lounge.Timeline.Items[index + 1]).EventId;
        }

        session.FirstUnread[Lounge.RoomId] = "$2";
        chat.SelectedConversation = lounge;
        await Assert.That(LineAbove()).IsEqualTo("$2");

        // Read now, so coming back to the window with nothing new keeps the line.
        chat.IsWindowActive = false;
        chat.IsWindowActive = true;
        await Assert.That(LineAbove()).IsEqualTo("$2");

        chat.IsWindowActive = false;
        chat.Apply(new MessageReceived(Lounge, Message("$4", "four")));
        session.FirstUnread[Lounge.RoomId] = "$4";
        chat.IsWindowActive = true;
        await Assert.That(LineAbove()).IsEqualTo("$4");

        chat.SelectedConversation = builds;
        chat.SelectedConversation = lounge;
        await Assert.That(LineAbove()).IsNull();
    }

    [Test]
    public async Task With_The_Setting_A_Room_Opens_At_Its_First_Unread_Message_And_Stays_Unread_Until_Seen()
    {
        var session = new ReadStateSession();
        session.History.AddRange(Enumerable.Range(1, 100).Select(i => Message($"${i}", $"message {i}")));
        session.FirstUnread[Lounge.RoomId] = "$40";
        await using var chat = CreateChat(session);
        chat.OpenRoomsAtFirstUnread = true;
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        chat.SelectedConversation = lounge;
        await WaitForAsync(() => !lounge.IsOpening);

        await Assert.That(lounge.OpenAt?.EventId).IsEqualTo("$40");
        await Assert.That(lounge.IsAtNewest).IsFalse();
        await Assert.That(session.MarkedAsRead).IsEmpty();

        // The view scrolled to the newest message.
        lounge.IsAtNewest = true;
        await Assert.That(session.MarkedAsRead).IsEquivalentTo([Lounge.RoomId]);
    }

    [Test]
    public async Task A_First_Unread_Message_Too_Far_Back_Opens_The_Room_At_The_Newest_Message()
    {
        var session = new ReadStateSession();
        session.History.AddRange(Enumerable.Range(1, 1000).Select(i => Message($"${i}", $"message {i}")));
        session.FirstUnread[Lounge.RoomId] = "$2";
        await using var chat = CreateChat(session);
        chat.OpenRoomsAtFirstUnread = true;
        var lounge = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        chat.SelectedConversation = lounge;
        await WaitForAsync(() => !lounge.IsOpening);

        await Assert.That(lounge.OpenAt).IsNull();
        await Assert.That(lounge.Timeline.MessageCount).IsLessThan(1000);
        await Assert.That(session.MarkedAsRead).IsEquivalentTo([Lounge.RoomId]);
    }

    [Test]
    public async Task The_Title_Marks_Alerting_Messages_While_The_Window_Was_In_The_Background()
    {
        await using var chat = CreateChat(new ReadStateSession());
        chat.PlaySound = false;
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        chat.Apply(new MessageReceived(Lounge, Message("$1", "seen")));
        chat.IsWindowActive = false;
        chat.Apply(new MessageReceived(Lounge, Message("$2", "mine") with { Sender = new ChatUser("@me:example.org", "Me") }));
        await Assert.That(chat.WindowTitle).IsEqualTo("Lounge");

        // A default group room message without a mention stays quiet in the title bar too.
        chat.Apply(new MessageReceived(Builds, Message("$3", "quiet") with { RoomId = Builds.RoomId }));
        await Assert.That(chat.WindowTitle).IsEqualTo("Lounge");

        // A room set to All messages (or a direct chat / mention) marks the title bar even when sound is off.
        chat.Apply(new MessageReceived(Builds with { NotificationMode = ChatNotificationMode.AllMessages },
            Message("$4", "elsewhere") with { RoomId = Builds.RoomId }));
        await Assert.That(chat.WindowTitle).IsEqualTo("* Lounge");

        chat.IsWindowActive = true;
        await Assert.That(chat.WindowTitle).IsEqualTo("Lounge");
    }

    [Test]
    public async Task MarkAsRead_Menu_Clears_Rooms_Threads_And_Spaces_And_Muted_Rooms_Do_Not_Light_Up_Space_Dot()
    {
        var session = new ReadStateSession();
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        var dm = new ChatRoomInfo("!dm:example.org", "Alice", IsEncrypted: false, IsDirect: true, NotificationCount: 1, HasUnread: true);
        var muted = new ChatRoomInfo("!muted:example.org", "Muted", IsEncrypted: false, IsDirect: false, HasUnread: true)
        {
            NotificationMode = ChatNotificationMode.Mute,
        };
        chat.Apply(new RoomJoined(Lounge, null));
        chat.Apply(new RoomJoined(Builds with { NotificationCount = 1, HasUnread = true }, null));
        chat.Apply(new RoomJoined(muted, null));
        chat.Apply(new RoomJoined(dm, null));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        var dmGroup = chat.RoomGroups.Single(g => g.IsDirectMessages);
        var roomsGroup = chat.RoomGroups.Single(g => g.IsRoomsWithoutSpace);
        var buildsRoom = chat.Rooms.Single(r => r.RoomId == Builds.RoomId);
        var mutedRoom = chat.Rooms.Single(r => r.RoomId == muted.RoomId);

        await Assert.That(dmGroup.HasUnread).IsTrue();
        await Assert.That(dmGroup.CanMarkAsRead).IsTrue();
        await Assert.That(roomsGroup.HasUnread).IsTrue();
        await Assert.That(buildsRoom.CanMarkAsRead).IsTrue();
        await Assert.That(mutedRoom.CanMarkAsRead).IsTrue();

        // Marking Builds as read leaves only the muted room unread in Rooms -> dot goes away, CanMarkAsRead stays true.
        chat.Apply(new MessageReceived(Builds, Message("$t1", "root") with { RoomId = Builds.RoomId }));
        chat.Apply(new MessageReceived(Builds, Message("$t2", "reply") with { RoomId = Builds.RoomId, ThreadRootId = "$t1" }));
        await buildsRoom.MarkAsReadCommand.ExecuteAsync(null);
        await Assert.That(session.MarkedAsRead).Contains(Builds.RoomId);
        await Assert.That(buildsRoom.ActiveThreads.Single().HasUnread).IsFalse();

        chat.Apply(new RoomUpdated(Builds with { NotificationCount = 0, HasUnread = false }));
        await Assert.That(roomsGroup.HasUnread).IsFalse();
        await Assert.That(roomsGroup.CanMarkAsRead).IsTrue();

        // Marking the Direct Messages space as read marks its unread DM room.
        await chat.MarkGroupAsReadCommand.ExecuteAsync(dmGroup);
        await Assert.That(session.MarkedAsRead).Contains(dm.RoomId);
    }

    [Test]
    public async Task Opening_Startup_Room_Holds_MarkAsRead_Until_Async_Unread_Lookup_Places_New_Line()
    {
        var session = new ReadStateSession();
        var lookupGate = new TaskCompletionSource<string?>();
        session.PendingFirstUnread[Lounge.RoomId] = lookupGate.Task;
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon) { RoomIdToOpenAtStart = Lounge.RoomId };
        chat.Apply(new RoomJoined(Lounge with { HasUnread = true, NotificationCount = 1 }, null));
        foreach (var id in new[] { "$1", "$2", "$3" })
            chat.Apply(new MessageReceived(Lounge, Message(id, id)));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        var lounge = chat.Rooms.Single();
        await Assert.That(chat.SelectedConversation).IsEqualTo(lounge);
        // Must not mark read while the async unread lookup is still running.
        await Assert.That(session.MarkedAsRead).IsEmpty();

        // Even if the window deactivates and activates while the lookup is in flight, the room still isn't marked read early.
        chat.IsWindowActive = false;
        chat.IsWindowActive = true;
        await Assert.That(session.MarkedAsRead).IsEmpty();

        lookupGate.SetResult("$2");
        await WaitForAsync(() => !lounge.IsOpening);

        var lineIndex = lounge.Timeline.Items.IndexOf(lounge.Timeline.Items.OfType<UnreadLineViewModel>().SingleOrDefault()!);
        await Assert.That(lineIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(((MessageViewModel)lounge.Timeline.Items[lineIndex + 1]).EventId).IsEqualTo("$2");
        await Assert.That(session.MarkedAsRead).IsEquivalentTo([Lounge.RoomId]);
    }

    [Test]
    public async Task Starting_In_Background_Waits_For_Activation_Before_Opening_And_Marking_Read()
    {
        var session = new ReadStateSession();
        session.History.AddRange(Enumerable.Range(1, 50).Select(i => Message($"${i}", $"message {i}")));
        session.FirstUnread[Lounge.RoomId] = "$20";
        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon)
        {
            IsWindowActive = false,
            OpenRoomsAtFirstUnread = true,
            RoomIdToOpenAtStart = Lounge.RoomId,
        };
        chat.Apply(new RoomJoined(Lounge with { HasUnread = true, NotificationCount = 2 }, null));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));

        var lounge = chat.Rooms.Single();
        await Assert.That(chat.SelectedConversation).IsEqualTo(lounge);
        await Assert.That(session.MarkedAsRead).IsEmpty();
        await Assert.That(lounge.HasUnread).IsTrue();

        chat.IsWindowActive = true;
        await WaitForAsync(() => !lounge.IsOpening);

        await Assert.That(lounge.OpenAt?.EventId).IsEqualTo("$20");
        await Assert.That(lounge.Timeline.FirstUnreadEventId).IsEqualTo("$20");
        await Assert.That(session.MarkedAsRead).IsEmpty();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
    }

    private static ChatViewModel CreateChat(ReadStateSession session)
    {
        var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(Lounge, null));
        chat.Apply(new RoomJoined(Builds, null));
        return chat;
    }

    private static ChatMessage Message(string eventId, string body)
        => new(Lounge.RoomId, eventId, Alice, Noon, ChatMessageKind.Text, body, PlainTextParser.Parse(body), IsEncrypted: false);

    /// <summary>Records which rooms the app marks as read. History comes from <see cref="History"/>; lookups find nothing.</summary>
    private sealed class ReadStateSession : TestChatSession
    {
        public List<string> MarkedAsRead { get; } = [];
        public Dictionary<string, string> FirstUnread { get; } = [];
        public Dictionary<string, Task<string?>> PendingFirstUnread { get; } = [];

        /// <summary>The history of every room, oldest first.</summary>
        public List<ChatMessage> History { get; } = [];

        public override async Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken)
        {
            await Task.Yield();
            var end = beforeEventId == null ? History.Count : History.FindIndex(m => m.EventId == beforeEventId);
            var start = Math.Max(0, end - limit);
            return new HistoryPage(History[start..end], HasMore: start > 0);
        }

        public override Task<string?> GetFirstUnreadEventIdAsync(string roomId, CancellationToken cancellationToken)
            => PendingFirstUnread.TryGetValue(roomId, out var pending)
                ? pending
                : Task.FromResult(FirstUnread.GetValueOrDefault(roomId));

        public override Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken)
        {
            MarkedAsRead.Add(roomId);
            FirstUnread.Remove(roomId);
            return Task.CompletedTask;
        }

        public override Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken)
        {
            MarkedAsRead.Add($"{roomId} up to {eventId}");
            return Task.CompletedTask;
        }
    }
}
