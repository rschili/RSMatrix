using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using static RSMatrix.Desktop.Tests.DesktopTestContext;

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
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Receive(Room, Message(chat, "$loaded", Alice, "Already here"));
        var message = room.Timeline.Messages.Find("$loaded")!;

        await room.JumpToMessageAsync("$loaded");

        await Assert.That(room.ScrollTarget).IsEqualTo(message);
        await Assert.That(message.IsHighlighted).IsTrue();
        await Assert.That(session.Context.Requests.Where(r => r.Path.Contains("/context/"))).IsEmpty();
    }

    [Test]
    public async Task JumpingToUnloadedMessageReplacesTheTimelineAndMarksNewerMessages()
    {
        using var session = new DesktopTestContext();
        var lookup = session.DelayResponse("/event/$unread");
        session.RespondOnce("/context/$target", new
        {
            events_before = new[] { TextEvent("$before", "Before") },
            @event = TextEvent("$target", "Target"),
            events_after = new[] { TextEvent("$after", "After") },
        });
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Receive(Room, Message(chat, "$old", Bob, "Old timeline"));
        room.Model.ReadState.Add("$unread", isOwn: false, isMessage: true, isThreadReply: false);
        var opening = room.OpenAsync(atFirstUnread: true);

        await room.JumpToMessageAsync("$target");
        lookup.SetResult(Json(TextEvent("$unread", "Unread")));
        await opening;
        await Assert.That(room.IsOpening).IsFalse();
        await Assert.That(room.Timeline.FirstUnreadEventId).IsNull();

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$before", "$target", "$after"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasNewerMessages).IsTrue();
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$target");
    }

    [Test]
    public async Task LoadingOlderAfterJump_ReusesContextTokenWithoutExtraContextLookup()
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/context/$target", new
        {
            start = "before-context", events_before = new[] { TextEvent("$before", "Before") }, @event = TextEvent("$target", "Target"),
        });
        session.RespondOnce("/messages", new { start = "before-context", chunk = new[] { TextEvent("$older", "Older") } });
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();

        await room.JumpToMessageAsync("$target");
        await room.LoadOlderMessagesCommand.ExecuteAsync(null);

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$older", "$before", "$target"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasMoreHistory).IsFalse();
        await Assert.That(session.Context.Requests.Count(r => r.Path.Contains("/context/"))).IsEqualTo(1);
        await Assert.That(session.Context.Requests.Single(r => r.Path.Contains("/messages?")).Path).Contains("from=before-context");
    }

    [Test]
    public async Task LiveMessagesWhileAwayWaitBelowTheTimelineButUpdateThePreview()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(Room, "$target", "Target");
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        await room.JumpToMessageAsync("$target");
        var live = Message(chat, "$live", Bob, "Arrived while away");

        chat.Receive(Room, live);

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$target"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.NewBelowCount).IsEqualTo(1);
        await Assert.That(room.LastMessagePreview).IsEqualTo("Bob: Arrived while away");
    }

    [Test]
    public async Task LoadingNewerMessagesAddsThreadRepliesWhenTheNewestMessageIsReached()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(Room, "$newest", "Newest");
        session.RespondOnce("/context/$target", new
        {
            end = "after-context", events_before = new[] { TextEvent("$root", "Root") }, @event = TextEvent("$target", "Target"),
        });
        session.RespondOnce("/messages", new
        {
            start = "after-context", chunk = new[] { TextEvent("$reply", "Reply", "$root"), TextEvent("$newest", "Newest") },
        });
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        await room.JumpToMessageAsync("$target");
        var thread = room.GetOrCreateThread("$root");

        await Assert.That(thread.ReplyCount).IsEqualTo(0);
        await room.LoadNewerMessagesCommand.ExecuteAsync(null);

        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(message => message.EventId).ToList())
            .IsEquivalentTo(["$root", "$target", "$newest"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.HasNewerMessages).IsFalse();
        await Assert.That(session.Context.Requests.Single(r => r.Path.Contains("/messages?")).Path).Contains("from=after-context");
        await Assert.That(thread.ReplyCount).IsEqualTo(1);
        await Assert.That(thread.Timeline.LastMessage?.EventId).IsEqualTo("$reply");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReturningFromAJumpReloadsNewestMessagesBeforeAnyLocalSend(bool send)
    {
        using var session = new DesktopTestContext();
        session.RespondOnce("/context/$target", new { @event = TextEvent("$target", "Target") });
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);
        await room.JumpToMessageAsync("$target");
        await Assert.That(room.HasNewerMessages).IsTrue();
        session.Client.CacheMessage(Room, "$newest", "Newest");

        if (send)
        {
            room.Draft = "Sent while away";
            await room.SendCommand.ExecuteAsync(null);
        }
        else
            room.ShowNewest();
        await WaitForCommandAsync(room.LoadOlderMessagesCommand);

        var messages = room.Timeline.Items.OfType<MessageViewModel>().ToList();
        await Assert.That(messages.Count).IsEqualTo(send ? 2 : 1);
        await Assert.That(messages[0].EventId).IsEqualTo("$newest");
        await Assert.That(room.HasNewerMessages).IsFalse();
        if (send)
        {
            await Assert.That(messages[1].Body).IsEqualTo("Sent while away");
            await Assert.That(messages[1].IsSent).IsTrue();
        }
    }

    [Test]
    public async Task JumpingToReplyScrollsToLoadedTargetAndLoadsAroundUnloadedTarget()
    {
        using var session = new DesktopTestContext();
        session.Client.CacheMessage(Room, "$older", "Way back");
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Receive(Room, Message(chat, "$first", Alice, "First"));
        chat.Receive(Room, Message(chat, "$replyLoaded", Bob, "Replying", replyToEventId: "$first"));
        chat.Receive(Room, Message(chat, "$replyOlder", Bob, "Replying to older", replyToEventId: "$older"));

        var replyLoaded = room.Timeline.Messages.Find("$replyLoaded")!;
        room.JumpToReplyCommand.Execute(replyLoaded);
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$first");
        await Assert.That(room.ScrollTarget?.IsHighlighted).IsTrue();

        var replyOlder = room.Timeline.Messages.Find("$replyOlder")!;
        await Wait.UntilAsync(() => replyOlder.CanJumpToReply);
        room.JumpToReplyCommand.Execute(replyOlder);
        await Wait.UntilAsync(() => room.ScrollTarget?.EventId == "$older");
        await Assert.That(room.ScrollTarget!.IsHighlighted).IsTrue();
    }

    [Test]
    public async Task ReplyCardAndJumpRespectMessageFilters()
    {
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session, new MessageFilterSettings
        {
            Mode = MessageFilterMode.Hide,
            Rules = [new("Wordle")],
        });
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        chat.Receive(Room, Message(chat, "$hidden", Alice, "Wordle 123"));
        chat.Receive(Room, Message(chat, "$reply", Bob, "Nice", replyToEventId: "$hidden"));

        var reply = room.Timeline.Messages.Find("$reply")!;
        await Assert.That(reply.CanJumpToReply).IsFalse();
        await Assert.That(chat.MainPane.GetReplyCard(reply.ReplyTo!)).IsNull();

        room.JumpToReplyCommand.Execute(reply);
        await Assert.That(room.ScrollTarget).IsNull();
        await Assert.That(session.Context.Requests.Where(r => r.Path.Contains("/context/"))).IsEmpty();

        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("Wordle")] });
        await Assert.That(reply.CanJumpToReply).IsTrue();
        await Assert.That(chat.MainPane.GetReplyCard(reply.ReplyTo!)).IsNull();

        room.JumpToReplyCommand.Execute(reply);
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$hidden");
    }

    [Test]
    public async Task JumpingToReplyInThreadScrollsWithinThreadOrSwitchesToRoom()
    {
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.Receive(Room, Message(chat, "$main", Alice, "Outside"));
        chat.Receive(Room, Message(chat, "$root", Alice, "Thread root"));
        chat.Receive(Room, Message(chat, "$t1", Bob, "First reply", threadRootId: "$root", replyToEventId: "$root"));
        chat.Receive(Room, Message(chat, "$t2", Alice, "Second reply", threadRootId: "$root", replyToEventId: "$t1"));
        chat.Receive(Room, Message(chat, "$t3", Bob, "References main", threadRootId: "$root", replyToEventId: "$main"));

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
        using var session = new DesktopTestContext();
        await using var chat = CreateChat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        var yesterday = Noon.AddDays(-1);
        chat.Receive(Room, Message(chat, "$yesterday", Alice, "From yesterday", timestamp: yesterday));
        chat.Receive(Room, Message(chat, "$today", Alice, "From today", timestamp: Noon));

        var yesterdayCard = chat.MainPane.GetReplyCard(room.Timeline.Messages.Find("$yesterday")!)!;
        var todayCard = chat.MainPane.GetReplyCard(room.Timeline.Messages.Find("$today")!)!;
        var expectedDate = DateOnly.FromDateTime(yesterday.ToLocalTime().DateTime).ToString("d", CultureInfo.CurrentCulture);
        var expectedTodayTime = Noon.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

        await Assert.That(yesterdayCard.TimeText).Contains(expectedDate);
        await Assert.That(todayCard.TimeText).IsEqualTo(expectedTodayTime);

        yesterdayCard.JumpCommand.Execute(null);
        await Assert.That(room.ScrollTarget?.EventId).IsEqualTo("$yesterday");
    }

    private static ChatViewModel CreateChat(DesktopTestContext session, MessageFilterSettings? filters = null)
    {
        var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        if (filters != null)
            chat.ApplyMessageFilters(filters);
        chat.Join(Room);
        return chat;
    }

    private static Models.Message Message(ChatViewModel chat, string eventId, ChatUser sender, string body,
        string? threadRootId = null, string? replyToEventId = null, DateTimeOffset? timestamp = null)
        => chat.Message(Room, eventId, sender, body, timestamp ?? Noon, threadRootId: threadRootId, replyToEventId: replyToEventId);

    private static async Task WaitForCommandAsync(IAsyncRelayCommand command)
    {
        if (command.ExecutionTask is { } task)
            await task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
