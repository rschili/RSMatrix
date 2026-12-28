using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class HistoryVisibilityTests
{
    [Test, MatrixDataSource]
    public async Task ChangedSetting_ReachesTheOtherMember_AndANewLogin(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var aliceName = await server.RegisterUserAsync("alice");
        var bobName = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceName);
        var bob = await server.LoginClientAsync(bobName);
        UserId.TryParse($"@{bobName}:localhost", out var bobId);

        var room = await alice.CreateRoomAsync("Book club", invite: [bobId!], cancellationToken: server.CancellationToken);
        await Assert.That(room.HistoryVisibility).IsEqualTo(HistoryVisibility.Invited);
        await Assert.That(room.Permissions.ChangeHistoryVisibility).IsTrue();

        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;
        await Assert.That(bobsRoom.Permissions.ChangeHistoryVisibility).IsFalse();

        await room.SetHistoryVisibilityAsync(HistoryVisibility.Joined, server.CancellationToken);
        await Assert.That(room.HistoryVisibility).IsEqualTo(HistoryVisibility.Joined);
        await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.HistoryVisibility, server.CancellationToken);
        await Assert.That(bobsRoom.HistoryVisibility).IsEqualTo(HistoryVisibility.Joined);

        var aliceAgain = await server.LoginClientAsync(aliceName);
        await Assert.That(aliceAgain.Rooms.Single(r => r.RoomId.Equals(room.RoomId)).HistoryVisibility).IsEqualTo(HistoryVisibility.Joined);
    }
}
