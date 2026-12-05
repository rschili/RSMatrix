using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class HistoryVisibilityTests
{
    private const string RoomId = "!room:example.org";

    private static string Visibility(string id, string value)
        => Event(id, "m.room.history_visibility", $$"""{"history_visibility":"{{value}}"}""", "@alice:example.org", extra: ""","state_key":"" """);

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
    [Arguments("shared", HistoryVisibility.Shared)]
    [Arguments("invited", HistoryVisibility.Invited)]
    [Arguments("joined", HistoryVisibility.Joined)]
    [Arguments("world_readable", HistoryVisibility.WorldReadable)]
    [Arguments("org.example.unknown", HistoryVisibility.Shared)]
    public async Task HistoryVisibility_ReadsTheStateEvent(string value, HistoryVisibility expected)
    {
        using var context = await SyncedAsync(Visibility("$h", value));

        await Assert.That(context.Room().HistoryVisibility).IsEqualTo(expected);
    }

    [Test]
    public async Task HistoryVisibility_WithoutASetting_IsShared()
    {
        using var context = await SyncedAsync();

        await Assert.That(context.Room().HistoryVisibility).IsEqualTo(HistoryVisibility.Shared);
    }

    [Test]
    public async Task NewSetting_ComesAsRoomChange()
    {
        using var context = await SyncedAsync(Visibility("$h", "shared"));

        await context.Process(RoomSync(timeline: [Visibility("$h2", "joined")]));

        var changes = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(changes).IsEquivalentTo([RoomChange.HistoryVisibility]);
        await Assert.That(context.Room().HistoryVisibility).IsEqualTo(HistoryVisibility.Joined);
    }

    [Test]
    [Arguments(50L, true)]
    [Arguments(49L, false)]
    public async Task Permission_FollowsTheLevelOfTheStateEvent(long ownLevel, bool expected)
    {
        using var context = await SyncedAsync(Event("$levels", "m.room.power_levels",
            $$$"""{"users":{"@bot:example.org":{{{ownLevel}}}},"state_default":100,"events":{"m.room.history_visibility":50}}""",
            "@alice:example.org", extra: ""","state_key":"" """));

        await Assert.That(context.Room().Permissions.ChangeHistoryVisibility).IsEqualTo(expected);
    }

    [Test]
    public async Task SetHistoryVisibility_SendsTheStateEvent_AndReturnsOnceTheSyncHasIt()
    {
        using var context = await SyncedAsync(Visibility("$h", "shared"));
        var room = context.Room();

        var setting = room.SetHistoryVisibilityAsync(HistoryVisibility.WorldReadable);
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(RoomSync(timeline: [Visibility("$h2", "world_readable")]));
        await setting;

        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.history_visibility/", """{"history_visibility":"world_readable"}"""));
    }

    [Test]
    public async Task SetHistoryVisibility_ToTheCurrentValue_SendsNothing()
    {
        using var context = await SyncedAsync(Visibility("$h", "invited"));

        await context.Room().SetHistoryVisibilityAsync(HistoryVisibility.Invited);

        await Assert.That(context.Requests).IsEmpty();
    }
}
