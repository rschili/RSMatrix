using RSMatrix.Models;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class PresenceTests
{
    [Test, MatrixDataSource]
    public async Task PresenceAndStatus_ReachOthersAndOurselves_AndAwayStaysAcrossSyncs(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var (aliceName, alice) = await server.RegisterClientAsync("alice");
        var (_, bob) = await server.RegisterClientAsync("bob");
        var room = await alice.CreateRoomAsync("Presence", joinRule: JoinRule.Public, cancellationToken: server.CancellationToken);
        var bobRoom = await bob.JoinRoomAsync(room.RoomId.Full, server.CancellationToken);

        // Bob's messages wake both syncs on Continuwuity, where presence alone can wait for the long poll to expire.
        await alice.SetStatusMessageAsync("lunch", server.CancellationToken);
        await bobRoom.SendMessageAsync("Lunch break?");
        await ReceiveUpdateAsync<PresenceChanged>(alice, c => c.User == alice.CurrentUser && c.User.StatusMessage == "lunch",
            server.CancellationToken);
        var aliceAtBob = (await ReceiveUpdateAsync<PresenceChanged>(bob,
            c => c.User.UserId.Equals(alice.CurrentUser.UserId) && c.User.StatusMessage == "lunch", server.CancellationToken)).User;
        await Assert.That(aliceAtBob.Presence).IsEqualTo(Presence.Online);

        // The status text stays when only the presence changes.
        await alice.SetPresenceAsync(Presence.Unavailable, server.CancellationToken);
        await bobRoom.SendMessageAsync("See you later");
        await ReceiveUpdateAsync<PresenceChanged>(bob, c => c.User == aliceAtBob && c.User.Presence == Presence.Unavailable,
            server.CancellationToken);
        await Assert.That(aliceAtBob.StatusMessage).IsEqualTo("lunch");

        // Synapse puts Alice online when she sends a message, and her next sync makes her away again.
        var sent = await room.SendMessageAsync("still away");
        await ReceiveAsync(bob, sent, server.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), server.CancellationToken);
        await Assert.That(aliceAtBob.Presence).IsEqualTo(Presence.Unavailable);

        // A new device knows the status text from the start.
        var second = await server.LoginClientAsync(aliceName);
        await Assert.That(second.CurrentUser.StatusMessage).IsEqualTo("lunch");
    }
}
