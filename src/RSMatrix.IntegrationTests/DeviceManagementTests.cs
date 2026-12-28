using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.IntegrationTests;

public class DeviceManagementTests
{
    [Test, MatrixDataSource]
    public async Task Devices_AreListedWithTheirState_RenamedAndSignedOutWithThePassword(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var user = await server.RegisterUserAsync("frank");
        var storeRoot = server.StoreRoot;
        var first = await server.LoginClientAsync(user, Path.Combine(storeRoot, "first"), $"FIRST{Guid.NewGuid():N}");
        var verifiedDevice = $"VERIFIED{Guid.NewGuid():N}";
        await server.LoginClientAsync(user, Path.Combine(storeRoot, "verified"), verifiedDevice);
        var unverifiedDevice = $"UNVERIFIED{Guid.NewGuid():N}";
        await server.LoginClientAsync(user, Path.Combine(storeRoot, "unverified"), unverifiedDevice, crossSign: false);

        var devices = await first.GetDevicesAsync();
        await Assert.That(devices[0].IsCurrent).IsTrue();
        await Assert.That(devices[0].IsVerified).IsTrue();
        await Assert.That(devices[0].LastSeen).IsNotNull();
        await Assert.That(devices.Single(d => d.DeviceId == verifiedDevice).IsVerified).IsTrue();
        await Assert.That(devices.Single(d => d.DeviceId == unverifiedDevice).IsVerified).IsFalse();

        await first.RenameDeviceAsync(unverifiedDevice, "Old laptop");
        devices = await first.GetDevicesAsync();
        await Assert.That(devices.Single(d => d.DeviceId == unverifiedDevice).DisplayName).IsEqualTo("Old laptop");

        await Assert.That(async () => await first.DeleteDeviceAsync(unverifiedDevice, "wrong-password"))
            .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");
        await first.DeleteDeviceAsync(unverifiedDevice, LocalHomeserver.Password);
        devices = await first.GetDevicesAsync();
        await Assert.That(devices.Select(d => d.DeviceId)).DoesNotContain(unverifiedDevice);
        await Assert.That(devices.Select(d => d.DeviceId)).Contains(verifiedDevice);
    }

    [Test, MatrixDataSource]
    public async Task ChangePassword_ChangesThePassword_AndSignsOutOtherDevices(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var user = await server.RegisterUserAsync("pwuser");
        var first = await server.LoginClientAsync(user, Path.Combine(server.StoreRoot, "first"), $"FIRST{Guid.NewGuid():N}");
        var otherDevice = $"OTHER{Guid.NewGuid():N}";
        await server.LoginClientAsync(user, Path.Combine(server.StoreRoot, "other"), otherDevice);

        await Assert.That(first.Capabilities.ChangePassword).IsTrue();
        await Assert.That(async () => await first.ChangePasswordAsync("wrong-password", "new-test-password-123"))
            .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");

        const string newPassword = "new-test-password-123";
        await first.ChangePasswordAsync(LocalHomeserver.Password, newPassword, signOutOtherDevices: true);

        var devices = await first.GetDevicesAsync();
        await Assert.That(devices.Select(d => d.DeviceId)).DoesNotContain(otherDevice);

        var fullUserId = first.CurrentUser.UserId.Full;
        await using var relogin = await MatrixClient.LoginAsync(fullUserId, newPassword,
            deviceId: $"RELOGIN{Guid.NewGuid():N}", homeserver: server.BaseUri);
        await Assert.That(relogin.CurrentUser.UserId.Full).IsEqualTo(fullUserId);
    }

    [Test, MatrixDataSource]
    public async Task BlockInvites_RejectsInvitesWithMInviteBlocked_UntilUnblocked(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var alice = await server.RegisterUserAsync("invblocka");
        var bob = await server.RegisterUserAsync("invblockb");
        var aliceClient = await server.LoginClientAsync(alice);
        var bobClient = await server.LoginClientAsync(bob);

        await Assert.That(aliceClient.Capabilities.BlockInvites).IsTrue();
        await Assert.That(aliceClient.InvitesBlocked).IsFalse();

        await aliceClient.SetInvitesBlockedAsync(true);
        await Assert.That(aliceClient.InvitesBlocked).IsTrue();

        var room = await bobClient.CreateRoomAsync("Invite Block Test");
        var aliceId = aliceClient.CurrentUser.UserId;
        var error = await Assert.That(async () => await room.InviteAsync(aliceId)).Throws<MatrixResponseException>();
        await Assert.That(error!.ErrorCode).IsEqualTo("M_INVITE_BLOCKED");

        await aliceClient.SetInvitesBlockedAsync(false);
        await Assert.That(aliceClient.InvitesBlocked).IsFalse();

        await room.InviteAsync(aliceId);
    }
}
