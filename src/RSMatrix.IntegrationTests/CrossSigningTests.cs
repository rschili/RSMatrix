using System.Text.Json;
using RSMatrix.Crypto;
using RSMatrix.Http;
using RSMatrix.Models;
using static RSMatrix.IntegrationTests.EncryptionTests;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class CrossSigningTests
{
    [Test]
    public async Task LoggingInCreatesNoKeys_SetUpOnce_AndEveryDeviceWithTheRecoveryKeyIsVerified()
    {
        await using var server = new LocalHomeserver();
        var user = await server.RegisterUserAsync("dana");
        var userId = $"@{user}:localhost";
        var storeRoot = Path.Combine(Path.GetTempPath(), $"rsmatrix-xsign-{Guid.NewGuid():N}");
        try
        {
            var observer = await server.LoginAsync("alice");
            var firstDevice = $"FIRST{Guid.NewGuid():N}";
            var firstStore = Path.Combine(storeRoot, "first");
            var first = await server.LoginClientAsync(user, firstStore, firstDevice, crossSign: false);
            await Assert.That(ReadIssues(first).Count).IsEqualTo(0);
            await Assert.That(first.EncryptionState).IsEqualTo(EncryptionState.AccountNotSetUp);
            await Assert.That(CrossSigning.ReadIdentity(await QueryKeysAsync(observer, userId), userId)).IsNull();

            server.RecoveryKeys[user] = await first.SetUpEncryptionAsync();
            await Assert.That(first.EncryptionState).IsEqualTo(EncryptionState.Operational);
            await Assert.That(async () => await first.SetUpEncryptionAsync())
                .Throws<InvalidOperationException>().WithMessageContaining("already has encryption keys");
            await first.DisposeAsync();
            var identity = await QueryIdentityAsync(observer, userId);
            await Assert.That(await IsCrossSignedAsync(observer, userId, firstDevice)).IsTrue();

            // A signed device restarts without needing the key.
            var restarted = await server.ResumeClientAsync(user, firstStore, crossSign: false);
            await Assert.That(ReadIssues(restarted).Count).IsEqualTo(0);
            await Assert.That(restarted.EncryptionState).IsEqualTo(EncryptionState.Operational);

            var secondDevice = $"SECOND{Guid.NewGuid():N}";
            var second = await server.LoginClientAsync(user, Path.Combine(storeRoot, "second"), secondDevice);
            await Assert.That(ReadIssues(second).Count).IsEqualTo(0);
            await Assert.That(await IsCrossSignedAsync(observer, userId, secondDevice)).IsTrue();
            await Assert.That((await QueryIdentityAsync(observer, userId)).MasterKey).IsEqualTo(identity.MasterKey);

            var thirdDevice = $"THIRD{Guid.NewGuid():N}";
            var third = await server.LoginClientAsync(user, Path.Combine(storeRoot, "third"), thirdDevice, crossSign: false);
            await Assert.That(ReadIssues(third).Count).IsEqualTo(0);
            await Assert.That(third.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
            await Assert.That(await IsCrossSignedAsync(observer, userId, thirdDevice)).IsFalse();

            // An app verifies after logging in, once the user entered the key.
            var wrongKey = SecretStorage.CreateRecoveryKey();
            await Assert.That(async () => await third.VerifyWithRecoveryKeyAsync(wrongKey))
                .Throws<ArgumentException>().WithMessageContaining("does not belong");
            await third.VerifyWithRecoveryKeyAsync(server.RecoveryKeys[user]);
            await Assert.That(third.EncryptionState).IsEqualTo(EncryptionState.Operational);
            await Assert.That(await IsCrossSignedAsync(observer, userId, thirdDevice)).IsTrue();

            await Assert.That(async () => await server.LoginClientAsync(user, Path.Combine(storeRoot, "fourth"),
                recoveryKey: wrongKey))
                .Throws<ArgumentException>().WithMessageContaining("does not belong");
        }
        finally
        {
            if (Directory.Exists(storeRoot))
                Directory.Delete(storeRoot, true);
        }
    }

    [Test]
    public async Task Reset_ReplacesLostRecoveryKey_AndRunningDevicesNoticeAndNeedTheNewOne()
    {
        await using var server = new LocalHomeserver();
        var user = await server.RegisterUserAsync("erin");
        var userId = $"@{user}:localhost";
        var storeRoot = Path.Combine(Path.GetTempPath(), $"rsmatrix-xsign-{Guid.NewGuid():N}");
        try
        {
            var observer = await server.LoginAsync("alice");
            var firstDevice = $"FIRST{Guid.NewGuid():N}";
            var firstStore = Path.Combine(storeRoot, "first");
            var first = await server.LoginClientAsync(user, firstStore, firstDevice);
            var firstKey = server.RecoveryKeys[user];
            var oldMaster = (await QueryIdentityAsync(observer, userId)).MasterKey;

            // The key got lost: a new device can't verify itself and resets the account's keys instead.
            var secondDevice = $"SECOND{Guid.NewGuid():N}";
            var second = await server.LoginClientAsync(user, Path.Combine(storeRoot, "second"), secondDevice, crossSign: false);
            await Assert.That(second.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
            server.RecoveryKeys[user] = await second.ResetEncryptionAsync(LocalHomeserver.Password);
            await Assert.That(second.EncryptionState).IsEqualTo(EncryptionState.Operational);

            await Assert.That(server.RecoveryKeys[user]).IsNotEqualTo(firstKey);
            await Assert.That((await QueryIdentityAsync(observer, userId)).MasterKey).IsNotEqualTo(oldMaster);
            await Assert.That(await IsCrossSignedAsync(observer, userId, secondDevice)).IsTrue();
            await Assert.That(await IsCrossSignedAsync(observer, userId, firstDevice)).IsFalse();

            // The running first device notices, and the new key verifies it again.
            var changed = await ReceiveUpdateAsync<EncryptionChanged>(first, _ => true, server.CancellationToken);
            await Assert.That(changed.State).IsEqualTo(EncryptionState.DeviceNotVerified);
            await Assert.That(first.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
            await first.VerifyWithRecoveryKeyAsync(server.RecoveryKeys[user]);
            await Assert.That(first.EncryptionState).IsEqualTo(EncryptionState.Operational);
            await Assert.That(await IsCrossSignedAsync(observer, userId, firstDevice)).IsTrue();
            // Our own account's change is not reported as another user's changed identity.
            await Assert.That(ReadIssues(first).Any(i => i.Kind == ClientIssueKind.IdentityChanged)).IsFalse();
            await Assert.That(ReadIssues(second).Any(i => i.Kind == ClientIssueKind.IdentityChanged)).IsFalse();
        }
        finally
        {
            if (Directory.Exists(storeRoot))
                Directory.Delete(storeRoot, true);
        }
    }

    [Test]
    public async Task DeviceNotCrossSigned_CanNeitherReadNorBeRead()
    {
        await using var server = new LocalHomeserver();
        var bobUser = await server.RegisterUserAsync("bob");
        var carolUser = await server.RegisterUserAsync("carol");
        var storeRoot = Path.Combine(Path.GetTempPath(), $"rsmatrix-xsign-{Guid.NewGuid():N}");
        try
        {
            var alice = await server.LoginAsync("alice");
            var bob = await server.LoginClientAsync(bobUser, Path.Combine(storeRoot, "bob"));
            var carol = await server.LoginClientAsync(carolUser, Path.Combine(storeRoot, "carol"));
            // Carol's second device has no recovery key, so it stays unsigned.
            var carolUnsigned = await server.LoginClientAsync(carolUser, Path.Combine(storeRoot, "carol-unsigned"),
                crossSign: false);
            await Assert.That(carolUnsigned.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
            var (roomPath, bobRoom) = await CreateEncryptedRoomAsync(alice, bob, [carol, carolUnsigned],
                new { algorithm = "m.megolm.v1.aes-sha2" }, server.CancellationToken);

            var fromBobId = await bobRoom.SendMessageAsync("for signed devices");
            await Assert.That((await ReceiveAsync(carol, fromBobId, server.CancellationToken)).Body).IsEqualTo("for signed devices");
            await Assert.That(ReadIssues(bob).Any(i => i.Kind == ClientIssueKind.RoomKeyNotShared && i.Message.Contains("not cross-signed"))).IsTrue();

            var pingId = await SendPlaintextAsync(alice, roomPath, "ping");
            var ping = await ReceiveAsync(carolUnsigned, pingId, server.CancellationToken);
            var unreadable = ReadIssues(carolUnsigned).Single(i => i.EventId == fromBobId);
            await Assert.That(unreadable.Kind).IsEqualTo(ClientIssueKind.DecryptionFailed);
            await Assert.That(unreadable.Message.Contains("m.unverified")).IsTrue();

            var fromUnsignedId = await ping.Room.SendMessageAsync("from an unsigned device");
            var secondPingId = await SendPlaintextAsync(alice, roomPath, "second ping");
            await ReceiveAsync(bob, secondPingId, server.CancellationToken);
            var refused = ReadIssues(bob).Single(i => i.EventId == fromUnsignedId);
            await Assert.That(refused.Kind).IsEqualTo(ClientIssueKind.DecryptionFailed);
            await Assert.That(refused.Message.Contains("not cross-signed")).IsTrue();
        }
        finally
        {
            if (Directory.Exists(storeRoot))
                Directory.Delete(storeRoot, true);
        }
    }

    private static async Task<JsonElement> QueryKeysAsync(HttpClientParameters observer, string userId)
        => await LocalHomeserver.RequestAsync(observer, "/_matrix/client/v3/keys/query", HttpMethod.Post,
            new Dictionary<string, object> { ["device_keys"] = new Dictionary<string, string[]> { [userId] = [] } });

    private static async Task<UserIdentity> QueryIdentityAsync(HttpClientParameters observer, string userId)
        => CrossSigning.ReadIdentity(await QueryKeysAsync(observer, userId), userId)
           ?? throw new InvalidOperationException($"{userId} has no cross-signing identity.");

    internal static async Task<bool> IsCrossSignedAsync(HttpClientParameters observer, string userId, string deviceId)
    {
        var response = await QueryKeysAsync(observer, userId);
        var device = response.GetProperty("device_keys").GetProperty(userId).GetProperty(deviceId);
        return CrossSigning.IsDeviceCrossSigned(device, userId, deviceId, CrossSigning.ReadIdentity(response, userId));
    }
}
