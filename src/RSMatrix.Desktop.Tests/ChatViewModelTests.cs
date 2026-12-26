using System.Collections.ObjectModel;
using System.Text.Json;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Tests;
using MessageEncryptionSource = RSMatrix.Models.MessageEncryptionSource;

namespace RSMatrix.Desktop.Tests;

public class ChatViewModelTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TestRoom Room = new("!room:example.org", "Room");
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");

    [Test]
    public async Task Plaintext_Messages_Keep_Their_Own_Header_In_An_Encrypted_Room()
    {
        await using var chat = CreateChat();
        var room = Room with { IsEncrypted = true };
        var first = Message("$2", Noon.AddSeconds(1), "Plaintext");
        chat.Receive(room, Message("$1", Noon, "Encrypted") with { EncryptionSource = MessageEncryptionSource.SenderDevice });
        chat.Receive(room, first);
        chat.Receive(room, Message("$3", Noon.AddSeconds(2), "More plaintext"));
        chat.Receive(room, Message("$4", Noon.AddSeconds(3), "Encrypted again") with { EncryptionSource = MessageEncryptionSource.SenderDevice });

        var messages = chat.Rooms.Single().Timeline.Messages;
        await Assert.That(messages.Find("$1")!.IsSentInPlaintext).IsFalse();
        await Assert.That(messages.Find("$1")!.ShowBackupInfo).IsFalse();
        await Assert.That(messages.Find("$2")!.IsSentInPlaintext).IsTrue();
        await Assert.That(messages.Find("$2")!.ShowBackupInfo).IsFalse();
        await Assert.That(messages.Find("$2")!.IsGroupStart).IsTrue();
        await Assert.That(messages.Find("$3")!.IsGroupStart).IsFalse();
        await Assert.That(messages.Find("$4")!.IsGroupStart).IsTrue();

        chat.Apply(new MessageUpdated(room.RoomId, first.EventId, first with { IsDeleted = true }));
        await Assert.That(messages.Find("$2")!.IsSentInPlaintext).IsFalse();
        await Assert.That(messages.Find("$3")!.IsGroupStart).IsTrue();
    }

    [Test]
    public async Task A_Backup_Edit_Separates_The_Message_From_Both_Neighbours_Until_The_Edit_Is_Removed()
    {
        await using var chat = CreateChat();
        var room = Room with { IsEncrypted = true };
        var original = Message("$2", Noon, "Middle") with { EncryptionSource = MessageEncryptionSource.SenderDevice };
        chat.Receive(room, original with { EventId = "$1" });
        chat.Receive(room, original);
        chat.Receive(room, original with { EventId = "$3" });
        var messages = chat.Rooms.Single().Timeline.Messages;
        var middle = messages.Find("$2")!;
        var next = messages.Find("$3")!;
        await Assert.That(middle.IsGroupStart).IsFalse();

        var edited = original with { IsEdited = true, EncryptionSource = MessageEncryptionSource.KeyBackup };
        chat.Apply(new MessageUpdated(room.RoomId, "$2", edited));
        await Assert.That(middle.ShowBackupInfo).IsTrue();
        await Assert.That(middle.IsSentInPlaintext).IsFalse();
        await Assert.That(middle.IsGroupStart).IsTrue();
        await Assert.That(next.IsGroupStart).IsTrue();

        chat.Apply(new MessageUpdated(room.RoomId, "$2", original));
        await Assert.That(middle.ShowBackupInfo).IsFalse();
        await Assert.That(middle.IsGroupStart).IsFalse();
        await Assert.That(next.IsGroupStart).IsFalse();
    }

    [Test]
    [Arguments(MessageEncryptionSource.KeyBackup)]
    [Arguments(MessageEncryptionSource.Redacted)]
    public async Task Deleting_A_Backup_Header_Moves_The_Indicator_To_The_Next_Message(MessageEncryptionSource deletedSource)
    {
        await using var chat = CreateChat();
        var room = Room with { IsEncrypted = true };
        var first = Message("$1", Noon, "Restored") with { EncryptionSource = MessageEncryptionSource.KeyBackup };
        chat.Receive(room, first);
        chat.Receive(room, first with { EventId = "$2" });
        var messages = chat.Rooms.Single().Timeline.Messages;
        await Assert.That(messages.Find("$2")!.IsGroupStart).IsFalse();

        chat.Apply(new MessageUpdated(room.RoomId, "$1", first with { IsDeleted = true, EncryptionSource = deletedSource }));
        await Assert.That(messages.Find("$1")!.ShowBackupInfo).IsFalse();
        await Assert.That(messages.Find("$1")!.IsSentInPlaintext).IsFalse();
        await Assert.That(messages.Find("$2")!.IsGroupStart).IsTrue();
        await Assert.That(messages.Find("$2")!.ShowBackupInfo).IsTrue();
    }

    [Test]
    public async Task Thread_Replies_Go_To_Their_Thread_And_Show_On_The_Root()
    {
        await using var chat = CreateChat();
        chat.Receive(Room, Message("$root", Noon, "Root"));
        chat.Receive(Room, Message("$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));

        var room = chat.Rooms.Single();
        var root = (MessageViewModel)room.Timeline.Items.Last();
        await Assert.That(room.Timeline.MessageCount).IsEqualTo(1);
        await Assert.That(root.Thread!.ReplyCount).IsEqualTo(1);
        await Assert.That(root.Thread.Title).IsEqualTo("Root");
    }

    [Test]
    public async Task Edits_And_Deletions_Update_The_Room_Preview_And_The_Thread_Title()
    {
        await using var chat = CreateChat();
        chat.Receive(Room, Message("$root", Noon, "Root"));
        chat.Receive(Room, Message("$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));
        var room = chat.Rooms.Single();
        var thread = room.GetOrCreateThread("$root");

        chat.Apply(new MessageUpdated(Room.RoomId, "$root", Message("$root", Noon, "Root, edited") with { IsEdited = true }));
        await Assert.That(thread.Title).IsEqualTo("Root, edited");

        chat.Apply(new MessageUpdated(Room.RoomId, "$reply", Message("$reply", Noon.AddMinutes(1), "", threadRootId: "$root") with { IsDeleted = true }));
        await Assert.That(thread.Timeline.LastMessage!.IsDeleted).IsTrue();

        chat.Apply(new MessageUpdated(Room.RoomId, "$root", Message("$root", Noon, "") with { IsDeleted = true }));
        await Assert.That(room.LastMessagePreview).IsEqualTo("Alice: Message deleted");
        await Assert.That(thread.Title).IsEqualTo("Message deleted");
    }

    [Test]
    public async Task The_Sidebar_Shows_Three_Recent_Threads_And_The_Selected_One()
    {
        await using var chat = CreateChat();
        for (var i = 0; i < 5; i++)
        {
            chat.Receive(Room, Message($"$root{i}", Noon.AddMinutes(i), $"Root {i}"));
            chat.Receive(Room, Message($"$reply{i}", Noon.AddMinutes(10 + i), "Reply", threadRootId: $"$root{i}"));
        }
        var room = chat.Rooms.Single();

        await Assert.That(SidebarTitles(chat)).IsEqualTo("Room | Root 4 | Root 3 | Root 2 | 2 more threads");

        chat.SelectedConversation = room.GetOrCreateThread("$root0");
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Room | Root 4 | Root 3 | Root 2 | Root 0 | 1 more thread");
    }

    [Test]
    public async Task The_Window_Title_Shows_The_Selected_Room_Or_The_Server()
    {
        await using var chat = CreateChat();
        await Assert.That(chat.WindowTitle).IsEqualTo("example.org");

        chat.Receive(Room, Message("$root", Noon, "Root"));
        chat.Receive(Room, Message("$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room.GetOrCreateThread("$root");
        await Assert.That(chat.WindowTitle).IsEqualTo("Room");

        room.Model.Name = "Renamed";
        chat.Receive(Room, Message("$next", Noon.AddMinutes(2), "Next"));
        await Assert.That(chat.WindowTitle).IsEqualTo("Room");

        chat.Apply(new RoomUpdated(room.Model, Models.RoomChange.Name));
        await Assert.That(chat.WindowTitle).IsEqualTo("Renamed");
    }

    [Test]
    public async Task A_Room_Issue_Shows_Only_In_Its_Room()
    {
        await using var chat = CreateChat();
        var general = Room with { RoomId = "!general:example.org", Name = "General" };
        chat.Receive(general, Message("$1", Noon, "Hi"));
        chat.Receive(Room, Message("$2", Noon, "Hello"));
        var room = chat.Rooms.First(r => r.RoomId == Room.RoomId);
        chat.SelectedConversation = chat.Rooms.First(r => r.Name == "General");

        chat.Apply(new IssueReported("Could not decrypt", Room.RoomId));
        chat.Apply(new IssueReported("Offline", null));
        await Assert.That(chat.Issue).IsEqualTo("Offline");

        chat.SelectedConversation = room;
        await Assert.That(chat.Issue).IsEqualTo("Could not decrypt");
        chat.DismissIssueCommand.Execute(null);
        await Assert.That(chat.Issue).IsEqualTo("Offline");
    }

    [Test]
    public async Task Several_Files_Open_The_Upload_Dialog_One_After_Another()
    {
        await using var chat = new ChatViewModel(new TestChatSession(), _ => { });
        chat.Receive(Room, Message("$1", Noon, "Hi"));
        chat.SelectedConversation = chat.Rooms.Single();
        UploadSource File(string name) => new(name, 1, () => new MemoryStream([1]));

        chat.OpenUploads([File("a.txt"), File("b.txt")]);
        await Assert.That(chat.Upload?.FileName).IsEqualTo("a.txt");
        chat.Upload!.CancelCommand.Execute(null);
        await Assert.That(chat.Upload?.FileName).IsEqualTo("b.txt");
        chat.Upload!.CancelCommand.Execute(null);
        await Assert.That(chat.Upload).IsNull();
    }

    [Test]
    public async Task A_Locked_Account_Returns_To_The_Sign_In_Screen_With_The_Reason()
    {
        string? endedWith = null;
        await using var chat = new ChatViewModel(new TestChatSession(), error => endedWith = error);

        chat.Apply(new ConnectionChanged(ConnectionState.Locked, "This account is locked: Spam reports."));

        await WaitUntil(() => endedWith != null);
        await Assert.That(endedWith).IsEqualTo("This account is locked: Spam reports.");
    }

    [Test]
    public async Task The_Member_List_Follows_The_Selected_Room()
    {
        var general = Room with { RoomId = "!general:example.org", Name = "General" };
        var builds = Room with { RoomId = "!builds:example.org", Name = "Builds" };
        var session = new MembersSession
        {
            Members =
            {
                [general.RoomId] = [Joined("Me"), Joined("Bob"), Joined("Alice"), new(User("Frank"), IsInvited: true)],
                [builds.RoomId] = [Joined("Build Bot"), Joined("Me"), Joined("Bob")],
            },
        };
        await using var chat = new ChatViewModel(session, _ => { });
        chat.Receive(general, Message("$1", Noon, "Hi"));
        chat.Receive(builds, Message("$2", Noon, "Build passed"));
        chat.SelectedConversation = chat.Rooms.First(r => r.Name == "General");

        chat.ToggleMemberListCommand.Execute(null);
        await WaitUntil(() => chat.Members.Count > 0);
        await Assert.That(string.Join(",", chat.Members.Select(m => m.User.DisplayName)))
            .IsEqualTo("Alice,Bob,Me,Frank");
        await Assert.That(chat.Members[^1].IsInvited).IsTrue();

        chat.SelectedConversation = chat.Rooms.First(r => r.Name == "Builds");
        await WaitUntil(() => chat.Members.Count == 3);
        await Assert.That(string.Join(",", chat.Members.Select(m => m.User.DisplayName))).IsEqualTo("Bob,Build Bot,Me");

        chat.ToggleMemberListCommand.Execute(null);
        await Assert.That(chat.Members.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Joined_Rooms_Are_Listed_By_Latest_Message_And_Follow_Changes()
    {
        await using var chat = CreateChat();
        var quiet = Room with { RoomId = "!quiet:example.org", Name = "Quiet" };
        var older = Room with { RoomId = "!older:example.org", Name = "Older" };
        chat.Join(quiet);
        chat.Join(older, Message("$old", Noon, "Old news"));
        chat.Join(Room, Message("$new", Noon.AddMinutes(1), "Fresh"));

        await Assert.That(string.Join(",", chat.Rooms.Select(r => r.Name))).IsEqualTo("Room,Older,Quiet");
        await Assert.That(chat.Rooms[0].LastMessagePreview).IsEqualTo("Alice: Fresh");
        await Assert.That(chat.Rooms.All(r => r.UnreadCount == 0)).IsTrue();

        chat.SelectedConversation = chat.Rooms[0];
        chat.UpdateRoom(Room with { Name = "Renamed" });
        await Assert.That(chat.WindowTitle).IsEqualTo("Renamed");

        chat.Apply(new RoomLeft(Room.RoomId));
        await Assert.That(string.Join(",", chat.Rooms.Select(r => r.Name))).IsEqualTo("Older,Quiet");
        await Assert.That(chat.SelectedConversation).IsEqualTo(chat.Rooms[0]);
    }

    private static readonly TestRoom SpaceRoomA = Room with { RoomId = "!a:example.org", Name = "A" };
    private static readonly TestRoom SpaceRoomB = Room with { RoomId = "!b:example.org", Name = "B" };
    private static readonly TestRoom Lounge = Room with { RoomId = "!lounge:example.org", Name = "Lounge" };
    private static readonly TestRoom AliceDirect = Room with { RoomId = "!alice:example.org", Name = "Alice", IsDirect = true };

    /// <summary>A space with A and B, Lounge in no space, and a direct chat with Alice. B has the newest message.</summary>
    private static ChatViewModel CreateChatWithSpace(string? roomIdToOpenAtStart = null)
    {
        var chat = CreateChat(roomIdToOpenAtStart);
        chat.Join(SpaceRoomA, Message("$a", Noon.AddMinutes(1), "In A"));
        chat.Join(SpaceRoomB, Message("$b", Noon.AddMinutes(4), "In B"));
        chat.Join(Lounge, Message("$l", Noon.AddMinutes(2), "In Lounge"));
        chat.Join(AliceDirect, Message("$d", Noon.AddMinutes(3), "Hi"));
        chat.Apply(new SpacesChanged([chat.Space("!space:example.org", "Space", [SpaceRoomA.RoomId, SpaceRoomB.RoomId])]));
        return chat;
    }

    private static RoomGroupViewModel Group(ChatViewModel chat, string name) => chat.RoomGroups.Single(g => g.Name == name);

    [Test]
    public async Task The_Space_Bar_Groups_Direct_Messages_Spaces_And_Rooms_Without_Space()
    {
        await using var chat = CreateChatWithSpace();

        await Assert.That(string.Join(",", chat.RoomGroups.Select(g => g.Name))).IsEqualTo("Direct messages,Space,Rooms");
        chat.SelectedRoomGroup = Group(chat, "Space");
        await Assert.That(SidebarTitles(chat)).IsEqualTo("A | B");
        chat.SelectedRoomGroup = Group(chat, "Direct messages");
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Alice");
        chat.SelectedRoomGroup = Group(chat, "Rooms");
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Lounge");
    }

    [Test]
    public async Task Favourites_Come_First_In_Their_Group()
    {
        await using var chat = CreateChatWithSpace();
        chat.SelectedRoomGroup = Group(chat, "Space");

        chat.UpdateRoom(SpaceRoomB with { IsFavourite = true });
        await Assert.That(SidebarTitles(chat)).IsEqualTo("B | A");

        chat.UpdateRoom(SpaceRoomB);
        await Assert.That(SidebarTitles(chat)).IsEqualTo("A | B");
    }

    [Test]
    public async Task A_Group_Remembers_Its_Conversation_And_Opening_A_Room_Shows_Its_Group()
    {
        await using var chat = CreateChatWithSpace();
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("B");
        await Assert.That(chat.SelectedRoomGroup!.Name).IsEqualTo("Space");

        chat.SelectedConversation = chat.Rooms.Single(r => r.Name == "A");
        chat.SelectedRoomGroup = Group(chat, "Rooms");
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("Lounge");

        chat.SelectedRoomGroup = Group(chat, "Space");
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("A");

        chat.SelectedConversation = chat.Rooms.Single(r => r.Name == "Alice");
        await Assert.That(chat.SelectedRoomGroup!.Name).IsEqualTo("Direct messages");
    }

    [Test]
    public async Task The_Room_Opened_Last_Opens_Again_At_Start_If_The_User_Is_Still_In_It()
    {
        await using var chat = CreateChatWithSpace(Lounge.RoomId);
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("Lounge");
        await Assert.That(chat.SelectedRoomGroup!.Name).IsEqualTo("Rooms");

        await using var left = CreateChatWithSpace("!gone:example.org");
        left.Apply(new ConnectionChanged(ConnectionState.Online, null));
        await Assert.That(left.SelectedConversation!.Title).IsEqualTo("B");
    }

    [Test]
    public async Task Groups_Show_Unread_And_Rooms_Without_Space_Go_Away_When_Empty()
    {
        await using var chat = CreateChatWithSpace();
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        chat.SelectedConversation = chat.Rooms.Single(r => r.Name == "Lounge");
        chat.UpdateRoom(SpaceRoomA with { NotificationCount = 1, HasUnread = true });
        chat.Receive(SpaceRoomA, Message("$new", Noon.AddMinutes(5), "New"));

        await Assert.That(Group(chat, "Space").HasUnread).IsTrue();
        await Assert.That(Group(chat, "Rooms").HasUnread).IsFalse();

        chat.Apply(new SpacesChanged([chat.Space("!space:example.org", "Space", [SpaceRoomA.RoomId, SpaceRoomB.RoomId, Lounge.RoomId])]));
        await Assert.That(string.Join(",", chat.RoomGroups.Select(g => g.Name))).IsEqualTo("Direct messages,Space");
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("Lounge");
        await Assert.That(chat.SelectedRoomGroup!.Name).IsEqualTo("Space");
    }

    [Test]
    public async Task A_Room_Marked_As_Direct_Moves_To_Direct_Messages()
    {
        await using var chat = CreateChatWithSpace();
        chat.SelectedRoomGroup = Group(chat, "Direct messages");

        chat.UpdateRoom(Lounge with { IsDirect = true });

        await Assert.That(SidebarTitles(chat)).IsEqualTo("Alice | Lounge");
        await Assert.That(string.Join(",", chat.RoomGroups.Select(g => g.Name))).IsEqualTo("Direct messages,Space");
    }

    [Test]
    public async Task A_New_Direct_Chat_Opened_Before_It_Is_Marked_As_Direct_Ends_Up_In_Direct_Messages()
    {
        await using var chat = CreateChatWithSpace();
        chat.Apply(new ConnectionChanged(ConnectionState.Online, null));
        var bobDirect = Room with { RoomId = "!bob:example.org", Name = "Bob" };

        chat.Join(bobDirect);
        chat.SelectedConversation = chat.Rooms.Single(r => r.Name == "Bob");
        chat.UpdateRoom(bobDirect with { IsDirect = true });

        await Assert.That(chat.SelectedRoomGroup!.Name).IsEqualTo("Direct messages");
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Alice | Bob");
        await Assert.That(chat.SelectedSidebarEntry).IsEqualTo(chat.SelectedConversation);
    }

    [Test]
    public async Task Skipped_Messages_Drop_The_Loaded_Ones_But_Keep_Unsent_Ones()
    {
        await using var chat = CreateChat();
        chat.Receive(Room, Message("$root", Noon, "Root"));
        chat.Receive(Room, Message("$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));
        var room = chat.Rooms.Single();
        var thread = room.GetOrCreateThread("$root");
        room.Timeline.Append(room.CreateMessageViewModel(Message("", Noon.AddMinutes(2), "Unsent")));

        chat.Apply(new MessagesSkipped(Room.RoomId));
        chat.Receive(Room, Message("$new", Noon.AddMinutes(30), "New"));
        chat.Receive(Room, Message("$root", Noon, "Root"));

        var bodies = room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.Body);
        await Assert.That(string.Join(",", bodies)).IsEqualTo("Unsent,New,Root");
        await Assert.That(thread.ReplyCount).IsEqualTo(0);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }

    [Test]
    public async Task Collection_Sync_Moves_Inserts_And_Removes()
    {
        string a = "a", b = "b", c = "c", d = "d";
        var items = new ObservableCollection<string>([a, b, c]);

        CollectionSync.Apply(items, [c, a, d]);

        await Assert.That(string.Join(",", items)).IsEqualTo("c,a,d");
    }

    [Test]
    public async Task Collection_Sync_Moves_Other_Items_Around_A_Pinned_One()
    {
        string a = "a", b = "b", c = "c", d = "d";
        var items = new ObservableCollection<string>([a, b, c, d]);
        var moved = new List<string>();
        items.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move)
                moved.Add((string)e.NewItems![0]!);
        };

        CollectionSync.Apply(items, [c, a, d, b], pinned: c);

        await Assert.That(string.Join(",", items)).IsEqualTo("c,a,d,b");
        await Assert.That(moved).DoesNotContain(c);
    }

    [Test]
    public async Task Recent_Reactions_Keep_The_Last_Three_Used()
    {
        var recent = new RecentReactions();

        recent.Use("🍪");
        recent.Use("❤️");
        recent.Use("🚀");

        await Assert.That(string.Join(",", recent.Keys)).IsEqualTo("🚀,❤️,🍪");
    }

    [Test]
    public async Task UserEncryptionChanged_FlagsRoomMemberAndTimeline_AndAcceptingClearsEverywhere()
    {
        var session = new EncryptionStatusSession();
        var encryptedRoom = Room with { IsEncrypted = true, Members = [Alice] };
        var otherRoom = encryptedRoom with { RoomId = "!other:example.org", Name = "Other" };
        var message = Message("$m1", Noon, "hello") with { EncryptionSource = MessageEncryptionSource.KeyBackup };
        session.MembersByRoom[encryptedRoom.RoomId] = [new ChatMember(Alice, IsInvited: false)];

        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.IsMemberListOpen = true;
        chat.Join(encryptedRoom);
        chat.Join(otherRoom);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == encryptedRoom.RoomId);
        chat.Receive(encryptedRoom, message);

        var notice = new ChatUserEncryptionNotice(ChatUserEncryptionNoticeKind.IdentityChanged, "Alice's keys changed.");
        var flagged = new ChatUserEncryption(IsVerified: false, notice);
        session.UserEncryption[Alice.UserId] = flagged;
        chat.UpdateRoom(encryptedRoom);
        chat.UpdateRoom(otherRoom);
        chat.Apply(new UserEncryptionChanged(Alice.UserId, flagged));

        var roomVm = chat.Rooms.Single(r => r.RoomId == encryptedRoom.RoomId);
        var otherVm = chat.Rooms.Single(r => r.RoomId == otherRoom.RoomId);
        await Assert.That(roomVm.HasEncryptionWarning).IsTrue();
        await Assert.That(otherVm.HasEncryptionWarning).IsTrue();
        await Assert.That(chat.Members.Single(m => m.User.UserId == Alice.UserId).HasEncryptionNotice).IsTrue();
        await Assert.That(roomVm.Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsTrue();

        // Reviewing the room warning opens a confirmation dialog; accepting clears Alice everywhere.
        roomVm.ReviewEncryptionWarningCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await chat.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));
        chat.UpdateRoom(encryptedRoom);
        chat.UpdateRoom(otherRoom);

        await Assert.That(session.AcceptedUserIds).Contains(Alice.UserId);
        await Assert.That(roomVm.HasEncryptionWarning).IsFalse();
        await Assert.That(otherVm.HasEncryptionWarning).IsFalse();
        await Assert.That(chat.Members.Single(m => m.User.UserId == Alice.UserId).HasEncryptionNotice).IsFalse();
        await Assert.That(roomVm.Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsFalse();
        await Assert.That(roomVm.Timeline.Messages.Find("$m1")!.ShowBackupInfo).IsTrue();
    }

    [Test]
    public async Task VerifiedUser_ShowsVerifiedShieldOnMember_AndWarningsOnlyInTimeline()
    {
        var session = new EncryptionStatusSession();
        var encryptedRoom = Room with { IsEncrypted = true, Members = [Alice] };
        var verified = new ChatUserEncryption(IsVerified: true);
        session.UserEncryption[Alice.UserId] = verified;
        session.MembersByRoom[encryptedRoom.RoomId] = [new ChatMember(Alice, IsInvited: false, Encryption: verified)];

        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.IsMemberListOpen = true;
        chat.Join(encryptedRoom);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Receive(encryptedRoom, Message("$m1", Noon, "hello") with { EncryptionSource = MessageEncryptionSource.SenderDevice });

        await Assert.That(chat.Members.Single().ShowVerifiedShield).IsTrue();
        await Assert.That(chat.Rooms.Single().Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsFalse();

        // Changing a verified user's keys drops the verified shield and marks the warning severe.
        var broken = new ChatUserEncryption(IsVerified: false,
            new ChatUserEncryptionNotice(ChatUserEncryptionNoticeKind.VerifiedIdentityChanged, "Verified keys changed."));
        session.UserEncryption[Alice.UserId] = broken;
        chat.UpdateRoom(encryptedRoom);
        chat.Apply(new UserEncryptionChanged(Alice.UserId, broken));

        await Assert.That(chat.Members.Single().ShowVerifiedShield).IsFalse();
        await Assert.That(chat.Members.Single().IsSevereEncryptionNotice).IsTrue();
        await Assert.That(chat.Rooms.Single().HasSevereEncryptionNotice).IsTrue();
        await Assert.That(chat.Rooms.Single().Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsTrue();
        await Assert.That(chat.Rooms.Single().Timeline.Messages.Find("$m1")!.IsSenderSevereEncryptionWarning).IsTrue();

        // Reviewing a VerifiedIdentityChanged warning only offers Cancel and Accept new keys (no direct Verify).
        chat.Members.Single().ReviewEncryptionNoticeCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Choices.Select(c => c.Text).ToList()).IsEquivalentTo(["Cancel", "Accept new keys"]);
    }

    [Test]
    public async Task StandaloneUserCard_Refreshes_After_Review_And_Accept()
    {
        var session = new EncryptionStatusSession();
        var encryptedRoom = Room with { IsEncrypted = true };
        var notice = new ChatUserEncryptionNotice(ChatUserEncryptionNoticeKind.IdentityChanged, "Alice's keys changed.");
        var flagged = new ChatUserEncryption(IsVerified: false, notice);
        session.UserEncryption[Alice.UserId] = flagged;
        session.MembersByRoom[encryptedRoom.RoomId] = [new ChatMember(Alice, IsInvited: false, Encryption: flagged)];

        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        // Member sidebar is closed, so GetUserCard creates a standalone MemberViewModel.
        chat.Join(encryptedRoom);
        chat.SelectedConversation = chat.Rooms.Single();

        var card = chat.GetUserCard(Alice)!;
        await Assert.That(card.HasEncryptionNotice).IsTrue();

        // Clicking "Review…" on the card opens the explanation question rather than accepting immediately.
        card.ReviewEncryptionNoticeCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Choices.Select(c => c.Text).ToList()).IsEquivalentTo(["Cancel", "Verify", "Accept new keys"]);
        await Assert.That(session.AcceptedUserIds).IsEmpty();

        await chat.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.IsAccent));
        await Assert.That(session.AcceptedUserIds).Contains(Alice.UserId);
        await Assert.That(card.HasEncryptionNotice).IsFalse();
    }

    [Test]
    public async Task OwnIdentityChanged_ShowsWarningSecurityScreen_AndKeyBackupMismatchDoesNotBlockChat()
    {
        var session = new EncryptionStatusSession { CurrentSecurity = DeviceSecurity.IdentityChanged };
        await using (var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon))
        {
            await Assert.That(chat.SecurityScreen).IsNotNull();
            await Assert.That(chat.SecurityScreen!.IsWarningNotice).IsTrue();
            await Assert.That(chat.SecurityScreen.Notice).IsNotNull();
        }

        // Key backup mismatch sets the indicator and opens Devices settings without locking chat.
        var healthy = new EncryptionStatusSession { CurrentBackupState = ChatKeyBackupState.Mismatched };
        await using (var chat = new ChatViewModel(healthy, _ => { }, getNow: () => Noon))
        {
            await Assert.That(chat.SecurityScreen).IsNull();
            await Assert.That(chat.HasKeyBackupWarning).IsTrue();
            chat.OpenDevicesSettingsCommand.Execute(null);
            await Assert.That(chat.AccountSettings).IsNotNull();
            await Assert.That(chat.AccountSettings!.SelectedPageIndex).IsEqualTo(3);
            await Assert.That(chat.AccountSettings.Devices.IsKeyBackupMismatched).IsTrue();

            healthy.CurrentBackupState = ChatKeyBackupState.Active;
            chat.Apply(new DeviceSecurityChanged(DeviceSecurity.Verified, ChatKeyBackupState.Active));
            await Assert.That(chat.HasKeyBackupWarning).IsFalse();
            await Assert.That(chat.AccountSettings.Devices.IsKeyBackupMismatched).IsFalse();
        }
    }

    private sealed class EncryptionStatusSession : TestChatSession
    {
        public DeviceSecurity CurrentSecurity { get; set; } = DeviceSecurity.Verified;
        public ChatKeyBackupState CurrentBackupState { get; set; } = ChatKeyBackupState.Active;
        public Dictionary<string, ChatUserEncryption> UserEncryption { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<ChatMember>> MembersByRoom { get; } = new(StringComparer.Ordinal);
        public List<string> AcceptedUserIds { get; } = [];

        public override DeviceSecurity Security => CurrentSecurity;
        public override ChatKeyBackupState KeyBackupState => CurrentBackupState;
        public override ChatUserEncryption? GetUserEncryption(string userId) => UserEncryption.GetValueOrDefault(userId);
        public override Task AcceptUserEncryptionChangeAsync(string userId, CancellationToken cancellationToken)
        {
            AcceptedUserIds.Add(userId);
            UserEncryption[userId] = new ChatUserEncryption(IsVerified: false, Notice: null);
            return Task.CompletedTask;
        }
        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult(MembersByRoom.GetValueOrDefault(roomId) ?? []);
    }

    [Test]
    public async Task StaleAsyncReloads_DoNotOverwriteNewerMembersMessageOrReactions()
    {
        var members1 = new TaskCompletionSource<IReadOnlyList<ChatMember>>();
        var members2 = new TaskCompletionSource<IReadOnlyList<ChatMember>>();
        var msg1 = new TaskCompletionSource<HttpResponseMessage>();
        var msg2 = new TaskCompletionSource<HttpResponseMessage>();
        var react1 = new TaskCompletionSource<IReadOnlyList<ChatReaction>?>();
        var react2 = new TaskCompletionSource<IReadOnlyList<ChatReaction>?>();
        var session = new OverlappingReloadSession(
            [members1.Task, members2.Task],
            [msg1.Task, msg2.Task],
            [react1.Task, react2.Task]);

        await using var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        chat.Receive(Room, Message("$m1", Noon, "Original"));
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;

        // Trigger two member loads for the same room: second finishes first, then stale first finishes.
        chat.ToggleMemberListCommand.Execute(null);
        chat.Apply(new RoomUpdated(room.Model, Models.RoomChange.PowerLevels));
        members2.SetResult([Joined("Carol")]);
        members1.SetResult([Joined("Bob")]);
        await Assert.That(chat.Members.Select(m => m.User.DisplayName).ToList()).IsEquivalentTo(["Carol"]);

        // Trigger two message reloads for the same event: second finishes first, then stale first finishes.
        chat.Apply(new MessageUpdated(Room.RoomId, "$m1", null));
        chat.Apply(new MessageUpdated(Room.RoomId, "$m1", null));
        msg2.SetResult(MatrixTestContext.Json(JsonSerializer.Serialize(TestChatSession.RoomEvent("$m1", Alice.UserId, "Second edit", Noon))));
        msg1.SetResult(MatrixTestContext.Json(JsonSerializer.Serialize(TestChatSession.RoomEvent("$m1", Alice.UserId, "First edit", Noon))));
        await Assert.That(room.Timeline.Messages.Find("$m1")!.Body).IsEqualTo("Second edit");

        // Trigger two reaction reloads for the same event: second finishes first, then stale first finishes.
        chat.Apply(new ReactionsChanged(Room.RoomId, "$m1", null));
        chat.Apply(new ReactionsChanged(Room.RoomId, "$m1", null));
        react2.SetResult([new ChatReaction("🔥", [Alice])]);
        react1.SetResult([new ChatReaction("👍", [Alice])]);
        await Assert.That(room.Timeline.Messages.Find("$m1")!.Reactions.Select(r => r.Key).ToList()).IsEquivalentTo(["🔥"]);
    }

    [Test]
    public async Task RoomSettings_UnsubscribesWhenReplacedOrRoomRemoved_AndDisposeAsyncIsIdempotent()
    {
        var session = new TestChatSession();
        var chat = new ChatViewModel(session, _ => { }, getNow: () => Noon);
        var room2 = Room with { RoomId = "!room2:example.org", Name = "Room 2" };
        chat.Join(Room);
        chat.Join(room2);
        var firstRoom = chat.Rooms[0];
        var secondRoom = chat.Rooms[1];

        chat.OpenRoomSettings(firstRoom);
        var oldSettings = chat.RoomSettings!;
        chat.OpenRoomSettings(secondRoom);

        // Changing the first room no longer notifies the replaced RoomSettingsViewModel.
        var oldChanged = false;
        oldSettings.PropertyChanged += (_, _) => oldChanged = true;
        chat.UpdateRoom(Room with { Name = "Renamed 1" });
        await Assert.That(oldChanged).IsFalse();

        // Removing the second room clears and unsubscribes its open RoomSettingsViewModel.
        var secondSettings = chat.RoomSettings!;
        var secondChanged = false;
        secondSettings.PropertyChanged += (_, _) => secondChanged = true;
        chat.Apply(new RoomLeft(room2.RoomId));
        await Assert.That(chat.RoomSettings).IsNull();
        secondRoom.Model.Name = "After leave";
        secondRoom.Refresh();
        await Assert.That(secondChanged).IsFalse();

        // Open Manage rooms and preview dialogs, then dispose twice without throwing.
        chat.OpenManageRoomsCommand.Execute(null);
        chat.OpenRoomPreview("#test:example.org");
        await chat.DisposeAsync();
        await chat.DisposeAsync();
        await Assert.That(chat.Lifetime.IsCancellationRequested).IsTrue();
    }

    private sealed class OverlappingReloadSession(
        Queue<Task<IReadOnlyList<ChatMember>>> members,
        Queue<Task<HttpResponseMessage>> messages,
        Queue<Task<IReadOnlyList<ChatReaction>?>> reactions) : TestChatSession
    {
        public OverlappingReloadSession(
            IEnumerable<Task<IReadOnlyList<ChatMember>>> members,
            IEnumerable<Task<HttpResponseMessage>> messages,
            IEnumerable<Task<IReadOnlyList<ChatReaction>?>> reactions)
            : this(new Queue<Task<IReadOnlyList<ChatMember>>>(members),
                new Queue<Task<HttpResponseMessage>>(messages),
                new Queue<Task<IReadOnlyList<ChatReaction>?>>(reactions))
        {
        }

        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
            => members.Count > 0 ? members.Dequeue() : Task.FromResult<IReadOnlyList<ChatMember>>([]);

        internal override Task<HttpResponseMessage> DefaultSendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/event/", StringComparison.Ordinal) &&
                messages.Count > 0)
            {
                return messages.Dequeue();
            }
            return base.DefaultSendAsync(request, token);
        }

        public override Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken)
            => reactions.Count > 0 ? reactions.Dequeue() : Task.FromResult<IReadOnlyList<ChatReaction>?>(null);
    }

    private static ChatViewModel CreateChat(string? roomIdToOpenAtStart = null)
        => new(new TestChatSession(), _ => { }, getNow: () => Noon) { RoomIdToOpenAtStart = roomIdToOpenAtStart };

    private static ChatUser User(string name) => new($"@{name.ToLowerInvariant().Replace(' ', '-')}:example.org", name);

    private static ChatMember Joined(string name) => new(User(name), IsInvited: false);

    private sealed class MembersSession : TestChatSession
    {
        public Dictionary<string, IReadOnlyList<ChatMember>> Members { get; } = [];

        public override Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
            => Task.FromResult(Members.GetValueOrDefault(roomId, []));
    }

    private static ChatMessage Message(string eventId, DateTimeOffset timestamp, string body, string? threadRootId = null)
        => new(Room.RoomId, eventId, Alice, timestamp, ChatMessageKind.Text, body, PlainTextParser.Parse(body),
            ThreadRootId: threadRootId);

    private static string SidebarTitles(ChatViewModel chat)
        => string.Join(" | ", chat.SidebarEntries.Select(entry => entry switch
        {
            ConversationViewModel conversation => conversation.Title,
            MoreThreadsViewModel more => more.Text,
            _ => "?",
        }));
}
