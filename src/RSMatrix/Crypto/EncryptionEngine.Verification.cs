using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RSMatrix.Http;
using RSMatrix.Models;

namespace RSMatrix.Crypto;

/// <summary>
/// Emoji verification between the account's own devices, in both directions, and handing over the account's secrets to
/// a newly verified device.
/// </summary>
internal sealed partial class EncryptionEngine
{
    private const int MaxDeferredSecretRequests = 10;
    private static readonly string SelfSigningSecretName = CrossSigning.SecretName(CrossSigning.SelfSigning);
    /// <summary>Requests older than this, or further in the future than the tolerance, are ignored, as the spec asks.</summary>
    private static readonly TimeSpan VerificationRequestValidity = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan VerificationRequestFutureTolerance = TimeSpan.FromMinutes(5);
    /// <summary>How long a request waits for the user's answer.</summary>
    private static readonly TimeSpan VerificationRequestPromptTimeout = TimeSpan.FromMinutes(2);
    private DeviceVerification? _verification;
    private DeviceVerificationRequest? _verificationRequest;
    /// <summary>Own devices this device verified with emojis in this session, as <see cref="ApprovalKey"/>.</summary>
    private readonly HashSet<string> _approvedDevices = [];
    /// <summary>Secret requests from the device being verified, answered once the user confirmed it.</summary>
    private readonly List<JsonElement> _deferredSecretRequests = [];

    /// <summary>
    /// Asks the account's other verified devices to verify this one by comparing emojis. Returns once the request is sent.
    /// </summary>
    public async Task<DeviceVerification> RequestOwnDeviceVerificationAsync(CancellationToken cancellationToken)
    {
        DeviceVerification verification;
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
                    KeepSecrets(identity, secrets);
                    SyncAllUserEncryptionStates(emitUpdates: false);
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
        }, cancellationToken).ConfigureAwait(false);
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
