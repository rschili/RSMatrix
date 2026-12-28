using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class DirectRoomTests
{
    [Test, MatrixDataSource]
    public async Task AcceptingADirectInvite_RecordsItInMDirect_ForEveryDevice(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginAsync(aliceName, displayName: "Alice");
        var bob = await server.LoginClientAsync(bobName);

        var created = await LocalHomeserver.RequestAsync(alice, "/_matrix/client/v3/createRoom", HttpMethod.Post,
            new { preset = "trusted_private_chat", is_direct = true, invite = new[] { $"@{bobName}:localhost" } });
        var roomId = created.GetProperty("room_id").GetString()!;
        await AcceptInviteAsync(bob, roomId, server.CancellationToken);
        // The join and the m.direct change can come in one sync or two.
        var room = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Full == roomId && c.Room.IsDirect,
            server.CancellationToken)).Room;

        var bobRaw = await server.LoginAsync(bobName);
        var directPath = $"/_matrix/client/v3/user/{Uri.EscapeDataString($"@{bobName}:localhost")}/account_data/m.direct";
        var direct = await LocalHomeserver.RequestAsync(bobRaw, directPath, HttpMethod.Get);
        await Assert.That(direct.GetProperty($"@{aliceName}:localhost")[0].GetString()).IsEqualTo(roomId);

        var secondDevice = await server.LoginClientAsync(bobName, server.StoreRoot, crossSign: false);
        await Assert.That(secondDevice.Rooms.Single().IsDirect).IsTrue();
        await secondDevice.DisposeAsync();

        var resumed = await server.ResumeClientAsync(bobName, server.StoreRoot, crossSign: false);
        var partnerId = resumed.Rooms.Single().DirectUserId;
        await Assert.That(partnerId?.Full).IsEqualTo($"@{aliceName}:localhost");
        var partner = await resumed.GetUserAsync(partnerId!, server.CancellationToken);
        await Assert.That(partner?.ProfileName).IsEqualTo("Alice");

        await LocalHomeserver.RequestAsync(bobRaw, directPath, HttpMethod.Put, new { });
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == room && c.Change == RoomChange.Direct, server.CancellationToken);
        await Assert.That(room.IsDirect).IsFalse();
    }

    [Test, MatrixDataSource]
    public async Task GetOrCreate_StartsAPlainDirectChat_AndFindsItAgain(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.GetOrCreateDirectRoomAsync(bobId!, server.CancellationToken);
        await Assert.That(room.IsDirect).IsTrue();
        await Assert.That(room.IsEncrypted).IsFalse();
        await Assert.That(alice.Rooms).Contains(room);

        var invite = await ReceiveUpdateAsync<Request>(bob, r => r.Value is RoomInvite i && i.RoomId.Full == room.RoomId.Full, server.CancellationToken);
        await Assert.That(((RoomInvite)invite.Value!).IsDirect).IsTrue();

        await Assert.That(await alice.GetOrCreateDirectRoomAsync(bobId!, server.CancellationToken)).IsEqualTo(room);
    }

    [Test, MatrixDataSource]
    public async Task EnableEncryption_TurnsPlainDirectChatEncrypted_AndExchangesEncryptedMessages(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName, Path.Combine(server.StoreRoot, "alice"));
        var bob = await server.LoginClientAsync(bobName, Path.Combine(server.StoreRoot, "bob"));
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var aliceRoom = await alice.GetOrCreateDirectRoomAsync(bobId!, server.CancellationToken);
        await Assert.That(aliceRoom.IsEncrypted).IsFalse();
        await Assert.That(aliceRoom.Permissions.EnableEncryption).IsTrue();

        await AcceptInviteAsync(bob, aliceRoom.RoomId.Full, server.CancellationToken);
        var bobRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Full == aliceRoom.RoomId.Full,
            server.CancellationToken)).Room;
        await Assert.That(bobRoom.IsEncrypted).IsFalse();

        await aliceRoom.EnableEncryptionAsync(server.CancellationToken);
        await Assert.That(aliceRoom.IsEncrypted).IsTrue();

        if (!bobRoom.IsEncrypted)
            await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobRoom && c.Change == RoomChange.Encryption, server.CancellationToken);
        await Assert.That(bobRoom.IsEncrypted).IsTrue();

        await aliceRoom.SendMessageAsync("now encrypted", cancellationToken: server.CancellationToken);
        var received = await ReceiveUpdateAsync<NewMessage>(bob, m => m.Message.Room == bobRoom, server.CancellationToken);
        await Assert.That(received.Message.IsEncrypted).IsTrue();
        await Assert.That(received.Message.Body).IsEqualTo("now encrypted");
    }
}
