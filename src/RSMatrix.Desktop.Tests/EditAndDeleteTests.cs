using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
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
        var session = new EditSession();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        var mine = Find(room, "$mine");
        var other = Find(room, "$alice");
        room.Draft = "half-written";
        room.StartReplyCommand.Execute(other);
        session.Calls.Clear();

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
        // Typing only for the restored draft, never for the text being edited.
        await Assert.That(string.Join(",", session.Calls)).IsEqualTo("typing True,edit $mine Hello there");
    }

    [Test]
    public async Task A_Failed_Edit_Puts_The_Old_Text_Back()
    {
        var session = new EditSession { Fail = true };
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        var mine = Find(room, "$mine");

        room.StartEditCommand.Execute(mine);
        room.Draft = "Changed";
        await room.SendCommand.ExecuteAsync(null);

        await Assert.That(mine.Body).IsEqualTo("Hello");
        await Assert.That(mine.IsEdited).IsFalse();
        await Assert.That(room.Issue).IsEqualTo("Couldn't edit the message: Refused.");
    }

    [Test]
    public async Task Only_Own_Text_Messages_Can_Be_Edited_And_Up_Picks_The_Newest()
    {
        await using var chat = Chat(new EditSession());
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
        var session = new EditSession();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        var mine = Find(room, "$mine");

        room.DeleteCommand.Execute(mine);
        await Assert.That(chat.Question?.Quote).IsEqualTo("Hello");
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);
        await Assert.That(chat.Question).IsNull();
        await Assert.That(session.Calls).IsEmpty();

        room.DeleteCommand.Execute(mine);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));
        await Assert.That(mine.IsDeleted).IsTrue();
        await Assert.That(chat.Question).IsNull();
        await Assert.That(string.Join(",", session.Calls)).IsEqualTo("delete $mine");
    }

    [Test]
    public async Task Messages_Of_Others_Can_Be_Deleted_Only_With_Permission()
    {
        var session = new EditSession();
        await using var chat = Chat(session);
        var room = chat.Rooms.Single();
        var alices = Find(room, "$alice");

        room.DeleteCommand.Execute(alices);
        await Assert.That(chat.Question?.Title).IsEqualTo("Delete Alice's message?");
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices[0]);

        chat.UpdateRoom(Room with { RestrictedEvents = ["m.room.redaction"] });
        await Assert.That(room.CanDelete(alices)).IsFalse();
        await Assert.That(room.CanDelete(Find(room, "$mine"))).IsTrue();
        room.DeleteCommand.Execute(alices);
        await Assert.That(chat.Question).IsNull();
    }

    [Test]
    public async Task A_Failed_Deletion_Brings_The_Message_Back()
    {
        await using var chat = Chat(new EditSession { Fail = true });
        var room = chat.Rooms.Single();
        var mine = Find(room, "$mine");

        room.DeleteCommand.Execute(mine);
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));

        await Assert.That(mine.IsDeleted).IsFalse();
        await Assert.That(mine.Body).IsEqualTo("Hello");
        await Assert.That(room.Issue).IsEqualTo("Couldn't delete the message: Refused.");
    }

    [Test]
    public async Task A_Sent_Message_Is_Pending_Until_The_Server_Confirms_It_And_A_Failed_One_Stays_As_Not_Sent()
    {
        var session = new SendSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Receive(Room, Text(chat, "$alice", Alice, "Hi"));
        var room = chat.Rooms.Single();

        room.Draft = "First";
        var first = room.SendCommand.ExecuteAsync(null);
        var pending = room.Timeline.Items.OfType<MessageViewModel>().Last();
        await Assert.That(pending.IsPending).IsTrue();
        session.Answers.Dequeue().SetResult("$first");
        await first;
        await Assert.That(pending.IsPending).IsFalse();
        await Assert.That(pending.EventId).IsEqualTo("$first");

        room.Draft = "Second";
        var second = room.SendCommand.ExecuteAsync(null);
        var failed = room.Timeline.Items.OfType<MessageViewModel>().Last();
        session.Answers.Dequeue().SetException(new InvalidOperationException("Offline."));
        await second;
        await Assert.That(failed.IsPending).IsFalse();
        await Assert.That(failed.SendError).IsEqualTo("Offline.");
        await Assert.That(failed.Body).IsEqualTo("Second");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_Echo_Sets_The_Encryption_Indicator_And_Regroups_The_Local_Message(bool echoFirst)
    {
        var session = new SendSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var encrypted = Room with { IsEncrypted = true };
        chat.Receive(encrypted, chat.Message(encrypted, "$previous", Me, "Hello", DateTimeOffset.Now,
            encryptionSource: MessageEncryptionSource.SenderDevice));
        var room = chat.Rooms.Single();
        room.Draft = "Again";
        var sending = room.SendCommand.ExecuteAsync(null);
        var pending = room.Timeline.LastMessage!;
        await Assert.That(pending.IsSentInPlaintext).IsFalse();
        await Assert.That(pending.ShowBackupInfo).IsFalse();
        await Assert.That(pending.IsGroupStart).IsFalse();

        var echo = chat.Message(encrypted, "$sent", Me, "Again", Noon,
            encryptionSource: MessageEncryptionSource.KeyBackup, transactionId: pending.TransactionId);
        if (echoFirst)
            chat.Receive(encrypted, echo);
        session.Answers.Dequeue().SetResult("$sent");
        await sending;
        if (!echoFirst)
            chat.Receive(encrypted, echo);

        await Assert.That(room.Timeline.MessageCount).IsEqualTo(2);
        await Assert.That(pending.ShowBackupInfo).IsTrue();
        await Assert.That(pending.IsGroupStart).IsTrue();
    }

    [Test]
    public async Task The_Sync_Echo_Confirms_A_Message_Before_The_Send_Returns()
    {
        var session = new SendSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Receive(Room, Text(chat, "$alice", Alice, "Hi"));
        var room = chat.Rooms.Single();
        room.Draft = "Hello";
        var sending = room.SendCommand.ExecuteAsync(null);
        var pending = room.Timeline.Items.OfType<MessageViewModel>().Last();

        // Another device of ours sends the same text meanwhile; it has no transaction ID of this client.
        chat.Receive(Room, Text(chat, "$phone", Me, "Hello"));
        await Assert.That(pending.IsPending).IsTrue();

        chat.Receive(Room, Text(chat, "$hello", Me, "Hello", transactionId: pending.TransactionId));
        await Assert.That(pending.IsPending).IsFalse();
        await Assert.That(pending.EventId).IsEqualTo("$hello");

        session.Answers.Dequeue().SetResult("$hello");
        await sending;
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.Body).ToList())
            .IsEquivalentTo(["Hi", "Hello", "Hello"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.EventId).ToList())
            .IsEquivalentTo(["$alice", "$hello", "$phone"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Sync_Echo_Of_A_Message_That_Failed_To_Send_Shows_It_Arrived()
    {
        var session = new SendSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Receive(Room, Text(chat, "$alice", Alice, "Hi"));
        var room = chat.Rooms.Single();
        room.Draft = "Hello";
        var sending = room.SendCommand.ExecuteAsync(null);
        var message = room.Timeline.Items.OfType<MessageViewModel>().Last();
        session.Answers.Dequeue().SetException(new TimeoutException("The answer got lost."));
        await sending;
        await Assert.That(message.SendError).IsNotNull();

        chat.Receive(Room, Text(chat, "$hello", Me, "Hello", transactionId: message.TransactionId));

        await Assert.That(message.SendError).IsNull();
        await Assert.That(message.EventId).IsEqualTo("$hello");
        await Assert.That(room.Timeline.MessageCount).IsEqualTo(2);
    }

    [Test]
    public async Task LateEcho_DoesNotOverwriteOptimisticEdit_AndFailedEditKeepsEchoEncryptionSource()
    {
        var session = new SendSession();
        await using var chat = new ChatViewModel(session, _ => { });
        var encrypted = Room with { IsEncrypted = true };
        chat.Join(encrypted);
        var room = chat.Rooms.Single();

        room.Draft = "Original";
        var sending = room.SendCommand.ExecuteAsync(null);
        var sent = room.Timeline.LastMessage!;
        session.Answers.Dequeue().SetResult("$sent");
        await sending;

        room.StartEditCommand.Execute(sent);
        room.Draft = "Edited";
        var editing = room.SendCommand.ExecuteAsync(null);
        await Assert.That(sent.Body).IsEqualTo("Edited");
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: Edited");

        // The original send's echo arrives while the edit is still in flight.
        chat.Receive(encrypted, chat.Message(encrypted, "$sent", Me, "Original", DateTimeOffset.Now,
            encryptionSource: MessageEncryptionSource.KeyBackup, transactionId: sent.TransactionId));
        await Assert.That(sent.Body).IsEqualTo("Edited");
        await Assert.That(sent.IsEdited).IsTrue();
        await Assert.That(sent.ShowBackupInfo).IsTrue();

        session.EditAnswers.Dequeue().SetException(new InvalidOperationException("Refused."));
        await editing;
        await Assert.That(sent.Body).IsEqualTo("Original");
        await Assert.That(sent.IsEdited).IsFalse();
        await Assert.That(sent.ShowBackupInfo).IsTrue();
        await Assert.That(room.LastMessagePreview).IsEqualTo("You: Original");
    }

    [Test]
    public async Task FailedEditOrDeletion_DoesNotOverwriteNewerUpdate()
    {
        var session = new SendSession();
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Receive(Room, Text(chat, "$m1", Me, "Original"));
        chat.Receive(Room, Text(chat, "$m2", Me, "Second"));
        var room = chat.Rooms.Single();
        var m1 = Find(room, "$m1");
        var m2 = Find(room, "$m2");

        room.StartEditCommand.Execute(m1);
        room.Draft = "Attempt 1";
        var firstEdit = room.SendCommand.ExecuteAsync(null);
        var firstAnswer = session.EditAnswers.Dequeue();

        // A newer update arrives from the server before the first edit fails.
        chat.Apply(new MessageUpdated(Room.RoomId, "$m1", chat.Message(Room, "$m1", Me, "Server edit", Noon, isEdited: true)));
        firstAnswer.SetException(new InvalidOperationException("Refused."));
        await firstEdit;
        await Assert.That(m1.Body).IsEqualTo("Server edit");
        await Assert.That(m1.IsEdited).IsTrue();

        // Same when a deletion fails after a newer edit arrived.
        var deleting = room.DeleteAsync(m2);
        var deleteAnswer = session.DeleteAnswers.Dequeue();
        chat.Apply(new MessageUpdated(Room.RoomId, "$m2", chat.Message(Room, "$m2", Me, "Edited elsewhere", Noon, isEdited: true)));
        deleteAnswer.SetException(new InvalidOperationException("Refused."));
        await deleting;
        await Assert.That(m2.IsDeleted).IsFalse();
        await Assert.That(m2.Body).IsEqualTo("Edited elsewhere");
    }

    private static ChatViewModel Chat(EditSession session)
    {
        var chat = new ChatViewModel(session, _ => { });
        chat.Receive(Room, Text(chat, "$alice", Alice, "Hi"));
        chat.Receive(Room, Text(chat, "$mine", Me, "Hello"));
        chat.Receive(Room, chat.Message(Room, "$file", Me, "notes.txt", Noon, Models.MessageKind.File));
        return chat;
    }

    private static MessageViewModel Find(RoomViewModel room, string eventId) => room.Timeline.Messages.Find(eventId)!;

    private static Models.Message Text(ChatViewModel chat, string eventId, ChatUser sender, string body, string? transactionId = null)
        => chat.Message(Room, eventId, sender, body, Noon, transactionId: transactionId);

    /// <summary>Each sent message, edit or deletion waits for an answer from its queue.</summary>
    private sealed class SendSession : TestChatSession
    {
        public Queue<TaskCompletionSource<string>> Answers { get; } = [];
        public Queue<TaskCompletionSource> EditAnswers { get; } = [];
        public Queue<TaskCompletionSource> DeleteAnswers { get; } = [];

        public override Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions, string? replyToEventId,
            string? threadRootId, string transactionId, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource<string>();
            Answers.Enqueue(answer);
            return answer.Task;
        }

        public override Task EditMessageAsync(string roomId, string eventId, string text, IReadOnlyList<TextMention> mentions,
            CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource();
            EditAnswers.Enqueue(answer);
            return answer.Task;
        }

        public override Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource();
            DeleteAnswers.Enqueue(answer);
            return answer.Task;
        }
    }

    /// <summary>Records edits, deletions and typing; <see cref="Fail"/> makes edits and deletions throw.</summary>
    private sealed class EditSession : TestChatSession
    {
        public bool Fail { get; init; }
        public List<string> Calls { get; } = [];

        public override Task EditMessageAsync(string roomId, string eventId, string text, IReadOnlyList<TextMention> mentions,
            CancellationToken cancellationToken)
        {
            Calls.Add($"edit {eventId} {text}");
            return Fail ? Task.FromException(new InvalidOperationException("Refused.")) : Task.CompletedTask;
        }

        public override Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        {
            Calls.Add($"delete {eventId}");
            return Fail ? Task.FromException(new InvalidOperationException("Refused.")) : Task.CompletedTask;
        }

        public override Task SetTypingAsync(string roomId, bool isTyping, CancellationToken cancellationToken)
        {
            Calls.Add($"typing {isTyping}");
            return Task.CompletedTask;
        }
    }
}
