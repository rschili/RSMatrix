using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RSMatrix.Crypto;
using RSMatrix.Models;

namespace RSMatrix.Tests;

/// <summary>
/// Emoji verification of this device by another device of the account. The test plays the other device, the way
/// Element X does it: it accepts the request, may start the verification itself, and sends the account's private keys at the end.
/// </summary>
public class DeviceVerificationTests
{
    private const string User = "@bot:example.org";

    [Test]
    public async Task Commitment_MatchesAKnownValue()
    {
        var start = JsonSerializer.Deserialize<JsonElement>("""
            {"from_device":"XOWLHHFSWM","transaction_id":"bYxBsirjUJO9osar6ST4i2M2NjrYLA7l","method":"m.sas.v1",
             "key_agreement_protocols":["curve25519-hkdf-sha256","curve25519"],"hashes":["sha256"],
             "message_authentication_codes":["hkdf-hmac-sha256","hmac-sha256"],"short_authentication_string":["decimal","emoji"]}
            """);
        await Assert.That(SasKeyAgreement.CalculateCommitment("Q/NmNFEUS1fS+YeEmiZkjjblKTitrKOAk7cPEumcMlg", start))
            .IsEqualTo("CCQmB4JCdB0FW21FdAnHj/Hu8+W9+Nb0vgwPEnZZQ4g");
    }

    [Test]
    public async Task Verification_ComparesEmojis_AndSignsThisDeviceWithTheReceivedKey()
    {
        // "BOT" sorts before "PHONE", so our start counts and the phone accepts it.
        using var server = await OwnDevicesServer.StartAsync("PHONE");
        await using var verification = await server.Client.RequestDeviceVerificationAsync();
        var request = await server.NextAsync("m.key.verification.request");
        await Assert.That(request.Recipient).IsEqualTo("PHONE");
        var transactionId = request.Content.GetProperty("transaction_id").GetString()!;
        await server.DeliverAsync("m.key.verification.ready",
            new JsonObject { ["from_device"] = "PHONE", ["methods"] = new JsonArray("m.sas.v1"), ["transaction_id"] = transactionId });

        var start = await server.NextAsync("m.key.verification.start");
        var phone = new SasKeyAgreement();
        await server.DeliverAsync("m.key.verification.accept", new JsonObject
        {
            ["transaction_id"] = transactionId,
            ["key_agreement_protocol"] = "curve25519-hkdf-sha256",
            ["hash"] = "sha256",
            ["message_authentication_code"] = "hkdf-hmac-sha256.v2",
            ["short_authentication_string"] = new JsonArray("emoji", "decimal"),
            ["commitment"] = SasKeyAgreement.CalculateCommitment(phone.PublicKey, start.Content)
        });
        var ourKey = (await server.NextAsync("m.key.verification.key")).Content.GetProperty("key").GetString()!;
        phone.SetTheirKey(ourKey);
        await server.DeliverAsync("m.key.verification.key", new JsonObject { ["transaction_id"] = transactionId, ["key"] = phone.PublicKey });

        var emojis = await verification.GetEmojisAsync();
        await Assert.That(emojis.Count).IsEqualTo(7);
        await Assert.That(emojis).IsEquivalentTo(phone.GetEmojis(User, "BOT", ourKey, User, "PHONE", phone.PublicKey, transactionId));

        var confirmed = verification.ConfirmAsync();
        var mac = (await server.NextAsync("m.key.verification.mac")).Content;
        var ourInfo = $"MATRIX_KEY_VERIFICATION_MAC{User}BOT{User}PHONE{transactionId}";
        await Assert.That(mac.GetProperty("mac").GetProperty("ed25519:BOT").GetString())
            .IsEqualTo(phone.CalculateMac(server.OwnSigningKey, ourInfo + "ed25519:BOT"));
        await Assert.That(mac.GetProperty("keys").GetString()).IsEqualTo(phone.CalculateMac("ed25519:BOT", ourInfo + "KEY_IDS"));

        await server.DeliverAsync("m.key.verification.mac", server.PhoneMac(phone, transactionId));
        await server.NextAsync("m.key.verification.done");
        await server.DeliverAsync("m.key.verification.done", new JsonObject { ["transaction_id"] = transactionId });

        var secretRequests = new Dictionary<string, string>();
        for (var i = 0; i < 4; i++)
        {
            var secretRequest = (await server.NextAsync("m.secret.request")).Content;
            await Assert.That(secretRequest.GetProperty("action").GetString()).IsEqualTo("request");
            secretRequests[secretRequest.GetProperty("name").GetString()!] = secretRequest.GetProperty("request_id").GetString()!;
        }
        await Assert.That(secretRequests.Keys).IsEquivalentTo([
            "m.cross_signing.master", "m.cross_signing.self_signing", "m.cross_signing.user_signing", "m.megolm_backup.v1"]);
        await server.DeliverSecretsAsync(secretRequests);

        await confirmed;
        await Assert.That(server.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(server.OwnDeviceIsCrossSigned).IsTrue();
        await Assert.That(server.Store.Data.Secrets["m.megolm_backup.v1"]).IsEqualTo(server.Secrets["m.megolm_backup.v1"]);
        // Kept to verify new devices later.
        await Assert.That(server.Store.Data.Secrets).IsEquivalentTo(server.Secrets);
        // Our own call: no EncryptionChanged.
        await Assert.That(server.Context.ReadUpdates().Any(u => u.Value is EncryptionChanged)).IsFalse();
    }

    [Test]
    public async Task OtherDevicesStart_CountsWhenItsIdIsSmaller_AndCancelAfterTheEmojisReportsAMismatch()
    {
        using var server = await OwnDevicesServer.StartAsync("APHONE");
        await using var verification = await server.Client.RequestDeviceVerificationAsync();
        var transactionId = (await server.NextAsync("m.key.verification.request")).Content.GetProperty("transaction_id").GetString()!;
        await server.DeliverAsync("m.key.verification.ready",
            new JsonObject { ["from_device"] = "APHONE", ["methods"] = new JsonArray("m.sas.v1"), ["transaction_id"] = transactionId });
        await server.NextAsync("m.key.verification.start");

        var phoneStart = new JsonObject
        {
            ["from_device"] = "APHONE",
            ["method"] = "m.sas.v1",
            ["key_agreement_protocols"] = new JsonArray("curve25519-hkdf-sha256"),
            ["hashes"] = new JsonArray("sha256"),
            ["message_authentication_codes"] = new JsonArray("hkdf-hmac-sha256.v2"),
            ["short_authentication_string"] = new JsonArray("decimal", "emoji"),
            ["transaction_id"] = transactionId
        };
        await server.DeliverAsync("m.key.verification.start", phoneStart);
        var commitment = (await server.NextAsync("m.key.verification.accept")).Content.GetProperty("commitment").GetString();
        var phone = new SasKeyAgreement();
        await server.DeliverAsync("m.key.verification.key", new JsonObject { ["transaction_id"] = transactionId, ["key"] = phone.PublicKey });
        var ourKey = (await server.NextAsync("m.key.verification.key")).Content.GetProperty("key").GetString()!;
        await Assert.That(SasKeyAgreement.CalculateCommitment(ourKey, JsonSerializer.SerializeToElement(phoneStart))).IsEqualTo(commitment);
        phone.SetTheirKey(ourKey);

        var emojis = await verification.GetEmojisAsync();
        await Assert.That(emojis).IsEquivalentTo(phone.GetEmojis(User, "APHONE", phone.PublicKey, User, "BOT", ourKey, transactionId));

        await verification.CancelAsync();
        var cancel = (await server.NextAsync("m.key.verification.cancel")).Content;
        await Assert.That(cancel.GetProperty("code").GetString()).IsEqualTo("m.mismatched_sas");
        await Assert.That(async () => await verification.ConfirmAsync()).Throws<VerificationCancelledException>();
    }

    [Test]
    public async Task OtherDeviceDeclines_GetEmojisThrows()
    {
        using var server = await OwnDevicesServer.StartAsync("PHONE");
        await using var verification = await server.Client.RequestDeviceVerificationAsync();
        var transactionId = (await server.NextAsync("m.key.verification.request")).Content.GetProperty("transaction_id").GetString()!;

        await server.DeliverAsync("m.key.verification.cancel",
            new JsonObject { ["transaction_id"] = transactionId, ["code"] = "m.user", ["reason"] = "Declined" });

        var thrown = await Assert.That(async () => await verification.GetEmojisAsync()).Throws<VerificationCancelledException>();
        await Assert.That(thrown!.Code).IsEqualTo("m.user");
        // The next attempt can start right away.
        await using var next = await server.Client.RequestDeviceVerificationAsync();
    }

    [Test]
    public async Task NoOtherVerifiedDevice_Throws()
    {
        using var server = await OwnDevicesServer.StartAsync("PHONE", phoneCrossSigned: false);
        await Assert.That(async () => await server.Client.RequestDeviceVerificationAsync())
            .Throws<InvalidOperationException>().WithMessageContaining("no other verified device");
    }

    [Test]
    public async Task Approving_ComparesEmojis_SignsTheNewDevice_AndSendsItTheKeys()
    {
        using var server = await OwnDevicesServer.StartVerifiedAsync();
        server.Context.ReadUpdates();
        await server.DeliverRequestAsync("txn-approve");
        var request = ReadVerificationRequest(server);
        await Assert.That(request.DeviceId).IsEqualTo("PHONE");
        await Assert.That(request.DeviceName).IsEqualTo("Element X on Pixel");

        await using var verification = await request.AcceptAsync();
        var ready = await server.NextAsync("m.key.verification.ready");
        await Assert.That(ready.Recipient).IsEqualTo("PHONE");
        await Assert.That(ready.Content.GetProperty("from_device").GetString()).IsEqualTo("BOT");
        await Assert.That(ready.Content.GetProperty("transaction_id").GetString()).IsEqualTo("txn-approve");

        // "BOT" sorts before "PHONE", so our start counts and the phone accepts it.
        var start = await server.NextAsync("m.key.verification.start");
        var phone = new SasKeyAgreement();
        await server.DeliverAsync("m.key.verification.accept", new JsonObject
        {
            ["transaction_id"] = "txn-approve",
            ["key_agreement_protocol"] = "curve25519-hkdf-sha256",
            ["hash"] = "sha256",
            ["message_authentication_code"] = "hkdf-hmac-sha256.v2",
            ["short_authentication_string"] = new JsonArray("emoji", "decimal"),
            ["commitment"] = SasKeyAgreement.CalculateCommitment(phone.PublicKey, start.Content)
        });
        var ourKey = (await server.NextAsync("m.key.verification.key")).Content.GetProperty("key").GetString()!;
        phone.SetTheirKey(ourKey);
        await server.DeliverAsync("m.key.verification.key", new JsonObject { ["transaction_id"] = "txn-approve", ["key"] = phone.PublicKey });
        await Assert.That(await verification.GetEmojisAsync())
            .IsEquivalentTo(phone.GetEmojis(User, "BOT", ourKey, User, "PHONE", phone.PublicKey, "txn-approve"));

        var confirmed = verification.ConfirmAsync();
        // Our MAC vouches for the master key too; matrix-rust-sdk only asks for the keys after it saw that.
        var mac = (await server.NextAsync("m.key.verification.mac")).Content;
        var ourInfo = $"MATRIX_KEY_VERIFICATION_MAC{User}BOT{User}PHONE{"txn-approve"}";
        var masterKeyId = $"ed25519:{server.MasterKey}";
        await Assert.That(mac.GetProperty("mac").GetProperty(masterKeyId).GetString())
            .IsEqualTo(phone.CalculateMac(server.MasterKey, ourInfo + masterKeyId));
        var keyIds = string.Join(',', new[] { "ed25519:BOT", masterKeyId }.OrderBy(id => id, StringComparer.Ordinal));
        await Assert.That(mac.GetProperty("keys").GetString()).IsEqualTo(phone.CalculateMac(keyIds, ourInfo + "KEY_IDS"));

        // A request that comes before this device checked the phone's MAC waits for it.
        await server.DeliverSecretRequestAsync("m.cross_signing.self_signing", "request-self-signing");
        await Assert.That(server.NothingSent).IsTrue();
        await server.DeliverAsync("m.key.verification.mac", server.PhoneMac(phone, "txn-approve"));

        var secret = server.DecryptForPhone((await server.NextAsync("m.room.encrypted")).Content);
        await Assert.That(secret.GetProperty("type").GetString()).IsEqualTo("m.secret.send");
        await Assert.That(secret.GetProperty("content").GetProperty("request_id").GetString()).IsEqualTo("request-self-signing");
        await Assert.That(secret.GetProperty("content").GetProperty("secret").GetString()).IsEqualTo(server.Secrets["m.cross_signing.self_signing"]);
        await server.NextAsync("m.key.verification.done");
        await Assert.That(server.PhoneIsSignedByUs).IsTrue();
        await server.DeliverAsync("m.key.verification.done", new JsonObject { ["transaction_id"] = "txn-approve" });
        await confirmed;

        // Later requests are answered right away, for secrets this device holds (including the backup key).
        await server.DeliverSecretRequestAsync("org.example.unknown", "request-unknown");
        await Assert.That(server.NothingSent).IsTrue();
        await server.DeliverSecretRequestAsync("m.megolm_backup.v1", "request-backup");
        var backup = server.DecryptForPhone((await server.NextAsync("m.room.encrypted")).Content);
        await Assert.That(backup.GetProperty("content").GetProperty("secret").GetString()).IsEqualTo(server.Secrets["m.megolm_backup.v1"]);
        await server.DeliverSecretRequestAsync("m.cross_signing.master", "request-master");
        var master = server.DecryptForPhone((await server.NextAsync("m.room.encrypted")).Content);
        await Assert.That(master.GetProperty("content").GetProperty("secret").GetString()).IsEqualTo(server.Secrets["m.cross_signing.master"]);
    }

    [Test]
    public async Task DecliningARequest_TellsTheOtherDevice()
    {
        using var server = await OwnDevicesServer.StartVerifiedAsync();
        server.Context.ReadUpdates();
        await server.DeliverRequestAsync("txn-decline");
        var request = ReadVerificationRequest(server);

        await request.DeclineAsync();

        var cancel = await server.NextAsync("m.key.verification.cancel");
        await Assert.That(cancel.Recipient).IsEqualTo("PHONE");
        await Assert.That(cancel.Content.GetProperty("code").GetString()).IsEqualTo("m.user");
        await Assert.That(request.Expired.IsCancellationRequested).IsFalse();
    }

    [Test]
    public async Task WithdrawnRequest_Expires_AndCantBeAccepted()
    {
        using var server = await OwnDevicesServer.StartVerifiedAsync();
        server.Context.ReadUpdates();
        await server.DeliverRequestAsync("txn-withdrawn");
        var request = ReadVerificationRequest(server);

        // Another device of the account accepted it.
        await server.DeliverAsync("m.key.verification.cancel",
            new JsonObject { ["transaction_id"] = "txn-withdrawn", ["code"] = "m.accepted", ["reason"] = "Accepted elsewhere" });

        await Assert.That(request.Expired.IsCancellationRequested).IsTrue();
        await Assert.That(async () => await request.AcceptAsync()).Throws<InvalidOperationException>().WithMessageContaining("expired");
        // The next request comes through.
        await server.DeliverRequestAsync("txn-next");
        await Assert.That(ReadVerificationRequest(server).TransactionId).IsEqualTo("txn-next");
    }

    [Test]
    public async Task RequestsThatAreTooOld_OrWhileAnotherWaits_AreIgnored()
    {
        using var server = await OwnDevicesServer.StartVerifiedAsync();
        server.Context.ReadUpdates();

        await server.DeliverRequestAsync("txn-old", DateTimeOffset.UtcNow.AddMinutes(-11));
        await Assert.That(server.Context.ReadUpdates()).IsEmpty();

        await server.DeliverRequestAsync("txn-first");
        await server.DeliverRequestAsync("txn-second");
        var requests = server.Context.ReadUpdates().Select(u => u.Value).OfType<Request>().ToList();
        await Assert.That(requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task DeviceWithoutTheAccountsKeys_GetsNoRequest()
    {
        using var server = await OwnDevicesServer.StartAsync("PHONE", phoneCrossSigned: false);
        server.Context.ReadUpdates();
        await server.DeliverRequestAsync("txn-unverified");
        await Assert.That(server.Context.ReadUpdates().Select(u => u.Value).OfType<Request>()).IsEmpty();
        await Assert.That(server.NothingSent).IsTrue();
    }

    [Test]
    public async Task SecretRequestFromADeviceThatIsntVerified_IsNotAnswered()
    {
        using var server = await OwnDevicesServer.StartVerifiedAsync();
        await server.DeliverSecretRequestAsync("m.cross_signing.self_signing", "request-unverified");
        await Assert.That(server.NothingSent).IsTrue();
    }

    [Test]
    public async Task AcceptAndDecline_ForwardCallerCancellationToHttpCalls()
    {
        using var server = await OwnDevicesServer.StartVerifiedAsync();
        server.Context.ReadUpdates();
        await server.DeliverRequestAsync("txn-cancel-accept");
        var acceptRequest = ReadVerificationRequest(server);

        var originalSend = server.Context.Send!;
        var httpStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var httpCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Context.Send = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/keys/query", StringComparison.Ordinal) ||
                request.RequestUri.AbsolutePath.Contains("/sendToDevice/m.key.verification.cancel/", StringComparison.Ordinal))
            {
                using var _ = token.Register(() => httpCanceled.TrySetResult());
                httpStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return await originalSend(request, token);
        };

        using (var cts = new CancellationTokenSource())
        {
            var accept = acceptRequest.AcceptAsync(cts.Token);
            await httpStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => accept);
        }
        await httpCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        httpStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        httpCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cts = new CancellationTokenSource())
        {
            var decline = acceptRequest.DeclineAsync(cancellationToken: cts.Token);
            await httpStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => decline);
        }
        await httpCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task OwnDeviceVerification_RejectsApprovingDevice_WhenMasterKeyMacIsOmittedOrMismatched(bool includeMasterKey, bool wrongMasterKey)
    {
        using var server = await OwnDevicesServer.StartAsync("PHONE");
        await using var verification = await server.Client.RequestDeviceVerificationAsync();
        var transactionId = (await server.NextAsync("m.key.verification.request")).Content.GetProperty("transaction_id").GetString()!;
        await server.DeliverAsync("m.key.verification.ready",
            new JsonObject { ["from_device"] = "PHONE", ["methods"] = new JsonArray("m.sas.v1"), ["transaction_id"] = transactionId });

        var start = await server.NextAsync("m.key.verification.start");
        var phone = new SasKeyAgreement();
        await server.DeliverAsync("m.key.verification.accept", new JsonObject
        {
            ["transaction_id"] = transactionId,
            ["key_agreement_protocol"] = "curve25519-hkdf-sha256",
            ["hash"] = "sha256",
            ["message_authentication_code"] = "hkdf-hmac-sha256.v2",
            ["short_authentication_string"] = new JsonArray("emoji"),
            ["commitment"] = SasKeyAgreement.CalculateCommitment(phone.PublicKey, start.Content)
        });
        var ourKey = (await server.NextAsync("m.key.verification.key")).Content.GetProperty("key").GetString()!;
        phone.SetTheirKey(ourKey);
        await server.DeliverAsync("m.key.verification.key", new JsonObject { ["transaction_id"] = transactionId, ["key"] = phone.PublicKey });

        await verification.GetEmojisAsync();
        var confirmed = verification.ConfirmAsync();
        await server.NextAsync("m.key.verification.mac");
        var macContent = server.PhoneMac(phone, transactionId, includeMasterKey: includeMasterKey,
            masterKeyOverride: wrongMasterKey ? CryptoPrimitives.ToBase64(Ed25519KeyPair.Generate().PublicKey) : null);
        await server.DeliverAsync("m.key.verification.mac", macContent);

        var ex = await Assert.ThrowsAsync<VerificationCancelledException>(() => confirmed);
        await Assert.That(ex!.Code).IsEqualTo("m.key_mismatch");
        var cancel = await server.NextAsync("m.key.verification.cancel");
        await Assert.That(cancel.Content.GetProperty("code").GetString()).IsEqualTo("m.key_mismatch");
        await Assert.That(server.Client.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
        await Assert.That(server.Store.Data.VerifiedMasterKey).IsNull();
    }

    [Test]
    public async Task OwnDeviceVerification_RefusesWhenDeviceIdCollidesWithCrossSigningKey()
    {
        using var server = await OwnDevicesServer.StartAsync("PHONE", collideDeviceIdWithMasterKey: true);
        await Assert.That(async () => await server.Client.RequestDeviceVerificationAsync())
            .Throws<InvalidOperationException>()
            .WithMessageMatching("*matches a cross-signing key*");
    }

    private static DeviceVerificationRequest ReadVerificationRequest(OwnDevicesServer server)
        => server.Context.ReadUpdates().Select(u => u.Value is Request { Value: DeviceVerificationRequest request } ? request : null)
            .OfType<DeviceVerificationRequest>().Single();

    /// <summary>A server with our account's identity and a second, cross-signed device the test speaks for.</summary>
    private sealed class OwnDevicesServer : IDisposable
    {
        private readonly Ed25519KeyPair _master = Ed25519KeyPair.Generate();
        private readonly Ed25519KeyPair _selfSigning = Ed25519KeyPair.Generate();
        private readonly Ed25519KeyPair _userSigning = Ed25519KeyPair.Generate();
        private readonly Curve25519KeyPair _backupKey = Curve25519KeyPair.Generate();
        private readonly OlmAccount _phone = OlmAccount.Create();
        private readonly string _phoneId;
        private readonly bool _phoneCrossSigned;
        private readonly bool _collideDeviceIdWithMasterKey;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"rsmatrix-verification-{Guid.NewGuid():N}");
        private readonly Channel<(string Type, string Recipient, JsonElement Content)> _toDevice =
            Channel.CreateUnbounded<(string, string, JsonElement)>();
        private readonly object _lock = new();
        private JsonObject? _ownDeviceKeys;
        private readonly List<string> _ownOneTimeKeys = [];
        /// <summary>The phone's device keys with our signature, once this device signed it.</summary>
        private JsonObject? _phoneSignedByUs;
        private readonly Dictionary<string, string> _accountData = [];

        private OwnDevicesServer(string phoneId, bool phoneCrossSigned, bool collideDeviceIdWithMasterKey = false)
        {
            _phoneId = phoneId;
            _phoneCrossSigned = phoneCrossSigned;
            _collideDeviceIdWithMasterKey = collideDeviceIdWithMasterKey;
            _phone.GenerateOneTimeKeys(1);
            Context.Send = (request, _) => Task.FromResult(Respond(request));
        }

        public string PhoneId => _phoneId;
        public string MasterKey => CryptoPrimitives.ToBase64(_master.PublicKey);

        public bool PhoneIsSignedByUs
        {
            get
            {
                lock (_lock)
                    return _phoneSignedByUs != null &&
                        CrossSigning.IsSignedBy(JsonSerializer.SerializeToElement(_phoneSignedByUs), User, CryptoPrimitives.ToBase64(_selfSigning.PublicKey));
            }
        }

        /// <summary>
        /// A server where this device is verified with the recovery key and holds the account's keys, and the phone is a
        /// new login that isn't cross-signed yet.
        /// </summary>
        public static async Task<OwnDevicesServer> StartVerifiedAsync(string phoneId = "PHONE")
        {
            var server = await StartAsync(phoneId, phoneCrossSigned: false);
            var recoveryKey = SecretStorage.CreateRecoveryKey();
            var key = SecretStorage.DecodeRecoveryKey(recoveryKey);
            server._accountData[SecretStorage.DefaultKeyType] = new JsonObject { ["key"] = "testkey" }.ToJsonString();
            server._accountData[SecretStorage.KeyType("testkey")] = SecretStorage.CreateKeyDescription(key).ToJsonString();
            foreach (var (name, secret) in server.Secrets)
                server._accountData[name] = new JsonObject { ["encrypted"] = new JsonObject { ["testkey"] = SecretStorage.Encrypt(key, name, secret) } }.ToJsonString();
            await server.Client.VerifyWithRecoveryKeyAsync(recoveryKey);
            await Assert.That(server.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
            return server;
        }

        /// <summary>The phone's request to verify it, as Element X sends it.</summary>
        public Task DeliverRequestAsync(string transactionId, DateTimeOffset? sentAt = null)
            => DeliverAsync("m.key.verification.request", new JsonObject
            {
                ["from_device"] = _phoneId,
                ["methods"] = new JsonArray("m.sas.v1"),
                ["timestamp"] = (sentAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
                ["transaction_id"] = transactionId
            });

        public Task DeliverSecretRequestAsync(string name, string requestId)
            => DeliverAsync("m.secret.request", new JsonObject
            {
                ["name"] = name,
                ["action"] = "request",
                ["requesting_device_id"] = _phoneId,
                ["request_id"] = requestId
            });

        /// <summary>Decrypts a message we sent to the phone over Olm and returns its payload.</summary>
        public JsonElement DecryptForPhone(JsonElement encrypted)
        {
            var ciphertext = encrypted.GetProperty("ciphertext").GetProperty(CryptoPrimitives.ToBase64(_phone.IdentityKey));
            var body = ciphertext.GetProperty("body").GetString()!;
            byte[] plaintext;
            if (_phoneSession == null)
                (_phoneSession, plaintext) = _phone.CreateInboundSession(CryptoPrimitives.FromBase64(encrypted.GetProperty("sender_key").GetString()!), body);
            else
                plaintext = _phoneSession.Decrypt(ciphertext.GetProperty("type").GetInt32(), body);
            return JsonSerializer.Deserialize<JsonElement>(plaintext);
        }

        private OlmSession? _phoneSession;

        /// <summary>Whether this device sent nothing to other devices since the last read.</summary>
        public bool NothingSent => !_toDevice.Reader.TryPeek(out _);

        public MatrixTestContext Context { get; } = new();
        public MatrixClient Client => Context.Client;
        public EncryptionStore Store { get; private set; } = null!;

        /// <summary>The account's private cross-signing and backup keys by secret name.</summary>
        public Dictionary<string, string> Secrets => new()
        {
            ["m.cross_signing.master"] = CryptoPrimitives.ToBase64(_master.Seed),
            ["m.cross_signing.self_signing"] = CryptoPrimitives.ToBase64(_selfSigning.Seed),
            ["m.cross_signing.user_signing"] = CryptoPrimitives.ToBase64(_userSigning.Seed),
            ["m.megolm_backup.v1"] = CryptoPrimitives.ToBase64(_backupKey.PrivateKey)
        };

        public string OwnSigningKey
        {
            get { lock (_lock) return _ownDeviceKeys!["keys"]!["ed25519:BOT"]!.GetValue<string>(); }
        }

        public bool OwnDeviceIsCrossSigned
        {
            get
            {
                lock (_lock)
                    return CrossSigning.IsSignedBy(JsonSerializer.SerializeToElement(_ownDeviceKeys), User, CryptoPrimitives.ToBase64(_selfSigning.PublicKey));
            }
        }

        public static async Task<OwnDevicesServer> StartAsync(string phoneId, bool phoneCrossSigned = true,
            bool collideDeviceIdWithMasterKey = false)
        {
            var server = new OwnDevicesServer(phoneId, phoneCrossSigned, collideDeviceIdWithMasterKey);
            server.Store = EncryptionStore.Open(server._directory, User, "BOT");
            server.Client.Encryption = await EncryptionEngine.StartAsync(server.Store, server.Client, recoveryKey: null);
            await Assert.That(server.Client.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
            return server;
        }

        public async Task<(string Recipient, JsonElement Content)> NextAsync(string type)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var (actualType, recipient, content) = await _toDevice.Reader.ReadAsync(timeout.Token);
            await Assert.That(actualType).IsEqualTo(type);
            return (recipient, content);
        }

        public Task DeliverAsync(string type, JsonObject content)
            => Context.Process(new JsonObject
            {
                ["next_batch"] = "next",
                ["to_device"] = new JsonObject
                {
                    ["events"] = new JsonArray(new JsonObject { ["type"] = type, ["sender"] = User, ["content"] = content })
                }
            }.ToJsonString());

        public JsonObject PhoneMac(SasKeyAgreement phone, string transactionId, bool includeMasterKey = true,
            string? masterKeyOverride = null)
        {
            var info = $"MATRIX_KEY_VERIFICATION_MAC{User}{_phoneId}{User}BOT{transactionId}";
            var deviceKeyId = $"ed25519:{_phoneId}";
            var macs = new JsonObject
            {
                [deviceKeyId] = phone.CalculateMac(CryptoPrimitives.ToBase64(_phone.SigningKey), info + deviceKeyId),
            };
            if (includeMasterKey)
            {
                var masterKey = masterKeyOverride ?? CryptoPrimitives.ToBase64(_master.PublicKey);
                var masterKeyId = $"ed25519:{masterKey}";
                macs[masterKeyId] = phone.CalculateMac(masterKey, info + masterKeyId);
            }
            var keyIds = macs.Select(p => p.Key).OrderBy(id => id, StringComparer.Ordinal);
            return new JsonObject
            {
                ["transaction_id"] = transactionId,
                ["mac"] = macs,
                ["keys"] = phone.CalculateMac(string.Join(',', keyIds), info + "KEY_IDS")
            };
        }

        /// <summary>Sends the requested secrets over a new Olm session, like the phone answering the secret requests.</summary>
        public async Task DeliverSecretsAsync(Dictionary<string, string> requestIdsByName)
        {
            string identityKey, oneTimeKey, signingKey;
            lock (_lock)
            {
                identityKey = _ownDeviceKeys!["keys"]!["curve25519:BOT"]!.GetValue<string>();
                signingKey = _ownDeviceKeys["keys"]!["ed25519:BOT"]!.GetValue<string>();
                oneTimeKey = _ownOneTimeKeys[^1];
            }
            var session = _phone.CreateOutboundSession(CryptoPrimitives.FromBase64(identityKey), CryptoPrimitives.FromBase64(oneTimeKey));
            foreach (var (name, requestId) in requestIdsByName)
            {
                var payload = new JsonObject
                {
                    ["type"] = "m.secret.send",
                    ["content"] = new JsonObject { ["request_id"] = requestId, ["secret"] = Secrets[name] },
                    ["sender"] = User,
                    ["sender_device"] = _phoneId,
                    ["keys"] = new JsonObject { ["ed25519"] = CryptoPrimitives.ToBase64(_phone.SigningKey) },
                    ["recipient"] = User,
                    ["recipient_keys"] = new JsonObject { ["ed25519"] = signingKey }
                };
                var (type, body) = session.Encrypt(Encoding.UTF8.GetBytes(payload.ToJsonString()));
                await DeliverAsync("m.room.encrypted", new JsonObject
                {
                    ["algorithm"] = EncryptionEngine.OlmAlgorithm,
                    ["sender_key"] = CryptoPrimitives.ToBase64(_phone.IdentityKey),
                    ["ciphertext"] = new JsonObject { [identityKey] = new JsonObject { ["type"] = type, ["body"] = body } }
                });
            }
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
                    if (upload["one_time_keys"] is JsonObject oneTimeKeys)
                        _ownOneTimeKeys.AddRange(oneTimeKeys.Select(k => k.Value!["key"]!.GetValue<string>()));
                }
                return MatrixTestContext.Json("""{"one_time_key_counts":{"signed_curve25519":50}}""");
            }
            if (path.EndsWith("/keys/signatures/upload"))
            {
                var signed = JsonNode.Parse(body)![User]!.AsObject();
                lock (_lock)
                {
                    if (signed["BOT"] is JsonObject own)
                        _ownDeviceKeys = own.DeepClone().AsObject();
                    if (signed[_phoneId] is JsonObject phone)
                        _phoneSignedByUs = phone.DeepClone().AsObject();
                }
            }
            if (path.EndsWith("/keys/claim"))
            {
                var (keyId, publicKey) = _phone.UnpublishedOneTimeKeys().First();
                var oneTimeKey = new JsonObject { ["key"] = CryptoPrimitives.ToBase64(publicKey) };
                CanonicalJson.Sign(oneTimeKey, User, $"ed25519:{_phoneId}", data => _phone.Sign(data));
                return MatrixTestContext.Json(new JsonObject
                {
                    ["one_time_keys"] = new JsonObject
                    {
                        [User] = new JsonObject { [_phoneId] = new JsonObject { [$"signed_curve25519:{keyId}"] = oneTimeKey } }
                    }
                }.ToJsonString());
            }
            if (path.Contains("/sendToDevice/"))
            {
                var type = Uri.UnescapeDataString(path.Split('/')[^2]);
                foreach (var (recipient, content) in JsonNode.Parse(body)!["messages"]![User]!.AsObject())
                    _toDevice.Writer.TryWrite((type, recipient, JsonSerializer.SerializeToElement(content)));
            }
            if (path.Contains("/account_data/"))
            {
                var accountDataType = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
                return _accountData.TryGetValue(accountDataType, out var accountData)
                    ? MatrixTestContext.Json(accountData)
                    : MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", System.Net.HttpStatusCode.NotFound);
            }
            return MatrixTestContext.Json("{}");
        }

        private JsonObject QueryKeys()
        {
            var phoneDeviceId = _collideDeviceIdWithMasterKey ? MasterKey : _phoneId;
            var phoneKeys = new JsonObject
            {
                ["user_id"] = User,
                ["device_id"] = phoneDeviceId,
                ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
                ["keys"] = new JsonObject
                {
                    [$"curve25519:{phoneDeviceId}"] = CryptoPrimitives.ToBase64(_phone.IdentityKey),
                    [$"ed25519:{phoneDeviceId}"] = CryptoPrimitives.ToBase64(_phone.SigningKey)
                }
            };
            CanonicalJson.Sign(phoneKeys, User, $"ed25519:{phoneDeviceId}", data => _phone.Sign(data));
            if (_phoneCrossSigned)
                CanonicalJson.Sign(phoneKeys, User, $"ed25519:{CryptoPrimitives.ToBase64(_selfSigning.PublicKey)}", data => _selfSigning.Sign(data));
            lock (_lock)
            {
                if (_phoneSignedByUs != null)
                    phoneKeys = _phoneSignedByUs.DeepClone().AsObject();
            }
            phoneKeys["unsigned"] = new JsonObject { ["device_display_name"] = "Element X on Pixel" };

            var devices = new JsonObject { [phoneDeviceId] = phoneKeys };
            lock (_lock)
            {
                if (_ownDeviceKeys != null)
                    devices["BOT"] = _ownDeviceKeys.DeepClone();
            }
            return new JsonObject
            {
                ["device_keys"] = new JsonObject { [User] = devices },
                ["master_keys"] = new JsonObject { [User] = CrossSigning.CreateKey(User, CrossSigning.Master, _master, null) },
                ["self_signing_keys"] = new JsonObject { [User] = CrossSigning.CreateKey(User, CrossSigning.SelfSigning, _selfSigning, _master) },
                ["user_signing_keys"] = new JsonObject { [User] = CrossSigning.CreateKey(User, CrossSigning.UserSigning, _userSigning, _master) }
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
