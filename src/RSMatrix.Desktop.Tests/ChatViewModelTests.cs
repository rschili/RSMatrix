using System.Collections.ObjectModel;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using static RSMatrix.Desktop.Tests.DesktopTestContext;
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
        var first = Message(chat, room, "$2", Noon.AddSeconds(1), "Plaintext");
        chat.Receive(room, Message(chat, room, "$1", Noon, "Encrypted", encryptionSource: MessageEncryptionSource.SenderDevice));
        chat.Receive(room, first);
        chat.Receive(room, Message(chat, room, "$3", Noon.AddSeconds(2), "More plaintext"));
        chat.Receive(room, Message(chat, room, "$4", Noon.AddSeconds(3), "Encrypted again", encryptionSource: MessageEncryptionSource.SenderDevice));

        var messages = chat.Rooms.Single().Timeline.Messages;
        await Assert.That(messages.Find("$1")!.IsSentInPlaintext).IsFalse();
        await Assert.That(messages.Find("$1")!.ShowBackupInfo).IsFalse();
        await Assert.That(messages.Find("$2")!.IsSentInPlaintext).IsTrue();
        await Assert.That(messages.Find("$2")!.ShowBackupInfo).IsFalse();
        await Assert.That(messages.Find("$2")!.IsGroupStart).IsTrue();
        await Assert.That(messages.Find("$3")!.IsGroupStart).IsFalse();
        await Assert.That(messages.Find("$4")!.IsGroupStart).IsTrue();

        chat.ChangeMessage(Message(chat, room, first.Id, Noon.AddSeconds(1), "", isDeleted: true));
        await Assert.That(messages.Find("$2")!.IsSentInPlaintext).IsFalse();
        await Assert.That(messages.Find("$3")!.IsGroupStart).IsTrue();
    }

    [Test]
    public async Task A_Backup_Edit_Separates_The_Message_From_Both_Neighbours_Until_The_Edit_Is_Removed()
    {
        await using var chat = CreateChat();
        var room = Room with { IsEncrypted = true };
        var original = Message(chat, room, "$2", Noon, "Middle", encryptionSource: MessageEncryptionSource.SenderDevice);
        chat.Receive(room, Message(chat, room, "$1", Noon, "Middle", encryptionSource: MessageEncryptionSource.SenderDevice));
        chat.Receive(room, original);
        chat.Receive(room, Message(chat, room, "$3", Noon, "Middle", encryptionSource: MessageEncryptionSource.SenderDevice));
        var messages = chat.Rooms.Single().Timeline.Messages;
        var middle = messages.Find("$2")!;
        var next = messages.Find("$3")!;
        await Assert.That(middle.IsGroupStart).IsFalse();

        var edited = Message(chat, room, "$2", Noon, "Middle", encryptionSource: MessageEncryptionSource.KeyBackup, isEdited: true);
        chat.ChangeMessage(edited);
        await Assert.That(middle.ShowBackupInfo).IsTrue();
        await Assert.That(middle.IsSentInPlaintext).IsFalse();
        await Assert.That(middle.IsGroupStart).IsTrue();
        await Assert.That(next.IsGroupStart).IsTrue();

        chat.ChangeMessage(original);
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
        chat.Receive(room, Message(chat, room, "$1", Noon, "Restored", encryptionSource: MessageEncryptionSource.KeyBackup));
        chat.Receive(room, Message(chat, room, "$2", Noon, "Restored", encryptionSource: MessageEncryptionSource.KeyBackup));
        var messages = chat.Rooms.Single().Timeline.Messages;
        await Assert.That(messages.Find("$2")!.IsGroupStart).IsFalse();

        chat.ChangeMessage(Message(chat, room, "$1", Noon, "", encryptionSource: deletedSource, isDeleted: true));
        await Assert.That(messages.Find("$1")!.ShowBackupInfo).IsFalse();
        await Assert.That(messages.Find("$1")!.IsSentInPlaintext).IsFalse();
        await Assert.That(messages.Find("$2")!.IsGroupStart).IsTrue();
        await Assert.That(messages.Find("$2")!.ShowBackupInfo).IsTrue();
    }

    [Test]
    public async Task Thread_Replies_Go_To_Their_Thread_And_Show_On_The_Root()
    {
        await using var chat = CreateChat();
        chat.Receive(Room, Message(chat, Room, "$root", Noon, "Root"));
        chat.Receive(Room, Message(chat, Room, "$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));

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
        chat.Receive(Room, Message(chat, Room, "$root", Noon, "Root"));
        chat.Receive(Room, Message(chat, Room, "$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));
        var room = chat.Rooms.Single();
        var thread = room.GetOrCreateThread("$root");

        chat.ChangeMessage(Message(chat, Room, "$root", Noon, "Root, edited", isEdited: true));
        await Assert.That(thread.Title).IsEqualTo("Root, edited");

        chat.ChangeMessage(Message(chat, Room, "$reply", Noon.AddMinutes(1), "", threadRootId: "$root", isDeleted: true));
        await Assert.That(thread.Timeline.LastMessage!.IsDeleted).IsTrue();

        chat.ChangeMessage(Message(chat, Room, "$root", Noon, "", isDeleted: true));
        await Assert.That(room.LastMessagePreview).IsEqualTo("Alice: Message deleted");
        await Assert.That(thread.Title).IsEqualTo("Message deleted");
    }

    [Test]
    public async Task Open_Rooms_Show_Only_Notified_Unread_Threads_And_The_Selection()
    {
        await using var chat = CreateChat();
        for (var i = 0; i < 5; i++)
        {
            chat.Receive(Room, Message(chat, Room, $"$root{i}", Noon.AddMinutes(i), $"Root {i}"));
            chat.Receive(Room, Message(chat, Room, $"$reply{i}", Noon.AddMinutes(10 + i), "Reply", threadRootId: $"$root{i}"));
        }
        var room = chat.Rooms.Single();

        chat.SelectedConversation = room;
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Room | Joined rooms | Room");
        chat.UpdateRoom(Room with { ThreadUnreadCounts = new Dictionary<string, Models.UnreadCount> { ["$root2"] = new(1, 0) } });
        chat.SelectedConversation = room.GetOrCreateThread("$root0");
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Room | Root 2 | Root 0 | Joined rooms | Room");
        chat.UpdateRoom(Room);
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Room | Root 0 | Joined rooms | Room");
        chat.SelectedConversation = room;
        await Assert.That(chat.SidebarEntries.Any(e => e.Item is ThreadViewModel)).IsFalse();
    }

    [Test]
    public async Task The_Window_Title_Shows_The_Selected_Room_Or_The_Server()
    {
        await using var chat = CreateChat();
        await Assert.That(chat.WindowTitle).IsEqualTo("example.org");

        chat.Receive(Room, Message(chat, Room, "$root", Noon, "Root"));
        chat.Receive(Room, Message(chat, Room, "$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room.GetOrCreateThread("$root");
        await Assert.That(chat.WindowTitle).IsEqualTo("Room");

        room.Model.Name = "Renamed";
        chat.Receive(Room, Message(chat, Room, "$next", Noon.AddMinutes(2), "Next"));
        await Assert.That(chat.WindowTitle).IsEqualTo("Room");

        chat.Apply(new Models.RoomChanged(room.Model, Models.RoomChange.Name));
        await Assert.That(chat.WindowTitle).IsEqualTo("Renamed");
    }

    [Test]
    public async Task A_Failed_Background_Reload_Shows_Only_In_Its_Room()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Dialogs.HasMultipleAccounts = true;
        var general = Room with { RoomId = "!general:example.org", Name = "General" };
        chat.Receive(general, Message(chat, general, "$1", Noon, "Hi"));
        chat.Receive(Room, Message(chat, Room, "$2", Noon, "Hello"));
        var room = chat.Rooms.First(r => r.RoomId == Room.RoomId);
        chat.SelectedConversation = chat.Rooms.First(r => r.Name == "General");

        var request = session.DelayResponse("/event/$2");
        chat.Apply(new Models.MessageChanged(new(room.Model, "$2"), null, Models.MessageChange.Edited));
        request.SetException(new InvalidOperationException("Offline"));
        await Wait.UntilAsync(() => room.Issue != null);
        await Assert.That(chat.Question).IsNull();
        chat.ReportIssue("Offline");
        await Assert.That(chat.MainPane.Issue).IsEqualTo("Offline");

        chat.SelectedConversation = room;
        await Assert.That(chat.MainPane.Issue).Contains("Couldn't load an edited message");
        chat.MainPane.DismissIssueCommand.Execute(null);
        await Assert.That(chat.MainPane.Issue).IsEqualTo("Offline");
    }

    [Test]
    public async Task DetachedUploadsAndRoomErrorsStayWithTheConversation()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        var room = chat.Rooms.Single();
        chat.Join(Room with { RoomId = "!other:example.org", Name = "Other" });
        chat.SelectedConversation = chat.Rooms.Single(r => r != room);
        var pane = chat.NavigationState.Detach(room);
        chat.MainPane.IsWindowActive = false;
        chat.Dialogs.CanShowIncoming = false;
        pane.IsWindowActive = true;
        pane.OpenUploads([new UploadSource("photo.txt", 1, () => new MemoryStream([1]))]);
        await Assert.That(pane.CanSeeChat).IsFalse();
        await Assert.That(chat.Dialogs.IsOpen).IsFalse();
        chat.ReportIssue("Upload failed", room);
        await Assert.That(chat.MainPane.Issue).IsNull();
        pane.Dialogs.Get<UploadViewModel>(chat)!.CancelCommand.Execute(null);
        await Assert.That(pane.CanSeeChat).IsTrue();
        await Assert.That(pane.Issue).IsEqualTo("Upload failed");
        pane.MoveToMainWindow();
        await Assert.That(chat.MainPane.Issue).IsEqualTo("Upload failed");
        chat.MainPane.DismissIssueCommand.Execute(null);
        await Assert.That(room.Issue).IsNull();
    }

    [Test]
    public async Task Several_Files_Open_The_Upload_Dialog_One_After_Another()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Receive(Room, Message(chat, Room, "$1", Noon, "Hi"));
        chat.SelectedConversation = chat.Rooms.Single();
        UploadSource File(string name) => new(name, 1, () => new MemoryStream([1]));

        chat.MainPane.OpenUploads([File("a.txt"), File("b.txt")]);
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
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, error => endedWith = error);

        var locked = new AccountLockedException("Spam reports", null);
        chat.Client.UpdateWriter.Complete(locked);
        await chat.RunAsync();
        await Wait.UntilAsync(() => endedWith != null);
        await Assert.That(endedWith).IsEqualTo(locked.Message);
    }

    [Test]
    public async Task The_Member_List_Follows_The_Selected_Room()
    {
        var general = Room with { RoomId = "!general:example.org", Name = "General", Members = [User("Me"), User("Bob"), Alice], InvitedMembers = [User("Frank")] };
        var builds = Room with { RoomId = "!builds:example.org", Name = "Builds", Members = [User("Build Bot"), User("Me"), User("Bob")] };
        await using var chat = CreateChat();
        chat.Receive(general, Message(chat, general, "$1", Noon, "Hi"));
        chat.Receive(builds, Message(chat, builds, "$2", Noon, "Build passed"));
        chat.SelectedConversation = chat.Rooms.First(r => r.Name == "General");

        chat.MainPane.ToggleMemberListCommand.Execute(null);
        await Wait.UntilAsync(() => chat.MainPane.Members.Count > 0);
        await Assert.That(string.Join(",", chat.MainPane.Members.Select(m => m.User.DisplayName)))
            .IsEqualTo("Alice,Bob,Me,Frank");
        await Assert.That(chat.MainPane.Members[^1].IsInvited).IsTrue();

        chat.SelectedConversation = chat.Rooms.First(r => r.Name == "Builds");
        await Wait.UntilAsync(() => chat.MainPane.Members.Count == 3);
        await Assert.That(string.Join(",", chat.MainPane.Members.Select(m => m.User.DisplayName))).IsEqualTo("Bob,Build Bot,Me");

        chat.MainPane.ToggleMemberListCommand.Execute(null);
        await Assert.That(chat.MainPane.Members.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Joined_Rooms_Are_Alphabetical_And_Previews_Do_Not_Open_Them()
    {
        await using var chat = CreateChat();
        var quiet = Room with { RoomId = "!quiet:example.org", Name = "Quiet" };
        var older = Room with { RoomId = "!older:example.org", Name = "Older" };
        chat.Join(quiet);
        chat.Join(older, Message(chat, older, "$old", Noon, "Old news"));
        chat.Join(Room, Message(chat, Room, "$new", Noon.AddMinutes(1), "Fresh"));

        await Assert.That(SidebarTitles(chat)).IsEqualTo("Joined rooms | Older | Quiet | Room");
        var room = chat.FindRoom(Room.RoomId)!;
        await Assert.That(room.LastMessagePreview).IsEqualTo("Alice: Fresh");
        await Assert.That(chat.Rooms.All(r => r.UnreadCount == 0)).IsTrue();

        chat.SelectedConversation = room;
        chat.UpdateRoom(Room with { Name = "Renamed" });
        await Assert.That(chat.WindowTitle).IsEqualTo("Renamed");

        chat.Leave(Room.RoomId);
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Joined rooms | Older | Quiet");
        await Assert.That(chat.SelectedConversation).IsNull();
    }

    private static readonly TestRoom SpaceRoomA = Room with { RoomId = "!a:example.org", Name = "A" };
    private static readonly TestRoom SpaceRoomB = Room with { RoomId = "!b:example.org", Name = "B" };
    private static readonly TestRoom Lounge = Room with { RoomId = "!lounge:example.org", Name = "Lounge" };
    private static readonly TestRoom AliceDirect = Room with { RoomId = "!alice:example.org", Name = "Alice", IsDirect = true };

    /// <summary>A space with A and B, Lounge in no space, and a direct chat with Alice. B has the newest message.</summary>
    private static ChatViewModel CreateChatWithSpace(string? roomIdToOpenAtStart = null)
    {
        var chat = CreateChat(roomIdToOpenAtStart);
        chat.Join(SpaceRoomA, Message(chat, SpaceRoomA, "$a", Noon.AddMinutes(1), "In A"));
        chat.Join(SpaceRoomB, Message(chat, SpaceRoomB, "$b", Noon.AddMinutes(4), "In B"));
        chat.Join(Lounge, Message(chat, Lounge, "$l", Noon.AddMinutes(2), "In Lounge"));
        chat.Join(AliceDirect, Message(chat, AliceDirect, "$d", Noon.AddMinutes(3), "Hi"));
        chat.ApplySpaces([chat.Space("!space:example.org", "Space", [SpaceRoomA.RoomId, SpaceRoomB.RoomId])]);
        return chat;
    }

    private static SidebarEntry SelectedRow(ChatViewModel chat) => chat.SidebarEntries.Single(e => e.IsSelected);

    [Test]
    public async Task Empty_Account_Offers_The_Joined_Rooms_Menu_After_Sync()
    {
        await using var chat = CreateChat();
        var completed = false;
        chat.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ChatViewModel.IsInitialSyncDone))
                completed = chat.IsInitialSyncDone;
        };
        chat.SetConnection(ConnectionState.Online);
        await Assert.That(completed).IsTrue();
        await Assert.That(chat.SidebarEntries.Single().Item).IsSameReferenceAs(chat.JoinedRoomsGroup);
        await Assert.That(chat.SelectedConversation).IsNull();
    }

    [Test]
    public async Task Clearing_The_Conversation_Removes_The_Highlight_Even_In_An_Inactive_Window()
    {
        await using var chat = CreateChatWithSpace();
        chat.MainPane.IsWindowActive = false;
        chat.SelectEntry(chat.SidebarEntries.Last());
        var row = chat.SidebarEntries.Single(e => e.IsOpenRoom);
        var highlights = new List<bool>();
        row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SidebarEntry.IsSelected))
                highlights.Add(row.IsSelected);
        };
        chat.SelectEntry(row);
        await Assert.That(SelectedRow(chat)).IsSameReferenceAs(row);
        chat.SelectedConversation = null;
        await Assert.That(highlights).IsEquivalentTo([false]);
    }

    [Test]
    public async Task Live_Messages_Append_Without_Stealing_Selection_Or_Reordering_And_Closing_Does_Not_Read()
    {
        await using var chat = CreateChatWithSpace(Lounge.RoomId);
        chat.SetConnection(ConnectionState.Online);
        var unread = SpaceRoomB with { HasUnread = true, NotificationCount = 1 };
        chat.UpdateRoom(unread);
        chat.Receive(unread, Message(chat, unread, "$new", Noon.AddMinutes(5), "News"));
        chat.Receive(AliceDirect, Message(chat, AliceDirect, "$hi", Noon.AddMinutes(6), "Hi"));
        chat.Receive(unread, Message(chat, unread, "$again", Noon.AddMinutes(7), "More"));
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Lounge | B | Alice | Joined rooms | Space | A | B | Alice | Lounge");
        var row = chat.SidebarEntries.Single(e => e.IsOpenRoom && e.Item is RoomViewModel { Name: "B" });
        row.CloseRoomCommand.Execute(null);
        await Assert.That(chat.FindRoom(unread.RoomId)!.HasUnread).IsTrue();
        await Assert.That(chat.SidebarEntries.Contains(row)).IsFalse();
        chat.Receive(unread, Message(chat, unread, "$next", Noon.AddMinutes(8), "Back"));
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Lounge | Alice | B | Joined rooms | Space | A | B | Alice | Lounge");
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("Lounge");
        SelectedRow(chat).CloseRoomCommand.Execute(null);
        await Assert.That(chat.SelectedConversation).IsNull();
        await Assert.That(chat.FindRoom(unread.RoomId)!.HasUnread).IsTrue();
    }

    [Test]
    public async Task SeparateWindowsStartWithOnlyTheRoomListAndKeepClosedFavouritesPinned()
    {
        await using var chat = CreateChat(Lounge.RoomId);
        chat.NavigationState.SeparateChatWindows = true;
        var favourite = SpaceRoomA with { IsFavourite = true };
        chat.Join(favourite);
        chat.Join(Lounge);
        chat.SetConnection(ConnectionState.Online);
        var room = chat.FindRoom(favourite.RoomId)!;
        await Assert.That(room.Pane).IsNull();
        await Assert.That(chat.FindRoom(Lounge.RoomId)!.Pane).IsNull();
        chat.SelectEntry(chat.SidebarEntries.Single(row => row.Item == room && row.IsOpenRoom));
        room.Draft = "later";
        room.DetachedPane!.CloseDetachedWindow();

        chat.SetConnection(ConnectionState.Reconnecting);
        chat.SetConnection(ConnectionState.Online);
        chat.Receive(favourite, Message(chat, favourite, "$new", Noon, "New"));
        await Assert.That(room.Pane).IsNull();
        var pinned = chat.SidebarEntries.Single(row => row.Item == room && row.IsOpenRoom);
        chat.SelectEntry(pinned);
        await Assert.That(room.DetachedPane!.SelectedConversation!.Draft).IsEqualTo("later");
        await Assert.That(chat.SelectedConversation).IsNull();
    }

    [Test]
    public async Task Favourites_Start_By_Recent_Activity_Then_Name_And_Stay_Put_Afterwards()
    {
        await using var chat = CreateChat();
        var a = SpaceRoomA with { IsFavourite = true };
        var b = SpaceRoomB with { IsFavourite = true };
        var lounge = Lounge with { IsFavourite = true };
        chat.Join(b);
        chat.Join(a);
        chat.Join(lounge, Message(chat, lounge, "$latest", Noon, "Latest"));
        chat.SetConnection(ConnectionState.Online);
        const string expected = "Open rooms | Lounge | A | B | Joined rooms | A | B | Lounge";
        await Assert.That(SidebarTitles(chat)).IsEqualTo(expected);

        chat.Receive(b, Message(chat, b, "$new", Noon.AddMinutes(1), "New"));
        chat.SetConnection(ConnectionState.Reconnecting);
        chat.SetConnection(ConnectionState.Online);
        await Assert.That(SidebarTitles(chat)).IsEqualTo(expected);
    }

    [Test]
    public async Task Muted_Rooms_Stay_Closed_And_Favourites_Stay_Open_Until_Unstarred_And_Closed()
    {
        await using var chat = CreateChatWithSpace(Lounge.RoomId);
        chat.SetConnection(ConnectionState.Online);
        var muted = SpaceRoomA with { NotificationMode = Models.RoomNotificationMode.Mute };
        chat.UpdateRoom(muted);
        chat.Receive(muted, Message(chat, muted, "$quiet", Noon.AddMinutes(8), "Quiet"));
        await Assert.That(chat.SidebarEntries.Count(e => e.IsOpenRoom)).IsEqualTo(1);
        chat.ApplyRoomChange((SpaceRoomB with { IsFavourite = true }).Apply(chat), Models.RoomChange.Priority);
        var favourite = chat.SidebarEntries.First(e => e.IsOpenRoom);
        await Assert.That(favourite.Item).IsSameReferenceAs(chat.FindRoom(SpaceRoomB.RoomId));
        await Assert.That(favourite.CanCloseRoom).IsFalse();
        favourite.CloseRoomCommand.Execute(null);
        await Assert.That(chat.SidebarEntries.Contains(favourite)).IsTrue();
        chat.ApplyRoomChange(SpaceRoomB.Apply(chat), Models.RoomChange.Priority);
        await Assert.That(favourite.CanCloseRoom).IsTrue();
        chat.SelectEntry(favourite);
        chat.SelectedConversation!.Draft = "Still here";
        favourite.CloseRoomCommand.Execute(null);
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("Lounge");
        chat.SelectEntry(chat.SidebarEntries.Single(e => e.Item == favourite.Item));
        await Assert.That(chat.SelectedConversation.Draft).IsEqualTo("Still here");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Removing_The_Only_Favourite_Allows_Immediate_Close_And_Restores_It_On_Failure(bool accepted)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var favourite = Room with { IsFavourite = true };
        chat.Join(favourite);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        var row = SelectedRow(chat);
        var request = session.DelayResponse("/tags/m.favourite");
        var removing = room.ToggleFavouriteCommand.ExecuteAsync(null);
        chat.UpdateRoom(favourite with { Name = "Renamed" });
        await Assert.That(room.IsFavourite).IsFalse();
        await Assert.That(row.CanCloseRoom).IsTrue();
        row.CloseRoomCommand.Execute(null);
        await Assert.That(chat.SelectedConversation).IsNull();
        await Assert.That(chat.SidebarEntries.Any(e => e.IsOpenRoom)).IsFalse();

        if (accepted)
        {
            request.SetResult(Json(new { }));
            await session.Context.Process("""
                {"next_batch":"removed","rooms":{"join":{"!room:example.org":{"account_data":{"events":[
                  {"type":"m.tag","content":{"tags":{}}}
                ]}}}}}
                """);
        }
        else
        {
            request.SetResult(RSMatrix.Tests.MatrixTestContext.Json(
                """{"errcode":"M_FORBIDDEN","error":"Denied"}""", System.Net.HttpStatusCode.Forbidden));
        }
        await removing.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(room.IsFavourite).IsEqualTo(!accepted);
        await Assert.That(chat.SidebarEntries.Any(e => e.IsOpenRoom)).IsEqualTo(!accepted);
        await Assert.That(chat.SelectedConversation).IsNull();
        await Assert.That(chat.Question != null).IsEqualTo(!accepted);
        if (!accepted)
            await Assert.That(chat.Question!.Text).Contains("Removing Renamed from favourites failed");
    }

    [Test]
    public async Task The_Room_Opened_Last_Opens_Again_At_Start_If_The_User_Is_Still_In_It()
    {
        await using var chat = CreateChatWithSpace(Lounge.RoomId);
        chat.SetConnection(ConnectionState.Online);
        await Assert.That(chat.SelectedConversation!.Title).IsEqualTo("Lounge");
        await Assert.That(SelectedRow(chat).Item).IsEqualTo(chat.SelectedConversation);
        await Assert.That(SelectedRow(chat).ParentSpaceId).IsNull();

        await using var left = CreateChatWithSpace("!gone:example.org");
        left.SetConnection(ConnectionState.Online);
        await Assert.That(left.SelectedConversation).IsNull();
    }

    [Test]
    public async Task Opening_From_A_Folded_Layout_Always_Selects_The_Open_Row()
    {
        await using var chat = CreateChatWithSpace(Lounge.RoomId);
        chat.SetConnection(ConnectionState.Online);
        chat.OpenRoomsGroup.ToggleCollapseCommand.Execute(null);
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Joined rooms | Space | A | B | Alice | Lounge");
        chat.SelectEntry(chat.SidebarEntries.Single(e => e.Item == chat.SelectedConversation));
        await Assert.That(SelectedRow(chat).IsOpenRoom).IsTrue();
        chat.JoinedRoomsGroup.ToggleCollapseCommand.Execute(null);
        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Lounge | Joined rooms");
        await Assert.That(SelectedRow(chat).Item).IsSameReferenceAs(chat.SelectedConversation);
    }

    [Test]
    public async Task A_New_Chat_Stays_Selected_When_It_Is_Marked_As_Direct()
    {
        await using var chat = CreateChatWithSpace();
        chat.SetConnection(ConnectionState.Online);
        var bobDirect = Room with { RoomId = "!bob:example.org", Name = "Bob" };

        chat.Join(bobDirect);
        chat.SelectedConversation = chat.Rooms.Single(r => r.Name == "Bob");
        chat.UpdateRoom(bobDirect with { IsDirect = true });

        await Assert.That(SidebarTitles(chat)).IsEqualTo("Open rooms | Bob | Joined rooms | Space | A | B | Alice | Bob | Lounge");
        await Assert.That(SelectedRow(chat).Item).IsEqualTo(chat.SelectedConversation);
    }

    [Test]
    public async Task Skipped_Messages_Drop_The_Loaded_Ones_But_Keep_Unsent_Ones()
    {
        await using var chat = CreateChat();
        chat.Receive(Room, Message(chat, Room, "$root", Noon, "Root"));
        chat.Receive(Room, Message(chat, Room, "$reply", Noon.AddMinutes(1), "Reply", threadRootId: "$root"));
        var room = chat.Rooms.Single();
        var thread = room.GetOrCreateThread("$root");
        room.Timeline.Append(room.CreateLocalMessageViewModel(Noon.AddMinutes(2), Models.MessageKind.Text, "Unsent", PlainTextParser.Parse("Unsent")));

        chat.Apply(new Models.RoomChanged(room.Model, Models.RoomChange.MessagesSkipped));
        chat.Receive(Room, Message(chat, Room, "$new", Noon.AddMinutes(30), "New"));
        chat.Receive(Room, Message(chat, Room, "$root", Noon, "Root"));

        var bodies = room.Timeline.Items.OfType<MessageViewModel>().Select(m => m.Body);
        await Assert.That(string.Join(",", bodies)).IsEqualTo("Unsent,New,Root");
        await Assert.That(thread.ReplyCount).IsEqualTo(0);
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
    public async Task Collapsing_A_Branch_Does_Not_Move_Following_Rows()
    {
        string a = "a", b = "b", c = "c", d = "d";
        var items = new ObservableCollection<string>([a, b, c, d]);
        var moved = new List<string>();
        items.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move)
                moved.Add((string)e.NewItems![0]!);
        };

        CollectionSync.Apply(items, [a, d]);

        await Assert.That(string.Join(",", items)).IsEqualTo("a,d");
        await Assert.That(moved).IsEmpty();
    }

    [Test]
    public async Task Recent_Reactions_Keep_The_Last_Three_Used()
    {
        var recent = new RecentReactions();

        recent.Use("🍪");
        recent.Use("❤️");
        recent.Use("👍🏽");
        recent.Use("Dendrite ?");

        await Assert.That(string.Join(",", recent.Keys)).IsEqualTo("👍🏽,❤️,🍪");
    }

    [Test]
    public async Task CustomReactions_AcceptOneShortLineAndCountCombinedEmojiOnce()
    {
        var key = new string('x', 15) + "👍🏽";
        await Assert.That(ReactionChoices.CustomKey(" well played! ")).IsEqualTo("well played!");
        await Assert.That(ReactionChoices.CustomKey(key)).IsEqualTo(key);
        await Assert.That(ReactionChoices.CustomKey(key + "!")).IsNull();
        await Assert.That(ReactionChoices.CustomKey("one\r\ntwo")).IsNull();
        await Assert.That(ReactionChoices.CustomKey("one\u2028two")).IsNull();
        await Assert.That(ReactionChoices.CustomKey("  ")).IsNull();
    }

    [Test]
    public async Task UserEncryptionChanged_FlagsRoomMemberAndTimeline_AndAcceptingClearsEverywhere()
    {
        using var session = new DesktopTestContext();
        var encryptedRoom = Room with { IsEncrypted = true, Members = [Alice] };
        var otherRoom = encryptedRoom with { RoomId = "!other:example.org", Name = "Other" };

        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.MainPane.IsMemberListOpen = true;
        chat.Join(encryptedRoom);
        chat.Join(otherRoom);
        chat.SelectedConversation = chat.Rooms.Single(r => r.RoomId == encryptedRoom.RoomId);
        chat.Receive(encryptedRoom, Message(chat, encryptedRoom, "$m1", Noon, "hello", encryptionSource: MessageEncryptionSource.KeyBackup));

        var notice = new Models.UserEncryptionNotice(Models.UserEncryptionNoticeKind.IdentityChanged, "Alice's keys changed.");
        var alice = session.Client.GetOrAddUser(Alice.MatrixId);
        alice.EncryptionNotice = notice;
        chat.Apply(new Models.UserEncryptionChanged(alice));

        var roomVm = chat.Rooms.Single(r => r.RoomId == encryptedRoom.RoomId);
        var otherVm = chat.Rooms.Single(r => r.RoomId == otherRoom.RoomId);
        await Assert.That(roomVm.HasEncryptionWarning).IsTrue();
        await Assert.That(otherVm.HasEncryptionWarning).IsTrue();
        await Assert.That(chat.MainPane.Members.Single(m => m.User.UserId == Alice.UserId).HasEncryptionNotice).IsTrue();
        await Assert.That(roomVm.Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsTrue();

        // Reviewing the room warning opens a confirmation dialog; accepting clears Alice everywhere.
        roomVm.ReviewEncryptionWarningCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        alice.EncryptionNotice = null;
        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question!.Choices.Single(c => c.IsAccent));

        await Assert.That(roomVm.HasEncryptionWarning).IsFalse();
        await Assert.That(otherVm.HasEncryptionWarning).IsFalse();
        await Assert.That(chat.MainPane.Members.Single(m => m.User.UserId == Alice.UserId).HasEncryptionNotice).IsFalse();
        await Assert.That(roomVm.Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsFalse();
        await Assert.That(roomVm.Timeline.Messages.Find("$m1")!.ShowBackupInfo).IsTrue();
    }

    [Test]
    public async Task VerifiedUser_ShowsVerifiedShieldOnMember_AndWarningsOnlyInTimeline()
    {
        using var session = new DesktopTestContext();
        var encryptedRoom = Room with { IsEncrypted = true, Members = [Alice] };
        var alice = session.Client.GetOrAddUser(Alice.MatrixId);
        alice.IsVerified = true;

        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.MainPane.IsMemberListOpen = true;
        chat.Join(encryptedRoom);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.Receive(encryptedRoom, Message(chat, encryptedRoom, "$m1", Noon, "hello", encryptionSource: MessageEncryptionSource.SenderDevice));

        await Assert.That(chat.MainPane.Members.Single().ShowVerifiedShield).IsTrue();
        await Assert.That(chat.Rooms.Single().Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsFalse();

        // Changing a verified user's keys drops the verified shield and marks the warning severe.
        alice.IsVerified = false;
        alice.EncryptionNotice = new(Models.UserEncryptionNoticeKind.VerifiedIdentityChanged, "Verified keys changed.");
        chat.Apply(new Models.UserEncryptionChanged(alice));

        await Assert.That(chat.MainPane.Members.Single().ShowVerifiedShield).IsFalse();
        await Assert.That(chat.MainPane.Members.Single().IsSevereEncryptionNotice).IsTrue();
        await Assert.That(chat.Rooms.Single().HasSevereEncryptionNotice).IsTrue();
        await Assert.That(chat.Rooms.Single().Timeline.Messages.Find("$m1")!.ShowSenderEncryptionWarning).IsTrue();
        await Assert.That(chat.Rooms.Single().Timeline.Messages.Find("$m1")!.IsSenderSevereEncryptionWarning).IsTrue();

        // Reviewing a VerifiedIdentityChanged warning only offers Cancel and Accept new keys (no direct Verify).
        chat.MainPane.Members.Single().ReviewEncryptionNoticeCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Choices.Select(c => c.Text).ToList()).IsEquivalentTo(["Cancel", "Accept new keys"]);
    }

    [Test]
    public async Task StandaloneUserCard_Refreshes_After_Review_And_Accept()
    {
        using var session = new DesktopTestContext();
        var encryptedRoom = Room with { IsEncrypted = true, Members = [Alice] };
        var notice = new Models.UserEncryptionNotice(Models.UserEncryptionNoticeKind.IdentityChanged, "Alice's keys changed.");
        var alice = session.Client.GetOrAddUser(Alice.MatrixId);
        alice.EncryptionNotice = notice;

        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        // Member sidebar is closed, so GetUserCard creates a standalone MemberViewModel.
        chat.Join(encryptedRoom);
        chat.SelectedConversation = chat.Rooms.Single();

        var card = chat.MainPane.GetUserCard(Alice)!;
        await Assert.That(card.HasEncryptionNotice).IsTrue();

        // Clicking "Review…" on the card opens the explanation question rather than accepting immediately.
        card.ReviewEncryptionNoticeCommand.Execute(null);
        await Assert.That(chat.Question).IsNotNull();
        await Assert.That(chat.Question!.Choices.Select(c => c.Text).ToList()).IsEquivalentTo(["Cancel", "Verify", "Accept new keys"]);
        await Assert.That(card.HasEncryptionNotice).IsTrue();

        alice.EncryptionNotice = null;
        await chat.Question!.AnswerCommand.ExecuteAsync(chat.Question.Choices.Single(c => c.IsAccent));
        await Assert.That(card.HasEncryptionNotice).IsFalse();
    }

    [Test]
    public async Task OwnIdentityChanged_ShowsWarningSecurityScreen_AndKeyBackupMismatchDoesNotBlockChat()
    {
        await using var chat = CreateChat();
        chat.Apply(new Models.EncryptionChanged(Models.EncryptionState.IdentityChanged));
        await Assert.That(chat.SecurityScreen!.IsWarningNotice).IsTrue();
        await Assert.That(chat.SecurityScreen.Notice).IsNotNull();

        chat.Apply(new Models.EncryptionChanged(Models.EncryptionState.Operational));
        await Assert.That(chat.SecurityScreen).IsNull();
        chat.OpenDevicesSettingsCommand.Execute(null);
        chat.ApplyEncryption(Models.EncryptionState.Operational, Models.KeyBackupState.Mismatched);
        await Assert.That(chat.HasKeyBackupWarning).IsTrue();
        await Assert.That(chat.AccountSettings!.SelectedPageIndex).IsEqualTo((int)AccountSettingsPage.Devices);
        await Assert.That(chat.AccountSettings.Devices.IsKeyBackupMismatched).IsTrue();

        chat.ApplyEncryption(Models.EncryptionState.Operational, Models.KeyBackupState.Active);
        await Assert.That(chat.HasKeyBackupWarning).IsFalse();
        await Assert.That(chat.AccountSettings.Devices.IsKeyBackupMismatched).IsFalse();
    }

    [Test]
    public async Task StaleAsyncReloads_DoNotOverwriteNewerMembersMessageOrReactions()
    {
        using var session = new DesktopTestContext();
        var members = session.DelayResponse("/members");
        var msg1 = session.DelayResponse("/event/$m1");
        var msg2 = session.DelayResponse("/event/$m1");

        await using var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
        chat.Receive(Room, Message(chat, Room, "$m1", Noon, "Original"));
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;

        // Switch rooms while the first room's members are loading.
        chat.MainPane.ToggleMemberListCommand.Execute(null);
        var loading = chat.MainPane.LoadAllMembersCommand.ExecuteAsync(null);
        await Assert.That(chat.MainPane.IsLoadingMembers).IsTrue();
        chat.Join(Room with { RoomId = "!other:example.org", Members = [User("Carol")] });
        chat.SelectedConversation = chat.Rooms.Single(r => r != room);
        await Assert.That(chat.MainPane.IsLoadingMembers).IsFalse();
        members.SetResult(Json(new { chunk = Array.Empty<object>() }));
        await loading;
        await Assert.That(chat.MainPane.Members.Single().User.DisplayName).IsEqualTo("Carol");
        chat.SelectedConversation = room;

        // Trigger two message reloads for the same event: second finishes first, then stale first finishes.
        chat.Apply(new Models.MessageChanged(new(room.Model, "$m1"), null, Models.MessageChange.Edited));
        chat.Apply(new Models.MessageChanged(new(room.Model, "$m1"), null, Models.MessageChange.Edited));
        msg2.SetResult(Json(TextEvent("$m1", "Second edit")));
        msg1.SetResult(Json(TextEvent("$m1", "First edit")));
        var target = room.Timeline.Messages.Find("$m1")!;
        await Assert.That(target.Body).IsEqualTo("Second edit");

        var first = ReloadReactions();
        var second = ReloadReactions();
        second.SetResult(Reaction("🔥"));
        var third = ReloadReactions();
        first.SetResult(Reaction("👍"));
        await Assert.That(target.Reactions.Single().Key).IsEqualTo("🔥");

        chat.Apply(new Models.MessageChanged(new(room.Model, "$m1"), chat.Message(Room, "$m1", Alice, "Second edit"), Models.MessageChange.Reactions));
        third.SetResult(Reaction("👍"));
        await Assert.That(target.Reactions).IsEmpty();

        TaskCompletionSource<HttpResponseMessage> ReloadReactions()
        {
            session.RespondOnce("/event/$m1", TextEvent("$m1", "Second edit"));
            var pending = session.DelayResponse("/m.annotation");
            chat.Apply(new Models.MessageChanged(new(room.Model, "$m1"), null, Models.MessageChange.Reactions));
            return pending;
        }

        static HttpResponseMessage Reaction(string key) => RSMatrix.Tests.MatrixTestContext.Json($$$"""
            {"chunk":[{"type":"m.reaction","event_id":"$r","sender":"@alice:example.org","origin_server_ts":2,
              "content":{"m.relates_to":{"rel_type":"m.annotation","event_id":"$m1","key":"{{{key}}}"}} }]}
            """);
    }

    [Test]
    public async Task RoomSettings_UnsubscribesWhenReplacedOrRoomRemoved_AndDisposeAsyncIsIdempotent()
    {
        using var session = new DesktopTestContext();
        var chat = new ChatViewModel(session.Client, _ => { }, getNow: () => Noon);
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
        chat.Leave(room2.RoomId);
        await Assert.That(chat.RoomSettings).IsNull();
        secondRoom.Model.Name = "After leave";
        secondRoom.Refresh();
        await Assert.That(secondChanged).IsFalse();

        // Open Join rooms and preview dialogs, then dispose twice without throwing.
        chat.OpenJoinRoomsCommand.Execute(null);
        chat.OpenRoomPreview("#test:example.org");
        await chat.DisposeAsync();
        await chat.DisposeAsync();
        await Assert.That(chat.Lifetime.IsCancellationRequested).IsTrue();
    }

    private static ChatViewModel CreateChat(string? roomIdToOpenAtStart = null)
        => new(new DesktopTestContext().Client, _ => { }, getNow: () => Noon) { RoomIdToOpenAtStart = roomIdToOpenAtStart };

    private static ChatUser User(string name) => new($"@{name.ToLowerInvariant().Replace(' ', '-')}:example.org", name);

    private static Models.Message Message(ChatViewModel chat, TestRoom room, string eventId, DateTimeOffset timestamp, string body,
        string? threadRootId = null, MessageEncryptionSource encryptionSource = MessageEncryptionSource.Unencrypted,
        bool isEdited = false, bool isDeleted = false)
        => chat.Message(room, eventId, Alice, body, timestamp, encryptionSource: encryptionSource,
            threadRootId: threadRootId, isEdited: isEdited, isDeleted: isDeleted);

    private static string SidebarTitles(ChatViewModel chat)
        => string.Join(" | ", chat.SidebarEntries.Select(entry => entry.Item switch
        {
            RoomGroupViewModel group => group.Name,
            ConversationViewModel conversation => conversation.Title,
            _ => "?",
        }));
}
