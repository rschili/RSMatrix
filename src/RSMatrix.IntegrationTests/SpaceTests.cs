using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class SpaceTests
{
    [Test, MatrixDataSource]
    public async Task SpaceInviteJoinAndChildren_ComeAsUpdates_AndFillTheFirstSync(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var invite = new[] { $"@{bobName}:localhost" };

        var roomCreated = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", name = "General", invite });
        var roomId = roomCreated.GetProperty("room_id").GetString()!;
        await AcceptInviteAsync(bob, roomId, server.CancellationToken);
        var room = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Full == roomId, server.CancellationToken)).Room;

        var spaceCreated = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", name = "Brigade", invite, creation_content = new { type = "m.space" } });
        var spaceId = spaceCreated.GetProperty("room_id").GetString()!;
        var spaceInvite = await ReceiveUpdateAsync<Request>(bob, r => r.Value is RoomInvite i && i.RoomId.Full == spaceId, server.CancellationToken);
        var inviteValue = (RoomInvite)spaceInvite.Value!;
        await Assert.That(inviteValue.IsSpace).IsTrue();
        await inviteValue.AcceptAsync(server.CancellationToken);

        var joined = await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Full == spaceId, server.CancellationToken);
        var space = joined.Room;
        await Assert.That(joined.Change).IsEqualTo(RoomChange.Members);
        await Assert.That(space.IsSpace).IsTrue();
        await Assert.That(space.DisplayName).IsEqualTo("Brigade");
        await Assert.That(bob.Spaces.Single()).IsEqualTo(space);
        await Assert.That(bob.Rooms.Single()).IsEqualTo(room);

        var childPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(spaceId)}/state/m.space.child/{Uri.EscapeDataString(roomId)}";
        await LocalHomeserver.RequestAsync(alice, childPath, HttpMethod.Put, new { via = new[] { "localhost" } });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == space && c.Change == RoomChange.Children, server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == RoomChange.Spaces, server.CancellationToken);
        await Assert.That(space.ChildRooms.Single()).IsEqualTo(room);
        await Assert.That(room.Spaces.Single()).IsEqualTo(space);

        // Another device of Bob gets the space and its rooms from its first sync.
        var secondDevice = await server.LoginClientAsync(bobName);
        var seen = secondDevice.Spaces.Single();
        await Assert.That(seen.RoomId.Full).IsEqualTo(spaceId);
        await Assert.That(seen.ChildRooms.Single().RoomId.Full).IsEqualTo(roomId);
        await Assert.That(secondDevice.Rooms.Single().RoomId.Full).IsEqualTo(roomId);

        await LocalHomeserver.RequestAsync(alice, childPath, HttpMethod.Put, new { });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == RoomChange.Spaces, server.CancellationToken);
        await Assert.That(space.ChildRooms).IsEmpty();
        await Assert.That(room.Spaces).IsEmpty();

        var bobRaw = await server.LoginAsync(bobName);
        await LocalHomeserver.RequestAsync(bobRaw, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(spaceId)}/leave", HttpMethod.Post, new { });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == space && c.Change == RoomChange.Members, server.CancellationToken);
        await Assert.That(space.IsJoined).IsFalse();
        await Assert.That(bob.Spaces).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task CreateNestedSpace_BrowseAndJoinRestrictedRoom(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var ct = server.CancellationToken;
        var alice = await server.LoginClientAsync(await server.RegisterUserAsync("alice"));
        var bob = await server.LoginClientAsync(await server.RegisterUserAsync("bob"));

        var root = await alice.CreateSpaceAsync("Nein", joinRule: JoinRule.Public, cancellationToken: ct);
        var sub = await alice.CreateSpaceAsync("Piratenbucht", joinRule: JoinRule.Public, cancellationToken: ct);
        await Assert.That(root.PowerLevels.EventsDefault).IsEqualTo(100);
        await Assert.That(sub.PowerLevels.EventsDefault).IsEqualTo(100);
        var restricted = await alice.CreateRoomAsync("bruecke", joinRule: JoinRule.Restricted,
            allowedRoomIds: [root.RoomId], cancellationToken: ct);
        await root.AddChildAsync(sub.RoomId, cancellationToken: ct);
        await sub.AddChildAsync(restricted.RoomId, suggested: true, cancellationToken: ct);

        await Assert.That(root.Subspaces.Single()).IsEqualTo(sub);
        await Assert.That(sub.Spaces.Single()).IsEqualTo(root);
        await Assert.That(sub.ChildRooms.Single()).IsEqualTo(restricted);

        await bob.JoinRoomAsync(root.RoomId.Full, ct);
        var bobRoot = bob.Spaces.Single(s => s.RoomId.Equals(root.RoomId));
        var page = await bobRoot.BrowseSpaceAsync(maxDepth: 2, cancellationToken: ct);
        var subEntry = page.Rooms.Single(e => e.Room.RoomId.Equals(sub.RoomId));
        var roomEntry = page.Rooms.Single(e => e.Room.RoomId.Equals(restricted.RoomId));
        await Assert.That(subEntry.Room.IsSpace).IsTrue();
        await Assert.That(roomEntry.IsSuggested).IsTrue();
        await Assert.That(roomEntry.ParentSpaceId).IsEqualTo(sub.RoomId);

        await subEntry.JoinAsync(ct);
        await roomEntry.JoinAsync(ct);
        await Assert.That(bobRoot.Subspaces.Single().RoomId).IsEqualTo(sub.RoomId);
        await Assert.That(bobRoot.Subspaces.Single().ChildRooms.Single().RoomId).IsEqualTo(restricted.RoomId);

        await sub.RemoveChildAsync(restricted.RoomId, ct);
        await Assert.That(sub.ChildRooms).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task SpaceHierarchy_PagesWithSuggestedFilter_RestrictedJoinRuleChanges_AndExternalChild(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var ct = server.CancellationToken;
        var alice = await server.LoginClientAsync(await server.RegisterUserAsync("alice"));
        var bob = await server.LoginClientAsync(await server.RegisterUserAsync("bob"));

        var root = await alice.CreateSpaceAsync("Root", joinRule: JoinRule.Public, cancellationToken: ct);
        var sub = await alice.CreateSpaceAsync("Sub", joinRule: JoinRule.Public, cancellationToken: ct);
        var plain = await alice.CreateRoomAsync("Plain", joinRule: JoinRule.Public, cancellationToken: ct);
        var suggested = await alice.CreateRoomAsync("Suggested", joinRule: JoinRule.Public, cancellationToken: ct);
        var bobsRoom = await bob.CreateRoomAsync("BobsRoom", joinRule: JoinRule.Public, cancellationToken: ct);

        // Changing join rules to Restricted and KnockRestricted updates JoinRule and AllowedRoomIds.
        await plain.SetJoinRuleAsync(JoinRule.Restricted, [root.RoomId], ct);
        await Assert.That(plain.JoinRule).IsEqualTo(JoinRule.Restricted);
        await Assert.That(plain.AllowedRoomIds.Single()).IsEqualTo(root.RoomId);

        await plain.SetJoinRuleAsync(JoinRule.KnockRestricted, [root.RoomId], ct);
        await Assert.That(plain.JoinRule).IsEqualTo(JoinRule.KnockRestricted);
        await Assert.That(plain.AllowedRoomIds.Single()).IsEqualTo(root.RoomId);

        // Alice can add Bob's room to her space even without permission to set m.space.parent inside Bob's room.
        await alice.JoinRoomAsync(bobsRoom.RoomId.Full, ct);
        await root.AddChildAsync(sub.RoomId, cancellationToken: ct);
        await root.AddChildAsync(bobsRoom.RoomId, cancellationToken: ct);
        await sub.AddChildAsync(plain.RoomId, suggested: false, cancellationToken: ct);
        await sub.AddChildAsync(suggested.RoomId, suggested: true, cancellationToken: ct);
        await Assert.That(root.ChildRooms.Select(r => r.RoomId)).Contains(bobsRoom.RoomId);

        // Follow any continuation tokens and check the child links across the whole hierarchy.
        await bob.JoinRoomAsync(root.RoomId.Full, ct);
        var all = new List<SpaceDirectoryEntry>();
        var page = await bob.BrowseSpaceAsync(root.RoomId, maxDepth: 2, limit: 1, cancellationToken: ct);
        all.AddRange(page.Rooms);
        while (page.HasMore)
        {
            page = await page.GetNextAsync(ct);
            all.AddRange(page.Rooms);
        }
        await Assert.That(all.Select(e => e.Room.RoomId)).IsEquivalentTo([sub.RoomId, bobsRoom.RoomId, plain.RoomId, suggested.RoomId]);
        var suggestedEntry = all.Single(e => e.Room.RoomId.Equals(suggested.RoomId));
        await Assert.That(suggestedEntry.ParentSpaceId).IsEqualTo(sub.RoomId);
        await Assert.That(suggestedEntry.IsSuggested).IsTrue();
        await Assert.That(suggestedEntry.Via).IsNotEmpty();
        var plainEntry = all.Single(e => e.Room.RoomId.Equals(plain.RoomId));
        await Assert.That(plainEntry.ParentSpaceId).IsEqualTo(sub.RoomId);
        await Assert.That(plainEntry.IsSuggested).IsFalse();

        // suggestedOnly follows only suggested m.space.child links, so querying sub returns suggested and skips plain.
        var suggestedPage = await bob.BrowseSpaceAsync(sub.RoomId, suggestedOnly: true, cancellationToken: ct);
        await Assert.That(suggestedPage.Rooms.Single().Room.RoomId).IsEqualTo(suggested.RoomId);
    }
}
