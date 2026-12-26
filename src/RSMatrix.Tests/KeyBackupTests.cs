using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RSMatrix.Crypto;
using RSMatrix.Models;

namespace RSMatrix.Tests;

public class KeyBackupTests
{
    private const string BotUser = "@bot:example.org";
    private const string RoomId = "!room:example.org";

    [Test]
    public async Task EncryptAndDecryptSession_Roundtrips_AndRejectsWrongKeyOrTamperedMac()
    {
        var backupKey = Curve25519KeyPair.Generate();
        var wrongKey = Curve25519KeyPair.Generate();
        var outbound = new MegolmOutboundSession();
        var inbound = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey());
        var original = new InboundGroupSession
        {
            RoomId = RoomId,
            SenderUserId = "@alice:example.org",
            SenderKey = "sender-curve",
            SenderEd25519Key = "sender-ed25519",
            Export = inbound.Export(),
            SenderCrossSigned = true
        };

        var encrypted = JsonSerializer.Deserialize<JsonElement>(KeyBackup.EncryptSession(backupKey.PublicKey, original).ToJsonString());
        await Assert.That(encrypted.GetProperty("first_message_index").GetUInt32()).IsEqualTo(0u);
        await Assert.That(encrypted.GetProperty("forwarded_count").GetInt32()).IsEqualTo(0);
        await Assert.That(encrypted.GetProperty("is_verified").GetBoolean()).IsTrue();

        var restored = KeyBackup.DecryptSession(backupKey, RoomId, outbound.SessionId, encrypted);
        await Assert.That(restored).IsNotNull();
        await Assert.That(restored!.RoomId).IsEqualTo(RoomId);
        await Assert.That(restored.SenderKey).IsEqualTo("sender-curve");
        await Assert.That(restored.SenderEd25519Key).IsEqualTo("sender-ed25519");
        await Assert.That(restored.SenderCrossSigned).IsNull();
        await Assert.That(restored.Session.SessionId).IsEqualTo(outbound.SessionId);

        var ciphertext = outbound.Encrypt(Encoding.UTF8.GetBytes("hello from backup"));
        var (plaintext, index) = restored.Session.Decrypt(ciphertext);
        await Assert.That(Encoding.UTF8.GetString(plaintext)).IsEqualTo("hello from backup");
        await Assert.That(index).IsEqualTo(0u);

        await Assert.That(KeyBackup.DecryptSession(wrongKey, RoomId, outbound.SessionId, encrypted)).IsNull();
        await Assert.That(KeyBackup.DecryptSession(backupKey, RoomId, "wrong-session-id", encrypted)).IsNull();

        var tampered = JsonNode.Parse(encrypted.GetRawText())!.AsObject();
        tampered["session_data"]!["mac"] = CryptoPrimitives.ToBase64(new byte[8]);
        await Assert.That(KeyBackup.DecryptSession(backupKey, RoomId, outbound.SessionId,
            JsonSerializer.Deserialize<JsonElement>(tampered.ToJsonString()))).IsNull();
    }

    [Test]
    public async Task SetUpEncryption_CreatesBackup_StoresBackupKey_UploadsSessions_AndNewDeviceRestoresThem()
    {
        using var server = new BackupServer();
        using var first = await server.OpenDeviceAsync("DEV1");
        await Assert.That(first.Context.Client.HasRecoveryKey).IsFalse();

        var recoveryKey = await first.Context.Client.SetUpEncryptionAsync();
        await Assert.That(first.Context.Client.HasRecoveryKey).IsTrue();
        await Assert.That(server.CurrentVersion).IsEqualTo("1");
        await Assert.That(server.AccountData.ContainsKey(KeyBackup.SecretName)).IsTrue();
        await Assert.That(server.AccountData[KeyBackup.PreferenceAccountDataType]).Contains("\"enabled\":true");

        // Send an encrypted message from DEV1, then sync so its outbound Megolm session uploads to the backup.
        var outbound = new MegolmOutboundSession();
        var inbound = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey());
        first.Store.Data.InboundGroupSessions[outbound.SessionId] = new InboundGroupSession
        {
            RoomId = RoomId,
            SenderUserId = "@alice:example.org",
            SenderKey = "alice-curve",
            SenderEd25519Key = "alice-ed",
            Export = inbound.Export(),
            SenderCrossSigned = true
        };
        await first.Context.Process("""{"next_batch":"b1"}""");

        await Assert.That(server.BackedUpSessions.ContainsKey((RoomId, outbound.SessionId))).IsTrue();
        await Assert.That(first.Store.Data.InboundGroupSessions[outbound.SessionId].BackedUpVersion).IsEqualTo("1");

        // Second device verifies with the recovery key and automatically restores the backed-up Megolm session.
        using var second = await server.OpenDeviceAsync("DEV2");
        await Assert.That(second.Context.Client.HasRecoveryKey).IsTrue();
        await second.Context.Client.VerifyWithRecoveryKeyAsync(recoveryKey);
        await Assert.That(second.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(second.Store.Data.InboundGroupSessions.ContainsKey(outbound.SessionId)).IsTrue();

        var encrypted = new JsonObject
        {
            ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
            ["sender_key"] = "alice-curve",
            ["session_id"] = outbound.SessionId,
            ["ciphertext"] = outbound.Encrypt(Encoding.UTF8.GetBytes($$"""
                {"type":"m.room.message","room_id":"{{RoomId}}","content":{"msgtype":"m.text","body":"older history"} }
                """))
        };
        await second.Context.Process($$"""
            {"next_batch":"b2","rooms":{"join":{"{{RoomId}}":{"timeline":{"events":[
              {"type":"m.room.encrypted","sender":"@alice:example.org","event_id":"$old1",
               "origin_server_ts":1700000000000,"content":{{encrypted.ToJsonString()}} }
            ] } } } } }
            """);

        var msg = second.Context.ReadUpdates().Select(u => u.Value).OfType<NewMessage>().Single().Message;
        await Assert.That(msg.Body).IsEqualTo("older history");
        await Assert.That(msg.EncryptionSource).IsEqualTo(MessageEncryptionSource.KeyBackup);
        await Assert.That(msg.IsEncrypted).IsTrue();
    }

    [Test]
    public async Task LegacyRestore_RemainsReadable_AndCarriesOverToReplacementBackupWithoutVerification()
    {
        using var server = new BackupServer();
        server.SeedIdentityWithoutRecoveryKey(backupKey: null);
        using var device = await server.OpenDeviceAsync("DEV_OK");
        var outbound = new MegolmOutboundSession();
        // Older versions set SenderCrossSigned for restored keys even though they had no sender.
        device.Store.Data.InboundGroupSessions[outbound.SessionId] = new InboundGroupSession
        {
            RoomId = RoomId,
            SenderKey = "alice-curve",
            Export = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey()).Export(),
            SenderCrossSigned = true,
            BackedUpVersion = "old"
        };
        device.Store.Save();
        using var reopened = await server.OpenDeviceAsync("DEV_OK", existingDirectory: device.Directory);
        var ciphertext = outbound.Encrypt(Encoding.UTF8.GetBytes($$"""
            {"type":"m.room.message","room_id":"{{RoomId}}","content":{"msgtype":"m.text","body":"restored"} }
            """));
        await reopened.Context.Process(MessageUpdateTests.Sync(MessageUpdateTests.Event("$legacy", "m.room.encrypted", $$"""
            {"algorithm":"{{EncryptionEngine.MegolmAlgorithm}}","session_id":"{{outbound.SessionId}}","ciphertext":"{{ciphertext}}"}
            """)));
        var message = reopened.Context.ReadMessages().Single();
        await Assert.That(message.Body).IsEqualTo("restored");
        await Assert.That(message.EncryptionSource).IsEqualTo(MessageEncryptionSource.KeyBackup);

        await reopened.Context.Client.CreateRecoveryKeyAsync();
        var uploaded = server.BackedUpSessions[(RoomId, outbound.SessionId)];
        await Assert.That(uploaded.GetProperty("is_verified").GetBoolean()).IsFalse();
        var key = KeyBackup.TryParsePrivateKey(reopened.Store.Data.Secrets[KeyBackup.SecretName])!;
        var restored = KeyBackup.DecryptSession(key, RoomId, outbound.SessionId, uploaded)!;
        await Assert.That(restored.Session.Decrypt(ciphertext).MessageIndex).IsEqualTo(0u);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EarlierBackupAndDirectKey_KeepHistoryAndDirectConfirmation(bool backupFirst)
    {
        var outbound = new MegolmOutboundSession();
        var backup = new InboundGroupSession
        {
            RoomId = RoomId, SenderKey = "alice-curve", SenderEd25519Key = "claimed",
            Export = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey()).Export(),
            BackedUpVersion = "1"
        };
        var ciphertext = outbound.Encrypt("old"u8);
        var direct = new InboundGroupSession
        {
            RoomId = RoomId, SenderUserId = "@alice:example.org", SenderKey = "alice-curve", SenderEd25519Key = "alice-ed",
            Export = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey()).Export(),
            SenderCrossSigned = true
        };
        var merged = backupFirst ? backup.Merge(direct) : direct.Merge(backup);
        await Assert.That(Encoding.UTF8.GetString(merged.Session.Decrypt(ciphertext).Plaintext)).IsEqualTo("old");
        await Assert.That(merged.SenderUserId).IsEqualTo(direct.SenderUserId);
        await Assert.That(merged.SenderEd25519Key).IsEqualTo(direct.SenderEd25519Key);
        await Assert.That(merged.HasConfirmedSender).IsTrue();
        await Assert.That(merged.BackedUpVersion).IsEqualTo("1");

        direct.SenderCrossSigned = false;
        backup.SenderCrossSigned = true;
        var unconfirmed = backupFirst ? backup.Merge(direct) : direct.Merge(backup);
        await Assert.That(Encoding.UTF8.GetString(unconfirmed.Session.Decrypt(ciphertext).Plaintext)).IsEqualTo("old");
        await Assert.That(unconfirmed.IsBackupOnly).IsTrue();

        direct.SenderCrossSigned = true;
        await Assert.That(unconfirmed.Merge(direct).HasConfirmedSender).IsTrue();
    }

    [Test]
    [Arguments("mallory-curve", RoomId)]
    [Arguments("alice-curve", "!other:example.org")]
    public async Task ConfirmedDirectKeyWithAnotherOwnerOrRoom_DoesNotReplaceARestoredKey(string senderKey, string roomId)
    {
        var outbound = new MegolmOutboundSession();
        var export = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey()).Export();
        var backup = new InboundGroupSession { RoomId = RoomId, SenderKey = "alice-curve", Export = export };
        var passedOn = new InboundGroupSession
        {
            RoomId = roomId, SenderUserId = "@mallory:example.org", SenderKey = senderKey, Export = export, SenderCrossSigned = true
        };
        await Assert.That(backup.Merge(passedOn)).IsSameReferenceAs(backup);
    }

    [Test]
    public async Task InconsistentBackupCannotReplaceADirectlyReceivedKey()
    {
        var outbound = new MegolmOutboundSession();
        var earlier = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey());
        outbound.Encrypt("first"u8);
        var direct = new InboundGroupSession
        {
            RoomId = RoomId, SenderUserId = "@alice:example.org", SenderKey = "alice-curve", SenderCrossSigned = true,
            Export = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey()).Export()
        };
        var damaged = CryptoPrimitives.FromBase64(earlier.Export());
        damaged[5] ^= 1; // Damage the ratchet but leave the session ID intact.
        var backup = new InboundGroupSession { RoomId = RoomId, SenderKey = direct.SenderKey, Export = CryptoPrimitives.ToBase64(damaged) };
        var next = outbound.Encrypt("next"u8);
        foreach (var merged in new[] { direct.Merge(backup), backup.Merge(direct) })
        {
            await Assert.That(Encoding.UTF8.GetString(merged.Session.Decrypt(next).Plaintext)).IsEqualTo("next");
            await Assert.That(merged.HasConfirmedSender).IsTrue();
        }
    }

    [Test]
    public async Task CreateRecoveryKey_KeepsExistingBackup_AndFinishesAccountWithoutRecoveryKey()
    {
        using var server = new BackupServer();
        var existingBackupKey = Curve25519KeyPair.Generate();
        server.SeedIdentityWithoutRecoveryKey(existingBackupKey);

        using var device = await server.OpenDeviceAsync("DEV1", seedVerifiedWithSecrets: existingBackupKey);
        await Assert.That(device.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(device.Context.Client.HasRecoveryKey).IsFalse();

        var versionBefore = server.CurrentVersion;
        var masterBefore = server.MasterPublicKey;

        var recoveryKey = await device.Context.Client.CreateRecoveryKeyAsync();
        await Assert.That(device.Context.Client.HasRecoveryKey).IsTrue();
        await Assert.That(server.CurrentVersion).IsEqualTo(versionBefore);
        await Assert.That(server.MasterPublicKey).IsEqualTo(masterBefore);

        // Another device can now verify with that recovery key and gets the same backup key.
        using var device2 = await server.OpenDeviceAsync("DEV2");
        await Assert.That(device2.Context.Client.HasRecoveryKey).IsTrue();
        await device2.Context.Client.VerifyWithRecoveryKeyAsync(recoveryKey);
        await Assert.That(device2.Store.Data.Secrets[KeyBackup.SecretName])
            .IsEqualTo(CryptoPrimitives.ToBase64(existingBackupKey.PrivateKey));
    }

    [Test]
    public async Task CreateRecoveryKey_CreatesBackupWhenAccountHasNone_AndFailsWithoutSigningKeys()
    {
        using var server = new BackupServer();
        server.SeedIdentityWithoutRecoveryKey(backupKey: null);

        using var noSecrets = await server.OpenDeviceAsync("DEV_NO_KEYS", seedVerifiedWithoutSecrets: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => noSecrets.Context.Client.CreateRecoveryKeyAsync());

        using var verified = await server.OpenDeviceAsync("DEV_OK", seedVerifiedWithSecrets: null);
        var key = await verified.Context.Client.CreateRecoveryKeyAsync();
        await Assert.That(string.IsNullOrWhiteSpace(key)).IsFalse();
        await Assert.That(server.CurrentVersion).IsNotNull();
        await Assert.That(verified.Context.Client.HasRecoveryKey).IsTrue();
    }

    [Test]
    public async Task KeyBackupPreferenceDisabled_PreventsUploadingSessions()
    {
        using var server = new BackupServer();
        using var device = await server.OpenDeviceAsync("DEV1");
        await device.Context.Client.SetUpEncryptionAsync();

        // Simulate another client disabling key backup in m.key_backup.
        server.AccountData[KeyBackup.PreferenceAccountDataType] = """{"enabled":false}""";

        using var reopened = await server.OpenDeviceAsync("DEV1", existingDirectory: device.Directory);
        var outbound = new MegolmOutboundSession();
        reopened.Store.Data.InboundGroupSessions[outbound.SessionId] = new InboundGroupSession
        {
            RoomId = RoomId,
            SenderUserId = BotUser,
            SenderKey = "self-curve",
            Export = MegolmInboundSession.FromSessionKey(outbound.ExportSessionKey()).Export(),
            SenderCrossSigned = true
        };
        await reopened.Context.Process("""{"next_batch":"b1"}""");

        await Assert.That(server.BackedUpSessions.ContainsKey((RoomId, outbound.SessionId))).IsFalse();
    }

    private sealed class BackupServer : IDisposable
    {
        private readonly List<string> _directories = [];
        private Ed25519KeyPair? _master;
        private Ed25519KeyPair? _selfSigning;
        private Ed25519KeyPair? _userSigning;
        private JsonObject? _uploadedSigningKeys;
        private readonly Dictionary<string, JsonObject> _deviceKeys = [];
        private int _versionCounter;
        private JsonObject? _backupAuthData;

        public string? CurrentVersion { get; private set; }
        public Dictionary<string, string> AccountData { get; } = [];
        public Dictionary<(string RoomId, string SessionId), JsonElement> BackedUpSessions { get; } = [];

        public string? MasterPublicKey => _master != null
            ? CryptoPrimitives.ToBase64(_master.PublicKey)
            : _uploadedSigningKeys?["master_key"]?["keys"]?.AsObject().First().Value?.GetValue<string>();

        public void SeedIdentityWithoutRecoveryKey(Curve25519KeyPair? backupKey)
        {
            _master = Ed25519KeyPair.Generate();
            _selfSigning = Ed25519KeyPair.Generate();
            _userSigning = Ed25519KeyPair.Generate();
            if (backupKey != null)
            {
                CurrentVersion = (++_versionCounter).ToString();
                _backupAuthData = KeyBackup.CreateAuthData(backupKey, BotUser, _master);
            }
        }

        public async Task<DeviceHandle> OpenDeviceAsync(string deviceId, Curve25519KeyPair? seedVerifiedWithSecrets = null,
            bool seedVerifiedWithoutSecrets = false, string? existingDirectory = null)
        {
            var dir = existingDirectory ?? Path.Combine(Path.GetTempPath(), $"rsmatrix-backup-{Guid.NewGuid():N}");
            if (existingDirectory == null)
                _directories.Add(dir);
            var context = new MatrixTestContext();
            context.Send = (req, _) => Task.FromResult(Respond(req, context.Requests[^1].Body));
            var store = EncryptionStore.Open(dir, BotUser, deviceId);

            if ((seedVerifiedWithSecrets != null || seedVerifiedWithoutSecrets || _master != null) && existingDirectory == null
                && (seedVerifiedWithSecrets != null || seedVerifiedWithoutSecrets || deviceId == "DEV_OK"))
            {
                var deviceKeys = new JsonObject
                {
                    ["user_id"] = BotUser,
                    ["device_id"] = deviceId,
                    ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
                    ["keys"] = new JsonObject
                    {
                        [$"curve25519:{deviceId}"] = CryptoPrimitives.ToBase64(store.Data.Account.IdentityKey),
                        [$"ed25519:{deviceId}"] = CryptoPrimitives.ToBase64(store.Data.Account.SigningKey)
                    }
                };
                CanonicalJson.Sign(deviceKeys, BotUser, $"ed25519:{deviceId}", data => store.Data.Account.Sign(data));
                CanonicalJson.Sign(deviceKeys, BotUser, $"ed25519:{CryptoPrimitives.ToBase64(_selfSigning!.PublicKey)}", data => _selfSigning.Sign(data));
                _deviceKeys[deviceId] = deviceKeys;
                store.Data.DeviceKeysUploaded = true;
                if (!seedVerifiedWithoutSecrets)
                {
                    store.Data.Secrets[CrossSigning.SecretName(CrossSigning.Master)] = CryptoPrimitives.ToBase64(_master!.Seed);
                    store.Data.Secrets[CrossSigning.SecretName(CrossSigning.SelfSigning)] = CryptoPrimitives.ToBase64(_selfSigning.Seed);
                    store.Data.Secrets[CrossSigning.SecretName(CrossSigning.UserSigning)] = CryptoPrimitives.ToBase64(_userSigning!.Seed);
                    if (seedVerifiedWithSecrets != null)
                        store.Data.Secrets[KeyBackup.SecretName] = CryptoPrimitives.ToBase64(seedVerifiedWithSecrets.PrivateKey);
                }
                store.Save();
            }

            context.Client.Encryption = await EncryptionEngine.StartAsync(store, context.Client, recoveryKey: null);
            return new DeviceHandle(context, store, dir);
        }

        private HttpResponseMessage Respond(HttpRequestMessage request, string body)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/keys/query"))
                return MatrixTestContext.Json(BuildKeysQuery().ToJsonString());
            if (path.EndsWith("/keys/upload"))
            {
                if (JsonNode.Parse(body)?["device_keys"] is JsonObject dk)
                    _deviceKeys[dk["device_id"]!.GetValue<string>()] = dk;
                return MatrixTestContext.Json("""{"one_time_key_counts":{"signed_curve25519":50}}""");
            }
            if (path.EndsWith("/keys/device_signing/upload"))
            {
                _uploadedSigningKeys = JsonNode.Parse(body)!.AsObject();
                _master = null;
                return MatrixTestContext.Json("{}");
            }
            if (path.EndsWith("/keys/signatures/upload"))
            {
                var uploaded = JsonNode.Parse(body)![BotUser]!.AsObject();
                foreach (var (devId, value) in uploaded)
                    _deviceKeys[devId] = value!.DeepClone().AsObject();
                return MatrixTestContext.Json("{}");
            }
            if (path.Contains("/account_data/"))
            {
                var type = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
                if (request.Method == HttpMethod.Put)
                {
                    AccountData[type] = body;
                    return MatrixTestContext.Json("{}");
                }
                return AccountData.TryGetValue(type, out var content)
                    ? MatrixTestContext.Json(content)
                    : MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", HttpStatusCode.NotFound);
            }
            if (path.EndsWith("/room_keys/version"))
            {
                if (request.Method == HttpMethod.Post)
                {
                    var node = JsonNode.Parse(body)!.AsObject();
                    CurrentVersion = (++_versionCounter).ToString();
                    _backupAuthData = node["auth_data"]!.DeepClone().AsObject();
                    return MatrixTestContext.Json($$"""{"version":"{{CurrentVersion}}"}""");
                }
                if (CurrentVersion == null || _backupAuthData == null)
                    return MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"No backup"}""", HttpStatusCode.NotFound);
                var resp = new JsonObject
                {
                    ["algorithm"] = KeyBackup.Algorithm,
                    ["auth_data"] = _backupAuthData.DeepClone(),
                    ["count"] = BackedUpSessions.Count,
                    ["etag"] = "1",
                    ["version"] = CurrentVersion
                };
                return MatrixTestContext.Json(resp.ToJsonString());
            }
            if (path.EndsWith("/room_keys/keys"))
            {
                if (request.Method == HttpMethod.Put)
                {
                    using var doc = JsonDocument.Parse(body);
                    foreach (var r in doc.RootElement.GetProperty("rooms").EnumerateObject())
                        foreach (var s in r.Value.GetProperty("sessions").EnumerateObject())
                            BackedUpSessions[(r.Name, s.Name)] = s.Value.Clone();
                    return MatrixTestContext.Json($$"""{"count":{{BackedUpSessions.Count}},"etag":"2"}""");
                }
                var rooms = new JsonObject();
                foreach (var ((roomId, sessionId), entry) in BackedUpSessions)
                {
                    if (rooms[roomId] is not JsonObject r)
                        rooms[roomId] = r = new JsonObject { ["sessions"] = new JsonObject() };
                    r["sessions"]![sessionId] = JsonNode.Parse(entry.GetRawText());
                }
                return MatrixTestContext.Json(new JsonObject { ["rooms"] = rooms }.ToJsonString());
            }
            return MatrixTestContext.Json("{}");
        }

        private JsonObject BuildKeysQuery()
        {
            var devices = new JsonObject();
            foreach (var (id, dk) in _deviceKeys)
                devices[id] = dk.DeepClone();
            var response = new JsonObject { ["device_keys"] = new JsonObject { [BotUser] = devices } };
            if (_master != null)
            {
                response["master_keys"] = new JsonObject { [BotUser] = CrossSigning.CreateKey(BotUser, CrossSigning.Master, _master, null) };
                response["self_signing_keys"] = new JsonObject { [BotUser] = CrossSigning.CreateKey(BotUser, CrossSigning.SelfSigning, _selfSigning!, _master) };
                response["user_signing_keys"] = new JsonObject { [BotUser] = CrossSigning.CreateKey(BotUser, CrossSigning.UserSigning, _userSigning!, _master) };
            }
            else if (_uploadedSigningKeys != null)
            {
                response["master_keys"] = new JsonObject { [BotUser] = _uploadedSigningKeys["master_key"]!.DeepClone() };
                response["self_signing_keys"] = new JsonObject { [BotUser] = _uploadedSigningKeys["self_signing_key"]!.DeepClone() };
                response["user_signing_keys"] = new JsonObject { [BotUser] = _uploadedSigningKeys["user_signing_key"]!.DeepClone() };
            }
            return response;
        }

        public void Dispose()
        {
            foreach (var dir in _directories)
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
        }
    }

    private sealed class DeviceHandle(MatrixTestContext context, EncryptionStore store, string directory) : IDisposable
    {
        public MatrixTestContext Context { get; } = context;
        public EncryptionStore Store { get; } = store;
        public string Directory { get; } = directory;
        public void Dispose() => Context.Dispose();
    }
}
