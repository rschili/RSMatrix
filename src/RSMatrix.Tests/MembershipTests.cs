using RSMatrix.Models;

namespace RSMatrix.Tests;

public class MembershipTests
{
    private static string JoinedSync(string roomId) => """{"next_batch":"next","rooms":{"join":{""" + $"\"{roomId}\"" + ":{}}}}";

    private static string CreatedSync(string roomId, string name)
        => """{"next_batch":"next","rooms":{"join":{""" + $"\"{roomId}\"" + """:{"state":{"events":[{"type":"m.room.name","state_key":"","sender":"@bot:example.org","event_id":"$name","origin_server_ts":1,"content":{"name":""" + $"\"{name}\"" + "}}]}}}}}";

    [Test]
    [Arguments("#rsmatrix:matrix.org", "#rsmatrix:matrix.org", "")]
    [Arguments("  !room:example.org ", "!room:example.org", "")]
    [Arguments("https://matrix.to/#/%23rsmatrix%3Amatrix.org", "#rsmatrix:matrix.org", "")]
    [Arguments("https://matrix.to/#/#rsmatrix:matrix.org", "#rsmatrix:matrix.org", "")]
    [Arguments("https://matrix.to/#/!room%3Aexample.org/%24event%3Aexample.org?via=a.org&via=b.org", "!room:example.org", "a.org,b.org")]
    [Arguments("matrix:r/rsmatrix:matrix.org", "#rsmatrix:matrix.org", "")]
    [Arguments("matrix:roomid/room:example.org/e/event?via=elsewhere.ca&action=join", "!room:example.org", "elsewhere.ca")]
    [Arguments("matrix:room/rsmatrix:matrix.org", "#rsmatrix:matrix.org", "")]
    public async Task RoomLink_ReadsIdsAliasesAndLinks(string input, string expected, string via)
    {
        await Assert.That(RoomLink.TryParse(input, out var link)).IsTrue();
        await Assert.That(link!.RoomIdOrAlias.Full).IsEqualTo(expected);
        await Assert.That(string.Join(",", link.Via)).IsEqualTo(via);
    }

    [Test]
    [Arguments("@alice:example.org")]
    [Arguments("https://matrix.to/#/%40alice%3Aexample.org")]
    [Arguments("matrix:u/alice:example.org?action=chat")]
    [Arguments("https://example.org/#/room")]
    [Arguments("rsmatrix")]
    [Arguments("")]
    public async Task RoomLink_RejectsUsersAndOtherText(string input)
        => await Assert.That(RoomLink.TryParse(input, out _)).IsFalse();

    [Test]
    public async Task Join_UsesTheLinksServers_AndReturnsTheRoomOnceTheSyncHasIt()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"room_id":"!room:example.org"}"""));
        await context.Process("""{"next_batch":"next"}""");

        var joining = context.Client.JoinRoomAsync("https://matrix.to/#/%23rsmatrix%3Amatrix.org?via=matrix.org");
        await WaitUntil(() => context.Requests.Count == 1);
        await Assert.That(joining.IsCompleted).IsFalse();
        await context.Process(JoinedSync("!room:example.org"));
        var room = await joining;

        await Assert.That(context.Requests.Single().Path).IsEqualTo("/_matrix/client/v3/join/%23rsmatrix%3Amatrix.org?via=matrix.org");
        await Assert.That(room.RoomId.Full).IsEqualTo("!room:example.org");
        await Assert.That(context.Client.Rooms).Contains(room);
    }

    [Test]
    public async Task Join_RejectsTextThatIsNoRoom()
    {
        using var context = new MatrixTestContext();

        await Assert.ThrowsAsync<ArgumentException>(() => context.Client.JoinRoomAsync("@alice:example.org"));
        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task Invite_AndLeave_PostToTheRoom_AndLeaveWaitsForSyncBeforeForgetting()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("{}"));
        await context.Process(JoinedSync("!room:example.org"));
        var room = context.Room("!room:example.org");
        UserId.TryParse("@carol:example.org", out var carol);

        await room.InviteAsync(carol!, "Join us");
        var leaving = room.LeaveAsync();
        await WaitUntil(() => context.Requests.Count >= 2);
        await Assert.That(context.Requests.Count).IsEqualTo(2);
        await Assert.That(leaving.IsCompleted).IsFalse();
        await context.Process("""{"next_batch":"next","rooms":{"leave":{"!room:example.org":{}}}}""");
        await leaving;

        await Assert.That(context.Requests.Select(r => Uri.UnescapeDataString(r.Path).Split('/')[^1]).ToList())
            .IsEquivalentTo(["invite", "leave", "forget"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(context.Requests[0].Body).IsEqualTo("""{"user_id":"@carol:example.org","reason":"Join us"}""");
        await Assert.That(room.IsJoined).IsFalse();
    }

    [Test]
    public async Task Create_PostsThePreset_AndReturnsTheRoomOnceTheSyncHasIt()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"room_id":"!new:example.org"}"""));
        UserId.TryParse("@carol:example.org", out var carol);

        var creating = context.Client.CreateRoomAsync("RSMatrix", topic: "The SDK", invite: [carol!], alias: "rsmatrix", joinRule: JoinRule.Public);
        await WaitUntil(() => context.Requests.Count == 1);
        await Assert.That(creating.IsCompleted).IsFalse();
        await context.Process(JoinedSync("!new:example.org"));
        await Assert.That(creating.IsCompleted).IsFalse();
        await context.Process(CreatedSync("!new:example.org", "RSMatrix"));
        var room = await creating;

        await Assert.That(context.Requests.Single().Path).IsEqualTo("/_matrix/client/v3/createRoom");
        await Assert.That(context.Requests.Single().Body).IsEqualTo(
            """{"preset":"public_chat","visibility":"private","name":"RSMatrix","topic":"The SDK","room_alias_name":"rsmatrix","invite":["@carol:example.org"]}""");
        await Assert.That(context.Client.Rooms).Contains(room);
    }

    [Test]
    public async Task Create_PrivateRoom_ShowsMembersTheHistoryFromTheirInvite()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"room_id":"!new:example.org"}"""));

        var creating = context.Client.CreateRoomAsync("Book club");
        await WaitUntil(() => context.Requests.Count == 1);
        await context.Process(CreatedSync("!new:example.org", "Book club"));
        await creating;

        await Assert.That(context.Requests.Single().Body).IsEqualTo(
            """{"preset":"private_chat","visibility":"private","name":"Book club","initial_state":[{"type":"m.room.history_visibility","state_key":"","content":{"history_visibility":"invited"}}]}""");
    }

    [Test]
    public async Task Create_RejectsFullAddresses_AndEncryptionWithoutAStore()
    {
        using var context = new MatrixTestContext();

        await Assert.ThrowsAsync<ArgumentException>(() => context.Client.CreateRoomAsync("RSMatrix", alias: "#rsmatrix:example.org"));
        await Assert.ThrowsAsync<NotSupportedException>(() => context.Client.CreateRoomAsync("Secrets", encrypted: true));
        await Assert.That(context.Requests).IsEmpty();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }
}
