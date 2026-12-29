using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class PinnedMessagesTests
{
    [Test, MatrixDataSource]
    public async Task PinAndUnpin_ReachesTheOtherMember_AndANewLogin(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var (aliceName, alice) = await server.RegisterClientAsync("alice");
        var (_, bob) = await server.RegisterClientAsync("bob");
        var bobId = bob.CurrentUser.UserId;

        var room = await alice.CreateRoomAsync("Pinned room", invite: [bobId], cancellationToken: server.CancellationToken);
        await Assert.That(room.Permissions.PinMessages).IsTrue();

        await AcceptInviteAsync(bob, room.RoomId.Full, server.CancellationToken);
        var bobsRoom = (await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room.RoomId.Equals(room.RoomId), server.CancellationToken)).Room;
        await Assert.That(bobsRoom.Permissions.PinMessages).IsFalse();

        var firstId = await room.SendMessageAsync("First important note", cancellationToken: server.CancellationToken);
        var secondId = await room.SendMessageAsync("Second important note", cancellationToken: server.CancellationToken);
        var secondMessage = (await ReceiveUpdateAsync<NewMessage>(alice, m => m.Message.Id == secondId, server.CancellationToken)).Message;

        await room.PinMessageAsync(firstId, server.CancellationToken);
        await secondMessage.PinAsync(server.CancellationToken);
        await Assert.That(room.PinnedMessageIds).IsEquivalentTo([firstId, secondId]);

        while (!bobsRoom.PinnedMessageIds.SequenceEqual([firstId, secondId]))
            await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.PinnedMessages, server.CancellationToken);
        var loaded = await bobsRoom.GetMessageAsync(firstId, server.CancellationToken);
        await Assert.That(loaded?.Body).IsEqualTo("First important note");

        await room.UnpinMessageAsync(firstId, server.CancellationToken);
        await Assert.That(room.PinnedMessageIds).IsEquivalentTo([secondId]);

        while (!bobsRoom.PinnedMessageIds.SequenceEqual([secondId]))
            await ReceiveUpdateAsync<RoomChanged>(bob, c => c.Room == bobsRoom && c.Change == RoomChange.PinnedMessages, server.CancellationToken);
        await Assert.That(bobsRoom.PinnedMessageIds).IsEquivalentTo([secondId]);

        var aliceAgain = await server.LoginClientAsync(aliceName);
        await Assert.That(aliceAgain.Rooms.Single(r => r.RoomId.Equals(room.RoomId)).PinnedMessageIds).IsEquivalentTo([secondId]);
    }
}
