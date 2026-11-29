using RSMatrix.Models;
using RSMatrix.Http;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class PowerLevelsTests
{
    [Test]
    public async Task CreatedRoom_GivesTheCreatorEverything_AndAPromotionReachesTheOtherMember()
    {
        await using var server = new LocalHomeserver();
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.CreateRoomAsync("Book club", topic: "Monthly reads", invite: [bobId!],
            cancellationToken: server.CancellationToken);
        await Assert.That(alice.Rooms).Contains(room);
        await Assert.That(room.Name).IsEqualTo("Book club");
        await Assert.That(room.IsEncrypted).IsFalse();
        await Assert.That(room.Permissions.ChangePowerLevels).IsTrue();
        await Assert.That(room.PowerLevels.GetRole(alice.CurrentUser.UserId.Full)).IsIn([RoomRole.Admin, RoomRole.Creator]);

        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;
        await Assert.That(bobsRoom.Permissions.SendMessages).IsTrue();
        await Assert.That(bobsRoom.Permissions.ChangePowerLevels).IsFalse();
        await Assert.That(bobsRoom.PowerLevels.GetRole(bobId!.Full)).IsEqualTo(RoomRole.User);

        await room.SetPowerLevelsAsync(room.PowerLevels with { Users = room.PowerLevels.Users.SetItem(bobId.Full, 50) },
            server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.PowerLevels, server.CancellationToken);
        await Assert.That(bobsRoom.PowerLevels.GetRole(bobId.Full)).IsEqualTo(RoomRole.Moderator);
        await Assert.That(bobsRoom.Permissions.DeleteOthersMessages).IsTrue();

        var refused = await Assert.ThrowsAsync<MatrixResponseException>(() => bobsRoom.SetPowerLevelsAsync(
            bobsRoom.PowerLevels with { Users = bobsRoom.PowerLevels.Users.SetItem(bobId.Full, 100) }, server.CancellationToken));
        await Assert.That(refused!.ErrorCode).IsEqualTo("M_FORBIDDEN");
    }

    [Test]
    public async Task PublicRoom_CanBeJoinedThroughItsAddress_WhichCantBeTakenTwice()
    {
        await using var server = new LocalHomeserver();
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var alias = $"open-{aliceName}";

        var room = await alice.CreateRoomAsync("Open room", alias: alias, isPublic: true, cancellationToken: server.CancellationToken);
        var joined = await bob.JoinRoomAsync($"#{alias}:localhost", server.CancellationToken);
        await Assert.That(joined.RoomId).IsEqualTo(room.RoomId);

        var taken = await Assert.ThrowsAsync<MatrixResponseException>(() =>
            alice.CreateRoomAsync("Another room", alias: alias, isPublic: true, cancellationToken: server.CancellationToken));
        await Assert.That(taken!.ErrorCode).IsEqualTo("M_ROOM_IN_USE");
    }
}
