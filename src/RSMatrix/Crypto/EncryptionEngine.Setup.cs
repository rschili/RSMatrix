using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Crypto;

/// <summary>
/// The account's own keys: publishing this device's keys, setting up and resetting encryption, the recovery key, and
/// signing this device.
/// </summary>
internal sealed partial class EncryptionEngine
{
    private async Task EnsureDeviceKeysPublishedAsync(CancellationToken cancellationToken = default)
    {
        if (!DeviceKeysPublished)
            await PublishDeviceKeysAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks that the server's copy of our device keys matches the store, and uploads them if it has none.</summary>
    private async Task PublishDeviceKeysAsync(CancellationToken cancellationToken = default)
    {
        var query = new JsonObject { ["device_keys"] = new JsonObject { [_userId] = new JsonArray(_deviceId) } };
        var response = await RequestAsync("Querying own device keys", "/_matrix/client/v3/keys/query", HttpMethod.Post, query, retry: true, cancellationToken).ConfigureAwait(false);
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
        await UploadKeysAsync(includeDeviceKeys: true, cancellationToken).ConfigureAwait(false);
        _store.Data.DeviceKeysUploaded = true;
        _store.Save();
        Logger.LogInformation("Published encryption keys for device {DeviceId}.", _deviceId);
    }

    private volatile bool _hasRecoveryKey;

    public bool HasRecoveryKey => _hasRecoveryKey;

    private static readonly string[] AllSecretNames = [.. CrossSigning.SecretNames, KeyBackup.SecretName];

    private sealed record OwnKeys(UserIdentity? Identity, JsonElement? OwnDevice);

    /// <summary>Reads the account's keys from the server and whether they verify this device, and updates <see cref="State"/>.</summary>
    private async Task<OwnKeys> ReadOwnKeysAsync(CancellationToken cancellationToken = default)
    {
        var wasOperational = _crossSignedDeviceKeys != null;
        var (identity, ownDevice, hasInvalidIdentity) = await QueryOwnIdentityAsync(cancellationToken).ConfigureAwait(false);
        _accountHasIdentity = identity != null || hasInvalidIdentity;
        _crossSignedDeviceKeys = null;
        _ownUserSigningKey = null;
        if (hasInvalidIdentity)
        {
            _ownIdentityChanged = _store.Data.VerifiedMasterKey != null;
            _hasRecoveryKey = false;
            Logger.LogWarning("The account's published master key is invalid, so device {DeviceId} can't be verified. " +
                "MatrixClient.ResetEncryptionAsync replaces it.", _deviceId);
        }
        else if (identity == null)
        {
            _ownIdentityChanged = _store.Data.VerifiedMasterKey != null;
            _hasRecoveryKey = false;
            Logger.LogInformation("The account has no encryption keys, so device {DeviceId} is not verified.", _deviceId);
        }
        else
        {
            // Legacy store migration: stores saved before VerifiedMasterKey existed kept the own master key in PinnedMasterKeys.
            if (_store.Data.VerifiedMasterKey == null && _store.Data.DeviceKeysUploaded &&
                _store.Data.PinnedMasterKeys.TryGetValue(_userId, out var legacyPinned) &&
                legacyPinned == identity.MasterKey &&
                ownDevice is { } legacyPublished && CrossSigning.IsDeviceCrossSigned(legacyPublished, _userId, _deviceId, identity))
                SetVerifiedOwnMasterKey(legacyPinned, identity.UserSigningKey);

            if (_store.Data.VerifiedMasterKey == identity.MasterKey &&
                ownDevice is { } published && CrossSigning.IsDeviceCrossSigned(published, _userId, _deviceId, identity))
            {
                _ownIdentityChanged = false;
                _ownUserSigningKey = identity.UserSigningKey;
                RememberCrossSignedDeviceKeys(published);
                if (!wasOperational && _started)
                    InvalidateTrackedOtherUsers(resetVerified: false);
            }
            else if (_store.Data.VerifiedMasterKey != null && _store.Data.VerifiedMasterKey != identity.MasterKey)
            {
                _ownIdentityChanged = true;
                ForgetDevices(_userId);
                Logger.LogWarning("The account's published master key changed from the one device {DeviceId} verified. " +
                    "Device {DeviceId} is no longer verified.", _deviceId, _deviceId);
            }
            else
            {
                _ownIdentityChanged = false;
                Logger.LogInformation("Device {DeviceId} is not verified with the account's keys.", _deviceId);
            }
            _hasRecoveryKey = await CheckHasRecoveryKeyAsync(cancellationToken).ConfigureAwait(false);
        }
        if (State == EncryptionState.Operational && identity != null)
            ForgetStaleSecrets(identity);
        SyncAllUserEncryptionStates(emitUpdates: _started);
        return new OwnKeys(identity, ownDevice);
    }

    private void SetVerifiedOwnMasterKey(string masterKey, string? userSigningKey = null)
    {
        var masterChanged = _store.Data.VerifiedMasterKey != null && _store.Data.VerifiedMasterKey != masterKey;
        var changed = _store.Data.VerifiedMasterKey != masterKey;
        _store.Data.VerifiedMasterKey = masterKey;
        _ownIdentityChanged = false;
        if (userSigningKey != null)
            _ownUserSigningKey = userSigningKey;
        changed |= _store.Data.PinnedMasterKeys.Remove(_userId);
        if (masterChanged)
        {
            _store.Data.VerifiedUsers.Clear();
            InvalidateTrackedOtherUsers(resetVerified: true);
            changed = true;
        }
        else if (changed)
        {
            InvalidateTrackedOtherUsers(resetVerified: false);
        }
        if (changed)
            _store.Save();
    }

    private void InvalidateTrackedOtherUsers(bool resetVerified)
    {
        var any = false;
        foreach (var (trackedUserId, tracked) in _store.Data.TrackedUsers)
        {
            if (trackedUserId == _userId)
                continue;
            if (resetVerified)
                tracked.IsVerified = false;
            tracked.Outdated = true;
            _devices.Remove(trackedUserId);
            _identities.Remove(trackedUserId);
            any = true;
        }
        if (any)
            _deviceListVersion++;
    }

    private async Task<bool> CheckHasRecoveryKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await GetAccountDataAsync(SecretStorage.DefaultKeyType, cancellationToken).ConfigureAwait(false) is { } defaultKey &&
                   GetString(defaultKey, "key") is { Length: > 0 } keyId &&
                   await GetAccountDataAsync(SecretStorage.KeyType(keyId), cancellationToken).ConfigureAwait(false) is { } description &&
                   GetString(description, "algorithm") == SecretStorage.Algorithm;
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Could not check whether the account has a recovery key.");
            return _hasRecoveryKey;
        }
    }

    /// <summary>Drops the private cross-signing keys that no longer match the published ones, after a reset in another app.</summary>
    private void ForgetStaleSecrets(UserIdentity? identity)
    {
        var stale = CrossSigning.SecretNames.Where(name => _store.Data.Secrets.TryGetValue(name, out var secret) &&
            (identity == null || !CrossSigning.MatchesIdentity(identity, name, secret))).ToList();
        if (stale.Count == 0 && identity != null)
            return;
        if ((stale.Count > 0 || identity == null) && _store.Data.Secrets.ContainsKey(KeyBackup.SecretName))
            stale.Add(KeyBackup.SecretName);
        if (stale.Count == 0)
            return;
        foreach (var name in stale)
            _store.Data.Secrets.Remove(name);
        if (stale.Contains(KeyBackup.SecretName))
        {
            _store.Data.BackupVersion = null;
            _store.Data.BackupRestoredVersion = null;
            ResetBackupState();
        }
        _store.Save();
        Logger.LogInformation("Dropped {Secrets}: they no longer match the account's published keys.", string.Join(", ", stale));
    }

    /// <summary>Keeps the secrets that match the account's published keys, plus a valid backup key, so this device can verify new devices and use the backup.</summary>
    private void KeepSecrets(UserIdentity identity, IReadOnlyDictionary<string, string> secrets)
    {
        var kept = secrets.Where(s =>
            CrossSigning.MatchesIdentity(identity, s.Key, s.Value) ||
            (s.Key == KeyBackup.SecretName && KeyBackup.TryParsePrivateKey(s.Value) != null)).ToList();
        var backupChanged = false;
        foreach (var (name, secret) in kept)
        {
            if (name == KeyBackup.SecretName && _store.Data.Secrets.GetValueOrDefault(name) != secret)
                backupChanged = true;
            _store.Data.Secrets[name] = secret;
        }
        if (backupChanged)
        {
            _store.Data.BackupRestoredVersion = null;
            ResetBackupState();
        }
        if (kept.Count > 0)
            _store.Save();
        var missing = AllSecretNames.Where(name => !_store.Data.Secrets.ContainsKey(name)).ToList();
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

    public async Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken = default)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ownKeys = await ReadOwnKeysAsync(token).ConfigureAwait(false);
            if (ownKeys.Identity == null)
                throw new InvalidOperationException(_accountHasIdentity
                    ? "The account's published encryption keys are invalid. MatrixClient.ResetEncryptionAsync replaces them."
                    : "The account has no encryption keys yet. MatrixClient.SetUpEncryptionAsync creates them.");
            if (_crossSignedDeviceKeys == null)
                await VerifyWithRecoveryKeyAsync(recoveryKey, ownKeys.Identity, ownKeys.OwnDevice, token).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Unlocks the self-signing key from secret storage with the recovery key and signs this device with it.</summary>
    private async Task VerifyWithRecoveryKeyAsync(string encodedRecoveryKey, UserIdentity identity, JsonElement? ownDevice,
        CancellationToken cancellationToken = default)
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
        var stored = await ReadStoredSecretsAsync(cancellationToken).ConfigureAwait(false);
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
        await EnsureDeviceKeysPublishedAsync(cancellationToken).ConfigureAwait(false);
        await SignOwnDeviceAsync(new Ed25519KeyPair(CryptoPrimitives.FromBase64(secrets[selfSigningName])), ownDevice, cancellationToken).ConfigureAwait(false);
        SetVerifiedOwnMasterKey(identity.MasterKey, identity.UserSigningKey);
        ForgetDevices(_userId);
        ForgetStaleSecrets(identity);
        KeepSecrets(identity, secrets);
        SyncAllUserEncryptionStates(emitUpdates: _started);
        await TryRestoreBackupAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a new recovery key and stores the account's cross-signing keys and backup key under it, without
    /// replacing the cross-signing identity or losing message history.
    /// </summary>
    public async Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken = default)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ownKeys = await ReadOwnKeysAsync(token).ConfigureAwait(false);
            if (State != EncryptionState.Operational || ownKeys.Identity is not { } identity)
                throw new InvalidOperationException("This device must be verified before creating a recovery key.");
            if (!CrossSigning.SecretNames.All(name => _store.Data.Secrets.TryGetValue(name, out var s) &&
                    CrossSigning.MatchesIdentity(identity, name, s)))
                throw new InvalidOperationException("This device doesn't hold the account's signing keys. Sign in again to create a new recovery key.");

            var master = new Ed25519KeyPair(CryptoPrimitives.FromBase64(_store.Data.Secrets[CrossSigning.SecretName(CrossSigning.Master)]));
            var backupKey = KeyBackup.TryParsePrivateKey(_store.Data.Secrets.GetValueOrDefault(KeyBackup.SecretName));
            if (backupKey == null || await ResolveActiveBackupAsync(backupKey, token).ConfigureAwait(false) == null)
                backupKey = await CreateBackupAsync(master, token, notify: true).ConfigureAwait(false);

            var recoveryKey = RandomNumberGenerator.GetBytes(32);
            await StoreSecretsAsync(recoveryKey, new Dictionary<string, string>
            {
                [CrossSigning.SecretName(CrossSigning.Master)] = _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.Master)],
                [CrossSigning.SecretName(CrossSigning.SelfSigning)] = _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.SelfSigning)],
                [CrossSigning.SecretName(CrossSigning.UserSigning)] = _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.UserSigning)],
                [KeyBackup.SecretName] = CryptoPrimitives.ToBase64(backupKey.PrivateKey)
            }, token).ConfigureAwait(false);
            _hasRecoveryKey = true;

            await TryUploadPendingBackupKeysAsync(token).ConfigureAwait(false);
            return SecretStorage.EncodeRecoveryKey(recoveryKey);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Creates the account's first keys and a recovery key, and signs this device. Returns the recovery key.</summary>
    public async Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken = default)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var (identity, ownDevice, hasInvalidIdentity) = await QueryOwnIdentityAsync(token).ConfigureAwait(false);
            if (identity != null || hasInvalidIdentity)
            {
                _accountHasIdentity = true;
                throw new InvalidOperationException("The account already has encryption keys. MatrixClient.ResetEncryptionAsync replaces them.");
            }
            return await CreateIdentityAsync(ownDevice, password: null, token).ConfigureAwait(false);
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
    public async Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken = default)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var (_, ownDevice, _) = await QueryOwnIdentityAsync(token).ConfigureAwait(false);
            var recoveryKey = await CreateIdentityAsync(ownDevice, password, token).ConfigureAwait(false);
            ForgetDevices(_userId);
            return recoveryKey;
        }
        finally
        {
            _lock.Release();
        }
    }

    private const string DeviceSigningUploadPath = "/_matrix/client/v3/keys/device_signing/upload";
    private static readonly TimeSpan OAuthUiaPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OAuthUiaPollTimeout = TimeSpan.FromMinutes(5);
    private const int OAuthUiaMaxPollAttempts = 150;

    /// <summary>
    /// Starts replacing the account's signing keys and recovery key on a server that confirms this in the browser
    /// (<c>m.oauth</c>). When the server accepts the keys right away, the reset is finished before this returns.
    /// </summary>
    public async Task<EncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken = default)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;

        JsonElement? ownDevice;
        Ed25519KeyPair master;
        Ed25519KeyPair selfSigning;
        Ed25519KeyPair userSigning;
        JsonObject body;
        Uri approvalUrl;
        string session;

        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            (_, ownDevice, _) = await QueryOwnIdentityAsync(token).ConfigureAwait(false);
            await EnsureDeviceKeysPublishedAsync(token).ConfigureAwait(false);

            master = Ed25519KeyPair.Generate();
            selfSigning = Ed25519KeyPair.Generate();
            userSigning = Ed25519KeyPair.Generate();
            body = CreateCrossSigningUploadBody(master, selfSigning, userSigning);

            try
            {
                await RequestAsync("Uploading cross-signing keys", DeviceSigningUploadPath, HttpMethod.Post, body, retry: true,
                    token, isExpectedError: static ex => ex.StatusCode == HttpStatusCode.Unauthorized).ConfigureAwait(false);
                // Accepted without confirmation, so finish now: dropping the handle must not leave keys nobody holds.
                var recoveryKey = await CommitIdentityAsync(master, selfSigning, userSigning, ownDevice, token).ConfigureAwait(false);
                ForgetDevices(_userId);
                return new EncryptionReset(approvalUrl: null, _ => Task.FromResult(recoveryKey));
            }
            catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized &&
                UserInteractiveAuth.TryParseOAuthChallenge(ex.ResponseBody, _http.BaseUri,
                    out var parsedUrl, out var parsedSession, out var supportsPassword, out var flowsJson))
            {
                if (parsedUrl == null)
                {
                    if (supportsPassword)
                        throw new InvalidOperationException(
                            "The server requires password authentication to reset encryption keys. Use MatrixClient.ResetEncryptionAsync(password) instead.", ex);
                    throw new InvalidOperationException(
                        $"The server wants a confirmation RSMatrix doesn't support to change the account's signing keys. Its options: {flowsJson}.", ex);
                }
                if (string.IsNullOrEmpty(parsedSession))
                    throw new InvalidOperationException("The server returned an m.oauth challenge without a UIA session ID.", ex);
                approvalUrl = parsedUrl;
                session = parsedSession;
            }
        }
        finally
        {
            _lock.Release();
        }

        return new EncryptionReset(approvalUrl, ct => CompleteOAuthEncryptionResetAsync(
            master, selfSigning, userSigning, body, ownDevice, session, ct));
    }

    private async Task<string> CompleteOAuthEncryptionResetAsync(Ed25519KeyPair master, Ed25519KeyPair selfSigning,
        Ed25519KeyPair userSigning, JsonObject body, JsonElement? ownDevice, string session, CancellationToken cancellationToken)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;

        body["auth"] = new JsonObject { ["session"] = session };
        var startedAt = Stopwatch.GetTimestamp();
        var attempts = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (attempts >= OAuthUiaMaxPollAttempts || Stopwatch.GetElapsedTime(startedAt) >= OAuthUiaPollTimeout)
                throw new TimeoutException("The encryption reset was not approved in time.");

            await _http.RetryDelayAsync(OAuthUiaPollInterval, token).ConfigureAwait(false);
            attempts++;

            try
            {
                await RequestAsync("Polling cross-signing key upload", DeviceSigningUploadPath, HttpMethod.Post, body, retry: true,
                    token, isExpectedError: static ex => ex.StatusCode == HttpStatusCode.Unauthorized).ConfigureAwait(false);
                break;
            }
            catch (MatrixResponseException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized &&
                UserInteractiveAuth.TryParseUiaChallenge(ex.ResponseBody, out _, out _))
            {
                // Still waiting for the user to approve in the account management web UI.
                continue;
            }
        }

        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var recoveryKey = await CommitIdentityAsync(master, selfSigning, userSigning, ownDevice, token).ConfigureAwait(false);
            ForgetDevices(_userId);
            return recoveryKey;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The IDs of the account's devices that the self-signing key signed, this one included once verified.</summary>
    public async Task<IReadOnlySet<string>> GetVerifiedOwnDeviceIdsAsync(CancellationToken cancellationToken = default)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var verified = (await GetDevicesAsync([_userId], retry: true, token).ConfigureAwait(false))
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

    private async Task<(UserIdentity? Identity, JsonElement? OwnDevice, bool HasInvalidIdentity)> QueryOwnIdentityAsync(
        CancellationToken cancellationToken = default)
    {
        var query = new JsonObject { ["device_keys"] = new JsonObject { [_userId] = new JsonArray(_deviceId) } };
        var response = await RequestAsync("Querying own cross-signing keys", "/_matrix/client/v3/keys/query", HttpMethod.Post, query, retry: true, cancellationToken).ConfigureAwait(false);
        JsonElement? ownDevice = response.TryGetProperty("device_keys", out var users) && users.TryGetProperty(_userId, out var devices) &&
            devices.TryGetProperty(_deviceId, out var device) ? device : null;
        var identity = CrossSigning.ReadIdentity(response, _userId);
        var hasMasterKey = response.TryGetProperty("master_keys", out var masterKeys) && masterKeys.ValueKind == JsonValueKind.Object &&
            masterKeys.TryGetProperty(_userId, out _);
        return (identity, ownDevice, identity == null && hasMasterKey);
    }

    private JsonObject CreateCrossSigningUploadBody(Ed25519KeyPair master, Ed25519KeyPair selfSigning, Ed25519KeyPair userSigning) => new()
    {
        ["master_key"] = CrossSigning.CreateKey(_userId, CrossSigning.Master, master, null),
        ["self_signing_key"] = CrossSigning.CreateKey(_userId, CrossSigning.SelfSigning, selfSigning, master),
        ["user_signing_key"] = CrossSigning.CreateKey(_userId, CrossSigning.UserSigning, userSigning, master)
    };

    /// <summary>
    /// Creates new signing keys and a new recovery key, publishes the keys, stores the private keys in secret storage
    /// under the recovery key and signs this device. Returns the encoded recovery key.
    /// Secret storage changes only after the server accepted the keys, so a refused password leaves the account as it was.
    /// </summary>
    private async Task<string> CreateIdentityAsync(JsonElement? ownDevice, string? password, CancellationToken cancellationToken = default)
    {
        // First, so a device whose keys the server refuses doesn't leave the account with keys nobody got the recovery key for.
        await EnsureDeviceKeysPublishedAsync(cancellationToken).ConfigureAwait(false);

        var master = Ed25519KeyPair.Generate();
        var selfSigning = Ed25519KeyPair.Generate();
        var userSigning = Ed25519KeyPair.Generate();
        var body = CreateCrossSigningUploadBody(master, selfSigning, userSigning);
        await UploadCrossSigningKeysAsync(body, password, cancellationToken).ConfigureAwait(false);
        return await CommitIdentityAsync(master, selfSigning, userSigning, ownDevice, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CommitIdentityAsync(Ed25519KeyPair master, Ed25519KeyPair selfSigning,
        Ed25519KeyPair userSigning, JsonElement? ownDevice, CancellationToken cancellationToken)
    {
        var recoveryKey = RandomNumberGenerator.GetBytes(32);
        _accountHasIdentity = true;
        _ownIdentityChanged = false;
        _ownUserSigningKey = CryptoPrimitives.ToBase64(userSigning.PublicKey);
        _store.Data.Secrets.Clear();
        _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.Master)] = CryptoPrimitives.ToBase64(master.Seed);
        _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.SelfSigning)] = CryptoPrimitives.ToBase64(selfSigning.Seed);
        _store.Data.Secrets[CrossSigning.SecretName(CrossSigning.UserSigning)] = CryptoPrimitives.ToBase64(userSigning.Seed);
        _store.Data.VerifiedMasterKey = CryptoPrimitives.ToBase64(master.PublicKey);
        _store.Data.PinnedMasterKeys.Remove(_userId);
        _store.Data.VerifiedUsers.Clear();
        InvalidateTrackedOtherUsers(resetVerified: true);
        _store.Save();
        Logger.LogInformation("Created new cross-signing keys for {UserId}.", _userId);

        var backupKey = await CreateBackupAsync(master, cancellationToken).ConfigureAwait(false);

        await StoreSecretsAsync(recoveryKey, new Dictionary<string, string>
        {
            [CrossSigning.SecretName(CrossSigning.Master)] = CryptoPrimitives.ToBase64(master.Seed),
            [CrossSigning.SecretName(CrossSigning.SelfSigning)] = CryptoPrimitives.ToBase64(selfSigning.Seed),
            [CrossSigning.SecretName(CrossSigning.UserSigning)] = CryptoPrimitives.ToBase64(userSigning.Seed),
            [KeyBackup.SecretName] = CryptoPrimitives.ToBase64(backupKey.PrivateKey)
        }, cancellationToken).ConfigureAwait(false);
        _hasRecoveryKey = true;

        await SignOwnDeviceAsync(selfSigning, ownDevice, cancellationToken).ConfigureAwait(false);
        SyncAllUserEncryptionStates(emitUpdates: _started);
        await TryUploadPendingBackupKeysAsync(cancellationToken).ConfigureAwait(false);
        return SecretStorage.EncodeRecoveryKey(recoveryKey);
    }

    private async Task StoreSecretsAsync(byte[] recoveryKey, IReadOnlyDictionary<string, string> secrets,
        CancellationToken cancellationToken)
    {
        var keyId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await PutAccountDataAsync(SecretStorage.KeyType(keyId), SecretStorage.CreateKeyDescription(recoveryKey), cancellationToken).ConfigureAwait(false);
        foreach (var (name, value) in secrets)
        {
            var encrypted = SecretStorage.Encrypt(recoveryKey, name, value);
            await PutAccountDataAsync(name, new JsonObject { ["encrypted"] = new JsonObject { [keyId] = encrypted } }, cancellationToken).ConfigureAwait(false);
        }
        // Write default_key last so an interrupted upload doesn't point other devices at missing secrets.
        await PutAccountDataAsync(SecretStorage.DefaultKeyType, new JsonObject { ["key"] = keyId }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Since v1.11 servers accept the first upload without authentication. Replacing existing keys needs the password,
    /// through user-interactive authentication.
    /// </summary>
    private async Task UploadCrossSigningKeysAsync(JsonObject body, string? password, CancellationToken cancellationToken = default)
    {
        const string path = "/_matrix/client/v3/keys/device_signing/upload";
        if (password != null)
        {
            await UserInteractiveAuth.SendWithPasswordAsync(auth =>
            {
                if (auth != null)
                    body["auth"] = auth;
                return RequestAsync("Uploading cross-signing keys", path, HttpMethod.Post, body, retry: true, cancellationToken);
            }, _userId, password, "change the account's signing keys").ConfigureAwait(false);
            return;
        }
        try
        {
            await RequestAsync("Uploading cross-signing keys", path, HttpMethod.Post, body, retry: true, cancellationToken).ConfigureAwait(false);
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
    private async Task<StoredSecrets?> ReadStoredSecretsAsync(CancellationToken cancellationToken = default)
    {
        if (await GetAccountDataAsync(SecretStorage.DefaultKeyType, cancellationToken).ConfigureAwait(false) is not { } defaultKey ||
            GetString(defaultKey, "key") is not { } keyId ||
            await GetAccountDataAsync(SecretStorage.KeyType(keyId), cancellationToken).ConfigureAwait(false) is not { } description)
            return null;
        var secrets = new Dictionary<string, JsonElement>();
        foreach (var name in AllSecretNames)
        {
            if (await GetAccountDataAsync(name, cancellationToken).ConfigureAwait(false) is { } secret &&
                secret.TryGetProperty("encrypted", out var encrypted) && encrypted.ValueKind == JsonValueKind.Object &&
                encrypted.TryGetProperty(keyId, out var encryptedSecret))
                secrets[name] = encryptedSecret;
        }
        return new StoredSecrets(description, secrets);
    }

    private async Task SignOwnDeviceAsync(Ed25519KeyPair selfSigningKey, JsonElement? ownDevice, CancellationToken cancellationToken = default)
    {
        // The signed object must match the published device keys, so sign the server's copy.
        var deviceKeys = ownDevice is { } published ? JsonNode.Parse(published.GetRawText())!.AsObject() : CreateDeviceKeys();
        _crossSignedDeviceKeys = await UploadDeviceSignatureAsync(selfSigningKey, _deviceId, deviceKeys, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Cross-signed device {DeviceId}.", _deviceId);
    }

    /// <summary>Signs one of the account's devices with the self-signing key. Returns the signed device keys.</summary>
    private async Task<JsonObject> UploadDeviceSignatureAsync(Ed25519KeyPair selfSigningKey, string deviceId, JsonObject deviceKeys,
        CancellationToken cancellationToken = default)
    {
        deviceKeys.Remove("unsigned");
        CanonicalJson.Sign(deviceKeys, _userId, $"ed25519:{CryptoPrimitives.ToBase64(selfSigningKey.PublicKey)}", data => selfSigningKey.Sign(data));
        var response = await RequestAsync("Uploading a device's cross-signing signature", "/_matrix/client/v3/keys/signatures/upload",
            HttpMethod.Post, new JsonObject { [_userId] = new JsonObject { [deviceId] = deviceKeys } }, retry: true, cancellationToken).ConfigureAwait(false);
        if (response.TryGetProperty("failures", out var failures) && failures.ValueKind == JsonValueKind.Object && failures.EnumerateObject().Any())
            throw new InvalidOperationException($"The server rejected the signature for device {deviceId}: {failures.GetRawText()}");
        return deviceKeys;
    }

    private void RememberCrossSignedDeviceKeys(JsonElement published)
    {
        _crossSignedDeviceKeys = JsonNode.Parse(published.GetRawText())!.AsObject();
        _crossSignedDeviceKeys.Remove("unsigned");
    }

    private async Task<JsonElement?> GetAccountDataAsync(string type, CancellationToken cancellationToken = default)
    {
        try
        {
            return await RequestAsync($"Reading account data {type}", AccountDataPath(type), HttpMethod.Get, null, retry: true, cancellationToken).ConfigureAwait(false);
        }
        catch (MatrixResponseException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    private Task PutAccountDataAsync(string type, JsonObject content, CancellationToken cancellationToken = default)
        => RequestAsync($"Writing account data {type}", AccountDataPath(type), HttpMethod.Put, content, retry: true, cancellationToken);

    private string AccountDataPath(string type)
        => $"/_matrix/client/v3/user/{Uri.EscapeDataString(_userId)}/account_data/{Uri.EscapeDataString(type)}";
}
