using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class RoomChangeTests
{
    private const string RoomId = "!room:example.org";

    private static string State(string id, string type, string stateKey, string content, string sender = "@alice:example.org")
        => Event(id, type, content, sender, extra: $$""","state_key":"{{stateKey}}" """);

    private static string Member(string id, string userId, string membership, string? displayName = null, string? sender = null)
        => State(id, "m.room.member", userId,
            displayName == null ? $$"""{"membership":"{{membership}}"}""" : $$"""{"membership":"{{membership}}","displayname":"{{displayName}}"}""",
            sender ?? userId);

    private static string RoomSync(string[]? state = null, string[]? timeline = null, string summary = "{}", string roomId = RoomId,
        bool limited = false)
        => $$"""{"next_batch":"next","rooms":{"join":{"{{roomId}}":{"summary":{{summary}},"state":{"events":[{{string.Join(",", state ?? [])}}]},"timeline":{"limited":{{(limited ? "true" : "false")}},"events":[{{string.Join(",", timeline ?? [])}}]"""
            + "}}}}}";

    private static async Task<MatrixTestContext> SyncedAsync(params string[] state)
    {
        var context = new MatrixTestContext();
        await context.Process(RoomSync(state: state, summary: """{"m.joined_member_count":2,"m.invited_member_count":0}"""));
        context.ReadUpdates();
        return context;
    }

    private static List<RoomChange> Changes(List<Update> updates)
        => updates.Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();

    [Test]
    public async Task FirstSync_FillsRooms_WithoutUpdatesOrRequests()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(
            state: [State("$n", "m.room.name", "", """{"name":"Lounge"}"""), State("$t", "m.room.topic", "", """{"topic":"Chat"}"""),
                State("$a", "m.room.avatar", "", """{"url":"mxc://example.org/a"}"""), Member("$m", "@alice:example.org", "join", "Alice")],
            summary: """{"m.joined_member_count":5,"m.invited_member_count":1}"""));

        await Assert.That(context.ReadUpdates()).IsEmpty();
        await Assert.That(context.Requests).IsEmpty();
        var room = context.Client.Rooms.Single();
        await Assert.That(room.Name).IsEqualTo("Lounge");
        await Assert.That(room.Topic).IsEqualTo("Chat");
        await Assert.That(room.AvatarUrl).IsEqualTo("mxc://example.org/a");
        await Assert.That(room.JoinedMemberCount).IsEqualTo(5);
        await Assert.That(room.InvitedMemberCount).IsEqualTo(1);
        await Assert.That(room.IsJoined).IsTrue();
    }

    [Test]
    public async Task TimelineState_ReportsEachChange_BeforeTheRoomsMessages()
    {
        using var context = await SyncedAsync();
        await context.Process(RoomSync(timeline: [
            State("$n", "m.room.name", "", """{"name":"Lounge"}"""),
            Text("$1", "hello"),
            State("$t", "m.room.topic", "", """{"topic":"Chat"}"""),
            State("$a", "m.room.avatar", "", """{"url":"mxc://example.org/a"}"""),
            State("$e", "m.room.encryption", "", """{"algorithm":"m.megolm.v1.aes-sha2"}"""),
        ]));

        var updates = context.ReadUpdates();
        await Assert.That(Changes(updates)).IsEquivalentTo([RoomChange.Name, RoomChange.Topic, RoomChange.Avatar, RoomChange.Encryption, RoomChange.Unread]);
        await Assert.That(updates[^1].Value is NewMessage).IsTrue();
        await Assert.That(context.Room().DisplayName).IsEqualTo("Lounge");
    }

    [Test]
    public async Task StateThatDidNotChange_ReportsNothing()
    {
        using var context = await SyncedAsync(State("$n", "m.room.name", "", """{"name":"Lounge"}"""));
        await context.Process(RoomSync(state: [State("$n2", "m.room.name", "", """{"name":"Lounge"}""")]));

        await Assert.That(context.ReadUpdates()).IsEmpty();
    }

    [Test]
    public async Task RemovedName_FallsBackToTheAlias()
    {
        using var context = await SyncedAsync(State("$n", "m.room.name", "", """{"name":"Lounge"}"""),
            State("$c", "m.room.canonical_alias", "", """{"alias":"#lounge:example.org"}"""));
        await context.Process(RoomSync(timeline: [State("$n2", "m.room.name", "", "{}")]));

        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Name]);
        await Assert.That(context.Room().Name).IsNull();
        await Assert.That(context.Room().DisplayName).IsEqualTo("#lounge:example.org");
    }

    [Test]
    public async Task LazyLoadedMembers_NotifyOncePerRoom_AndCompleteTheList()
    {
        using var context = await SyncedAsync();

        var room = context.Room();
        await Assert.That(room.HasAllMembers).IsFalse();
        await context.Process(RoomSync(state: [Member("$m1", "@carol:example.org", "join", "Carol"), Member("$me", "@bot:example.org", "join")],
            timeline: [Text("$1", "hi", "@carol:example.org")]));
        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members, RoomChange.Unread]);
        await Assert.That(room.HasAllMembers).IsTrue();
        await Assert.That(await room.GetMembersAsync()).Count().IsEqualTo(2);
        await Assert.That(context.Requests).IsEmpty();

        await context.Process(RoomSync(timeline: [Member("$m2", "@dave:example.org", "join", "Dave")]));
        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members]);
        await Assert.That(context.Room().Users[UserId.Parse("@dave:example.org")].Membership).IsEqualTo(Membership.Join);
    }

    [Test]
    public async Task KnownMembers_RequireBothCounts_AndExcludeFormerAndBannedUsers()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(state: [Member("$a", "@a:example.org", "join"), Member("$b", "@b:example.org", "leave"),
            Member("$c", "@c:example.org", "ban")], summary: """{"m.joined_member_count":1}"""));
        var room = context.Room();
        await Assert.That(room.KnownMembers.Single().User.UserId.Full).IsEqualTo("@a:example.org");
        await Assert.That(room.HasAllMembers).IsFalse();
        await context.Process(RoomSync(summary: """{"m.invited_member_count":0}"""));
        await Assert.That(room.HasAllMembers).IsTrue();
        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members]);
        await context.Process(RoomSync(summary: """{"m.invited_member_count":1}"""));
        await Assert.That(room.HasAllMembers).IsFalse();
        await context.Process(RoomSync(state: [Member("$d", "@d:example.org", "invite")]));
        await Assert.That(room.HasAllMembers).IsTrue();
        await Assert.That(room.KnownMembers.Select(u => u.Membership!.Value)).IsEquivalentTo([Membership.Join, Membership.Invite]);
        await Assert.That(context.Requests).IsEmpty();

        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json($$"""{"chunk":[{{Member("$e", "@e:example.org", "ban")}}]}"""));
        await Assert.That(await room.GetBannedUsersAsync()).Count().IsEqualTo(2);
        await Assert.That(context.Requests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task LazyMemberWithAnEncryptionWarning_RefreshesTheRoom()
    {
        using var context = await SyncedAsync(State("$enc", "m.room.encryption", "", """{"algorithm":"m.megolm.v1.aes-sha2"}"""));
        var user = context.Client.GetOrAddUser(UserId.Parse("@carol:example.org"));
        user.EncryptionNotice = new(UserEncryptionNoticeKind.IdentityChanged, "Changed");

        await context.Process(RoomSync(state: [Member("$m1", user.UserId.Full, "join", "Carol")]));
        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members]);
    }

    [Test]
    public async Task CollectionsHeldAcrossSync_KeepTheirEntries_WhileMembersStayLive()
    {
        using var context = await SyncedAsync(Member("$m1", "@carol:example.org", "join", "Carol"),
            State("$a1", "m.room.canonical_alias", "", """{"alt_aliases":["#old:example.org"]}"""));
        var room = context.Room();
        var users = room.Users;
        var aliases = room.AltAliases;
        var carol = users.Values.Single();
        await Assert.That(carol.DisplayName).IsEqualTo("Carol");

        await context.Process(RoomSync(timeline: [Member("$m2", "@carol:example.org", "leave"),
            Member("$m3", "@dave:example.org", "join"), State("$a2", "m.room.canonical_alias", "", "{}")]));

        await Assert.That(aliases.Single().Full).IsEqualTo("#old:example.org");
        await Assert.That(room.AltAliases).IsEmpty();
        await Assert.That(users.Values.Single()).IsSameReferenceAs(carol);
        await Assert.That(room.Users.Count).IsEqualTo(2);
        await Assert.That(carol.Membership).IsEqualTo(Membership.Leave);
        await Assert.That(carol.DisplayName).IsEqualTo("carol");
    }

    [Test]
    public async Task KnownMemberChangedInStateSection_IsAChange()
    {
        using var context = await SyncedAsync(Member("$m1", "@carol:example.org", "join", "Carol"));
        await context.Process(RoomSync(state: [Member("$m2", "@carol:example.org", "join", "Caroline")]));

        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members]);
        await Assert.That(context.Room().Users[UserId.Parse("@carol:example.org")].RoomName).IsEqualTo("Caroline");
    }

    [Test]
    public async Task ChangedMemberCounts_AreAChange()
    {
        using var context = await SyncedAsync();
        await context.Process(RoomSync(summary: """{"m.joined_member_count":3}"""));

        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members]);
        await Assert.That(context.Room().JoinedMemberCount).IsEqualTo(3);
        await Assert.That(context.Room().InvitedMemberCount).IsEqualTo(0);
    }

    [Test]
    public async Task HeroRename_ChangesTheComposedName()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(state: [Member("$m1", "@carol:example.org", "join", "Carol")],
            summary: """{"m.heroes":["@carol:example.org"],"m.joined_member_count":2,"m.invited_member_count":0}"""));
        context.ReadUpdates();
        await Assert.That(context.Room().DisplayName).IsEqualTo("Carol");

        await context.Process(RoomSync(timeline: [Member("$m2", "@carol:example.org", "join", "Caroline")]));
        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Name, RoomChange.Members]);
        await Assert.That(context.Room().DisplayName).IsEqualTo("Caroline");
    }

    [Test]
    public async Task JoiningAndLeaving_ReportMembers_AndUpdateTheRoomList()
    {
        using var context = await SyncedAsync();
        await context.Process(RoomSync(state: [State("$n", "m.room.name", "", """{"name":"New"}""")],
            timeline: [Member("$m", "@bot:example.org", "join")], roomId: "!new:example.org", limited: true));

        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members]);
        await Assert.That(context.Client.Rooms.Count).IsEqualTo(2);

        await context.Process("""{"next_batch":"next","rooms":{"leave":{"!new:example.org":{},"!never-joined:example.org":{}}}}""");
        var updates = context.ReadUpdates();
        await Assert.That(Changes(updates)).IsEquivalentTo([RoomChange.Members]);
        await Assert.That(((RoomChanged)updates[0].Value!).Room.RoomId.Full).IsEqualTo("!new:example.org");
        await Assert.That(context.Room("!new:example.org").IsJoined).IsFalse();
        await Assert.That(context.Client.Rooms.Single().RoomId.Full).IsEqualTo(RoomId);
    }

    [Test]
    [Arguments("""{"m.heroes":["@a:example.org","@b:example.org"],"m.joined_member_count":3,"m.invited_member_count":0}""", "Alice and Bob")]
    [Arguments("""{"m.heroes":["@a:example.org","@b:example.org"],"m.joined_member_count":4,"m.invited_member_count":1}""", "Alice, Bob and 2 others")]
    [Arguments("""{"m.heroes":["@a:example.org"],"m.joined_member_count":2,"m.invited_member_count":1}""", "Alice and 1 other")]
    [Arguments("""{"m.heroes":["@a:example.org","@b:example.org"],"m.joined_member_count":1,"m.invited_member_count":0}""", "Empty room (was Alice and Bob)")]
    [Arguments("""{"m.heroes":[],"m.joined_member_count":1,"m.invited_member_count":0}""", "Empty room")]
    [Arguments("""{"m.heroes":["@unknown:example.org"],"m.joined_member_count":2,"m.invited_member_count":0}""", "@unknown:example.org")]
    public async Task DisplayName_WithoutNameOrAlias_ComesFromTheHeroes(string summary, string expected)
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(state: [Member("$a", "@a:example.org", "join", "Alice"), Member("$b", "@b:example.org", "leave", "Bob")],
            summary: summary));

        await Assert.That(context.Room().DisplayName).IsEqualTo(expected);
    }

    [Test]
    public async Task SharedMemberNames_GetTheUserId()
    {
        using var context = await SyncedAsync(Member("$b1", "@bob:example.org", "join", "Bob"), Member("$c", "@carol:example.org", "join", "Carol"));
        var bob = context.Room().Users[UserId.Parse("@bob:example.org")];
        await Assert.That(bob.DisplayName).IsEqualTo("Bob");

        await context.Process(RoomSync(timeline: [Member("$b2", "@mallory:example.org", "join", "bob\u200B ")]));
        var mallory = context.Room().Users[UserId.Parse("@mallory:example.org")];
        await Assert.That(bob.DisplayName).IsEqualTo("Bob (@bob:example.org)");
        await Assert.That(mallory.DisplayName).IsEqualTo("bob\u200B  (@mallory:example.org)");
        await Assert.That(context.Room().Users[UserId.Parse("@carol:example.org")].DisplayName).IsEqualTo("Carol");

        await context.Process(RoomSync(timeline: [Member("$b3", "@mallory:example.org", "leave", "bob")]));
        await Assert.That(bob.DisplayName).IsEqualTo("Bob");
        await Assert.That(mallory.DisplayName).IsEqualTo("bob (@mallory:example.org)");
    }

    [Test]
    public async Task MemberWithoutName_SharesTheLocalpart()
    {
        using var context = await SyncedAsync(Member("$b1", "@bob:example.org", "join"), Member("$m", "@mallory:example.org", "join", "bob"));

        await Assert.That(context.Room().Users[UserId.Parse("@bob:example.org")].DisplayName).IsEqualTo("bob (@bob:example.org)");
        await Assert.That(context.Room().Users[UserId.Parse("@mallory:example.org")].DisplayName).IsEqualTo("bob (@mallory:example.org)");
    }

    [Test]
    public async Task HeroesWithTheSameName_GetTheirUserIds()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(state: [Member("$a", "@a:example.org", "join", "Alex"), Member("$b", "@b:example.org", "join", "Alex")],
            summary: """{"m.heroes":["@a:example.org","@b:example.org"],"m.joined_member_count":3,"m.invited_member_count":0}"""));

        await Assert.That(context.Room().DisplayName).IsEqualTo("Alex (@a:example.org) and Alex (@b:example.org)");
    }

    [Test]
    public async Task GetMembersAsync_LoadsOnce_AndKeepsWhatTheSyncDelivered()
    {
        using var context = await SyncedAsync();
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Send = (_, _) => response.Task;
        var loading = context.Room().GetMembersAsync();
        await context.Process(RoomSync(state: [Member("$m1", "@carol:example.org", "join", "Carol")]));
        context.ReadUpdates();
        response.SetResult(MatrixTestContext.Json($$"""
            {"chunk":[{{Member("$old", "@carol:example.org", "join", "Old Carol")}},{{Member("$d", "@dave:example.org", "invite", "Dave", "@carol:example.org")}},
             {{Member("$e", "@erin:example.org", "ban", "Erin", "@carol:example.org")}}]}
            """));

        var members = await loading;
        await Assert.That(context.Room().HasAllMembers).IsTrue();
        await context.Room().GetMembersAsync();

        await Assert.That(Changes(context.ReadUpdates())).IsEquivalentTo([RoomChange.Members]);
        await Assert.That(context.Requests.Count(r => r.Path.Contains("/members"))).IsEqualTo(1);
        await Assert.That(context.Requests.Single().Path).IsEqualTo("/_matrix/client/v3/rooms/%21room%3Aexample.org/members?not_membership=leave");
        await Assert.That(members.Select(m => m.DisplayName)).IsEquivalentTo(["Carol", "Dave"]);
        await Assert.That(context.Room().Users[UserId.Parse("@erin:example.org")].Membership).IsEqualTo(Membership.Ban);
    }
}
