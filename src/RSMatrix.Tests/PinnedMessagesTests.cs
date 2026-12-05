using System.Net;
using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class PinnedMessagesTests
{
    private const string RoomId = "!room:example.org";

    private static string PinnedState(string id, params string[] eventIds)
    {
        var list = string.Join(",", eventIds.Select(e => $"\"{e}\""));
        return Event(id, "m.room.pinned_events", $$"""{"pinned":[{{list}}]}""", "@alice:example.org", extra: ""","state_key":"" """);
    }

    private static string RoomSync(string[]? state = null, string[]? timeline = null)
        => $$"""{"next_batch":"next","rooms":{"join":{"{{RoomId}}":{"state":{"events":[{{string.Join(",", state ?? [])}}]},"timeline":{"events":[{{string.Join(",", timeline ?? [])}}]"""
            + "}}}}}";

    private static async Task<MatrixTestContext> SyncedAsync(params string[] state)
    {
        var context = new MatrixTestContext();
        await context.Process(RoomSync(state: state));
        context.ReadUpdates();
        return context;
    }

    [Test]
    public async Task PinnedMessageIds_ReadsOrderAndDeduplicates()
    {
        using var context = await SyncedAsync(
            Event("$p", "m.room.pinned_events", """{"pinned":["$first","$second","$first","",42,"$third"]}""",
                "@alice:example.org", extra: ""","state_key":"" """));

        await Assert.That(context.Room().PinnedMessageIds).IsEquivalentTo(["$first", "$second", "$third"]);
    }

    [Test]
    public async Task PinnedMessageIds_WithoutStateEvent_IsEmpty()
    {
        using var context = await SyncedAsync();

        await Assert.That(context.Room().PinnedMessageIds).IsEmpty();
    }

    [Test]
    public async Task PinChange_ComesAsRoomChange()
    {
        using var context = await SyncedAsync(PinnedState("$p1", "$m1"));

        await context.Process(RoomSync(timeline: [PinnedState("$p2", "$m1", "$m2")]));

        var changes = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(changes).IsEquivalentTo([RoomChange.PinnedMessages]);
        await Assert.That(context.Room().PinnedMessageIds).IsEquivalentTo(["$m1", "$m2"]);
    }

    [Test]
    public async Task SamePinnedList_EmitsNoChange()
    {
        using var context = await SyncedAsync(PinnedState("$p1", "$m1"));

        await context.Process(RoomSync(timeline: [PinnedState("$p2", "$m1")]));

        var changes = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(changes).IsEmpty();
    }

    [Test]
    public async Task RedactingPinnedEventsState_ClearsPinsAndReportsChange()
    {
        using var context = await SyncedAsync(PinnedState("$p1", "$m1"));

        await context.Process(RoomSync(timeline: [Redaction("$r1", "$p1")]));

        var changes = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(changes).IsEquivalentTo([RoomChange.PinnedMessages]);
        await Assert.That(context.Room().PinnedMessageIds).IsEmpty();
    }

    [Test]
    [Arguments(50L, true)]
    [Arguments(49L, false)]
    public async Task Permission_FollowsPinnedEventsLevel(long ownLevel, bool expected)
    {
        using var context = await SyncedAsync(Event("$levels", "m.room.power_levels",
            $$$"""{"users":{"@bot:example.org":{{{ownLevel}}}},"state_default":100,"events":{"m.room.pinned_events":50}}""",
            "@alice:example.org", extra: ""","state_key":"" """));

        await Assert.That(context.Room().Permissions.PinMessages).IsEqualTo(expected);
    }

    [Test]
    public async Task PinMessage_AppendsToList_AndWaitsForSync()
    {
        using var context = await SyncedAsync(PinnedState("$p1", "$m1"));
        var room = context.Room();

        var pinning = room.PinMessageAsync("$m2");
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await Assert.That(pinning.IsCompleted).IsFalse();

        await context.Process(RoomSync(timeline: [PinnedState("$p2", "$m1", "$m2")]));
        await pinning;

        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.pinned_events/", """{"pinned":["$m1","$m2"]}"""));
    }

    [Test]
    public async Task PinMessage_AlreadyPinned_SendsNothing()
    {
        using var context = await SyncedAsync(PinnedState("$p1", "$m1"));

        await context.Room().PinMessageAsync("$m1");

        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task UnpinMessage_RemovesFromList_AndWaitsForSync()
    {
        using var context = await SyncedAsync(PinnedState("$p1", "$m1", "$m2"));
        var room = context.Room();

        var unpinning = room.UnpinMessageAsync("$m1");
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await Assert.That(unpinning.IsCompleted).IsFalse();

        await context.Process(RoomSync(timeline: [PinnedState("$p2", "$m2")]));
        await unpinning;

        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.pinned_events/", """{"pinned":["$m2"]}"""));
    }

    [Test]
    public async Task UnpinMessage_NotPinned_SendsNothing()
    {
        using var context = await SyncedAsync(PinnedState("$p1", "$m1"));

        await context.Room().UnpinMessageAsync("$m2");

        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task MessagePinAndUnpin_ForwardToRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process(RoomSync(timeline: [Text("$m1", "Hello")]));
        var message = context.ReadMessages().Single();

        var pinning = message.PinAsync();
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await context.Process(RoomSync(timeline: [PinnedState("$p1", "$m1")]));
        await pinning;

        var unpinning = message.UnpinAsync();
        for (var i = 0; i < 100 && context.Requests.Count < 2; i++)
            await Task.Delay(20);
        await context.Process(RoomSync(timeline: [PinnedState("$p2")]));
        await unpinning;

        await Assert.That(context.Requests).IsEquivalentTo([
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.pinned_events/", """{"pinned":["$m1"]}"""),
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.pinned_events/", """{"pinned":[]}"""),
        ]);
    }

    [Test]
    public async Task GetMessageAsync_Forbidden_ReturnsNull()
    {
        using var context = await SyncedAsync();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json(
            """{"errcode":"M_FORBIDDEN","error":"Can't see event"}""", HttpStatusCode.Forbidden));

        var message = await context.Room().GetMessageAsync("$hidden");

        await Assert.That(message).IsNull();
    }
}
