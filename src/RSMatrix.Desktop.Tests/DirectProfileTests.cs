using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class DirectProfileTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Room Alice", "mxc://example.org/room");
    private static readonly TestRoom Dm = new("!dm:example.org", "", IsDirect: true, JoinedMemberCount: 2) { Members = [Alice] };

    private static string JoinedRoomNames(ChatViewModel chat) => string.Join(", ", chat.SidebarEntries
        .Where(entry => entry.Parent == chat.JoinedRoomsGroup).Select(entry => entry.Item).OfType<RoomViewModel>().Select(room => room.Name));

    [Test]
    public async Task MissingMembership_UsesTheProfileFromPresenceWithoutFetching()
    {
        using var session = new DesktopTestContext();
        await session.Context.Process("""
            {"next_batch":"1","account_data":{"events":[{"type":"m.direct","content":{"@alice:example.org":["!dm:example.org"]}}]},
             "presence":{"events":[{"type":"m.presence","sender":"@alice:example.org","content":{"presence":"online","displayname":"Alice","avatar_url":"mxc://example.org/global"}}]},
             "rooms":{"join":{"!dm:example.org":{"summary":{"m.heroes":["@alice:example.org"],"m.joined_member_count":2}}}}}
            """);
        await using var chat = new ChatViewModel(session.Client, _ => { });
        await chat.ApplyPendingUpdatesAsync();
        var dm = chat.Rooms.Single();
        await Assert.That(dm.Model.DisplayName).IsEqualTo(Alice.UserId);
        await Assert.That(dm.Title).IsEqualTo("Alice");
        await Assert.That(dm.AvatarUrl).IsEqualTo("mxc://example.org/global");
        chat.Join(new TestRoom("!alison:example.org", "Alison"));
        await Assert.That(JoinedRoomNames(chat)).IsEqualTo("Alice, Alison");
        await Assert.That(session.Context.Requests.Any(r => r.Path.Contains("/profile/"))).IsFalse();

        await session.Context.Process("""
            {"next_batch":"2","presence":{"events":[{"type":"m.presence","sender":"@alice:example.org","content":{"presence":"online","displayname":"Ally"}}]}}
            """);
        await chat.ApplyPendingUpdatesAsync();
        await Assert.That(dm.Title).IsEqualTo("Ally");
        await Assert.That(JoinedRoomNames(chat)).IsEqualTo("Alison, Ally");
    }

    [Test]
    public async Task MemberRenameReordersJoinedRoomsWithoutMovingOpenRooms()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Dm);
        chat.Join(new TestRoom("!middle:example.org", "Middle"));
        chat.SelectedConversation = chat.Rooms.Single(r => r.Name == "Middle");
        await Assert.That(JoinedRoomNames(chat)).IsEqualTo("Middle, Room Alice");

        var renamed = Dm with { Members = [new ChatUser(Alice.UserId, "Alice")] };
        chat.ApplyRoomChange(renamed.Apply(chat), RoomChange.Members);
        await Assert.That(JoinedRoomNames(chat)).IsEqualTo("Alice, Middle");
        await Assert.That(chat.SidebarEntries.Single(row => row.IsOpenRoom).Item).IsSameReferenceAs(chat.SelectedConversation);
    }

    [Test]
    public async Task OpeningDm_LoadsMissingProfileOnceAndUpdatesExistingMessagesAndReplies()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Dm);
        var room = chat.Rooms.Single();
        chat.Receive(Dm, chat.Message(Dm, "$one", Alice, "waves", kind: MessageKind.Emote));
        chat.Receive(Dm, chat.Message(Dm, "$two", chat.CurrentUser, "Hi", replyToEventId: "$one"));
        var first = room.Timeline.Messages.Find("$one")!;
        var reply = room.Timeline.Messages.Find("$two")!;
        await Assert.That(room.Name).IsEqualTo("Room Alice");
        await Assert.That(first.Sender).IsEqualTo(Alice);
        await Assert.That(session.Context.Requests.Any(r => r.Path.Contains("/profile/"))).IsFalse();

        session.RespondOnce("/profile/@alice:example.org", new { displayname = "Alice", avatar_url = "mxc://example.org/global" });
        chat.SelectedConversation = room;
        await Wait.UntilAsync(() => room.Name == "Alice");
        await Assert.That(chat.WindowTitle).IsEqualTo("Alice");
        await Assert.That(room.AvatarUrl).IsEqualTo("mxc://example.org/global");
        await Assert.That(first.Sender).IsEqualTo(room.DirectPartner);
        await Assert.That(first.Content.ToPreview()).Contains("Alice waves");
        await Assert.That(reply.ReplyToName).IsEqualTo("Alice");
        chat.SelectedConversation = null;
        chat.SelectedConversation = room;
        await Assert.That(session.Context.Requests.Count(r => r.Path.Contains("/profile/"))).IsEqualTo(1);
    }

    [Test]
    public async Task MissingName_FallsBackToIdAndDoesNotFetchAgainWhenTheProfileHasNoName()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var model = (Dm with { Members = [] }).Apply(chat);
        model.DirectUserId = Alice.MatrixId;
        var room = chat.AddRoom(model, null);
        await Assert.That(room.Name).IsEqualTo(Alice.UserId);
        session.RespondOnce("/profile/@alice:example.org", new { avatar_url = "mxc://example.org/global" });
        chat.SelectedConversation = room;
        await Wait.UntilAsync(() => room.AvatarUrl != null);
        chat.SelectedConversation = null;
        chat.SelectedConversation = room;
        await Assert.That(room.Name).IsEqualTo(Alice.UserId);
        await Assert.That(session.Context.Requests.Count(r => r.Path.Contains("/profile/"))).IsEqualTo(1);
    }

    [Test]
    public async Task ExplicitRoomDetailsWinAndGroupMessagesKeepRoomProfiles()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        var profile = session.Client.GetOrAddUser(Alice.MatrixId);
        profile.ProfileName = "Alice";
        profile.AvatarUrl = "mxc://example.org/global";
        var named = Dm with { Name = "Workshop", AvatarUrl = "mxc://example.org/workshop" };
        chat.Join(named);
        var room = chat.Rooms.Single();
        chat.Receive(named, chat.Message(named, "$one", Alice, "Hello"));
        await Assert.That(room.Title).IsEqualTo("Workshop");
        await Assert.That(room.AvatarUrl).IsEqualTo(named.AvatarUrl);
        await Assert.That(room.Timeline.LastMessage!.Sender.DisplayName).IsEqualTo("Alice");
        await Assert.That(room.Timeline.LastMessage.Sender.AvatarUrl).IsEqualTo(profile.AvatarUrl);

        room.Model.JoinedMemberCount = 3;
        chat.ApplyRoomChange(room.Model, RoomChange.Members);
        await Assert.That(room.DirectPartner).IsNull();
        await Assert.That(room.Timeline.LastMessage.Sender).IsEqualTo(Alice);
        room.Model.JoinedMemberCount = 2;
        room.Model.IsDirect = false;
        chat.ApplyRoomChange(room.Model, RoomChange.Direct);
        chat.Receive(named, chat.Message(named, "$two", Alice, "Hi"));
        await Assert.That(room.Timeline.LastMessage!.Sender).IsEqualTo(Alice);
    }
}
