using System.Net;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class DirectRoomTests
{
    private static string Sync(string? directContent = null, params string[] joinedRoomIds)
    {
        var accountData = directContent == null ? "" : "\"account_data\":{\"events\":[{\"type\":\"m.direct\",\"content\":" + directContent + "}]},";
        var joined = string.Join(",", joinedRoomIds.Select(id => $"\"{id}\":{{}}"));
        return "{\"next_batch\":\"next\"," + accountData + "\"rooms\":{\"join\":{" + joined + "}}}";
    }

    [Test]
    public async Task FirstSync_MarksTheRoomsMDirectLists_WithoutUpdates()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync("""{"@alice:example.org":["!dm:example.org"],"@broken:example.org":"!room:example.org"}""",
            "!dm:example.org", "!room:example.org"));

        await Assert.That(context.ReadUpdates()).IsEmpty();
        await Assert.That(context.Room("!dm:example.org").IsDirect).IsTrue();
        await Assert.That(context.Room("!room:example.org").IsDirect).IsFalse();
    }

    [Test]
    public async Task DirectUser_FollowsAccountDataEvenWithoutLoadedMembers()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync("""{"@alice:example.org":["!dm:example.org"]}""", "!dm:example.org"));
        var dm = context.Room("!dm:example.org");
        await Assert.That(dm.DirectUserId).IsEqualTo(Alice);

        await context.Process(Sync("""{"@alice:example.org":["!dm:example.org"],"@bob:example.org":["!dm:example.org"]}"""));
        await Assert.That(dm.IsDirect).IsTrue();
        await Assert.That(dm.DirectUserId).IsNull();
        await Assert.That(context.ReadUpdates().Single().Value).IsEqualTo(new RoomChanged(dm, RoomChange.Direct));
    }

    [Test]
    public async Task IsDirectOnMemberEvent_DoesNotMarkTheRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process("""
            {"next_batch":"next","rooms":{"join":{"!room:example.org":{"state":{"events":[
             {"type":"m.room.member","state_key":"@bot:example.org","sender":"@alice:example.org","event_id":"$m","origin_server_ts":1,
              "content":{"membership":"invite","is_direct":true}}]}}}}}
            """);

        await Assert.That(context.Room().IsDirect).IsFalse();
    }

    [Test]
    public async Task ChangedMDirect_ReportsTheRoomsItAddsAndRemoves()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync("""{"@alice:example.org":["!dm:example.org"]}""", "!dm:example.org", "!room:example.org"));
        var dm = context.Room("!dm:example.org");
        var room = context.Room("!room:example.org");

        await context.Process(Sync("""{"@alice:example.org":["!room:example.org"]}"""));

        await Assert.That(context.ReadUpdates().Select(u => u.Value).ToList())
            .IsEquivalentTo(new object[] { new RoomChanged(dm, RoomChange.Direct), new RoomChanged(room, RoomChange.Direct) });
        await Assert.That(dm.IsDirect).IsFalse();
        await Assert.That(room.IsDirect).IsTrue();
    }

    private static MatrixId Alice => UserId.TryParse("@alice:example.org", out var id) ? id! : throw new InvalidOperationException();

    [Test]
    public async Task GetOrCreate_ReturnsTheDirectChatTheOtherUserIsStillIn()
    {
        using var context = new MatrixTestContext();
        await context.Process("""
            {"next_batch":"next","account_data":{"events":[{"type":"m.direct","content":{"@alice:example.org":["!left:example.org","!dm:example.org"]}}]},
             "rooms":{"join":{"!left:example.org":{"state":{"events":[
                {"type":"m.room.member","state_key":"@alice:example.org","sender":"@alice:example.org","event_id":"$l","origin_server_ts":1,"content":{"membership":"leave"}}]}},
              "!dm:example.org":{}}}}
            """);

        var room = await context.Client.GetOrCreateDirectRoomAsync(Alice);

        await Assert.That(room.RoomId.Full).IsEqualTo("!dm:example.org");
        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task GetOrCreate_CreatesAPlainDirectChat_AndReturnsItOnceJoined()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", HttpStatusCode.NotFound)
            : MatrixTestContext.Json("""{"room_id":"!new:example.org"}"""));
        await context.Process(Sync());

        var creating = context.Client.GetOrCreateDirectRoomAsync(Alice);
        await WaitUntil(() => context.Requests.Count == 3);
        await Assert.That(creating.IsCompleted).IsFalse();
        await context.Process(Sync(null, "!new:example.org"));
        var room = await creating;

        await Assert.That(context.Requests[0].Path).IsEqualTo("/_matrix/client/v3/createRoom");
        await Assert.That(context.Requests[0].Body).IsEqualTo("""{"preset":"trusted_private_chat","is_direct":true,"invite":["@alice:example.org"],"initial_state":[{"type":"m.room.history_visibility","state_key":"","content":{"history_visibility":"invited"}}]}""");
        await Assert.That(context.Requests[2].Body).IsEqualTo("""{"@alice:example.org":["!new:example.org"]}""");
        await Assert.That(room.IsDirect).IsTrue();
        await Assert.That(context.Client.Rooms).Contains(room);
        await Assert.That(context.ReadUpdates().Select(u => u.Value).ToList())
            .IsEquivalentTo(new object[] { new RoomChanged(room, RoomChange.Members) });
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }
}
