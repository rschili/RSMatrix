using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RSMatrix.Crypto;
using RSMatrix.Http;
using RSMatrix.Models;
using static RSMatrix.IntegrationTests.EncryptionTests;
using static RSMatrix.IntegrationTests.UpdateReader;

namespace RSMatrix.IntegrationTests;

public class CrossSigningTests
{
    [Test, MatrixDataSource]
    public async Task LoggingInCreatesNoKeys_SetUpOnce_AndEveryDeviceWithTheRecoveryKeyIsVerified(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var user = await server.RegisterUserAsync("dana");
        var userId = $"@{user}:localhost";
        var storeRoot = server.StoreRoot;
        var observer = await server.LoginAsync(await server.RegisterUserAsync("observer"));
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
        await Assert.That(await HasPublishedKeysAsync(observer, userId, thirdDevice)).IsFalse();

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

    [Test, MatrixDataSource]
    public async Task Reset_ReplacesLostRecoveryKey_AndRunningDevicesNoticeAndNeedTheNewOne(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var user = await server.RegisterUserAsync("erin");
        var userId = $"@{user}:localhost";
        var storeRoot = server.StoreRoot;
        var observer = await server.LoginAsync(await server.RegisterUserAsync("observer"));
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
        await Assert.That(changed.State).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(first.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
        await first.VerifyWithRecoveryKeyAsync(server.RecoveryKeys[user]);
        await Assert.That(first.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(await IsCrossSignedAsync(observer, userId, firstDevice)).IsTrue();
        // Our own account's change is handled via EncryptionState, not as a user encryption notice.
        await Assert.That(first.CurrentUser.EncryptionNotice).IsNull();
        await Assert.That(second.CurrentUser.EncryptionNotice).IsNull();
    }

    [Test, MatrixDataSource]
    public async Task DeviceNotCrossSigned_CanNeitherReadNorBeRead(HomeserverKind kind)
    {
        await using var server = new LocalHomeserver(kind);
        var bobUser = await server.RegisterUserAsync("bob");
        var carolUser = await server.RegisterUserAsync("carol");
        var storeRoot = server.StoreRoot;
        var alice = await server.LoginAsync(await server.RegisterUserAsync("alice"));
        var bob = await server.LoginClientAsync(bobUser, Path.Combine(storeRoot, "bob"));
        var carol = await server.LoginClientAsync(carolUser, Path.Combine(storeRoot, "carol"));
        // A new device publishes no keys until it is verified. Carol's second one has published its keys, and loses
        // its signature when her first device resets encryption.
        var carolUnsigned = await server.LoginClientAsync(carolUser, Path.Combine(storeRoot, "carol-unsigned"));
        server.RecoveryKeys[carolUser] = await carol.ResetEncryptionAsync(LocalHomeserver.Password);
        await ReceiveUpdateAsync<EncryptionChanged>(carolUnsigned, _ => true, server.CancellationToken);
        await Assert.That(carolUnsigned.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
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

        // An unverified RSMatrix device refuses to send encrypted messages itself.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ping.Room.SendMessageAsync("from an unsigned device"));

        // If another client still sends from an unsigned device, Bob refuses to decrypt its messages.
        var fromUnsignedId = await SendFromUnsignedDeviceAsync(server, carolUser, bobRoom.RoomId.Full, $"@{bobUser}:localhost",
            server.CancellationToken);
        var secondPingId = await SendPlaintextAsync(alice, roomPath, "second ping");
        await ReceiveAsync(bob, secondPingId, server.CancellationToken);
        var refused = ReadIssues(bob).Single(i => i.EventId == fromUnsignedId);
        await Assert.That(refused.Kind).IsEqualTo(ClientIssueKind.DecryptionFailed);
        await Assert.That(refused.Message.Contains("not cross-signed")).IsTrue();
    }

    private static async Task<string> SendFromUnsignedDeviceAsync(LocalHomeserver server, string senderUsername, string roomId,
        string recipientUserId, CancellationToken cancellationToken)
    {
        var sender = await server.LoginAsync(senderUsername);
        var whoAmI = await MatrixHelper.GetWhoAmIAsync(sender);
        var senderUserId = whoAmI.UserId;
        var senderDeviceId = whoAmI.DeviceId!;
        var account = OlmAccount.Create();
        var curve = CryptoPrimitives.ToBase64(account.IdentityKey);
        var ed = CryptoPrimitives.ToBase64(account.SigningKey);
        var deviceKeys = new JsonObject
        {
            ["user_id"] = senderUserId,
            ["device_id"] = senderDeviceId,
            ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
            ["keys"] = new JsonObject { [$"curve25519:{senderDeviceId}"] = curve, [$"ed25519:{senderDeviceId}"] = ed },
        };
        CanonicalJson.Sign(deviceKeys, senderUserId, $"ed25519:{senderDeviceId}", data => account.Sign(data));
        await LocalHomeserver.RequestAsync(sender, "/_matrix/client/v3/keys/upload", HttpMethod.Post,
            new JsonObject { ["device_keys"] = deviceKeys });

        var query = await QueryKeysAsync(sender, recipientUserId);
        var bobDevice = query.GetProperty("device_keys").GetProperty(recipientUserId).EnumerateObject().First();
        var bobDeviceId = bobDevice.Name;
        var bobKeys = bobDevice.Value.GetProperty("keys");
        var bobCurve = bobKeys.GetProperty($"curve25519:{bobDeviceId}").GetString()!;
        var bobEd = bobKeys.GetProperty($"ed25519:{bobDeviceId}").GetString()!;

        var claim = await LocalHomeserver.RequestAsync(sender, "/_matrix/client/v3/keys/claim", HttpMethod.Post,
            new JsonObject { ["one_time_keys"] = new JsonObject { [recipientUserId] = new JsonObject { [bobDeviceId] = "signed_curve25519" } } });
        var otk = claim.GetProperty("one_time_keys").GetProperty(recipientUserId).GetProperty(bobDeviceId)
            .EnumerateObject().First().Value.GetProperty("key").GetString()!;

        var olm = account.CreateOutboundSession(CryptoPrimitives.FromBase64(bobCurve), CryptoPrimitives.FromBase64(otk));
        var megolm = new MegolmOutboundSession();
        var roomKeyPayload = new JsonObject
        {
            ["type"] = "m.room_key",
            ["content"] = new JsonObject
            {
                ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
                ["room_id"] = roomId,
                ["session_id"] = megolm.SessionId,
                ["session_key"] = megolm.ExportSessionKey(),
            },
            ["sender"] = senderUserId,
            ["sender_device"] = senderDeviceId,
            ["keys"] = new JsonObject { ["ed25519"] = ed },
            ["recipient"] = recipientUserId,
            ["recipient_keys"] = new JsonObject { ["ed25519"] = bobEd },
        };
        var (msgType, body) = olm.Encrypt(Encoding.UTF8.GetBytes(roomKeyPayload.ToJsonString()));
        var toDevice = new JsonObject
        {
            ["messages"] = new JsonObject
            {
                [recipientUserId] = new JsonObject
                {
                    [bobDeviceId] = new JsonObject
                    {
                        ["algorithm"] = EncryptionEngine.OlmAlgorithm,
                        ["sender_key"] = curve,
                        ["ciphertext"] = new JsonObject { [bobCurve] = new JsonObject { ["type"] = msgType, ["body"] = body } },
                    },
                },
            },
        };
        await LocalHomeserver.RequestAsync(sender, $"/_matrix/client/v3/sendToDevice/m.room.encrypted/{Guid.NewGuid():N}",
            HttpMethod.Put, toDevice);

        var plaintext = new JsonObject
        {
            ["type"] = "m.room.message",
            ["room_id"] = roomId,
            ["content"] = new JsonObject { ["msgtype"] = "m.text", ["body"] = "from an unsigned device" },
        };
        var encrypted = new JsonObject
        {
            ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
            ["sender_key"] = curve,
            ["device_id"] = senderDeviceId,
            ["session_id"] = megolm.SessionId,
            ["ciphertext"] = megolm.Encrypt(Encoding.UTF8.GetBytes(plaintext.ToJsonString())),
        };
        var sent = await LocalHomeserver.RequestAsync(sender,
            $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId)}/send/m.room.encrypted/{Guid.NewGuid():N}",
            HttpMethod.Put, encrypted);
        return sent.GetProperty("event_id").GetString()!;
    }

    private static async Task<JsonElement> QueryKeysAsync(HttpClientParameters observer, string userId)
        => await LocalHomeserver.RequestAsync(observer, "/_matrix/client/v3/keys/query", HttpMethod.Post,
            new Dictionary<string, object> { ["device_keys"] = new Dictionary<string, string[]> { [userId] = [] } });

    private static async Task<UserIdentity> QueryIdentityAsync(HttpClientParameters observer, string userId)
        => CrossSigning.ReadIdentity(await QueryKeysAsync(observer, userId), userId)
           ?? throw new InvalidOperationException($"{userId} has no cross-signing identity.");

    private static async Task<bool> HasPublishedKeysAsync(HttpClientParameters observer, string userId, string deviceId)
        => (await QueryKeysAsync(observer, userId)).GetProperty("device_keys").GetProperty(userId).TryGetProperty(deviceId, out _);

    internal static async Task<bool> IsCrossSignedAsync(HttpClientParameters observer, string userId, string deviceId)
    {
        var response = await QueryKeysAsync(observer, userId);
        var device = response.GetProperty("device_keys").GetProperty(userId).GetProperty(deviceId);
        return CrossSigning.IsDeviceCrossSigned(device, userId, deviceId, CrossSigning.ReadIdentity(response, userId));
    }
}
