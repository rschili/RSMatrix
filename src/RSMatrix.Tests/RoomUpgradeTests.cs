using RSMatrix.Models;

namespace RSMatrix.Tests;

public class RoomUpgradeTests
{
    private const string Tombstone = """
        {"type":"m.room.tombstone","state_key":"","sender":"@admin:other.org","event_id":"$t","origin_server_ts":2,
         "content":{"body":"This room has been replaced","replacement_room":"!new:example.org"}}
        """;

    private static string Create(string? predecessorRoomId) => predecessorRoomId == null
        ? """{"type":"m.room.create","state_key":"","sender":"@admin:example.org","event_id":"$c","origin_server_ts":1,"content":{}}"""
        : """{"type":"m.room.create","state_key":"","sender":"@admin:example.org","event_id":"$c","origin_server_ts":1,"content":{"predecessor":{"room_id":"""
          + $"\"{predecessorRoomId}\"" + "}}}";

    private static string JoinedRoom(string roomId, params string[] stateEvents)
        => $"\"{roomId}\":{{\"state\":{{\"events\":[{string.Join(",", stateEvents)}]}}}}";

    private static string Sync(params string[] joinedRooms)
        => "{\"next_batch\":\"next\",\"rooms\":{\"join\":{" + string.Join(",", joinedRooms) + "}}}";

    private static string Leave(string roomId)
        => "{\"next_batch\":\"next\",\"rooms\":{\"leave\":{\"" + roomId + "\":{}}}}";

    [Test]
    public async Task FirstSync_LeavesOutTheOldRoom_WhenTheNewOneIsJoined()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(JoinedRoom("!old:example.org", Tombstone), JoinedRoom("!new:example.org", Create("!old:example.org"))));

        await Assert.That(context.ReadUpdates()).IsEmpty();
        await Assert.That(context.Room("!old:example.org").IsReplaced).IsTrue();
        await Assert.That(context.Room("!old:example.org").ReplacementRoomId!.Full).IsEqualTo("!new:example.org");
        await Assert.That(context.Client.Rooms.Select(room => room.RoomId.Full).ToList()).IsEquivalentTo(new[] { "!new:example.org" });
    }

    [Test]
    public async Task OldRoom_StaysListed_UntilTheNewOneIsJoined()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(JoinedRoom("!old:example.org", Tombstone)));

        await Assert.That(context.Room("!old:example.org").IsReplaced).IsFalse();
        await Assert.That(context.Client.Rooms).Count().IsEqualTo(1);
    }

    [Test]
    public async Task NewRoomWithoutPredecessor_DoesNotHideTheOldRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(JoinedRoom("!old:example.org", Tombstone), JoinedRoom("!new:example.org", Create(null))));

        await Assert.That(context.Room("!old:example.org").IsReplaced).IsFalse();
        await Assert.That(context.Client.Rooms).Count().IsEqualTo(2);
    }

    [Test]
    public async Task JoiningAndLeavingTheNewRoom_ReportsTheOldRoomAsReplacedAndBack()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(JoinedRoom("!old:example.org", Tombstone)));
        var old = context.Room("!old:example.org");

        await context.Process(Sync(JoinedRoom("!new:example.org", Create("!old:example.org"))));
        var joinUpdates = context.ReadUpdates().Select(u => u.Value).ToList();

        await Assert.That(old.IsReplaced).IsTrue();
        await Assert.That(joinUpdates).Contains(new RoomChanged(old, RoomChange.Replaced));
        await Assert.That(context.Client.Rooms).DoesNotContain(old);

        await context.Process(Leave("!new:example.org"));

        await Assert.That(old.IsReplaced).IsFalse();
        await Assert.That(context.ReadUpdates().Select(u => u.Value).ToList()).Contains(new RoomChanged(old, RoomChange.Replaced));
        await Assert.That(context.Client.Rooms).Contains(old);
    }

    [Test]
    public async Task Tombstone_ReportsTheReplacementRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(JoinedRoom("!old:example.org")));
        var old = context.Room("!old:example.org");
        await Assert.That(old.ReplacementRoomId).IsNull();

        await context.Process(Sync(JoinedRoom("!old:example.org", Tombstone)));

        await Assert.That(old.ReplacementRoomId!.Full).IsEqualTo("!new:example.org");
        await Assert.That(old.IsReplaced).IsFalse();
        await Assert.That(context.ReadUpdates().Select(u => u.Value).ToList()).Contains(new RoomChanged(old, RoomChange.Replaced));
    }

    [Test]
    public async Task JoinReplacementRoom_JoinsThroughTheUpgradersServer_AndWaitsForTheSync()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"room_id":"!new:example.org"}"""));
        await context.Process(Sync(JoinedRoom("!old:example.org", Tombstone)));
        var old = context.Room("!old:example.org");

        var joining = old.JoinReplacementRoomAsync();
        await WaitUntil(() => context.Requests.Count == 1);
        await Assert.That(joining.IsCompleted).IsFalse();
        await context.Process(Sync(JoinedRoom("!new:example.org", Create("!old:example.org"))));
        var joined = await joining;

        await Assert.That(Uri.UnescapeDataString(context.Requests.Single().Path))
            .IsEqualTo("/_matrix/client/v3/join/!new:example.org?via=other.org");
        await Assert.That(joined.RoomId.Full).IsEqualTo("!new:example.org");
        await Assert.That(old.IsReplaced).IsTrue();
    }

    [Test]
    public async Task JoinReplacementRoom_Throws_WhenTheRoomWasNotUpgraded()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync(JoinedRoom("!old:example.org")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Room("!old:example.org").JoinReplacementRoomAsync());
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
    }
}
