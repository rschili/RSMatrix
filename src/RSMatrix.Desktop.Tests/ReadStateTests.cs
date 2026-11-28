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
        public ChatUser CurrentUser { get; } = new("@me:example.org", "Me");
        public ChatPresence? CurrentUserPresence => null;
        public string ServerName => "example.org";
        public long? MaxUploadSize => null;

        public Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken)
        {
            MarkedAsRead.Add(roomId);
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
