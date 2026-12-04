using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Crypto;

/// <summary>A device's published keys, after checking its self-signature.</summary>
/// <param name="IsCrossSigned">Whether the owner's self-signing key signed the device.</param>
/// <param name="DisplayName">The name the owner gave the device; the server only shows it to the owner.</param>
internal sealed record DeviceKeys(string UserId, string DeviceId, string Curve25519, string Ed25519, bool IsCrossSigned = false,
    string? DisplayName = null)
{
    public string Id => $"{UserId}|{DeviceId}";
}

/// <summary>Our Megolm session for one room and the devices that received its key.</summary>
internal sealed class OutboundGroupSession
{
    public MegolmOutboundSession Session { get; } = new();
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    /// <summary>Device ID (see <see cref="DeviceKeys.Id"/>) to the Curve25519 key it had when we shared.</summary>
    public Dictionary<string, string> SharedWith { get; } = [];
    /// <summary>Devices that could not receive the key and were already reported as an issue.</summary>
    public HashSet<string> NotSharedReported { get; } = [];
}

/// <summary>
/// End-to-end encryption for one device: key upload, cross-signing, receiving room keys over Olm,
/// decrypting and encrypting room events with Megolm.
/// </summary>
/// <remarks>
/// Follows the spec's recommendation to only trust devices that their owner cross-signed:
/// other devices get no room keys, and messages from them are not decrypted.
/// </remarks>
internal sealed class EncryptionEngine
{
    internal const string OlmAlgorithm = "m.olm.v1.curve25519-aes-sha2";
    internal const string MegolmAlgorithm = "m.megolm.v1.aes-sha2";
    private const string SignedCurve25519 = "signed_curve25519";
    private const int OneTimeKeyTarget = 50;
    private const int MaxStoredOneTimeKeys = 100;
    private const int MaxOlmSessionsPerDevice = 10;
    private const int ToDeviceBatchSize = 100;
    private const int MaxWithheldSessions = 1000;
    private const string UnverifiedCode = "m.unverified";
    private const int MaxDeferredSecretRequests = 10;
    private static readonly string SelfSigningSecretName = CrossSigning.SecretName(CrossSigning.SelfSigning);
    /// <summary>Requests older than this, or further in the future than the tolerance, are ignored, as the spec asks.</summary>
    private static readonly TimeSpan VerificationRequestValidity = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VerificationRequestFutureTolerance = TimeSpan.FromMinutes(5);
    /// <summary>How long a request waits for the user's answer.</summary>
    private static readonly TimeSpan VerificationRequestPromptTimeout = TimeSpan.FromMinutes(2);

    private readonly EncryptionStore _store;
    private readonly MatrixClient _client;
    private readonly HttpClientParameters _http;
    private readonly string _userId;
    private readonly string _deviceId;
    internal ILogger Logger => _http.Logger;
    internal string UserId => _userId;
    internal string DeviceId => _deviceId;
    internal bool IsShuttingDown => _http.CancellationToken.IsCancellationRequested;

    // Olm sessions, the account, device lists and outbound sessions change under this lock.
    // Decryption of room events only reads inbound sessions and does not need it.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, Dictionary<string, DeviceKeys>> _devices = [];
    private readonly Dictionary<string, UserIdentity?> _identities = [];
    private readonly Dictionary<string, string> _pinnedSigningKeys = [];
    private readonly ConcurrentDictionary<string, OutboundGroupSession> _outboundSessions = new();
    private readonly ConcurrentDictionary<string, List<string>> _roomMembers = new();
    private int _membershipVersion;
    private readonly ConcurrentDictionary<(string SessionId, uint Index), string> _decryptedEventIds = new();
    /// <summary>Session ID to the code another device gave for not sharing its key with us.</summary>
    private readonly ConcurrentDictionary<string, string> _withheldSessions = new();
    /// <summary>Our published device keys including the cross-signature, once the device is cross-signed.</summary>
    private JsonObject? _crossSignedDeviceKeys;
    private bool _accountHasIdentity;
    private DeviceVerification? _verification;
    private DeviceVerificationRequest? _verificationRequest;
    /// <summary>Own devices this device verified with emojis in this session, as <see cref="ApprovalKey"/>.</summary>
    private readonly HashSet<string> _approvedDevices = [];
    /// <summary>Secret requests from the device being verified, answered once the user confirmed it.</summary>
    private readonly List<JsonElement> _deferredSecretRequests = [];

    private EncryptionEngine(EncryptionStore store, MatrixClient client)
    {
        _store = store;
        _client = client;
        _http = client.HttpClientParameters;
        _userId = store.Data.UserId;
        _deviceId = store.Data.DeviceId;
    }

    private OlmAccount Account => _store.Data.Account;
    private string IdentityKey => CryptoPrimitives.ToBase64(Account.IdentityKey);
    internal string SigningKey => CryptoPrimitives.ToBase64(Account.SigningKey);

    /// <summary>
    /// Checks that the server still has our device keys if the store published them, reads the account's keys, and
    /// verifies the device with the recovery key if it isn't verified yet. Never creates or changes the account's keys,
    /// and publishes the device keys only to verify the device with the recovery key.
    /// A recovery key that doesn't belong to the account throws; other reasons the device can't be verified are logged.
    /// </summary>
    public static async Task<EncryptionEngine> StartAsync(EncryptionStore store, MatrixClient client, string? recoveryKey)
    {
        var engine = new EncryptionEngine(store, client);
        if (store.Data.DeviceKeysUploaded)
            await engine.PublishDeviceKeysAsync().ConfigureAwait(false);
        var ownKeys = await engine.ReadOwnKeysAsync().ConfigureAwait(false);
        if (recoveryKey != null && ownKeys.Identity != null && engine._crossSignedDeviceKeys == null)
        {
            try
            {
                await engine.VerifyWithRecoveryKeyAsync(recoveryKey, ownKeys.Identity, ownKeys.OwnDevice).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                engine.Logger.LogWarning("Device {DeviceId} stays unverified: {Reason}", engine._deviceId, ex.Message);
            }
        }
        return engine;
    }

    public EncryptionState State => _crossSignedDeviceKeys != null ? EncryptionState.Operational
        : _accountHasIdentity ? EncryptionState.DeviceNotVerified : EncryptionState.AccountNotSetUp;

    /// <summary>
    /// Whether the server has our device keys. Until then, other clients don't see this device as one that takes part
    /// in encryption. Only the calls that set up or verify encryption publish them.
    /// </summary>
    private bool DeviceKeysPublished => _store.Data.DeviceKeysUploaded;

    private async Task EnsureDeviceKeysPublishedAsync()
    {
        if (!DeviceKeysPublished)
            await PublishDeviceKeysAsync().ConfigureAwait(false);
    }

    /// <summary>Checks that the server's copy of our device keys matches the store, and uploads them if it has none.</summary>
    private async Task PublishDeviceKeysAsync()
    {
        var query = new JsonObject { ["device_keys"] = new JsonObject { [_userId] = new JsonArray(_deviceId) } };
        var response = await RequestAsync("Querying own device keys", "/_matrix/client/v3/keys/query", HttpMethod.Post, query, retry: true).ConfigureAwait(false);
        if (response.TryGetProperty("device_keys", out var users) && users.TryGetProperty(_userId, out var devices) &&
            devices.TryGetProperty(_deviceId, out var published))
        {
            var keys = ParseDeviceKeys(published, _userId, _deviceId);
            if (keys?.Ed25519 != SigningKey || keys.Curve25519 != IdentityKey)
                throw new InvalidOperationException(
                    $"The server already has different encryption keys for device {_deviceId}. The encryption store " +
                    "does not belong to that device. Log in with another device ID, or delete the device from the account.");
            if (!_store.Data.DeviceKeysUploaded)
            {
                _store.Data.DeviceKeysUploaded = true;
                _store.Save();
            }
            return;
        }

        if (_store.Data.DeviceKeysUploaded)
            throw new InvalidOperationException(
                $"The server has no encryption keys for device {_deviceId}, although this store published them. " +
                "The device was probably deleted. Log in again.");

        Account.GenerateOneTimeKeys(OneTimeKeyTarget);
        Account.GenerateFallbackKey();
        await UploadKeysAsync(includeDeviceKeys: true).ConfigureAwait(false);
        _store.Data.DeviceKeysUploaded = true;
        _store.Save();
        Logger.LogInformation("Published encryption keys for device {DeviceId}.", _deviceId);
    }

    private sealed record OwnKeys(UserIdentity? Identity, JsonElement? OwnDevice);

    /// <summary>Reads the account's keys from the server and whether they verify this device, and updates <see cref="State"/>.</summary>
    private async Task<OwnKeys> ReadOwnKeysAsync()
    {
        var (identity, ownDevice, hasInvalidIdentity) = await QueryOwnIdentityAsync().ConfigureAwait(false);
        _accountHasIdentity = identity != null || hasInvalidIdentity;
        _crossSignedDeviceKeys = null;
        if (hasInvalidIdentity)
            Logger.LogWarning("The account's published master key is invalid, so device {DeviceId} can't be verified. " +
                "MatrixClient.ResetEncryptionAsync replaces it.", _deviceId);
        else if (identity == null)
            Logger.LogInformation("The account has no encryption keys, so device {DeviceId} is not verified.", _deviceId);
        else
        {
            PinMasterKey(_userId, identity.MasterKey);
            if (ownDevice is { } published && CrossSigning.IsDeviceCrossSigned(published, _userId, _deviceId, identity))
                RememberCrossSignedDeviceKeys(published);
            else
                Logger.LogInformation("Device {DeviceId} is not verified with the account's keys.", _deviceId);
        }
        ForgetStaleSecrets(identity);
        return new OwnKeys(identity, ownDevice);
    }

    /// <summary>Drops the private cross-signing keys that no longer match the published ones, after a reset in another app.</summary>
    private void ForgetStaleSecrets(UserIdentity? identity)
    {
        var stale = CrossSigning.SecretNames.Where(name => _store.Data.Secrets.TryGetValue(name, out var secret) &&
            (identity == null || !CrossSigning.MatchesIdentity(identity, name, secret))).ToList();
        if (stale.Count == 0)
            return;
        foreach (var name in stale)
            _store.Data.Secrets.Remove(name);
        _store.Save();
        Logger.LogInformation("Dropped {Secrets}: they no longer match the account's published keys.", string.Join(", ", stale));
    }

    /// <summary>Keeps the secrets that match the account's published keys, so this device can verify new devices.</summary>
    private void KeepSecrets(UserIdentity identity, IReadOnlyDictionary<string, string> secrets)
    {
        var kept = secrets.Where(s => CrossSigning.MatchesIdentity(identity, s.Key, s.Value)).ToList();
        foreach (var (name, secret) in kept)
            _store.Data.Secrets[name] = secret;
        if (kept.Count > 0)
            _store.Save();
        var missing = CrossSigning.SecretNames.Where(name => !_store.Data.Secrets.ContainsKey(name)).ToList();
        if (missing.Count > 0)
            Logger.LogWarning("Device {DeviceId} doesn't hold {Secrets}.", _deviceId, string.Join(", ", missing));
    }

    /// <summary>
    /// Another client may have set up or reset the account's keys. Reads them again and reports a changed state.
    /// </summary>
    private async Task RecheckOwnKeysAsync()
    {
        var before = State;
        try
        {
            await ReadOwnKeysAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Could not read the account's encryption keys after they changed.");
            return;
        }
        if (State == before)
            return;
        // The device we're verifying with signed this one; the verification reports that itself.
        if (State == EncryptionState.Operational && _verification != null)
            return;
        Logger.LogInformation("Another client changed the account's encryption keys: {Before} -> {After}.", before, State);
        _client.ReportEncryptionChanged(State);
    }

    public async Task VerifyWithRecoveryKeyAsync(string recoveryKey)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var ownKeys = await ReadOwnKeysAsync().ConfigureAwait(false);
            if (ownKeys.Identity == null)
                throw new InvalidOperationException(_accountHasIdentity
                    ? "The account's published encryption keys are invalid. MatrixClient.ResetEncryptionAsync replaces them."
                    : "The account has no encryption keys yet. MatrixClient.SetUpEncryptionAsync creates them.");
            if (_crossSignedDeviceKeys == null)
                await VerifyWithRecoveryKeyAsync(recoveryKey, ownKeys.Identity, ownKeys.OwnDevice).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Asks the account's other verified devices to verify this one by comparing emojis. Returns once the request is sent.
    /// </summary>
    public async Task<DeviceVerification> RequestOwnDeviceVerificationAsync(CancellationToken cancellationToken)
    {
        DeviceVerification verification;
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var ownKeys = await ReadOwnKeysAsync().ConfigureAwait(false);
            if (State == EncryptionState.Operational)
                throw new InvalidOperationException("This device is verified already.");
            if (ownKeys.Identity == null)
                throw new InvalidOperationException(_accountHasIdentity
                    ? "The account's published encryption keys are invalid. MatrixClient.ResetEncryptionAsync replaces them."
                    : "The account has no encryption keys yet. MatrixClient.SetUpEncryptionAsync creates them.");
            if (_verification != null)
                throw new InvalidOperationException("A verification of this device is running already.");
            // The other device checks our published keys.
            await EnsureDeviceKeysPublishedAsync().ConfigureAwait(false);
            ForgetDevices(_userId);
            var devices = (await GetDevicesAsync([_userId], retry: true).ConfigureAwait(false)).Where(d => d.IsCrossSigned).ToList();
            if (devices.Count == 0)
                throw new InvalidOperationException("The account has no other verified device that could verify this one.");
            verification = new DeviceVerification(this, ownKeys.Identity, devices, _http.CancellationToken);
            _verification = verification;
        }
        finally
        {
            _lock.Release();
        }
        try
        {
            await verification.RequestSent.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await verification.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return verification;
    }

    internal void EndVerification(DeviceVerification verification) => Interlocked.CompareExchange(ref _verification, null, verification);

    /// <summary>
    /// After an emoji verification: keeps the private cross-signing keys the other device sent, and signs this device with
    /// the self-signing key, unless the other device signed this one already.
    /// </summary>
    internal async Task CompleteOwnVerificationAsync(IReadOnlyDictionary<string, string> secrets)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var ownKeys = await ReadOwnKeysAsync().ConfigureAwait(false);
            var selfSigningName = CrossSigning.SecretName(CrossSigning.SelfSigning);
            if (ownKeys.Identity is { } identity)
            {
                if (_crossSignedDeviceKeys == null && secrets.TryGetValue(selfSigningName, out var selfSigningKey) &&
                    CrossSigning.MatchesIdentity(identity, selfSigningName, selfSigningKey))
                    await SignOwnDeviceAsync(new Ed25519KeyPair(CryptoPrimitives.FromBase64(selfSigningKey)), ownKeys.OwnDevice).ConfigureAwait(false);
                if (_crossSignedDeviceKeys != null)
                    KeepSecrets(identity, secrets);
            }
            if (State != EncryptionState.Operational)
                throw new InvalidOperationException("The other device verified this one, but neither signed it nor sent the account's " +
                    "self-signing key.");
        }
        finally
        {
            _lock.Release();
        }
    }

    internal Task SendToDeviceAsync(string type, IEnumerable<DeviceKeys> devices, JsonObject content)
        => RequestAsync($"Sending {type}", $"/_matrix/client/v3/sendToDevice/{Uri.EscapeDataString(type)}/{_http.NextTransactionId()}",
            HttpMethod.Put, CreateToDeviceBody(devices.Select(d => (d, content))), retry: true);

    /// <summary>Unlocks the self-signing key from secret storage with the recovery key and signs this device with it.</summary>
    private async Task VerifyWithRecoveryKeyAsync(string encodedRecoveryKey, UserIdentity identity, JsonElement? ownDevice)
    {
        byte[] recoveryKey;
        try
        {
            recoveryKey = SecretStorage.DecodeRecoveryKey(encodedRecoveryKey);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"The recovery key is invalid: {ex.Message}", "recoveryKey", ex);
        }
        var selfSigningName = CrossSigning.SecretName(CrossSigning.SelfSigning);
        var stored = await ReadStoredSecretsAsync().ConfigureAwait(false);
        if (stored == null || !stored.Secrets.ContainsKey(selfSigningName))
            throw new InvalidOperationException("The account's keys aren't stored under a recovery key, so a recovery key can't " +
                "verify this device. Another client may have created them without one.");
        if (!SecretStorage.MatchesKeyDescription(recoveryKey, stored.KeyDescription))
            throw new ArgumentException("The recovery key does not belong to the account.", "recoveryKey");

        var secrets = new Dictionary<string, string>();
        foreach (var (name, encrypted) in stored.Secrets)
        {
            try
            {
                secrets[name] = SecretStorage.Decrypt(recoveryKey, name, encrypted);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
            {
                if (name == selfSigningName)
                    throw new InvalidOperationException("The account's self-signing key can't be read with this recovery key.", ex);
                Logger.LogWarning(ex, "{Secret} can't be read with the recovery key.", name);
            }
        }
        if (!CrossSigning.MatchesIdentity(identity, selfSigningName, secrets[selfSigningName]))
            throw new InvalidOperationException("The signing keys stored under the recovery key don't match the account's published " +
                "keys. MatrixClient.ResetEncryptionAsync replaces them.");
        await EnsureDeviceKeysPublishedAsync().ConfigureAwait(false);
        await SignOwnDeviceAsync(new Ed25519KeyPair(CryptoPrimitives.FromBase64(secrets[selfSigningName])), ownDevice).ConfigureAwait(false);
        KeepSecrets(identity, secrets);
    }

    /// <summary>Creates the account's first keys and a recovery key, and signs this device. Returns the recovery key.</summary>
    public async Task<string> SetUpEncryptionAsync()
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var (identity, ownDevice, hasInvalidIdentity) = await QueryOwnIdentityAsync().ConfigureAwait(false);
            if (identity != null || hasInvalidIdentity)
            {
                _accountHasIdentity = true;
                throw new InvalidOperationException("The account already has encryption keys. MatrixClient.ResetEncryptionAsync replaces them.");
            }
            return await CreateIdentityAsync(ownDevice, password: null).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Creates new signing keys and a new recovery key, replacing existing ones, and signs this device.
    /// Other devices of the account lose their cross-signature. Returns the recovery key.
    /// </summary>
    public async Task<string> ResetEncryptionAsync(string password)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var (_, ownDevice, _) = await QueryOwnIdentityAsync().ConfigureAwait(false);
            var recoveryKey = await CreateIdentityAsync(ownDevice, password).ConfigureAwait(false);
            ForgetDevices(_userId);
            return recoveryKey;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The IDs of the account's devices that the self-signing key signed, this one included once verified.</summary>
    public async Task<IReadOnlySet<string>> GetVerifiedOwnDeviceIdsAsync()
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var verified = (await GetDevicesAsync([_userId], retry: true).ConfigureAwait(false))
                .Where(d => d.IsCrossSigned).Select(d => d.DeviceId).ToHashSet(StringComparer.Ordinal);
            if (State == EncryptionState.Operational)
                verified.Add(_deviceId);
            return verified;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<(UserIdentity? Identity, JsonElement? OwnDevice, bool HasInvalidIdentity)> QueryOwnIdentityAsync()
    {
        var query = new JsonObject { ["device_keys"] = new JsonObject { [_userId] = new JsonArray(_deviceId) } };
        var response = await RequestAsync("Querying own cross-signing keys", "/_matrix/client/v3/keys/query", HttpMethod.Post, query, retry: true).ConfigureAwait(false);
        JsonElement? ownDevice = response.TryGetProperty("device_keys", out var users) && users.TryGetProperty(_userId, out var devices) &&
            devices.TryGetProperty(_deviceId, out var device) ? device : null;
        var identity = CrossSigning.ReadIdentity(response, _userId);
        var hasMasterKey = response.TryGetProperty("master_keys", out var masterKeys) && masterKeys.ValueKind == JsonValueKind.Object &&
            masterKeys.TryGetProperty(_userId, out _);
        return (identity, ownDevice, identity == null && hasMasterKey);
    }

    /// <summary>
    /// Creates new signing keys and a new recovery key, publishes the keys, stores the private keys in secret storage
    /// under the recovery key and signs this device. Returns the encoded recovery key.
    /// Secret storage changes only after the server accepted the keys, so a refused password leaves the account as it was.
    /// </summary>
    private async Task<string> CreateIdentityAsync(JsonElement? ownDevice, string? password)
    {
        // First, so a device whose keys the server refuses doesn't leave the account with keys nobody got the recovery key for.
        await EnsureDeviceKeysPublishedAsync().ConfigureAwait(false);
        var recoveryKey = RandomNumberGenerator.GetBytes(32);

        var master = Ed25519KeyPair.Generate();
        var selfSigning = Ed25519KeyPair.Generate();
        var userSigning = Ed25519KeyPair.Generate();
        var body = new JsonObject
        {
            ["master_key"] = CrossSigning.CreateKey(_userId, CrossSigning.Master, master, null),
            ["self_signing_key"] = CrossSigning.CreateKey(_userId, CrossSigning.SelfSigning, selfSigning, master),
            ["user_signing_key"] = CrossSigning.CreateKey(_userId, CrossSigning.UserSigning, userSigning, master)
        };
        await UploadCrossSigningKeysAsync(body, password).ConfigureAwait(false);
        _accountHasIdentity = true;
        _store.Data.Secrets.Clear();
        _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.Master)] = CryptoPrimitives.ToBase64(master.Seed);
        _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.SelfSigning)] = CryptoPrimitives.ToBase64(selfSigning.Seed);
        _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.UserSigning)] = CryptoPrimitives.ToBase64(userSigning.Seed);
        // We created this identity, so a change of the pinned key is expected and not reported.
        _store.Data.PinnedMasterKeys[_userId] = CryptoPrimitives.ToBase64(master.PublicKey);
        _store.Save();
        Logger.LogInformation("Created new cross-signing keys for {UserId}.", _userId);

        // Other secrets under an earlier default key, like a key backup from another client, stay readable only with the earlier key.
        var keyId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await PutAccountDataAsync(SecretStorage.KeyType(keyId), SecretStorage.CreateKeyDescription(recoveryKey)).ConfigureAwait(false);
        await PutAccountDataAsync(SecretStorage.DefaultKeyType, new JsonObject { ["key"] = keyId }).ConfigureAwait(false);
        foreach (var (usage, key) in new[] { (CrossSigning.Master, master), (CrossSigning.SelfSigning, selfSigning), (CrossSigning.UserSigning, userSigning) })
        {
            var name = CrossSigning.SecretName(usage);
            var secret = SecretStorage.Encrypt(recoveryKey, name, CryptoPrimitives.ToBase64(key.Seed));
            await PutAccountDataAsync(name, new JsonObject { ["encrypted"] = new JsonObject { [keyId] = secret } }).ConfigureAwait(false);
        }

        await SignOwnDeviceAsync(selfSigning, ownDevice).ConfigureAwait(false);
        return SecretStorage.EncodeRecoveryKey(recoveryKey);
    }

    /// <summary>
    /// Since v1.11 servers accept the first upload without authentication. Replacing existing keys needs the password,
    /// through user-interactive authentication.
    /// </summary>
    private async Task UploadCrossSigningKeysAsync(JsonObject body, string? password)
    {
        const string path = "/_matrix/client/v3/keys/device_signing/upload";
        if (password != null)
        {
            await UserInteractiveAuth.SendWithPasswordAsync(auth =>
            {
                if (auth != null)
                    body["auth"] = auth;
                return RequestAsync("Uploading cross-signing keys", path, HttpMethod.Post, body, retry: true);
            }, _userId, password, "change the account's signing keys").ConfigureAwait(false);
            return;
        }
        try
        {
            await RequestAsync("Uploading cross-signing keys", path, HttpMethod.Post, body, retry: true).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("The server asks for the password before it accepts the account's first " +
                "encryption keys. MatrixClient.ResetEncryptionAsync sets them up with the password.", ex);
        }
    }

    private sealed record StoredSecrets(JsonElement KeyDescription, Dictionary<string, JsonElement> Secrets);

    /// <summary>
    /// The private cross-signing keys stored under the default secret storage key, still encrypted, or null if there is
    /// no default key.
    /// </summary>
    private async Task<StoredSecrets?> ReadStoredSecretsAsync()
    {
        if (await GetAccountDataAsync(SecretStorage.DefaultKeyType).ConfigureAwait(false) is not { } defaultKey ||
            GetString(defaultKey, "key") is not { } keyId ||
            await GetAccountDataAsync(SecretStorage.KeyType(keyId)).ConfigureAwait(false) is not { } description)
            return null;
        var secrets = new Dictionary<string, JsonElement>();
        foreach (var name in CrossSigning.SecretNames)
        {
            if (await GetAccountDataAsync(name).ConfigureAwait(false) is { } secret &&
                secret.TryGetProperty("encrypted", out var encrypted) && encrypted.ValueKind == JsonValueKind.Object &&
                encrypted.TryGetProperty(keyId, out var encryptedSecret))
                secrets[name] = encryptedSecret;
        }
        return new StoredSecrets(description, secrets);
    }

    private async Task SignOwnDeviceAsync(Ed25519KeyPair selfSigningKey, JsonElement? ownDevice)
    {
        // The signed object must match the published device keys, so sign the server's copy.
        var deviceKeys = ownDevice is { } published ? JsonNode.Parse(published.GetRawText())!.AsObject() : CreateDeviceKeys();
        _crossSignedDeviceKeys = await UploadDeviceSignatureAsync(selfSigningKey, _deviceId, deviceKeys).ConfigureAwait(false);
        Logger.LogInformation("Cross-signed device {DeviceId}.", _deviceId);
    }

    /// <summary>Signs one of the account's devices with the self-signing key. Returns the signed device keys.</summary>
    private async Task<JsonObject> UploadDeviceSignatureAsync(Ed25519KeyPair selfSigningKey, string deviceId, JsonObject deviceKeys)
    {
        deviceKeys.Remove("unsigned");
        CanonicalJson.Sign(deviceKeys, _userId, $"ed25519:{CryptoPrimitives.ToBase64(selfSigningKey.PublicKey)}", data => selfSigningKey.Sign(data));
        var response = await RequestAsync("Uploading a device's cross-signing signature", "/_matrix/client/v3/keys/signatures/upload",
            HttpMethod.Post, new JsonObject { [_userId] = new JsonObject { [deviceId] = deviceKeys } }, retry: true).ConfigureAwait(false);
        if (response.TryGetProperty("failures", out var failures) && failures.ValueKind == JsonValueKind.Object && failures.EnumerateObject().Any())
            throw new InvalidOperationException($"The server rejected the signature for device {deviceId}: {failures.GetRawText()}");
        return deviceKeys;
    }

    private void RememberCrossSignedDeviceKeys(JsonElement published)
    {
        _crossSignedDeviceKeys = JsonNode.Parse(published.GetRawText())!.AsObject();
        _crossSignedDeviceKeys.Remove("unsigned");
    }

    /// <summary>
    /// Remembers the user's master key and reports when it differs from the one seen before. Our own account's changes
    /// come as <see cref="EncryptionChanged"/> instead.
    /// </summary>
    private void PinMasterKey(string userId, string masterKey)
    {
        var pinned = _store.Data.PinnedMasterKeys.GetValueOrDefault(userId);
        if (pinned == masterKey)
            return;
        _store.Data.PinnedMasterKeys[userId] = masterKey;
        _store.Save();
        if (pinned != null && userId != _userId)
        {
            _client.ReportIssue(ClientIssueKind.IdentityChanged,
                $"The cross-signing identity of {userId} changed. Only devices signed by the new identity are trusted now.", userId: userId);
        }
    }

    private async Task<JsonElement?> GetAccountDataAsync(string type)
    {
        try
        {
            return await RequestAsync($"Reading account data {type}", AccountDataPath(type), HttpMethod.Get, null, retry: true).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_NOT_FOUND")
        {
            return null;
        }
    }

    private Task PutAccountDataAsync(string type, JsonObject content)
        => RequestAsync($"Writing account data {type}", AccountDataPath(type), HttpMethod.Put, content, retry: true);

    private string AccountDataPath(string type)
        => $"/_matrix/client/v3/user/{Uri.EscapeDataString(_userId)}/account_data/{Uri.EscapeDataString(type)}";

    /// <summary>Processes the encryption parts of a sync response. Runs before room events are handled.</summary>
    public async Task HandleSyncAsync(SyncResponse response)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var user in response.DeviceLists?.Changed ?? [])
                ForgetDevices(user);
            foreach (var user in response.DeviceLists?.Left ?? [])
                ForgetDevices(user);
            if (response.DeviceLists?.Changed?.Contains(_userId) == true)
                await RecheckOwnKeysAsync().ConfigureAwait(false);

            var changed = false;
            foreach (var ev in response.ToDevice?.Events ?? [])
            {
                if (ev?.Content is not { ValueKind: JsonValueKind.Object } content)
                    continue;
                try
                {
                    if (ev.Type == "m.room.encrypted")
                        changed |= await HandleEncryptedToDeviceAsync(ev.Sender, content).ConfigureAwait(false);
                    else if (ev.Type == "m.room_key.withheld")
                        HandleWithheld(ev.Sender, content);
                    else if (ev.Type?.StartsWith("m.key.verification.", StringComparison.Ordinal) == true)
                        await HandleVerificationMessageAsync(ev.Sender, ev.Type, content).ConfigureAwait(false);
                    else if (ev.Type == "m.secret.request")
                        await HandleSecretRequestAsync(ev.Sender, content).ConfigureAwait(false);
                    else
                        _http.Diagnostics.ReportUnhandled(Logger, UnhandledKind.ToDeviceEvent, ev.Type, ev);
                }
                catch (Exception ex) when (MatrixClient.IsEventError(ex))
                {
                    // An Olm session may have advanced before the failure, so the store is saved either way.
                    changed = true;
                    Logger.LogWarning(ex, "Could not handle the to-device event {Type} from {Sender}.", ev.Type, ev.Sender);
                }
            }
            if (response.DeviceLists?.Changed is { Count: > 0 } changedUsers)
                changed |= await RecheckUntrustedSessionsAsync(changedUsers).ConfigureAwait(false);
            changed |= await ReplenishKeysAsync(response.DeviceOneTimeKeysCount, response.DeviceUnusedFallbackKeyTypes).ConfigureAwait(false);
            if (changed)
                _store.Save();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Verification messages between the account's own devices: requests to verify another device, and the messages of
    /// the running verification. Other users aren't verified.
    /// </summary>
    private async Task HandleVerificationMessageAsync(string? sender, string type, JsonElement content)
    {
        if (sender != _userId)
            Logger.LogDebug("Ignoring {Type} from {Sender}: only the account's own devices are verified.", type, sender);
        else if (_verification is { } verification)
            verification.Receive(type, content);
        else if (type == "m.key.verification.request")
            await OfferVerificationRequestAsync(content).ConfigureAwait(false);
        else if (type == "m.key.verification.cancel" && _verificationRequest is { } request &&
                 GetString(content, "transaction_id") == request.TransactionId)
        {
            Logger.LogInformation("Device {DeviceId} withdrew its verification request: {Code}.", request.DeviceId, GetString(content, "code"));
            request.Expire();
        }
    }

    /// <summary>Reports a request of another own device to verify it, if this device can verify it.</summary>
    private async Task OfferVerificationRequestAsync(JsonElement content)
    {
        if (GetString(content, "from_device") is not { } deviceId || deviceId == _deviceId ||
            GetString(content, "transaction_id") is not { } transactionId ||
            !content.TryGetProperty("timestamp", out var timestampElement) || !timestampElement.TryGetInt64(out var timestamp) ||
            timestamp is < 0 or > 253_402_300_799_999)
            return;
        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(timestamp);
        if (age > VerificationRequestValidity || age < -VerificationRequestFutureTolerance)
        {
            Logger.LogInformation("Ignoring the verification request of device {DeviceId}: it was sent {Age} ago.", deviceId, age);
            return;
        }
        if (_verificationRequest != null)
        {
            Logger.LogInformation("Ignoring the verification request of device {DeviceId}: another request waits for an answer.", deviceId);
            return;
        }
        if (State != EncryptionState.Operational || !_store.Data.Secrets.ContainsKey(SelfSigningSecretName))
        {
            Logger.LogInformation("Device {DeviceId} asks to be verified, but this device can't verify others: it doesn't hold " +
                "the account's self-signing key. Signing in again keeps it.", deviceId);
            return;
        }
        if (!content.TryGetProperty("methods", out var methods) || methods.ValueKind != JsonValueKind.Array ||
            !methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == DeviceVerification.SasMethod))
        {
            Logger.LogInformation("Ignoring the verification request of device {DeviceId}: it doesn't offer emoji verification.", deviceId);
            return;
        }

        DeviceKeys? device;
        try
        {
            device = await FindOwnDeviceAsync(deviceId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Ignoring the verification request of device {DeviceId}: its keys couldn't be read.", deviceId);
            return;
        }
        if (device == null)
        {
            Logger.LogWarning("Ignoring the verification request of device {DeviceId}: the server has no valid keys for it.", deviceId);
            return;
        }

        var lifetime = VerificationRequestValidity - age < VerificationRequestPromptTimeout ? VerificationRequestValidity - age
            : VerificationRequestPromptTimeout;
        var request = new DeviceVerificationRequest(this, new RoomUser(_client.CurrentUser), device, transactionId, lifetime,
            _http.CancellationToken);
        _verificationRequest = request;
        request.Expired.Register(() => Interlocked.CompareExchange(ref _verificationRequest, null, request));
        Logger.LogInformation("Device {DeviceId} asks to be verified.", deviceId);
        _client.ReportRequest(request);
    }

    /// <summary>
    /// The account's device with that ID. Asks the server again when it is unknown or not cross-signed, since our list
    /// may be older than the device or its signature.
    /// </summary>
    private async Task<DeviceKeys?> FindOwnDeviceAsync(string deviceId)
    {
        var device = (await GetDevicesAsync([_userId], retry: false).ConfigureAwait(false)).FirstOrDefault(d => d.DeviceId == deviceId);
        if (device is { IsCrossSigned: true })
            return device;
        ForgetDevices(_userId);
        return (await GetDevicesAsync([_userId], retry: false).ConfigureAwait(false)).FirstOrDefault(d => d.DeviceId == deviceId);
    }

    internal async Task<DeviceVerification> AcceptVerificationRequestAsync(DeviceVerificationRequest request, CancellationToken cancellationToken)
    {
        DeviceVerification verification;
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            if (request.Expired.IsCancellationRequested || _verificationRequest != request)
                throw new InvalidOperationException("The verification request expired.");
            if (_verification != null)
                throw new InvalidOperationException("Another verification runs.");
            var (identity, _, _) = await QueryOwnIdentityAsync().ConfigureAwait(false);
            if (identity == null || !_store.Data.Secrets.TryGetValue(SelfSigningSecretName, out var selfSigningKey) ||
                !CrossSigning.MatchesIdentity(identity, SelfSigningSecretName, selfSigningKey))
                throw new InvalidOperationException("This device can no longer verify other devices: the account's keys changed.");
            request.StopExpiry();
            _verificationRequest = null;
            _deferredSecretRequests.Clear();
            verification = new DeviceVerification(this, identity, request.Device, request.TransactionId, _http.CancellationToken);
            _verification = verification;
        }
        finally
        {
            _lock.Release();
        }
        try
        {
            await verification.RequestSent.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await verification.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return verification;
    }

    internal async Task DeclineVerificationRequestAsync(DeviceVerificationRequest request, string? reason, CancellationToken cancellationToken)
    {
        request.StopExpiry();
        Interlocked.CompareExchange(ref _verificationRequest, null, request);
        await SendToDeviceAsync("m.key.verification.cancel", [request.Device], new JsonObject
        {
            ["transaction_id"] = request.TransactionId,
            ["code"] = "m.user",
            ["reason"] = reason ?? "The user declined the verification."
        }).WaitAsync(cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Declined the verification request of device {DeviceId}.", request.DeviceId);
    }

    /// <summary>
    /// After the user confirmed the emojis of another own device: signs it with the account's self-signing key and
    /// answers the secret requests it sent meanwhile.
    /// </summary>
    internal async Task ApproveOwnDeviceAsync(DeviceKeys device)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            if (!_store.Data.Secrets.TryGetValue(SelfSigningSecretName, out var selfSigningKey))
                throw new InvalidOperationException("This device no longer holds the account's self-signing key.");
            var query = new JsonObject { ["device_keys"] = new JsonObject { [_userId] = new JsonArray(device.DeviceId) } };
            var response = await RequestAsync("Querying device keys", "/_matrix/client/v3/keys/query", HttpMethod.Post, query, retry: true).ConfigureAwait(false);
            if (!response.TryGetProperty("device_keys", out var users) || !users.TryGetProperty(_userId, out var devices) ||
                !devices.TryGetProperty(device.DeviceId, out var published) ||
                ParseDeviceKeys(published, _userId, device.DeviceId) is not { } keys ||
                keys.Ed25519 != device.Ed25519 || keys.Curve25519 != device.Curve25519)
                throw new InvalidOperationException($"Device {device.DeviceId} changed its keys during the verification.");

            await UploadDeviceSignatureAsync(new Ed25519KeyPair(CryptoPrimitives.FromBase64(selfSigningKey)), device.DeviceId,
                JsonNode.Parse(published.GetRawText())!.AsObject()).ConfigureAwait(false);
            _approvedDevices.Add(ApprovalKey(device));
            ForgetDevices(_userId);
            Logger.LogInformation("Cross-signed device {DeviceId} after verifying it.", device.DeviceId);

            var deferred = _deferredSecretRequests.ToList();
            _deferredSecretRequests.Clear();
            foreach (var content in deferred)
                await HandleSecretRequestAsync(_userId, content).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private static string ApprovalKey(DeviceKeys device) => $"{device.Id}|{device.Ed25519}";

    /// <summary>
    /// Sends one of the secrets this device holds to another own device that asks for it, if the account's
    /// self-signing key signed that device or this device verified it. Requests from the device being verified wait
    /// until the user confirmed it.
    /// </summary>
    private async Task HandleSecretRequestAsync(string? sender, JsonElement content)
    {
        // Cancellations need nothing: requests are answered right away.
        if (sender != _userId || GetString(content, "action") != "request" || GetString(content, "name") is not { } name ||
            GetString(content, "request_id") is not { } requestId ||
            GetString(content, "requesting_device_id") is not { } deviceId || deviceId == _deviceId)
            return;
        if (!_store.Data.Secrets.TryGetValue(name, out var secret))
        {
            Logger.LogDebug("Device {DeviceId} asks for {Secret}, which this device doesn't hold.", deviceId, name);
            return;
        }
        try
        {
            var device = await FindOwnDeviceAsync(deviceId).ConfigureAwait(false);
            if (device != null && (device.IsCrossSigned || _approvedDevices.Contains(ApprovalKey(device))))
                await SendSecretAsync(device, name, requestId, secret).ConfigureAwait(false);
            else if (_verification?.ApprovingDeviceId == deviceId)
            {
                if (_deferredSecretRequests.Count < MaxDeferredSecretRequests)
                    _deferredSecretRequests.Add(content.Clone());
            }
            else
                Logger.LogWarning("Not sending {Secret} to device {DeviceId}: it isn't verified.", name, deviceId);
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Could not send {Secret} to device {DeviceId}.", name, deviceId);
        }
    }

    private async Task SendSecretAsync(DeviceKeys device, string name, string requestId, string secret)
    {
        if (!_store.Data.OlmSessions.TryGetValue(device.Curve25519, out var sessions) || sessions.Count == 0)
            await CreateOlmSessionsAsync([device]).ConfigureAwait(false);
        var message = EncryptToDevice(device, "m.secret.send", new JsonObject { ["request_id"] = requestId, ["secret"] = secret },
            _crossSignedDeviceKeys ?? CreateDeviceKeys());
        if (message == null)
        {
            Logger.LogWarning("Could not send {Secret} to device {DeviceId}: no one-time key available.", name, device.DeviceId);
            return;
        }
        // The advanced Olm session must be on disk before its message leaves.
        _store.Save();
        await RequestAsync("Sending a secret", $"/_matrix/client/v3/sendToDevice/m.room.encrypted/{_http.NextTransactionId()}",
            HttpMethod.Put, CreateToDeviceBody([(device, message)]), retry: true).ConfigureAwait(false);
        Logger.LogInformation("Sent {Secret} to device {DeviceId}.", name, device.DeviceId);
    }

    private void ForgetDevices(string userId)
    {
        _devices.Remove(userId);
        _identities.Remove(userId);
    }

    /// <summary>Remembers why a device didn't share a key with us, to explain the undecryptable messages.</summary>
    private void HandleWithheld(string? sender, JsonElement content)
    {
        if (GetString(content, "session_id") is not { } sessionId || GetString(content, "code") is not { } code)
            return;
        if (_withheldSessions.Count >= MaxWithheldSessions)
            _withheldSessions.Clear();
        _withheldSessions[sessionId] = code;
        Logger.LogDebug("{Sender} withheld room key {SessionId} from this device: {Code}.", sender, sessionId, code);
    }

    /// <summary>Sessions from a device that its owner cross-signed later become readable.</summary>
    private async Task<bool> RecheckUntrustedSessionsAsync(List<string> changedUsers)
    {
        var users = changedUsers.ToHashSet(StringComparer.Ordinal);
        var sessions = _store.Data.InboundGroupSessions.Values
            .Where(s => s.SenderCrossSigned == false && users.Contains(s.SenderUserId)).ToList();
        if (sessions.Count == 0)
            return false;

        List<DeviceKeys> devices;
        try
        {
            devices = await GetDevicesAsync(sessions.Select(s => s.SenderUserId), retry: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Could not check whether devices were cross-signed in the meantime.");
            return false;
        }

        var changed = false;
        foreach (var session in sessions)
        {
            if (devices.Any(d => d.IsCrossSigned && d.UserId == session.SenderUserId && d.Curve25519 == session.SenderKey))
            {
                session.SenderCrossSigned = true;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Call for every membership change, so key sharing uses current members and rotates after a leave.</summary>
    public void OnMembershipChanged(string roomId, Membership membership)
    {
        Interlocked.Increment(ref _membershipVersion);
        _roomMembers.TryRemove(roomId, out _);
        if (membership is Membership.Leave or Membership.Ban && _outboundSessions.TryRemove(roomId, out _))
            Logger.LogDebug("Discarded the outbound Megolm session for {RoomId} after a member left.", roomId);
    }

    private async Task<bool> ReplenishKeysAsync(Dictionary<string, int>? counts, List<string>? unusedFallbackKeyTypes)
    {
        if (!DeviceKeysPublished)
            return false;
        var count = counts?.GetValueOrDefault(SignedCurve25519) ?? 0;
        var fallbackUsed = unusedFallbackKeyTypes != null && !unusedFallbackKeyTypes.Contains(SignedCurve25519);
        if (count >= OneTimeKeyTarget / 2 && !fallbackUsed)
            return false;

        var missing = OneTimeKeyTarget - count - Account.UnpublishedOneTimeKeys().Count;
        if (missing > 0)
            Account.GenerateOneTimeKeys(missing);
        if (fallbackUsed && Account.UnpublishedFallbackKey() == null)
            Account.GenerateFallbackKey();
        Account.ForgetOldestOneTimeKeys(MaxStoredOneTimeKeys);
        try
        {
            await UploadKeysAsync(includeDeviceKeys: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Uploading one-time keys failed. Retrying after the next sync.");
        }
        return true;
    }

    /// <summary>Saves the private keys first, then uploads everything not yet published.</summary>
    private async Task UploadKeysAsync(bool includeDeviceKeys)
    {
        _store.Save();
        var body = new JsonObject();
        if (includeDeviceKeys)
            body["device_keys"] = CreateDeviceKeys();

        var oneTimeKeys = new JsonObject();
        foreach (var (keyId, publicKey) in Account.UnpublishedOneTimeKeys())
            oneTimeKeys[$"{SignedCurve25519}:{keyId}"] = CreateSignedKey(publicKey, fallback: false);
        body["one_time_keys"] = oneTimeKeys;
        if (Account.UnpublishedFallbackKey() is { } fallback)
            body["fallback_keys"] = new JsonObject { [$"{SignedCurve25519}:{fallback.KeyId}"] = CreateSignedKey(fallback.PublicKey, fallback: true) };

        await RequestAsync("Uploading encryption keys", "/_matrix/client/v3/keys/upload", HttpMethod.Post, body, retry: true).ConfigureAwait(false);
        Account.MarkKeysAsPublished();
        _store.Save();
    }

    private JsonObject CreateDeviceKeys()
    {
        var keys = new JsonObject
        {
            ["user_id"] = _userId,
            ["device_id"] = _deviceId,
            ["algorithms"] = new JsonArray(OlmAlgorithm, MegolmAlgorithm),
            ["keys"] = new JsonObject { [$"curve25519:{_deviceId}"] = IdentityKey, [$"ed25519:{_deviceId}"] = SigningKey }
        };
        CanonicalJson.Sign(keys, _userId, $"ed25519:{_deviceId}", data => Account.Sign(data));
        return keys;
    }

    private JsonObject CreateSignedKey(byte[] publicKey, bool fallback)
    {
        var key = new JsonObject { ["key"] = CryptoPrimitives.ToBase64(publicKey) };
        if (fallback)
            key["fallback"] = true;
        CanonicalJson.Sign(key, _userId, $"ed25519:{_deviceId}", data => Account.Sign(data));
        return key;
    }

    /// <summary>Decrypts and validates an Olm to-device event. Returns true if stored state changed.</summary>
    private async Task<bool> HandleEncryptedToDeviceAsync(string? sender, JsonElement content)
    {
        if (sender == null || GetString(content, "algorithm") != OlmAlgorithm || GetString(content, "sender_key") is not { } senderKey ||
            !content.TryGetProperty("ciphertext", out var ciphertexts) || ciphertexts.ValueKind != JsonValueKind.Object ||
            !ciphertexts.TryGetProperty(IdentityKey, out var ciphertext) || GetString(ciphertext, "body") is not { } body ||
            !ciphertext.TryGetProperty("type", out var typeElement) || !typeElement.TryGetInt32(out var type))
        {
            Logger.LogWarning("Ignoring an encrypted to-device event from {Sender} that is not Olm or not for this device.", sender);
            return false;
        }

        var plaintext = DecryptOlm(senderKey, type, body);
        if (plaintext == null)
        {
            Logger.LogWarning("Could not decrypt an Olm message from {Sender} ({SenderKey}).", sender, senderKey);
            return false;
        }

        JsonElement payload;
        try
        {
            payload = JsonSerializer.Deserialize<JsonElement>(plaintext);
        }
        catch (JsonException ex)
        {
            Logger.LogWarning(ex, "Olm message from {Sender} contains invalid JSON.", sender);
            return true;
        }

        if (await IsValidOlmPayloadAsync(payload, sender, senderKey).ConfigureAwait(false) is not { } device)
            return true;

        var eventType = GetString(payload, "type");
        if (eventType == "m.room_key" && payload.TryGetProperty("content", out var roomKey))
            HandleRoomKey(sender, senderKey, roomKey, device.IsCrossSigned);
        else if (eventType == "m.secret.send" && payload.TryGetProperty("content", out var secret))
            _verification?.ReceiveSecret(device, secret);
        else if (eventType?.StartsWith("m.key.verification.", StringComparison.Ordinal) == true &&
                 payload.TryGetProperty("content", out var verificationContent))
            await HandleVerificationMessageAsync(sender, eventType, verificationContent).ConfigureAwait(false);
        else if (eventType == "m.secret.request" && payload.TryGetProperty("content", out var secretRequest))
            await HandleSecretRequestAsync(sender, secretRequest).ConfigureAwait(false);
        else if (eventType != "m.dummy")
            _http.Diagnostics.ReportUnhandled(Logger, UnhandledKind.EncryptedToDeviceEvent, eventType);
        return true;
    }

    private byte[]? DecryptOlm(string senderKey, int type, string body)
    {
        var sessions = _store.Data.OlmSessions.GetValueOrDefault(senderKey) ?? [];
        foreach (var session in sessions.OrderByDescending(s => s.LastUsedAt))
        {
            if (type == 0 && !session.Matches(body))
                continue;
            try
            {
                return session.Decrypt(type, body);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                Logger.LogDebug(ex, "Olm session {SessionId} could not decrypt a message.", session.SessionId);
                if (type == 0)
                    return null; // The matching session failed; a new session would fail the same way.
            }
        }
        if (type != 0)
            return null;

        try
        {
            var (newSession, plaintext) = Account.CreateInboundSession(CryptoPrimitives.FromBase64(senderKey), body);
            AddOlmSession(senderKey, newSession);
            return plaintext;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            Logger.LogDebug(ex, "Could not create an Olm session from a pre-key message.");
            return null;
        }
    }

    private void AddOlmSession(string theirIdentityKey, OlmSession session)
    {
        if (!_store.Data.OlmSessions.TryGetValue(theirIdentityKey, out var sessions))
            _store.Data.OlmSessions[theirIdentityKey] = sessions = [];
        sessions.Add(session);
        if (sessions.Count > MaxOlmSessionsPerDevice)
            sessions.Remove(sessions.MinBy(s => s.LastUsedAt)!);
    }

    /// <summary>
    /// The checks from "Validation of incoming decrypted events", plus proof that the sender owns the device.
    /// Returns the sending device, or null if the message must be discarded.
    /// </summary>
    private async Task<DeviceKeys?> IsValidOlmPayloadAsync(JsonElement payload, string sender, string senderKey)
    {
        var senderSigningKey = payload.TryGetProperty("keys", out var keys) ? GetString(keys, "ed25519") : null;
        var recipientKey = payload.TryGetProperty("recipient_keys", out var recipientKeys) ? GetString(recipientKeys, "ed25519") : null;
        if (GetString(payload, "sender") != sender || GetString(payload, "recipient") != _userId ||
            recipientKey != SigningKey || senderSigningKey == null)
        {
            Logger.LogWarning("Discarding an Olm message from {Sender}: sender or recipient do not match.", sender);
            return null;
        }

        DeviceKeys? device;
        if (payload.TryGetProperty("sender_device_keys", out var senderDeviceKeys) && senderDeviceKeys.ValueKind != JsonValueKind.Null)
        {
            device = ParseDeviceKeys(senderDeviceKeys, sender, null);
            if (device == null)
            {
                Logger.LogWarning("Discarding an Olm message from {Sender}: invalid sender_device_keys.", sender);
                return null;
            }
            // The published copy may carry the cross-signature even if the sender's copy doesn't.
            var published = (await GetDevicesAsync([sender], retry: true).ConfigureAwait(false))
                .FirstOrDefault(d => d.DeviceId == device.DeviceId && d.Ed25519 == device.Ed25519);
            device = device with
            {
                IsCrossSigned = published?.IsCrossSigned == true ||
                    CrossSigning.IsDeviceCrossSigned(senderDeviceKeys, sender, device.DeviceId, _identities.GetValueOrDefault(sender))
            };
        }
        else
        {
            var devices = await GetDevicesAsync([sender], retry: true).ConfigureAwait(false);
            device = devices.FirstOrDefault(d => d.Curve25519 == senderKey);
        }

        if (device?.Curve25519 != senderKey || device.Ed25519 != senderSigningKey)
        {
            Logger.LogWarning("Discarding an Olm message from {Sender}: the sending device's keys do not match.", sender);
            return null;
        }
        return device;
    }

    private void HandleRoomKey(string sender, string senderKey, JsonElement content, bool senderCrossSigned)
    {
        if (GetString(content, "algorithm") != MegolmAlgorithm || GetString(content, "room_id") is not { } roomId ||
            GetString(content, "session_id") is not { } sessionId || GetString(content, "session_key") is not { } sessionKey)
        {
            Logger.LogWarning("Ignoring an unsupported or incomplete room key from {Sender}.", sender);
            return;
        }

        MegolmInboundSession session;
        try
        {
            session = MegolmInboundSession.FromSessionKey(sessionKey);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            Logger.LogWarning(ex, "Ignoring an invalid room key from {Sender}.", sender);
            return;
        }
        if (session.SessionId != sessionId)
        {
            Logger.LogWarning("Ignoring a room key from {Sender} whose session ID does not match its key.", sender);
            return;
        }

        if (_store.Data.InboundGroupSessions.TryGetValue(sessionId, out var existing))
        {
            if (existing.RoomId != roomId || existing.SenderUserId != sender || existing.SenderKey != senderKey)
            {
                Logger.LogWarning("Ignoring a room key from {Sender} for a session that belongs to someone else.", sender);
                return;
            }
            if (senderCrossSigned && existing.SenderCrossSigned == false)
                existing.SenderCrossSigned = true;
            if (session.FirstKnownIndex >= existing.Session.FirstKnownIndex)
                return;
        }

        _store.Data.InboundGroupSessions[sessionId] = new InboundGroupSession
        {
            RoomId = roomId,
            SenderUserId = sender,
            SenderKey = senderKey,
            Export = session.Export(),
            // A better copy of a known session keeps the trust it had, also when it was stored before we checked.
            SenderCrossSigned = senderCrossSigned ? true : existing != null ? existing.SenderCrossSigned : false
        };
        Logger.LogDebug("Received room key {SessionId} for {RoomId} from {Sender}.", sessionId, roomId, sender);
    }

    /// <summary>
    /// Decrypts a Megolm room event. Returns null, logs a warning and sets <paramref name="failure"/>
    /// if it cannot be decrypted or fails validation.
    /// </summary>
    public RoomEvent? DecryptRoomEvent(string roomId, RoomEvent encrypted, out string? failure)
    {
        failure = null;
        if (encrypted.Content is not { ValueKind: JsonValueKind.Object } content ||
            GetString(content, "algorithm") != MegolmAlgorithm ||
            GetString(content, "session_id") is not { } sessionId || GetString(content, "ciphertext") is not { } ciphertext)
        {
            failure = "unsupported algorithm or missing fields";
            Logger.LogWarning("Cannot decrypt event {EventId} in {RoomId}: unsupported algorithm or missing fields.", encrypted.EventId, roomId);
            return null;
        }
        if (!_store.Data.InboundGroupSessions.TryGetValue(sessionId, out var record))
        {
            failure = _withheldSessions.TryGetValue(sessionId, out var code)
                ? $"the sender withheld the key from this device ({DescribeWithheldCode(code)}){(code == UnverifiedCode ? DescribeUnverifiedState() : "")}"
                : "the sender has not shared the key for it with this device";
            Logger.LogWarning("Cannot decrypt event {EventId} in {RoomId}: no key for session {SessionId}.", encrypted.EventId, roomId, sessionId);
            return null;
        }
        if (record.RoomId != roomId || record.SenderUserId != encrypted.Sender)
        {
            failure = "its key belongs to another room or sender";
            Logger.LogWarning("Discarding event {EventId} in {RoomId}: the session belongs to another room or sender.", encrypted.EventId, roomId);
            return null;
        }
        if (record.SenderCrossSigned == false)
        {
            failure = "it was sent from a device that its owner has not cross-signed";
            Logger.LogWarning("Not showing event {EventId} in {RoomId}: the sending device is not cross-signed.", encrypted.EventId, roomId);
            return null;
        }

        try
        {
            var (plaintext, index) = record.Session.Decrypt(ciphertext);
            var firstEventId = _decryptedEventIds.GetOrAdd((sessionId, index), encrypted.EventId);
            if (firstEventId != encrypted.EventId)
            {
                failure = $"it replays the content of event {firstEventId}";
                Logger.LogWarning("Discarding event {EventId} in {RoomId}: it replays message index {Index} of event {FirstEventId}.",
                    encrypted.EventId, roomId, index, firstEventId);
                return null;
            }

            var payload = JsonNode.Parse(plaintext)?.AsObject();
            if (payload?["room_id"]?.GetValue<string>() != roomId || payload["type"]?.GetValue<string>() is not { } type ||
                payload["content"] is not JsonObject decryptedContent)
            {
                failure = "the decrypted content is invalid";
                Logger.LogWarning("Discarding event {EventId} in {RoomId}: invalid decrypted payload.", encrypted.EventId, roomId);
                return null;
            }

            // Relations live in the cleartext part, so the server can aggregate them.
            decryptedContent.Remove("m.relates_to");
            if (content.TryGetProperty("m.relates_to", out var relatesTo))
                decryptedContent["m.relates_to"] = JsonNode.Parse(relatesTo.GetRawText());

            return new RoomEvent
            {
                Type = type,
                Content = JsonSerializer.SerializeToElement(decryptedContent),
                Sender = encrypted.Sender,
                EventId = encrypted.EventId,
                OriginServerTs = encrypted.OriginServerTs,
                Unsigned = encrypted.Unsigned
            };
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or InvalidOperationException or ArgumentException)
        {
            failure = ex is CryptographicException ? $"decryption failed: {ex.Message.TrimEnd('.')}" : "the decrypted content is invalid";
            Logger.LogWarning(ex, "Cannot decrypt event {EventId} in {RoomId}.", encrypted.EventId, roomId);
            return null;
        }
    }

    /// <summary>
    /// Encrypts event content for a room, sharing the room key with every device of
    /// joined and invited members first. Returns the content of the m.room.encrypted event.
    /// </summary>
    public async Task<JsonObject> EncryptRoomEventAsync(Room room, string eventType, JsonObject content)
    {
        if (room.Encryption?.Algorithm != MegolmAlgorithm)
            throw new NotSupportedException(
                $"Cannot send to room {room.RoomId.Full}: its encryption algorithm '{room.Encryption?.Algorithm}' is not supported.");
        if (!DeviceKeysPublished)
            throw new InvalidOperationException($"Cannot send to encrypted room {room.RoomId.Full}: encryption isn't set up on " +
                "this device. MatrixClient.SetUpEncryptionAsync, VerifyWithRecoveryKeyAsync or RequestDeviceVerificationAsync set it up.");

        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var roomId = room.RoomId.Full;
            var members = await GetRoomMembersAsync(roomId).ConfigureAwait(false);
            var devices = await GetDevicesAsync(members, retry: false).ConfigureAwait(false);
            var trusted = devices.Where(d => d.IsCrossSigned).ToList();

            var outbound = _outboundSessions.GetValueOrDefault(roomId);
            if (outbound == null || ShouldRotate(outbound, room, trusted))
            {
                outbound = new OutboundGroupSession();
                _outboundSessions[roomId] = outbound;
                // Keep our own copy, so we can read our messages in the timeline and history.
                _store.Data.InboundGroupSessions[outbound.Session.SessionId] = new InboundGroupSession
                {
                    RoomId = roomId,
                    SenderUserId = _userId,
                    SenderKey = IdentityKey,
                    Export = MegolmInboundSession.FromSessionKey(outbound.Session.ExportSessionKey()).Export(),
                    SenderCrossSigned = true
                };
                _store.Save();
            }

            var recipients = trusted.Where(d => !outbound.SharedWith.ContainsKey(d.Id)).ToList();
            if (recipients.Count > 0)
                await ShareRoomKeyAsync(room, outbound, recipients).ConfigureAwait(false);
            var notCrossSigned = devices.Where(d => !d.IsCrossSigned && outbound.NotSharedReported.Add(d.Id)).ToList();
            if (notCrossSigned.Count > 0)
                await WithholdRoomKeyAsync(room, outbound, notCrossSigned).ConfigureAwait(false);

            var relatesTo = content["m.relates_to"]?.DeepClone();
            var payloadContent = content.DeepClone().AsObject();
            payloadContent.Remove("m.relates_to");
            var payload = new JsonObject { ["type"] = eventType, ["content"] = payloadContent, ["room_id"] = roomId };
            var encrypted = new JsonObject
            {
                ["algorithm"] = MegolmAlgorithm,
                ["sender_key"] = IdentityKey,
                ["device_id"] = _deviceId,
                ["session_id"] = outbound.Session.SessionId,
                ["ciphertext"] = outbound.Session.Encrypt(Encoding.UTF8.GetBytes(payload.ToJsonString()))
            };
            if (relatesTo != null)
                encrypted["m.relates_to"] = relatesTo;
            return encrypted;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static bool ShouldRotate(OutboundGroupSession outbound, Room room, List<DeviceKeys> devices)
    {
        long periodMs = 604_800_000;
        long periodMessages = 100;
        if (room.StateEvents.TryGetValue(("m.room.encryption", ""), out var state) && state.Content.ValueKind == JsonValueKind.Object)
        {
            if (state.Content.TryGetProperty("rotation_period_ms", out var ms) && ms.TryGetInt64(out var msValue) && msValue > 0)
                periodMs = msValue;
            if (state.Content.TryGetProperty("rotation_period_msgs", out var msgs) && msgs.TryGetInt64(out var msgsValue) && msgsValue > 0)
                periodMessages = msgsValue;
        }
        if (outbound.Session.MessageIndex >= periodMessages || DateTimeOffset.UtcNow - outbound.CreatedAt >= TimeSpan.FromMilliseconds(periodMs))
            return true;

        // A device that received the key but is gone, has new keys or lost its cross-signature must not read future messages.
        var current = devices.ToDictionary(d => d.Id, d => d.Curve25519);
        return outbound.SharedWith.Any(shared => current.GetValueOrDefault(shared.Key) != shared.Value);
    }

    private async Task ShareRoomKeyAsync(Room room, OutboundGroupSession outbound, List<DeviceKeys> recipients)
    {
        var roomId = room.RoomId.Full;
        var withoutSession = recipients.Where(d => !_store.Data.OlmSessions.TryGetValue(d.Curve25519, out var s) || s.Count == 0).ToList();
        if (withoutSession.Count > 0)
            await CreateOlmSessionsAsync(withoutSession).ConfigureAwait(false);

        var roomKey = new JsonObject
        {
            ["algorithm"] = MegolmAlgorithm,
            ["room_id"] = roomId,
            ["session_id"] = outbound.Session.SessionId,
            ["session_key"] = outbound.Session.ExportSessionKey()
        };
        var ownDeviceKeys = _crossSignedDeviceKeys ?? CreateDeviceKeys();
        var messages = new List<(DeviceKeys Device, JsonObject Content)>();
        foreach (var device in recipients)
        {
            if (EncryptToDevice(device, "m.room_key", roomKey.DeepClone().AsObject(), ownDeviceKeys) is not { } message)
            {
                Logger.LogWarning("Cannot share the room key for {RoomId} with device {DeviceId} of {UserId}: no one-time key available.",
                    roomId, device.DeviceId, device.UserId);
                // Sharing is retried on every send; report each device once per session.
                if (outbound.NotSharedReported.Add(device.Id))
                {
                    room.Client.ReportIssue(ClientIssueKind.RoomKeyNotShared,
                        $"Device {device.DeviceId} of {device.UserId} cannot read our messages in room {roomId}: " +
                        "could not set up an encrypted channel to it.", room, device.UserId);
                }
                continue;
            }
            messages.Add((device, message));
        }
        // Advanced Olm sessions must be on disk before their messages leave.
        _store.Save();

        foreach (var batch in messages.Chunk(ToDeviceBatchSize))
        {
            await RequestAsync("Sharing a room key", $"/_matrix/client/v3/sendToDevice/m.room.encrypted/{_http.NextTransactionId()}",
                HttpMethod.Put, CreateToDeviceBody(batch), retry: false).ConfigureAwait(false);
            foreach (var (device, _) in batch)
                outbound.SharedWith[device.Id] = device.Curve25519;
        }
    }

    /// <summary>
    /// Reports devices that don't get the room key because their owner hasn't cross-signed them,
    /// and tells them why with <c>m.room_key.withheld</c>.
    /// </summary>
    private async Task WithholdRoomKeyAsync(Room room, OutboundGroupSession outbound, List<DeviceKeys> devices)
    {
        var roomId = room.RoomId.Full;
        var content = new JsonObject
        {
            ["algorithm"] = MegolmAlgorithm,
            ["room_id"] = roomId,
            ["session_id"] = outbound.Session.SessionId,
            ["sender_key"] = IdentityKey,
            ["code"] = UnverifiedCode,
            ["reason"] = "The sender only shares keys with devices that their owner cross-signed."
        };
        foreach (var device in devices)
        {
            Logger.LogInformation("Not sharing the room key for {RoomId} with device {DeviceId} of {UserId}: not cross-signed.",
                roomId, device.DeviceId, device.UserId);
            room.Client.ReportIssue(ClientIssueKind.RoomKeyNotShared,
                $"Device {device.DeviceId} of {device.UserId} cannot read our messages in room {roomId}: " +
                "its owner has not cross-signed it.", room, device.UserId);
        }

        foreach (var batch in devices.Chunk(ToDeviceBatchSize))
        {
            try
            {
                await RequestAsync("Withholding a room key", $"/_matrix/client/v3/sendToDevice/m.room_key.withheld/{_http.NextTransactionId()}",
                    HttpMethod.Put, CreateToDeviceBody(batch.Select(d => (d, content))), retry: false).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
            {
                // Only informational for the other side; the message itself can still be sent.
                Logger.LogWarning(ex, "Could not tell devices in {RoomId} why they don't get the room key.", roomId);
            }
        }
    }

    /// <summary>Encrypts a to-device event with our newest Olm session with the device, or returns null without one.</summary>
    private JsonObject? EncryptToDevice(DeviceKeys device, string type, JsonObject content, JsonObject ownDeviceKeys)
    {
        if (!_store.Data.OlmSessions.TryGetValue(device.Curve25519, out var sessions) || sessions.Count == 0)
            return null;
        var payload = new JsonObject
        {
            ["type"] = type,
            ["content"] = content,
            ["sender"] = _userId,
            ["sender_device"] = _deviceId,
            ["keys"] = new JsonObject { ["ed25519"] = SigningKey },
            ["recipient"] = device.UserId,
            ["recipient_keys"] = new JsonObject { ["ed25519"] = device.Ed25519 },
            ["sender_device_keys"] = ownDeviceKeys.DeepClone()
        };
        var (messageType, body) = sessions.MaxBy(s => s.LastUsedAt)!.Encrypt(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        return new JsonObject
        {
            ["algorithm"] = OlmAlgorithm,
            ["sender_key"] = IdentityKey,
            ["ciphertext"] = new JsonObject { [device.Curve25519] = new JsonObject { ["type"] = messageType, ["body"] = body } }
        };
    }

    private static JsonObject CreateToDeviceBody(IEnumerable<(DeviceKeys Device, JsonObject Content)> messages)
    {
        var body = new JsonObject();
        foreach (var (device, content) in messages)
        {
            if (body[device.UserId] is not JsonObject userMessages)
                body[device.UserId] = userMessages = [];
            userMessages[device.DeviceId] = content.DeepClone();
        }
        return new JsonObject { ["messages"] = body };
    }

    private async Task CreateOlmSessionsAsync(List<DeviceKeys> devices)
    {
        var request = new JsonObject();
        foreach (var device in devices)
        {
            if (request[device.UserId] is not JsonObject userRequest)
                request[device.UserId] = userRequest = [];
            userRequest[device.DeviceId] = SignedCurve25519;
        }
        var response = await RequestAsync("Claiming one-time keys", "/_matrix/client/v3/keys/claim", HttpMethod.Post,
            new JsonObject { ["one_time_keys"] = request }, retry: false).ConfigureAwait(false);
        if (!response.TryGetProperty("one_time_keys", out var claimed) || claimed.ValueKind != JsonValueKind.Object)
            return;

        foreach (var device in devices)
        {
            if (!claimed.TryGetProperty(device.UserId, out var userKeys) || userKeys.ValueKind != JsonValueKind.Object ||
                !userKeys.TryGetProperty(device.DeviceId, out var deviceKeys) || deviceKeys.ValueKind != JsonValueKind.Object)
                continue;
            var key = deviceKeys.EnumerateObject().FirstOrDefault(p => p.Name.StartsWith(SignedCurve25519 + ":", StringComparison.Ordinal));
            if (key.Value.ValueKind != JsonValueKind.Object || GetString(key.Value, "key") is not { } oneTimeKey ||
                !CanonicalJson.Verify(key.Value, device.UserId, $"ed25519:{device.DeviceId}", CryptoPrimitives.FromBase64(device.Ed25519)))
            {
                Logger.LogWarning("Ignoring an invalid one-time key for device {DeviceId} of {UserId}.", device.DeviceId, device.UserId);
                continue;
            }
            try
            {
                var session = Account.CreateOutboundSession(CryptoPrimitives.FromBase64(device.Curve25519), CryptoPrimitives.FromBase64(oneTimeKey));
                AddOlmSession(device.Curve25519, session);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                Logger.LogWarning(ex, "Could not create an Olm session with device {DeviceId} of {UserId}.", device.DeviceId, device.UserId);
            }
        }
    }

    private async Task<List<string>> GetRoomMembersAsync(string roomId)
    {
        if (_roomMembers.TryGetValue(roomId, out var cached))
            return cached;

        var version = Volatile.Read(ref _membershipVersion);
        var response = await RequestAsync("Fetching room members",
            $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(roomId)}/members?not_membership=leave", HttpMethod.Get, null, retry: false).ConfigureAwait(false);
        var members = new List<string>();
        if (response.TryGetProperty("chunk", out var chunk) && chunk.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in chunk.EnumerateArray())
            {
                var membership = member.TryGetProperty("content", out var memberContent) ? GetString(memberContent, "membership") : null;
                if (membership is "join" or "invite" && GetString(member, "state_key") is { } userId)
                    members.Add(userId);
            }
        }
        // A membership change during the request makes this list stale; use it once, but don't cache it.
        if (Volatile.Read(ref _membershipVersion) == version)
            _roomMembers[roomId] = members;
        return members;
    }

    /// <summary>All devices of the given users with valid keys, except this device. Also loads the users' cross-signing keys.</summary>
    private async Task<List<DeviceKeys>> GetDevicesAsync(IEnumerable<string> users, bool retry)
    {
        var userList = users.Distinct().ToList();
        var missing = userList.Where(u => !_devices.ContainsKey(u)).ToList();
        if (missing.Count > 0)
        {
            var query = new JsonObject();
            foreach (var user in missing)
                query[user] = new JsonArray();
            var response = await RequestAsync("Querying device keys", "/_matrix/client/v3/keys/query", HttpMethod.Post,
                new JsonObject { ["device_keys"] = query, ["timeout"] = 10000 }, retry).ConfigureAwait(false);
            if (response.TryGetProperty("device_keys", out var deviceKeys) && deviceKeys.ValueKind == JsonValueKind.Object)
            {
                foreach (var user in missing)
                {
                    if (!deviceKeys.TryGetProperty(user, out var userDevices) || userDevices.ValueKind != JsonValueKind.Object)
                        continue; // Unreachable server: query again next time.
                    var identity = CrossSigning.ReadIdentity(response, user);
                    if (identity != null)
                        PinMasterKey(user, identity.MasterKey);
                    _identities[user] = identity;
                    var devices = new Dictionary<string, DeviceKeys>();
                    foreach (var property in userDevices.EnumerateObject())
                    {
                        if (ParseDeviceKeys(property.Value, user, property.Name) is not { } device)
                        {
                            Logger.LogWarning("Ignoring device {DeviceId} of {UserId}: invalid or unsigned device keys.", property.Name, user);
                            continue;
                        }
                        // Device keys never change. A different key for a known device is suspicious.
                        if (_pinnedSigningKeys.TryGetValue(device.Id, out var pinned) && pinned != device.Ed25519)
                        {
                            Logger.LogWarning("Ignoring device {DeviceId} of {UserId}: its signing key changed.", device.DeviceId, user);
                            continue;
                        }
                        _pinnedSigningKeys[device.Id] = device.Ed25519;
                        devices[device.DeviceId] = device with
                        {
                            IsCrossSigned = CrossSigning.IsDeviceCrossSigned(property.Value, user, device.DeviceId, identity)
                        };
                    }
                    _devices[user] = devices;
                }
            }
        }

        return userList.SelectMany(u => _devices.GetValueOrDefault(u)?.Values ?? Enumerable.Empty<DeviceKeys>())
            .Where(d => !(d.UserId == _userId && d.DeviceId == _deviceId))
            .ToList();
    }

    private static DeviceKeys? ParseDeviceKeys(JsonElement value, string userId, string? deviceId)
    {
        if (value.ValueKind != JsonValueKind.Object || GetString(value, "user_id") != userId ||
            GetString(value, "device_id") is not { } actualDeviceId || (deviceId != null && actualDeviceId != deviceId) ||
            !value.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Object ||
            GetString(keys, $"ed25519:{actualDeviceId}") is not { } ed25519 ||
            GetString(keys, $"curve25519:{actualDeviceId}") is not { } curve25519)
            return null;
        try
        {
            if (CryptoPrimitives.FromBase64(curve25519).Length != 32 ||
                !CanonicalJson.Verify(value, userId, $"ed25519:{actualDeviceId}", CryptoPrimitives.FromBase64(ed25519)))
                return null;
        }
        catch (FormatException)
        {
            return null;
        }
        var displayName = value.TryGetProperty("unsigned", out var unsignedData) ? GetString(unsignedData, "device_display_name") : null;
        return new DeviceKeys(userId, actualDeviceId, curve25519, ed25519, DisplayName: displayName);
    }

    private Task<JsonElement> RequestAsync(string operation, string path, HttpMethod method, JsonNode? body, bool retry)
    {
        Task<JsonElement> Send() => HttpClientHelper.SendAsync<JsonElement>(_http, path, method,
            body == null ? null : JsonContent.Create(body));
        return retry ? MatrixRetry.ExecuteAsync(_http, operation, Send) : Send();
    }

    private string DescribeUnverifiedState() => State switch
    {
        EncryptionState.AccountNotSetUp => ". The account has no encryption keys; MatrixClient.SetUpEncryptionAsync creates them",
        EncryptionState.DeviceNotVerified => ". This device is not verified; MatrixClient.RequestDeviceVerificationAsync or VerifyWithRecoveryKeyAsync verify it",
        _ => ""
    };

    private static string DescribeWithheldCode(string code) => code switch
    {
        UnverifiedCode => "m.unverified: the sender only shares keys with devices that their owner cross-signed",
        _ => code
    };

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
