using System.Text.Json;
using System.Text.Json.Nodes;
using RSMatrix.Crypto;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Tests;

/// <summary>Runs the encryption engine against a scripted server with one other member, @alice, who has one device.</summary>
public class EncryptionEngineTests
{
    [Test]
    public async Task OwnEncryptedMessage_IsDecryptedAndMarkedEncrypted_AndReplayIsReported()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var sentId = await fixture.Context.Room().SendMessageAsync("secret");
        var sent = fixture.Context.Requests.Last(r => r.Path.Contains("/send/m.room.encrypted/"));
        await Assert.That(sent.Body.Contains("secret")).IsFalse();

        await fixture.ProcessEncryptedEvent(sentId, "@bot:example.org", sent.Body);
        var firstUpdates = fixture.Context.ReadUpdates();
        var message = firstUpdates.Select(update => update.Value).OfType<NewMessage>().Single().Message;
        await Assert.That(message.Body).IsEqualTo("secret");
        await Assert.That(message.IsEncrypted).IsTrue();

        await fixture.ProcessEncryptedEvent("$replay", "@bot:example.org", sent.Body);
        var replayUpdates = fixture.Context.ReadUpdates();
        await Assert.That(replayUpdates.Select(update => update.Value).OfType<NewMessage>()).IsEmpty();
        var issue = replayUpdates.Select(update => update.Value).OfType<ClientIssue>().Single(i => i.Kind == ClientIssueKind.DecryptionFailed);
        await Assert.That(issue.EventId).IsEqualTo("$replay");
        await Assert.That(issue.Message.Contains(sentId)).IsTrue();
    }

    [Test]
    public async Task MalformedEncryptedEdit_ReportsTheEncryptedEnvelopeOnly()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var sentId = await fixture.Context.Room().SendMessageAsync("private text");
        var sent = fixture.Context.Requests.Last(r => r.Path.Contains("/send/m.room.encrypted/"));
        var content = JsonNode.Parse(sent.Body)!;
        content["m.relates_to"] = new JsonObject { ["rel_type"] = "m.replace", ["event_id"] = "$original" };
        await fixture.ProcessEncryptedEvent(sentId, "@bot:example.org", content.ToJsonString());

        var issue = ClientIssueTests.ReadAll(fixture.Context.Client).Single(i => i.Kind == ClientIssueKind.MalformedEvent);
        await Assert.That(issue.Message).Contains("m.new_content");
        await Assert.That(issue.Details!).Contains("ciphertext");
        await Assert.That(issue.Details!).DoesNotContain("private text");
    }

    [Test]
    public async Task UnknownSession_IsReportedAsDecryptionFailed()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await fixture.ProcessEncryptedEvent("$unknown", "@alice:example.org",
            """{"algorithm":"m.megolm.v1.aes-sha2","session_id":"unknown","ciphertext":"AAAA"}""");

        var updates = fixture.Context.ReadUpdates();
        await Assert.That(updates.Select(update => update.Value).OfType<NewMessage>()).IsEmpty();
        var issue = updates.Select(update => update.Value).OfType<ClientIssue>().Single();
        await Assert.That(issue.Kind).IsEqualTo(ClientIssueKind.DecryptionFailed);
        await Assert.That(issue.EventId).IsEqualTo("$unknown");
        await Assert.That(issue.User!.User.UserId.Full).IsEqualTo("@alice:example.org");
    }

    [Test]
    public async Task DeviceWithoutOneTimeKey_IsReportedOncePerSession()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await fixture.Context.Room().SendMessageAsync("first");
        await fixture.Context.Room().SendMessageAsync("second");

        // Sharing is retried for every message, but reported once.
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.EndsWith("/keys/claim"))).IsEqualTo(2);
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/send/m.room.encrypted/"))).IsEqualTo(2);
        var issue = ClientIssueTests.ReadAll(fixture.Context.Client).Single();
        await Assert.That(issue.Kind).IsEqualTo(ClientIssueKind.RoomKeyNotShared);
        await Assert.That(issue.Room).IsSameReferenceAs(fixture.Context.Room());
        await Assert.That(issue.User!.User.UserId.Full).IsEqualTo("@alice:example.org");
        await Assert.That(issue.Message.Contains("ALICE")).IsTrue();
    }

    [Test]
    public async Task SetUpEncryption_CreatesSigningKeysAndRecoveryKey_AndSignsItself()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();

        var recoveryKey = SecretStorage.DecodeRecoveryKey(fixture.SavedRecoveryKeys.Single());
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        var upload = JsonNode.Parse(fixture.Context.Requests.Single(r => r.Path.EndsWith("/keys/device_signing/upload")).Body)!;
        var master = SingleKey(upload["master_key"]!);
        var selfSigning = SingleKey(upload["self_signing_key"]!);
        await Assert.That(Verify(upload["self_signing_key"]!, master)).IsTrue();
        await Assert.That(Verify(upload["user_signing_key"]!, master)).IsTrue();
        var signatures = JsonNode.Parse(fixture.Context.Requests.Single(r => r.Path.EndsWith("/keys/signatures/upload")).Body)!;
        await Assert.That(Verify(signatures[BotUser]!["BOT"]!, selfSigning)).IsTrue();
        await Assert.That(fixture.Store.Data.VerifiedMasterKey).IsEqualTo(master);

        // The private keys are in secret storage, under the saved recovery key.
        var keyId = JsonNode.Parse(fixture.AccountData[SecretStorage.DefaultKeyType])!["key"]!.GetValue<string>();
        var description = JsonSerializer.Deserialize<JsonElement>(fixture.AccountData[SecretStorage.KeyType(keyId)]);
        await Assert.That(SecretStorage.MatchesKeyDescription(recoveryKey, description)).IsTrue();
        foreach (var (usage, property) in new[] { ("master", "master_key"), ("self_signing", "self_signing_key"), ("user_signing", "user_signing_key") })
        {
            var name = $"m.cross_signing.{usage}";
            var secret = JsonSerializer.Deserialize<JsonElement>(fixture.AccountData[name]).GetProperty("encrypted").GetProperty(keyId);
            var privateKey = new Ed25519KeyPair(CryptoPrimitives.FromBase64(SecretStorage.Decrypt(recoveryKey, name, secret)));
            await Assert.That(CryptoPrimitives.ToBase64(privateKey.PublicKey)).IsEqualTo(SingleKey(upload[property]!));
            // This device keeps them too, to verify new devices.
            await Assert.That(fixture.Store.Data.Secrets[name]).IsEqualTo(CryptoPrimitives.ToBase64(privateKey.Seed));
        }
        // Secrets change only after the server accepted the keys, and default_key is written last so other devices never see a half-written key.
        var uploadIndex = fixture.Context.Requests.FindIndex(r => r.Path.EndsWith("/keys/device_signing/upload"));
        var defaultKeyIndex = fixture.Context.Requests.FindIndex(r => r.Path.EndsWith($"/account_data/{SecretStorage.DefaultKeyType}"));
        foreach (var secretName in new[] { "m.cross_signing.master", "m.cross_signing.self_signing", "m.cross_signing.user_signing", KeyBackup.SecretName })
        {
            var secretIndex = fixture.Context.Requests.FindIndex(r => r.Path.EndsWith($"/account_data/{secretName}"));
            await Assert.That(secretIndex).IsGreaterThan(uploadIndex);
            await Assert.That(defaultKeyIndex).IsGreaterThan(secretIndex);
        }
        await Assert.That(ClientIssueTests.ReadAll(fixture.Context.Client).Count).IsEqualTo(0);
    }

    [Test]
    public async Task ResetInAnotherClient_BlocksSendingAndCreatingEncryptedRooms_EvenThoughDeviceKeysWerePublished()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);

        // Another client replaces the account's cross-signing identity, making this device unverified while its keys stay published.
        fixture.OwnIdentity = new TestIdentity();
        await fixture.Context.Process("""{"next_batch":"reset","device_lists":{"changed":["@bot:example.org"]}}""");
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);

        await Assert.That(async () => await fixture.Context.Room().SendMessageAsync("still unverified"))
            .Throws<InvalidOperationException>().WithMessageContaining("not verified").Or.WithMessageContaining("isn't verified");
        await Assert.That(async () => await fixture.Context.Client.CreateRoomAsync("Secrets", encrypted: true))
            .Throws<InvalidOperationException>().WithMessageContaining("isn't verified");
    }

    [Test]
    public async Task AccountWithoutKeys_IsNotReported_AndConnectingCreatesNone()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.SetUpEncryption = false);
        // The server asks for one-time keys.
        await fixture.Context.Process("""{"next_batch":"next","device_one_time_keys_count":{"signed_curve25519":0}}""");

        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.AccountNotSetUp);
        await Assert.That(fixture.Context.Requests.Any(r => r.Path.Contains("/keys/upload") || r.Path.Contains("/keys/device_signing/") ||
            r.Path.Contains("/keys/signatures/") || r.Path.Contains("/account_data/"))).IsFalse();
        await Assert.That(ClientIssueTests.ReadAll(fixture.Context.Client).Count).IsEqualTo(0);
        await Assert.That(async () => await fixture.Context.Room().SendMessageAsync("secret"))
            .Throws<InvalidOperationException>().WithMessageContaining("SetUpEncryptionAsync");
    }

    [Test]
    public async Task ExistingKeys_WithoutRecoveryKey_LeaveDeviceUnverified_UntilVerifiedWithTheKey()
    {
        var recoveryKey = SecretStorage.CreateRecoveryKey();
        var identity = new TestIdentity();
        using var fixture = await EncryptedRoomFixture.StartAsync(f =>
        {
            f.OwnIdentity = identity;
            f.StoreSecret(SecretStorage.DecodeRecoveryKey(recoveryKey), "m.cross_signing.self_signing", CryptoPrimitives.ToBase64(identity.SelfSigning.Seed));
        });

        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
        await Assert.That(fixture.Context.Requests.Any(r => r.Path.Contains("/keys/upload") ||
            r.Path.Contains("/keys/device_signing/") || r.Path.Contains("/keys/signatures/"))).IsFalse();
        await Assert.That(ClientIssueTests.ReadAll(fixture.Context.Client).Count).IsEqualTo(0);
        await Assert.That(async () => await fixture.Context.Client.SetUpEncryptionAsync())
            .Throws<InvalidOperationException>().WithMessageContaining("ResetEncryptionAsync");

        await Assert.That(async () => await fixture.Context.Client.VerifyWithRecoveryKeyAsync(SecretStorage.CreateRecoveryKey()))
            .Throws<ArgumentException>().WithMessageContaining("does not belong");
        await Assert.That(async () => await fixture.Context.Client.VerifyWithRecoveryKeyAsync("not a key"))
            .Throws<ArgumentException>().WithMessageContaining("invalid");
        // A wrong key publishes nothing.
        await Assert.That(fixture.Context.Requests.Any(r => r.Path.Contains("/keys/upload"))).IsFalse();
        await fixture.Context.Client.VerifyWithRecoveryKeyAsync(recoveryKey);

        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        var keyUpload = fixture.Context.Requests.FindIndex(r => r.Path.EndsWith("/keys/upload") && r.Body.Contains("device_keys"));
        await Assert.That(keyUpload).IsGreaterThanOrEqualTo(0);
        await Assert.That(keyUpload).IsLessThan(fixture.Context.Requests.FindIndex(r => r.Path.EndsWith("/keys/signatures/upload")));
        var signatures = JsonNode.Parse(fixture.Context.Requests.Single(r => r.Path.EndsWith("/keys/signatures/upload")).Body)!;
        await Assert.That(Verify(signatures[BotUser]!["BOT"]!, CryptoPrimitives.ToBase64(identity.SelfSigning.PublicKey))).IsTrue();
        // Verifying a verified device does nothing.
        await fixture.Context.Client.VerifyWithRecoveryKeyAsync(recoveryKey);
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.EndsWith("/keys/signatures/upload"))).IsEqualTo(1);
        await Assert.That(ClientIssueTests.ReadAll(fixture.Context.Client).Count).IsEqualTo(0);
    }

    [Test]
    public async Task ExistingKeys_WithoutSecretStorage_CantBeVerifiedWithARecoveryKey()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f =>
        {
            f.OwnIdentity = new TestIdentity();
            f.GivenRecoveryKey = SecretStorage.CreateRecoveryKey();
        });

        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
        await Assert.That(ClientIssueTests.ReadAll(fixture.Context.Client).Count).IsEqualTo(0);
        await Assert.That(async () => await fixture.Context.Client.VerifyWithRecoveryKeyAsync(fixture.GivenRecoveryKey!))
            .Throws<InvalidOperationException>().WithMessageContaining("aren't stored under a recovery key");
    }

    [Test]
    public async Task VerifyWithRecoveryKey_WithoutKeys_PointsToSetUp()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.SetUpEncryption = false);

        await Assert.That(async () => await fixture.Context.Client.VerifyWithRecoveryKeyAsync(SecretStorage.CreateRecoveryKey()))
            .Throws<InvalidOperationException>().WithMessageContaining("SetUpEncryptionAsync");
    }

    [Test]
    public async Task OwnKeysSetUpByAnotherClient_AreReported_AndTheKeyVerifiesThisDevice()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.SetUpEncryption = false);
        var recoveryKey = SecretStorage.CreateRecoveryKey();
        var identity = new TestIdentity();
        fixture.OwnIdentity = identity;
        fixture.StoreSecret(SecretStorage.DecodeRecoveryKey(recoveryKey), "m.cross_signing.self_signing", CryptoPrimitives.ToBase64(identity.SelfSigning.Seed));

        await fixture.Context.Process("""{"next_batch":"next","device_lists":{"changed":["@bot:example.org"]}}""");

        var changed = fixture.Context.ReadUpdates().Select(update => update.Value).OfType<EncryptionChanged>().Single();
        await Assert.That(changed.State).IsEqualTo(EncryptionState.DeviceNotVerified);
        await fixture.Context.Client.VerifyWithRecoveryKeyAsync(recoveryKey);
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
    }

    [Test]
    public async Task OwnKeysResetByAnotherClient_AreReported_ButNotAsAChangedIdentity()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        // Our own setup shows up as a change in the next sync; nothing changed for us.
        await fixture.Context.Process("""{"next_batch":"next","device_lists":{"changed":["@bot:example.org"]}}""");
        await Assert.That(fixture.Context.ReadUpdates()).IsEmpty();
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(fixture.Store.Data.Secrets.Count).IsEqualTo(4);

        var originalMaster = fixture.Store.Data.VerifiedMasterKey;
        fixture.OwnIdentity = new TestIdentity();
        await fixture.Context.Process("""{"next_batch":"next2","device_lists":{"changed":["@bot:example.org"]}}""");

        var updates = fixture.Context.ReadUpdates().Select(update => update.Value).ToList();
        await Assert.That(updates.OfType<EncryptionChanged>().Single().State).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(updates.OfType<ClientIssue>()).IsEmpty();
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(fixture.Store.Data.VerifiedMasterKey).IsEqualTo(originalMaster);
        // Existing secrets are kept during IdentityChanged until the user verifies against a new identity or resets.
        await Assert.That(fixture.Store.Data.Secrets.Count).IsEqualTo(4);
    }

    [Test]
    public async Task ServerSwappingOwnMasterKey_AndResigningOurDevice_MakesDeviceUnverified_AndBlocksSendingToRogueDevice()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var originalMaster = fixture.Store.Data.VerifiedMasterKey;
        var attacker = new TestIdentity();
        fixture.OwnIdentity = attacker;
        fixture.SignOwnDeviceWith(attacker);
        fixture.AddExtraOwnDevice("EVIL", attacker);

        await fixture.Context.Process("""{"next_batch":"swap1","device_lists":{"changed":["@bot:example.org"]}}""");

        var updates = fixture.Context.ReadUpdates().Select(update => update.Value).ToList();
        await Assert.That(updates.OfType<EncryptionChanged>().Single().State).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(fixture.Store.Data.VerifiedMasterKey).IsEqualTo(originalMaster);
        await Assert.That(fixture.Store.Data.Secrets.Count).IsEqualTo(4);

        var toDeviceBefore = fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/"));
        await Assert.That(async () => await fixture.Context.Room().SendMessageAsync("secret"))
            .Throws<InvalidOperationException>();
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/"))).IsEqualTo(toDeviceBefore);

        // Explicitly verifying the new identity with its recovery key restores Operational state.
        var newRecoveryKey = SecretStorage.CreateRecoveryKey();
        fixture.AccountData.Clear();
        attacker.StoreAllSecrets(fixture, newRecoveryKey);
        await fixture.Context.Client.VerifyWithRecoveryKeyAsync(newRecoveryKey);
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(fixture.Store.Data.VerifiedMasterKey).IsEqualTo(CryptoPrimitives.ToBase64(attacker.Master.PublicKey));
    }

    [Test]
    public async Task ServerSwappingOwnMasterKey_WithoutSyncNotification_BlocksSending_AndIsCaughtOnResume()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var attacker = new TestIdentity();
        fixture.OwnIdentity = attacker;
        fixture.SignOwnDeviceWith(attacker);
        fixture.AddExtraOwnDevice("EVIL", attacker);

        // No device_lists.changed arrives, yet sending queries own devices and catches the swapped master key.
        var toDeviceBefore = fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/"));
        await Assert.That(async () => await fixture.Context.Room().SendMessageAsync("secret"))
            .Throws<InvalidOperationException>();
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(fixture.Context.ReadUpdates().Select(u => u.Value).OfType<EncryptionChanged>().Single().State)
            .IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/"))).IsEqualTo(toDeviceBefore);

        // Reopening the store against the swapped server identity stays in IdentityChanged.
        using var resumed = await fixture.ReopenAsync("swap2");
        await Assert.That(resumed.Client.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
    }

    [Test]
    public async Task LegacyStoreWithoutVerifiedMasterKey_MigratesOwnIdentity_AndRejectsSwappedIdentity()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var originalMaster = fixture.Store.Data.VerifiedMasterKey!;

        // Legacy store with private master key secret migrates directly from Secrets.
        fixture.Store.Data.VerifiedMasterKey = null;
        fixture.Store.Data.PinnedMasterKeys[BotUser] = originalMaster;
        fixture.Store.Save();

        using (var resumedFromSecret = await fixture.ReopenAsync("mig0"))
            await Assert.That(resumedFromSecret.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);

        // Legacy store without secrets migrates from PinnedMasterKeys when matching the server.
        fixture.Store.Data.VerifiedMasterKey = null;
        fixture.Store.Data.Secrets.Clear();
        fixture.Store.Data.PinnedMasterKeys[BotUser] = originalMaster;
        fixture.Store.Save();

        using (var resumed = await fixture.ReopenAsync("mig1"))
            await Assert.That(resumed.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);

        var migrated = EncryptionStore.Open(fixture.StoreDirectory, BotUser, "BOT");
        await Assert.That(migrated.Data.VerifiedMasterKey).IsEqualTo(originalMaster);
        await Assert.That(migrated.Data.PinnedMasterKeys.ContainsKey(BotUser)).IsFalse();

        // Simulate the same legacy store when the server swapped the identity before upgrading.
        migrated.Data.VerifiedMasterKey = null;
        migrated.Data.PinnedMasterKeys[BotUser] = originalMaster;
        migrated.Save();

        var attacker = new TestIdentity();
        fixture.OwnIdentity = attacker;
        fixture.SignOwnDeviceWith(attacker);
        using (var resumedSwapped = await fixture.ReopenAsync("mig2"))
            await Assert.That(resumedSwapped.Client.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
    }

    [Test]
    public async Task VerifyWithRecoveryKey_KeepsTheSigningKeysThatMatchThePublishedOnes()
    {
        var recoveryKey = SecretStorage.CreateRecoveryKey();
        var identity = new TestIdentity();
        using var fixture = await EncryptedRoomFixture.StartAsync(f =>
        {
            f.OwnIdentity = identity;
            identity.StoreAllSecrets(f, recoveryKey);
            // A stale user-signing key from an earlier identity.
            f.StoreSecret(SecretStorage.DecodeRecoveryKey(recoveryKey), "m.cross_signing.user_signing",
                CryptoPrimitives.ToBase64(Ed25519KeyPair.Generate().Seed));
        });

        await fixture.Context.Client.VerifyWithRecoveryKeyAsync(recoveryKey);

        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(fixture.Store.Data.Secrets.Keys).IsEquivalentTo(["m.cross_signing.master", "m.cross_signing.self_signing"]);
        await Assert.That(fixture.Store.Data.Secrets["m.cross_signing.master"]).IsEqualTo(CryptoPrimitives.ToBase64(identity.Master.Seed));
        await Assert.That(fixture.Store.Data.Secrets["m.cross_signing.self_signing"]).IsEqualTo(CryptoPrimitives.ToBase64(identity.SelfSigning.Seed));
    }

    [Test]
    public async Task ExistingKeys_WithRecoveryKeyAtLogin_SignsDeviceWithStoredKey()
    {
        var recoveryKey = SecretStorage.CreateRecoveryKey();
        var identity = new TestIdentity();
        using var fixture = await EncryptedRoomFixture.StartAsync(f =>
        {
            f.OwnIdentity = identity;
            f.GivenRecoveryKey = recoveryKey;
            f.StoreSecret(SecretStorage.DecodeRecoveryKey(recoveryKey), "m.cross_signing.self_signing", CryptoPrimitives.ToBase64(identity.SelfSigning.Seed));
        });

        var signatures = JsonNode.Parse(fixture.Context.Requests.Single(r => r.Path.EndsWith("/keys/signatures/upload")).Body)!;
        await Assert.That(Verify(signatures[BotUser]!["BOT"]!, CryptoPrimitives.ToBase64(identity.SelfSigning.PublicKey))).IsTrue();
        await Assert.That(fixture.Context.Requests.Any(r => r.Path.EndsWith("/keys/device_signing/upload"))).IsFalse();
        await Assert.That(fixture.SavedRecoveryKeys.Count).IsEqualTo(0);
        await Assert.That(ClientIssueTests.ReadAll(fixture.Context.Client).Count).IsEqualTo(0);
    }

    [Test]
    public async Task ExistingKeys_WithWrongRecoveryKeyAtLogin_Throws()
    {
        var identity = new TestIdentity();
        await Assert.That(async () => await EncryptedRoomFixture.StartAsync(f =>
        {
            f.OwnIdentity = identity;
            f.GivenRecoveryKey = SecretStorage.CreateRecoveryKey();
            f.StoreSecret(SecretStorage.DecodeRecoveryKey(SecretStorage.CreateRecoveryKey()), "m.cross_signing.self_signing",
                CryptoPrimitives.ToBase64(identity.SelfSigning.Seed));
        })).Throws<ArgumentException>().WithMessageContaining("does not belong");
    }

    [Test]
    public async Task ResetEncryption_ReplacesExistingKeys_ConfirmedWithThePassword()
    {
        var identity = new TestIdentity();
        using var fixture = await EncryptedRoomFixture.StartAsync(f =>
        {
            f.OwnIdentity = identity;
            f.RequirePasswordForSigningKeys = true;
        });
        ClientIssueTests.ReadAll(fixture.Context.Client);

        var newRecoveryKey = await fixture.Context.Client.ResetEncryptionAsync(EncryptedRoomFixture.Password);

        var uploads = fixture.Context.Requests.Where(r => r.Path.EndsWith("/keys/device_signing/upload")).ToList();
        await Assert.That(uploads.Count).IsEqualTo(2);
        var auth = JsonNode.Parse(uploads[1].Body)!["auth"]!;
        await Assert.That(auth["type"]!.GetValue<string>()).IsEqualTo("m.login.password");
        await Assert.That(auth["password"]!.GetValue<string>()).IsEqualTo(EncryptedRoomFixture.Password);
        await Assert.That(auth["session"]!.GetValue<string>()).IsEqualTo("uia-session");
        var master = SingleKey(JsonNode.Parse(uploads[1].Body)!["master_key"]!);
        await Assert.That(master).IsNotEqualTo(CryptoPrimitives.ToBase64(identity.Master.PublicKey));
        await Assert.That(SecretStorage.MatchesKeyDescription(SecretStorage.DecodeRecoveryKey(newRecoveryKey),
            JsonSerializer.Deserialize<JsonElement>(fixture.AccountData[SecretStorage.KeyType(
                JsonNode.Parse(fixture.AccountData[SecretStorage.DefaultKeyType])!["key"]!.GetValue<string>())]))).IsTrue();
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(fixture.Context.Requests.Any(r => r.Path.EndsWith("/keys/signatures/upload"))).IsTrue();
        // A deliberate reset is not reported as a changed identity.
        await Assert.That(ClientIssueTests.ReadAll(fixture.Context.Client).Count).IsEqualTo(0);
    }

    [Test]
    public async Task ResetEncryption_WithARefusedPassword_LeavesSecretStorageAsItWas()
    {
        var identity = new TestIdentity();
        using var fixture = await EncryptedRoomFixture.StartAsync(f =>
        {
            f.OwnIdentity = identity;
            f.RequirePasswordForSigningKeys = true;
            f.RefusePasswordForSigningKeys = true;
            f.StoreSecret(SecretStorage.DecodeRecoveryKey(SecretStorage.CreateRecoveryKey()), "m.cross_signing.self_signing",
                CryptoPrimitives.ToBase64(identity.SelfSigning.Seed));
        });
        var accountDataBefore = new Dictionary<string, string>(fixture.AccountData);

        await Assert.That(async () => await fixture.Context.Client.ResetEncryptionAsync("wrong-password"))
            .Throws<ArgumentException>().WithMessageContaining("The password is wrong.");

        await Assert.That(fixture.AccountData).IsEquivalentTo(accountDataBefore);
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.DeviceNotVerified);
    }

    [Test]
    public async Task DeviceNotCrossSigned_GetsNoRoomKey_ButAWithheldNotice()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.AliceIdentity = null);
        await fixture.Context.Room().SendMessageAsync("first");
        await fixture.Context.Room().SendMessageAsync("second");

        await Assert.That(fixture.Context.Requests.Any(r => r.Path.EndsWith("/keys/claim"))).IsFalse();
        var withheld = fixture.Context.Requests.Single(r => r.Path.Contains("/sendToDevice/m.room_key.withheld/"));
        var content = JsonNode.Parse(withheld.Body)!["messages"]!["@alice:example.org"]!["ALICE"]!;
        await Assert.That(content["code"]!.GetValue<string>()).IsEqualTo("m.unverified");
        await Assert.That(content["room_id"]!.GetValue<string>()).IsEqualTo("!room:example.org");
        var issue = ClientIssueTests.ReadAll(fixture.Context.Client).Single();
        await Assert.That(issue.Kind).IsEqualTo(ClientIssueKind.RoomKeyNotShared);
        await Assert.That(issue.Message.Contains("not cross-signed")).IsTrue();
    }

    [Test]
    public async Task MessageFromDeviceNotCrossSigned_IsNotDelivered_UntilItsOwnerSignsIt()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.AliceIdentity = null);
        var session = new MegolmOutboundSession();
        fixture.Store.Data.InboundGroupSessions[session.SessionId] = new InboundGroupSession
        {
            RoomId = "!room:example.org",
            SenderUserId = "@alice:example.org",
            SenderKey = fixture.AliceIdentityKey,
            Export = MegolmInboundSession.FromSessionKey(session.ExportSessionKey()).Export(),
            SenderCrossSigned = false
        };
        var first = fixture.EncryptFromAlice(session, "first");
        await fixture.ProcessEncryptedEvent("$first", "@alice:example.org", first);
        var firstUpdates = fixture.Context.ReadUpdates();
        await Assert.That(firstUpdates.Select(update => update.Value).OfType<NewMessage>()).IsEmpty();
        var issue = firstUpdates.Select(update => update.Value).OfType<ClientIssue>().Single();
        await Assert.That(issue.Kind).IsEqualTo(ClientIssueKind.DecryptionFailed);
        await Assert.That(issue.Message.Contains("not cross-signed")).IsTrue();

        // Alice cross-signs the device; the next sync lists her as changed.
        fixture.AliceIdentity = new TestIdentity();
        await fixture.Context.Process("""{"next_batch":"next","device_lists":{"changed":["@alice:example.org"]}}""");
        await fixture.ProcessEncryptedEvent("$second", "@alice:example.org", fixture.EncryptFromAlice(session, "second"));
        var secondUpdates = fixture.Context.ReadUpdates();
        var message = secondUpdates.Select(update => update.Value).OfType<NewMessage>().Single().Message;
        await Assert.That(message.Body).IsEqualTo("second");
    }

    [Test]
    [Arguments("@alice:example.org")]
    [Arguments("@mallory:example.org")]
    public async Task RestoredHistory_StaysReadable_AfterAKeyFromADeviceNotCrossSigned(string keySender)
    {
        var alice = OlmAccount.Create();
        using var fixture = await EncryptedRoomFixture.StartAsync(f =>
        {
            f.SetAliceAccount(alice);
            f.AliceIdentity = null;
        });
        var session = new MegolmOutboundSession();
        fixture.Store.Data.InboundGroupSessions[session.SessionId] = new InboundGroupSession
        {
            RoomId = "!room:example.org",
            SenderKey = fixture.AliceIdentityKey,
            Export = MegolmInboundSession.FromSessionKey(session.ExportSessionKey()).Export()
        };
        var old = fixture.EncryptFromAlice(session, "old");

        // Alice shares the session she still uses, or Mallory passes on the key she got from Alice.
        var account = keySender == "@alice:example.org" ? alice : OlmAccount.Create();
        var signingKey = CryptoPrimitives.ToBase64(account.SigningKey);
        var deviceKeys = new JsonObject
        {
            ["user_id"] = keySender,
            ["device_id"] = "PHONE",
            ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
            ["keys"] = new JsonObject
            {
                ["curve25519:PHONE"] = CryptoPrimitives.ToBase64(account.IdentityKey),
                ["ed25519:PHONE"] = signingKey
            }
        };
        CanonicalJson.Sign(deviceKeys, keySender, "ed25519:PHONE", data => account.Sign(data));
        var roomKey = new JsonObject
        {
            ["type"] = "m.room_key",
            ["sender"] = keySender,
            ["recipient"] = "@bot:example.org",
            ["recipient_keys"] = new JsonObject { ["ed25519"] = fixture.OwnDeviceKey("ed25519") },
            ["keys"] = new JsonObject { ["ed25519"] = signingKey },
            ["sender_device_keys"] = deviceKeys,
            ["content"] = new JsonObject
            {
                ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
                ["room_id"] = "!room:example.org",
                ["session_id"] = session.SessionId,
                ["session_key"] = session.ExportSessionKey()
            }
        };
        var toDevice = fixture.EncryptOlmToBot(account, keySender, roomKey.ToJsonString());
        await fixture.Context.Process($$"""{"next_batch":"key","to_device":{"events":[{{toDevice}}] } }""");

        await fixture.ProcessEncryptedEvent("$old", "@alice:example.org", old);
        var message = fixture.Context.ReadUpdates().Select(update => update.Value).OfType<NewMessage>().Single().Message;
        await Assert.That(message.Body).IsEqualTo("old");
        await Assert.That(message.EncryptionSource).IsEqualTo(MessageEncryptionSource.KeyBackup);
    }

    [Test]
    public async Task LegacySessionWithoutTrustInformation_IsNotDecrypted_UntilItsOwnerSignsIt()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.AliceIdentity = null);
        var session = new MegolmOutboundSession();
        fixture.Store.Data.InboundGroupSessions[session.SessionId] = new InboundGroupSession
        {
            RoomId = "!room:example.org",
            SenderUserId = "@alice:example.org",
            SenderKey = fixture.AliceIdentityKey,
            Export = MegolmInboundSession.FromSessionKey(session.ExportSessionKey()).Export(),
            SenderCrossSigned = null
        };
        fixture.Store.Save();
        // Verify an older store with explicit null still loads cleanly.
        var reloaded = EncryptionStore.Open(fixture.StoreDirectory, "@bot:example.org", "BOT");
        await Assert.That(reloaded.Data.InboundGroupSessions[session.SessionId].SenderCrossSigned).IsNull();

        await fixture.ProcessEncryptedEvent("$legacy", "@alice:example.org", fixture.EncryptFromAlice(session, "legacy"));
        var firstUpdates = fixture.Context.ReadUpdates();
        await Assert.That(firstUpdates.Select(update => update.Value).OfType<NewMessage>()).IsEmpty();
        var issue = firstUpdates.Select(update => update.Value).OfType<ClientIssue>().Single();
        await Assert.That(issue.Kind).IsEqualTo(ClientIssueKind.DecryptionFailed);
        await Assert.That(issue.Message.Contains("not cross-signed")).IsTrue();

        fixture.AliceIdentity = new TestIdentity();
        await fixture.Context.Process("""{"next_batch":"next","device_lists":{"changed":["@alice:example.org"]}}""");
        await fixture.ProcessEncryptedEvent("$after", "@alice:example.org", fixture.EncryptFromAlice(session, "after"));
        var secondUpdates = fixture.Context.ReadUpdates();
        var message = secondUpdates.Select(update => update.Value).OfType<NewMessage>().Single().Message;
        await Assert.That(message.Body).IsEqualTo("after");
    }

    [Test]
    public async Task EncryptionSetupMethods_RespectCancellationToken()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.SetUpEncryption = false);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var requestsBefore = fixture.Context.Requests.Count;

        await Assert.That(async () => await fixture.Context.Client.SetUpEncryptionAsync(cts.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(async () => await fixture.Context.Client.ResetEncryptionAsync("secret", cts.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(async () => await fixture.Context.Client.VerifyWithRecoveryKeyAsync("EsTc oGp8", cts.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(fixture.Context.Requests.Count).IsEqualTo(requestsBefore);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WithheldKey_ExplainsUndecryptableMessage(bool hasIdentity)
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.SetUpEncryption = hasIdentity);
        await fixture.Context.Process("""
            {"next_batch":"next","to_device":{"events":[{"type":"m.room_key.withheld","sender":"@alice:example.org",
              "content":{"algorithm":"m.megolm.v1.aes-sha2","room_id":"!room:example.org","session_id":"withheld",
                         "sender_key":"key","code":"m.unverified"}}]}}
            """);
        await fixture.ProcessEncryptedEvent("$withheld", "@alice:example.org",
            """{"algorithm":"m.megolm.v1.aes-sha2","session_id":"withheld","ciphertext":"AAAA"}""");

        var issue = ClientIssueTests.ReadAll(fixture.Context.Client).Single();
        await Assert.That(issue.Message.Contains("withheld the key")).IsTrue();
        await Assert.That(issue.Message).Contains("m.unverified").And.Contains("this device or its owner");
        await Assert.That(issue.Message.Contains("SetUpEncryptionAsync")).IsEqualTo(!hasIdentity);
    }

    [Test]
    public async Task ChangedMasterKey_FlagsUserAcrossRestarts_AndAcceptClearsIt()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var originalAliceMaster = CryptoPrimitives.ToBase64(fixture.AliceIdentity!.Master.PublicKey);
        await fixture.Context.Room().SendMessageAsync("first");
        fixture.Context.ReadUpdates();

        fixture.AliceIdentity = new TestIdentity();
        var newAliceMaster = CryptoPrimitives.ToBase64(fixture.AliceIdentity.Master.PublicKey);
        await fixture.Context.Process("""{"next_batch":"next","device_lists":{"changed":["@alice:example.org"]}}""");

        var changed = fixture.Context.ReadUpdates().Select(u => u.Value).OfType<UserEncryptionChanged>().Single();
        var alice = changed.User;
        await Assert.That(alice.UserId.Full).IsEqualTo("@alice:example.org");
        await Assert.That(alice.IsVerified).IsFalse();
        await Assert.That(alice.EncryptionNotice?.Kind).IsEqualTo(UserEncryptionNoticeKind.IdentityChanged);
        // The old key stays pinned until the user explicitly accepts the new one.
        await Assert.That(fixture.Store.Data.PinnedMasterKeys["@alice:example.org"]).IsEqualTo(originalAliceMaster);

        // Sending still works immediately with the new keys.
        await fixture.Context.Room().SendMessageAsync("second");

        // The notice survives restarts until accepted.
        using (var resumed = await fixture.ReopenAsync("next2"))
        {
            var resumedAlice = resumed.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
            await Assert.That(resumedAlice.EncryptionNotice?.Kind).IsEqualTo(UserEncryptionNoticeKind.IdentityChanged);
            await resumedAlice.AcceptEncryptionChangeAsync();
            await Assert.That(resumedAlice.EncryptionNotice).IsNull();
            var cleared = resumed.ReadUpdates().Select(u => u.Value).OfType<UserEncryptionChanged>().Single();
            await Assert.That(cleared.User).IsSameReferenceAs(resumedAlice);
        }

        // Accepting persisted the new master key so a further restart stays clear.
        using (var resumedAgain = await fixture.ReopenAsync("next3"))
        {
            var reloadedStore = EncryptionStore.Open(fixture.StoreDirectory, BotUser, "BOT");
            await Assert.That(reloadedStore.Data.PinnedMasterKeys["@alice:example.org"]).IsEqualTo(newAliceMaster);
            var aliceAgain = resumedAgain.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
            await Assert.That(aliceAgain.EncryptionNotice).IsNull();
        }
    }

    [Test]
    public async Task VerifiedUser_IsMarkedVerified_AndIdentityChangeBecomesVerifiedIdentityChanged()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        fixture.SignAliceMasterKeyWithOwnUserSigningKey = true;
        await fixture.Context.Room().SendMessageAsync("first");

        var alice = fixture.Context.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
        await Assert.That(alice.IsVerified).IsTrue();
        await Assert.That(alice.EncryptionNotice).IsNull();
        fixture.Context.ReadUpdates();

        // Verified status persists across restarts.
        using (var resumed = await fixture.ReopenAsync("v1"))
        {
            var resumedAlice = resumed.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
            await Assert.That(resumedAlice.IsVerified).IsTrue();
            await Assert.That(resumedAlice.EncryptionNotice).IsNull();
        }

        // Alice resets her encryption; our user-signing key no longer signs her new master key.
        fixture.SignAliceMasterKeyWithOwnUserSigningKey = false;
        fixture.AliceIdentity = new TestIdentity();
        await fixture.Context.Process("""{"next_batch":"v2","device_lists":{"changed":["@alice:example.org"]}}""");

        await Assert.That(alice.IsVerified).IsFalse();
        await Assert.That(alice.EncryptionNotice?.Kind).IsEqualTo(UserEncryptionNoticeKind.VerifiedIdentityChanged);
        await Assert.That(fixture.Context.ReadUpdates().Select(u => u.Value).OfType<UserEncryptionChanged>().Single().User)
            .IsSameReferenceAs(alice);

        // If another device verifies Alice's new key with our user-signing key, the warning clears and IsVerified returns.
        fixture.SignAliceMasterKeyWithOwnUserSigningKey = true;
        await fixture.Context.Process("""{"next_batch":"v3","device_lists":{"changed":["@alice:example.org"]}}""");
        await Assert.That(alice.IsVerified).IsTrue();
        await Assert.That(alice.EncryptionNotice).IsNull();

        // If Alice resets again and we accept without re-verifying, the notice clears and she stays unverified.
        fixture.SignAliceMasterKeyWithOwnUserSigningKey = false;
        fixture.AliceIdentity = new TestIdentity();
        await fixture.Context.Process("""{"next_batch":"v4","device_lists":{"changed":["@alice:example.org"]}}""");
        await Assert.That(alice.EncryptionNotice?.Kind).IsEqualTo(UserEncryptionNoticeKind.VerifiedIdentityChanged);
        await alice.AcceptEncryptionChangeAsync();
        await Assert.That(alice.IsVerified).IsFalse();
        await Assert.That(alice.EncryptionNotice).IsNull();
    }

    [Test]
    public async Task DeviceWithChangedSigningKey_IsAcceptedWhenCrossSignedByPinnedIdentity_AndIgnoredOtherwise()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await fixture.Context.Room().SendMessageAsync("first");
        fixture.Context.ReadUpdates();

        // Cross-signed by the pinned identity: accepted silently with no notice.
        fixture.RotateAliceDeviceSigningKey();
        await fixture.Context.Process("""{"next_batch":"d1","device_lists":{"changed":["@alice:example.org"]}}""");

        var alice = fixture.Context.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
        await Assert.That(alice.EncryptionNotice).IsNull();
        await fixture.Context.Room().SendMessageAsync("second");
        await Assert.That(fixture.Context.Requests.Any(r => r.Path.Contains("/sendToDevice/m.room_key.withheld/"))).IsFalse();

        // Not cross-signed by the pinned identity (identity removed): ignored silently with no room key shared.
        fixture.AliceIdentity = null;
        fixture.RotateAliceDeviceSigningKey();
        await fixture.Context.Process("""{"next_batch":"d2","device_lists":{"changed":["@alice:example.org"]}}""");
        await Assert.That(alice.EncryptionNotice?.Kind).IsEqualTo(UserEncryptionNoticeKind.IdentityChanged);
        await fixture.Context.Room().SendMessageAsync("third");
        await Assert.That(fixture.Store.Data.TrackedUsers["@alice:example.org"].Devices.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EncryptedRoom_StaysEncryptedAfterRestart_WhenTheServerOmitsItsEncryption()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();

        using var resumed = await fixture.ReopenAsync("resumed", omitRoomEncryption: true);

        var room = resumed.Room();
        await Assert.That(room.Encryption).IsNull();
        await Assert.That(room.IsEncrypted).IsTrue();
        await Assert.ThrowsAsync<NotSupportedException>(() => room.SendMessageAsync("secret"));
        await Assert.That(resumed.Requests.Any(r => r.Path.Contains("/send/"))).IsFalse();
        await Assert.That(resumed.Room("!plain:example.org").IsEncrypted).IsFalse();
    }

    [Test]
    public async Task MalformedUserAndMasterKeyNames_DoNotHideAnotherUsersIdentity()
    {
        var key = Ed25519KeyPair.Generate();
        var master = CrossSigning.CreateKey("@alice:example.org", CrossSigning.Master, key, null);
        var response = JsonSerializer.Deserialize<JsonElement>($$$"""
            {"master_keys":{
              "@alice:example.org":{{{master}}},
              "@bob:example.org":{"user_id":"@bob:example.org","usage":["master"],"keys":{"\ud800":"AA"}},
              "@alice:example.or\ud800":{}
            }}
            """);
        await Assert.That(CrossSigning.ReadIdentity(response, "@bob:example.org")).IsNull();
        await Assert.That(CrossSigning.ReadIdentity(response, "@alice:example.org")?.MasterKey).IsEqualTo(CryptoPrimitives.ToBase64(key.PublicKey));
    }

    [Test]
    public async Task MalformedDeviceAndCrossSigningKeys_AreSkippedIndividually_AndSyncContinues()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var respond = fixture.Context.Send!;
        fixture.Context.Send = async (request, token) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/keys/query"))
                return await respond(request, token);
            using var response = await respond(request, token);
            var json = await response.Content.ReadAsStringAsync(token);
            return MatrixTestContext.Json(json
                .Replace("\"ALICE\":{", """
                    "\ud800":{},
                    "BAD":{"user_id":"@alice:example.org","device_id":"\ud800"},
                    "ALICE":{
                    """)
                .Replace("""["user_signing"]""", """["\ud800"]"""));
        };

        await fixture.Context.Process("""{"next_batch":"mixed","device_lists":{"changed":["@alice:example.org"]}}""");

        var alice = fixture.Store.Data.TrackedUsers["@alice:example.org"];
        var device = alice.Devices.Single();
        await Assert.That(device.DeviceId).IsEqualTo("ALICE");
        await Assert.That(device.IsCrossSigned).IsTrue();
        await Assert.That(alice.Identity!.UserSigningKey).IsNull();

        fixture.Context.Send = respond;
        await fixture.Context.Process("""{"next_batch":"next","device_lists":{"changed":["@alice:example.org"]}}""");
        await Assert.That(fixture.Store.Data.TrackedUsers["@alice:example.org"].Identity!.UserSigningKey).IsNotNull();
    }

    [Test]
    public async Task TimeoutWhileQueryingKeys_DoesNotStopTheSync()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await fixture.Context.Room().SendMessageAsync("first");
        var respond = fixture.Context.Send!;
        var timeouts = 0;
        fixture.Context.Send = (request, token) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/keys/query"))
                return respond(request, token);
            timeouts++;
            throw new TaskCanceledException("The request timed out.");
        };

        await fixture.Context.Process("""{"next_batch":"slow","device_lists":{"changed":["@alice:example.org"]}}""");

        await Assert.That(timeouts).IsGreaterThan(0);
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
    }

    [Test]
    public async Task VerifiedUserChangedIdentity_WithholdsRoomKeys_UntilAccepted()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var aliceAccount = OlmAccount.Create();
        aliceAccount.GenerateOneTimeKeys(2);
        fixture.SetAliceAccount(aliceAccount);
        fixture.SignAliceMasterKeyWithOwnUserSigningKey = true;

        // First message shares the room key with verified Alice.
        await fixture.Context.Room().SendMessageAsync("first");
        var roomKeySharesBefore = fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/m.room.encrypted/"));
        await Assert.That(roomKeySharesBefore).IsEqualTo(1);
        fixture.Context.ReadUpdates();

        // Alice's master key changes -> VerifiedIdentityChanged.
        fixture.SignAliceMasterKeyWithOwnUserSigningKey = false;
        fixture.AliceIdentity = new TestIdentity();
        await fixture.Context.Process("""{"next_batch":"v1","device_lists":{"changed":["@alice:example.org"]}}""");

        var alice = fixture.Context.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
        await Assert.That(alice.EncryptionNotice?.Kind).IsEqualTo(UserEncryptionNoticeKind.VerifiedIdentityChanged);

        // Next send rotates away from Alice's old devices and withholds the room key instead of sharing it.
        var withheldBefore = fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/m.room_key.withheld/"));
        await fixture.Context.Room().SendMessageAsync("secret while unapproved");
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/m.room.encrypted/"))).IsEqualTo(roomKeySharesBefore);
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/m.room_key.withheld/"))).IsEqualTo(withheldBefore + 1);
        var issue = ClientIssueTests.ReadAll(fixture.Context.Client).Single();
        await Assert.That(issue.Kind).IsEqualTo(ClientIssueKind.RoomKeyNotShared);
        await Assert.That(issue.Message).Contains("encryption keys changed");
        await Assert.That(fixture.Context.Requests.Last(r => r.Path.Contains("/sendToDevice/m.room_key.withheld/")).Body)
            .Contains("before their encryption keys changed");

        // Accepting drops Alice to unverified and resumes sharing room keys on the next message.
        await alice.AcceptEncryptionChangeAsync();
        await Assert.That(alice.IsVerified).IsFalse();
        await Assert.That(alice.EncryptionNotice).IsNull();

        await fixture.Context.Room().SendMessageAsync("after accept");
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/m.room.encrypted/"))).IsEqualTo(roomKeySharesBefore + 1);
    }

    [Test]
    public async Task MessageFromOwnDeviceNotCrossSigned_IsNotDelivered_UntilOwnDeviceIsSigned()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var otherOwnDevice = OlmAccount.Create();
        fixture.AddExtraOwnDevice("OTHER", otherOwnDevice, signWithOwnSelfSigningKey: false);

        var session = new MegolmOutboundSession();
        fixture.Store.Data.InboundGroupSessions[session.SessionId] = new InboundGroupSession
        {
            RoomId = "!room:example.org",
            SenderUserId = BotUser,
            SenderKey = CryptoPrimitives.ToBase64(otherOwnDevice.IdentityKey),
            Export = MegolmInboundSession.FromSessionKey(session.ExportSessionKey()).Export(),
            SenderCrossSigned = false
        };
        var first = new JsonObject
        {
            ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
            ["sender_key"] = CryptoPrimitives.ToBase64(otherOwnDevice.IdentityKey),
            ["device_id"] = "OTHER",
            ["session_id"] = session.SessionId,
            ["ciphertext"] = session.Encrypt(System.Text.Encoding.UTF8.GetBytes(new JsonObject
            {
                ["type"] = "m.room.message",
                ["room_id"] = "!room:example.org",
                ["content"] = new JsonObject { ["msgtype"] = "m.text", ["body"] = "from unverified own device" }
            }.ToJsonString()))
        }.ToJsonString();

        await fixture.ProcessEncryptedEvent("$own1", BotUser, first);
        var firstUpdates = fixture.Context.ReadUpdates();
        await Assert.That(firstUpdates.Select(u => u.Value).OfType<NewMessage>()).IsEmpty();
        await Assert.That(firstUpdates.Select(u => u.Value).OfType<ClientIssue>().Single().Message.Contains("not cross-signed")).IsTrue();

        // Now our own other device gets cross-signed and device_lists.changed lists our own user.
        fixture.AddExtraOwnDevice("OTHER", otherOwnDevice, signWithOwnSelfSigningKey: true);
        await fixture.Context.Process("""{"next_batch":"own2","device_lists":{"changed":["@bot:example.org"]}}""");

        var second = new JsonObject
        {
            ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
            ["sender_key"] = CryptoPrimitives.ToBase64(otherOwnDevice.IdentityKey),
            ["device_id"] = "OTHER",
            ["session_id"] = session.SessionId,
            ["ciphertext"] = session.Encrypt(System.Text.Encoding.UTF8.GetBytes(new JsonObject
            {
                ["type"] = "m.room.message",
                ["room_id"] = "!room:example.org",
                ["content"] = new JsonObject { ["msgtype"] = "m.text", ["body"] = "now verified" }
            }.ToJsonString()))
        }.ToJsonString();
        await fixture.ProcessEncryptedEvent("$own2", BotUser, second);
        var message = fixture.Context.ReadUpdates().Select(u => u.Value).OfType<NewMessage>().Single().Message;
        await Assert.That(message.Body).IsEqualTo("now verified");
    }

    [Test]
    public async Task OwnKeysQueryWithMissingOrSwappedMasterKey_MovesToIdentityChanged_WhileKeepingSecrets()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var originalUserSigning = fixture.Store.Data.Secrets[CrossSigning.SecretName(CrossSigning.UserSigning)];
        var originalBackup = fixture.Store.Data.Secrets[KeyBackup.SecretName];

        // Server omits own master_keys on /keys/query (e.g. before an encrypted send).
        fixture.OmitOwnMasterKey = true;
        await Assert.That(async () => await fixture.Context.Room().SendMessageAsync("blocked"))
            .Throws<InvalidOperationException>();
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(fixture.Store.Data.Secrets[CrossSigning.SecretName(CrossSigning.UserSigning)]).IsEqualTo(originalUserSigning);
        await Assert.That(fixture.Store.Data.Secrets[KeyBackup.SecretName]).IsEqualTo(originalBackup);

        // When the original master key returns, the device recovers Operational state with its secrets intact.
        fixture.OmitOwnMasterKey = false;
        await fixture.Context.Process("""{"next_batch":"rec1","device_lists":{"changed":["@bot:example.org"]}}""");
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(fixture.Store.Data.Secrets[CrossSigning.SecretName(CrossSigning.UserSigning)]).IsEqualTo(originalUserSigning);
        await Assert.That(fixture.Store.Data.Secrets[KeyBackup.SecretName]).IsEqualTo(originalBackup);
    }

    [Test]
    public async Task RecoveringFromOwnIdentityReset_AndResettingWhileRunning_ClearVerifiedUsers_AndEmitUpdates()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        fixture.SignAliceMasterKeyWithOwnUserSigningKey = true;
        await fixture.Context.Room().SendMessageAsync("first");
        var alice = fixture.Context.Client.GetOrAddUser(UserId.Parse("@alice:example.org"));
        await Assert.That(alice.IsVerified).IsTrue();
        fixture.Context.ReadUpdates();

        // Case 1: Resetting encryption while running clears VerifiedUsers and emits UserEncryptionChanged(IsVerified = false).
        await fixture.Context.Client.ResetEncryptionAsync(EncryptedRoomFixture.Password);
        await Assert.That(alice.IsVerified).IsFalse();
        await Assert.That(fixture.Store.Data.VerifiedUsers).IsEmpty();
        var resetUpdate = fixture.Context.ReadUpdates().Select(u => u.Value).OfType<UserEncryptionChanged>()
            .Single(u => u.User.UserId.Full == "@alice:example.org");
        await Assert.That(resetUpdate.User.IsVerified).IsFalse();

        // Re-verify Alice under the new identity.
        await fixture.Context.Process("""{"next_batch":"r1","device_lists":{"changed":["@alice:example.org"]}}""");
        await Assert.That(alice.IsVerified).IsTrue();
        fixture.Context.ReadUpdates();

        // Case 2: Another client resets our identity and we recover via VerifyWithRecoveryKeyAsync.
        var replacement = new TestIdentity();
        var newRecoveryKey = SecretStorage.CreateRecoveryKey();
        fixture.OwnIdentity = replacement;
        fixture.AccountData.Clear();
        replacement.StoreAllSecrets(fixture, newRecoveryKey);
        await fixture.Context.Process("""{"next_batch":"r2","device_lists":{"changed":["@bot:example.org"]}}""");
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.IdentityChanged);
        await Assert.That(alice.IsVerified).IsFalse();
        fixture.Context.ReadUpdates();

        await fixture.Context.Client.VerifyWithRecoveryKeyAsync(newRecoveryKey);
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(fixture.Store.Data.VerifiedUsers).IsEmpty();
        await Assert.That(alice.IsVerified).IsFalse();
        await Assert.That(fixture.Store.Data.TrackedUsers["@alice:example.org"].IsVerified).IsFalse();
        await Assert.That(fixture.Store.Data.TrackedUsers["@alice:example.org"].Outdated).IsTrue();
    }

    [Test]
    public async Task ServerKeyBackupMismatch_UpdatesKeyBackupState_WhileStayingOperational()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await Assert.That(fixture.Context.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
        await Assert.That(fixture.Context.Client.KeyBackupState).IsEqualTo(KeyBackupState.Active);

        // Server replaces the backup version with one encrypted to an attacker's key.
        fixture.ServerBackupVersion = "2";
        fixture.ServerBackupPublicKey = CryptoPrimitives.ToBase64(Curve25519KeyPair.Generate().PublicKey);
        using (var resumed = await fixture.ReopenAsync("b1"))
        {
            await Assert.That(resumed.Client.EncryptionState).IsEqualTo(EncryptionState.Operational);
            await Assert.That(resumed.Client.KeyBackupState).IsEqualTo(KeyBackupState.Mismatched);

            // Creating a new recovery key creates a matching backup and restores Active state.
            await resumed.Client.CreateRecoveryKeyAsync();
            await Assert.That(resumed.Client.KeyBackupState).IsEqualTo(KeyBackupState.Active);
        }
    }

    [Test]
    public async Task MegolmPayloadWithDuplicateProperties_IsAFailedDecryption_AndTheNextMessageArrives()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var session = new MegolmOutboundSession();
        fixture.Store.Data.InboundGroupSessions[session.SessionId] = new InboundGroupSession
        {
            RoomId = "!room:example.org",
            SenderUserId = "@alice:example.org",
            SenderKey = fixture.AliceIdentityKey,
            Export = MegolmInboundSession.FromSessionKey(session.ExportSessionKey()).Export(),
            SenderCrossSigned = true
        };
        await fixture.ProcessEncryptedEvent("$duplicate", "@alice:example.org", fixture.EncryptFromAlice(session, """
            {"type":"m.room.message","room_id":"!room:example.org","room_id":"!room:example.org",
             "content":{"msgtype":"m.text","body":"duplicate"}}
            """));
        await fixture.ProcessEncryptedEvent("$next", "@alice:example.org", fixture.EncryptFromAlice(session, "next"));

        var updates = fixture.Context.ReadUpdates().Select(update => update.Value).ToList();
        await Assert.That(updates.OfType<ClientIssue>().Single().EventId).IsEqualTo("$duplicate");
        await Assert.That(updates.OfType<NewMessage>().Single().Message.Body).IsEqualTo("next");
    }

    [Test]
    public async Task DeviceWithASigningKeyOffTheCurve_IsIgnored_AndSendingWorks()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync(f => f.AliceSigningKeyOffCurve = true);
        await fixture.Context.Room().SendMessageAsync("hello");

        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/send/m.room.encrypted/"))).IsEqualTo(1);
        await Assert.That(fixture.Context.Requests.Any(r => r.Path.EndsWith("/keys/claim"))).IsFalse();
    }

    [Test]
    public async Task OlmMessageWithBrokenSenderDeviceKeys_IsDiscarded_AndTheSyncGoesOn()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var mallory = OlmAccount.Create();
        var signingKey = CryptoPrimitives.ToBase64(mallory.SigningKey);
        var identityKey = CryptoPrimitives.ToBase64(mallory.IdentityKey);
        var signature = CryptoPrimitives.ToBase64(new byte[64]);
        var payload = """
            {"type":"m.dummy","content":{},"sender":"@mallory:example.org","recipient":"@bot:example.org",
             "keys":{"ed25519":"SIGNING_KEY"},"recipient_keys":{"ed25519":"BOT_KEY"},
             "sender_device_keys":{"user_id":"@mallory:example.org","user_id":"@mallory:example.org","device_id":"MALLORY",
               "keys":{"ed25519:MALLORY":"SIGNING_KEY","curve25519:MALLORY":"IDENTITY_KEY"},
               "signatures":{"@mallory:example.org":{"ed25519:MALLORY":"SIGNATURE"}}}}
            """.Replace("SIGNING_KEY", signingKey).Replace("BOT_KEY", fixture.OwnDeviceKey("ed25519"))
            .Replace("IDENTITY_KEY", identityKey).Replace("SIGNATURE", signature);
        await fixture.Context.Process("""
            {"next_batch":"next","to_device":{"events":[TO_DEVICE]},
             "rooms":{"join":{"!room:example.org":{"timeline":{"events":[
               {"type":"m.room.message","sender":"@alice:example.org","event_id":"$message","origin_server_ts":1700000000000,
                "content":{"msgtype":"m.text","body":"hello"}}]}}}}}
            """.Replace("TO_DEVICE", fixture.EncryptOlmToBot(mallory, "@mallory:example.org", payload)));

        await Assert.That(fixture.Context.ReadMessages().Single().Body).IsEqualTo("hello");
        await Assert.That(fixture.Context.Logs.Any(l => l.Message.Contains("invalid sender_device_keys"))).IsTrue();
    }

    [Test]
    public async Task PersistedDeviceTracking_UsesKeysChangesOnResume_AndRequeriesChangedUsers()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await fixture.Context.Room().SendMessageAsync("first");
        await fixture.Context.Process("""{"next_batch":"s1"}""");

        await Assert.That(fixture.Store.Data.TrackedUsers.ContainsKey("@alice:example.org")).IsTrue();
        await Assert.That(fixture.Store.Data.TrackedUsers["@alice:example.org"].Outdated).IsFalse();

        // Reopen the store with no changes reported by /keys/changes: sending needs no /keys/query.
        fixture.KeysChangesResponse = """{"changed":[],"left":[]}""";
        using (var resumed = await fixture.ReopenAsync("s2", lastSyncToken: "s1"))
        {
            await Assert.That(resumed.Requests.Any(r => r.Path == "/_matrix/client/v3/keys/changes?from=s1&to=s2")).IsTrue();
            var queriesBefore = resumed.Requests.Count(r => r.Path.EndsWith("/keys/query"));
            await resumed.Room().SendMessageAsync("second");
            await Assert.That(resumed.Requests.Count(r => r.Path.EndsWith("/keys/query"))).IsEqualTo(queriesBefore);
        }

        // Reopen again when /keys/changes reports Alice changed: she is re-queried immediately during resume sync.
        fixture.KeysChangesResponse = """{"changed":["@alice:example.org"],"left":[]}""";
        using (var resumed2 = await fixture.ReopenAsync("s3", lastSyncToken: "s2"))
        {
            await Assert.That(resumed2.Requests.Any(r => r.Path == "/_matrix/client/v3/keys/changes?from=s2&to=s3")).IsTrue();
            await Assert.That(resumed2.Requests.Any(r => r.Path.EndsWith("/keys/query") && r.Body.Contains("@alice:example.org"))).IsTrue();
            var queriesBefore = resumed2.Requests.Count(r => r.Path.EndsWith("/keys/query"));
            await resumed2.Room().SendMessageAsync("third");
            await Assert.That(resumed2.Requests.Count(r => r.Path.EndsWith("/keys/query"))).IsEqualTo(queriesBefore);
        }
    }

    [Test]
    public async Task SyncWithoutEncryptionChanges_DoesNotRewriteEncryptionStore()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await fixture.Context.Room().SendMessageAsync("first");
        await fixture.Context.Process("""{"next_batch":"t0","device_one_time_keys_count":{"signed_curve25519":50}}""");
        await Assert.That(fixture.Store.Data.TrackedUsers.Count).IsGreaterThan(0);

        var storePath = Path.Combine(fixture.StoreDirectory, "encryption.json");
        var sentinelTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(storePath, sentinelTime);

        await fixture.Context.Process("""{"next_batch":"t1","device_one_time_keys_count":{"signed_curve25519":50},"rooms":{"join":{"!room:example.org":{"ephemeral":{"events":[{"type":"m.typing","content":{"user_ids":["@alice:example.org"]}}]}}}}}""");
        await fixture.Context.Process("""{"next_batch":"t2","device_one_time_keys_count":{"signed_curve25519":50}}""");

        await Assert.That(File.GetLastWriteTimeUtc(storePath)).IsEqualTo(sentinelTime);
    }

    [Test]
    public async Task UndecryptableOlmMessage_SendsDummyToUnwedge_WithOneHourCooldown()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var alice = OlmAccount.Create();
        alice.GenerateOneTimeKeys(5);
        fixture.SetAliceAccount(alice);

        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        fixture.Context.Client.Encryption!.GetNow = () => now;

        var undecryptable = $$"""
            {"next_batch":"u1","to_device":{"events":[{"type":"m.room.encrypted","sender":"@alice:example.org",
              "content":{"algorithm":"m.olm.v1.curve25519-aes-sha2","sender_key":"{{fixture.AliceIdentityKey}}",
                "ciphertext":{"{{fixture.OwnDeviceKey("curve25519")}}":{"type":1,"body":"invalid-ciphertext"} } } } ] } }
            """;

        await fixture.Context.Process(undecryptable);

        var dummyRequests = fixture.Context.Requests.Where(r => r.Path.Contains("/sendToDevice/m.room.encrypted/")).ToList();
        await Assert.That(dummyRequests.Count).IsEqualTo(1);
        var sentBody = JsonNode.Parse(dummyRequests[0].Body)!["messages"]!["@alice:example.org"]!["ALICE"]!;
        var ciphertext = sentBody["ciphertext"]![fixture.AliceIdentityKey]!;
        await Assert.That(ciphertext["type"]!.GetValue<int>()).IsEqualTo(0);
        var (_, plaintext) = alice.CreateInboundSession(
            CryptoPrimitives.FromBase64(fixture.OwnDeviceKey("curve25519")),
            ciphertext["body"]!.GetValue<string>());
        var decrypted = JsonSerializer.Deserialize<JsonElement>(plaintext);
        await Assert.That(decrypted.GetProperty("type").GetString()).IsEqualTo("m.dummy");

        // Another undecryptable message 10 minutes later is rate-limited.
        now = now.AddMinutes(10);
        await fixture.Context.Process(undecryptable.Replace("\"u1\"", "\"u2\""));
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/m.room.encrypted/"))).IsEqualTo(1);

        // After an hour, a fresh unwedge is allowed again.
        now = now.AddHours(1);
        await fixture.Context.Process(undecryptable.Replace("\"u1\"", "\"u3\""));
        await Assert.That(fixture.Context.Requests.Count(r => r.Path.Contains("/sendToDevice/m.room.encrypted/"))).IsEqualTo(2);
    }

    [Test]
    public async Task RecordDecryptedEvent_BoundsHistory_WhileCatchingRecentReplays()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        var engine = fixture.Context.Client.Encryption!;

        for (uint i = 0; i <= EncryptionEngine.MaxDecryptedEventIds; i++)
            await Assert.That(engine.RecordDecryptedEvent("sess", i, $"$ev{i}")).IsEqualTo($"$ev{i}");

        // Recent index is still tracked and flags a different event ID as a replay.
        await Assert.That(engine.RecordDecryptedEvent("sess", (uint)EncryptionEngine.MaxDecryptedEventIds, "$replay"))
            .IsEqualTo($"$ev{EncryptionEngine.MaxDecryptedEventIds}");
        // Oldest index (0) was evicted when the cap was exceeded.
        await Assert.That(engine.RecordDecryptedEvent("sess", 0, "$new-ev0")).IsEqualTo("$new-ev0");
    }

    private const string BotUser = "@bot:example.org";

    private static string SingleKey(JsonNode key) => key["keys"]!.AsObject().Single().Value!.GetValue<string>();

    [Test]
    public async Task EnableEncryption_SendsStateEvent_WaitsForSync_AndIsNoOpWhenAlreadyEncrypted()
    {
        using var fixture = await EncryptedRoomFixture.StartAsync();
        await fixture.Context.Process("""
            {"next_batch":"plain","rooms":{"join":{"!plain:example.org":{"state":{"events":[]},"timeline":{"events":[]}}}}}
            """);
        fixture.Context.ReadUpdates();
        var room = fixture.Context.Room("!plain:example.org");
        await Assert.That(room.IsEncrypted).IsFalse();

        var enabling = room.EnableEncryptionAsync();
        for (var i = 0; i < 100 && !fixture.Context.Requests.Any(r => r.Path.Contains("/state/m.room.encryption/")); i++)
            await Task.Delay(20);
        await Assert.That(enabling.IsCompleted).IsFalse();

        var request = fixture.Context.Requests.Single(r => r.Path.Contains("/state/m.room.encryption/"));
        await Assert.That(request.Path).IsEqualTo("/_matrix/client/v3/rooms/%21plain%3Aexample.org/state/m.room.encryption/");
        await Assert.That(request.Body).IsEqualTo("""{"algorithm":"m.megolm.v1.aes-sha2"}""");

        await fixture.Context.Process("""
            {"next_batch":"enc","rooms":{"join":{"!plain:example.org":{"timeline":{"events":[
              {"type":"m.room.encryption","state_key":"","sender":"@bot:example.org","event_id":"$enc",
               "origin_server_ts":1700000001000,"content":{"algorithm":"m.megolm.v1.aes-sha2"}}]}}}}}
            """);
        await enabling;

        await Assert.That(room.IsEncrypted).IsTrue();
        var changes = fixture.Context.ReadUpdates().Select(u => u.Value).OfType<RoomChanged>().ToList();
        await Assert.That(changes.Any(c => c.Room == room && c.Change == RoomChange.Encryption)).IsTrue();

        // Calling again is a no-op.
        var countBefore = fixture.Context.Requests.Count;
        await room.EnableEncryptionAsync();
        await Assert.That(fixture.Context.Requests.Count).IsEqualTo(countBefore);
    }

    [Test]
    public async Task EnableEncryption_RejectsSpaces_UnverifiedDevices_AndClientsWithoutEncryption()
    {
        // Client without a store.
        using (var plain = new MatrixTestContext())
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => plain.Room().EnableEncryptionAsync());
            await Assert.That(plain.Requests.Count).IsEqualTo(0);
        }

        // Unverified device (account not set up yet).
        using (var unverified = await EncryptedRoomFixture.StartAsync(f => f.SetUpEncryption = false))
        {
            await unverified.Context.Process("""
                {"next_batch":"plain","rooms":{"join":{"!plain:example.org":{"state":{"events":[]},"timeline":{"events":[]}}}}}
                """);
            await Assert.ThrowsAsync<InvalidOperationException>(() => unverified.Context.Room("!plain:example.org").EnableEncryptionAsync());
        }

        // Space on an operational client.
        using (var fixture = await EncryptedRoomFixture.StartAsync())
        {
            await fixture.Context.Process("""
                {"next_batch":"space","rooms":{"join":{"!space:example.org":{"state":{"events":[
                  {"type":"m.room.create","state_key":"","sender":"@bot:example.org","event_id":"$c",
                   "origin_server_ts":1700000000000,"content":{"type":"m.space"}}]}}}}}
                """);
            await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Context.Room("!space:example.org").EnableEncryptionAsync());
        }
    }

    private static bool Verify(JsonNode value, string publicKey)
        => CrossSigning.IsSignedBy(JsonSerializer.SerializeToElement(value), BotUser, publicKey);

    /// <summary>Master and self-signing key of a test user.</summary>
    private sealed class TestIdentity
    {
        public Ed25519KeyPair Master { get; } = Ed25519KeyPair.Generate();
        public Ed25519KeyPair SelfSigning { get; } = Ed25519KeyPair.Generate();
        public Ed25519KeyPair UserSigning { get; } = Ed25519KeyPair.Generate();

        public void AddTo(JsonObject response, string userId)
        {
            AddKey(response, "master_keys", userId, CrossSigning.CreateKey(userId, CrossSigning.Master, Master, null));
            AddKey(response, "self_signing_keys", userId, CrossSigning.CreateKey(userId, CrossSigning.SelfSigning, SelfSigning, Master));
            AddKey(response, "user_signing_keys", userId, CrossSigning.CreateKey(userId, CrossSigning.UserSigning, UserSigning, Master));
        }

        public void StoreAllSecrets(EncryptedRoomFixture fixture, string recoveryKey)
        {
            foreach (var (usage, key) in new[] { ("master", Master), ("self_signing", SelfSigning), ("user_signing", UserSigning) })
                fixture.StoreSecret(SecretStorage.DecodeRecoveryKey(recoveryKey), $"m.cross_signing.{usage}", CryptoPrimitives.ToBase64(key.Seed));
        }

        public static void AddKey(JsonObject response, string property, string userId, JsonObject key)
        {
            if (response[property] is not JsonObject keys)
                response[property] = keys = [];
            keys[userId] = key;
        }
    }

    private sealed class EncryptedRoomFixture : IDisposable
    {
        public MatrixTestContext Context { get; } = new();
        public EncryptionStore Store { get; private set; } = null!;
        /// <summary>Account data by type, as the server stores it.</summary>
        public Dictionary<string, string> AccountData { get; } = [];
        public TestIdentity? OwnIdentity { get; set; }
        /// <summary>Alice's cross-signing keys. Her device is cross-signed while this is set.</summary>
        public TestIdentity? AliceIdentity { get; set; } = new();
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"rsmatrix-engine-{Guid.NewGuid():N}");
        public string StoreDirectory => _directory;
        private Ed25519KeyPair _aliceSigningKey = Ed25519KeyPair.Generate();
        private OlmAccount? _aliceAccount;
        public string AliceIdentityKey { get; private set; } = CryptoPrimitives.ToBase64(Curve25519KeyPair.Generate().PublicKey);
        public bool SignAliceMasterKeyWithOwnUserSigningKey { get; set; }
        public string? ServerBackupVersion { get; set; }
        public string? ServerBackupPublicKey { get; set; }
        public string? KeysChangesResponse { get; set; }
        public bool OmitOwnMasterKey { get; set; }
        private int _sentCount;

        public void RotateAliceDeviceSigningKey() => _aliceSigningKey = Ed25519KeyPair.Generate();

        public void SetAliceAccount(OlmAccount account)
        {
            _aliceAccount = account;
            AliceIdentityKey = CryptoPrimitives.ToBase64(account.IdentityKey);
        }

        public async Task<MatrixTestContext> ReopenAsync(string nextBatch, string? lastSyncToken = null, bool omitRoomEncryption = false)
        {
            var context = new MatrixTestContext();
            context.Send = (request, _) => Task.FromResult(Respond(request, context.Requests[^1].Body));
            var store = EncryptionStore.Open(_directory, BotUser, "BOT");
            context.Client.Encryption = await EncryptionEngine.StartAsync(store, context.Client, GivenRecoveryKey, lastSyncToken);
            if (omitRoomEncryption)
            {
                await context.Process("""{"next_batch":"NEXT","rooms":{"join":{"!room:example.org":{}}}}""".Replace("NEXT", nextBatch));
                return context;
            }
            await context.Process($$"""
                {"next_batch":"{{nextBatch}}","rooms":{"join":{"!room:example.org":{"state":{"events":[
                  {"type":"m.room.encryption","state_key":"","sender":"@alice:example.org","event_id":"$enc",
                   "origin_server_ts":1700000000000,"content":{"algorithm":"m.megolm.v1.aes-sha2"} } ] } } } } }
                """);
            return context;
        }

        public void SignOwnDeviceWith(TestIdentity identity)
        {
            CanonicalJson.Sign(_ownDeviceKeys!, BotUser, $"ed25519:{CryptoPrimitives.ToBase64(identity.SelfSigning.PublicKey)}",
                data => identity.SelfSigning.Sign(data));
        }

        public void AddExtraOwnDevice(string deviceId, TestIdentity? signedBy = null)
        {
            var account = OlmAccount.Create();
            AddExtraOwnDevice(deviceId, account, signedBy: signedBy);
        }

        public void AddExtraOwnDevice(string deviceId, OlmAccount account, TestIdentity? signedBy = null, bool signWithOwnSelfSigningKey = false)
        {
            var keys = new JsonObject
            {
                ["user_id"] = BotUser,
                ["device_id"] = deviceId,
                ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
                ["keys"] = new JsonObject
                {
                    [$"curve25519:{deviceId}"] = CryptoPrimitives.ToBase64(account.IdentityKey),
                    [$"ed25519:{deviceId}"] = CryptoPrimitives.ToBase64(account.SigningKey)
                }
            };
            CanonicalJson.Sign(keys, BotUser, $"ed25519:{deviceId}", data => account.Sign(data));
            if (signedBy != null)
                CanonicalJson.Sign(keys, BotUser, $"ed25519:{CryptoPrimitives.ToBase64(signedBy.SelfSigning.PublicKey)}",
                    data => signedBy.SelfSigning.Sign(data));
            if (signWithOwnSelfSigningKey && Store.Data.Secrets.TryGetValue(CrossSigning.SecretName(CrossSigning.SelfSigning), out var sskSeed))
            {
                var ssk = new Ed25519KeyPair(CryptoPrimitives.FromBase64(sskSeed));
                CanonicalJson.Sign(keys, BotUser, $"ed25519:{CryptoPrimitives.ToBase64(ssk.PublicKey)}", data => ssk.Sign(data));
            }
            _extraOwnDevices[deviceId] = keys;
        }

        public const string Password = "bot-password";
        /// <summary>The recovery key given when connecting.</summary>
        public string? GivenRecoveryKey { get; set; }
        /// <summary>Whether to set up encryption after connecting, when the account has no keys.</summary>
        public bool SetUpEncryption { get; set; } = true;
        /// <summary>Our cross-signing keys and device keys as uploaded, so the server returns them like a real one.</summary>
        private JsonObject? _uploadedSigningKeys;
        private JsonObject? _ownDeviceKeys;
        private readonly Dictionary<string, JsonObject> _extraOwnDevices = [];
        private readonly List<string> _ownOneTimeKeys = [];
        /// <summary>Alice's device publishes an ed25519 key that isn't a point on the curve.</summary>
        public bool AliceSigningKeyOffCurve { get; set; }
        public List<string> SavedRecoveryKeys { get; } = [];
        /// <summary>The server asks for the password before accepting signing keys, as when they replace existing ones.</summary>
        public bool RequirePasswordForSigningKeys { get; set; }
        /// <summary>The server refuses the password, as with a wrong one.</summary>
        public bool RefusePasswordForSigningKeys { get; set; }

        public static async Task<EncryptedRoomFixture> StartAsync(Action<EncryptedRoomFixture>? configure = null)
        {
            var fixture = new EncryptedRoomFixture();
            configure?.Invoke(fixture);
            fixture.Context.Send = (request, _) => Task.FromResult(fixture.Respond(request));
            fixture.Store = EncryptionStore.Open(fixture._directory, BotUser, "BOT");
            try
            {
                fixture.Context.Client.Encryption = await EncryptionEngine.StartAsync(fixture.Store, fixture.Context.Client, fixture.GivenRecoveryKey);
                if (fixture.OwnIdentity == null && fixture.SetUpEncryption)
                    fixture.SavedRecoveryKeys.Add(await fixture.Context.Client.SetUpEncryptionAsync());
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
            await fixture.Context.Process("""
                {"next_batch":"next","rooms":{"join":{"!room:example.org":{"state":{"events":[
                  {"type":"m.room.encryption","state_key":"","sender":"@alice:example.org","event_id":"$encryption",
                   "origin_server_ts":1700000000000,"content":{"algorithm":"m.megolm.v1.aes-sha2"}}]}}}}}
                """);
            fixture.Context.ReadUpdates();
            return fixture;
        }

        public void StoreSecret(byte[] recoveryKey, string name, string secret)
        {
            AccountData.TryAdd(SecretStorage.DefaultKeyType, """{"key":"testkey"}""");
            AccountData.TryAdd(SecretStorage.KeyType("testkey"), SecretStorage.CreateKeyDescription(recoveryKey).ToJsonString());
            AccountData[name] = new JsonObject
            {
                ["encrypted"] = new JsonObject { ["testkey"] = SecretStorage.Encrypt(recoveryKey, name, secret) }
            }.ToJsonString();
        }

        /// <param name="body">The message text, or a whole payload when it starts with '{'.</param>
        public string EncryptFromAlice(MegolmOutboundSession session, string body)
        {
            var payload = body.TrimStart().StartsWith('{') ? body : new JsonObject
            {
                ["type"] = "m.room.message",
                ["room_id"] = "!room:example.org",
                ["content"] = new JsonObject { ["msgtype"] = "m.text", ["body"] = body }
            }.ToJsonString();
            return new JsonObject
            {
                ["algorithm"] = EncryptionEngine.MegolmAlgorithm,
                ["sender_key"] = AliceIdentityKey,
                ["device_id"] = "ALICE",
                ["session_id"] = session.SessionId,
                ["ciphertext"] = session.Encrypt(System.Text.Encoding.UTF8.GetBytes(payload))
            }.ToJsonString();
        }

        /// <summary>Our published device key, like <c>ed25519</c> or <c>curve25519</c>.</summary>
        public string OwnDeviceKey(string algorithm) => _ownDeviceKeys!["keys"]![$"{algorithm}:BOT"]!.GetValue<string>();

        /// <summary>A to-device event with the raw payload, encrypted over a new Olm session with one of our one-time keys.</summary>
        public string EncryptOlmToBot(OlmAccount sender, string senderId, string payload)
        {
            var identityKey = OwnDeviceKey("curve25519");
            var session = sender.CreateOutboundSession(CryptoPrimitives.FromBase64(identityKey), CryptoPrimitives.FromBase64(_ownOneTimeKeys[^1]));
            var (type, body) = session.Encrypt(System.Text.Encoding.UTF8.GetBytes(payload));
            return new JsonObject
            {
                ["type"] = "m.room.encrypted",
                ["sender"] = senderId,
                ["content"] = new JsonObject
                {
                    ["algorithm"] = EncryptionEngine.OlmAlgorithm,
                    ["sender_key"] = CryptoPrimitives.ToBase64(sender.IdentityKey),
                    ["ciphertext"] = new JsonObject { [identityKey] = new JsonObject { ["type"] = type, ["body"] = body } }
                }
            }.ToJsonString();
        }

        private HttpResponseMessage Respond(HttpRequestMessage request) => Respond(request, Context.Requests[^1].Body);

        private HttpResponseMessage Respond(HttpRequestMessage request, string body)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/room_keys/version"))
            {
                if (request.Method == HttpMethod.Post)
                {
                    var parsed = JsonNode.Parse(body)!;
                    ServerBackupVersion = ((int.TryParse(ServerBackupVersion, out var v) ? v : 0) + 1).ToString();
                    ServerBackupPublicKey = parsed["auth_data"]!["public_key"]!.GetValue<string>();
                    return MatrixTestContext.Json($$"""{"version":"{{ServerBackupVersion}}"}""");
                }
                if (ServerBackupVersion == null || ServerBackupPublicKey == null)
                    return MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"No backup"}""", System.Net.HttpStatusCode.NotFound);
                return MatrixTestContext.Json(new JsonObject
                {
                    ["algorithm"] = KeyBackup.Algorithm,
                    ["version"] = ServerBackupVersion,
                    ["auth_data"] = new JsonObject { ["public_key"] = ServerBackupPublicKey }
                }.ToJsonString());
            }
            if (path.EndsWith("/keys/changes"))
                return MatrixTestContext.Json(KeysChangesResponse ?? """{"changed":[],"left":[]}""");
            if (path.EndsWith("/keys/query"))
                return MatrixTestContext.Json(QueryKeys(body).ToJsonString());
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
                    : MatrixTestContext.Json("""{"errcode":"M_NOT_FOUND","error":"Not found"}""", System.Net.HttpStatusCode.NotFound);
            }
            if (path.EndsWith("/keys/device_signing/upload") && RefusePasswordForSigningKeys && body.Contains("\"auth\""))
                return MatrixTestContext.Json("""{"errcode":"M_FORBIDDEN","error":"Invalid password"}""", System.Net.HttpStatusCode.Unauthorized);
            if (path.EndsWith("/keys/device_signing/upload") && RequirePasswordForSigningKeys && !body.Contains("\"auth\""))
                return MatrixTestContext.Json("""{"session":"uia-session","flows":[{"stages":["m.login.password"]}],"params":{}}""",
                    System.Net.HttpStatusCode.Unauthorized);
            if (path.EndsWith("/keys/device_signing/upload"))
                _uploadedSigningKeys = JsonNode.Parse(body)!.AsObject();
            if (path.EndsWith("/keys/signatures/upload"))
                _ownDeviceKeys = JsonNode.Parse(body)![BotUser]!["BOT"]!.AsObject();
            if (path.EndsWith("/keys/upload"))
            {
                if (JsonNode.Parse(body)!["device_keys"] is JsonObject deviceKeys)
                    _ownDeviceKeys = deviceKeys;
                if (JsonNode.Parse(body)!["one_time_keys"] is JsonObject oneTimeKeys)
                    _ownOneTimeKeys.AddRange(oneTimeKeys.Select(k => k.Value!["key"]!.GetValue<string>()));
                return MatrixTestContext.Json("""{"one_time_key_counts":{"signed_curve25519":50}}""");
            }
            if (path.EndsWith("/members"))
                return MatrixTestContext.Json("""
                    {"chunk":[{"type":"m.room.member","state_key":"@alice:example.org","content":{"membership":"join"}},
                              {"type":"m.room.member","state_key":"@bot:example.org","content":{"membership":"join"}}]}
                    """);
            if (path.EndsWith("/keys/claim"))
            {
                if (_aliceAccount != null && body.Contains("@alice:example.org"))
                {
                    var otk = _aliceAccount.UnpublishedOneTimeKeys().FirstOrDefault();
                    if (otk.Key != null)
                    {
                        var keyObj = new JsonObject { ["key"] = CryptoPrimitives.ToBase64(otk.Value) };
                        CanonicalJson.Sign(keyObj, "@alice:example.org", "ed25519:ALICE", data => _aliceAccount.Sign(data));
                        return MatrixTestContext.Json(new JsonObject
                        {
                            ["one_time_keys"] = new JsonObject
                            {
                                ["@alice:example.org"] = new JsonObject
                                {
                                    ["ALICE"] = new JsonObject { [$"signed_curve25519:{otk.Key}"] = keyObj }
                                }
                            }
                        }.ToJsonString());
                    }
                }
                return MatrixTestContext.Json("""{"one_time_keys":{}}""");
            }
            if (path.Contains("/send/") || path.Contains("/state/"))
                return MatrixTestContext.Json($$"""{"event_id":"$sent{{++_sentCount}}"}""");
            return MatrixTestContext.Json("{}");
        }

        private JsonObject QueryKeys(string body)
        {
            var devices = new JsonObject();
            var response = new JsonObject { ["device_keys"] = devices };
            if (body.Contains("@alice:example.org"))
            {
                devices["@alice:example.org"] = new JsonObject { ["ALICE"] = CreateAliceDeviceKeys() };
                AliceIdentity?.AddTo(response, "@alice:example.org");
                if (SignAliceMasterKeyWithOwnUserSigningKey && AliceIdentity != null &&
                    Store.Data.Secrets.TryGetValue(CrossSigning.SecretName(CrossSigning.UserSigning), out var uskSeed))
                {
                    var usk = new Ed25519KeyPair(CryptoPrimitives.FromBase64(uskSeed));
                    var aliceMasterObj = response["master_keys"]!["@alice:example.org"]!.AsObject();
                    CanonicalJson.Sign(aliceMasterObj, BotUser, $"ed25519:{CryptoPrimitives.ToBase64(usk.PublicKey)}",
                        data => usk.Sign(data));
                }
            }
            if (body.Contains(BotUser))
            {
                var ownDevices = new JsonObject();
                if (_ownDeviceKeys != null)
                    ownDevices["BOT"] = _ownDeviceKeys.DeepClone();
                foreach (var (id, keys) in _extraOwnDevices)
                    ownDevices[id] = keys.DeepClone();
                devices[BotUser] = ownDevices;
                if (!OmitOwnMasterKey)
                {
                    if (OwnIdentity != null)
                        OwnIdentity.AddTo(response, BotUser);
                    else if (_uploadedSigningKeys != null)
                    {
                        TestIdentity.AddKey(response, "master_keys", BotUser, _uploadedSigningKeys["master_key"]!.DeepClone().AsObject());
                        TestIdentity.AddKey(response, "self_signing_keys", BotUser, _uploadedSigningKeys["self_signing_key"]!.DeepClone().AsObject());
                        TestIdentity.AddKey(response, "user_signing_keys", BotUser, _uploadedSigningKeys["user_signing_key"]!.DeepClone().AsObject());
                    }
                }
            }
            return response;
        }

        private JsonObject CreateAliceDeviceKeys()
        {
            const string userId = "@alice:example.org";
            var keys = new JsonObject
            {
                ["user_id"] = userId,
                ["device_id"] = "ALICE",
                ["algorithms"] = new JsonArray(EncryptionEngine.OlmAlgorithm, EncryptionEngine.MegolmAlgorithm),
                ["keys"] = new JsonObject
                {
                    ["curve25519:ALICE"] = AliceIdentityKey,
                    ["ed25519:ALICE"] = CryptoPrimitives.ToBase64(AliceSigningKeyOffCurve ? Enumerable.Repeat((byte)0xFF, 32).ToArray()
                        : _aliceAccount?.SigningKey ?? _aliceSigningKey.PublicKey)
                }
            };
            CanonicalJson.Sign(keys, userId, "ed25519:ALICE", data => _aliceAccount != null ? _aliceAccount.Sign(data) : _aliceSigningKey.Sign(data));
            if (AliceIdentity is { } identity)
                CanonicalJson.Sign(keys, userId, $"ed25519:{CryptoPrimitives.ToBase64(identity.SelfSigning.PublicKey)}", data => identity.SelfSigning.Sign(data));
            return keys;
        }

        public Task ProcessEncryptedEvent(string eventId, string sender, string content)
            => Context.Process($$"""
                {"next_batch":"next","rooms":{"join":{"!room:example.org":{"timeline":{"events":[
                  {"type":"m.room.encrypted","sender":"{{sender}}","event_id":"{{eventId}}",
                   "origin_server_ts":1700000000000,"content":
                """ + content + "}]}}}}}");

        public void Dispose()
        {
            Context.Dispose();
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, true);
        }
    }
}
