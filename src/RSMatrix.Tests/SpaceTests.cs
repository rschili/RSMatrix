using System.Text.Json;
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
        await Assert.That(space.IsSpace).IsTrue();
        await Assert.That(space.DisplayName).IsEqualTo("Brigade");
        await Assert.That(space.ChildRooms.Select(r => r.RoomId.Full))
            .IsEquivalentTo(["!b:example.org", "!a:example.org", "!d:example.org", "!c:example.org"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(context.Client.Rooms.Any(r => r.RoomId.Full == SpaceId)).IsFalse();
        await Assert.That(context.Room("!a:example.org").Spaces.Single()).IsEqualTo(space);
        await Assert.That(context.Room("!alone:example.org").Spaces).IsEmpty();
    }

    [Test]
    public async Task NestedSpaces_PopulateSubspacesAndParentSpaces()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([
            Room("!welcome:example.org"),
            Room("!bruecke:example.org"),
            Joined("!sub:example.org", [Create("$createSub", isSpace: true), Name("Piratenbucht"), Child("!bruecke:example.org")]),
            SpaceWith(Child("!welcome:example.org", order: "1"), Child("!sub:example.org", order: "2")),
        ]));

        var root = context.Client.Spaces.Single(s => s.RoomId.Full == SpaceId);
        var sub = context.Client.Spaces.Single(s => s.RoomId.Full == "!sub:example.org");
        await Assert.That(root.Spaces).IsEmpty();
        await Assert.That(root.ChildRooms.Select(r => r.RoomId.Full)).IsEquivalentTo(["!welcome:example.org"]);
        await Assert.That(root.Subspaces.Single()).IsEqualTo(sub);
        await Assert.That(sub.Spaces.Single()).IsEqualTo(root);
        await Assert.That(sub.ChildRooms.Select(r => r.RoomId.Full)).IsEquivalentTo(["!bruecke:example.org"]);
    }

    [Test]
    public async Task CyclicSpaces_IgnoreSelfLinksAndDoNotLoop()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([
            Joined("!a:example.org", [Create("$ca", isSpace: true), Name("A"), Child("!a:example.org"), Child("!b:example.org")]),
            Joined("!b:example.org", [Create("$cb", isSpace: true), Name("B"), Child("!a:example.org")]),
        ]));

        var a = context.Client.Spaces.Single(s => s.RoomId.Full == "!a:example.org");
        var b = context.Client.Spaces.Single(s => s.RoomId.Full == "!b:example.org");
        await Assert.That(a.Subspaces.Single()).IsEqualTo(b);
        await Assert.That(b.Subspaces.Single()).IsEqualTo(a);
        await Assert.That(a.Spaces.Single()).IsEqualTo(b);
        await Assert.That(b.Spaces.Single()).IsEqualTo(a);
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
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new RoomChanged(space, RoomChange.Children), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(space.ChildRooms.Single()).IsEqualTo(room);

        await context.Process(Sync([Joined(SpaceId, [State("$removed", "m.space.child", "!a:example.org", "{}")])]));
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new RoomChanged(space, RoomChange.Children), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(space.ChildRooms).IsEmpty();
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

        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new RoomChanged(space, RoomChange.Children) });
        await Assert.That(space.ChildRooms[0].RoomId.Full).IsEqualTo("!b:example.org");
    }

    [Test]
    public async Task JoiningAndLeavingASpace_MovesItsRooms()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Room("!a:example.org")]));
        var room = context.Room("!a:example.org");

        await context.Process(Sync([SpaceWith(Child("!a:example.org"))]));
        var space = context.Client.Spaces.Single();
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new RoomChanged(space, RoomChange.Members), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(room.Spaces.Single()).IsEqualTo(space);

        await context.Process(Sync(left: [SpaceId]));
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new RoomChanged(space, RoomChange.Members), new RoomChanged(room, RoomChange.Spaces) });
        await Assert.That(context.Client.Spaces).IsEmpty();
        await Assert.That(space.IsJoined).IsFalse();
        await Assert.That(space.ChildRooms).IsEmpty();
        await Assert.That(room.Spaces).IsEmpty();
    }

    [Test]
    public async Task SpaceChanges_ComeAsRoomChanged_WithoutMessages()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([SpaceWith()]));
        var space = context.Client.Spaces.Single();

        await context.Process($$$"""{"next_batch":"next","rooms":{"join":{"{{{SpaceId}}}":{"timeline":{"events":[{{{Name("Renamed")}}},{{{Text("$1", "hello")}}}]""" + "}}}}}");

        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new RoomChanged(space, RoomChange.Name) });
        await Assert.That(space.DisplayName).IsEqualTo("Renamed");
        await Assert.ThrowsAsync<NotSupportedException>(() => space.SendMessageAsync("nope"));
        await Assert.ThrowsAsync<NotSupportedException>(() => space.GetMessagesAsync(10));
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
        await Assert.That(Values(context)).IsEquivalentTo(new object[] { new RoomChanged(ant, RoomChange.Order) });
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

    [Test]
    public async Task CreateSpace_SendsSpaceTypeAndEventsDefault100()
    {
        using var context = new MatrixTestContext();
        await context.Process("""{"next_batch":"s1"}""");
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"room_id":"!newspace:example.org"}"""));

        var creating = context.Client.CreateSpaceAsync("Nein", topic: "HQ", joinRule: JoinRule.Invite);
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await Assert.That(creating.IsCompleted).IsFalse();

        await context.Process(Sync([Joined("!newspace:example.org", [Create("$c", isSpace: true), Name("Nein")])]));
        var created = await creating;

        await Assert.That(created.IsSpace).IsTrue();
        await Assert.That(created.DisplayName).IsEqualTo("Nein");
        using var body = JsonDocument.Parse(context.Requests.Single().Body!);
        await Assert.That(body.RootElement.GetProperty("creation_content").GetProperty("type").GetString()).IsEqualTo("m.space");
        await Assert.That(body.RootElement.GetProperty("power_levels_content_override").GetProperty("events_default").GetInt32()).IsEqualTo(100);
    }

    [Test]
    public async Task AddAndRemoveChild_UpdatesSpaceChildAndParent()
    {
        using var context = new MatrixTestContext();
        var adminPower = State("$pl", "m.room.power_levels", "", """{"users":{"@bot:example.org":100},"state_default":50}""");
        await context.Process(Sync([
            Joined("!child:example.org", [Create("$cc", isSpace: false), adminPower]),
            Joined(SpaceId, [Create("$cs", isSpace: true), Name("Brigade"), adminPower]),
        ]));
        var space = context.Client.Spaces.Single();
        var child = context.Room("!child:example.org");
        await Assert.That(space.Permissions.ManageSpaceChildren).IsTrue();

        context.Send = async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("m.space.child"))
            {
                var body = await req.Content!.ReadAsStringAsync();
                await context.Process(Sync([Joined(SpaceId, [State("$sc1", "m.space.child", "!child:example.org", body)])]));
            }
            else if (req.RequestUri.AbsolutePath.Contains("m.space.parent"))
            {
                var body = await req.Content!.ReadAsStringAsync();
                await context.Process(Sync([Joined("!child:example.org", [State("$sp1", "m.space.parent", SpaceId, body)])]));
            }
            return MatrixTestContext.Json("""{"event_id":"$ev"}""");
        };

        await space.AddChildAsync(child.RoomId, suggested: true, order: "01");
        await Assert.That(space.ChildRooms.Single()).IsEqualTo(child);
        await Assert.That(context.Requests.Count).IsEqualTo(2);
        using var childBody = JsonDocument.Parse(context.Requests[0].Body!);
        await Assert.That(childBody.RootElement.GetProperty("suggested").GetBoolean()).IsTrue();
        await Assert.That(childBody.RootElement.GetProperty("order").GetString()).IsEqualTo("01");
        await Assert.That(childBody.RootElement.GetProperty("via")[0].GetString()).IsEqualTo("example.org");
        await Assert.That(context.Requests[1].Path).Contains("m.space.parent");

        await space.RemoveChildAsync(child.RoomId);
        await Assert.That(space.ChildRooms).IsEmpty();
        await Assert.That(context.Requests.Count).IsEqualTo(4);
        await Assert.That(context.Requests[2].Body).IsEqualTo("{}");
        await Assert.That(context.Requests[3].Body).IsEqualTo("{}");
    }

    [Test]
    public async Task BrowseSpace_PaginatesAndResolvesParentLinksAcrossPages()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Room("!joined:example.org"), SpaceWith()]));
        var space = context.Client.Spaces.Single();

        var call = 0;
        context.Send = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(MatrixTestContext.Json($$$"""
                    {
                        "rooms": [
                            {
                                "room_id": "{{{SpaceId}}}",
                                "name": "Brigade",
                                "room_type": "m.space",
                                "num_joined_members": 10,
                                "children_state": [
                                    {"type":"m.space.child","state_key":"!joined:example.org","origin_server_ts":1,"content":{"via":["example.org"],"suggested":true}},
                                    {"type":"m.space.child","state_key":"!sub:example.org","origin_server_ts":2,"content":{"via":["remote.org"]}}
                                ]
                            },
                            {
                                "room_id": "!joined:example.org",
                                "name": "General",
                                "join_rule": "restricted",
                                "allowed_room_ids": ["{{{SpaceId}}}"],
                                "num_joined_members": 8,
                                "children_state": []
                            },
                            {
                                "room_id": "!sub:example.org",
                                "name": "Piratenbucht",
                                "room_type": "m.space",
                                "num_joined_members": 4,
                                "children_state": [
                                    {"type":"m.space.child","state_key":"!deep:example.org","origin_server_ts":3,"content":{"via":["remote.org"],"suggested":true}}
                                ]
                            }
                        ],
                        "next_batch": "p2"
                    }
                    """));
            }
            return Task.FromResult(MatrixTestContext.Json("""
                {
                    "rooms": [
                        {
                            "room_id": "!deep:example.org",
                            "name": "Bruecke",
                            "join_rule": "public",
                            "num_joined_members": 3,
                            "children_state": []
                        }
                    ]
                }
                """));
        };

        var page1 = await space.BrowseSpaceAsync(maxDepth: 2, limit: 3);
        await Assert.That(page1.Rooms.Count).IsEqualTo(2);
        await Assert.That(page1.Rooms[0].Room.RoomId.Full).IsEqualTo("!joined:example.org");
        await Assert.That(page1.Rooms[0].IsJoined).IsTrue();
        await Assert.That(page1.Rooms[0].IsSuggested).IsTrue();
        await Assert.That(page1.Rooms[0].ParentSpaceId.Full).IsEqualTo(SpaceId);
        await Assert.That(page1.Rooms[1].Room.IsSpace).IsTrue();
        await Assert.That(page1.Rooms[1].IsJoined).IsFalse();
        await Assert.That(page1.HasMore).IsTrue();

        var page2 = await page1.GetNextAsync();
        await Assert.That(page2.Rooms.Count).IsEqualTo(1);
        await Assert.That(page2.Rooms[0].Room.RoomId.Full).IsEqualTo("!deep:example.org");
        await Assert.That(page2.Rooms[0].ParentSpaceId.Full).IsEqualTo("!sub:example.org");
        await Assert.That(page2.Rooms[0].IsSuggested).IsTrue();
        await Assert.That(page2.Rooms[0].Via).IsEquivalentTo(["remote.org"]);
        await Assert.That(page2.HasMore).IsFalse();
        await Assert.ThrowsAsync<InvalidOperationException>(() => page2.GetNextAsync());

        await Assert.That(context.Requests[0].Path).Contains("/hierarchy?limit=3&max_depth=2");
        await Assert.That(context.Requests[1].Path).Contains("from=p2");
    }

    [Test]
    public async Task BrowseSpace_ReportsReplacementInfoForKnownUpgradedRooms()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([
            Joined("!old:example.org", [
                Create("$cOld", isSpace: false),
                State("$tOld", "m.room.tombstone", "", """{"replacement_room":"!new:example.org"}"""),
            ]),
            Joined("!new:example.org", [
                State("$cNew", "m.room.create", "", """{"room_version":"11","predecessor":{"room_id":"!old:example.org"}}"""),
            ]),
            Joined("!upgraded:example.org", [
                Create("$cUp", isSpace: false),
                State("$tUp", "m.room.tombstone", "", """{"replacement_room":"!unjoined:example.org"}"""),
            ]),
            SpaceWith(),
        ]));
        var space = context.Client.Spaces.Single();

        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json($$$"""
            {
                "rooms": [
                    {
                        "room_id": "{{{SpaceId}}}",
                        "name": "Brigade",
                        "room_type": "m.space",
                        "num_joined_members": 10,
                        "children_state": [
                            {"type":"m.space.child","state_key":"!old:example.org","origin_server_ts":1,"content":{"via":["example.org"]}},
                            {"type":"m.space.child","state_key":"!new:example.org","origin_server_ts":2,"content":{"via":["example.org"]}},
                            {"type":"m.space.child","state_key":"!upgraded:example.org","origin_server_ts":3,"content":{"via":["example.org"]}},
                            {"type":"m.space.child","state_key":"!unseen:example.org","origin_server_ts":4,"content":{"via":["example.org"]}}
                        ]
                    },
                    {"room_id":"!old:example.org","name":"General","num_joined_members":14,"children_state":[]},
                    {"room_id":"!new:example.org","name":"General","num_joined_members":13,"children_state":[]},
                    {"room_id":"!upgraded:example.org","name":"Old","num_joined_members":5,"children_state":[]},
                    {"room_id":"!unseen:example.org","name":"Public","num_joined_members":2,"children_state":[]}
                ]
            }
            """));

        var page = await space.BrowseSpaceAsync();
        var byId = page.Rooms.ToDictionary(r => r.Room.RoomId.Full);

        await Assert.That(byId["!old:example.org"].IsReplaced).IsTrue();
        await Assert.That(byId["!old:example.org"].ReplacementRoomId!.Full).IsEqualTo("!new:example.org");

        await Assert.That(byId["!new:example.org"].IsReplaced).IsFalse();
        await Assert.That(byId["!new:example.org"].ReplacementRoomId).IsNull();

        await Assert.That(byId["!upgraded:example.org"].IsReplaced).IsFalse();
        await Assert.That(byId["!upgraded:example.org"].ReplacementRoomId!.Full).IsEqualTo("!unjoined:example.org");

        await Assert.That(byId["!unseen:example.org"].IsReplaced).IsFalse();
        await Assert.That(byId["!unseen:example.org"].ReplacementRoomId).IsNull();
    }

    [Test]
    public async Task RestrictedJoinRule_CreateAndUpdateRoom()
    {
        using var context = new MatrixTestContext();
        await context.Process(Sync([Room("!r:example.org"), SpaceWith()]));
        var room = context.Room("!r:example.org");
        var space = context.Client.Spaces.Single();

        context.Send = async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("m.room.join_rules"))
            {
                var body = await req.Content!.ReadAsStringAsync();
                await context.Process(Sync([Joined("!r:example.org", [State("$jr", "m.room.join_rules", "", body)])]));
                return MatrixTestContext.Json("""{"event_id":"$jr"}""");
            }
            return MatrixTestContext.Json("""{"room_id":"!created:example.org"}""");
        };

        await Assert.ThrowsAsync<ArgumentException>(() => room.SetJoinRuleAsync(JoinRule.Restricted));
        await room.SetJoinRuleAsync(JoinRule.Restricted, [space.RoomId]);
        await Assert.That(room.JoinRule).IsEqualTo(JoinRule.Restricted);
        await Assert.That(room.AllowedRoomIds.Single()).IsEqualTo(space.RoomId);

        var creating = context.Client.CreateRoomAsync("Deck", joinRule: JoinRule.Restricted, allowedRoomIds: [space.RoomId]);
        for (var i = 0; i < 100 && context.Requests.Count < 2; i++)
            await Task.Delay(20);
        await context.Process(Sync([Joined("!created:example.org", [Create("$cc", isSpace: false), Name("Deck")])]));
        await creating;
        using var createBody = JsonDocument.Parse(context.Requests[1].Body!);
        var joinState = createBody.RootElement.GetProperty("initial_state").EnumerateArray()
            .Single(e => e.GetProperty("type").GetString() == "m.room.join_rules");
        await Assert.That(joinState.GetProperty("content").GetProperty("join_rule").GetString()).IsEqualTo("restricted");
        await Assert.That(joinState.GetProperty("content").GetProperty("allow")[0].GetProperty("room_id").GetString()).IsEqualTo(SpaceId);
    }
}
