using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;
using RSMatrix.Models;

namespace RSMatrix.Desktop.Tests;

public class MemberListTests
{
    private static readonly ChatUser Alice = new("@alice:example.org", "Alice");
    private static readonly ChatUser Bob = new("@bob:example.org", "Bob");
    private static readonly ChatUser Carol = new("@carol:example.org", "Carol");
    private static readonly TestRoom Room = new("!room:example.org", "Room", JoinedMemberCount: 3) { Members = [Alice] };
    private static readonly TestRoom LargeRoom = Room with { JoinedMemberCount = 21 };

    [Test]
    public async Task LoadAll_KeepsKnownRowsAndAppliesTheLatestFilter()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(LargeRoom);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.MainPane.GetUserCard(Alice);
        chat.MainPane.IsMemberListOpen = true;
        var alice = chat.MainPane.Members.Single();
        await Assert.That(chat.MainPane.HasMoreMembers).IsTrue();
        await Assert.That(session.Context.Requests.Any(r => r.Path.Contains("/members"))).IsFalse();

        var pending = session.DelayResponse("/members");
        var loading = chat.MainPane.LoadAllMembersCommand.ExecuteAsync(null);
        await Assert.That(chat.MainPane.IsLoadingMembers).IsTrue();
        await Assert.That(chat.MainPane.Members.Single()).IsSameReferenceAs(alice);
        chat.MainPane.MemberFilter = "crl";
        await Assert.That(chat.MainPane.NoMatchingMembers).IsTrue();
        pending.SetResult(DesktopTestContext.Json(new { chunk = new[] { Join(Bob), Join(Carol) } }));
        await loading;
        await Assert.That(chat.MainPane.IsLoadingMembers || chat.MainPane.HasMoreMembers || chat.MainPane.NoMatchingMembers).IsFalse();
        await Assert.That(chat.MainPane.Members.Single().User).IsEqualTo(Carol);
        chat.MainPane.MemberFilter = "";
        await Assert.That(chat.MainPane.Members[0]).IsSameReferenceAs(alice);
        await Assert.That(chat.MainPane.Members.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments(19, 1, true)]
    [Arguments(20, 1, false)]
    public async Task OpeningARoom_LoadsTheMembersOnlyWhenItIsSmall(int joined, int invited, bool loads)
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room with { JoinedMemberCount = joined, InvitedMemberCount = invited });
        session.RespondOnce("/members", new { chunk = new[] { Join(Bob) } });
        chat.SelectedConversation = chat.Rooms.Single();
        chat.MainPane.IsMemberListOpen = true;
        await Assert.That(session.Context.Requests.Any(r => r.Path.Contains("/members"))).IsEqualTo(loads);
        await Assert.That(chat.MainPane.Members.Count).IsEqualTo(loads ? 2 : 1);
        await Assert.That(chat.MainPane.HasMoreMembers).IsEqualTo(!loads);
    }

    [Test]
    public async Task SmallRoom_ShowsLoadingInTheMemberListAndRetriesQuietlyWhenReopened()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        var room = chat.Rooms.Single();
        var pending = session.DelayResponse("/members");
        chat.SelectedConversation = room;
        chat.MainPane.IsMemberListOpen = true;
        await Assert.That(chat.MainPane.IsLoadingMembers).IsTrue();
        pending.SetResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
        await Wait.UntilAsync(() => !chat.MainPane.IsLoadingMembers);
        await Assert.That(chat.MainPane.HasMoreMembers).IsTrue();
        await Assert.That(chat.MainPane.Issue).IsNull();

        chat.SelectedConversation = null;
        session.RespondOnce("/members", new { chunk = new[] { Join(Bob), Join(Carol) } });
        chat.SelectedConversation = room;
        await Wait.UntilAsync(() => chat.MainPane.Members.Count == 3);
        await Assert.That(chat.MainPane.HasMoreMembers).IsFalse();
    }

    [Test]
    public async Task PendingMemberLoadFollowsTheRoomIntoAnotherPane()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(LargeRoom);
        var room = chat.Rooms.Single();
        chat.SelectedConversation = room;
        chat.MainPane.IsMemberListOpen = true;
        var pending = session.DelayResponse("/members");
        var loading = chat.MainPane.LoadAllMembersCommand.ExecuteAsync(null);

        chat.Join(LargeRoom with { RoomId = "!other:example.org", Members = [Carol] });
        chat.SelectedConversation = chat.Rooms.Single(r => r != room);
        var second = chat.NavigationState.Detach(room);
        second.MemberFilter = "bob";
        await Assert.That(second.IsLoadingMembers).IsTrue();
        await Assert.That(chat.MainPane.IsLoadingMembers).IsFalse();
        pending.SetResult(DesktopTestContext.Json(new { chunk = new[] { Join(Bob) } }));
        await loading;

        await Assert.That(second.IsLoadingMembers).IsFalse();
        await Assert.That(second.Members.Single().User).IsEqualTo(Bob);
        await Assert.That(chat.MainPane.Members.Single().User).IsEqualTo(Carol);
    }

    [Test]
    public async Task FailedLoad_LeavesTheKnownListUsableAndAllowsRetry()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(LargeRoom);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.MainPane.IsMemberListOpen = true;
        var pending = session.DelayResponse("/members");
        var loading = chat.MainPane.LoadAllMembersCommand.ExecuteAsync(null);
        pending.SetResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
        await loading;
        await Assert.That(chat.MainPane.Members.Single().User).IsEqualTo(Alice);
        await Assert.That(chat.MainPane.IsLoadingMembers).IsFalse();
        await Assert.That(chat.MainPane.HasMoreMembers).IsTrue();
        await chat.MainPane.LoadAllMembersCommand.ExecuteAsync(null);
        await Assert.That(session.Context.Requests.Count(r => r.Path.Contains("/members"))).IsEqualTo(2);
    }

    [Test]
    public async Task SyncUpdatesFilteredRowsAndPreservesTheSortWhenPresenceIsMissing()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { }) { MainPane = { MemberSort = MemberSort.Presence } };
        chat.Join(Room with { Members = [Bob, Carol, Alice] });
        chat.SelectedConversation = chat.Rooms.Single();
        chat.MainPane.IsMemberListOpen = true;
        await Assert.That(chat.MainPane.HasMoreMembers || chat.MainPane.HasMemberPresence).IsFalse();
        await Assert.That(Names()).IsEqualTo("Alice,Bob,Carol");

        var bob = session.Client.GetOrAddUser(Bob.MatrixId);
        var carol = session.Client.GetOrAddUser(Carol.MatrixId);
        bob.UpdatePresence(Presence.Offline, null, false, 10);
        carol.UpdatePresence(Presence.Online, null, false, 100000);
        chat.Apply(new PresenceChanged(bob));
        chat.Apply(new PresenceChanged(carol));
        await Assert.That(chat.MainPane.HasMemberPresence).IsTrue();
        await Assert.That(Names()).IsEqualTo("Carol,Bob,Alice");
        chat.MainPane.MemberSort = MemberSort.LastActive;
        await Assert.That(Names()).IsEqualTo("Bob,Carol,Alice");
        carol.UpdatePresence(Presence.Online, null, true, null);
        chat.Apply(new PresenceChanged(carol));
        await Assert.That(Names()).IsEqualTo("Carol,Bob,Alice");

        chat.MainPane.MemberFilter = "dave";
        chat.UpdateRoom(Room with { Members = [Alice, Carol, Bob with { DisplayName = "Dave" }] });
        await Assert.That(Names()).IsEqualTo("Dave");
        chat.UpdateRoom(Room with { Members = [Alice, Carol], JoinedMemberCount = 2 });
        await Assert.That(chat.MainPane.NoMatchingMembers).IsTrue();

        string Names() => string.Join(',', chat.MainPane.Members.Select(m => m.User.DisplayName));
    }

    private static object Join(ChatUser user) => new
    {
        type = "m.room.member", state_key = user.UserId, sender = user.UserId, event_id = "$" + user.DisplayName,
        origin_server_ts = 1, content = new { membership = "join", displayname = user.DisplayName },
    };
}
