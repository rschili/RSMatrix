using System.Text.Json;
using RSMatrix.Models;
using static RSMatrix.Tests.MessageUpdateTests;

namespace RSMatrix.Tests;

public class RoomDiscoveryTests
{
    private const string RoomId = "!room:example.org";

    private static string JoinRuleEvent(string id, string value)
        => Event(id, "m.room.join_rules", $$"""{"join_rule":"{{value}}"}""", "@alice:example.org", extra: ""","state_key":"" """);

    private static string PowerLevels(long ownLevel, long invite = 0, long kick = 50, long? joinRules = null)
    {
        var events = joinRules is { } jr ? $$""","events":{"m.room.join_rules":{{jr}}}""" : "";
        return Event("$pl", "m.room.power_levels",
            $$$"""{"users":{"@bot:example.org":{{{ownLevel}}}},"invite":{{{invite}}},"kick":{{{kick}}},"state_default":50{{{events}}}}""",
            "@alice:example.org", extra: ""","state_key":"" """);
    }

    private static string MemberEvent(string id, string userId, string membership, string? displayName = null, string? reason = null)
    {
        var fields = new List<string> { $$""" "membership":"{{membership}}" """.Trim() };
        if (displayName != null)
            fields.Add($$""" "displayname":"{{displayName}}" """.Trim());
        if (reason != null)
            fields.Add($$""" "reason":"{{reason}}" """.Trim());
        return Event(id, "m.room.member", "{" + string.Join(",", fields) + "}", userId, extra: $$""","state_key":"{{userId}}" """);
    }

    private static string RoomSync(string[]? state = null, string[]? timeline = null)
        => $$"""{"next_batch":"next","rooms":{"join":{"{{RoomId}}":{"state":{"events":[{{string.Join(",", state ?? [])}}]},"timeline":{"events":[{{string.Join(",", timeline ?? [])}}]"""
            + "}}}}}";

    private static string Stripped(string type, string stateKey, string content, string sender = "@alice:example.org")
        => $$"""{"type":"{{type}}","state_key":"{{stateKey}}","sender":"{{sender}}","content":{{content}}}""";

    private static string KnockSync(string roomId, params string[] events)
        => $$"""{"next_batch":"next","rooms":{"knock":{"{{roomId}}":{"knock_state":{"events":[{{string.Join(",", events)}}]""" + "}}}}}";

    private static async Task<MatrixTestContext> SyncedAsync(params string[] state)
    {
        var context = new MatrixTestContext();
        await context.Process(RoomSync(state: state));
        context.ReadUpdates();
        return context;
    }

    [Test]
    [Arguments("public", JoinRule.Public)]
    [Arguments("invite", JoinRule.Invite)]
    [Arguments("knock", JoinRule.Knock)]
    [Arguments("restricted", JoinRule.Restricted)]
    [Arguments("knock_restricted", JoinRule.KnockRestricted)]
    [Arguments("private", JoinRule.Invite)]
    [Arguments("org.example.custom", JoinRule.Invite)]
    public async Task JoinRule_ReadsStateEvent(string value, JoinRule expected)
    {
        using var context = await SyncedAsync(JoinRuleEvent("$jr", value));

        await Assert.That(context.Room().JoinRule).IsEqualTo(expected);
    }

    [Test]
    public async Task JoinRule_WithoutStateEvent_DefaultsToInvite()
    {
        using var context = await SyncedAsync();

        await Assert.That(context.Room().JoinRule).IsEqualTo(JoinRule.Invite);
    }

    [Test]
    public async Task JoinRule_Change_ComesAsRoomChange()
    {
        using var context = await SyncedAsync(JoinRuleEvent("$jr", "invite"));

        await context.Process(RoomSync(timeline: [JoinRuleEvent("$jr2", "knock")]));

        var changes = context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().Select(c => c.Change).ToList();
        await Assert.That(changes).IsEquivalentTo([RoomChange.JoinRule]);
        await Assert.That(context.Room().JoinRule).IsEqualTo(JoinRule.Knock);
    }

    [Test]
    [Arguments(50L, true)]
    [Arguments(49L, false)]
    public async Task ChangeJoinRulesPermission_FollowsStateEventLevel(long ownLevel, bool expected)
    {
        using var context = await SyncedAsync(PowerLevels(ownLevel, joinRules: 50));

        await Assert.That(context.Room().Permissions.ChangeJoinRules).IsEqualTo(expected);
    }

    [Test]
    public async Task SetJoinRule_SendsStateEvent_AndWaitsForSync()
    {
        using var context = await SyncedAsync(JoinRuleEvent("$jr", "invite"));
        var room = context.Room();

        var setting = room.SetJoinRuleAsync(JoinRule.Knock);
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await Assert.That(setting.IsCompleted).IsFalse();
        await context.Process(RoomSync(timeline: [JoinRuleEvent("$jr2", "knock")]));
        await setting;

        await Assert.That(context.Requests.Single()).IsEqualTo(
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/state/m.room.join_rules/", """{"join_rule":"knock"}"""));
    }

    [Test]
    public async Task SetJoinRule_ToCurrentValue_SendsNothing()
    {
        using var context = await SyncedAsync(JoinRuleEvent("$jr", "public"));

        await context.Room().SetJoinRuleAsync(JoinRule.Public);

        await Assert.That(context.Requests).IsEmpty();
    }

    [Test]
    public async Task SetJoinRule_RejectsRestrictedWithoutAllowConditions()
    {
        using var context = await SyncedAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => context.Room().SetJoinRuleAsync(JoinRule.Restricted));
        await Assert.ThrowsAsync<ArgumentException>(() => context.Room().SetJoinRuleAsync(JoinRule.KnockRestricted));
    }

    [Test]
    public async Task GetRoomPreview_ParsesSummary_AndForwardsViaServers()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""
            {
                "room_id": "!cheese:example.org",
                "name": "Cheese Club",
                "topic": "Aged cheddar",
                "avatar_url": "mxc://example.org/cheese",
                "canonical_alias": "#cheese:example.org",
                "num_joined_members": 42,
                "world_readable": true,
                "guest_can_join": false,
                "join_rule": "knock_restricted",
                "room_type": "m.space",
                "encryption": "m.megolm.v1.aes-sha2",
                "membership": "knock",
                "allowed_room_ids": ["!parent:example.org"]
            }
            """));

        var preview = await context.Client.GetRoomPreviewAsync("https://matrix.to/#/%23cheese:example.org?via=one.org&via=two.org");

        await Assert.That(context.Requests.Single().Path)
            .IsEqualTo("/_matrix/client/v1/room_summary/%23cheese%3Aexample.org?via=one.org&via=two.org");
        await Assert.That(preview.RoomId.Full).IsEqualTo("!cheese:example.org");
        await Assert.That(preview.DisplayName).IsEqualTo("Cheese Club");
        await Assert.That(preview.Topic).IsEqualTo("Aged cheddar");
        await Assert.That(preview.AvatarUrl).IsEqualTo("mxc://example.org/cheese");
        await Assert.That(preview.CanonicalAlias?.Full).IsEqualTo("#cheese:example.org");
        await Assert.That(preview.MemberCount).IsEqualTo(42);
        await Assert.That(preview.JoinRule).IsEqualTo(JoinRule.KnockRestricted);
        await Assert.That(preview.IsSpace).IsTrue();
        await Assert.That(preview.IsWorldReadable).IsTrue();
        await Assert.That(preview.IsEncrypted).IsTrue();
        await Assert.That(preview.Membership).IsEqualTo(Membership.Knock);
        await Assert.That(preview.AllowedRoomIds.Select(id => id.Full).ToList()).IsEquivalentTo(["!parent:example.org"]);
    }

    [Test]
    public async Task GetRoomPreview_OmittedJoinRuleDefaultsToPublic()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""
            {
                "room_id": "!plain:example.org",
                "canonical_alias": "#plain:example.org",
                "num_joined_members": 5,
                "world_readable": false,
                "guest_can_join": false
            }
            """));

        var preview = await context.Client.GetRoomPreviewAsync("#plain:example.org");

        await Assert.That(preview.JoinRule).IsEqualTo(JoinRule.Public);
        await Assert.That(preview.DisplayName).IsEqualTo("#plain:example.org");
        await Assert.That(preview.IsEncrypted).IsFalse();
        await Assert.That(preview.Membership).IsNull();
        await Assert.That(preview.IsSpace).IsFalse();
    }

    [Test]
    [Arguments("#club:remote.org:8448", "%23club%3Aremote.org%3A8448?via=remote.org%3A8448")]
    [Arguments("!club:remote.org", "%21club%3Aremote.org")]
    [Arguments("https://matrix.to/#/!club?via=other.org", "%21club?via=other.org")]
    public async Task GetRoomPreview_InfersRouteOnlyFromAliasesWithoutExplicitServers(string target, string expected)
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"room_id":"!club:remote.org"}"""));

        await context.Client.GetRoomPreviewAsync(target);

        await Assert.That(context.Requests.Single().Path).IsEqualTo($"/_matrix/client/v1/room_summary/{expected}");
    }

    [Test]
    public async Task GetRoomPreview_RejectsInvalidInput()
    {
        using var context = new MatrixTestContext();

        await Assert.ThrowsAsync<ArgumentException>(() => context.Client.GetRoomPreviewAsync("@alice:example.org"));
    }

    [Test]
    public async Task GetPublicRooms_AppliesFiltersAndPagesForward()
    {
        using var context = new MatrixTestContext();
        var call = 0;
        context.Send = (_, _) =>
        {
            call++;
            return Task.FromResult(MatrixTestContext.Json(call == 1
                ? """
                  {
                      "chunk": [
                          {"room_id": "!a:example.org", "name": "Alpha", "num_joined_members": 12, "world_readable": false, "guest_can_join": false}
                      ],
                      "next_batch": "page2",
                      "total_room_count_estimate": 2
                  }
                  """
                : """
                  {
                      "chunk": [
                          {"room_id": "!b:example.org", "name": "Beta", "join_rule": "knock", "room_type": "m.space", "num_joined_members": 3, "world_readable": true, "guest_can_join": false}
                      ],
                      "total_room_count_estimate": 2
                  }
                  """));
        };

        var page1 = await context.Client.BrowseRoomDirectoryAsync(searchTerm: "test", server: "remote.org", kind: RoomDirectoryKind.Rooms, limit: 10);
        await Assert.That(page1.Rooms.Count).IsEqualTo(1);
        await Assert.That(page1.Rooms[0].JoinRule).IsEqualTo(JoinRule.Public);
        await Assert.That(page1.Rooms[0].IsEncrypted).IsNull();
        await Assert.That(page1.Rooms[0].Membership).IsNull();
        await Assert.That(page1.TotalEstimate).IsEqualTo(2);
        await Assert.That(page1.HasMore).IsTrue();

        var page2 = await page1.GetNextAsync();
        await Assert.That(page2.Rooms.Count).IsEqualTo(1);
        await Assert.That(page2.Rooms[0].JoinRule).IsEqualTo(JoinRule.Knock);
        await Assert.That(page2.Rooms[0].IsSpace).IsTrue();
        await Assert.That(page2.HasMore).IsFalse();
        await Assert.ThrowsAsync<InvalidOperationException>(() => page2.GetNextAsync());

        await Assert.That(context.Requests[0].Path).IsEqualTo("/_matrix/client/v3/publicRooms?server=remote.org");
        using var body1 = JsonDocument.Parse(context.Requests[0].Body!);
        await Assert.That(body1.RootElement.GetProperty("limit").GetInt32()).IsEqualTo(10);
        await Assert.That(body1.RootElement.GetProperty("filter").GetProperty("generic_search_term").GetString()).IsEqualTo("test");
        var roomTypes = body1.RootElement.GetProperty("filter").GetProperty("room_types");
        await Assert.That(roomTypes.GetArrayLength()).IsEqualTo(1);
        await Assert.That(roomTypes[0].ValueKind).IsEqualTo(JsonValueKind.Null);

        using var body2 = JsonDocument.Parse(context.Requests[1].Body!);
        await Assert.That(body2.RootElement.GetProperty("since").GetString()).IsEqualTo("page2");
    }

    [Test]
    public async Task BrowseRoomDirectory_SpacesKind_SendsSpaceRoomType()
    {
        using var context = new MatrixTestContext();
        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"chunk":[]}"""));

        await context.Client.BrowseRoomDirectoryAsync(kind: RoomDirectoryKind.Spaces);

        await Assert.That(context.Requests.Single().Path).IsEqualTo("/_matrix/client/v3/publicRooms");
        using var body = JsonDocument.Parse(context.Requests.Single().Body!);
        await Assert.That(body.RootElement.GetProperty("filter").GetProperty("room_types")[0].GetString()).IsEqualTo("m.space");
    }

    [Test]
    public async Task KnockAndWithdraw_UpdatesKnockedRoomsAndEmitsChange()
    {
        using var context = new MatrixTestContext();
        await context.Process("""{"next_batch":"s1"}""");
        context.ReadUpdates();

        context.Send = (_, _) => Task.FromResult(MatrixTestContext.Json("""{"room_id":"!knock:example.org"}"""));

        var knocking = context.Client.KnockAsync("https://matrix.to/#/%23club:example.org?via=example.org", reason: "Let me in");
        for (var i = 0; i < 100 && context.Requests.Count == 0; i++)
            await Task.Delay(20);
        await Assert.That(knocking.IsCompleted).IsFalse();

        await context.Process(KnockSync("!knock:example.org",
            Stripped("m.room.name", "", """{"name":"Club"}"""),
            Stripped("m.room.topic", "", """{"topic":"Members only"}"""),
            Stripped("m.room.encryption", "", """{"algorithm":"m.megolm.v1.aes-sha2"}""")));

        var knocked = await knocking;
        await Assert.That(knocked.RoomId.Full).IsEqualTo("!knock:example.org");
        await Assert.That(knocked.DisplayName).IsEqualTo("Club");
        await Assert.That(knocked.Topic).IsEqualTo("Members only");
        await Assert.That(knocked.IsEncrypted).IsTrue();
        await Assert.That(context.Client.KnockedRooms.Count).IsEqualTo(1);
        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<KnockedRoomsChanged>().Count()).IsEqualTo(1);
        await Assert.That(context.Requests[0]).IsEqualTo(
            ("/_matrix/client/v3/knock/%23club%3Aexample.org?via=example.org", """{"reason":"Let me in"}"""));

        var withdrawing = knocked.WithdrawAsync();
        for (var i = 0; i < 100 && context.Requests.Count < 2; i++)
            await Task.Delay(20);
        await Assert.That(withdrawing.IsCompleted).IsFalse();

        await context.Process("""{"next_batch":"s3","rooms":{"leave":{"!knock:example.org":{}}}}""");
        await withdrawing;

        await Assert.That(context.Client.KnockedRooms).IsEmpty();
        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<KnockedRoomsChanged>().Count()).IsEqualTo(1);
        await Assert.That(context.Requests[1]).IsEqualTo(("/_matrix/client/v3/rooms/%21knock%3Aexample.org/leave", "{}"));
    }

    [Test]
    public async Task KnockAcceptedWithInvite_RemovesFromKnockedRooms()
    {
        using var context = new MatrixTestContext();
        await context.Process(KnockSync("!knock:example.org", Stripped("m.room.name", "", """{"name":"Club"}""")));
        await Assert.That(context.Client.KnockedRooms.Count).IsEqualTo(1);
        await Assert.That(context.ReadUpdates()).IsEmpty();

        await context.Process("""{"next_batch":"s2","rooms":{"invite":{"!knock:example.org":{"invite_state":{"events":[{"type":"m.room.member","state_key":"@bot:example.org","sender":"@alice:example.org","content":{"membership":"invite"}}]}}}}}""");

        await Assert.That(context.Client.KnockedRooms).IsEmpty();
        var updates = context.ReadUpdates().Select(u => u.Value).ToList();
        await Assert.That(updates.OfType<KnockedRoomsChanged>().Count()).IsEqualTo(1);
        await Assert.That(updates.OfType<Request>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task JoinRequest_DeliveredToModerator_AcceptInvites_DeclineKicks()
    {
        using var context = await SyncedAsync(
            JoinRuleEvent("$jr", "knock"),
            PowerLevels(ownLevel: 50, invite: 50, kick: 50));

        await context.Process(RoomSync(timeline: [MemberEvent("$k1", "@bob:example.org", "knock", "Bob", "Please add me")]));

        var request = (Request)context.ReadUpdates().Single(u => u.Value is Request).Value!;
        var joinRequest = (JoinRequest)request.Value!;
        await Assert.That(joinRequest.Room.RoomId.Full).IsEqualTo(RoomId);
        await Assert.That(joinRequest.From.User.UserId.Full).IsEqualTo("@bob:example.org");
        await Assert.That(joinRequest.From.DisplayName).IsEqualTo("Bob");
        await Assert.That(joinRequest.Reason).IsEqualTo("Please add me");

        await joinRequest.AcceptAsync();
        await joinRequest.DeclineAsync("Not right now");

        await Assert.That(context.Requests.Skip(1).ToList()).IsEquivalentTo([
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/invite", """{"user_id":"@bob:example.org"}"""),
            ("/_matrix/client/v3/rooms/%21room%3Aexample.org/kick", """{"user_id":"@bob:example.org","reason":"Not right now"}"""),
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0L, 0L, 50L)]   // can invite, cannot kick
    [Arguments(50L, 100L, 50L)] // can kick, cannot invite
    public async Task JoinRequest_NotDeliveredWithoutBothInviteAndKickPermissions(long ownLevel, long inviteLevel, long kickLevel)
    {
        using var context = await SyncedAsync(
            JoinRuleEvent("$jr", "knock"),
            PowerLevels(ownLevel, invite: inviteLevel, kick: kickLevel));

        await context.Process(RoomSync(timeline: [MemberEvent("$k1", "@bob:example.org", "knock", "Bob")]));

        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<Request>()).IsEmpty();
    }

    [Test]
    public async Task JoinRequest_DeduplicatesSameKnockEvent_AndRedeliversAfterLeave()
    {
        using var context = await SyncedAsync(
            JoinRuleEvent("$jr", "knock"),
            PowerLevels(ownLevel: 50, invite: 50, kick: 50));

        await context.Process(RoomSync(timeline: [MemberEvent("$k1", "@bob:example.org", "knock", "Bob")]));
        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<Request>().Count()).IsEqualTo(1);

        // Same knock event re-sent in a limited sync state does not duplicate the request.
        await context.Process(RoomSync(state: [MemberEvent("$k1", "@bob:example.org", "knock", "Bob")]));
        await Assert.That(context.ReadUpdates().Select(u => u.Value).OfType<Request>()).IsEmpty();

        // After Bob retracts and knocks again with a new event, the moderator gets a fresh request.
        await context.Process(RoomSync(timeline: [MemberEvent("$l1", "@bob:example.org", "leave", "Bob")]));
        context.ReadUpdates();
        await context.Process(RoomSync(timeline: [MemberEvent("$k2", "@bob:example.org", "knock", "Bob", "Trying again")]));

        var request = context.ReadUpdates().Select(u => u.Value).OfType<Request>().Single();
        await Assert.That(((JoinRequest)request.Value!).Reason).IsEqualTo("Trying again");
    }

    [Test]
    public async Task JoinRequest_LoadedOnFirstSync_ViaMembersEndpoint()
    {
        using var context = new MatrixTestContext();
        context.Send = (request, _) =>
        {
            if (request.RequestUri!.PathAndQuery == "/_matrix/client/v3/rooms/%21room%3Aexample.org/members?membership=knock")
                return Task.FromResult(MatrixTestContext.Json($$"""{"chunk":[{{MemberEvent("$k1", "@bob:example.org", "knock", "Bob", "Hi")}}]}"""));
            return Task.FromResult(MatrixTestContext.Json("{}"));
        };

        await context.Process(RoomSync(state: [
            JoinRuleEvent("$jr", "knock"),
            PowerLevels(ownLevel: 50, invite: 50, kick: 50),
        ]));

        var request = (JoinRequest)((Request)context.ReadUpdates().Single(u => u.Value is Request).Value!).Value!;
        await Assert.That(request.From.User.UserId.Full).IsEqualTo("@bob:example.org");
        await Assert.That(request.Reason).IsEqualTo("Hi");
    }
}
