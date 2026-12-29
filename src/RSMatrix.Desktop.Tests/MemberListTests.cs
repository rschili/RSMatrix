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

    [Test]
    public async Task LoadAll_KeepsKnownRowsAndAppliesTheLatestFilter()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.GetUserCard(Alice);
        chat.IsMemberListOpen = true;
        var alice = chat.Members.Single();
        await Assert.That(chat.HasMoreMembers).IsTrue();
        await Assert.That(session.Context.Requests.Any(r => r.Path.Contains("/members"))).IsFalse();

        var pending = session.DelayResponse("/members");
        var loading = chat.LoadAllMembersCommand.ExecuteAsync(null);
        await Assert.That(chat.IsLoadingMembers).IsTrue();
        await Assert.That(chat.Members.Single()).IsSameReferenceAs(alice);
        chat.MemberFilter = "crl";
        await Assert.That(chat.NoMatchingMembers).IsTrue();
        pending.SetResult(DesktopTestContext.Json(new { chunk = new[] { Join(Bob), Join(Carol) } }));
        await loading;
        await Assert.That(chat.IsLoadingMembers || chat.HasMoreMembers || chat.NoMatchingMembers).IsFalse();
        await Assert.That(chat.Members.Single().User).IsEqualTo(Carol);
        chat.MemberFilter = "";
        await Assert.That(chat.Members[0]).IsSameReferenceAs(alice);
        await Assert.That(chat.Members.Count).IsEqualTo(3);

        static object Join(ChatUser user) => new
        {
            type = "m.room.member", state_key = user.UserId, sender = user.UserId, event_id = "$" + user.DisplayName,
            origin_server_ts = 1, content = new { membership = "join", displayname = user.DisplayName },
        };
    }

    [Test]
    public async Task LargeList_AppliesPresenceAndVerificationChangesDuringPreparation()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { }) { MemberSort = MemberSort.LastActive };
        var users = Enumerable.Range(1, 1000).Select(i => new ChatUser($"@user{i}:example.org", $"Member {i}"));
        chat.Join(Room with { Members = [.. users, Carol], JoinedMemberCount = 1001 });
        chat.SelectedConversation = chat.Rooms.Single();
        chat.IsMemberListOpen = true;
        var carol = session.Client.GetOrAddUser(Carol.MatrixId);
        carol.UpdatePresence(Presence.Online, null, true, 0);
        carol.EncryptionNotice = new(UserEncryptionNoticeKind.IdentityChanged, "Changed");
        chat.Apply(new PresenceChanged(carol));
        chat.Apply(new UserEncryptionChanged(carol));
        await Wait.UntilAsync(() => chat.Members.Count == 1001);
        var first = chat.Members[0];
        await Assert.That(first.User).IsEqualTo(Carol);
        await Assert.That(first.IsOnline).IsTrue();
        await Assert.That(first.HasEncryptionNotice).IsTrue();
    }

    [Test]
    public async Task FailedLoad_LeavesTheKnownListUsableAndAllowsRetry()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { });
        chat.Join(Room);
        chat.SelectedConversation = chat.Rooms.Single();
        chat.IsMemberListOpen = true;
        var pending = session.DelayResponse("/members");
        var loading = chat.LoadAllMembersCommand.ExecuteAsync(null);
        pending.SetResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
        await loading;
        await Assert.That(chat.Members.Single().User).IsEqualTo(Alice);
        await Assert.That(chat.IsLoadingMembers).IsFalse();
        await Assert.That(chat.HasMoreMembers).IsTrue();
        await chat.LoadAllMembersCommand.ExecuteAsync(null);
        await Assert.That(session.Context.Requests.Count(r => r.Path.Contains("/members"))).IsEqualTo(2);
    }

    [Test]
    public async Task SyncUpdatesFilteredRowsAndPreservesTheSortWhenPresenceIsMissing()
    {
        using var session = new DesktopTestContext();
        await using var chat = new ChatViewModel(session.Client, _ => { }) { MemberSort = MemberSort.Presence };
        chat.Join(Room with { Members = [Bob, Carol, Alice] });
        chat.SelectedConversation = chat.Rooms.Single();
        chat.IsMemberListOpen = true;
        await Assert.That(chat.HasMoreMembers || chat.HasMemberPresence).IsFalse();
        await Assert.That(Names()).IsEqualTo("Alice,Bob,Carol");

        var bob = session.Client.GetOrAddUser(Bob.MatrixId);
        var carol = session.Client.GetOrAddUser(Carol.MatrixId);
        bob.UpdatePresence(Presence.Offline, null, false, 10);
        carol.UpdatePresence(Presence.Online, null, false, 100000);
        chat.Apply(new PresenceChanged(bob));
        chat.Apply(new PresenceChanged(carol));
        await Assert.That(chat.HasMemberPresence).IsTrue();
        await Assert.That(Names()).IsEqualTo("Carol,Bob,Alice");
        chat.MemberSort = MemberSort.LastActive;
        await Assert.That(Names()).IsEqualTo("Bob,Carol,Alice");
        carol.UpdatePresence(Presence.Online, null, true, null);
        chat.Apply(new PresenceChanged(carol));
        await Assert.That(Names()).IsEqualTo("Carol,Bob,Alice");

        chat.MemberFilter = "dave";
        chat.UpdateRoom(Room with { Members = [Alice, Carol, Bob with { DisplayName = "Dave" }] });
        await Assert.That(Names()).IsEqualTo("Dave");
        chat.UpdateRoom(Room with { Members = [Alice, Carol], JoinedMemberCount = 2 });
        await Assert.That(chat.NoMatchingMembers).IsTrue();

        string Names() => string.Join(',', chat.Members.Select(m => m.User.DisplayName));
    }
}
