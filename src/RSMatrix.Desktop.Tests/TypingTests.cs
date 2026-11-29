using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class TypingTests
{
    private static readonly ChatRoomInfo Room = new("!room:example.org", "Room", IsEncrypted: false, IsDirect: false,
        JoinedMemberCount: 5, InvitedMemberCount: 2);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly ChatUser Carol = new("@carol:example.org", "Carol");
    private static readonly ChatUser Dave = new("@dave:example.org", "Dave");

    [Test]
    public async Task The_Typing_Line_Names_Up_To_Three_People()
    {
        await using var chat = new ChatViewModel(new TypingSession(), _ => { });
        chat.Apply(new RoomJoined(Room, null));
        var room = chat.Rooms.Single();

        chat.Apply(new TypingChanged(Room.RoomId, [Alice]));
        await Assert.That(room.TypingText).IsEqualTo("Alice is typing…");
        chat.Apply(new TypingChanged(Room.RoomId, [Alice, Bob]));
        await Assert.That(room.TypingText).IsEqualTo("Alice and Bob are typing…");
        chat.Apply(new TypingChanged(Room.RoomId, [Alice, Bob, Carol]));
        await Assert.That(room.TypingText).IsEqualTo("Alice, Bob and Carol are typing…");
        chat.Apply(new TypingChanged(Room.RoomId, [Alice, Bob, Carol, Dave]));
        await Assert.That(room.TypingText).IsEqualTo("Several people are typing…");
        chat.Apply(new TypingChanged(Room.RoomId, []));
        await Assert.That(room.TypingText).IsNull();
    }

    [Test]
    public async Task The_Composer_Reports_Typing_Until_It_Is_Empty_Or_Sent()
    {
        var session = new TypingSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new RoomJoined(Room, null));
        var room = chat.Rooms.Single();

        room.Draft = "H";
        room.Draft = "Hi";
        room.Draft = " ";
        room.Draft = "Hello";
        await room.SendCommand.ExecuteAsync(null);

        await Assert.That(string.Join(",", session.TypingCalls)).IsEqualTo("True,True,False,True,False");
    }

    [Test]
    public async Task The_Header_Shows_The_Rooms_Member_Count()
    {
        await using var chat = new ChatViewModel(new TypingSession(), _ => { });
        chat.Apply(new RoomJoined(Room, null));
        var room = chat.Rooms.Single();
        await Assert.That(room.JoinedMemberCount).IsEqualTo(5);
        await Assert.That(room.MemberCountToolTip).IsEqualTo("5 members, 2 invited");

        chat.Apply(new RoomUpdated(Room with { JoinedMemberCount = 1, InvitedMemberCount = 0 }));
        await Assert.That(room.MemberCountToolTip).IsEqualTo("1 member");
    }

    /// <summary>Records typing calls; sending succeeds, everything else finds nothing.</summary>
    private sealed class TypingSession : IChatSession
    {
        public List<bool> TypingCalls { get; } = [];
        public ChatUser CurrentUser { get; } = new("@me:example.org", "Me");
        public ChatPresence? CurrentUserPresence => null;
        public string ServerName => "example.org";
        public long? MaxUploadSize => null;

        public Task SetTypingAsync(string roomId, bool isTyping, CancellationToken cancellationToken)
        {
            TypingCalls.Add(isTyping);
            return Task.CompletedTask;
        }

        public Task<string> SendTextAsync(string roomId, string text, string? replyToEventId, string? threadRootId,
            CancellationToken cancellationToken) => Task.FromResult("$sent");

        public Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken)
            => Task.FromResult(new HistoryPage([], false));
        public Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => Task.FromResult<ChatMessage?>(null);

        public IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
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
