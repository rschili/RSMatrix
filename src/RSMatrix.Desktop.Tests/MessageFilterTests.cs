using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class MessageFilterTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatRoomInfo Games = new("!games:example.org", "Games", IsEncrypted: false, IsDirect: false);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");

    [Test]
    public async Task Collapse_Mode_Hides_Matching_Messages_Behind_Show_And_Hide_Toggle()
    {
        await using var chat = CreateChat(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("Wordle"), new("🟩")] });
        var room = chat.Rooms.Single();

        chat.Apply(new MessageReceived(Games, Message("$1", "Morning!", Alice)));
        chat.Apply(new MessageReceived(Games, Message("$2", "Wordle 1234 3/6\n⬛🟨🟩", Alice, minutes: 1)));
        chat.Apply(new MessageReceived(Games, Message("$3", "My own Wordle 🟩", chat.CurrentUser, minutes: 2)));

        var messages = room.Timeline.Items.OfType<MessageViewModel>().ToList();
        await Assert.That(messages.Count).IsEqualTo(3);
        await Assert.That(messages[0].IsCollapsedByFilter).IsFalse();
        await Assert.That(messages[1].IsCollapsedByFilter).IsTrue();
        await Assert.That(messages[1].ShowContent).IsFalse();
        await Assert.That(messages[1].PreviewText).IsEqualTo("Message hidden by filter");
        // Own messages are never filtered.
        await Assert.That(messages[2].IsCollapsedByFilter).IsFalse();

        messages[1].ToggleRevealCommand.Execute(null);
        await Assert.That(messages[1].IsCollapsedByFilter).IsFalse();
        await Assert.That(messages[1].IsRevealedByFilter).IsTrue();
        await Assert.That(messages[1].ShowContent).IsTrue();
        await Assert.That(messages[1].PreviewText).Contains("Wordle");

        messages[1].ToggleRevealCommand.Execute(null);
        await Assert.That(messages[1].IsCollapsedByFilter).IsTrue();
    }

    [Test]
    public async Task Hide_Mode_Omits_Messages_And_Keeps_Day_Separators_And_Grouping_Clean()
    {
        await using var chat = CreateChat(new MessageFilterSettings { Mode = MessageFilterMode.Hide, Rules = [new("🟩")] });
        var room = chat.Rooms.Single();

        // Day 1 has only a filtered message: no day separator should appear for it.
        chat.Apply(new MessageReceived(Games, Message("$1", "🟩🟩🟩", Alice, days: -1)));
        // Day 2 has two Bob messages separated by a hidden Alice message: Bob's messages stay grouped.
        chat.Apply(new MessageReceived(Games, Message("$2", "Hey", Bob, minutes: 0)));
        chat.Apply(new MessageReceived(Games, Message("$3", "⬛🟩⬛", Alice, minutes: 1)));
        chat.Apply(new MessageReceived(Games, Message("$4", "How's it going?", Bob, minutes: 2)));

        var items = room.Timeline.Items.ToList();
        await Assert.That(items.OfType<DaySeparatorViewModel>().Count()).IsEqualTo(1);
        var visible = items.OfType<MessageViewModel>().ToList();
        await Assert.That(visible.Select(m => m.EventId)).IsEquivalentTo(["$2", "$4"]);
        await Assert.That(visible[0].IsGroupStart).IsTrue();
        await Assert.That(visible[1].IsGroupStart).IsFalse();

        // Switching to Off brings all messages and the earlier day separator back without reloading.
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Off, Rules = [new("🟩")] });
        await Assert.That(room.Timeline.Items.OfType<DaySeparatorViewModel>().Count()).IsEqualTo(2);
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.EventId)).IsEquivalentTo(["$1", "$2", "$3", "$4"]);
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Single(m => m.EventId == "$4").IsGroupStart).IsTrue();
    }

    [Test]
    public async Task Room_Preview_And_Reply_Preview_Respect_Filter_Mode()
    {
        await using var chat = CreateChat(new MessageFilterSettings { Mode = MessageFilterMode.Collapse, Rules = [new("🟩")] });
        var room = chat.Rooms.Single();

        chat.Apply(new MessageReceived(Games, Message("$1", "🟩🟩🟩", Alice)));
        await Assert.That(room.LastMessagePreview).IsEqualTo("Alice: Message hidden by filter");

        chat.Apply(new MessageReceived(Games, Message("$2", "Nice score!", Bob, minutes: 1) with { ReplyToEventId = "$1" }));
        var reply = room.Timeline.Messages.Find("$2")!;
        await Assert.That(reply.ReplyToPreview).IsEqualTo("Message hidden by filter");

        // Switching to Hide clears the room preview when the latest message is filtered.
        chat.Apply(new MessageReceived(Games, Message("$3", "Another 🟩", Alice, minutes: 2)));
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Hide, Rules = [new("🟩")] });
        await Assert.That(room.LastMessagePreview).IsEqualTo("");

        // Turning filters Off restores both previews.
        chat.ApplyMessageFilters(new MessageFilterSettings { Mode = MessageFilterMode.Off, Rules = [new("🟩")] });
        await Assert.That(room.LastMessagePreview).IsEqualTo("Alice: Another 🟩");
        await Assert.That(reply.ReplyToPreview).IsEqualTo("🟩🟩🟩");
    }

    [Test]
    public async Task Edits_Reevaluate_Filter_State_And_Visibility()
    {
        await using var chat = CreateChat(new MessageFilterSettings { Mode = MessageFilterMode.Hide, Rules = [new("Wordle")] });
        var room = chat.Rooms.Single();

        chat.Apply(new MessageReceived(Games, Message("$1", "Hello", Alice)));
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.EventId)).IsEquivalentTo(["$1"]);

        chat.Apply(new MessageUpdated(Games.RoomId, "$1", Message("$1", "Wordle 4/6", Alice) with { IsEdited = true }));
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>()).IsEmpty();

        chat.Apply(new MessageUpdated(Games.RoomId, "$1", Message("$1", "Never mind", Alice) with { IsEdited = true }));
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.EventId)).IsEquivalentTo(["$1"]);
    }

    [Test]
    public async Task User_Scoped_Filter_Applies_Only_To_That_User()
    {
        await using var chat = CreateChat(new MessageFilterSettings
        {
            Mode = MessageFilterMode.Collapse,
            Rules = [new("🟩", Alice.UserId)],
        });
        var room = chat.Rooms.Single();

        chat.Apply(new MessageReceived(Games, Message("$1", "🟩🟩🟩", Alice)));
        chat.Apply(new MessageReceived(Games, Message("$2", "🟩🟩🟩", Bob, minutes: 1)));

        var messages = room.Timeline.Items.OfType<MessageViewModel>().ToList();
        await Assert.That(messages[0].IsCollapsedByFilter).IsTrue();
        await Assert.That(messages[1].IsCollapsedByFilter).IsFalse();
        await Assert.That(room.LastMessagePreview).IsEqualTo("Bob: 🟩🟩🟩");

        // Changing the filter to hide Bob's messages instead flips visibility immediately.
        chat.ApplyMessageFilters(new MessageFilterSettings
        {
            Mode = MessageFilterMode.Hide,
            Rules = [new("🟩", Bob.UserId)],
        });
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.EventId)).IsEquivalentTo(["$1"]);
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Single().IsCollapsedByFilter).IsFalse();
        await Assert.That(room.LastMessagePreview).IsEqualTo("");
    }

    private static ChatViewModel CreateChat(MessageFilterSettings filters)
    {
        var chat = new ChatViewModel(new TestChatSession(), _ => { }, getNow: () => Noon);
        chat.ApplyMessageFilters(filters);
        chat.Apply(new RoomJoined(Games, null));
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        return chat;
    }

    private static ChatMessage Message(string eventId, string body, ChatUser sender, int days = 0, int minutes = 0)
        => new(Games.RoomId, eventId, sender, Noon.AddDays(days).AddMinutes(minutes), ChatMessageKind.Text, body,
            PlainTextParser.Parse(body), IsEncrypted: false);
}
