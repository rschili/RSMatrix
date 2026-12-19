using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Crypto;

/// <summary>
/// Emoji verification between the account's own devices (to-device) and between users (in-room DM), plus handing over
/// the account's secrets to a newly verified own device.
/// </summary>
internal sealed partial class EncryptionEngine
{
    private const int MaxDeferredSecretRequests = 10;
    private static readonly string SelfSigningSecretName = CrossSigning.SecretName(CrossSigning.SelfSigning);
    private static readonly string UserSigningSecretName = CrossSigning.SecretName(CrossSigning.UserSigning);
    /// <summary>Requests older than this, or further in the future than the tolerance, are ignored, as the spec asks.</summary>
    private static readonly TimeSpan VerificationRequestValidity = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VerificationRequestFutureTolerance = TimeSpan.FromMinutes(5);
    /// <summary>How long a request waits for the user's answer.</summary>
    private static readonly TimeSpan VerificationRequestPromptTimeout = TimeSpan.FromMinutes(2);
    private EmojiVerification? _verification;
    private DeviceVerificationRequest? _verificationRequest;
    private UserVerificationRequest? _userVerificationRequest;
    /// <summary>Own devices this device verified with emojis in this session, as <see cref="ApprovalKey"/>.</summary>
    private readonly HashSet<string> _approvedDevices = [];
    /// <summary>Secret requests from the device being verified, answered once the user confirmed it.</summary>
    private readonly List<JsonElement> _deferredSecretRequests = [];

    internal string CurrentUserDisplayName => _client.CurrentUser.DisplayName;

    /// <summary>
    /// Asks the account's other verified devices to verify this one by comparing emojis. Returns once the request is sent.
    /// </summary>
    public async Task<EmojiVerification> RequestOwnDeviceVerificationAsync(CancellationToken cancellationToken)
    {
        EmojiVerification verification;
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ownKeys = await ReadOwnKeysAsync(token).ConfigureAwait(false);
            if (State == EncryptionState.Operational)
                throw new InvalidOperationException("This device is verified already.");
            if (ownKeys.Identity == null)
                throw new InvalidOperationException(_accountHasIdentity
                    ? "The account's published encryption keys are invalid. MatrixClient.ResetEncryptionAsync replaces them."
                    : "The account has no encryption keys yet. MatrixClient.SetUpEncryptionAsync creates them.");
            if (_verification != null)
                throw new InvalidOperationException("A verification of this device is running already.");
            // The other device checks our published keys.
            await EnsureDeviceKeysPublishedAsync(token).ConfigureAwait(false);
            var devices = await QueryOwnDevicesCrossSignedByAsync(ownKeys.Identity, token).ConfigureAwait(false);
            if (devices.Count == 0)
                throw new InvalidOperationException("The account has no other verified device that could verify this one.");
            verification = new EmojiVerification(this, ownKeys.Identity, devices, _http.CancellationToken);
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

    /// <summary>
    /// Requests emoji verification with another user in a direct chat. Returns once the request event is sent.
    /// </summary>
    public async Task<EmojiVerification> RequestUserVerificationAsync(MatrixId otherUserId, CancellationToken cancellationToken)
    {
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;

        UserIdentity ownIdentity;
        UserVerificationKeys otherKeys;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (State != EncryptionState.Operational)
                throw new InvalidOperationException("This device must be verified before it can verify other users.");
            if (_verification != null)
                throw new InvalidOperationException("Another verification is running already.");
            if (HasUnacceptedVerifiedIdentityChange(otherUserId.Full))
                throw new InvalidOperationException(
                    "This previously verified user's encryption keys changed. Call User.AcceptEncryptionChangeAsync before verifying them again.");
            ownIdentity = await RequireUserSigningIdentityAsync(token).ConfigureAwait(false);
            otherKeys = await QueryUserVerificationKeysAsync(otherUserId.Full, token).ConfigureAwait(false);
            if (HasUnacceptedVerifiedIdentityChange(otherUserId.Full, otherKeys.Identity.MasterKey))
                throw new InvalidOperationException(
                    "This previously verified user's encryption keys changed. Call User.AcceptEncryptionChangeAsync before verifying them again.");
        }
        finally
        {
            _lock.Release();
        }

        // Creating a direct chat waits for /sync, which acquires _lock, so do it outside _lock.
        var room = await _client.GetOrCreateDirectRoomForVerificationAsync(otherUserId, token).ConfigureAwait(false);

        EmojiVerification verification;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (State != EncryptionState.Operational || !_store.Data.Secrets.ContainsKey(UserSigningSecretName))
                throw new InvalidOperationException("This device can no longer verify other users: the account's keys changed.");
            if (_verification != null)
                throw new InvalidOperationException("Another verification is running already.");
            verification = new EmojiVerification(this, ownIdentity, room, otherUserId.Full, otherKeys.Identity, _http.CancellationToken);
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

    internal void EndVerification(EmojiVerification verification) => Interlocked.CompareExchange(ref _verification, null, verification);

    /// <summary>
    /// Queries other own devices signed by <paramref name="identity"/> for emoji verification before this device has
    /// verified that identity, without caching them as trusted in <see cref="_devices"/>.
    /// </summary>
    private async Task<List<DeviceKeys>> QueryOwnDevicesCrossSignedByAsync(UserIdentity identity, CancellationToken cancellationToken)
    {
        var query = new JsonObject { ["device_keys"] = new JsonObject { [_userId] = new JsonArray() }, ["timeout"] = 10000 };
        var response = await RequestAsync("Querying own device keys", "/_matrix/client/v3/keys/query", HttpMethod.Post, query, retry: true,
            cancellationToken).ConfigureAwait(false);
        var result = new List<DeviceKeys>();
        if (!response.TryGetProperty("device_keys", out var users) || users.ValueKind != JsonValueKind.Object ||
            !users.TryGetProperty(_userId, out var userDevices) || userDevices.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var property in userDevices.EnumerateObject())
        {
            if (property.Name == identity.MasterKey || property.Name == identity.SelfSigningKey || property.Name == identity.UserSigningKey)
                throw new InvalidOperationException(
                    "Refusing to verify: one of the account's device IDs matches a cross-signing key.");
            if (property.Name == _deviceId)
                continue;
            if (ParseDeviceKeys(property.Value, _userId, property.Name) is not { } device)
                continue;
            if (_pinnedSigningKeys.TryGetValue(device.Id, out var pinned) && pinned != device.Ed25519)
                continue;
            if (CrossSigning.IsDeviceCrossSigned(property.Value, _userId, device.DeviceId, identity))
                result.Add(device with { IsCrossSigned = true });
        }
        return result;
    }

    private sealed record UserVerificationKeys(UserIdentity Identity, JsonElement MasterKeyJson, List<DeviceKeys> Devices);

    private async Task<UserIdentity> RequireUserSigningIdentityAsync(CancellationToken cancellationToken)
    {
        var (identity, _, _) = await QueryOwnIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (identity == null || identity.MasterKey != _store.Data.VerifiedMasterKey ||
            !_store.Data.Secrets.TryGetValue(UserSigningSecretName, out var userSigningKey) ||
            !CrossSigning.MatchesIdentity(identity, UserSigningSecretName, userSigningKey))
            throw new InvalidOperationException(
                "This device cannot verify other users: it doesn't hold the account's current user-signing key.");
        return identity;
    }

    private async Task<UserVerificationKeys> QueryUserVerificationKeysAsync(string otherUserId, CancellationToken cancellationToken,
        bool retry = true)
    {
        var query = new JsonObject { ["device_keys"] = new JsonObject { [otherUserId] = new JsonArray() }, ["timeout"] = 10000 };
        var response = await RequestAsync("Querying user encryption keys", "/_matrix/client/v3/keys/query", HttpMethod.Post, query, retry,
            cancellationToken).ConfigureAwait(false);
        var identity = CrossSigning.ReadIdentity(response, otherUserId)
            ?? throw new InvalidOperationException("This user hasn't set up encryption.");
        var masterKeyJson = response.GetProperty("master_keys").GetProperty(otherUserId).Clone();
        var devices = new List<DeviceKeys>();
        if (response.TryGetProperty("device_keys", out var users) && users.ValueKind == JsonValueKind.Object &&
            users.TryGetProperty(otherUserId, out var userDevices) && userDevices.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in userDevices.EnumerateObject())
            {
                // Spec security rule: refuse to verify when a device ID collides with a cross-signing key.
                if (property.Name == identity.MasterKey || property.Name == identity.SelfSigningKey || property.Name == identity.UserSigningKey)
                    throw new InvalidOperationException(
                        "Refusing to verify this user: one of their device IDs matches a cross-signing key.");
                if (ParseDeviceKeys(property.Value, otherUserId, property.Name) is not { } device)
                    continue;
                if (_pinnedSigningKeys.TryGetValue(device.Id, out var pinned) && pinned != device.Ed25519)
                    continue;
                devices.Add(device with
                {
                    IsCrossSigned = CrossSigning.IsDeviceCrossSigned(property.Value, otherUserId, device.DeviceId, identity)
                });
            }
        }
        return new UserVerificationKeys(identity, masterKeyJson, devices);
    }

    internal async Task<DeviceKeys?> ResolveOtherUserDeviceAsync(string otherUserId, string deviceId, string expectedMasterKey,
        CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var keys = await QueryUserVerificationKeysAsync(otherUserId, cancellationToken).ConfigureAwait(false);
            if (keys.Identity.MasterKey != expectedMasterKey)
                return null;
            return keys.Devices.FirstOrDefault(d => d.DeviceId == deviceId && d.IsCrossSigned);
        }
        catch (InvalidOperationException ex)
        {
            Logger.LogWarning(ex, "Could not resolve device {DeviceId} of {UserId} during verification.", deviceId, otherUserId);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// After an emoji verification: keeps the private cross-signing keys the other device sent, and signs this device with
    /// the self-signing key, unless the other device signed this one already.
    /// </summary>
    internal async Task CompleteOwnVerificationAsync(string verifiedMasterKey, IReadOnlyDictionary<string, string> secrets)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            var ownKeys = await ReadOwnKeysAsync().ConfigureAwait(false);
            var selfSigningName = CrossSigning.SecretName(CrossSigning.SelfSigning);
            if (ownKeys.Identity is { } identity && identity.MasterKey == verifiedMasterKey)
            {
                if (_crossSignedDeviceKeys == null && ownKeys.OwnDevice is { } published &&
                    CrossSigning.IsDeviceCrossSigned(published, _userId, _deviceId, identity))
                    RememberCrossSignedDeviceKeys(published);
                else if (_crossSignedDeviceKeys == null && secrets.TryGetValue(selfSigningName, out var selfSigningKey) &&
                    CrossSigning.MatchesIdentity(identity, selfSigningName, selfSigningKey))
                    await SignOwnDeviceAsync(new Ed25519KeyPair(CryptoPrimitives.FromBase64(selfSigningKey)), ownKeys.OwnDevice).ConfigureAwait(false);
                if (_crossSignedDeviceKeys != null)
                {
                    SetVerifiedOwnMasterKey(identity.MasterKey, identity.UserSigningKey);
                    ForgetDevices(_userId);
                    ForgetStaleSecrets(identity);
                    KeepSecrets(identity, secrets);
                    SyncAllUserEncryptionStates(emitUpdates: _started);
                    await TryRestoreBackupAsync().ConfigureAwait(false);
                }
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

    internal Task SendToDeviceAsync(string type, IEnumerable<DeviceKeys> devices, JsonObject content,
        CancellationToken cancellationToken = default)
        => RequestAsync($"Sending {type}", SendToDevicePath(type),
            HttpMethod.Put, CreateToDeviceBody(devices.Select(d => (d, content))), retry: true, cancellationToken);

    /// <summary>
    /// Verification to-device messages between the account's own devices: requests to verify another device, and the
    /// messages of the running verification. Other users use in-room verification.
    /// </summary>
    private async Task HandleVerificationMessageAsync(string? sender, string type, JsonElement content)
    {
        if (sender != _userId)
            Logger.LogDebug("Ignoring to-device {Type} from {Sender}: user verification uses in-room events.", type, sender);
        else if (_verification is { } verification)
            verification.ReceiveToDevice(type, content);
        else if (type == "m.key.verification.request")
            await OfferVerificationRequestAsync(content).ConfigureAwait(false);
        else if (type == "m.key.verification.cancel" && _verificationRequest is { } request &&
                 GetString(content, "transaction_id") == request.TransactionId)
        {
            Logger.LogInformation("Device {DeviceId} withdrew its verification request: {Code}.", request.DeviceId, GetString(content, "code"));
            request.Expire();
        }
    }

    /// <summary>Handles in-room verification requests and <c>m.key.verification.*</c> events from a sync batch.</summary>
    public async Task HandleRoomVerificationEventsAsync(List<(Room Room, RoomEvent Event)> events)
    {
        var answeredOrCancelled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, ev) in events)
        {
            if (ev.Type is "m.key.verification.ready" or "m.key.verification.cancel" or "m.key.verification.done" &&
                ev.Content is { ValueKind: JsonValueKind.Object } content &&
                GetReferenceEventId(content) is { } refId)
                answeredOrCancelled.Add(refId);
        }

        foreach (var (room, ev) in events)
        {
            if (ev.Content is not { ValueKind: JsonValueKind.Object } content)
                continue;
            try
            {
                if (ev.Type == "m.room.message" && GetString(content, "msgtype") == "m.key.verification.request")
                {
                    if (ev.Sender == _userId || GetString(content, "to") != _userId ||
                        string.IsNullOrEmpty(ev.EventId) || answeredOrCancelled.Contains(ev.EventId))
                        continue;
                    await OfferUserVerificationRequestAsync(room, ev, content).ConfigureAwait(false);
                }
                else if (ev.Type?.StartsWith("m.key.verification.", StringComparison.Ordinal) == true &&
                         GetReferenceEventId(content) is { } referenceEventId)
                {
                    if (_verification is { } verification && verification.MatchesRoom(room.RoomId.Full, referenceEventId))
                    {
                        verification.ReceiveRoomEvent(ev.Sender, ev.Type, referenceEventId, content);
                    }
                    else if (_userVerificationRequest is { } pending && pending.Room.RoomId.Equals(room.RoomId) &&
                             pending.RequestEventId == referenceEventId)
                    {
                        var isCancel = ev.Type == "m.key.verification.cancel" &&
                            (ev.Sender == pending.From.User.UserId.Full || ev.Sender == _userId);
                        var isAcceptedElsewhere = ev.Type == "m.key.verification.ready" && ev.Sender == _userId &&
                            GetString(content, "from_device") != _deviceId;
                        if (isCancel || isAcceptedElsewhere)
                        {
                            Logger.LogInformation("User verification request {EventId} from {Sender} ended ({Type}).",
                                referenceEventId, pending.From.User.UserId.Full, ev.Type);
                            pending.Expire();
                        }
                    }
                }
            }
            catch (Exception ex) when (MatrixClient.IsEventError(ex))
            {
                Logger.LogWarning(ex, "Could not handle room verification event {Type} in {RoomId}.", ev.Type, room.RoomId.Full);
            }
        }
    }

    private static string? GetReferenceEventId(JsonElement content)
        => content.TryGetProperty("m.relates_to", out var relates) && relates.ValueKind == JsonValueKind.Object &&
           GetString(relates, "rel_type") == "m.reference"
            ? GetString(relates, "event_id")
            : null;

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
            !methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == EmojiVerification.SasMethod))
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

    /// <summary>Reports an in-room verification request from another user, if this device can verify them.</summary>
    private async Task OfferUserVerificationRequestAsync(Room room, RoomEvent ev, JsonElement content)
    {
        if (GetString(content, "from_device") is not { } deviceId || string.IsNullOrEmpty(deviceId) ||
            !Models.UserId.TryParse(ev.Sender, out var senderId) || senderId == null ||
            ev.OriginServerTs is < 0 or > 253_402_300_799_999)
            return;
        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(ev.OriginServerTs);
        if (age > VerificationRequestValidity || age < -VerificationRequestFutureTolerance)
        {
            Logger.LogInformation("Ignoring the verification request from {Sender}: it was sent {Age} ago.", senderId.Full, age);
            return;
        }
        if (!content.TryGetProperty("methods", out var methods) || methods.ValueKind != JsonValueKind.Array ||
            !methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == EmojiVerification.SasMethod))
        {
            Logger.LogInformation("Ignoring the verification request from {Sender}: it doesn't offer emoji verification.", senderId.Full);
            return;
        }

        UserVerificationRequest request;
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            if (_verification != null || _userVerificationRequest != null)
            {
                Logger.LogInformation("Ignoring the verification request from {Sender}: another verification or request is active.", senderId.Full);
                return;
            }
            if (State != EncryptionState.Operational || !_store.Data.Secrets.ContainsKey(UserSigningSecretName))
            {
                Logger.LogInformation("{Sender} asks to verify, but this device doesn't hold the account's user-signing key.", senderId.Full);
                return;
            }
            if (HasUnacceptedVerifiedIdentityChange(senderId.Full))
            {
                Logger.LogInformation("Ignoring the verification request from {Sender}: accept their identity change first.", senderId.Full);
                return;
            }

            UserVerificationKeys keys;
            try
            {
                keys = await QueryUserVerificationKeysAsync(senderId.Full, _http.CancellationToken, retry: false).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MatrixResponseException or HttpRequestException or InvalidOperationException)
            {
                Logger.LogWarning(ex, "Ignoring the verification request from {Sender}: their keys couldn't be verified.", senderId.Full);
                return;
            }
            if (HasUnacceptedVerifiedIdentityChange(senderId.Full, keys.Identity.MasterKey))
            {
                Logger.LogInformation("Ignoring the verification request from {Sender}: accept their identity change first.", senderId.Full);
                return;
            }

            var device = keys.Devices.FirstOrDefault(d => d.DeviceId == deviceId && d.IsCrossSigned);
            if (device == null)
            {
                Logger.LogWarning("Ignoring the verification request from {Sender} ({DeviceId}): device is missing or not cross-signed.",
                    senderId.Full, deviceId);
                return;
            }

            var from = room.Users.GetValueOrDefault(senderId) ?? new RoomUser(_client.GetOrAddUser(senderId), room);
            var lifetime = VerificationRequestValidity - age < VerificationRequestPromptTimeout ? VerificationRequestValidity - age
                : VerificationRequestPromptTimeout;
            request = new UserVerificationRequest(this, room, from, device, keys.Identity, ev.EventId!, lifetime,
                _http.CancellationToken);
            _userVerificationRequest = request;
            request.Expired.Register(() => Interlocked.CompareExchange(ref _userVerificationRequest, null, request));
        }
        finally
        {
            _lock.Release();
        }
        Logger.LogInformation("{Sender} ({DeviceId}) asks to verify in room {RoomId}.", senderId.Full, deviceId, room.RoomId.Full);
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

    internal async Task<EmojiVerification> AcceptVerificationRequestAsync(DeviceVerificationRequest request, CancellationToken cancellationToken)
    {
        EmojiVerification verification;
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        await _lock.WaitAsync(linked?.Token ?? _http.CancellationToken).ConfigureAwait(false);
        try
        {
            if (request.Expired.IsCancellationRequested || _verificationRequest != request)
                throw new InvalidOperationException("The verification request expired.");
            if (_verification != null)
                throw new InvalidOperationException("Another verification runs.");
            var (identity, _, _) = await QueryOwnIdentityAsync(cancellationToken).ConfigureAwait(false);
            if (identity == null || identity.MasterKey != _store.Data.VerifiedMasterKey ||
                !_store.Data.Secrets.TryGetValue(SelfSigningSecretName, out var selfSigningKey) ||
                !CrossSigning.MatchesIdentity(identity, SelfSigningSecretName, selfSigningKey))
                throw new InvalidOperationException("This device can no longer verify other devices: the account's keys changed.");
            request.StopExpiry();
            _verificationRequest = null;
            _deferredSecretRequests.Clear();
            verification = new EmojiVerification(this, identity, request.Device, request.TransactionId, _http.CancellationToken);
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
            ["reason"] = reason ?? "The user declined the verification.",
        }, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Declined the verification request of device {DeviceId}.", request.DeviceId);
    }

    internal async Task<EmojiVerification> AcceptUserVerificationRequestAsync(UserVerificationRequest request, CancellationToken cancellationToken)
    {
        EmojiVerification verification;
        using var linked = HttpClientHelper.Link(_http, cancellationToken);
        var token = linked?.Token ?? _http.CancellationToken;
        await _lock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (request.Expired.IsCancellationRequested || _userVerificationRequest != request)
                throw new InvalidOperationException("The verification request expired.");
            if (_verification != null)
                throw new InvalidOperationException("Another verification is running already.");
            var ownIdentity = await RequireUserSigningIdentityAsync(token).ConfigureAwait(false);
            request.StopExpiry();
            _userVerificationRequest = null;
            verification = new EmojiVerification(this, ownIdentity, request.Room, request.Device, request.OtherIdentity,
                request.RequestEventId, _http.CancellationToken);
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

    internal async Task DeclineUserVerificationRequestAsync(UserVerificationRequest request, string? reason, CancellationToken cancellationToken)
    {
        request.StopExpiry();
        Interlocked.CompareExchange(ref _userVerificationRequest, null, request);
        await request.Room.SendJsonEventAsync("m.key.verification.cancel", new JsonObject
        {
            ["code"] = "m.user",
            ["reason"] = reason ?? "The user declined the verification.",
            ["m.relates_to"] = new JsonObject
            {
                ["rel_type"] = "m.reference",
                ["event_id"] = request.RequestEventId,
            },
        }, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("Declined the verification request from {Sender}.", request.From.User.UserId.Full);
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

    /// <summary>
    /// After both users confirmed the emojis: signs the other user's master key with our user-signing key, uploads the
    /// signature, updates local trust and clears any identity-changed notice for that user.
    /// </summary>
    internal async Task ApproveUserMasterKeyAsync(string otherUserId, string expectedMasterKey)
    {
        await _lock.WaitAsync(_http.CancellationToken).ConfigureAwait(false);
        try
        {
            if (!_store.Data.Secrets.TryGetValue(UserSigningSecretName, out var userSigningSecret))
                throw new InvalidOperationException("This device no longer holds the account's user-signing key.");
            var keys = await QueryUserVerificationKeysAsync(otherUserId, _http.CancellationToken).ConfigureAwait(false);
            if (keys.Identity.MasterKey != expectedMasterKey)
                throw new InvalidOperationException("The other user's encryption keys changed during the verification.");

            var userSigningKey = new Ed25519KeyPair(CryptoPrimitives.FromBase64(userSigningSecret));
            var masterKeyObject = JsonNode.Parse(keys.MasterKeyJson.GetRawText())!.AsObject();
            masterKeyObject.Remove("unsigned");
            masterKeyObject.Remove("signatures");
            CanonicalJson.Sign(masterKeyObject, _userId, $"ed25519:{CryptoPrimitives.ToBase64(userSigningKey.PublicKey)}",
                data => userSigningKey.Sign(data));

            var response = await RequestAsync("Uploading a user's cross-signing signature", "/_matrix/client/v3/keys/signatures/upload",
                HttpMethod.Post, new JsonObject
                {
                    [otherUserId] = new JsonObject { [expectedMasterKey] = masterKeyObject },
                }, retry: true).ConfigureAwait(false);
            if (response.TryGetProperty("failures", out var failures) && failures.ValueKind == JsonValueKind.Object && failures.EnumerateObject().Any())
                throw new InvalidOperationException($"The server rejected the signature for {otherUserId}: {failures.GetRawText()}");

            _store.Data.PinnedMasterKeys[otherUserId] = expectedMasterKey;
            _store.Data.VerifiedUsers.Add(otherUserId);
            if (!_store.Data.TrackedUsers.TryGetValue(otherUserId, out var tracked))
            {
                tracked = new TrackedUserDevices();
                _store.Data.TrackedUsers[otherUserId] = tracked;
            }
            var masterKeyChanged = tracked.Identity?.MasterKey != keys.Identity.MasterKey;
            tracked.Identity = keys.Identity;
            tracked.IsVerified = true;
            if (masterKeyChanged)
            {
                tracked.Outdated = true;
                _devices.Remove(otherUserId);
                _identities.Remove(otherUserId);
                _deviceListVersion++;
            }
            _store.Save();
            SyncUserEncryptionState(otherUserId, emitUpdate: _started);
            Logger.LogInformation("Signed master key of {UserId} with the account's user-signing key.", otherUserId);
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
        if (State != EncryptionState.Operational)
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
        await RequestAsync("Sending a secret", SendToDevicePath("m.room.encrypted"),
            HttpMethod.Put, CreateToDeviceBody([(device, message)]), retry: true).ConfigureAwait(false);
        Logger.LogInformation("Sent {Secret} to device {DeviceId}.", name, device.DeviceId);
    }
}
