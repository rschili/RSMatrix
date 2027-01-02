using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using static RSMatrix.Desktop.Tests.DesktopTestContext;
using MessageEncryptionSource = RSMatrix.Models.MessageEncryptionSource;

namespace RSMatrix.Desktop.Tests;

public class EditAndDeleteTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TestRoom Room = new("!room:example.org", "Room");
    private static readonly ChatUser Me = new("@me:example.org", "Me");
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

    [Test]
    public async Task Editing_Shows_The_New_Text_And_Gives_Back_The_Draft()
    {
        await using var chat = Chat();
        var room = chat.Rooms.Single();
        var mine = Find(room, "$mine");
        var other = Find(room, "$alice");
        room.Draft = "half-written";
        room.StartReplyCommand.Execute(other);

        room.StartEditCommand.Execute(mine);
        await Assert.That(room.Draft).IsEqualTo("Hello");
        await Assert.That(room.ReplyingTo).IsNull();
        room.Draft = "Hello there";
        await room.SendCommand.ExecuteAsync(null);

        await Assert.That(mine.Body).IsEqualTo("Hello there");
        await Assert.That(mine.IsEdited).IsTrue();
        await Assert.That(room.IsEditing).IsFalse();
        await Assert.That(room.Draft).IsEqualTo("half-written");
        await Assert.That(room.ReplyingTo).IsEqualTo(other);
        await Assert.That(room.Timeline.MessageCount).IsEqualTo(3);
    }

    [Test]
    public async Task Markdown_Reply_Matches_Its_Echo_And_Can_Be_Edited_Back_To_Plain_Text()
    {
        using var session = new DesktopTestContext();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        room.StartReplyCommand.Execute(Find(room, "$alice"));
        room.Draft = "```\n  a < b\n```";
        await room.SendCommand.ExecuteAsync(null);

        var sent = room.Timeline.LastMessage!;
        var local = sent.Content.Blocks.Single();
        await Assert.That(local).IsEqualTo(new CodeBlock("  a < b", null));
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: a < b");
        var request = session.Context.Requests.Single(r => r.Path.Contains("/send/"));
        var content = System.Text.Json.JsonSerializer.Deserialize<Models.RoomMessageContent>(request.Body)!;
        await Assert.That(content.Body).IsEqualTo("```\n  a < b\n```");
        await Assert.That(content.Format).IsEqualTo("org.matrix.custom.html");
        await Assert.That(sent.ReplyToEventId).IsEqualTo("$alice");
        chat.Receive(Room, chat.Message(Room, sent.EventId, Me, content.Body!, DateTimeOffset.Now,
            html: content.FormattedBody, transactionId: sent.TransactionId, replyToEventId: "$alice"));
        await Assert.That(sent.Content.Blocks.Single()).IsEqualTo(local);
        await Assert.That(sent.PreviewText).IsEqualTo("a < b");
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: a < b");

        room.StartEditCommand.Execute(sent);
        await Assert.That(room.Draft).IsEqualTo(content.Body);
        room.Draft = "a < b";
        await room.SendCommand.ExecuteAsync(null);
        var body = session.Context.Requests.Last(r => r.Path.Contains("/send/")).Body;
        var edit = System.Text.Json.JsonSerializer.Deserialize<Models.RoomMessageContent>(body)!.NewContent!;
        await Assert.That(edit.FormattedBody).IsNull();
        await Assert.That(edit.Body).IsEqualTo("a < b");
        await Assert.That(sent.Content.Blocks.Single()).IsTypeOf<ParagraphBlock>();
    }

    [Test]
    public async Task Editing_A_Synced_Reply_Keeps_Its_Quoted_Markdown_Link()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        const string text = "> <https://example.org>\n\n**Look here**";
        var original = MessageFormatter.Format(text, []);
        await session.SyncOwnMessageAsync(Room.RoomId, new()
        {
            MsgType = "m.text", Body = original.Body, Format = "org.matrix.custom.html", FormattedBody = original.Html,
            RelatesTo = new() { InReplyTo = new() { EventId = "$original" } },
        });
        await chat.ApplyPendingUpdatesAsync();
        var room = chat.Rooms.Single();
        room.EditLastMessage();
        await Assert.That(room.Draft).IsEqualTo(text);
        room.Draft += "!";
        await room.SendCommand.ExecuteAsync(null);
        var body = session.Context.Requests.Single(r => r.Path.Contains("/send/")).Body;
        var edit = System.Text.Json.JsonSerializer.Deserialize<Models.RoomMessageContent>(body)!.NewContent!;
        await Assert.That(edit.Body).IsEqualTo(text + "!");
        await Assert.That(edit.FormattedBody).Contains("<blockquote>");
    }

    [Test]
    public async Task Only_Own_Text_Messages_Can_Be_Edited_And_Up_Picks_The_Newest()
    {
        await using var chat = Chat();
        var room = chat.Rooms.Single();
        await Assert.That(Find(room, "$alice").CanEdit).IsFalse();
        await Assert.That(Find(room, "$file").CanEdit).IsFalse();
        await Assert.That(room.CanDelete(Find(room, "$file"))).IsTrue();

        // The newest own message is a file, so Up does nothing.
        room.EditLastMessage();
        await Assert.That(room.IsEditing).IsFalse();

        chat.Receive(Room, Text(chat, "$later", Me, "Later"));
        room.EditLastMessage();
        await Assert.That(room.Editing).IsEqualTo(Find(room, "$later"));
        room.CancelEditCommand.Execute(null);
        await Assert.That(room.Draft).IsEqualTo("");
    }

    [Test]
    public async Task Deleting_Asks_First_And_Shows_The_Message_As_Deleted()
    {
        await using var chat = Chat();
        var room = chat.Rooms.Single();
        var mine = Find(room, "$mine");

        room.DeleteCommand.Execute(mine);
        await Assert.That(chat.Question?.Quote).IsEqualTo("Hello");
        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(mine.IsDeleted).IsFalse();

        room.DeleteCommand.Execute(mine);
        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));
        await Assert.That(mine.IsDeleted).IsTrue();
        await Assert.That(chat.Question).IsNull();
    }

    [Test]
    public async Task Messages_Of_Others_Can_Be_Deleted_Only_With_Permission()
    {
        await using var chat = Chat();
        var room = chat.Rooms.Single();
        var alices = Find(room, "$alice");

        room.DeleteCommand.Execute(alices);
        await Assert.That(chat.Question?.Title).IsEqualTo("Delete Alice's message?");
        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);

        chat.UpdateRoom(Room with { RestrictedEvents = ["m.room.redaction"] });
        await Assert.That(room.CanDelete(alices)).IsFalse();
        await Assert.That(room.CanDelete(Find(room, "$mine"))).IsTrue();
        room.DeleteCommand.Execute(alices);
        await Assert.That(chat.Question).IsNull();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Failed_Changes_Roll_Back_Unless_A_Newer_Edit_Arrived(bool delete, bool newerEdit)
    {
        using var session = new DesktopTestContext();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        var mine = Find(room, "$mine");
        var response = session.DelayResponse(delete ? "/redact/$mine" : "/send/m.room.message");
        Task changing;
        if (delete)
            changing = room.DeleteAsync(mine);
        else
        {
            room.StartEditCommand.Execute(mine);
            room.Draft = "Changed";
            changing = room.SendCommand.ExecuteAsync(null);
        }
        await Assert.That(delete ? mine.IsDeleted : mine.IsEdited).IsTrue();
        await Assert.That(mine.CanEdit).IsFalse();
        await Assert.That(room.CanDelete(mine)).IsFalse();
        if (newerEdit)
            chat.ChangeMessage(chat.Message(Room, "$mine", Me, "Server edit", Noon, isEdited: true));
        response.SetException(new InvalidOperationException("Refused."));
        await changing;
        await Assert.That(mine.IsDeleted).IsFalse();
        await Assert.That(mine.CanEdit).IsTrue();
        await Assert.That(room.CanDelete(mine)).IsTrue();
        await Assert.That(mine.IsEdited).IsEqualTo(newerEdit);
        await Assert.That(mine.Body).IsEqualTo(newerEdit ? "Server edit" : "Hello");
        await Assert.That(chat.MainPane.Issue).Contains("Refused.");
    }

    [Test]
    public async Task A_Late_Echo_Confirms_A_Failed_Send()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        var room = chat.Rooms.Single();
        room.Draft = "Hello";
        var response = session.DelayResponse("/send/m.room.message");
        var sending = room.SendCommand.ExecuteAsync(null);
        var message = room.Timeline.LastMessage!;
        await Assert.That(message.IsPending).IsTrue();
        response.SetException(new TimeoutException("Offline."));
        await sending;
        await Assert.That(message.IsPending).IsFalse();
        await Assert.That(message.SendError).IsEqualTo("Offline.");
        await Assert.That(message.Body).IsEqualTo("Hello");

        chat.Receive(Room, Text(chat, "$hello", Me, "Hello", transactionId: message.TransactionId));
        await Assert.That(message.SendError).IsNull();
        await Assert.That(message.EventId).IsEqualTo("$hello");
        await Assert.That(room.Timeline.MessageCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_Echo_Sets_The_Encryption_Indicator_And_Regroups_The_Local_Message(bool echoFirst)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var encrypted = Room with { IsEncrypted = true };
        chat.Receive(encrypted, chat.Message(encrypted, "$previous", Me, "Hello", DateTimeOffset.Now,
            encryptionSource: MessageEncryptionSource.SenderDevice));
        var room = chat.Rooms.Single();
        var pending = room.CreateLocalMessageViewModel(DateTimeOffset.Now, Models.MessageKind.Text, "Again",
            PlainTextParser.Parse("Again"), transactionId: "local");
        pending.IsPending = true;
        room.Timeline.Append(pending);
        await Assert.That(pending.IsSentInPlaintext).IsFalse();
        await Assert.That(pending.ShowBackupInfo).IsFalse();
        await Assert.That(pending.IsGroupStart).IsFalse();

        var echo = chat.Message(encrypted, "$sent", Me, "Again", Noon,
            encryptionSource: MessageEncryptionSource.KeyBackup, transactionId: pending.TransactionId);
        if (echoFirst)
            chat.Receive(encrypted, echo);
        room.ConfirmSent(pending, "$sent");
        await Assert.That(pending.IsPending).IsFalse();
        await Assert.That(pending.EventId).IsEqualTo("$sent");
        if (!echoFirst)
            chat.Receive(encrypted, echo);

        await Assert.That(room.Timeline.MessageCount).IsEqualTo(2);
        await Assert.That(pending.ShowBackupInfo).IsTrue();
        await Assert.That(pending.IsGroupStart).IsTrue();
    }

    [Test]
    public async Task The_Sync_Echo_Confirms_A_Message_Before_The_Send_Returns()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Receive(Room, Text(chat, "$alice", Alice, "Hi"));
        var room = chat.Rooms.Single();
        room.Draft = "Hello";
        var response = session.DelayResponse("/send/m.room.message");
        var sending = room.SendCommand.ExecuteAsync(null);
        var pending = room.Timeline.LastMessage!;

        // Another device of ours sends the same text meanwhile; it has no transaction ID of this client.
        chat.Receive(Room, Text(chat, "$phone", Me, "Hello"));
        await Assert.That(pending.IsPending).IsTrue();

        chat.Receive(Room, Text(chat, "$hello", Me, "Hello", transactionId: pending.TransactionId));
        await Assert.That(pending.IsPending).IsFalse();
        await Assert.That(pending.EventId).IsEqualTo("$hello");

        await Assert.That(session.Context.Requests.Single(r => r.Path.Contains("/send/")).Path).EndsWith("/" + pending.TransactionId);
        response.SetResult(Json(new { event_id = "$hello" }));
        await sending;
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.Body).ToList())
            .IsEquivalentTo(["Hi", "Hello", "Hello"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.EventId).ToList())
            .IsEquivalentTo(["$alice", "$hello", "$phone"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task LateEcho_DoesNotOverwriteOptimisticEdit_AndFailedEditKeepsEchoEncryptionSource()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        var room = chat.Rooms.Single();
        room.Draft = "Original";
        await room.SendCommand.ExecuteAsync(null);
        var sent = room.Timeline.LastMessage!;
        var response = session.DelayResponse("/send/m.room.message");
        room.StartEditCommand.Execute(sent);
        room.Draft = "Edited";
        var editing = room.SendCommand.ExecuteAsync(null);
        await Assert.That(sent.Body).IsEqualTo("Edited");
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: Edited");

        // The original send's echo arrives while the edit is still in flight.
        chat.Receive(Room, chat.Message(Room, "$sent", Me, "Original", DateTimeOffset.Now,
            encryptionSource: MessageEncryptionSource.KeyBackup, transactionId: sent.TransactionId));
        await Assert.That(sent.Body).IsEqualTo("Edited");
        await Assert.That(sent.IsEdited).IsTrue();
        await Assert.That(sent.ShowBackupInfo).IsTrue();

        response.SetException(new InvalidOperationException("Refused."));
        await editing;
        await Assert.That(sent.Body).IsEqualTo("Original");
        await Assert.That(sent.IsEdited).IsFalse();
        await Assert.That(sent.ShowBackupInfo).IsTrue();
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: Original");
    }

    private static ChatViewModel Chat(DesktopTestContext? session = null)
    {
        var chat = new ChatViewModel((session ?? new DesktopTestContext()).Client, _ => { });
        chat.Receive(Room, Text(chat, "$alice", Alice, "Hi"));
        chat.Receive(Room, Text(chat, "$mine", Me, "Hello"));
        chat.Receive(Room, chat.Message(Room, "$file", Me, "notes.txt", Noon, Models.MessageKind.File));
        return chat;
    }

    private static MessageViewModel Find(RoomViewModel room, string eventId) => room.Timeline.Messages.Find(eventId)!;

    private static Models.Message Text(ChatViewModel chat, string eventId, ChatUser sender, string body, string? transactionId = null)
        => chat.Message(Room, eventId, sender, body, Noon, transactionId: transactionId);
}
