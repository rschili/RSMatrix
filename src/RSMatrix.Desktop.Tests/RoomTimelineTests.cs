using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;
using RSMatrix.Tests;

namespace RSMatrix.Desktop.Tests;

public sealed class RoomTimelineTests : IDisposable
{
    private const string RoomId = "!room:example.org";
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly ChatUser Carol = new("@carol:example.org", "Carol");
    private static readonly ChatUser Dave = new("@dave:example.org", "Dave");
    private static readonly ChatUser Erin = new("@erin:example.org", "Erin");
    private static readonly ChatUser Me = new("@rob:example.org", "Rob");
    private readonly MatrixTestContext _context = new(userId: Me.UserId);

    public void Dispose() => _context.Dispose();

    private ReadReceipt Receipt(string eventId, ChatUser user)
        => new(TestRoomExtensions.ToRoomUser(_context.Room(RoomId), user), eventId, Noon);

    [Test]
    public async Task Messages_From_The_Same_Sender_Are_Grouped_Within_Five_Minutes()
    {
        var timeline = CreateTimeline();
        var first = Message("$1", Alice, Noon);
        var second = Message("$2", Alice, Noon.AddMinutes(4));
        var later = Message("$3", Alice, Noon.AddMinutes(10));
        var other = Message("$4", Bob, Noon.AddMinutes(11));

        foreach (var message in new[] { first, second, later, other })
            timeline.Append(message);

        await Assert.That(timeline.Items[0]).IsTypeOf<DaySeparatorViewModel>();
        await Assert.That(new[] { first.IsGroupStart, second.IsGroupStart, later.IsGroupStart, other.IsGroupStart })
            .IsEquivalentTo([true, false, true, true]);
    }

    [Test]
    public async Task Duplicates_Are_Ignored()
    {
        var timeline = CreateTimeline();

        await Assert.That(timeline.Append(Message("$1", Alice, Noon))).IsTrue();
        await Assert.That(timeline.Append(Message("$1", Alice, Noon))).IsFalse();
        await Assert.That(timeline.Prepend([Message("$1", Alice, Noon)])).IsEqualTo(0);
        await Assert.That(timeline.MessageCount).IsEqualTo(1);
    }

    [Test]
    public async Task The_New_Line_Waits_For_Its_Message_And_Sits_Below_The_Day_Separator()
    {
        var timeline = CreateTimeline();
        timeline.Append(Message("$2", Alice, Noon));
        timeline.FirstUnreadEventId = "$1";
        await Assert.That(timeline.Items.OfType<UnreadLineViewModel>()).IsEmpty();

        var unread = Message("$1", Bob, Noon.AddDays(-1));
        timeline.Prepend([Message("$0", Alice, Noon.AddDays(-1)), unread]);

        var index = timeline.Items.IndexOf(unread);
        await Assert.That(timeline.Items[index - 1]).IsTypeOf<UnreadLineViewModel>();
        await Assert.That(timeline.Items[0]).IsTypeOf<DaySeparatorViewModel>();

        timeline.FirstUnreadEventId = null;
        await Assert.That(timeline.Items.OfType<UnreadLineViewModel>()).IsEmpty();
    }

    [Test]
    public async Task History_From_The_Same_Day_Shares_The_Day_Separator()
    {
        var timeline = CreateTimeline();
        var existing = Message("$2", Alice, Noon.AddMinutes(1));
        timeline.Append(existing);

        var added = timeline.Prepend([Message("$0", Bob, Noon.AddDays(-1)), Message("$1", Alice, Noon)]);

        await Assert.That(added).IsEqualTo(2);
        await Assert.That(timeline.Items.OfType<DaySeparatorViewModel>().Count()).IsEqualTo(2);
        await Assert.That(timeline.Items.Last()).IsSameReferenceAs(existing);
        await Assert.That(existing.IsGroupStart).IsFalse();
    }

    [Test]
    public async Task A_Sent_Message_Whose_Echo_Arrived_First_Is_Removed()
    {
        var timeline = CreateTimeline();
        var pending = Message("", Alice, Noon);
        timeline.Append(pending);
        timeline.Append(Message("$sent", Alice, Noon));

        timeline.ConfirmSent(pending, "$sent");

        await Assert.That(timeline.MessageCount).IsEqualTo(1);
        await Assert.That(timeline.Items.Contains(pending)).IsFalse();
    }

    [Test]
    public async Task A_Sent_Message_Takes_Its_Event_Id_So_The_Echo_Is_Ignored()
    {
        var timeline = CreateTimeline();
        var pending = Message("", Alice, Noon);
        timeline.Append(pending);

        timeline.ConfirmSent(pending, "$sent");

        await Assert.That(timeline.Append(Message("$sent", Alice, Noon))).IsFalse();
        await Assert.That(pending.EventId).IsEqualTo("$sent");
    }

    [Test]
    public async Task Reactions_With_The_Same_Key_Are_Counted_Once_Per_Sender()
    {
        var timeline = CreateTimeline();
        var message = Message("$1", Alice, Noon);
        timeline.Append(message);

        timeline.Messages.AddReaction("$1", "🍪", Bob);
        timeline.Messages.AddReaction("$1", "🍪", Bob);
        timeline.Messages.AddReaction("$1", "🍪", Me);
        timeline.Messages.AddReaction("$1", "👍", Alice);

        await Assert.That(message.Reactions.Select(r => (r.Key, r.Count, r.IncludesMe)))
            .IsEquivalentTo([("🍪", 2, true), ("👍", 1, false)]);
        await Assert.That(message.Reactions[0].SenderNames).IsEqualTo("Bob and Rob");
        await Assert.That(message.HasReacted("🍪")).IsTrue();
    }

    [Test]
    public async Task A_Removed_Reaction_Drops_Its_Pill_When_Nobody_Is_Left()
    {
        var timeline = CreateTimeline();
        var message = Message("$1", Alice, Noon);
        timeline.Append(message);
        timeline.Messages.AddReaction("$1", "🍪", Bob);
        timeline.Messages.AddReaction("$1", "🍪", Me);

        timeline.Messages.RemoveReaction("$1", "🍪", Me);
        await Assert.That(message.Reactions.Single().IncludesMe).IsFalse();

        timeline.Messages.RemoveReaction("$1", "🍪", Bob);
        await Assert.That(message.Reactions).IsEmpty();
    }

    [Test]
    public async Task Receipts_Wait_For_Messages_From_History_And_Reactions_Come_With_Them()
    {
        var timeline = CreateTimeline();
        timeline.Append(Message("$2", Alice, Noon));
        timeline.Messages.AddReaction("$1", "👍", Bob);
        timeline.Messages.ApplyReceipt(Receipt("$1", Bob));

        var room = _context.Room(RoomId);
        var older = Message("$1", Bob, Noon.AddMinutes(-10),
            reactions: [new Reaction("🎉", [TestRoomExtensions.ToRoomUser(room, Alice), TestRoomExtensions.ToRoomUser(room, Me)])]);
        timeline.Prepend([older]);

        await Assert.That(older.ReadBy.Single()).IsEqualTo(Bob);
        await Assert.That(older.Reactions.Single().Key).IsEqualTo("🎉");
        await Assert.That(older.Reactions.Single().IncludesMe).IsTrue();
    }

    [Test]
    public async Task A_Receipt_Moves_The_Reader_To_The_Newer_Message()
    {
        var timeline = CreateTimeline();
        var first = Message("$1", Alice, Noon);
        var second = Message("$2", Alice, Noon.AddMinutes(1));
        timeline.Append(first);
        timeline.Append(second);

        timeline.Messages.ApplyReceipt(Receipt("$1", Bob));
        timeline.Messages.ApplyReceipt(Receipt("$1", Carol));
        timeline.Messages.ApplyReceipt(Receipt("$2", Bob));

        await Assert.That(first.ReadBy).IsEquivalentTo([Carol]);
        await Assert.That(second.ReadBy).IsEquivalentTo([Bob]);
        await Assert.That(first.ReadersToolTip).IsEqualTo("Seen by Carol");

        // The same receipt again leaves the avatars alone.
        var readers = second.ReadBy;
        timeline.Messages.ApplyReceipt(Receipt("$2", Bob));
        await Assert.That(second.ReadBy).IsSameReferenceAs(readers);
    }

    [Test]
    public async Task Own_Receipts_Are_Not_Shown()
    {
        var timeline = CreateTimeline();
        var message = Message("$1", Alice, Noon);
        timeline.Append(message);

        timeline.Messages.ApplyReceipt(Receipt("$1", Me));

        await Assert.That(message.HasReaders).IsFalse();
        await Assert.That(message.ReadersToolTip).IsNull();
    }

    [Test]
    public async Task A_Reader_Gets_The_Name_And_Picture_From_Their_Message()
    {
        var timeline = CreateTimeline();
        var read = Message("$1", Alice, Noon);
        timeline.Append(read);
        timeline.Messages.ApplyReceipt(Receipt("$1", new ChatUser(Bob.UserId, "bob")));

        var bobWithPicture = Bob with { AvatarUrl = "mxc://example.org/bob" };
        timeline.Append(Message("$0", bobWithPicture, Noon.AddMinutes(-5)));

        await Assert.That(read.ReadBy.Single()).IsEqualTo(bobWithPicture);
    }

    [Test]
    public async Task Many_Readers_Show_Three_Avatars_And_The_Rest_As_A_Number()
    {
        var timeline = CreateTimeline();
        var message = Message("$1", Alice, Noon);
        timeline.Append(message);

        foreach (var reader in new[] { Bob, Carol, Dave, Erin })
            timeline.Messages.ApplyReceipt(Receipt("$1", reader));

        await Assert.That(message.ReaderAvatars.Count).IsEqualTo(3);
        await Assert.That(message.ReaderOverflowText).IsEqualTo("+1");
        await Assert.That(message.ReadersToolTip).IsEqualTo("Seen by 4 people\nBob, Carol, Dave and Erin");
    }

    [Test]
    public async Task Long_Name_Lists_End_With_The_Number_Of_Others()
    {
        var users = Enumerable.Range(1, 12).Select(i => new ChatUser($"@u{i}:example.org", $"U{i}")).ToList();

        await Assert.That(MessageViewModel.JoinNames(users[..10])).IsEqualTo("U1, U2, U3, U4, U5, U6, U7, U8, U9 and U10");
        await Assert.That(MessageViewModel.JoinNames(users)).IsEqualTo("U1, U2, U3, U4, U5, U6, U7, U8, U9 and 3 others");
    }

    [Test]
    public async Task A_Reply_Links_To_Its_Target_Even_When_The_Target_Loads_Later()
    {
        var timeline = CreateTimeline();
        var reply = Message("$2", Bob, Noon, replyTo: "$1");
        timeline.Append(reply);
        await Assert.That(reply.ReplyToPreview).IsEqualTo("Original message isn't loaded");

        var target = Message("$1", Alice, Noon.AddMinutes(-1));
        timeline.Prepend([target]);

        await Assert.That(reply.ReplyTo).IsSameReferenceAs(target);
        await Assert.That(reply.ReplyToName).IsEqualTo("Alice");
    }

    [Test]
    public async Task Personal_Cue_Follows_Edited_Mentions_And_Late_Reply_Targets()
    {
        var timeline = CreateTimeline();
        var reply = Message("$2", Alice, Noon, replyTo: "$1");
        timeline.Append(reply);
        await Assert.That(reply.IsDirectedAtMe).IsFalse();

        timeline.Messages.ApplyUpdate(_context.Client.BuildMessage(RoomId, "$2", Alice, "Hi", Noon, isEdited: true, mentions: [Me]));
        await Assert.That(reply.IsDirectedAtMe).IsTrue();
        timeline.Messages.ApplyUpdate(SdkMessage("$2", Alice, Noon, "Hi everyone", isEdited: true));
        await Assert.That(reply.IsDirectedAtMe).IsFalse();

        timeline.Prepend([Message("$1", Me, Noon.AddMinutes(-1))]);
        await Assert.That(reply.IsDirectedAtMe).IsTrue();
        timeline.Messages.ApplyUpdate(SdkMessage("$2", Alice, Noon, "", isDeleted: true));
        await Assert.That(reply.IsDirectedAtMe).IsFalse();
    }

    [Test]
    public async Task A_Missing_Reply_Target_Is_Requested_Once_And_Replaced_By_The_Timeline_Copy()
    {
        var timeline = CreateTimeline();
        var missing = new List<string>();
        timeline.Messages.ReplyTargetMissing += missing.Add;
        var first = Message("$2", Bob, Noon, replyTo: "$1");
        timeline.Append(first);
        timeline.Append(Message("$3", Carol, Noon.AddMinutes(1), replyTo: "$1"));
        await Assert.That(missing).IsEquivalentTo(["$1"]);

        var loaded = Message("$1", Alice, Noon.AddMinutes(-60));
        timeline.Messages.AddLoadedReplyTarget(loaded);
        var later = Message("$4", Dave, Noon.AddMinutes(2), replyTo: "$1");
        timeline.Append(later);
        await Assert.That(first.ReplyTo).IsSameReferenceAs(loaded);
        await Assert.That(later.ReplyTo).IsSameReferenceAs(loaded);
        await Assert.That(missing.Count).IsEqualTo(1);

        var fromHistory = Message("$1", Alice, Noon.AddMinutes(-60));
        timeline.Prepend([fromHistory]);
        await Assert.That(first.ReplyTo).IsSameReferenceAs(fromHistory);
        await Assert.That(later.ReplyTo).IsSameReferenceAs(fromHistory);
    }

    [Test]
    public async Task Edits_And_Deletions_Show_On_The_Message_And_In_Reply_Previews()
    {
        var timeline = CreateTimeline();
        var target = Message("$1", Alice, Noon);
        var reply = Message("$2", Bob, Noon.AddMinutes(1), replyTo: "$1");
        timeline.Append(target);
        timeline.Append(reply);
        var previews = new List<string>();
        reply.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MessageViewModel.ReplyToPreview))
                previews.Add(reply.ReplyToPreview);
        };

        timeline.Messages.ApplyUpdate(SdkMessage("$1", Alice, Noon, "fixed", isEdited: true));
        await Assert.That(target.Body).IsEqualTo("fixed");
        await Assert.That(target.IsEdited).IsTrue();

        timeline.Messages.ApplyUpdate(SdkMessage("$1", Alice, Noon, "", isEdited: true, isDeleted: true));
        await Assert.That(target.IsDeleted).IsTrue();
        await Assert.That(target.IsEdited).IsFalse();
        await Assert.That(target.PreviewText).IsEqualTo("Message deleted");
        await Assert.That(previews).IsEquivalentTo(["fixed", "Message deleted"]);
    }

    [Test]
    public async Task CaptionlessFilesShowTheirNameInSearchAndThreadCards()
    {
        var attachment = Attachment.FromContent(_context.Client, MessageKind.File, new MessageBodyContent
        {
            MsgType = "m.file", Body = "report.pdf", Url = "mxc://example.org/report",
        });
        var message = _context.Client.BuildMessage(RoomId, "$file", Alice, "", Noon, MessageKind.File, attachment: attachment);
        var today = DateOnly.FromDateTime(Noon.Date);

        await Assert.That(new SearchResultViewModel(message, ["report"], today).Fragment).IsEqualTo("report.pdf");
        await Assert.That(new ThreadListItemViewModel(message, today, null).RootPreview).IsEqualTo("report.pdf");
    }

    [Test]
    public async Task Sticker_Cannot_Be_Edited_And_Uses_Description_For_Preview()
    {
        var withText = new MessageViewModel(_context.Client.BuildMessage(RoomId, "$s1", Me, "Cat waving", Noon, MessageKind.Sticker,
            attachment: Attachment.FromSticker(_context.Client, new StickerContent { Body = "Cat waving", Url = "mxc://example.org/s1" })), Me.UserId);
        var withoutText = new MessageViewModel(_context.Client.BuildMessage(RoomId, "$s2", Me, "", Noon, MessageKind.Sticker,
            attachment: Attachment.FromSticker(_context.Client, new StickerContent { Body = "", Url = "mxc://example.org/s2" })), Me.UserId);

        await Assert.That(withText.CanEdit).IsFalse();
        await Assert.That(withText.PreviewText).IsEqualTo("Cat waving");
        await Assert.That(withoutText.PreviewText).IsEqualTo("Sticker");
    }

    private static RoomTimeline CreateTimeline()
        => new(new RoomMessages(Me.UserId), () => DateOnly.FromDateTime(Noon.LocalDateTime));

    private Message SdkMessage(string eventId, ChatUser sender, DateTimeOffset timestamp, string body,
        bool isEdited = false, bool isDeleted = false)
        => _context.Client.BuildMessage(RoomId, eventId, sender, body, timestamp, isEdited: isEdited, isDeleted: isDeleted);

    private MessageViewModel Message(string eventId, ChatUser sender, DateTimeOffset timestamp, string? replyTo = null,
        IReadOnlyList<Reaction>? reactions = null)
        => new(_context.Client.BuildMessage(RoomId, eventId, sender, "text", timestamp, replyToEventId: replyTo, reactions: reactions), Me.UserId);
}
