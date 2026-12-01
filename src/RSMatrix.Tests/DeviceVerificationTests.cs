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
        for (var i = 0; i < 3; i++)
        {
            var secretRequest = (await server.NextAsync("m.secret.request")).Content;
            await Assert.That(secretRequest.GetProperty("action").GetString()).IsEqualTo("request");
            secretRequests[secretRequest.GetProperty("name").GetString()!] = secretRequest.GetProperty("request_id").GetString()!;
        }
        await Assert.That(secretRequests.Keys).IsEquivalentTo(["m.cross_signing.master", "m.cross_signing.self_signing", "m.cross_signing.user_signing"]);
        await server.DeliverSecretsAsync(secretRequests);

        await confirmed;
        await Assert.That(server.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(server.OwnDeviceIsCrossSigned).IsTrue();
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

    /// <summary>A server with our account's identity and a second, cross-signed device the test speaks for.</summary>
    private sealed class OwnDevicesServer : IDisposable
    {
        private readonly Ed25519KeyPair _master = Ed25519KeyPair.Generate();
        private readonly Ed25519KeyPair _selfSigning = Ed25519KeyPair.Generate();
        private readonly Ed25519KeyPair _userSigning = Ed25519KeyPair.Generate();
        private readonly OlmAccount _phone = OlmAccount.Create();
        private readonly string _phoneId;
        private readonly bool _phoneCrossSigned;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"rsmatrix-verification-{Guid.NewGuid():N}");
        private readonly Channel<(string Type, string Recipient, JsonElement Content)> _toDevice =
            Channel.CreateUnbounded<(string, string, JsonElement)>();
        private readonly object _lock = new();
        private JsonObject? _ownDeviceKeys;
        private readonly List<string> _ownOneTimeKeys = [];

        private OwnDevicesServer(string phoneId, bool phoneCrossSigned)
        {
            _phoneId = phoneId;
            _phoneCrossSigned = phoneCrossSigned;
            Context.Send = (request, _) => Task.FromResult(Respond(request));
        }

        public MatrixTestContext Context { get; } = new();
        public MatrixClient Client => Context.Client;
        public EncryptionStore Store { get; private set; } = null!;

        /// <summary>The account's private cross-signing keys by secret name.</summary>
        public Dictionary<string, string> Secrets => new()
        {
            ["m.cross_signing.master"] = CryptoPrimitives.ToBase64(_master.Seed),
            ["m.cross_signing.self_signing"] = CryptoPrimitives.ToBase64(_selfSigning.Seed),
            ["m.cross_signing.user_signing"] = CryptoPrimitives.ToBase64(_userSigning.Seed)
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

        public static async Task<OwnDevicesServer> StartAsync(string phoneId, bool phoneCrossSigned = true)
        {
            var server = new OwnDevicesServer(phoneId, phoneCrossSigned);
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

        public JsonObject PhoneMac(SasKeyAgreement phone, string transactionId)
        {
            var info = $"MATRIX_KEY_VERIFICATION_MAC{User}{_phoneId}{User}BOT{transactionId}";
            var deviceKeyId = $"ed25519:{_phoneId}";
            var masterKey = CryptoPrimitives.ToBase64(_master.PublicKey);
            var masterKeyId = $"ed25519:{masterKey}";
            var keyIds = new[] { deviceKeyId, masterKeyId }.OrderBy(id => id, StringComparer.Ordinal);
            return new JsonObject
            {
                ["transaction_id"] = transactionId,
                ["mac"] = new JsonObject
                {
                    [deviceKeyId] = phone.CalculateMac(CryptoPrimitives.ToBase64(_phone.SigningKey), info + deviceKeyId),
                    [masterKeyId] = phone.CalculateMac(masterKey, info + masterKeyId)
                },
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
                lock (_lock)
                    _ownDeviceKeys = JsonNode.Parse(body)![User]!["BOT"]!.DeepClone().AsObject();
            }
            if (path.Contains("/sendToDevice/"))
            {
                var type = Uri.UnescapeDataString(path.Split('/')[^2]);
                foreach (var (recipient, content) in JsonNode.Parse(body)!["messages"]![User]!.AsObject())
                    _toDevice.Writer.TryWrite((type, recipient, JsonSerializer.SerializeToElement(content)));
            }
            if (path.Contains("/account_data/"))
                return MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", System.Net.HttpStatusCode.NotFound);
            return MatrixTestContext.Json("{}");
        }

        private JsonObject QueryKeys()
        {
            var phoneKeys = new JsonObject
            {
                ["user_id"] = User,
                ["device_id"] = _phoneId,
                ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
                ["keys"] = new JsonObject
                {
                    [$"curve25519:{_phoneId}"] = CryptoPrimitives.ToBase64(_phone.IdentityKey),
                    [$"ed25519:{_phoneId}"] = CryptoPrimitives.ToBase64(_phone.SigningKey)
                }
            };
            CanonicalJson.Sign(phoneKeys, User, $"ed25519:{_phoneId}", data => _phone.Sign(data));
            if (_phoneCrossSigned)
                CanonicalJson.Sign(phoneKeys, User, $"ed25519:{CryptoPrimitives.ToBase64(_selfSigning.PublicKey)}", data => _selfSigning.Sign(data));

            var devices = new JsonObject { [_phoneId] = phoneKeys };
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
