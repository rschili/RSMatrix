using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class SpaceTests
{
    [Test]
    public async Task SpaceInviteJoinAndChildren_ComeAsUpdates_AndFillTheFirstSync()
    {
        await using var server = new LocalHomeserver();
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
        await Assert.That(((RoomInvite)spaceInvite.Value!).IsSpace).IsTrue();
        await spaceInvite.AcceptAsync(server.CancellationToken);

        var joined = await ReceiveUpdateAsync<SpaceChanged>(bob, c => c.Space.RoomId.Full == spaceId, server.CancellationToken);
        var space = joined.Space;
        await Assert.That(joined.Change).IsEqualTo(SpaceChange.Members);
        await Assert.That(space.DisplayName).IsEqualTo("Brigade");
        await Assert.That(bob.Spaces.Single()).IsEqualTo(space);
        await Assert.That(bob.Rooms.Single()).IsEqualTo(room);

        var childPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(spaceId)}/state/m.space.child/{Uri.EscapeDataString(roomId)}";
        await LocalHomeserver.RequestAsync(alice, childPath, HttpMethod.Put, new { via = new[] { "localhost" } });
        await ReceiveUpdateAsync<SpaceChanged>(bob, c => c.Space == space && c.Change == SpaceChange.Rooms, server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == RoomChange.Spaces, server.CancellationToken);
        await Assert.That(space.Rooms.Single()).IsEqualTo(room);
        await Assert.That(room.Spaces.Single()).IsEqualTo(space);

        // Another device of Bob gets the space and its rooms from its first sync.
        var secondDevice = await server.LoginClientAsync(bobName);
        var seen = secondDevice.Spaces.Single();
        await Assert.That(seen.RoomId.Full).IsEqualTo(spaceId);
        await Assert.That(seen.Rooms.Single().RoomId.Full).IsEqualTo(roomId);
        await Assert.That(secondDevice.Rooms.Single().RoomId.Full).IsEqualTo(roomId);

        await LocalHomeserver.RequestAsync(alice, childPath, HttpMethod.Put, new { });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == RoomChange.Spaces, server.CancellationToken);
        await Assert.That(space.Rooms).IsEmpty();
        await Assert.That(room.Spaces).IsEmpty();

        var bobRaw = await server.LoginAsync(bobName);
        await LocalHomeserver.RequestAsync(bobRaw, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(spaceId)}/leave", HttpMethod.Post, new { });
        await ReceiveUpdateAsync<SpaceChanged>(bob, c => c.Space == space && c.Change == SpaceChange.Members, server.CancellationToken);
        await Assert.That(space.IsJoined).IsFalse();
        await Assert.That(bob.Spaces).IsEmpty();
    }
}
