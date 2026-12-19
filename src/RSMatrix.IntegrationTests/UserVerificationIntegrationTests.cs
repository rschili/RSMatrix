using RSMatrix.Models;

namespace RSMatrix.IntegrationTests;

/// <summary>
/// End-to-end user-to-user emoji verification between two live RSMatrix clients against Synapse, covering fresh DM
/// creation + invite join, encrypted DM verification, and cross-device visibility of uploaded user-signing signatures.
/// </summary>
public class UserVerificationIntegrationTests
{
    [Test]
    public async Task TwoUsers_VerifyEachOther_AcrossFreshDm_AndSignatureVisibleOnSecondDevice()
    {
        await using var server = new LocalHomeserver();
        var aliceUser = await server.RegisterUserAsync("alice");
        var bobUser = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceUser, Path.Combine(server.StoreRoot, "alice"));
        var bob = await server.LoginClientAsync(bobUser, Path.Combine(server.StoreRoot, "bob"));
        var ct = server.CancellationToken;

        // No prior DM exists: Alice initiates verification, which creates a DM and invites Bob.
        await using var aliceVerif = await alice.VerifyUserAsync(bob.CurrentUser.UserId, ct);

        // Bob receives the DM invite, joins it, and receives Alice's UserVerificationRequest from the room timeline.
        var bobRequest = await AcceptInviteAndWaitForUserVerificationAsync(bob, alice.CurrentUser.UserId, ct);
        await using var bobVerif = await bobRequest.AcceptAsync(ct);

        var aliceEmojisTask = aliceVerif.GetEmojisAsync(ct);
        var bobEmojisTask = bobVerif.GetEmojisAsync(ct);
        await Task.WhenAll(aliceEmojisTask, bobEmojisTask);

        var aliceEmojis = await aliceEmojisTask;
        var bobEmojis = await bobEmojisTask;
        await Assert.That(aliceEmojis.Count).IsEqualTo(7);
        await Assert.That(aliceEmojis).IsEquivalentTo(bobEmojis);

        await Task.WhenAll(aliceVerif.ConfirmAsync(ct), bobVerif.ConfirmAsync(ct));

        await Assert.That(alice.GetUserIfExists(bob.CurrentUser.UserId)?.IsVerified).IsTrue();
        await Assert.That(bob.GetUserIfExists(alice.CurrentUser.UserId)?.IsVerified).IsTrue();

        // A second verified device of Alice sees Bob as verified through Synapse's stored user-signing signature.
        var aliceSecond = await server.LoginClientAsync(aliceUser, Path.Combine(server.StoreRoot, "alice-2"));
        var sharedDm = aliceSecond.Rooms.First(r => r.IsDirect);
        await sharedDm.EnableEncryptionAsync(ct);
        await sharedDm.SendMessageAsync("hello from second device", cancellationToken: ct);
        await Assert.That(aliceSecond.GetUserIfExists(bob.CurrentUser.UserId)?.IsVerified).IsTrue();
    }

    [Test]
    public async Task TwoUsers_VerifyEachOther_InAnEncryptedDirectRoom()
    {
        await using var server = new LocalHomeserver();
        var aliceUser = await server.RegisterUserAsync("alice");
        var bobUser = await server.RegisterUserAsync("bob");
        var alice = await server.LoginClientAsync(aliceUser, Path.Combine(server.StoreRoot, "alice"));
        var bob = await server.LoginClientAsync(bobUser, Path.Combine(server.StoreRoot, "bob"));
        var ct = server.CancellationToken;

        // Establish an encrypted DM first.
        var dm = await alice.GetOrCreateDirectRoomAsync(bob.CurrentUser.UserId, ct);
        await dm.EnableEncryptionAsync(ct);
        await AcceptDirectInviteAsync(bob, dm.RoomId, ct);
        await dm.SendMessageAsync("warmup", cancellationToken: ct);

        await using var aliceVerif = await alice.VerifyUserAsync(bob.CurrentUser.UserId, ct);
        var bobRequest = await WaitForUserVerificationRequestAsync(bob, alice.CurrentUser.UserId, ct);
        await using var bobVerif = await bobRequest.AcceptAsync(ct);

        var aliceEmojis = await aliceVerif.GetEmojisAsync(ct);
        var bobEmojis = await bobVerif.GetEmojisAsync(ct);
        await Assert.That(aliceEmojis).IsEquivalentTo(bobEmojis);

        await Task.WhenAll(aliceVerif.ConfirmAsync(ct), bobVerif.ConfirmAsync(ct));

        await Assert.That(alice.GetUserIfExists(bob.CurrentUser.UserId)?.IsVerified).IsTrue();
        await Assert.That(bob.GetUserIfExists(alice.CurrentUser.UserId)?.IsVerified).IsTrue();
    }

    private static async Task<UserVerificationRequest> AcceptInviteAndWaitForUserVerificationAsync(MatrixClient client,
        MatrixId fromUserId, CancellationToken ct)
    {
        await foreach (var update in client.Updates.ReadAllAsync(ct))
        {
            if (update.Value is Request { Value: RoomInvite invite } && invite.From.User.UserId.Equals(fromUserId))
                await invite.AcceptAsync(ct);
            else if (update.Value is Request { Value: UserVerificationRequest req } && req.From.User.UserId.Equals(fromUserId))
                return req;
        }
        throw new InvalidOperationException("Updates ended before UserVerificationRequest arrived.");
    }

    private static async Task AcceptDirectInviteAsync(MatrixClient client, MatrixId roomId, CancellationToken ct)
    {
        await foreach (var update in client.Updates.ReadAllAsync(ct))
        {
            if (update.Value is Request { Value: RoomInvite invite } && invite.RoomId.Equals(roomId))
            {
                await invite.AcceptAsync(ct);
                return;
            }
        }
        throw new InvalidOperationException("Updates ended before RoomInvite arrived.");
    }

    private static async Task<UserVerificationRequest> WaitForUserVerificationRequestAsync(MatrixClient client,
        MatrixId fromUserId, CancellationToken ct)
    {
        await foreach (var update in client.Updates.ReadAllAsync(ct))
        {
            if (update.Value is Request { Value: UserVerificationRequest req } && req.From.User.UserId.Equals(fromUserId))
                return req;
        }
        throw new InvalidOperationException("Updates ended before UserVerificationRequest arrived.");
    }
}
