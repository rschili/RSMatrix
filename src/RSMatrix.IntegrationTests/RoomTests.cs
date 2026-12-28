using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class RoomTests
{
    [Test, MatrixDataSource]
    public async Task FirstSync_FillsRooms_ThenChangesComeAsUpdates(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var carolName = await server.RegisterUserAsync("carol");
        var alice = await server.LoginAsync(aliceName, displayName: "Alice");
        var bobRaw = await server.LoginAsync(bobName);

        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", invite = new[] { $"@{bobName}:localhost" } });
        var roomId = created.GetProperty("room_id").GetString()!;
        var roomPath = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId)}";
        await LocalHomeserver.RequestAsync(bobRaw, $"{roomPath}/join", HttpMethod.Post, new { });

        var bob = await server.LoginClientAsync(bobName);

        var room = bob.Rooms.Single();
        await Assert.That(room.RoomId.Full).IsEqualTo(roomId);
        await Assert.That(room.Name).IsNull();
        await Assert.That(room.DisplayName).IsEqualTo("Alice");
        await Assert.That(room.JoinedMemberCount).IsEqualTo(2);
        await Assert.That(bob.Updates.TryRead(out _)).IsFalse();

        async Task ChangeAsync(string type, object content, RoomChange expected)
        {
            await LocalHomeserver.RequestAsync(alice, $"{roomPath}/state/{type}/", HttpMethod.Put, content);
            await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == expected, server.CancellationToken);
        }

        await ChangeAsync("m.room.name", new { name = "Lounge" }, RoomChange.Name);
        await Assert.That(room.DisplayName).IsEqualTo("Lounge");
        await ChangeAsync("m.room.topic", new { topic = "Chat about things" }, RoomChange.Topic);
        await Assert.That(room.Topic).IsEqualTo("Chat about things");
        await ChangeAsync("m.room.avatar", new { url = "mxc://localhost/avatar" }, RoomChange.Avatar);
        await Assert.That(room.AvatarUrl).IsEqualTo("mxc://localhost/avatar");

        await LocalHomeserver.RequestAsync(alice, $"{roomPath}/invite", HttpMethod.Post, new { user_id = $"@{carolName}:localhost" });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == RoomChange.Members, server.CancellationToken);
        await Assert.That(room.InvitedMemberCount).IsEqualTo(1);

        var members = await room.GetMembersAsync(server.CancellationToken);
        await Assert.That(members.Select(m => (m.User.UserId.Localpart.ToString(), m.Membership))).IsEquivalentTo([
            (aliceName, (Membership?)Membership.Join), (bobName, Membership.Join), (carolName, Membership.Invite)]);

        await ChangeAsync("m.room.encryption", new { algorithm = "m.megolm.v1.aes-sha2" }, RoomChange.Encryption);
        await Assert.That(room.IsEncrypted).IsTrue();

        await LocalHomeserver.RequestAsync(alice, $"{roomPath}/kick", HttpMethod.Post, new { user_id = $"@{bobName}:localhost" });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == RoomChange.Members, server.CancellationToken);
        await Assert.That(room.IsJoined).IsFalse();
        await Assert.That(bob.Rooms).IsEmpty();
    }

    [Test, MatrixDataSource]
    public async Task JoiningLater_ComesAsOneMembersChange(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);

        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "private_chat", name = "Workshop", topic = "Tools", invite = new[] { $"@{bobName}:localhost" } });
        var roomId = created.GetProperty("room_id").GetString()!;
        await AcceptInviteAsync(bob, roomId, server.CancellationToken);

        var joined = await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Full == roomId, server.CancellationToken);
        await Assert.That(joined.Change).IsEqualTo(RoomChange.Members);
        await Assert.That(joined.Room.IsJoined).IsTrue();
        await Assert.That(joined.Room.DisplayName).IsEqualTo("Workshop");
        await Assert.That(joined.Room.Topic).IsEqualTo("Tools");
        await Assert.That(bob.Rooms.Select(r => r.RoomId.Full)).Contains(roomId);
        await Assert.That(bob.Updates.TryRead(out var extra) && extra.Value is RoomChanged).IsFalse();
    }

    [Test, MatrixDataSource]
    public async Task Leaving_ForgetsTheRoom(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var alice = await server.LoginClientAsync(aliceName);
        var aliceRaw = await server.LoginAsync(aliceName);
        var leftOnly = await alice.CreateRoomAsync("Left only", cancellationToken: server.CancellationToken);
        var forgotten = await alice.CreateRoomAsync("Forgotten", cancellationToken: server.CancellationToken);

        await forgotten.LeaveAsync(server.CancellationToken);
        await Assert.That(forgotten.IsJoined).IsFalse();

        await LocalHomeserver.RequestAsync(aliceRaw, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(leftOnly.RoomId.Full)}/leave",
            HttpMethod.Post, new { });

        var filter = Uri.EscapeDataString("""{"room":{"include_leave":true}}""");
        var sync = await LocalHomeserver.RequestAsync(aliceRaw, $"/_matrix/client/v3/sync?filter={filter}", HttpMethod.Get);
        var leftRoomIds = sync.GetProperty("rooms").GetProperty("leave").EnumerateObject().Select(room => room.Name).ToList();
        await Assert.That(leftRoomIds).IsEquivalentTo([leftOnly.RoomId.Full]);
    }

    [Test, MatrixDataSource]
    public async Task UpgradedRoom_NamesItsReplacement_AndJoiningItHidesTheOldRoom(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);

        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "public_chat", name = "Workshop" });
        var oldRoomId = created.GetProperty("room_id").GetString()!;
        var oldRoom = await bob.JoinRoomAsync(oldRoomId, server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == oldRoom && c.Change == RoomChange.Members, server.CancellationToken);

        var upgraded = await LocalHomeserver.RequestAsync(alice, $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(oldRoomId)}/upgrade",
            HttpMethod.Post, new { new_version = "11" });
        var newRoomId = upgraded.GetProperty("replacement_room").GetString()!;

        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == oldRoom && c.Change == RoomChange.Replaced, server.CancellationToken);
        await Assert.That(oldRoom.ReplacementRoomId!.Full).IsEqualTo(newRoomId);
        await Assert.That(oldRoom.IsReplaced).IsFalse();
        // The power level change can arrive in a later sync than the tombstone.
        if (oldRoom.Permissions.SendMessages)
            await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == oldRoom && c.Change == RoomChange.PowerLevels, server.CancellationToken);
        await Assert.That(oldRoom.Permissions.SendMessages).IsFalse();

        var newRoom = await oldRoom.JoinReplacementRoomAsync(server.CancellationToken);

        await Assert.That(newRoom.RoomId.Full).IsEqualTo(newRoomId);
        await Assert.That(newRoom.DisplayName).IsEqualTo("Workshop");
        await Assert.That(oldRoom.IsReplaced).IsTrue();
        await Assert.That(bob.Rooms).IsEquivalentTo([newRoom]);
    }
}
