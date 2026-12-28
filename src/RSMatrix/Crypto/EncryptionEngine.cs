using System.Collections.Concurrent;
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
/// Shares room keys with cross-signed devices. Keys available only through backup allow reading history
/// without confirming the sending device.
/// </remarks>
internal sealed partial class EncryptionEngine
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
    private static readonly TimeSpan UnwedgeCooldown = TimeSpan.FromHours(1);

    private readonly EncryptionStore _store;
    private readonly MatrixClient _client;
    private readonly HttpClientParameters _http;
    private readonly string _userId;
    private readonly string _deviceId;
    private readonly string? _resumeSyncToken;
    internal ILogger Logger => _http.Logger;
    internal string UserId => _userId;
    internal string DeviceId => _deviceId;
    internal bool IsShuttingDown => _http.CancellationToken.IsCancellationRequested;
    internal Func<DateTimeOffset> GetNow { get; set; } = () => DateTimeOffset.UtcNow;

    // Olm sessions, the account, device lists and outbound sessions change under this lock.
    // Decryption of room events only reads inbound sessions and does not need it.
    // Intentionally not disposed on shutdown: concurrent callers unwinding during DisposeAsync still release it,
    // and SemaphoreSlim allocates no OS wait handle unless AvailableWaitHandle is accessed.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, Dictionary<string, DeviceKeys>> _devices = [];
    private readonly Dictionary<string, UserIdentity?> _identities = [];
    private readonly Dictionary<string, string> _pinnedSigningKeys = [];
    private readonly Dictionary<(string Sender, string SenderKey), DateTimeOffset> _lastUnwedgedAt = [];
    private readonly ConcurrentDictionary<string, OutboundGroupSession> _outboundSessions = new();
    private readonly ConcurrentDictionary<string, List<string>> _roomMembers = new();
    private int _membershipVersion;
    private int _deviceListVersion;
    private bool _checkedOfflineDeviceChanges;
    internal const int MaxDecryptedEventIds = 10_000;
    private readonly Lock _decryptedEventIdsLock = new();
    private readonly OrderedDictionary<(string SessionId, uint Index), string> _decryptedEventIds = new();
    /// <summary>Session ID to the code another device gave for not sharing its key with us.</summary>
    private readonly ConcurrentDictionary<string, string> _withheldSessions = new();
    /// <summary>Our published device keys including the cross-signature, once the device is cross-signed.</summary>
    private JsonObject? _crossSignedDeviceKeys;
    private bool _accountHasIdentity;
    private bool _ownIdentityChanged;
    private string? _ownUserSigningKey;
    private bool _started;

    private EncryptionEngine(EncryptionStore store, MatrixClient client, string? lastSyncToken)
    {
        _store = store;
        _client = client;
        _http = client.HttpClientParameters;
        _userId = store.Data.UserId;
        _deviceId = store.Data.DeviceId;
        _resumeSyncToken = lastSyncToken;
        if (store.Data.VerifiedMasterKey == null &&
            store.Data.Secrets.TryGetValue(CrossSigning.SecretName(CrossSigning.Master), out var masterSeed))
        {
            try
            {
                var seed = CryptoPrimitives.FromBase64(masterSeed);
                if (seed.Length == 32)
                {
                    store.Data.VerifiedMasterKey = CryptoPrimitives.ToBase64(new Ed25519KeyPair(seed).PublicKey);
                    store.Data.PinnedMasterKeys.Remove(_userId);
                }
            }
            catch (FormatException)
            {
            }
        }
        foreach (var (key, value) in store.Data.PinnedSigningKeys)
            _pinnedSigningKeys[key] = value;
        foreach (var (userId, tracked) in store.Data.TrackedUsers)
        {
            if (tracked.Outdated)
                continue;
            if (userId == _userId && (store.Data.VerifiedMasterKey == null || tracked.Identity?.MasterKey != store.Data.VerifiedMasterKey))
                continue;
            _identities[userId] = tracked.Identity;
            _devices[userId] = tracked.Devices.ToDictionary(
                d => d.DeviceId,
                d => new DeviceKeys(userId, d.DeviceId, d.Curve25519, d.Ed25519, d.IsCrossSigned, d.DisplayName));
        }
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
    public static async Task<EncryptionEngine> StartAsync(EncryptionStore store, MatrixClient client, string? recoveryKey,
        string? lastSyncToken = null)
    {
        var engine = new EncryptionEngine(store, client, lastSyncToken);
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
        if (engine.State == EncryptionState.Operational)
            await engine.TryRestoreBackupAsync().ConfigureAwait(false);
        engine.SyncAllUserEncryptionStates(emitUpdates: false);
        engine._started = true;
        return engine;
    }

    public EncryptionState State => _crossSignedDeviceKeys != null ? EncryptionState.Operational
        : _ownIdentityChanged ? EncryptionState.IdentityChanged
        : _accountHasIdentity ? EncryptionState.DeviceNotVerified
        : EncryptionState.AccountNotSetUp;

    /// <summary>
    /// Whether the server has our device keys. Until then, other clients don't see this device as one that takes part
    /// in encryption. Only the calls that set up or verify encryption publish them.
    /// </summary>
    private bool DeviceKeysPublished => _store.Data.DeviceKeysUploaded;

    internal async Task AcceptUserEncryptionChangeAsync(User user, CancellationToken cancellationToken = default)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        await _lock.WaitAsync(linked?.Token ?? _http.CancellationToken).ConfigureAwait(false);
        try
        {
            var userId = user.UserId.Full;
            if (userId == _userId)
                return;
            var tracked = _store.Data.TrackedUsers.GetValueOrDefault(userId);
            var changed = false;

            var currentMaster = tracked?.Identity?.MasterKey;
            if (currentMaster != null)
            {
                if (_store.Data.PinnedMasterKeys.GetValueOrDefault(userId) != currentMaster)
                {
                    _store.Data.PinnedMasterKeys[userId] = currentMaster;
                    changed = true;
                }
            }
            else if (_store.Data.PinnedMasterKeys.Remove(userId))
            {
                changed = true;
            }

            if (tracked?.IsVerified != true && _store.Data.VerifiedUsers.Remove(userId))
                changed = true;

            if (changed)
            {
                if (tracked != null)
                    tracked.Outdated = true;
                _devices.Remove(userId);
                _identities.Remove(userId);
                _deviceListVersion++;
                _store.Save();
            }

            SyncUserEncryptionState(userId, emitUpdate: _started);
        }
        finally
        {
            _lock.Release();
        }
    }

    private bool HasUnacceptedVerifiedIdentityChange(string userId)
        => HasUnacceptedVerifiedIdentityChange(userId, _store.Data.TrackedUsers.GetValueOrDefault(userId)?.Identity?.MasterKey);

    private bool HasUnacceptedVerifiedIdentityChange(string userId, string? currentMasterKey)
        => userId != _userId &&
           _store.Data.VerifiedUsers.Contains(userId) &&
           _store.Data.PinnedMasterKeys.TryGetValue(userId, out var pinned) &&
           pinned != currentMasterKey;

    private void SyncAllUserEncryptionStates(bool emitUpdates)
    {
        var userIds = new HashSet<string>(StringComparer.Ordinal) { _userId };
        foreach (var userId in _store.Data.TrackedUsers.Keys)
            userIds.Add(userId);
        foreach (var userId in _store.Data.PinnedMasterKeys.Keys)
            userIds.Add(userId);
        foreach (var userId in userIds)
            SyncUserEncryptionState(userId, emitUpdates);
    }

    private void SyncUserEncryptionState(string userId, bool emitUpdate)
    {
        if (!Models.UserId.TryParse(userId, out var parsed) || parsed == null)
            return;
        var (isVerified, notice) = ComputeUserEncryptionState(userId);
        var user = _client.GetKnownUser(parsed) ?? (isVerified || notice != null ? _client.GetOrAddUser(parsed) : null);
        if (user == null)
            return;
        if (user.IsVerified == isVerified && user.EncryptionNotice == notice)
            return;
        user.IsVerified = isVerified;
        user.EncryptionNotice = notice;
        if (emitUpdate)
            _client.ReportUserEncryptionChanged(user);
    }

    private (bool IsVerified, UserEncryptionNotice? Notice) ComputeUserEncryptionState(string userId)
    {
        var tracked = _store.Data.TrackedUsers.GetValueOrDefault(userId);
        if (userId == _userId)
            return (State == EncryptionState.Operational, null);

        if (tracked == null)
            return (false, null);

        var currentMasterKey = tracked.Identity?.MasterKey;
        var isVerified = tracked.IsVerified && State == EncryptionState.Operational;
        UserEncryptionNotice? notice = null;

        if (_store.Data.PinnedMasterKeys.TryGetValue(userId, out var pinned) && pinned != currentMasterKey)
        {
            if (_store.Data.VerifiedUsers.Contains(userId))
            {
                notice = new UserEncryptionNotice(
                    UserEncryptionNoticeKind.VerifiedIdentityChanged,
                    currentMasterKey == null
                        ? "This previously verified user's encryption identity was removed."
                        : "This previously verified user's encryption keys changed. Accept their new keys to continue as unverified, then verify them again when ready.");
            }
            else
            {
                notice = new UserEncryptionNotice(
                    UserEncryptionNoticeKind.IdentityChanged,
                    currentMasterKey == null
                        ? "This user's encryption identity was removed."
                        : "This user's encryption keys changed. Usually this happens when someone resets encryption, though a server could also swap keys.");
            }
        }

        return (isVerified, notice);
    }

    /// <summary>Whether the room was encrypted at any time, also before the last restart.</summary>
    public bool WasEncrypted(MatrixId roomId) => _store.Data.EncryptedRooms.Contains(roomId.Full);

    /// <summary>Stores which rooms are encrypted, so the server can't make us send plaintext to them after a restart.</summary>
    public async Task RememberEncryptedRoomsAsync(IEnumerable<Room> rooms)
    {
        var updated = _store.Data.EncryptedRooms.Union(rooms.Where(room => room.IsEncrypted).Select(room => room.RoomId.Full));
        if (updated.Count == _store.Data.EncryptedRooms.Count)
            return;
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            _store.Data.EncryptedRooms = updated;
            _store.Save();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Processes the encryption parts of a sync response. Runs before room events are handled.</summary>
    public async Task HandleSyncAsync(SyncResponse response)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var changed = false;
            var ownKeysChanged = false;
            var changedOtherUsers = new HashSet<string>(StringComparer.Ordinal);
            if (!_checkedOfflineDeviceChanges)
            {
                _checkedOfflineDeviceChanges = true;
                var (offlineChanged, offlineOwnChanged, offlineUsers) = await CheckOfflineDeviceChangesAsync(response.NextBatch).ConfigureAwait(false);
                changed |= offlineChanged;
                ownKeysChanged |= offlineOwnChanged;
                foreach (var u in offlineUsers)
                    changedOtherUsers.Add(u);
            }

            foreach (var user in response.DeviceLists?.Changed ?? [])
            {
                changed |= MarkUserOutdated(user);
                if (user != _userId)
                    changedOtherUsers.Add(user);
            }
            foreach (var user in response.DeviceLists?.Left ?? [])
            {
                changed |= UntrackUser(user);
                changedOtherUsers.Remove(user);
            }
            var ownDevicesChanged = ownKeysChanged || response.DeviceLists?.Changed?.Contains(_userId) == true;
            if (ownDevicesChanged)
                await RecheckOwnKeysAsync().ConfigureAwait(false);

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
                    if (ex is JsonException)
                        _client.ReportMalformedEvent("Could not read the to-device event content.", IssueDetails.FromEvent(ev), exception: ex);
                    else
                        Logger.LogWarning(ex, "Could not handle the to-device event {Type} from {Sender}.", ev.Type, ev.Sender);
                }
            }
            if (changedOtherUsers.Count > 0 && State == EncryptionState.Operational)
            {
                try
                {
                    await GetDevicesAsync(changedOtherUsers, retry: false).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
                {
                    Logger.LogWarning(ex, "Could not query updated device keys after device list changes.");
                }
            }
            var recheckUsers = ownDevicesChanged ? [.. changedOtherUsers, _userId] : changedOtherUsers.ToList();
            if (recheckUsers.Count > 0)
                changed |= await RecheckUntrustedSessionsAsync(recheckUsers).ConfigureAwait(false);
            changed |= await ReplenishKeysAsync(response.DeviceOneTimeKeysCount, response.DeviceUnusedFallbackKeyTypes).ConfigureAwait(false);
            if (changed)
            {
                _store.Data.LastSyncToken = null;
                _store.Save();
            }
            if (State == EncryptionState.Operational)
            {
                if (_store.Data.BackupRestoredVersion == null)
                    await TryRestoreBackupAsync(notify: true).ConfigureAwait(false);
                await TryUploadPendingBackupKeysAsync(notify: true).ConfigureAwait(false);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// On the first sync of a resumed session, asks <c>/keys/changes</c> which tracked users updated or left while we
    /// were offline. Falls back to marking all tracked users outdated if the query fails.
    /// </summary>
    private async Task<(bool StoreChanged, bool OwnKeysChanged, List<string> ChangedOtherUsers)> CheckOfflineDeviceChangesAsync(string? toToken)
    {
        var fromToken = _resumeSyncToken ?? _store.Data.LastSyncToken;
        if (string.IsNullOrEmpty(fromToken) || string.IsNullOrEmpty(toToken) || fromToken == toToken || _store.Data.TrackedUsers.Count == 0)
            return (false, false, []);

        try
        {
            var path = $"/_matrix/client/v3/keys/changes?from={Uri.EscapeDataString(fromToken)}&to={Uri.EscapeDataString(toToken)}";
            var response = await RequestAsync("Checking offline device list changes", path, HttpMethod.Get, null, retry: false).ConfigureAwait(false);
            var changed = false;
            var ownChanged = false;
            var changedOther = new List<string>();
            if (response.TryGetProperty("changed", out var changedUsers) && changedUsers.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in changedUsers.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } userId)
                        continue;
                    if (userId == _userId)
                        ownChanged = true;
                    else
                        changedOther.Add(userId);
                    changed |= MarkUserOutdated(userId);
                }
            }
            if (response.TryGetProperty("left", out var leftUsers) && leftUsers.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in leftUsers.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } userId)
                    {
                        changedOther.Remove(userId);
                        changed |= UntrackUser(userId);
                    }
                }
            }
            return (changed, ownChanged, changedOther);
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Could not fetch offline device changes via /keys/changes; marking tracked users outdated.");
            var any = false;
            foreach (var userId in _store.Data.TrackedUsers.Keys.ToList())
                any |= MarkUserOutdated(userId);
            return (any, false, []);
        }
    }

    private void ForgetDevices(string userId)
    {
        _deviceListVersion++;
        _devices.Remove(userId);
        _identities.Remove(userId);
        if (_store.Data.TrackedUsers.TryGetValue(userId, out var tracked))
            tracked.Outdated = true;
    }

    private bool MarkUserOutdated(string userId)
    {
        _deviceListVersion++;
        _devices.Remove(userId);
        _identities.Remove(userId);
        if (_store.Data.TrackedUsers.TryGetValue(userId, out var tracked) && !tracked.Outdated)
        {
            tracked.Outdated = true;
            return true;
        }
        return false;
    }

    private bool UntrackUser(string userId)
    {
        _deviceListVersion++;
        _devices.Remove(userId);
        _identities.Remove(userId);
        var removed = _store.Data.TrackedUsers.Remove(userId);
        SyncUserEncryptionState(userId, emitUpdate: _started);
        return removed;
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
            .Where(s => s.SenderCrossSigned != true && s.SenderUserId != null && users.Contains(s.SenderUserId)).ToList();
        if (sessions.Count == 0)
            return false;

        List<DeviceKeys> devices;
        try
        {
            devices = await GetDevicesAsync(sessions.Select(s => s.SenderUserId!), retry: false).ConfigureAwait(false);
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
    private async Task UploadKeysAsync(bool includeDeviceKeys, CancellationToken cancellationToken = default)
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

        await RequestAsync("Uploading encryption keys", "/_matrix/client/v3/keys/upload", HttpMethod.Post, body, retry: true, cancellationToken).ConfigureAwait(false);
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
            return await TryUnwedgeOlmSessionAsync(sender, senderKey).ConfigureAwait(false);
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
            HandleRoomKey(sender, senderKey, device.Ed25519, roomKey, device.IsCrossSigned);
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

    /// <summary>
    /// Creates a fresh Olm session and sends an <c>m.dummy</c> to-device message to recover a wedged Olm session.
    /// Rate-limited to once per hour per sending device as recommended by the spec.
    /// </summary>
    private async Task<bool> TryUnwedgeOlmSessionAsync(string sender, string senderKey)
    {
        if (_crossSignedDeviceKeys == null)
            return false;
        var now = GetNow();
        var key = (sender, senderKey);
        if (_lastUnwedgedAt.TryGetValue(key, out var last) && now - last < UnwedgeCooldown)
            return false;

        try
        {
            var devices = await GetDevicesAsync([sender], retry: false).ConfigureAwait(false);
            var device = devices.FirstOrDefault(d => d.Curve25519 == senderKey);
            if (device == null)
            {
                ForgetDevices(sender);
                devices = await GetDevicesAsync([sender], retry: false).ConfigureAwait(false);
                device = devices.FirstOrDefault(d => d.Curve25519 == senderKey);
            }
            if (device == null)
                return false;

            _lastUnwedgedAt[key] = now;
            var previousCount = _store.Data.OlmSessions.GetValueOrDefault(senderKey)?.Count ?? 0;
            var previousLatest = _store.Data.OlmSessions.GetValueOrDefault(senderKey)?.MaxBy(s => s.LastUsedAt)?.SessionId;
            await CreateOlmSessionsAsync([device]).ConfigureAwait(false);
            var currentSessions = _store.Data.OlmSessions.GetValueOrDefault(senderKey);
            var newLatest = currentSessions?.MaxBy(s => s.LastUsedAt)?.SessionId;
            if (newLatest == null || (newLatest == previousLatest && currentSessions!.Count == previousCount))
                return false;

            if (EncryptToDevice(device, "m.dummy", new JsonObject(), _crossSignedDeviceKeys) is not { } encrypted)
                return false;
            await RequestAsync("Unwedging an Olm session",
                SendToDevicePath("m.room.encrypted"),
                HttpMethod.Put, CreateToDeviceBody([(device, encrypted)]), retry: false).ConfigureAwait(false);
            Logger.LogInformation("Sent m.dummy to {Sender} ({DeviceId}) to recover a wedged Olm session.", sender, device.DeviceId);
            return true;
        }
        catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException)
        {
            Logger.LogWarning(ex, "Could not unwedge the Olm session with {Sender} ({SenderKey}).", sender, senderKey);
            return false;
        }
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

    private void HandleRoomKey(string sender, string senderKey, string senderEd25519Key, JsonElement content, bool senderCrossSigned)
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

        var received = new InboundGroupSession
        {
            RoomId = roomId,
            SenderUserId = sender,
            SenderKey = senderKey,
            SenderEd25519Key = senderEd25519Key,
            Export = session.Export(),
            SenderCrossSigned = senderCrossSigned
        };
        if (_store.Data.InboundGroupSessions.TryGetValue(sessionId, out var existing))
        {
            received = existing.Merge(received);
            if (received == existing)
            {
                Logger.LogWarning("Ignoring a conflicting room key from {Sender} for session {SessionId}.", sender, sessionId);
                return;
            }
        }
        _store.Data.InboundGroupSessions[sessionId] = received;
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
        if (record.RoomId != roomId || (record.SenderUserId != null && record.SenderUserId != encrypted.Sender))
        {
            failure = "its key belongs to another room or sender";
            Logger.LogWarning("Discarding event {EventId} in {RoomId}: the session belongs to another room or sender.", encrypted.EventId, roomId);
            return null;
        }
        if (!record.IsBackupOnly && record.SenderCrossSigned != true)
        {
            failure = "it was sent from a device that its owner has not cross-signed";
            Logger.LogWarning("Not showing event {EventId} in {RoomId}: the sending device is not cross-signed.", encrypted.EventId, roomId);
            return null;
        }

        try
        {
            var (plaintext, index) = record.Session.Decrypt(ciphertext);
            var firstEventId = RecordDecryptedEvent(sessionId, index, encrypted.EventId);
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
                EncryptionSource = record.IsBackupOnly ? MessageEncryptionSource.KeyBackup : MessageEncryptionSource.SenderDevice,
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

    internal string RecordDecryptedEvent(string sessionId, uint index, string eventId)
    {
        var key = (sessionId, index);
        lock (_decryptedEventIdsLock)
        {
            if (_decryptedEventIds.Remove(key, out var existing))
            {
                _decryptedEventIds.Add(key, existing);
                return existing;
            }
            _decryptedEventIds.Add(key, eventId);
            if (_decryptedEventIds.Count > MaxDecryptedEventIds)
                _decryptedEventIds.RemoveAt(0);
            return eventId;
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
        if (State != EncryptionState.Operational)
            throw new InvalidOperationException($"Cannot send to encrypted room {room.RoomId.Full}: this device isn't verified yet. " +
                "MatrixClient.SetUpEncryptionAsync, VerifyWithRecoveryKeyAsync or RequestDeviceVerificationAsync set it up.");

        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var roomId = room.RoomId.Full;
            var members = await GetRoomMembersAsync(roomId).ConfigureAwait(false);
            var devices = await GetDevicesAsync(members, retry: false).ConfigureAwait(false);
            if (State != EncryptionState.Operational)
                throw new InvalidOperationException($"Cannot send to encrypted room {room.RoomId.Full}: this device isn't verified yet. " +
                    "MatrixClient.SetUpEncryptionAsync, VerifyWithRecoveryKeyAsync or RequestDeviceVerificationAsync set it up.");
            var trusted = devices.Where(d => d.IsCrossSigned && !HasUnacceptedVerifiedIdentityChange(d.UserId)).ToList();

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
                    SenderEd25519Key = SigningKey,
                    Export = MegolmInboundSession.FromSessionKey(outbound.Session.ExportSessionKey()).Export(),
                    SenderCrossSigned = true
                };
                _store.Save();
            }

            var recipients = trusted.Where(d => !outbound.SharedWith.ContainsKey(d.Id)).ToList();
            if (recipients.Count > 0)
                await ShareRoomKeyAsync(room, outbound, recipients).ConfigureAwait(false);
            var withheld = devices.Where(d => (!d.IsCrossSigned || HasUnacceptedVerifiedIdentityChange(d.UserId)) && outbound.NotSharedReported.Add(d.Id)).ToList();
            if (withheld.Count > 0)
                await WithholdRoomKeyAsync(room, outbound, withheld).ConfigureAwait(false);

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
                        $"Device {device.DeviceId} of {device.UserId} cannot read our messages in this room: " +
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
            await RequestAsync("Sharing a room key", SendToDevicePath("m.room.encrypted"),
                HttpMethod.Put, CreateToDeviceBody(batch), retry: false).ConfigureAwait(false);
            foreach (var (device, _) in batch)
                outbound.SharedWith[device.Id] = device.Curve25519;
        }
    }

    /// <summary>
    /// Reports devices that don't get the room key because their owner hasn't cross-signed them, or because the keys of
    /// a verified user changed. Tells them why with <c>m.room_key.withheld</c>.
    /// </summary>
    private async Task WithholdRoomKeyAsync(Room room, OutboundGroupSession outbound, List<DeviceKeys> devices)
    {
        var roomId = room.RoomId.Full;
        JsonObject CreateContent(string reason) => new()
        {
            ["algorithm"] = MegolmAlgorithm,
            ["room_id"] = roomId,
            ["session_id"] = outbound.Session.SessionId,
            ["sender_key"] = IdentityKey,
            ["code"] = UnverifiedCode,
            ["reason"] = reason
        };
        var notCrossSigned = CreateContent("The sender only shares keys with devices that their owner cross-signed.");
        var identityChanged = CreateContent("The sender verified this user before their encryption keys changed, and has not accepted the new keys.");
        foreach (var device in devices)
        {
            var reason = device.IsCrossSigned
                ? "its owner's encryption keys changed since we verified them."
                : "its owner has not cross-signed it.";
            Logger.LogInformation("Not sharing the room key for {RoomId} with device {DeviceId} of {UserId}: {Reason}",
                roomId, device.DeviceId, device.UserId, reason);
            room.Client.ReportIssue(ClientIssueKind.RoomKeyNotShared,
                $"Device {device.DeviceId} of {device.UserId} cannot read our messages in this room: {reason}", room, device.UserId);
        }

        foreach (var batch in devices.Chunk(ToDeviceBatchSize))
        {
            try
            {
                await RequestAsync("Withholding a room key", SendToDevicePath("m.room_key.withheld"),
                    HttpMethod.Put, CreateToDeviceBody(batch.Select(d => (d, d.IsCrossSigned ? identityChanged : notCrossSigned))), retry: false).ConfigureAwait(false);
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
    private async Task<List<DeviceKeys>> GetDevicesAsync(IEnumerable<string> users, bool retry, CancellationToken cancellationToken = default)
    {
        var userList = users.Distinct().ToList();
        var missing = userList.Where(u => !_devices.ContainsKey(u)).ToList();
        if (missing.Count > 0)
        {
            foreach (var user in missing)
            {
                if (!_store.Data.TrackedUsers.TryGetValue(user, out var tracked))
                    _store.Data.TrackedUsers[user] = new TrackedUserDevices { Outdated = true };
                else
                    tracked.Outdated = true;
            }
            var version = _deviceListVersion;
            var query = new JsonObject();
            foreach (var user in missing)
                query[user] = new JsonArray();
            var response = await RequestAsync("Querying device keys", "/_matrix/client/v3/keys/query", HttpMethod.Post,
                new JsonObject { ["device_keys"] = query, ["timeout"] = 10000 }, retry, cancellationToken).ConfigureAwait(false);
            var deviceKeys = KeyQuery.GetProperty(response, "device_keys");
            if (deviceKeys.ValueKind == JsonValueKind.Object)
            {
                var updatedUsers = new List<string>();
                foreach (var user in missing)
                {
                    var userDevices = KeyQuery.GetProperty(deviceKeys, user);
                    if (userDevices.ValueKind != JsonValueKind.Object)
                        continue; // Unreachable server: query again next time.
                    var identity = CrossSigning.ReadIdentity(response, user);
                    var isVerified = user != _userId && _ownUserSigningKey != null && identity != null &&
                        CrossSigning.IsMasterKeySignedBy(response, user, _userId, _ownUserSigningKey);
                    if (user != _userId && identity != null)
                    {
                        if (!_store.Data.PinnedMasterKeys.TryGetValue(user, out var pinned))
                            _store.Data.PinnedMasterKeys[user] = identity.MasterKey;
                        else if (isVerified && pinned != identity.MasterKey)
                            _store.Data.PinnedMasterKeys[user] = identity.MasterKey;
                        else if (pinned != identity.MasterKey)
                            Logger.LogWarning("The cross-signing identity of {UserId} changed from the pinned key.", user);
                    }
                    if (isVerified)
                        _store.Data.VerifiedUsers.Add(user);

                    var trustedIdentity = user == _userId
                        ? (_store.Data.VerifiedMasterKey != null && identity?.MasterKey == _store.Data.VerifiedMasterKey ? identity : null)
                        : identity;
                    if (user == _userId && trustedIdentity == null && _crossSignedDeviceKeys != null)
                    {
                        _crossSignedDeviceKeys = null;
                        _ownUserSigningKey = null;
                        _accountHasIdentity = identity != null;
                        _ownIdentityChanged = _store.Data.VerifiedMasterKey != null &&
                            (identity == null || identity.MasterKey != _store.Data.VerifiedMasterKey);
                        Logger.LogWarning("The account's published master key changed from the one device {DeviceId} verified. " +
                            "Device {DeviceId} is no longer verified.", _deviceId, _deviceId);
                        SyncAllUserEncryptionStates(emitUpdates: _started);
                        _client.ReportEncryptionChanged(State);
                    }
                    var pinnedIdentityMatches = user == _userId
                        ? trustedIdentity != null
                        : identity != null && _store.Data.PinnedMasterKeys.GetValueOrDefault(user) == identity.MasterKey;
                    var devices = new Dictionary<string, DeviceKeys>();
                    foreach (var property in userDevices.EnumerateObject())
                    {
                        var deviceId = KeyQuery.ReadName(property);
                        if (deviceId == null || ParseDeviceKeys(property.Value, user, deviceId) is not { } device)
                        {
                            Logger.LogWarning("Ignoring device {DeviceId} of {UserId}: invalid or unsigned device keys.", deviceId, user);
                            continue;
                        }
                        var isCrossSigned = CrossSigning.IsDeviceCrossSigned(property.Value, user, device.DeviceId, trustedIdentity);
                        // Accept a changed device key only when cross-signed by the user's pinned identity; otherwise ignore it.
                        if (_pinnedSigningKeys.TryGetValue(device.Id, out var pinned) && pinned != device.Ed25519 &&
                            !(isCrossSigned && pinnedIdentityMatches))
                        {
                            Logger.LogWarning("Ignoring device {DeviceId} of {UserId}: its signing key changed and is not cross-signed by the pinned identity.",
                                device.DeviceId, user);
                            continue;
                        }
                        _pinnedSigningKeys[device.Id] = device.Ed25519;
                        _store.Data.PinnedSigningKeys[device.Id] = device.Ed25519;
                        devices[device.DeviceId] = device with { IsCrossSigned = isCrossSigned };
                    }
                    // Guard against a concurrent invalidation while /keys/query was in flight.
                    if (_deviceListVersion == version)
                    {
                        _identities[user] = trustedIdentity;
                        _devices[user] = devices;
                        _store.Data.TrackedUsers[user] = new TrackedUserDevices
                        {
                            Outdated = false,
                            Identity = trustedIdentity,
                            IsVerified = isVerified,
                            Devices = devices.Values.Select(d => new StoredDeviceKeys(d.DeviceId, d.Curve25519, d.Ed25519, d.IsCrossSigned, d.DisplayName)).ToList()
                        };
                        updatedUsers.Add(user);
                    }
                }
                if (updatedUsers.Count > 0)
                {
                    _store.Save();
                    foreach (var user in updatedUsers)
                        SyncUserEncryptionState(user, emitUpdate: _started);
                }
            }
        }

        return userList.SelectMany(u => _devices.GetValueOrDefault(u)?.Values ?? Enumerable.Empty<DeviceKeys>())
            .Where(d => !(d.UserId == _userId && d.DeviceId == _deviceId))
            .ToList();
    }

    private static DeviceKeys? ParseDeviceKeys(JsonElement value, string userId, string? deviceId)
    {
        try
        {
            if (value.ValueKind != JsonValueKind.Object || GetString(value, "user_id") != userId ||
                GetString(value, "device_id") is not { } actualDeviceId || (deviceId != null && actualDeviceId != deviceId) ||
                !value.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Object ||
                GetString(keys, $"ed25519:{actualDeviceId}") is not { } ed25519 ||
                GetString(keys, $"curve25519:{actualDeviceId}") is not { } curve25519)
                return null;
            if (CryptoPrimitives.FromBase64(curve25519).Length != 32 ||
                !CanonicalJson.Verify(value, userId, $"ed25519:{actualDeviceId}", CryptoPrimitives.FromBase64(ed25519)))
                return null;
            var displayName = value.TryGetProperty("unsigned", out var unsignedData) ? GetString(unsignedData, "device_display_name") : null;
            return new DeviceKeys(userId, actualDeviceId, curve25519, ed25519, DisplayName: displayName);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private string SendToDevicePath(string type)
        => $"/_matrix/client/v3/sendToDevice/{Uri.EscapeDataString(type)}/{Uri.EscapeDataString(_http.NextTransactionId())}";

    private Task<JsonElement> RequestAsync(string operation, string path, HttpMethod method, JsonNode? body, bool retry,
        CancellationToken cancellationToken = default, Func<MatrixResponseException, bool>? isExpectedError = null)
    {
        Task<JsonElement> Send() => HttpClientHelper.SendAsync<JsonElement>(_http, path, method,
            body == null ? null : JsonContent.Create(body), cancellationToken, isExpectedError: isExpectedError);
        return retry ? MatrixRetry.ExecuteAsync(_http, operation, Send, cancellationToken: cancellationToken) : Send();
    }

    private string DescribeUnverifiedState() => State switch
    {
        EncryptionState.AccountNotSetUp => ". The account has no encryption keys; MatrixClient.SetUpEncryptionAsync creates them",
        EncryptionState.DeviceNotVerified => ". This device is not verified; MatrixClient.RequestDeviceVerificationAsync or VerifyWithRecoveryKeyAsync verify it",
        _ => ""
    };

    private static string DescribeWithheldCode(string code) => code switch
    {
        UnverifiedCode => "m.unverified: the sender requires verification of this device or its owner",
        _ => code
    };

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
