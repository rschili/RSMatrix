using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RSMatrix.Http;
using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class RoomManagementTests
{
    private const string RoomId = "!room:example.org";

    private static string State(string id, string type, string content)
        => Event(id, type, content, "@alice:example.org", extra: ""","state_key":"" """);

    private static string RoomSync(string[]? state = null, string[]? timeline = null, string roomId = RoomId)
        => $$"""{"next_batch":"next","rooms":{"join":{"{{roomId}}":{"state":{"events":[{{string.Join(",", state ?? [])}}]},"timeline":{"events":[{{string.Join(",", timeline ?? [])}}]"""
            + "}}}}}";

    private static async Task<MatrixTestContext> SyncedAsync(params string[] state)
    {
        var context = new MatrixTestContext();
        await context.Process(RoomSync(state: state));
        context.ReadUpdates();
        return context;
    }

    private static async Task WaitForRequestsAsync(MatrixTestContext context, int count = 1)
    {
        for (var i = 0; i < 100 && context.Requests.Count < count; i++)
            await Task.Delay(20);
    }

    [Test]
    public async Task RoomVersion_ReadsCreateEvent_AndDefaultsToOne()
    {
        using var v11 = await SyncedAsync(State("$c", "m.room.create", """{"room_version":"11"}"""));
        await Assert.That(v11.Room().RoomVersion).IsEqualTo("11");

        using var legacy = await SyncedAsync(State("$c", "m.room.create", """{"creator":"@alice:example.org"}"""));
        await Assert.That(legacy.Room().RoomVersion).IsEqualTo("1");

        using var missing = await SyncedAsync();
        await Assert.That(missing.Room().RoomVersion).IsEqualTo("1");
    }

    [Test]
    public async Task Permissions_ReadManagementStateLevels()
    {
        var powerLevels = State("$pl", "m.room.power_levels", """
            {
                "users": {"@bot:example.org": 50},
                "state_default": 50,
                "events": {
                    "m.room.name": 25,
                    "m.room.topic": 50,
                    "m.room.avatar": 75,
                    "m.room.canonical_alias": 50,
                    "m.room.tombstone": 100
                }
            }
            """);
        using var context = await SyncedAsync(powerLevels);

        var p = context.Room().Permissions;
        await Assert.That(p.ChangeName).IsTrue();
        await Assert.That(p.ChangeTopic).IsTrue();
        await Assert.That(p.ChangeAvatar).IsFalse();
        await Assert.That(p.ChangeCanonicalAlias).IsTrue();
        await Assert.That(p.Upgrade).IsFalse();
    }

    [Test]
    public async Task SetName_SendsStateEvent_WaitsForSync_AndClears()
    {
        using var context = await SyncedAsync(State("$n1", "m.room.name", """{"name":"Old"}"""));
        var room = context.Room();

        var setting = room.SetNameAsync("Design");
        await WaitForRequestsAsync(context);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(RoomSync(timeline: [State("$n2", "m.room.name", """{"name":"Design"}""")]));
        await setting;

        await Assert.That(room.Name).IsEqualTo("Design");
        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.name/", """{"name":"Design"}"""));

        // Setting to current value is a no-op.
        await room.SetNameAsync("Design");
        await Assert.That(context.Requests.Count).IsEqualTo(1);

        // Clearing sends an empty string and waits for null.
        var clearing = room.SetNameAsync("   ");
        await WaitForRequestsAsync(context, 2);
        await context.Process(RoomSync(timeline: [State("$n3", "m.room.name", """{"name":""}""")]));
        await clearing;

        await Assert.That(room.Name).IsNull();
        await Assert.That(context.Requests[1].Body).IsEqualTo("""{"name":""}""");
    }

    [Test]
    public async Task SetTopic_SendsStateEvent_WaitsForSync_AndClears()
    {
        using var context = await SyncedAsync();
        var room = context.Room();

        var setting = room.SetTopicAsync("Weekly notes");
        await WaitForRequestsAsync(context);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(RoomSync(timeline: [State("$t1", "m.room.topic", """{"topic":"Weekly notes"}""")]));
        await setting;

        await Assert.That(room.Topic).IsEqualTo("Weekly notes");
        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.topic/", """{"topic":"Weekly notes"}"""));

        var clearing = room.SetTopicAsync(null);
        await WaitForRequestsAsync(context, 2);
        await context.Process(RoomSync(timeline: [State("$t2", "m.room.topic", """{"topic":""}""")]));
        await clearing;

        await Assert.That(room.Topic).IsNull();
        await Assert.That(context.Requests[1].Body).IsEqualTo("""{"topic":""}""");
    }

    [Test]
    public async Task SetAndRemoveAvatar_Uploads_WritesState_AndWaitsForSync()
    {
        using var context = await SyncedAsync();
        context.Send = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/upload", StringComparison.Ordinal))
                return Task.FromResult(MatrixTestContext.Json("""{"content_uri":"mxc://example.org/icon"}"""));
            return Task.FromResult(MatrixTestContext.Json("""{"event_id":"$sent"}"""));
        };
        var room = context.Room();

        using var image = new MemoryStream([1, 2, 3, 4]);
        var setting = room.SetAvatarAsync(image, "image/png", "icon.png");
        await WaitForRequestsAsync(context, 2);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(RoomSync(timeline: [State("$a1", "m.room.avatar", """{"url":"mxc://example.org/icon"}""")]));
        await setting;

        await Assert.That(room.AvatarUrl).IsEqualTo("mxc://example.org/icon");
        await Assert.That(context.Requests[0].Path).StartsWith("/_matrix/media/v3/upload");
        await Assert.That(context.Requests[1]).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.avatar/", """{"url":"mxc://example.org/icon"}"""));

        var removing = room.RemoveAvatarAsync();
        await WaitForRequestsAsync(context, 3);
        await Assert.That(removing.IsCompleted).IsFalse();
        await context.Process(RoomSync(timeline: [State("$a2", "m.room.avatar", "{}")]));
        await removing;

        await Assert.That(room.AvatarUrl).IsNull();
        await Assert.That(context.Requests[2]).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.avatar/", "{}"));

        // Removing again when already null sends nothing.
        await room.RemoveAvatarAsync();
        await Assert.That(context.Requests.Count).IsEqualTo(3);
    }

    [Test]
    public async Task LocalAliases_List_Add_Remove_AndValidate()
    {
        using var context = await SyncedAsync();
        var methods = new List<HttpMethod>();
        context.Send = (request, _) =>
        {
            methods.Add(request.Method);
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(MatrixTestContext.Json("""{"aliases":["#design:example.org","not-an-alias","#notes:example.org"]}"""));
            return Task.FromResult(MatrixTestContext.Json("{}"));
        };
        var room = context.Room();

        var aliases = await room.GetLocalAliasesAsync();
        await Assert.That(aliases.Select(a => a.Full).ToList()).IsEquivalentTo(["#design:example.org", "#notes:example.org"]);
        await Assert.That(context.Requests[0].Path).IsEqualTo("/_matrix/client/v3/rooms/%21room%3Aexample.org/aliases");

        var added = await room.AddAliasAsync("design");
        await Assert.That(added.Full).IsEqualTo("#design:example.org");
        await Assert.That(methods[1]).IsEqualTo(HttpMethod.Put);
        await Assert.That(context.Requests[1]).IsEqualTo(
            ("/_matrix/client/v3/directory/room/%23design%3Aexample.org", """{"room_id":"!room:example.org"}"""));

        await room.RemoveAliasAsync(added);
        await Assert.That(methods[2]).IsEqualTo(HttpMethod.Delete);
        await Assert.That(context.Requests[2].Path).IsEqualTo("/_matrix/client/v3/directory/room/%23design%3Aexample.org");

        await Assert.ThrowsAsync<ArgumentException>(() => room.AddAliasAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => room.AddAliasAsync("#design:example.org"));
        await Assert.ThrowsAsync<ArgumentException>(() => room.RemoveAliasAsync(room.RoomId));
    }

    [Test]
    public async Task SetCanonicalAlias_SendsStateEvent_EmitsChange_AndClears()
    {
        using var context = await SyncedAsync();
        var room = context.Room();
        RoomAlias.TryParse("#design:example.org", out var primary);
        RoomAlias.TryParse("#alt:example.org", out var alt);

        var setting = room.SetCanonicalAliasAsync(primary, [alt!, alt!]);
        await WaitForRequestsAsync(context);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(RoomSync(timeline: [State("$ca1", "m.room.canonical_alias",
            """{"alias":"#design:example.org","alt_aliases":["#alt:example.org"]}""")]));
        await setting;

        await Assert.That(room.CanonicalAlias).IsEqualTo(primary);
        await Assert.That(room.AltAliases.Select(a => a.Full).ToList()).IsEquivalentTo(["#alt:example.org"]);
        var changes = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(changes).Contains(RoomChange.CanonicalAlias);
        await Assert.That(context.Requests[0]).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.canonical_alias/",
                """{"alias":"#design:example.org","alt_aliases":["#alt:example.org"]}"""));

        // Unchanged call sends nothing.
        await room.SetCanonicalAliasAsync(primary, [alt!]);
        await Assert.That(context.Requests.Count).IsEqualTo(1);

        // Clearing both sends empty object and emits CanonicalAlias again.
        var clearing = room.SetCanonicalAliasAsync(null);
        await WaitForRequestsAsync(context, 2);
        await context.Process(RoomSync(timeline: [State("$ca2", "m.room.canonical_alias", "{}")]));
        await clearing;

        await Assert.That(room.CanonicalAlias).IsNull();
        await Assert.That(room.AltAliases).IsEmpty();
        await Assert.That(context.Requests[1].Body).IsEqualTo("{}");
        var clearChanges = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(clearChanges).Contains(RoomChange.CanonicalAlias);

        await Assert.ThrowsAsync<ArgumentException>(() => room.SetCanonicalAliasAsync(room.RoomId));
        await Assert.ThrowsAsync<ArgumentException>(() => room.SetCanonicalAliasAsync(null, [room.RoomId]));
    }

    [Test]
    public async Task DirectoryVisibility_ReadsAndWrites_AndCreateRoomListsInDirectory()
    {
        using var context = await SyncedAsync();
        var methods = new List<HttpMethod>();
        context.Send = (request, _) =>
        {
            methods.Add(request.Method);
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(MatrixTestContext.Json("""{"visibility":"public"}"""));
            if (request.RequestUri!.AbsolutePath.EndsWith("/createRoom", StringComparison.Ordinal))
                return Task.FromResult(MatrixTestContext.Json("""{"room_id":"!created:example.org"}"""));
            return Task.FromResult(MatrixTestContext.Json("{}"));
        };
        var room = context.Room();

        await Assert.That(await room.IsListedInDirectoryAsync()).IsTrue();
        await Assert.That(context.Requests[0].Path).IsEqualTo("/_matrix/client/v3/directory/list/room/%21room%3Aexample.org");

        await room.SetListedInDirectoryAsync(false);
        await Assert.That(methods[1]).IsEqualTo(HttpMethod.Put);
        await Assert.That(context.Requests[1]).IsEqualTo(
            ("/_matrix/client/v3/directory/list/room/%21room%3Aexample.org", """{"visibility":"private"}"""));

        var creating = context.Client.CreateRoomAsync("Public Lounge", joinRule: JoinRule.Public, listInDirectory: true);
        await WaitForRequestsAsync(context, 3);
        await context.Process(RoomSync(state: [State("$cn", "m.room.name", """{"name":"Public Lounge"}""")], roomId: "!created:example.org"));
        var created = await creating;

        await Assert.That(created.RoomId.Full).IsEqualTo("!created:example.org");
        using var doc = JsonDocument.Parse(context.Requests[2].Body!);
        await Assert.That(doc.RootElement.GetProperty("visibility").GetString()).IsEqualTo("public");
        await Assert.That(doc.RootElement.GetProperty("preset").GetString()).IsEqualTo("public_chat");
    }

    [Test]
    public async Task UpgradeRoom_PostsUpgrade_WaitsForReplacement_AndMarksOldReplaced()
    {
        using var context = await SyncedAsync(State("$c1", "m.room.create", """{"room_version":"10"}"""));
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"replacement_room":"!new:example.org"}"""));
        var oldRoom = context.Room();

        var upgrading = oldRoom.UpgradeAsync("11");
        await WaitForRequestsAsync(context);
        await Assert.That(upgrading.IsCompleted).IsFalse();

        // Sync brings both the tombstone in the old room and the joined replacement room.
        await context.Process("""
            {
                "next_batch": "after-upgrade",
                "rooms": {
                    "join": {
                        "!room:example.org": {
                            "timeline": {
                                "events": [
                                    {"event_id":"$tomb","type":"m.room.tombstone","state_key":"","sender":"@bot:example.org","origin_server_ts":10,"content":{"replacement_room":"!new:example.org"}}
                                ]
                            }
                        },
                        "!new:example.org": {
                            "state": {
                                "events": [
                                    {"event_id":"$c2","type":"m.room.create","state_key":"","sender":"@bot:example.org","origin_server_ts":11,"content":{"room_version":"11","predecessor":{"room_id":"!room:example.org"}}}
                                ]
                            },
                            "timeline": {"events": []}
                        }
                    }
                }
            }
            """);

        var replacement = await upgrading;
        await Assert.That(replacement.RoomId.Full).IsEqualTo("!new:example.org");
        await Assert.That(replacement.RoomVersion).IsEqualTo("11");
        await Assert.That(oldRoom.IsReplaced).IsTrue();
        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/upgrade", """{"new_version":"11"}"""));

        await Assert.ThrowsAsync<ArgumentException>(() => oldRoom.UpgradeAsync(" "));
    }

    [Test]
    public async Task Capabilities_ExposesDefaultRoomVersion()
    {
        using var http = new HttpClient();
        var parameters = new HttpClientParameters(http, "https://example.org", "token", NullLogger.Instance, CancellationToken.None);
        UserId.TryParse("@bot:example.org", out var userId);
        var capabilities = new Capabilities
        {
            RoomVersions = new RoomVersionsCapability
            {
                Default = "11",
                Available = new() { ["10"] = "stable", ["11"] = "stable" },
            },
        };
        await using var client = MatrixClient.CreateForTesting(parameters, userId!, capabilities: capabilities);

        await Assert.That(client.Capabilities.DefaultRoomVersion).IsEqualTo("11");
    }

    [Test]
    public async Task Methods_ValidateEnums_AndMatrixIdKinds()
    {
        using var context = new MatrixTestContext();
        var client = context.Client;
        var room = context.Room();
        var roomId = MatrixId.Parse("!other:example.org");
        var userId = UserId.Parse("@alice:example.org");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SetPriorityAsync((RoomPriority)99));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.BrowseRoomDirectoryAsync(kind: (RoomDirectoryKind)99));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SearchMessagesAsync("hi", order: (SearchOrder)99));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.SearchMessagesAsync("hi", order: (SearchOrder)99));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetOrCreateDirectRoomAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => client.IgnoreUserAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => client.UnignoreUserAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => client.NotificationSettings.MuteUserAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => client.NotificationSettings.UnmuteUserAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => room.InviteAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => room.KickAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => room.BanAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => room.UnbanAsync(roomId));
        await Assert.ThrowsAsync<ArgumentException>(() => client.BrowseSpaceAsync(userId));

        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateRoomAsync("Test", invite: [roomId]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateRoomAsync("Test", invite: [null!]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateSpaceAsync("Test", invite: [roomId]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateSpaceAsync("Test", invite: [null!]));
        await Assert.ThrowsAsync<ArgumentException>(() => room.SendMessageAsync("hi", mentions: [roomId]));
        await Assert.ThrowsAsync<ArgumentException>(() => room.SendMessageAsync("hi", mentions: [null!]));
        await Assert.ThrowsAsync<ArgumentException>(() => room.EditMessageAsync("$m", "hi", mentions: [roomId]));
        await Assert.ThrowsAsync<ArgumentException>(() => room.EditMessageAsync("$m", "hi", mentions: [null!]));
        await Assert.ThrowsAsync<ArgumentException>(() => room.EditMessageAsync("$m", MessageKind.Text, "hi", previousMentions: [roomId]));

        await Assert.That(context.Requests).IsEmpty();
    }
}
