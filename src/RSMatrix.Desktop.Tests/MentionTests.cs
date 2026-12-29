using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Tests;

public class MentionTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TestRoom Room = new("!room:example.org", "Room");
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
        var message = MessageFormatter.Format("<b> & sikk\nok", [new TextMention(6, 4, Sikk.UserId)]);

        await Assert.That(message.Html).Contains("&lt;b&gt; &amp; <a href=\"https://matrix.to/#/@sikk:example.org\">sikk</a><br>");
        await Assert.That(message.Html).Contains("ok");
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
        await using var chat = Chat(new DesktopTestContext());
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
    public async Task Suggestions_Use_Only_Known_Joined_Members_Until_The_List_Is_Loaded()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room with { JoinedMemberCount = 3, InvitedMemberCount = 1, Members = [Me, Sikk], InvitedMembers = [Sidus] });
        var room = chat.Rooms.Single();
        room.Draft = "@";
        await room.UpdateMentionSuggestionsAsync(1);

        await Assert.That(room.MentionSuggestions.Single()).IsEqualTo(Sikk);
        await Assert.That(session.Context.Requests.Any(r => r.Path.Contains("/members"))).IsFalse();

        var join = new
        {
            type = "m.room.member", state_key = Carol.UserId, sender = Carol.UserId, event_id = "$carol", origin_server_ts = 1,
            content = new { membership = "join", displayname = Carol.DisplayName },
        };
        session.RespondOnce("/members", new { chunk = new[] { join } });
        await room.Model.GetMembersAsync();
        room.Draft = "@crs";
        await room.UpdateMentionSuggestionsAsync(room.Draft.Length);

        await Assert.That(room.MentionSuggestions.Single()).IsEqualTo(Carol);
    }

    [Test]
    public async Task Suggestions_Rank_Before_Limiting_The_List()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var users = Enumerable.Range(1, 10).Select(i => new ChatUser($"@user{i}:example.org", $"A Sikk {i}"));
        chat.Join(Room with { Members = [.. users, Sikk] });
        var room = chat.Rooms.Single();
        room.Draft = "@si";
        await room.UpdateMentionSuggestionsAsync(3);

        await Assert.That(room.MentionSuggestions).Count().IsEqualTo(8);
        await Assert.That(room.SelectedMentionSuggestion).IsEqualTo(Sikk);
    }

    [Test]
    public async Task Escape_Hides_The_Suggestions_Until_The_Next_Mention()
    {
        await using var chat = Chat(new DesktopTestContext());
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
        using var session = new DesktopTestContext();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        room.Draft = "@si";
        await room.UpdateMentionSuggestionsAsync(3);
        room.MoveMentionSelection(1);
        room.AcceptMentionSuggestion();
        room.Draft += "look";

        await room.SendCommand.ExecuteAsync(null);

        var body = session.Context.Requests.Single(r => r.Path.Contains("/send/")).Body;
        var content = System.Text.Json.JsonSerializer.Deserialize<Models.RoomMessageContent>(body)!;
        await Assert.That(content.Body).IsEqualTo("sikk look");
        await Assert.That(content.Mentions!.UserIds).IsEquivalentTo([Sikk.UserId]);
        await Assert.That(content.FormattedBody).Contains(MentionText.ToLink(Sikk.UserId));
        var sent = room.Timeline.Items.OfType<MessageViewModel>().Last();
        var mention = ((ParagraphBlock)sent.Content.Blocks.Single()).Inlines.OfType<TextInline>().First();
        await Assert.That(mention.Style).IsEqualTo(InlineStyle.Mention);
        await Assert.That(room.DraftMentions).IsEmpty();
    }

    [Test]
    public async Task Editing_Before_Sync_Only_Notifies_New_Mentions()
    {
        using var session = new DesktopTestContext();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        room.InsertMention(Sikk, 0, 0);
        room.Draft += "look";
        await room.SendCommand.ExecuteAsync(null);

        room.EditLastMessage();
        room.Draft += " here ";
        room.InsertMention(Sidus, room.Draft.Length, 0);
        await room.SendCommand.ExecuteAsync(null);

        var body = session.Context.Requests.Last(r => r.Path.Contains("/send/")).Body;
        var edit = System.Text.Json.JsonSerializer.Deserialize<Models.RoomMessageContent>(body)!;
        await Assert.That(edit.NewContent!.Mentions!.UserIds).IsEquivalentTo([Sikk.UserId, Sidus.UserId]);
        await Assert.That(edit.Mentions!.UserIds).IsEquivalentTo([Sidus.UserId]);
    }

    [Test]
    [Arguments("m.text")]
    [Arguments("m.emote")]
    public async Task Editing_A_Synced_Message_Keeps_Selected_Names_And_The_Markdown_Source(string msgType)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        const string text = "**Hi** sikk";
        var original = MessageFormatter.Format(text, [new(7, 4, Sikk.UserId)]);
        await session.SyncOwnMessageAsync(Room.RoomId, new()
        {
            MsgType = msgType, Body = original.Body, Format = "org.matrix.custom.html", FormattedBody = original.Html,
            Mentions = new() { UserIds = [Sikk.UserId] },
        });
        await chat.ApplyPendingUpdatesAsync();
        var room = chat.Rooms.Single();

        room.EditLastMessage();
        await Assert.That(room.Draft).IsEqualTo(text);
        await Assert.That(room.DraftMentions.Single()).IsEqualTo(new TextMention(7, 4, Sikk.UserId));
        room.Draft += " `test`";
        await room.SendCommand.ExecuteAsync(null);

        var body = session.Context.Requests.Single(r => r.Path.Contains("/send/")).Body;
        var replacement = System.Text.Json.JsonSerializer.Deserialize<Models.RoomMessageContent>(body)!;
        await Assert.That(replacement.Mentions!.UserIds).IsNull();
        var edit = replacement.NewContent!;
        await Assert.That(edit.MsgType).IsEqualTo(msgType);
        await Assert.That(edit.Mentions!.UserIds).IsEquivalentTo([Sikk.UserId]);
        await Assert.That(edit.FormattedBody).Contains("<strong>Hi</strong>");
        await Assert.That(edit.FormattedBody).Contains(MentionText.ToLink(Sikk.UserId));
        await Assert.That(edit.FormattedBody).Contains("<code>test</code>");
    }

    [Test]
    public async Task Reselecting_A_Mention_Without_A_Source_Link_Does_Not_Notify_Again()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        await session.SyncOwnMessageAsync(Room.RoomId, new()
        {
            MsgType = "m.text", Body = "sikk look", Mentions = new() { UserIds = [Sikk.UserId] },
        });
        await chat.ApplyPendingUpdatesAsync();
        var room = chat.Rooms.Single();
        room.EditLastMessage();
        await Assert.That(room.DraftMentions).IsEmpty();
        room.InsertMention(Sikk, 0, 4);
        await room.SendCommand.ExecuteAsync(null);

        var body = session.Context.Requests.Single(r => r.Path.Contains("/send/")).Body;
        var edit = System.Text.Json.JsonSerializer.Deserialize<Models.RoomMessageContent>(body)!;
        await Assert.That(edit.NewContent!.Mentions!.UserIds).IsEquivalentTo([Sikk.UserId]);
        await Assert.That(edit.Mentions!.UserIds).IsNull();
    }

    [Test]
    public async Task Editing_Does_Not_Guess_Which_Occurrence_Or_Link_Should_Notify()
    {
        const string html = "<a href=\"https://matrix.to/#/@sikk:example.org\">sikk</a> sikk <a href=\"https://matrix.to/#/@sidus:example.org\">Sidus</a>";
        var mentions = MentionText.Restore("sikk sikk Sidus", MatrixHtmlParser.ParseFragment(html), [Sikk.UserId]);
        await Assert.That(mentions).IsEmpty();
    }

    private static ChatViewModel Chat(DesktopTestContext session)
    {
        var chat = new ChatViewModel(session.Client, _ => { });
        chat.Receive(Room with { Members = [Me, Sikk, Sidus, Carol] }, chat.Message(Room, "$hi", Sikk, "Hi", Noon));
        return chat;
    }
}
