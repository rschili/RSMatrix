using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class MentionTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatRoomInfo Room = new("!room:example.org", "Room", IsEncrypted: false, IsDirect: false);
    private static readonly ChatUser Me = new("@me:example.org", "Me");
    private static readonly ChatUser Sikk = new("@sikk:example.org", "sikk");
    private static readonly ChatUser Sidus = new("@sidus:example.org", "Sidus");
    private static readonly ChatUser Carol = new("@carol:example.org", "Carol Sinclair");

    [Test]
    [Arguments("hey sikk!", "hey  sikk!", 5)]   // typed before the name
    [Arguments("hey sikk!", "hey ssikk!", 5)]   // a repeated letter in front stays outside the name
    [Arguments("hey sikk!", "hey sikkk!", 4)]   // a repeated letter after it, too
    [Arguments("hey sikk!", "hey sikk!!", 4)]
    [Arguments("hey sikk!", "sikk!", 0)]
    public async Task Mentions_Move_With_Edits_Around_Them(string oldText, string newText, int expectedStart)
    {
        var mentions = MentionText.Track(oldText, newText, [new TextMention(4, 4, Sikk.UserId)]);

        await Assert.That(mentions.Single().Start).IsEqualTo(expectedStart);
        await Assert.That(newText.Substring(mentions.Single().Start, 4)).IsEqualTo("sikk");
    }

    [Test]
    [Arguments("hey sik!")]
    [Arguments("hey sixk!")]
    [Arguments("hey!")]
    [Arguments("")]
    public async Task Editing_The_Name_Drops_The_Mention(string newText)
    {
        await Assert.That(MentionText.Track("hey sikk!", newText, [new TextMention(4, 4, Sikk.UserId)])).IsEmpty();
    }

    [Test]
    [Arguments("@", 1, "")]
    [Arguments("hi @si", 6, "si")]
    [Arguments("hi @si there", 6, "si")]
    [Arguments("hi\n@ca", 6, "ca")]
    [Arguments("mail me@example.org", 19, null)]
    [Arguments("hi @si there", 12, null)]
    public async Task A_Query_Starts_With_An_At_Sign_At_The_Start_Of_A_Word(string text, int caretIndex, string? expected)
    {
        await Assert.That(MentionText.FindQuery(text, caretIndex, [])?.Text).IsEqualTo(expected);
    }

    [Test]
    public async Task Sent_Html_Links_The_Users_And_Escapes_The_Rest()
    {
        var html = MentionText.ToHtml("<b> & sikk\nok", [new TextMention(6, 4, Sikk.UserId)]);

        await Assert.That(html).IsEqualTo("&lt;b&gt; &amp; <a href=\"https://matrix.to/#/@sikk:example.org\">sikk</a><br>ok");
    }

    [Test]
    public async Task Normalizing_Keeps_Mentions_On_Their_Names()
    {
        var (text, mentions) = MentionText.Normalize("\r\n  hi\r\nsikk \r\n", [new TextMention(8, 4, Sikk.UserId)]);

        await Assert.That(text).IsEqualTo("hi\nsikk");
        await Assert.That(mentions.Single()).IsEqualTo(new TextMention(3, 4, Sikk.UserId));
    }

    [Test]
    public async Task Typing_After_An_At_Sign_Suggests_Matching_Members()
    {
        await using var chat = Chat(new MentionSession());
        var room = chat.Rooms.Single();

        room.Draft = "hi @";
        await room.UpdateMentionSuggestionsAsync(4);
        await Assert.That(room.MentionSuggestions).Count().IsEqualTo(3);   // everyone but the current user

        room.Draft = "hi @si";
        await room.UpdateMentionSuggestionsAsync(6);

        // Names that start with it first, then names that contain it.
        await Assert.That(string.Join(", ", room.MentionSuggestions.Select(u => u.DisplayName))).IsEqualTo("Sidus, sikk, Carol Sinclair");
        await Assert.That(room.SelectedMentionSuggestion).IsEqualTo(Sidus);

        room.MoveMentionSelection(1);
        var caretIndex = room.AcceptMentionSuggestion();

        await Assert.That(room.Draft).IsEqualTo("hi sikk ");
        await Assert.That(caretIndex).IsEqualTo(8);
        await Assert.That(room.DraftMentions.Single()).IsEqualTo(new TextMention(3, 4, Sikk.UserId));
        await Assert.That(room.HasMentionSuggestions).IsFalse();
    }

    [Test]
    public async Task Escape_Hides_The_Suggestions_Until_The_Next_Mention()
    {
        await using var chat = Chat(new MentionSession());
        var room = chat.Rooms.Single();
        room.Draft = "@s";
        await room.UpdateMentionSuggestionsAsync(2);

        room.CloseMentionSuggestions();
        room.Draft = "@si";
        await room.UpdateMentionSuggestionsAsync(3);
        await Assert.That(room.HasMentionSuggestions).IsFalse();

        room.Draft = "@si @s";
        await room.UpdateMentionSuggestionsAsync(6);
        await Assert.That(room.HasMentionSuggestions).IsTrue();
    }

    [Test]
    public async Task Sending_Passes_The_Mentions_And_Shows_Them_Right_Away()
    {
        var session = new MentionSession();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        room.Draft = "@si";
        await room.UpdateMentionSuggestionsAsync(3);
        room.MoveMentionSelection(1);
        room.AcceptMentionSuggestion();
        room.Draft += "look";

        await room.SendCommand.ExecuteAsync(null);

        await Assert.That(session.Sent.Single()).IsEqualTo(("sikk look", new TextMention(0, 4, Sikk.UserId)));
        var sent = room.Timeline.Items.OfType<MessageViewModel>().Last();
        var mention = ((ParagraphBlock)sent.Content.Blocks.Single()).Inlines.OfType<TextInline>().First();
        await Assert.That(mention.Style).IsEqualTo(InlineStyle.Mention);
        await Assert.That(room.DraftMentions).IsEmpty();
    }

    private static ChatViewModel Chat(MentionSession session)
    {
        var chat = new ChatViewModel(session, _ => { });
        chat.Apply(new MessageReceived(Room,
            new ChatMessage(Room.RoomId, "$hi", Sikk, Noon, ChatMessageKind.Text, "Hi", PlainTextParser.Parse("Hi"), IsEncrypted: false)));
        return chat;
    }

    private sealed class MentionSession : TestChatSession
    {
        public List<(string Text, TextMention Mention)> Sent { get; } = [];

        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ChatMember>>([new(Me, false), new(Sikk, false), new(Sidus, false), new(Carol, false)]);

        public override Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions,
            string? replyToEventId, string? threadRootId, string transactionId, CancellationToken cancellationToken)
        {
            Sent.Add((text, mentions.Single()));
            return base.SendTextAsync(roomId, text, mentions, replyToEventId, threadRootId, transactionId, cancellationToken);
        }
    }
}
