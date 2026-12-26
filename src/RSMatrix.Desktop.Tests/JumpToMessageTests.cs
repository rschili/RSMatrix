using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

public class JumpToMessageTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly TestRoom Room = new("!room:example.org", "Room") { Members = [Alice, Bob] };

    [Test]
    public async Task JumpingToLoadedMessageScrollsAndHighlightsWithoutLoadingAroundIt()
    {
        var session = new JumpSession();
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Receive(Room, Message("$loaded", Alice, "Already here"));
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
        chat.Receive(Room, Message("$old", Bob, "Old timeline"));

        await room.JumpToMessageAsync("$target");

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$before", "$target", "$after"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasNewerMessages).IsTrue();
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$target");
    }

    [Test]
    public async Task LoadingOlderAfterJump_ReusesContextTokenWithoutExtraContextLookup()
    {
        var session = new JumpSession
        {
            AroundMessages = [Message("$before", Alice, "Before"), Message("$target", Alice, "Target")],
            OlderPages = new Queue<IReadOnlyList<ChatMessage>>([[Message("$older", Bob, "Older")]]),
        };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();

        await room.JumpToMessageAsync("$target");
        await room.LoadOlderMessagesCommand.ExecuteAsync(null);

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$older", "$before", "$target"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasMoreHistory).IsFalse();
        // Only the jump itself requested /context; LoadOlderAsync used the returned HistoryToken directly.
        await Assert.That(session.AroundEventIds).IsEquivalentTo(["$target"]);
    }

    [Test]
    public async Task LiveMessagesWhileAwayWaitBelowTheTimelineButUpdateThePreview()
    {
        var session = new JumpSession { AroundMessages = [Message("$target", Alice, "Target")] };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        await room.JumpToMessageAsync("$target");
        var live = Message("$live", Bob, "Arrived while away");

        chat.Receive(Room, live);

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
            NewerPages = new Queue<IReadOnlyList<ChatMessage>>([[reply, newest]]),
        };
        await using var chat = CreateChat(session);
        await session.SyncMessagesAsync(Room.RoomId, newest);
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
        };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);

        await room.JumpToMessageAsync("$target");
        await session.SyncMessagesAsync(Room.RoomId, Message("$newest", Bob, "Newest"));
        room.ShowNewest();
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);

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
            SentEventId = "$sent",
        };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);

        await room.JumpToMessageAsync("$target");
        await session.SyncMessagesAsync(Room.RoomId, Message("$newest", Bob, "Newest"));
        room.Draft = "Sent while away";
        await room.SendCommand.ExecuteAsync(null);
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$newest", "$sent"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.Timeline.LastMessage?.Body).IsEqualTo("Sent while away");
    }

    [Test]
    public async Task JumpingToReplyScrollsToLoadedTargetAndLoadsAroundUnloadedTarget()
    {
        var older = Message("$older", Alice, "Way back");
        var session = new JumpSession
        {
            SingleMessages = { ["$older"] = older },
            AroundMessages = [older],
        };
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Receive(Room, Message("$first", Alice, "First"));
        chat.Receive(Room, Message("$replyLoaded", Bob, "Replying", replyToEventId: "$first"));
        chat.Receive(Room, Message("$replyOlder", Bob, "Replying to older", replyToEventId: "$older"));

        var replyLoaded = room.Timeline.Messages.Find("$replyLoaded")!;
        room.JumpToReplyCommand.Execute(replyLoaded);
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$first");
        await Assert.That(room.ScrollTarget?.IsHighlighted).IsTrue();

        var replyOlder = room.Timeline.Messages.Find("$replyOlder")!;
        await WaitUntil(() => replyOlder.CanJumpToReply);
        room.JumpToReplyCommand.Execute(replyOlder);
        await WaitUntil(() => room.ScrollTarget?.EventId == "$older");
        await Assert.That(session.AroundEventIds).IsEquivalentTo(["$older"]);
    }

    [Test]
    public async Task ReplyCardAndJumpRespectMessageFilters()
    {
        var session = new JumpSession();
        await using var chat = CreateChat(session, new MessageFilterSettings
        {
            Mode = MessageFilterMode.Hide,
            Rules = [new("Wordle")],
        });
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        chat.Receive(Room, Message("$hidden", Alice, "Wordle 123"));
        chat.Receive(Room, Message("$reply", Bob, "Nice", replyToEventId: "$hidden"));

        var reply = room.Timeline.Messages.Find("$reply")!;
        await Assert.That(reply.CanJumpToReply).IsFalse();
        await Assert.That(chat.GetReplyCard(reply.ReplyTo!)).IsNull();

        room.JumpToReplyCommand.Execute(reply);
        await Assert.That(room.ScrollTarget).IsNull();
        await Assert.That(session.AroundEventIds).IsEmpty();

        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("Wordle")] });
        await Assert.That(reply.CanJumpToReply).IsTrue();
        await Assert.That(chat.GetReplyCard(reply.ReplyTo!)).IsNull();

        room.JumpToReplyCommand.Execute(reply);
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$hidden");
    }

    [Test]
    public async Task JumpingToReplyInThreadScrollsWithinThreadOrSwitchesToRoom()
    {
        var session = new JumpSession();
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Receive(Room, Message("$main", Alice, "Outside"));
        chat.Receive(Room, Message("$root", Alice, "Thread root"));
        chat.Receive(Room, Message("$t1", Bob, "First reply", threadRootId: "$root", replyToEventId: "$root"));
        chat.Receive(Room, Message("$t2", Alice, "Second reply", threadRootId: "$root", replyToEventId: "$t1"));
        chat.Receive(Room, Message("$t3", Bob, "References main", threadRootId: "$root", replyToEventId: "$main"));

        var thread = room.GetOrCreateThread("$root");
        chat.SelectedConversation = thread;

        thread.JumpToReplyCommand.Execute(thread.Timeline.Messages.Find("$t2")!);
        await Assert.That(thread.ScrollTarget?.EventId).IsEqualTo("$t1");
        await Assert.That(thread.ScrollTarget?.IsHighlighted).IsTrue();
        await Assert.That(chat.SelectedConversation).IsEqualTo(thread);

        thread.JumpToReplyCommand.Execute(thread.Timeline.Messages.Find("$t1")!);
        await Assert.That(thread.ScrollTarget).IsEqualTo(thread.Root);
        await Assert.That(thread.Root!.IsHighlighted).IsTrue();

        thread.JumpToReplyCommand.Execute(thread.Timeline.Messages.Find("$t3")!);
        await Assert.That(chat.SelectedConversation).IsEqualTo(room);
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$main");
    }

    [Test]
    public async Task ReplyCardFormatsEarlierDatesAndJumpsToTheReferencedMessage()
    {
        var session = new JumpSession();
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        var yesterday = Noon.AddDays(-1);
        chat.Receive(Room, Message("$yesterday", Alice, "From yesterday", timestamp: yesterday));
        chat.Receive(Room, Message("$today", Alice, "From today", timestamp: Noon));

        var yesterdayCard = chat.GetReplyCard(room.Timeline.Messages.Find("$yesterday")!)!;
        var todayCard = chat.GetReplyCard(room.Timeline.Messages.Find("$today")!)!;
        var expectedDate = DateOnly.FromDateTime(yesterday.ToLocalTime().DateTime).ToString("d", CultureInfo.CurrentCulture);
        var expectedTodayTime = Noon.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

        await Assert.That(yesterdayCard.TimeText).Contains(expectedDate);
        await Assert.That(todayCard.TimeText).IsEqualTo(expectedTodayTime);

        yesterdayCard.JumpCommand.Execute(null);
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$yesterday");
    }

    private static ChatViewModel CreateChat(JumpSession session, MessageFilterSettings? filters = null)
    {
        var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        if (filters != null)
            chat.ApplyMessageFilters(filters);
        chat.Join(Room);
        return chat;
    }

    private static ChatMessage Message(string eventId, ChatUser sender, string body, string? threadRootId = null,
        string? replyToEventId = null, DateTimeOffset? timestamp = null)
        => new(Room.RoomId, eventId, sender, timestamp ?? Noon, ChatMessageKind.Text, body, PlainTextParser.Parse(body),
            ThreadRootId: threadRootId, ReplyToEventId: replyToEventId);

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
        private int _syncBatch;

        public IReadOnlyList<ChatMessage> AroundMessages { get; init; } = [];
        public Dictionary<string, ChatMessage> SingleMessages { get; } = new(StringComparer.Ordinal);
        public Queue<IReadOnlyList<ChatMessage>> OlderPages { get; init; } = [];
        public Queue<IReadOnlyList<ChatMessage>> NewerPages { get; init; } = [];
        public string SentEventId { get; init; } = "$sent";
        public List<string> AroundEventIds { get; } = [];

        public Task SyncMessagesAsync(string roomId, params ChatMessage[] messages)
        {
            var batch = $"batch-{++_syncBatch}";
            var joined = new Dictionary<string, object>
            {
                [roomId] = new { timeline = new { events = messages.Select(ToEvent).ToList() } },
            };
            return Context.Process(JsonSerializer.Serialize(new { next_batch = batch, rooms = new { join = joined } }));
        }

        internal override Task<HttpResponseMessage> DefaultSendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/');
            if (request.Method == HttpMethod.Get && parts is [.., "rooms", _, "event", var rawEvent])
            {
                var eventId = Uri.UnescapeDataString(rawEvent);
                if (SingleMessages.TryGetValue(eventId, out var message))
                    return Task.FromResult(MatrixTestContext.Json(JsonSerializer.Serialize(ToEvent(message))));
            }
            if (request.Method == HttpMethod.Get && parts is [.., "rooms", _, "context", var rawContextEvent])
            {
                var eventId = Uri.UnescapeDataString(rawContextEvent);
                AroundEventIds.Add(eventId);
                var targetIndex = AroundMessages.ToList().FindIndex(m => m.EventId == eventId);
                if (targetIndex < 0)
                    return Task.FromResult(MatrixTestContext.Json("{}"));
                return Task.FromResult(MatrixTestContext.Json(JsonSerializer.Serialize(new
                {
                    start = "before-context",
                    end = "after-context",
                    events_before = AroundMessages.Take(targetIndex).Reverse().Select(ToEvent).ToList(),
                    @event = ToEvent(AroundMessages[targetIndex]),
                    events_after = AroundMessages.Skip(targetIndex + 1).Select(ToEvent).ToList(),
                })));
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
            {
                var query = ParseQuery(request.RequestUri);
                if (query.GetValueOrDefault("dir") == "b" && OlderPages.Count > 0)
                {
                    var page = OlderPages.Dequeue();
                    return Task.FromResult(MatrixTestContext.Json(JsonSerializer.Serialize(new
                    {
                        start = query.GetValueOrDefault("from", "before-context"),
                        chunk = page.AsEnumerable().Reverse().Select(ToEvent).ToList(),
                    })));
                }
                if (query.GetValueOrDefault("dir") == "f" && NewerPages.Count > 0)
                {
                    var page = NewerPages.Dequeue();
                    return Task.FromResult(MatrixTestContext.Json(JsonSerializer.Serialize(new
                    {
                        start = query.GetValueOrDefault("from", "after-context"),
                        chunk = page.Select(ToEvent).ToList(),
                    })));
                }
            }
            return base.DefaultSendAsync(request, token);
        }

        public override Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions,
            string? replyToEventId, string? threadRootId, string transactionId, CancellationToken cancellationToken)
            => Task.FromResult(SentEventId);

        private static Dictionary<string, object?> ToEvent(ChatMessage m)
            => RoomEvent(m.EventId, m.Sender.UserId, m.Body, m.Timestamp, m.ThreadRootId, m.ReplyToEventId);
    }
}
