using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class SpaceTests
{
    private const string SpaceId = "!space:example.org";

    private static string State(string id, string type, string stateKey, string content, long ts = 1700000000000)
        => Event(id, type, content, ts: ts, extra: $$""","state_key":"{{stateKey}}" """);

    private static string Create(string id, bool isSpace)
        => State(id, "m.room.create", "", isSpace ? """{"room_version":"11","type":"m.space"}""" : """{"room_version":"11"}""");

    private static string Child(string roomId, string? order = null, long ts = 1700000000000, string via = """["example.org"]""")
        => State("$child" + roomId, "m.space.child", roomId,
            order == null ? $$"""{"via":{{via}}}""" : $$"""{"via":{{via}},"order":"{{order}}"}""", ts);

    private static string Name(string name) => State("$name" + name, "m.room.name", "", $$"""{"name":"{{name}}"}""");

    private static string SpaceOrder(string order, string type = "org.matrix.msc3230.space_order")
        => $$$"""{"type":"{{{type}}}","content":{"order":"{{{order}}}"}}""";

    /// <summary>A joined room in a sync: its state events, and optionally room account data.</summary>
    private static string Joined(string roomId, string[] state, string[]? accountData = null)
        => $$$"""
            "{{{roomId}}}":{"state":{"events":[{{{string.Join(",", state)}}}]},"account_data":{"events":[{{{string.Join(",", accountData ?? [])}}}]}}
            """;

    private static string Sync(string[]? joined = null, string[]? left = null)
    {
        var leave = string.Join(",", (left ?? []).Select(id => $"\"{id}\":{{}}"));
        var join = string.Join(",", joined ?? []);
        return "{\"next_batch\":\"next\",\"rooms\":{\"join\":{" + join + "},\"leave\":{" + leave + "}}}";
    }

    private static string Room(string roomId) => Joined(roomId, [Create("$create" + roomId, isSpace: false)]);

    private static string SpaceWith(params string[] children)
        => Joined(SpaceId, [Create("$createSpace", isSpace: true), Name("Brigade"), .. children]);

    private static List<object> Values(MatrixTestContext context) => context.ReadUpdates().Select(u => u.Value).ToList();

    [Test]
    public async Task FirstSync_ListsSpacesApart_WithTheirJoinedRoomsInOrder()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([
            Room("!a:example.org"), Room("!b:example.org"), Room("!c:example.org"), Room("!d:example.org"), Room("!alone:example.org"),
            SpaceWith(
                Child("!a:example.org", order: "b"),
                Child("!b:example.org", order: "a"),
                Child("!c:example.org", ts: 1700000002000),
                Child("!d:example.org", ts: 1700000001000),
                Child("!unknown:example.org"),
                Child("!alone:example.org", via: "[]")),
        ]));

        await Assert.That(context.ReadUpdates()).IsEmpty();
        var space = context.Client.Spaces.Single();
        await Assert.That(space.DisplayName).IsEqualTo("Brigade");
        await Assert.That(space.Rooms.Select(r => r.RoomId.Full))
            .IsEquivalentTo(["!b:example.org", "!a:example.org", "!d:example.org", "!c:example.org"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(context.Client.Rooms.Any(r => r.RoomId.Full == SpaceId)).IsFalse();
        await Assert.That(context.Room("!a:example.org").Spaces.Single()).IsEqualTo(space);
        await Assert.That(context.Room("!alone:example.org").Spaces).IsEmpty();
    }

    [Test]
    public async Task RoomInTwoSpaces_ListsBoth()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([
            Room("!a:example.org"),
            SpaceWith(Child("!a:example.org")),
            Joined("!other:example.org", [Create("$createOther", isSpace: true), Name("Another"), Child("!a:example.org")]),
        ]));

        var spaces = context.Room("!a:example.org").Spaces.Select(s => s.DisplayName).ToList();
        await Assert.That(spaces).IsEquivalentTo(["Another", "Brigade"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task AddedAndRemovedChild_ReportsTheSpaceAndTheRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Room("!a:example.org"), SpaceWith()]));
        var space = context.Client.Spaces.Single();
        var room = context.Room("!a:example.org");

        await context.Process(Sync([Joined(SpaceId, [Child("!a:example.org")])]));
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new SpaceChanged(space, SpaceChange.Rooms), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(space.Rooms.Single()).IsEqualTo(room);

        await context.Process(Sync([Joined(SpaceId, [State("$removed", "m.space.child", "!a:example.org", "{}")])]));
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new SpaceChanged(space, SpaceChange.Rooms), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(space.Rooms).IsEmpty();
        await Assert.That(room.Spaces).IsEmpty();
    }

    [Test]
    public async Task ReorderedChildren_ReportOnlyTheSpace()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Room("!a:example.org"), Room("!b:example.org"),
            SpaceWith(Child("!a:example.org", order: "1"), Child("!b:example.org", order: "2"))]));
        var space = context.Client.Spaces.Single();

        await context.Process(Sync([Joined(SpaceId, [Child("!a:example.org", order: "3")])]));

        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new SpaceChanged(space, SpaceChange.Rooms) });
        await Assert.That(space.Rooms[0].RoomId.Full).IsEqualTo("!b:example.org");
    }

    [Test]
    public async Task JoiningAndLeavingASpace_MovesItsRooms()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Room("!a:example.org")]));
        var room = context.Room("!a:example.org");

        await context.Process(Sync([SpaceWith(Child("!a:example.org"))]));
        var space = context.Client.Spaces.Single();
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new SpaceChanged(space, SpaceChange.Members), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(room.Spaces.Single()).IsEqualTo(space);

        await context.Process(Sync(left: [SpaceId]));
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new SpaceChanged(space, SpaceChange.Members), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(context.Client.Spaces).IsEmpty();
        await Assert.That(space.IsJoined).IsFalse();
        await Assert.That(space.Rooms).IsEmpty();
        await Assert.That(room.Spaces).IsEmpty();
    }

    [Test]
    public async Task SpaceChanges_ComeAsSpaceChanged_WithoutMessages()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([SpaceWith()]));
        var space = context.Client.Spaces.Single();

        await context.Process($$$"""{"next_batch":"next","rooms":{"join":{"{{{SpaceId}}}":{"timeline":{"events":[{{{Name("Renamed")}}},{{{Text("$1", "hello")}}}]""" + "}}}}}");

        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new SpaceChanged(space, SpaceChange.Name) });
        await Assert.That(space.DisplayName).IsEqualTo("Renamed");
    }

    [Test]
    public async Task Spaces_AreSortedByTheUsersOrder_ThenByName()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([
            Joined("!x:example.org", [Create("$x", isSpace: true), Name("Xylophone")], [SpaceOrder("a")]),
            Joined("!y:example.org", [Create("$y", isSpace: true), Name("Yak")], [SpaceOrder("b", type: "m.space_order")]),
            Joined("!b:example.org", [Create("$b", isSpace: true), Name("Bee")], [SpaceOrder(new string('a', 51))]),
            Joined("!a:example.org", [Create("$a", isSpace: true), Name("Ant")]),
        ]));
        await Assert.That(context.Client.Spaces.Select(s => s.DisplayName))
            .IsEquivalentTo(["Xylophone", "Yak", "Ant", "Bee"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        await context.Process(Sync([Joined("!a:example.org", [], [SpaceOrder("0")])]));
        var ant = context.Client.Spaces[0];
        await Assert.That(ant.DisplayName).IsEqualTo("Ant");
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new SpaceChanged(ant, SpaceChange.Order) });
    }

    [Test]
    public async Task InviteToASpace_SaysSo()
    {
        using var context = new MatrixTestContext();
        const string Member = """{"type":"m.room.member","state_key":"@bot:example.org","sender":"@alice:example.org","content":{"membership":"invite"}}""";
        const string Create = """{"type":"m.room.create","state_key":"","sender":"@alice:example.org","content":{"room_version":"11","type":"m.space"}}""";
        await context.Process($$$"""{"next_batch":"next","rooms":{"invite":{"{{{SpaceId}}}":{"invite_state":{"events":[{{{Member}}},{{{Create}}}]""" + "}}}}}");

        var invite = context.ReadUpdates().Select(u => u.Value).OfType<Request>().Select(r => r.Value).OfType<RoomInvite>().Single();
        await Assert.That(invite.IsSpace).IsTrue();
    }
}
