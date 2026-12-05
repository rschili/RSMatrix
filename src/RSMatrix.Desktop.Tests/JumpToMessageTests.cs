using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class JumpToMessageTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatRoomInfo Room = new("!room:example.org", "Room", IsEncrypted: false, IsDirect: false);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");

    [Test]
    public async Task JumpingToLoadedMessageScrollsAndHighlightsWithoutLoadingAroundIt()
    {
        var session = new JumpSession();
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Apply(new MessageReceived(Room, Message("$loaded", Alice, "Already here")));
        var message = room.Timeline.Messages.Find("$loaded")!;

        await room.JumpToMessageAsync("$loaded");

        await Assert.That(room.ScrollTarget).IsEqualTo(message);
        await Assert.That(message.IsHighlighted).IsTrue();
        await Assert.That(session.AroundEventIds).IsEmpty();
    }

    [Test]
    public async Task JumpingToUnloadedMessageReplacesTheTimelineAndMarksNewerMessages()
    {
        var target = Message("$target", Alice, "Target");
        var session = new JumpSession { AroundMessages = [Message("$before", Alice, "Before"), target, Message("$after", Bob, "After")] };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Apply(new MessageReceived(Room, Message("$old", Bob, "Old timeline")));

        await room.JumpToMessageAsync("$target");

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$before", "$target", "$after"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasNewerMessages).IsTrue();
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$target");
    }

    [Test]
    public async Task LiveMessagesWhileAwayWaitBelowTheTimelineButUpdateThePreview()
    {
        var session = new JumpSession { AroundMessages = [Message("$target", Alice, "Target")] };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        await room.JumpToMessageAsync("$target");
        var live = Message("$live", Bob, "Arrived while away");

        chat.Apply(new MessageReceived(Room, live));

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$target"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.NewBelowCount).IsEqualTo(1);
        await Assert.That(room.LastMessagePreview).IsEqualTo("Bob: Arrived while away");
    }

    [Test]
    public async Task LoadingNewerMessagesAddsThreadRepliesWhenTheNewestMessageIsReached()
    {
        var root = Message("$root", Alice, "Root");
        var target = Message("$target", Alice, "Target");
        var reply = Message("$reply", Bob, "Reply", threadRootId: "$root");
        var newest = Message("$newest", Bob, "Newest");
        var session = new JumpSession
        {
            AroundMessages = [root, target],
            NewerPages = new Queue<HistoryPage>([new HistoryPage([reply, newest], HasMore: false)]),
            LatestMessage = newest,
        };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        await room.JumpToMessageAsync("$target");
        var thread = room.GetOrCreateThread("$root");

        await Assert.That(thread.ReplyCount).IsEqualTo(0);
        await room.LoadNewerMessagesCommand.ExecuteAsync(null);

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$root", "$target", "$newest"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasNewerMessages).IsFalse();
        await Assert.That(thread.ReplyCount).IsEqualTo(1);
        await Assert.That(thread.Timeline.LastMessage?.EventId).IsEqualTo("$reply");
    }

    [Test]
    public async Task ShowNewestReloadsTheTimelineFromTheNewestMessages()
    {
        var session = new JumpSession
        {
            AroundMessages = [Message("$target", Alice, "Target")],
            ReloadPage = new HistoryPage([Message("$newest", Bob, "Newest")], HasMore: false),
        };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);
        var initialHistoryCalls = session.HistoryBeforeEventIds.Count;

        await room.JumpToMessageAsync("$target");
        room.ShowNewest();
        await WaitUntil(() => session.HistoryBeforeEventIds.Count > initialHistoryCalls);
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);

        await Assert.That(session.HistoryBeforeEventIds.Skip(initialHistoryCalls).ToList())
            .IsEquivalentTo(new string?[] { null }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$newest"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasNewerMessages).IsFalse();
    }

    [Test]
    public async Task SendingWhileAwayReloadsNewestMessagesBeforeAppendingTheSentMessage()
    {
        var session = new JumpSession
        {
            AroundMessages = [Message("$target", Alice, "Target")],
            ReloadPage = new HistoryPage([Message("$newest", Bob, "Newest")], HasMore: false),
            SentEventId = "$sent",
        };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);

        await room.JumpToMessageAsync("$target");
        room.Draft = "Sent while away";
        await room.SendCommand.ExecuteAsync(null);

        await Assert.That(session.HistoryBeforeEventIds.Skip(1).ToList())
            .IsEquivalentTo(new string?[] { null }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$newest", "$sent"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.Timeline.LastMessage?.Body).IsEqualTo("Sent while away");
    }

    private static ChatViewModel CreateChat(JumpSession session)
    {
        var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Apply(new RoomJoined(Room, null));
        return chat;
    }

    private static ChatMessage Message(string eventId, ChatUser sender, string body, string? threadRootId = null)
        => new(Room.RoomId, eventId, sender, Noon, ChatMessageKind.Text, body, PlainTextParser.Parse(body),
            IsEncrypted: false, ThreadRootId: threadRootId);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
    }

    private static async Task WaitForCommandAsync(IAsyncRelayCommand command)
    {
        if (command.ExecutionTask is { } task)
            await task;
    }

    private sealed class JumpSession : TestChatSession
    {
        private int _historyCall;

        public IReadOnlyList<ChatMessage> AroundMessages { get; init; } = [];
        public Queue<HistoryPage> NewerPages { get; init; } = [];
        public HistoryPage? ReloadPage { get; init; }
        public ChatMessage? LatestMessage { get; init; }
        public string SentEventId { get; init; } = "$sent";
        public List<string?> HistoryBeforeEventIds { get; } = [];
        public List<string> AroundEventIds { get; } = [];

        public override Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit,
            CancellationToken cancellationToken)
        {
            HistoryBeforeEventIds.Add(beforeEventId);
            _historyCall++;
            if (_historyCall > 1 && beforeEventId == null && ReloadPage is { } reload)
                return Task.FromResult(reload);
            return Task.FromResult(new HistoryPage([], HasMore: false));
        }

        public override Task<IReadOnlyList<ChatMessage>> LoadMessagesAroundAsync(string roomId, string eventId, int limit,
            CancellationToken cancellationToken)
        {
            AroundEventIds.Add(eventId);
            return Task.FromResult(AroundMessages);
        }

        public override Task<HistoryPage> LoadNewerHistoryAsync(string roomId, string afterEventId, int limit,
            CancellationToken cancellationToken)
            => Task.FromResult(NewerPages.Dequeue());

        public override ChatMessage? GetLatestMessage(string roomId) => LatestMessage;

        public override Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions,
            string? replyToEventId, string? threadRootId, string transactionId, CancellationToken cancellationToken)
            => Task.FromResult(SentEventId);
    }
}
