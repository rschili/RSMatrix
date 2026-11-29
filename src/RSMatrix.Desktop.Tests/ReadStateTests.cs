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
    public async Task The_Title_Marks_Messages_From_Others_While_The_Window_Was_In_The_Background()
    {
        await using var chat = CreateChat(new ReadStateSession());
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == Lounge.RoomId);

        chat.Apply(new MessageReceived(Lounge, Message("$1", "seen")));
        chat.IsWindowActive = false;
        chat.Apply(new MessageReceived(Lounge, Message("$2", "mine") with { Sender = new ChatUser("@me:example.org", "Me") }));
        await Assert.That(chat.WindowTitle).IsEqualTo("Lounge");

        chat.Apply(new MessageReceived(Builds, Message("$3", "elsewhere") with { RoomId = Builds.RoomId }));
        await Assert.That(chat.WindowTitle).IsEqualTo("* Lounge");

        chat.IsWindowActive = true;
        await Assert.That(chat.WindowTitle).IsEqualTo("Lounge");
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

    /// <summary>Records which rooms the app marks as read; history and lookups find nothing.</summary>
    private sealed class ReadStateSession : IChatSession
    {
        public List<string> MarkedAsRead { get; } = [];
        public Dictionary<string, string> FirstUnread { get; } = [];

        public Task<string?> GetFirstUnreadEventIdAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult(FirstUnread.GetValueOrDefault(roomId));
        public ChatUser CurrentUser { get; } = new("@me:example.org", "Me");
        public ChatPresence? CurrentUserPresence => null;
        public string ServerName => "example.org";
        public long? MaxUploadSize => null;

        public Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken)
        {
            MarkedAsRead.Add(roomId);
            FirstUnread.Remove(roomId);
            return Task.CompletedTask;
        }

        public Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken)
        {
            MarkedAsRead.Add($"{roomId} up to {eventId}");
            return Task.CompletedTask;
        }

        public Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken)
            => Task.FromResult(new HistoryPage([], false));
        public Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => Task.FromResult<ChatMessage?>(null);

        public IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> SendTextAsync(string roomId, string text, string? replyToEventId, string? threadRootId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task EditMessageAsync(string roomId, string eventId, string text, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task SendReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task RemoveReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<byte[]?> DownloadMediaAsync(string mxcUri, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<byte[]?> DownloadThumbnailAsync(string mxcUri, int width, int height, bool crop, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task DownloadMediaAsync(string mxcUri, Stream destination, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetPresenceAsync(PresenceState state, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
