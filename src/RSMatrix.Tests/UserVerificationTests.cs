using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RSMatrix.Crypto;
using RSMatrix.Models;

namespace RSMatrix.Tests;

/// <summary>
/// Interactive in-room user-to-user emoji verification (m.sas.v1 over m.reference relations) in both directions:
/// initiating with VerifyUserAsync and answering an incoming UserVerificationRequest.
/// </summary>
public class UserVerificationTests
{
    private const string Bot = "@bot:example.org";
    private const string Carol = "@carol:example.org";
    private const string DmRoom = "!dm:example.org";

    [Test]
    public async Task VerifyUser_ComparesEmojis_SignsMasterKey_AndClearsIdentityNotice()
    {
        // "@bot:example.org" sorts before "@carol:example.org", so Bot's start counts even when Carol's device ID is smaller.
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "AAA");
        var carolId = MatrixId.Parse(Carol);
        server.SeedChangedIdentityNotice(Carol);

        await using var verification = await server.Client.VerifyUserAsync(carolId);
        var request = await server.NextRoomEventAsync("m.room.message");
        await Assert.That(request.RoomId).IsEqualTo(DmRoom);
        await Assert.That(request.Content.GetProperty("msgtype").GetString()).IsEqualTo("m.key.verification.request");
        await Assert.That(request.Content.GetProperty("to").GetString()).IsEqualTo(Carol);
        await Assert.That(request.Content.GetProperty("from_device").GetString()).IsEqualTo("BOT");
        var requestEventId = request.EventId;

        // Echo Bot's own request back through sync: must stay hidden from timeline and not trigger a request.
        await server.DeliverRoomEventAsync(DmRoom, Bot, "m.room.message", request.Content, requestEventId);

        // Carol accepts in the DM room with m.reference.
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.ready", new JsonObject
        {
            ["from_device"] = "AAA",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["m.relates_to"] = Reference(requestEventId),
        });

        var start = await server.NextRoomEventAsync("m.key.verification.start");
        await Assert.That(start.Content.TryGetProperty("transaction_id", out _)).IsFalse();
        await Assert.That(start.Content.GetProperty("m.relates_to").GetProperty("event_id").GetString()).IsEqualTo(requestEventId);
        // Echo Bot's own start back through sync: must be ignored.
        await server.DeliverRoomEventAsync(DmRoom, Bot, "m.key.verification.start", start.Content, start.EventId);

        // Carol also sends a simultaneous start; Bot's user ID is smaller, so Carol's start is ignored and Bot waits for accept.
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.start", new JsonObject
        {
            ["from_device"] = "AAA",
            ["method"] = "m.sas.v1",
            ["key_agreement_protocols"] = new JsonArray("curve25519-hkdf-sha256"),
            ["hashes"] = new JsonArray("sha256"),
            ["message_authentication_codes"] = new JsonArray("hkdf-hmac-sha256.v2"),
            ["short_authentication_string"] = new JsonArray("decimal", "emoji"),
            ["m.relates_to"] = Reference(requestEventId),
        });

        var carolSas = new SasKeyAgreement();
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.accept", new JsonObject
        {
            ["key_agreement_protocol"] = "curve25519-hkdf-sha256",
            ["hash"] = "sha256",
            ["message_authentication_code"] = "hkdf-hmac-sha256.v2",
            ["short_authentication_string"] = new JsonArray("emoji"),
            ["commitment"] = SasKeyAgreement.CalculateCommitment(carolSas.PublicKey, start.Content),
            ["m.relates_to"] = Reference(requestEventId),
        });

        var ourKeyEvent = await server.NextRoomEventAsync("m.key.verification.key");
        var ourKey = ourKeyEvent.Content.GetProperty("key").GetString()!;
        carolSas.SetTheirKey(ourKey);
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.key", new JsonObject
        {
            ["key"] = carolSas.PublicKey,
            ["m.relates_to"] = Reference(requestEventId),
        });

        var emojis = await verification.GetEmojisAsync();
        await Assert.That(emojis.Count).IsEqualTo(7);
        await Assert.That(emojis).IsEquivalentTo(carolSas.GetEmojis(Bot, "BOT", ourKey, Carol, "AAA", carolSas.PublicKey, requestEventId));

        var confirmTask = verification.ConfirmAsync();
        var ourMacEvent = await server.NextRoomEventAsync("m.key.verification.mac");
        var ourMacs = ourMacEvent.Content.GetProperty("mac");
        await Assert.That(ourMacs.TryGetProperty("ed25519:BOT", out _)).IsTrue();
        await Assert.That(ourMacs.TryGetProperty($"ed25519:{server.OwnMasterKey}", out _)).IsTrue();

        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.mac", server.OtherMac(carolSas, requestEventId));
        var done = await server.NextRoomEventAsync("m.key.verification.done");
        await Assert.That(done.Content.GetProperty("m.relates_to").GetProperty("event_id").GetString()).IsEqualTo(requestEventId);
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.done", new JsonObject
        {
            ["m.relates_to"] = Reference(requestEventId),
        });

        await confirmTask;

        await Assert.That(server.SignedOtherMasterKey).IsNotNull();
        await Assert.That(CrossSigning.IsSignedBy(JsonSerializer.SerializeToElement(server.SignedOtherMasterKey), Bot, server.OwnUserSigningKey)).IsTrue();

        var carolUser = server.Client.GetUserIfExists(carolId);
        await Assert.That(carolUser).IsNotNull();
        await Assert.That(carolUser!.IsVerified).IsTrue();
        await Assert.That(carolUser.EncryptionNotice).IsNull();

        var updates = server.Context.ReadUpdates();
        await Assert.That(updates.Any(u => u.Value is UserEncryptionChanged { User: var u2 } && u2.UserId.Equals(carolId))).IsTrue();
        // Verification events stay out of chat timelines.
        await Assert.That(updates.Any(u => u.Value is NewMessage)).IsFalse();
        var dm = server.Client.Rooms.First(r => r.RoomId.Full == DmRoom);
        var messages = await dm.GetMessagesAsync(20);
        await Assert.That(messages.Count).IsEqualTo(0);
    }

    [Test]
    public async Task VerifyUser_CreatesNewDirectRoom_WhenOtherUserLeftExistingDm()
    {
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "PHONE", otherUserLeftDm: true);
        var carolId = MatrixId.Parse(Carol);

        await using var verification = await server.Client.VerifyUserAsync(carolId);
        var request = await server.NextRoomEventAsync("m.room.message");
        await Assert.That(request.RoomId).IsNotEqualTo(DmRoom);
        await Assert.That(server.CreatedDirectRooms.Count).IsEqualTo(1);
    }

    [Test]
    public async Task IncomingUserVerificationRequest_AcceptsComparesEmojisAndSignsMasterKey()
    {
        // "@alice:example.org" sorts before "@bot:example.org", so Alice's simultaneous start wins even though "ZZZ" > "BOT".
        const string alice = "@alice:example.org";
        using var server = await UserVerificationServer.StartAsync(otherUser: alice, otherDevice: "ZZZ");
        var requestEventId = "$req-from-alice";

        await server.DeliverRoomEventAsync(DmRoom, alice, "m.room.message", new JsonObject
        {
            ["msgtype"] = "m.key.verification.request",
            ["body"] = "Alice wants to verify",
            ["from_device"] = "ZZZ",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["to"] = Bot,
        }, requestEventId);

        var request = ReadUserVerificationRequests(server.Context).Single();
        await Assert.That(request.From.User.UserId.Full).IsEqualTo(alice);
        await Assert.That(request.Room.RoomId.Full).IsEqualTo(DmRoom);

        await using var verification = await request.AcceptAsync();
        var ready = await server.NextRoomEventAsync("m.key.verification.ready");
        await Assert.That(ready.Content.GetProperty("from_device").GetString()).IsEqualTo("BOT");
        await Assert.That(ready.Content.GetProperty("m.relates_to").GetProperty("event_id").GetString()).IsEqualTo(requestEventId);

        await server.NextRoomEventAsync("m.key.verification.start");

        var aliceStart = new JsonObject
        {
            ["from_device"] = "ZZZ",
            ["method"] = "m.sas.v1",
            ["key_agreement_protocols"] = new JsonArray("curve25519-hkdf-sha256"),
            ["hashes"] = new JsonArray("sha256"),
            ["message_authentication_codes"] = new JsonArray("hkdf-hmac-sha256.v2"),
            ["short_authentication_string"] = new JsonArray("decimal", "emoji"),
            ["m.relates_to"] = Reference(requestEventId),
        };
        await server.DeliverRoomEventAsync(DmRoom, alice, "m.key.verification.start", aliceStart);

        var accept = await server.NextRoomEventAsync("m.key.verification.accept");
        var commitment = accept.Content.GetProperty("commitment").GetString()!;

        var aliceSas = new SasKeyAgreement();
        await server.DeliverRoomEventAsync(DmRoom, alice, "m.key.verification.key", new JsonObject
        {
            ["key"] = aliceSas.PublicKey,
            ["m.relates_to"] = Reference(requestEventId),
        });
        var ourKey = (await server.NextRoomEventAsync("m.key.verification.key")).Content.GetProperty("key").GetString()!;
        await Assert.That(SasKeyAgreement.CalculateCommitment(ourKey, JsonSerializer.SerializeToElement(aliceStart))).IsEqualTo(commitment);
        aliceSas.SetTheirKey(ourKey);

        var emojis = await verification.GetEmojisAsync();
        await Assert.That(emojis).IsEquivalentTo(aliceSas.GetEmojis(alice, "ZZZ", aliceSas.PublicKey, Bot, "BOT", ourKey, requestEventId));

        var confirmTask = verification.ConfirmAsync();
        await server.NextRoomEventAsync("m.key.verification.mac");
        await server.DeliverRoomEventAsync(DmRoom, alice, "m.key.verification.mac", server.OtherMac(aliceSas, requestEventId));
        await server.NextRoomEventAsync("m.key.verification.done");
        await server.DeliverRoomEventAsync(DmRoom, alice, "m.key.verification.done", new JsonObject
        {
            ["m.relates_to"] = Reference(requestEventId),
        });
        await confirmTask;

        var aliceUser = server.Client.GetUserIfExists(MatrixId.Parse(alice));
        await Assert.That(aliceUser?.IsVerified).IsTrue();
        await Assert.That(server.SignedOtherMasterKey).IsNotNull();
    }

    [Test]
    public async Task IncomingUserVerificationRequest_DeclineSendsCancelWithReference()
    {
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "PHONE");
        var requestEventId = "$req-decline";

        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.room.message", new JsonObject
        {
            ["msgtype"] = "m.key.verification.request",
            ["body"] = "Carol wants to verify",
            ["from_device"] = "PHONE",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["to"] = Bot,
        }, requestEventId);

        var request = ReadUserVerificationRequests(server.Context).Single();

        await request.DeclineAsync("Not right now");
        var cancel = await server.NextRoomEventAsync("m.key.verification.cancel");
        await Assert.That(cancel.Content.GetProperty("code").GetString()).IsEqualTo("m.user");
        await Assert.That(cancel.Content.GetProperty("reason").GetString()).IsEqualTo("Not right now");
        await Assert.That(cancel.Content.GetProperty("m.relates_to").GetProperty("event_id").GetString()).IsEqualTo(requestEventId);
    }

    [Test]
    public async Task IncomingUserVerificationRequest_ExpiresWhenAnotherOwnDeviceAccepts()
    {
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "PHONE");
        var requestEventId = "$req-elsewhere";

        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.room.message", new JsonObject
        {
            ["msgtype"] = "m.key.verification.request",
            ["body"] = "Carol wants to verify",
            ["from_device"] = "PHONE",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["to"] = Bot,
        }, requestEventId);

        var request = ReadUserVerificationRequests(server.Context).Single();
        await Assert.That(request.Expired.IsCancellationRequested).IsFalse();

        // Another device of Bot accepts the request in the room.
        await server.DeliverRoomEventAsync(DmRoom, Bot, "m.key.verification.ready", new JsonObject
        {
            ["from_device"] = "OTHER_DEVICE",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["m.relates_to"] = Reference(requestEventId),
        });

        await Assert.That(request.Expired.IsCancellationRequested).IsTrue();
    }

    [Test]
    public async Task IncomingUserVerificationRequest_IgnoresOldWrongTargetAndAlreadyCancelledInSameBatch()
    {
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "PHONE");
        var oldTs = DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeMilliseconds();
        var nowTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await server.DeliverRoomBatchAsync(DmRoom, [
            // Too old (> 10 min)
            RoomEvent("$old", Carol, "m.room.message", oldTs, new JsonObject
            {
                ["msgtype"] = "m.key.verification.request",
                ["from_device"] = "PHONE",
                ["methods"] = new JsonArray("m.sas.v1"),
                ["to"] = Bot,
            }),
            // Addressed to someone else
            RoomEvent("$other-target", Carol, "m.room.message", nowTs, new JsonObject
            {
                ["msgtype"] = "m.key.verification.request",
                ["from_device"] = "PHONE",
                ["methods"] = new JsonArray("m.sas.v1"),
                ["to"] = "@dave:example.org",
            }),
            // Request immediately followed by cancel in the same sync batch
            RoomEvent("$cancelled-in-batch", Carol, "m.room.message", nowTs, new JsonObject
            {
                ["msgtype"] = "m.key.verification.request",
                ["from_device"] = "PHONE",
                ["methods"] = new JsonArray("m.sas.v1"),
                ["to"] = Bot,
            }),
            RoomEvent("$cancel-ev", Carol, "m.key.verification.cancel", nowTs, new JsonObject
            {
                ["code"] = "m.user",
                ["reason"] = "Cancelled",
                ["m.relates_to"] = Reference("$cancelled-in-batch"),
            }),
        ]);

        var requests = ReadUserVerificationRequests(server.Context);
        await Assert.That(requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task VerifyUser_ThrowsWhenOtherUserHasNoEncryptionOrDeviceIdCollidesWithMasterKey()
    {
        using var noEncryption = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "PHONE", otherHasEncryption: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => noEncryption.Client.VerifyUserAsync(MatrixId.Parse(Carol)));

        using var collidingDevice = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "PHONE", collideDeviceIdWithMasterKey: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => collidingDevice.Client.VerifyUserAsync(MatrixId.Parse(Carol)));
    }

    [Test]
    public async Task VerifyUser_CancelsWithKeyMismatch_WhenOtherMacOmitsMasterKey()
    {
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "PHONE");
        await using var verification = await server.Client.VerifyUserAsync(MatrixId.Parse(Carol));
        var request = await server.NextRoomEventAsync("m.room.message");
        var requestEventId = request.EventId;

        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.ready", new JsonObject
        {
            ["from_device"] = "PHONE",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["m.relates_to"] = Reference(requestEventId),
        });
        var start = await server.NextRoomEventAsync("m.key.verification.start");
        var carolSas = new SasKeyAgreement();
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.accept", new JsonObject
        {
            ["key_agreement_protocol"] = "curve25519-hkdf-sha256",
            ["hash"] = "sha256",
            ["message_authentication_code"] = "hkdf-hmac-sha256.v2",
            ["short_authentication_string"] = new JsonArray("emoji"),
            ["commitment"] = SasKeyAgreement.CalculateCommitment(carolSas.PublicKey, start.Content),
            ["m.relates_to"] = Reference(requestEventId),
        });
        var ourKey = (await server.NextRoomEventAsync("m.key.verification.key")).Content.GetProperty("key").GetString()!;
        carolSas.SetTheirKey(ourKey);
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.key", new JsonObject
        {
            ["key"] = carolSas.PublicKey,
            ["m.relates_to"] = Reference(requestEventId),
        });

        await verification.GetEmojisAsync();
        var confirmTask = verification.ConfirmAsync();
        await server.NextRoomEventAsync("m.key.verification.mac");
        // Carol only sends her device key MAC, omitting her master key.
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.mac", server.OtherMac(carolSas, requestEventId, includeMasterKey: false));

        var ex = await Assert.ThrowsAsync<VerificationCancelledException>(() => confirmTask);
        await Assert.That(ex!.Code).IsEqualTo("m.key_mismatch");
        var cancel = await server.NextRoomEventAsync("m.key.verification.cancel");
        await Assert.That(cancel.Content.GetProperty("code").GetString()).IsEqualTo("m.key_mismatch");
    }

    [Test]
    public async Task VerifiedUserChangedIdentity_RequiresAcceptBeforeReverifying()
    {
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "CAROL");
        var carolId = MatrixId.Parse(Carol);
        server.SeedChangedVerifiedIdentityNotice(Carol);

        // Starting verification directly fails until the identity change is accepted.
        await Assert.That(async () => await server.Client.VerifyUserAsync(carolId))
            .Throws<InvalidOperationException>()
            .WithMessageMatching("*AcceptEncryptionChangeAsync*");

        // Incoming verification requests from that user are also ignored until accepted.
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.room.message", new JsonObject
        {
            ["msgtype"] = "m.key.verification.request",
            ["body"] = "request",
            ["from_device"] = "CAROL",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["to"] = Bot,
        });
        await Assert.That(ReadUserVerificationRequests(server.Context)).IsEmpty();

        // Accepting clears the warning and allows verifying again.
        var carol = server.Client.GetOrAddUser(carolId);
        await carol.AcceptEncryptionChangeAsync();
        await Assert.That(carol.EncryptionNotice).IsNull();

        await using var verification = await server.Client.VerifyUserAsync(carolId);
        await server.NextRoomEventAsync("m.room.message");
    }

    [Test]
    public async Task OtherUserMasterKeyChangesMidVerification_FailsOnReadyAndBeforeConfirm()
    {
        // Case 1: Carol's master key changes between request and ready.
        using (var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "CAROL"))
        {
            await using var verification = await server.Client.VerifyUserAsync(MatrixId.Parse(Carol));
            var requestEventId = (await server.NextRoomEventAsync("m.room.message")).EventId;
            server.RotateOtherIdentity();
            await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.ready", new JsonObject
            {
                ["from_device"] = "CAROL",
                ["methods"] = new JsonArray("m.sas.v1"),
                ["m.relates_to"] = Reference(requestEventId),
            });

            var ex = await Assert.ThrowsAsync<VerificationCancelledException>(() => verification.GetEmojisAsync());
            await Assert.That(ex!.Code).IsEqualTo("m.key_mismatch");
            var cancel = await server.NextRoomEventAsync("m.key.verification.cancel");
            await Assert.That(cancel.Content.GetProperty("code").GetString()).IsEqualTo("m.key_mismatch");
        }

        // Case 2: Carol's master key changes after emojis/MAC, before ApproveUserMasterKeyAsync signs it.
        using (var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "CAROL"))
        {
            await using var verification = await server.Client.VerifyUserAsync(MatrixId.Parse(Carol));
            var requestEventId = (await server.NextRoomEventAsync("m.room.message")).EventId;
            await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.ready", new JsonObject
            {
                ["from_device"] = "CAROL",
                ["methods"] = new JsonArray("m.sas.v1"),
                ["m.relates_to"] = Reference(requestEventId),
            });
            var start = await server.NextRoomEventAsync("m.key.verification.start");
            var carolSas = new SasKeyAgreement();
            await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.accept", new JsonObject
            {
                ["key_agreement_protocol"] = "curve25519-hkdf-sha256",
                ["hash"] = "sha256",
                ["message_authentication_code"] = "hkdf-hmac-sha256.v2",
                ["short_authentication_string"] = new JsonArray("emoji"),
                ["commitment"] = SasKeyAgreement.CalculateCommitment(carolSas.PublicKey, start.Content),
                ["m.relates_to"] = Reference(requestEventId),
            });
            var ourKey = (await server.NextRoomEventAsync("m.key.verification.key")).Content.GetProperty("key").GetString()!;
            carolSas.SetTheirKey(ourKey);
            await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.key", new JsonObject
            {
                ["key"] = carolSas.PublicKey,
                ["m.relates_to"] = Reference(requestEventId),
            });
            await verification.GetEmojisAsync();
            var originalMac = server.OtherMac(carolSas, requestEventId);
            server.RotateOtherIdentity();

            var confirmTask = verification.ConfirmAsync();
            await server.NextRoomEventAsync("m.key.verification.mac");
            await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.mac", originalMac);

            await Assert.That(async () => await confirmTask)
                .Throws<InvalidOperationException>()
                .WithMessageMatching("*changed during the verification*");
            await Assert.That(server.SignedOtherMasterKey).IsNull();
        }
    }

    [Test]
    public async Task UserVerification_RejectsNonCrossSignedDevice()
    {
        using var server = await UserVerificationServer.StartAsync(otherUser: Carol, otherDevice: "CAROL", otherDeviceCrossSigned: false);

        // Incoming request from a non-cross-signed device is ignored.
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.room.message", new JsonObject
        {
            ["msgtype"] = "m.key.verification.request",
            ["body"] = "request",
            ["from_device"] = "CAROL",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["to"] = Bot,
        });
        await Assert.That(ReadUserVerificationRequests(server.Context)).IsEmpty();

        // Outgoing request answered by a non-cross-signed device cancels with m.key_mismatch.
        await using var verification = await server.Client.VerifyUserAsync(MatrixId.Parse(Carol));
        var requestEventId = (await server.NextRoomEventAsync("m.room.message")).EventId;
        await server.DeliverRoomEventAsync(DmRoom, Carol, "m.key.verification.ready", new JsonObject
        {
            ["from_device"] = "CAROL",
            ["methods"] = new JsonArray("m.sas.v1"),
            ["m.relates_to"] = Reference(requestEventId),
        });
        var ex = await Assert.ThrowsAsync<VerificationCancelledException>(() => verification.GetEmojisAsync());
        await Assert.That(ex!.Code).IsEqualTo("m.key_mismatch");
    }

    private static List<UserVerificationRequest> ReadUserVerificationRequests(MatrixTestContext context)
    {
        List<UserVerificationRequest> result = [];
        foreach (var update in context.ReadUpdates())
        {
            if (update.Value is Request { Value: UserVerificationRequest req })
                result.Add(req);
        }
        return result;
    }

    private static JsonObject Reference(string eventId) => new()
    {
        ["rel_type"] = "m.reference",
        ["event_id"] = eventId,
    };

    private static JsonObject RoomEvent(string eventId, string sender, string type, long ts, JsonObject content) => new()
    {
        ["event_id"] = eventId,
        ["sender"] = sender,
        ["type"] = type,
        ["origin_server_ts"] = ts,
        ["content"] = content,
    };

    private sealed class UserVerificationServer : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"rsmatrix-userverif-{Guid.NewGuid():N}");
        private readonly Lock _lock = new();
        private readonly string _otherUser;
        private readonly string _otherDeviceId;
        private readonly bool _otherHasEncryption;
        private readonly bool _otherDeviceCrossSigned;
        private readonly bool _collideDeviceIdWithMasterKey;
        private readonly bool _otherUserLeftDm;
        private readonly Ed25519KeyPair _ownMaster = Ed25519KeyPair.Generate();
        private readonly Ed25519KeyPair _ownSelfSigning = Ed25519KeyPair.Generate();
        private readonly Ed25519KeyPair _ownUserSigning = Ed25519KeyPair.Generate();
        private readonly Curve25519KeyPair _backupKey = Curve25519KeyPair.Generate();
        private Ed25519KeyPair _otherMaster = Ed25519KeyPair.Generate();
        private Ed25519KeyPair _otherSelfSigning = Ed25519KeyPair.Generate();
        private readonly OlmAccount _otherAccount = OlmAccount.Create();
        private readonly Dictionary<string, string> _accountData = [];
        private readonly Channel<(string RoomId, string Type, string EventId, JsonElement Content)> _sentRoomEvents =
            Channel.CreateUnbounded<(string, string, string, JsonElement)>();
        private JsonObject? _ownDeviceKeys;
        private int _eventCounter;
        private int _createdRoomCounter;

        public MatrixTestContext Context { get; } = new();
        public MatrixClient Client => Context.Client;
        public EncryptionStore Store { get; private set; } = null!;
        public JsonObject? SignedOtherMasterKey { get; private set; }
        public List<string> CreatedDirectRooms { get; } = [];
        public string OwnMasterKey => CryptoPrimitives.ToBase64(_ownMaster.PublicKey);
        public string OwnUserSigningKey => CryptoPrimitives.ToBase64(_ownUserSigning.PublicKey);
        public string OtherMasterKey => CryptoPrimitives.ToBase64(_otherMaster.PublicKey);

        private UserVerificationServer(string otherUser, string otherDeviceId, bool otherHasEncryption,
            bool otherDeviceCrossSigned, bool collideDeviceIdWithMasterKey, bool otherUserLeftDm)
        {
            _otherUser = otherUser;
            _otherDeviceId = otherDeviceId;
            _otherHasEncryption = otherHasEncryption;
            _otherDeviceCrossSigned = otherDeviceCrossSigned;
            _collideDeviceIdWithMasterKey = collideDeviceIdWithMasterKey;
            _otherUserLeftDm = otherUserLeftDm;
            Context.Send = (request, _) => Task.FromResult(Respond(request));
        }

        public static async Task<UserVerificationServer> StartAsync(string otherUser, string otherDevice,
            bool otherHasEncryption = true, bool otherDeviceCrossSigned = true, bool collideDeviceIdWithMasterKey = false,
            bool otherUserLeftDm = false)
        {
            var server = new UserVerificationServer(otherUser, otherDevice, otherHasEncryption,
                otherDeviceCrossSigned, collideDeviceIdWithMasterKey, otherUserLeftDm);
            server.Store = EncryptionStore.Open(server._directory, Bot, "BOT");
            server.Client.Encryption = await EncryptionEngine.StartAsync(server.Store, server.Client, recoveryKey: null);

            var recoveryKey = SecretStorage.CreateRecoveryKey();
            var key = SecretStorage.DecodeRecoveryKey(recoveryKey);
            server._accountData[SecretStorage.DefaultKeyType] = new JsonObject { ["key"] = "testkey" }.ToJsonString();
            server._accountData[SecretStorage.KeyType("testkey")] = SecretStorage.CreateKeyDescription(key).ToJsonString();
            var secrets = new Dictionary<string, string>
            {
                [CrossSigning.SecretName(CrossSigning.Master)] = CryptoPrimitives.ToBase64(server._ownMaster.Seed),
                [CrossSigning.SecretName(CrossSigning.SelfSigning)] = CryptoPrimitives.ToBase64(server._ownSelfSigning.Seed),
                [CrossSigning.SecretName(CrossSigning.UserSigning)] = CryptoPrimitives.ToBase64(server._ownUserSigning.Seed),
                [KeyBackup.SecretName] = CryptoPrimitives.ToBase64(server._backupKey.PrivateKey),
            };
            foreach (var (name, secret) in secrets)
                server._accountData[name] = new JsonObject { ["encrypted"] = new JsonObject { ["testkey"] = SecretStorage.Encrypt(key, name, secret) } }.ToJsonString();
            await server.Client.VerifyWithRecoveryKeyAsync(recoveryKey);
            await Assert.That(server.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);

            var dmStateEvents = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "m.room.member",
                    ["state_key"] = Bot,
                    ["sender"] = Bot,
                    ["event_id"] = "$m-bot",
                    ["origin_server_ts"] = 1,
                    ["content"] = new JsonObject { ["membership"] = "join", ["displayname"] = "Bot" },
                },
            };
            if (!otherUserLeftDm)
            {
                dmStateEvents.Add(new JsonObject
                {
                    ["type"] = "m.room.member",
                    ["state_key"] = otherUser,
                    ["sender"] = otherUser,
                    ["event_id"] = "$m-other",
                    ["origin_server_ts"] = 2,
                    ["content"] = new JsonObject { ["membership"] = "join", ["displayname"] = "Other" },
                });
            }

            // Seed initial sync with m.direct and joined DM room.
            await server.Context.Process(new JsonObject
            {
                ["next_batch"] = "s0",
                ["account_data"] = new JsonObject
                {
                    ["events"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "m.direct",
                            ["content"] = new JsonObject { [otherUser] = new JsonArray(DmRoom) },
                        },
                    },
                },
                ["rooms"] = new JsonObject
                {
                    ["join"] = new JsonObject
                    {
                        [DmRoom] = new JsonObject
                        {
                            ["state"] = new JsonObject { ["events"] = dmStateEvents },
                            ["timeline"] = new JsonObject { ["events"] = new JsonArray() },
                        },
                    },
                },
            }.ToJsonString());
            server.Context.ReadUpdates();
            return server;
        }

        public void RotateOtherIdentity()
        {
            lock (_lock)
            {
                _otherMaster = Ed25519KeyPair.Generate();
                _otherSelfSigning = Ed25519KeyPair.Generate();
            }
        }

        public void SeedChangedIdentityNotice(string userId)
        {
            var user = Client.GetOrAddUser(MatrixId.Parse(userId));
            user.EncryptionNotice = new UserEncryptionNotice(UserEncryptionNoticeKind.IdentityChanged, "Changed");
            Store.Data.PinnedMasterKeys[userId] = "OLD_MASTER_KEY";
            Store.Save();
        }

        public void SeedChangedVerifiedIdentityNotice(string userId)
        {
            var user = Client.GetOrAddUser(MatrixId.Parse(userId));
            user.EncryptionNotice = new UserEncryptionNotice(UserEncryptionNoticeKind.VerifiedIdentityChanged, "Changed");
            Store.Data.PinnedMasterKeys[userId] = "OLD_MASTER_KEY";
            Store.Data.VerifiedUsers.Add(userId);
            Store.Save();
        }

        public async Task<(string RoomId, string Type, string EventId, JsonElement Content)> NextRoomEventAsync(string expectedType)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ev = await _sentRoomEvents.Reader.ReadAsync(timeout.Token);
            await Assert.That(ev.Type).IsEqualTo(expectedType);
            return ev;
        }

        public Task DeliverRoomEventAsync(string roomId, string sender, string type, JsonObject content, string? eventId = null)
            => DeliverRoomBatchAsync(roomId, [
                RoomEvent(eventId ?? $"$ev-{Interlocked.Increment(ref _eventCounter)}", sender, type,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), content.DeepClone().AsObject()),
            ]);

        public Task DeliverRoomEventAsync(string roomId, string sender, string type, JsonElement content, string? eventId = null)
            => DeliverRoomEventAsync(roomId, sender, type, JsonNode.Parse(content.GetRawText())!.AsObject(), eventId);

        public Task DeliverRoomBatchAsync(string roomId, IEnumerable<JsonObject> events)
        {
            var array = new JsonArray();
            foreach (var ev in events)
                array.Add(ev);
            return Context.Process(new JsonObject
            {
                ["next_batch"] = $"s-{Interlocked.Increment(ref _eventCounter)}",
                ["rooms"] = new JsonObject
                {
                    ["join"] = new JsonObject
                    {
                        [roomId] = new JsonObject
                        {
                            ["timeline"] = new JsonObject { ["events"] = array },
                        },
                    },
                },
            }.ToJsonString());
        }

        public JsonObject OtherMac(SasKeyAgreement sas, string requestEventId, bool includeMasterKey = true)
        {
            var info = $"MATRIX_KEY_VERIFICATION_MAC{_otherUser}{_otherDeviceId}{Bot}BOT{requestEventId}";
            var deviceKeyId = $"ed25519:{_otherDeviceId}";
            var macs = new JsonObject
            {
                [deviceKeyId] = sas.CalculateMac(CryptoPrimitives.ToBase64(_otherAccount.SigningKey), info + deviceKeyId),
            };
            if (includeMasterKey)
            {
                var masterKeyId = $"ed25519:{OtherMasterKey}";
                macs[masterKeyId] = sas.CalculateMac(OtherMasterKey, info + masterKeyId);
            }
            var keyIds = macs.Select(p => p.Key).OrderBy(id => id, StringComparer.Ordinal);
            return new JsonObject
            {
                ["mac"] = macs,
                ["keys"] = sas.CalculateMac(string.Join(',', keyIds), info + "KEY_IDS"),
                ["m.relates_to"] = Reference(requestEventId),
            };
        }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : request.Content.ReadAsStringAsync().Result;

            if (path.EndsWith("/keys/query"))
                return MatrixTestContext.Json(QueryKeys().ToJsonString());
            if (path.EndsWith("/keys/upload"))
            {
                var upload = JsonNode.Parse(body)!;
                lock (_lock)
                {
                    if (upload["device_keys"] is JsonObject deviceKeys)
                        _ownDeviceKeys = deviceKeys.DeepClone().AsObject();
                }
                return MatrixTestContext.Json("""{"one_time_key_counts":{"signed_curve25519":50}}""");
            }
            if (path.EndsWith("/keys/signatures/upload"))
            {
                var uploaded = JsonNode.Parse(body)!.AsObject();
                lock (_lock)
                {
                    if (uploaded[Bot] is JsonObject forOwn && forOwn["BOT"] is JsonObject own)
                        _ownDeviceKeys = own.DeepClone().AsObject();
                    if (uploaded[_otherUser] is JsonObject forOther && forOther[OtherMasterKey] is JsonObject signedMaster)
                        SignedOtherMasterKey = signedMaster.DeepClone().AsObject();
                }
                return MatrixTestContext.Json("""{"failures":{}}""");
            }
            if (path.EndsWith("/messages"))
                return MatrixTestContext.Json("""{"start":"s0","chunk":[]}""");
            if (path.EndsWith("/members"))
            {
                var roomId = Uri.UnescapeDataString(path.Split('/')[^2]);
                var otherMembership = roomId == DmRoom && _otherUserLeftDm ? "leave" : "join";
                return MatrixTestContext.Json(new JsonObject
                {
                    ["chunk"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "m.room.member",
                            ["state_key"] = Bot,
                            ["sender"] = Bot,
                            ["event_id"] = "$mem-bot",
                            ["origin_server_ts"] = 1,
                            ["content"] = new JsonObject { ["membership"] = "join", ["displayname"] = "Bot" },
                        },
                        new JsonObject
                        {
                            ["type"] = "m.room.member",
                            ["state_key"] = _otherUser,
                            ["sender"] = _otherUser,
                            ["event_id"] = "$mem-other",
                            ["origin_server_ts"] = 2,
                            ["content"] = new JsonObject { ["membership"] = otherMembership, ["displayname"] = "Other" },
                        },
                    },
                }.ToJsonString());
            }
            if (path.EndsWith("/createRoom"))
            {
                var newRoomId = $"!new-dm-{Interlocked.Increment(ref _createdRoomCounter)}:example.org";
                lock (_lock)
                    CreatedDirectRooms.Add(newRoomId);
                _ = Task.Run(() => Context.Process(new JsonObject
                {
                    ["next_batch"] = $"s-{Interlocked.Increment(ref _eventCounter)}",
                    ["account_data"] = new JsonObject
                    {
                        ["events"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "m.direct",
                                ["content"] = new JsonObject { [_otherUser] = new JsonArray(DmRoom, newRoomId) },
                            },
                        },
                    },
                    ["rooms"] = new JsonObject
                    {
                        ["join"] = new JsonObject
                        {
                            [newRoomId] = new JsonObject
                            {
                                ["state"] = new JsonObject
                                {
                                    ["events"] = new JsonArray
                                    {
                                        new JsonObject
                                        {
                                            ["type"] = "m.room.member",
                                            ["state_key"] = Bot,
                                            ["sender"] = Bot,
                                            ["event_id"] = "$m-new-bot",
                                            ["origin_server_ts"] = 10,
                                            ["content"] = new JsonObject { ["membership"] = "join", ["displayname"] = "Bot" },
                                        },
                                        new JsonObject
                                        {
                                            ["type"] = "m.room.member",
                                            ["state_key"] = _otherUser,
                                            ["sender"] = Bot,
                                            ["event_id"] = "$m-new-other",
                                            ["origin_server_ts"] = 11,
                                            ["content"] = new JsonObject { ["membership"] = "invite" },
                                        },
                                    },
                                },
                                ["timeline"] = new JsonObject { ["events"] = new JsonArray() },
                            },
                        },
                    },
                }.ToJsonString()));
                return MatrixTestContext.Json(new JsonObject { ["room_id"] = newRoomId }.ToJsonString());
            }
            if (path.Contains("/send/"))
            {
                var segments = path.Split('/');
                var roomId = Uri.UnescapeDataString(segments[^4]);
                var eventType = Uri.UnescapeDataString(segments[^2]);
                var eventId = $"$sent-{Interlocked.Increment(ref _eventCounter)}";
                _sentRoomEvents.Writer.TryWrite((roomId, eventType, eventId, JsonSerializer.Deserialize<JsonElement>(body)));
                return MatrixTestContext.Json(new JsonObject { ["event_id"] = eventId }.ToJsonString());
            }
            if (path.Contains("/account_data/"))
            {
                if (request.Method == HttpMethod.Put)
                    return MatrixTestContext.Json("{}");
                var accountDataType = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
                return _accountData.TryGetValue(accountDataType, out var accountData)
                    ? MatrixTestContext.Json(accountData)
                    : MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", System.Net.HttpStatusCode.NotFound);
            }
            return MatrixTestContext.Json("{}");
        }

        private JsonObject QueryKeys()
        {
            var ownDevices = new JsonObject();
            lock (_lock)
            {
                if (_ownDeviceKeys != null)
                    ownDevices["BOT"] = _ownDeviceKeys.DeepClone();
            }
            var deviceKeys = new JsonObject { [Bot] = ownDevices };
            var masterKeys = new JsonObject
            {
                [Bot] = CrossSigning.CreateKey(Bot, CrossSigning.Master, _ownMaster, null),
            };
            var selfSigningKeys = new JsonObject
            {
                [Bot] = CrossSigning.CreateKey(Bot, CrossSigning.SelfSigning, _ownSelfSigning, _ownMaster),
            };
            var userSigningKeys = new JsonObject
            {
                [Bot] = CrossSigning.CreateKey(Bot, CrossSigning.UserSigning, _ownUserSigning, _ownMaster),
            };

            if (_otherHasEncryption)
            {
                var otherDeviceId = _collideDeviceIdWithMasterKey ? OtherMasterKey : _otherDeviceId;
                var otherDeviceKeys = new JsonObject
                {
                    ["user_id"] = _otherUser,
                    ["device_id"] = otherDeviceId,
                    ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
                    ["keys"] = new JsonObject
                    {
                        [$"curve25519:{otherDeviceId}"] = CryptoPrimitives.ToBase64(_otherAccount.IdentityKey),
                        [$"ed25519:{otherDeviceId}"] = CryptoPrimitives.ToBase64(_otherAccount.SigningKey),
                    },
                };
                CanonicalJson.Sign(otherDeviceKeys, _otherUser, $"ed25519:{otherDeviceId}", data => _otherAccount.Sign(data));
                if (_otherDeviceCrossSigned)
                    CanonicalJson.Sign(otherDeviceKeys, _otherUser, $"ed25519:{CryptoPrimitives.ToBase64(_otherSelfSigning.PublicKey)}",
                        data => _otherSelfSigning.Sign(data));
                deviceKeys[_otherUser] = new JsonObject { [otherDeviceId] = otherDeviceKeys };
                masterKeys[_otherUser] = CrossSigning.CreateKey(_otherUser, CrossSigning.Master, _otherMaster, null);
                selfSigningKeys[_otherUser] = CrossSigning.CreateKey(_otherUser, CrossSigning.SelfSigning, _otherSelfSigning, _otherMaster);
            }
            else
            {
                deviceKeys[_otherUser] = new JsonObject();
            }

            return new JsonObject
            {
                ["device_keys"] = deviceKeys,
                ["master_keys"] = masterKeys,
                ["self_signing_keys"] = selfSigningKeys,
                ["user_signing_keys"] = userSigningKeys,
            };
        }

        public void Dispose()
        {
            Context.Dispose();
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, true);
        }
    }
}
