using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class InviteTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatRoomInfo Lounge = new("!lounge:example.org", "Lounge", IsEncrypted: false, IsDirect: false);
    private static readonly ChatRoomInfo Design = new("!design:example.org", "Design", IsEncrypted: false, IsDirect: false);

    private static InviteReceived Invite(ChatRoomInfo room, bool isDirect = false)
        => new(room.RoomId, room.Name, Alice, Topic: null, isDirect, IsSpace: false);

    private static QuestionChoice Choice(ChatViewModel chat, string text) => chat.Question!.Choices.Single(c => c.Text == text);

    [Test]
    public async Task Invites_Are_Asked_One_After_Another_And_An_Accepted_Room_Opens_Once_Joined()
    {
        var session = new InviteSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(Invite(Lounge));
        chat.Apply(Invite(Design, isDirect: true));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice invited you to Lounge");

        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice wants to chat with you");
        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Decline"));
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Answers).IsEquivalentTo(["accept !lounge:example.org", "decline !design:example.org"]);

        chat.Apply(new RoomJoined(Lounge, null));
        await Assert.That(chat.SelectedConversation?.Room.RoomId).IsEqualTo(Lounge.RoomId);
    }

    [Test]
    public async Task An_Invite_Accepted_Elsewhere_Goes_Away_And_Later_Answers_Nothing()
    {
        var session = new InviteSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Apply(Invite(Lounge));
        chat.Apply(Invite(Design));

        chat.Apply(new RoomJoined(Lounge, null));
        await Assert.That(chat.Question?.Title).IsEqualTo("Alice invited you to Design");
        await Assert.That(chat.SelectedConversation).IsNull();

        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Answers).IsEmpty();
    }

    [Test]
    public async Task A_Failed_Answer_Is_Reported()
    {
        await using var chat = new ChatViewModel(new InviteSession { Fail = true }, _ => { });
        chat.Apply(Invite(Lounge));

        await chat.AnswerCommand.ExecuteAsync(Choice(chat, "Accept"));

        await Assert.That(chat.Issue).IsEqualTo("Joining Lounge failed: Gone.");
    }

    private sealed class InviteSession : IChatSession
    {
        public List<string> Answers { get; } = [];
        public bool Fail { get; init; }
        public ChatUser CurrentUser { get; } = new("@me:example.org", "Me");
        public ChatPresence? CurrentUserPresence => null;
        public string ServerName => "example.org";
        public long? MaxUploadSize => null;

        public Task AcceptInviteAsync(string roomId, CancellationToken cancellationToken) => Answer($"accept {roomId}");

        public Task DeclineInviteAsync(string roomId, CancellationToken cancellationToken) => Answer($"decline {roomId}");

        private Task Answer(string answer)
        {
            if (Fail)
                return Task.FromException(new InvalidOperationException("Gone."));
            Answers.Add(answer);
            return Task.CompletedTask;
        }

        public Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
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
