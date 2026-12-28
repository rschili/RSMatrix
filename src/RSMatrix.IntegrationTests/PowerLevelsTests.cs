using RSMatrix.Models;
using RSMatrix.Http;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class PowerLevelsTests
{
    [Test, MatrixDataSource]
    public async Task CreatedRoom_GivesTheCreatorEverything_AndAPromotionReachesTheOtherMember(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var bobId = UserId.Parse($"@{bobName}:localhost");

        var room = await alice.CreateRoomAsync("Book club", topic: "Monthly reads", invite: [bobId],
            cancellationToken: server.CancellationToken);
        await Assert.That(alice.Rooms).Contains(room);
        await Assert.That(room.Name).IsEqualTo("Book club");
        await Assert.That(room.IsEncrypted).IsFalse();
        await Assert.That(room.Permissions.ChangePowerLevels).IsTrue();
        await Assert.That(room.PowerLevels.GetRole(alice.CurrentUser.UserId)).IsIn([RoomRole.Admin, RoomRole.Creator]);

        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;
        await Assert.That(bobsRoom.Permissions.SendMessages).IsTrue();
        await Assert.That(bobsRoom.Permissions.ChangePowerLevels).IsFalse();
        await Assert.That(bobsRoom.PowerLevels.GetRole(bobId)).IsEqualTo(RoomRole.User);

        await room.SetPowerLevelsAsync(room.PowerLevels with { Users = room.PowerLevels.Users.SetItem(bobId, 50) },
            server.CancellationToken);
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.PowerLevels, server.CancellationToken);
        await Assert.That(bobsRoom.PowerLevels.GetRole(bobId)).IsEqualTo(RoomRole.Moderator);
        await Assert.That(bobsRoom.Permissions.DeleteOthersMessages).IsTrue();

        var refused = await Assert.ThrowsAsync<MatrixResponseException>(() => bobsRoom.SetPowerLevelsAsync(
            bobsRoom.PowerLevels with { Users = bobsRoom.PowerLevels.Users.SetItem(bobId, 100) }, server.CancellationToken));
        await Assert.That(refused!.ErrorCode).IsEqualTo("M_FORBIDDEN");
    }

    [Test, MatrixDataSource]
    public async Task PublicRoom_CanBeJoinedThroughItsAddress_WhichCantBeTakenTwice(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        var alias = $"open-{aliceName}";

        var room = await alice.CreateRoomAsync("Open room", alias: alias, joinRule: JoinRule.Public, cancellationToken: server.CancellationToken);
        var joined = await bob.JoinRoomAsync($"#{alias}:localhost", server.CancellationToken);
        await Assert.That(joined.RoomId).IsEqualTo(room.RoomId);

        var taken = await Assert.ThrowsAsync<MatrixResponseException>(() =>
            alice.CreateRoomAsync("Another room", alias: alias, joinRule: JoinRule.Public, cancellationToken: server.CancellationToken));
        await Assert.That(taken!.ErrorCode).IsEqualTo("M_ROOM_IN_USE");
    }
}
