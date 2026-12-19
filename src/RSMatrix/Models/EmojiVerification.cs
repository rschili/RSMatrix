using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RSMatrix.Crypto;

namespace RSMatrix.Models;

/// <summary>One of the seven emojis both sides show during a verification, with its English name from the spec.</summary>
public sealed record VerificationEmoji(string Symbol, string Name);

internal enum VerificationMode
{
    OwnDeviceInitiating,
    OwnDeviceApproving,
    UserInitiating,
    UserAccepting,
}

/// <summary>
/// An interactive emoji verification (<c>m.sas.v1</c>), either between two devices of the account
/// (<see cref="MatrixClient.RequestDeviceVerificationAsync"/> / <see cref="DeviceVerificationRequest.AcceptAsync"/>) or
/// between two users (<see cref="MatrixClient.VerifyUserAsync"/> / <see cref="UserVerificationRequest.AcceptAsync"/>).
/// Disposing cancels a verification that hasn't finished.
/// </summary>
public sealed class EmojiVerification : IAsyncDisposable
{
    internal const string SasMethod = "m.sas.v1";
    private static readonly string SelfSigningSecret = CrossSigning.SecretName(CrossSigning.SelfSigning);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SecretTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OtherSecretsTimeout = TimeSpan.FromSeconds(5);

    private readonly EncryptionEngine _engine;
    private readonly VerificationMode _mode;
    private readonly UserIdentity _ownIdentity;
    private readonly List<DeviceKeys> _candidates;
    private readonly Room? _room;
    private readonly string _otherUserId;
    private readonly UserIdentity? _otherIdentity;
    private readonly Channel<(string Type, JsonElement Content, string? ReferenceId)> _messages =
        Channel.CreateUnbounded<(string, JsonElement, string?)>();
    private readonly TaskCompletionSource _requestSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<IReadOnlyList<VerificationEmoji>> _emojis =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime;
    private readonly Task _run;
    private volatile string? _transactionId;
    private volatile DeviceKeys? _other;
    /// <summary>Our secret requests by request ID, once sent.</summary>
    private volatile Dictionary<string, (string Name, TaskCompletionSource<string> Secret)>? _secretRequests;
    private volatile bool _cancelledByUser;

    /// <summary>Asks the account's verified devices to verify this device.</summary>
    internal EmojiVerification(EncryptionEngine engine, UserIdentity ownIdentity, List<DeviceKeys> candidates,
        CancellationToken clientLifetime)
        : this(engine, VerificationMode.OwnDeviceInitiating, ownIdentity, candidates, room: null, engine.UserId,
            otherIdentity: null, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), clientLifetime)
    {
    }

    /// <summary>Verifies another own device after accepting its request.</summary>
    internal EmojiVerification(EncryptionEngine engine, UserIdentity ownIdentity, DeviceKeys other, string transactionId,
        CancellationToken clientLifetime)
        : this(engine, VerificationMode.OwnDeviceApproving, ownIdentity, [other], room: null, engine.UserId,
            otherIdentity: null, transactionId, clientLifetime)
    {
    }

    /// <summary>Starts an in-room verification with another user.</summary>
    internal EmojiVerification(EncryptionEngine engine, UserIdentity ownIdentity, Room room, string otherUserId,
        UserIdentity otherIdentity, CancellationToken clientLifetime)
        : this(engine, VerificationMode.UserInitiating, ownIdentity, [], room, otherUserId, otherIdentity,
            transactionId: null, clientLifetime)
    {
    }

    /// <summary>Accepts an in-room verification request from another user.</summary>
    internal EmojiVerification(EncryptionEngine engine, UserIdentity ownIdentity, Room room, DeviceKeys other,
        UserIdentity otherIdentity, string requestEventId, CancellationToken clientLifetime)
        : this(engine, VerificationMode.UserAccepting, ownIdentity, [other], room, other.UserId, otherIdentity,
            requestEventId, clientLifetime)
    {
    }

    private EmojiVerification(EncryptionEngine engine, VerificationMode mode, UserIdentity ownIdentity,
        List<DeviceKeys> candidates, Room? room, string otherUserId, UserIdentity? otherIdentity,
        string? transactionId, CancellationToken clientLifetime)
    {
        _engine = engine;
        _mode = mode;
        _ownIdentity = ownIdentity;
        _candidates = candidates;
        _room = room;
        _otherUserId = otherUserId;
        _otherIdentity = otherIdentity;
        _transactionId = transactionId;
        if (mode is VerificationMode.OwnDeviceApproving or VerificationMode.UserAccepting)
            _other = candidates[0];
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(clientLifetime);
        _lifetime.CancelAfter(Timeout);
        _run = Task.Run(RunAsync);
        // Callers see failures through the other calls; this keeps them out of the unobserved-exception handler.
        _run.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    internal bool IsFinished => _run.IsCompleted;

    /// <summary>The request was sent, or, when accepting, the answer that this device takes part.</summary>
    internal Task RequestSent => _requestSent.Task;

    /// <summary>The own device this one verifies, after accepting its request.</summary>
    internal string? ApprovingDeviceId => _mode == VerificationMode.OwnDeviceApproving ? _other?.DeviceId : null;

    private bool IsInRoom => _room != null;
    private ILogger Logger => _engine.Logger;

    /// <summary>
    /// Waits until both sides worked out the emojis. Show them and ask the user whether the other side shows the same
    /// ones in the same order.
    /// </summary>
    /// <exception cref="VerificationCancelledException">The other side cancelled, or nobody answered in time.</exception>
    public Task<IReadOnlyList<VerificationEmoji>> GetEmojisAsync(CancellationToken cancellationToken = default)
        => _emojis.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Tells the other side that the emojis match, and returns once it confirmed as well and the verified device or user
    /// is signed.
    /// </summary>
    /// <exception cref="VerificationCancelledException">The other side cancelled, or its keys didn't match.</exception>
    /// <exception cref="InvalidOperationException">The emojis aren't known yet, or the verified keys couldn't be signed.</exception>
    public async Task ConfirmAsync(CancellationToken cancellationToken = default)
    {
        if (!_emojis.Task.IsCompletedSuccessfully)
            throw new InvalidOperationException("Confirm the emojis after GetEmojisAsync returned them.");
        _confirmed.TrySetResult();
        await _run.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels the verification and tells the other side. After the emojis were shown, this tells it that they didn't match.
    /// </summary>
    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        if (_run.IsCompleted)
            return;
        _cancelledByUser = true;
        _lifetime.Cancel();
        // The verification ends with our cancel, or failed before it on its own, which the other calls report.
        await ((Task)_run).ContinueWith(_ => { }, cancellationToken, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }

    /// <summary>A plaintext or decrypted <c>m.key.verification.*</c> to-device event from one of our own devices.</summary>
    internal void ReceiveToDevice(string type, JsonElement content)
    {
        if (!IsInRoom && content.ValueKind == JsonValueKind.Object && GetString(content, "transaction_id") == _transactionId)
            _messages.Writer.TryWrite((type, content.Clone(), null));
    }

    /// <summary>Whether this verification uses the given room and reference event ID.</summary>
    internal bool MatchesRoom(string roomId, string referenceEventId)
        => _room != null && _room.RoomId.Full == roomId && (_transactionId == null || _transactionId == referenceEventId);

    /// <summary>An in-room <c>m.key.verification.*</c> event referencing this verification.</summary>
    internal void ReceiveRoomEvent(string? sender, string type, string referenceEventId, JsonElement content)
    {
        if (!IsInRoom || sender != _otherUserId)
            return;
        if (_transactionId is { } txId && referenceEventId != txId)
            return;
        _messages.Writer.TryWrite((type, content.Clone(), referenceEventId));
    }

    /// <summary>A decrypted <c>m.secret.send</c>, accepted only from the device this verification verified.</summary>
    internal void ReceiveSecret(DeviceKeys sender, JsonElement content)
    {
        if (_mode == VerificationMode.OwnDeviceInitiating && _secretRequests is { } requests &&
            GetString(content, "request_id") is { } requestId &&
            requests.TryGetValue(requestId, out var request) && GetString(content, "secret") is { } secret && _other is { } other &&
            sender.UserId == other.UserId && sender.DeviceId == other.DeviceId && sender.Curve25519 == other.Curve25519)
            request.Secret.TrySetResult(secret);
    }

    private async Task RunAsync()
    {
        try
        {
            await RunProtocolAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (_engine.IsShuttingDown)
        {
            Fail(ex);
            throw;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            var (code, reason) = !_cancelledByUser ? ("m.timeout", "The verification timed out.")
                : _emojis.Task.IsCompletedSuccessfully ? ("m.mismatched_sas", "The emojis didn't match.")
                : ("m.user", "The verification was cancelled.");
            await SendCancelAsync(code, reason).ConfigureAwait(false);
            var cancelled = new VerificationCancelledException(code, reason);
            Fail(cancelled);
            throw cancelled;
        }
        catch (VerificationCancelledException ex)
        {
            Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The verification between device {DeviceId} and {OtherUser} ({OtherDevice}) failed.",
                _engine.DeviceId, _otherUserId, _other?.DeviceId);
            await SendCancelAsync("m.invalid_message", "The verification failed on this device.").ConfigureAwait(false);
            Fail(ex);
            throw;
        }
        finally
        {
            _engine.EndVerification(this);
        }
    }

    private void Fail(Exception ex)
    {
        // Before the callers hear of it, so they can start the next verification right away.
        _engine.EndVerification(this);
        _requestSent.TrySetException(ex);
        _emojis.TrySetException(ex);
        // Observed through the other calls; keeps unobserved task exceptions out of the log.
        _ = _requestSent.Task.Exception;
        _ = _emojis.Task.Exception;
    }

    private async Task RunProtocolAsync()
    {
        var ownDevice = _engine.DeviceId;
        var other = _mode switch
        {
            VerificationMode.OwnDeviceInitiating => await RequestToDeviceAsync().ConfigureAwait(false),
            VerificationMode.OwnDeviceApproving => await SendReadyAsync().ConfigureAwait(false),
            VerificationMode.UserInitiating => await RequestInRoomAsync().ConfigureAwait(false),
            VerificationMode.UserAccepting => await SendReadyAsync().ConfigureAwait(false),
            _ => throw new InvalidOperationException(),
        };

        var transactionId = _transactionId!;
        // Either side may start. When both do, the smaller user ID counts, or the smaller device ID for the same user.
        var ourStart = WithSessionId(new JsonObject
        {
            ["from_device"] = ownDevice,
            ["method"] = SasMethod,
            ["key_agreement_protocols"] = new JsonArray(SasKeyAgreement.KeyAgreementProtocol),
            ["hashes"] = new JsonArray(SasKeyAgreement.Hash),
            ["message_authentication_codes"] = new JsonArray(SasKeyAgreement.MessageAuthenticationCode),
            ["short_authentication_string"] = new JsonArray("decimal", SasKeyAgreement.EmojiMethod),
        });
        await SendAsync("m.key.verification.start", ourStart).ConfigureAwait(false);

        var sas = new SasKeyAgreement();
        bool weStarted;
        string? commitment = null;
        while (true)
        {
            var (type, content) = await ReceiveAsync("m.key.verification.accept", "m.key.verification.start").ConfigureAwait(false);
            if (type == "m.key.verification.accept")
            {
                if (GetString(content, "key_agreement_protocol") != SasKeyAgreement.KeyAgreementProtocol ||
                    GetString(content, "hash") != SasKeyAgreement.Hash ||
                    GetString(content, "message_authentication_code") != SasKeyAgreement.MessageAuthenticationCode ||
                    !Contains(content, "short_authentication_string", SasKeyAgreement.EmojiMethod))
                    throw await CancelAsync("m.unknown_method", "The other side chose methods this device didn't offer.").ConfigureAwait(false);
                commitment = GetString(content, "commitment")
                    ?? throw await CancelAsync("m.invalid_message", "The accept message has no commitment.").ConfigureAwait(false);
                weStarted = true;
                break;
            }
            if (GetString(content, "method") != SasMethod)
                throw await CancelAsync("m.unexpected_message", "The other side started a different verification method.").ConfigureAwait(false);
            if (!OtherStartWins(other.UserId, other.DeviceId, _engine.UserId, ownDevice))
                continue; // Our start counts; the other side answers it.
            if (!Contains(content, "key_agreement_protocols", SasKeyAgreement.KeyAgreementProtocol) ||
                !Contains(content, "hashes", SasKeyAgreement.Hash) ||
                !Contains(content, "message_authentication_codes", SasKeyAgreement.MessageAuthenticationCode) ||
                !Contains(content, "short_authentication_string", SasKeyAgreement.EmojiMethod))
                throw await CancelAsync("m.unknown_method", "The other side offers no methods this device supports.").ConfigureAwait(false);
            await SendAsync("m.key.verification.accept", WithSessionId(new JsonObject
            {
                ["key_agreement_protocol"] = SasKeyAgreement.KeyAgreementProtocol,
                ["hash"] = SasKeyAgreement.Hash,
                ["message_authentication_code"] = SasKeyAgreement.MessageAuthenticationCode,
                ["short_authentication_string"] = new JsonArray(SasKeyAgreement.EmojiMethod),
                ["commitment"] = SasKeyAgreement.CalculateCommitment(sas.PublicKey, content),
            })).ConfigureAwait(false);
            weStarted = false;
            break;
        }

        string theirKey;
        if (weStarted)
        {
            await SendKeyAsync(sas).ConfigureAwait(false);
            theirKey = await ReceiveKeyAsync().ConfigureAwait(false);
            if (SasKeyAgreement.CalculateCommitment(theirKey, JsonSerializer.SerializeToElement(ourStart)) != commitment)
                throw await CancelAsync("m.mismatched_commitment", "The other side's key doesn't match its commitment.").ConfigureAwait(false);
        }
        else
        {
            theirKey = await ReceiveKeyAsync().ConfigureAwait(false);
            await SendKeyAsync(sas).ConfigureAwait(false);
        }
        try
        {
            sas.SetTheirKey(theirKey);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw await CancelAsync("m.invalid_message", "The other side's key is invalid.").ConfigureAwait(false);
        }

        var user = _engine.UserId;
        var emojis = weStarted
            ? sas.GetEmojis(user, ownDevice, sas.PublicKey, other.UserId, other.DeviceId, theirKey, transactionId)
            : sas.GetEmojis(other.UserId, other.DeviceId, theirKey, user, ownDevice, sas.PublicKey, transactionId);
        _emojis.TrySetResult(emojis);

        // The other side's MAC may arrive while the user still compares; a cancel ends the wait.
        var theirMacTask = ReceiveAsync("m.key.verification.mac");
        await Task.WhenAny(_confirmed.Task.WaitAsync(_lifetime.Token), theirMacTask).ConfigureAwait(false);
        if (theirMacTask.IsCompleted)
            await theirMacTask.ConfigureAwait(false);
        await _confirmed.Task.WaitAsync(_lifetime.Token).ConfigureAwait(false);

        var sendInfo = $"MATRIX_KEY_VERIFICATION_MAC{user}{ownDevice}{other.UserId}{other.DeviceId}{transactionId}";
        var ownKeyId = $"ed25519:{ownDevice}";
        var macs = new JsonObject { [ownKeyId] = sas.CalculateMac(_engine.SigningKey, sendInfo + ownKeyId) };
        if (_mode != VerificationMode.OwnDeviceInitiating)
        {
            // Vouches for our account's master key.
            var masterKeyId = $"ed25519:{_ownIdentity.MasterKey}";
            macs[masterKeyId] = sas.CalculateMac(_ownIdentity.MasterKey, sendInfo + masterKeyId);
        }
        var keyIds = string.Join(',', macs.Select(mac => mac.Key).OrderBy(id => id, StringComparer.Ordinal));
        await SendAsync("m.key.verification.mac", WithSessionId(new JsonObject
        {
            ["mac"] = macs,
            ["keys"] = sas.CalculateMac(keyIds, sendInfo + "KEY_IDS"),
        })).ConfigureAwait(false);

        var (_, theirMac) = await theirMacTask.ConfigureAwait(false);
        await VerifyMacAsync(sas, other, theirMac).ConfigureAwait(false);

        switch (_mode)
        {
            case VerificationMode.OwnDeviceApproving:
                await _engine.ApproveOwnDeviceAsync(other).ConfigureAwait(false);
                await SendAsync("m.key.verification.done", WithSessionId(new JsonObject())).ConfigureAwait(false);
                await ReceiveAsync("m.key.verification.done").ConfigureAwait(false);
                Logger.LogInformation("Device {DeviceId} verified device {OtherDevice}.", ownDevice, other.DeviceId);
                return;

            case VerificationMode.OwnDeviceInitiating:
                await SendAsync("m.key.verification.done", WithSessionId(new JsonObject())).ConfigureAwait(false);
                await ReceiveAsync("m.key.verification.done").ConfigureAwait(false);
                Logger.LogInformation("Device {OtherDevice} and device {DeviceId} verified each other.", other.DeviceId, ownDevice);
                // Sent after our done, so the other device trusts this one when it handles the requests.
                var secrets = await RequestSecretsAsync(other).ConfigureAwait(false);
                await _engine.CompleteOwnVerificationAsync(_ownIdentity.MasterKey, secrets).ConfigureAwait(false);
                return;

            case VerificationMode.UserInitiating:
            case VerificationMode.UserAccepting:
                await _engine.ApproveUserMasterKeyAsync(_otherUserId, _otherIdentity!.MasterKey).ConfigureAwait(false);
                await SendAsync("m.key.verification.done", WithSessionId(new JsonObject())).ConfigureAwait(false);
                await ReceiveAsync("m.key.verification.done").ConfigureAwait(false);
                Logger.LogInformation("Verified user {OtherUser} (device {OtherDevice}).", _otherUserId, other.DeviceId);
                return;
        }
    }

    private static bool OtherStartWins(string otherUser, string otherDevice, string ownUser, string ownDevice)
    {
        var userComparison = string.CompareOrdinal(otherUser, ownUser);
        return userComparison != 0 ? userComparison < 0 : string.CompareOrdinal(otherDevice, ownDevice) < 0;
    }

    /// <summary>Asks our other verified devices to verify this device and returns the one that accepted.</summary>
    private async Task<DeviceKeys> RequestToDeviceAsync()
    {
        var ownDevice = _engine.DeviceId;
        await _engine.SendToDeviceAsync("m.key.verification.request", _candidates, new JsonObject
        {
            ["from_device"] = ownDevice,
            ["methods"] = new JsonArray(SasMethod),
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["transaction_id"] = _transactionId!,
        }).ConfigureAwait(false);
        _requestSent.TrySetResult();
        Logger.LogInformation("Asked {Count} other devices to verify device {DeviceId}.", _candidates.Count, ownDevice);

        var (_, ready) = await ReceiveAsync("m.key.verification.ready").ConfigureAwait(false);
        var other = _candidates.FirstOrDefault(d => d.DeviceId == GetString(ready, "from_device"));
        if (other == null)
            throw await CancelAsync("m.invalid_message", "The answer came from an unknown device.").ConfigureAwait(false);
        _other = other;
        var others = _candidates.Where(d => d != other).ToList();
        if (others.Count > 0)
        {
            await _engine.SendToDeviceAsync("m.key.verification.cancel", others, new JsonObject
            {
                ["transaction_id"] = _transactionId!,
                ["code"] = "m.accepted",
                ["reason"] = "Another device accepted the verification.",
            }).ConfigureAwait(false);
        }
        if (!Contains(ready, "methods", SasMethod))
            throw await CancelAsync("m.unknown_method", "The other device doesn't support emoji verification.").ConfigureAwait(false);
        Logger.LogInformation("Device {OtherDevice} accepted to verify device {DeviceId}.", other.DeviceId, ownDevice);
        return other;
    }

    /// <summary>Sends an in-room verification request to another user and waits for one of their devices to accept.</summary>
    private async Task<DeviceKeys> RequestInRoomAsync()
    {
        var ownDevice = _engine.DeviceId;
        var fallbackBody = $"{_engine.CurrentUserDisplayName} is requesting to verify keys with you, " +
            "but your client does not support this method.";
        var eventId = await _room!.SendJsonEventAsync("m.room.message", new JsonObject
        {
            ["msgtype"] = "m.key.verification.request",
            ["body"] = fallbackBody,
            ["from_device"] = ownDevice,
            ["methods"] = new JsonArray(SasMethod),
            ["to"] = _otherUserId,
        }, _lifetime.Token).ConfigureAwait(false);
        _transactionId = eventId;
        _requestSent.TrySetResult();
        Logger.LogInformation("Requested emoji verification with {OtherUser} in room {RoomId} ({EventId}).",
            _otherUserId, _room.RoomId.Full, eventId);

        var (_, ready) = await ReceiveAsync("m.key.verification.ready").ConfigureAwait(false);
        var otherDeviceId = GetString(ready, "from_device");
        if (string.IsNullOrEmpty(otherDeviceId))
            throw await CancelAsync("m.invalid_message", "The ready message has no device ID.").ConfigureAwait(false);
        if (!Contains(ready, "methods", SasMethod))
            throw await CancelAsync("m.unknown_method", "The other user's client doesn't support emoji verification.").ConfigureAwait(false);
        var other = await _engine.ResolveOtherUserDeviceAsync(_otherUserId, otherDeviceId, _otherIdentity!.MasterKey, _lifetime.Token)
            .ConfigureAwait(false);
        if (other == null)
            throw await CancelAsync("m.key_mismatch", "The other user's device keys are missing or their identity changed.").ConfigureAwait(false);
        _other = other;
        Logger.LogInformation("{OtherUser} ({OtherDevice}) accepted emoji verification.", _otherUserId, other.DeviceId);
        return other;
    }

    /// <summary>Tells the requesting device that this one takes part.</summary>
    private async Task<DeviceKeys> SendReadyAsync()
    {
        var other = _other!;
        await SendAsync("m.key.verification.ready", WithSessionId(new JsonObject
        {
            ["from_device"] = _engine.DeviceId,
            ["methods"] = new JsonArray(SasMethod),
        })).ConfigureAwait(false);
        _requestSent.TrySetResult();
        Logger.LogInformation("Accepted the verification request from {OtherUser} ({OtherDevice}).", other.UserId, other.DeviceId);
        return other;
    }

    /// <summary>Checks the MACs of the other side's keys.</summary>
    private async Task VerifyMacAsync(SasKeyAgreement sas, DeviceKeys other, JsonElement content)
    {
        var info = $"MATRIX_KEY_VERIFICATION_MAC{other.UserId}{other.DeviceId}{_engine.UserId}{_engine.DeviceId}{_transactionId}";
        if (!content.TryGetProperty("mac", out var macs) || macs.ValueKind != JsonValueKind.Object)
            throw await CancelAsync("m.invalid_message", "The MAC message has no MACs.").ConfigureAwait(false);
        var keyIds = macs.EnumerateObject().Select(p => p.Name).OrderBy(id => id, StringComparer.Ordinal).ToList();
        if (!sas.VerifyMac(string.Join(',', keyIds), info + "KEY_IDS", GetString(content, "keys")))
            throw await CancelAsync("m.key_mismatch", "The other side's list of keys doesn't match.").ConfigureAwait(false);

        var deviceKeyId = $"ed25519:{other.DeviceId}";
        var expectedMasterKey = IsInRoom ? _otherIdentity!.MasterKey : _ownIdentity.MasterKey;
        var masterKeyId = $"ed25519:{expectedMasterKey}";
        if (deviceKeyId == masterKeyId)
            throw await CancelAsync("m.key_mismatch", "The other device's ID collides with a cross-signing key.").ConfigureAwait(false);
        var deviceVerified = false;
        var masterVerified = false;
        foreach (var mac in macs.EnumerateObject())
        {
            var key = mac.Name == deviceKeyId ? other.Ed25519
                : mac.Name == masterKeyId ? expectedMasterKey
                : null;
            if (key == null)
                continue;
            if (mac.Value.ValueKind != JsonValueKind.String || !sas.VerifyMac(key, info + mac.Name, mac.Value.GetString()))
                throw await CancelAsync("m.key_mismatch", "The other side's keys don't match.").ConfigureAwait(false);
            deviceVerified |= mac.Name == deviceKeyId;
            masterVerified |= mac.Name == masterKeyId;
        }
        if (IsInRoom)
        {
            if (!masterVerified)
                throw await CancelAsync("m.key_mismatch", "The other user didn't confirm their master key.").ConfigureAwait(false);
        }
        else
        {
            if (!deviceVerified)
                throw await CancelAsync("m.key_mismatch", "The other device didn't confirm its own key.").ConfigureAwait(false);
            if (_mode == VerificationMode.OwnDeviceInitiating && !masterVerified)
                throw await CancelAsync("m.key_mismatch", "The other device didn't confirm the account's master key.").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks the verified own device for the account's private cross-signing keys. Waits up to 30 seconds for the
    /// self-signing key and a few seconds more for the others. Returns what came; the other device may lack some keys,
    /// or may have signed this one itself. The engine checks them against the published keys.
    /// </summary>
    private async Task<Dictionary<string, string>> RequestSecretsAsync(DeviceKeys other)
    {
        if (_ownIdentity.SelfSigningKey == null)
            return [];
        string[] secretNames = [.. CrossSigning.SecretNames, KeyBackup.SecretName];
        var requests = secretNames.ToDictionary(_ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            name => (Name: name, Secret: new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)));
        _secretRequests = requests;
        foreach (var (requestId, request) in requests)
        {
            await _engine.SendToDeviceAsync("m.secret.request", [other], new JsonObject
            {
                ["name"] = request.Name,
                ["action"] = "request",
                ["requesting_device_id"] = _engine.DeviceId,
                ["request_id"] = requestId,
            }).ConfigureAwait(false);
        }

        try
        {
            await requests.Values.First(r => r.Name == SelfSigningSecret).Secret.Task.WaitAsync(SecretTimeout, _lifetime.Token).ConfigureAwait(false);
            await Task.WhenAll(requests.Values.Select(r => r.Secret.Task)).WaitAsync(OtherSecretsTimeout, _lifetime.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        var secrets = requests.Values.Where(r => r.Secret.Task.IsCompletedSuccessfully).ToDictionary(r => r.Name, r => r.Secret.Task.Result);
        var missing = requests.Values.Select(r => r.Name).Where(name => !secrets.ContainsKey(name)).ToList();
        if (missing.Count > 0)
            Logger.LogWarning("Device {OtherDevice} didn't send {Secrets}.", other.DeviceId, string.Join(", ", missing));
        return secrets;
    }

    private Task SendKeyAsync(SasKeyAgreement sas)
        => SendAsync("m.key.verification.key", WithSessionId(new JsonObject { ["key"] = sas.PublicKey }));

    private async Task<string> ReceiveKeyAsync()
    {
        var (_, content) = await ReceiveAsync("m.key.verification.key").ConfigureAwait(false);
        return GetString(content, "key") ?? throw await CancelAsync("m.invalid_message", "The key message has no key.").ConfigureAwait(false);
    }

    /// <summary>
    /// The next message of one of the expected types. Throws when the other side cancelled, and cancels on anything
    /// else. Answers of other devices to the request are ignored.
    /// </summary>
    private async Task<(string Type, JsonElement Content)> ReceiveAsync(params string[] expectedTypes)
    {
        while (true)
        {
            var (type, content, referenceId) = await _messages.Reader.ReadAsync(_lifetime.Token).ConfigureAwait(false);
            if (IsInRoom && referenceId != _transactionId)
                continue;
            if (type == "m.key.verification.cancel")
            {
                var code = GetString(content, "code") ?? "m.user";
                var reason = GetString(content, "reason");
                Logger.LogInformation("The other side cancelled the verification: {Code} {Reason}", code, reason);
                throw new VerificationCancelledException(code, DescribeCancel(code, reason));
            }
            if (type == "m.key.verification.ready" && _other != null && GetString(content, "from_device") != _other.DeviceId)
                continue;
            if (IsInRoom && _other != null && type == "m.key.verification.start" &&
                GetString(content, "from_device") is { } startDevice && startDevice != _other.DeviceId)
                continue;
            if (expectedTypes.Contains(type))
                return (type, content);
            throw await CancelAsync("m.unexpected_message", $"Unexpected {type}.").ConfigureAwait(false);
        }
    }

    private string DescribeCancel(string code, string? reason) => code switch
    {
        "m.user" => IsInRoom ? "The other user cancelled the verification." : "The verification was cancelled on the other device.",
        "m.timeout" => "The verification timed out.",
        "m.mismatched_sas" => IsInRoom ? "The other user reported that the emojis didn't match." : "The other device reported that the emojis don't match.",
        _ => IsInRoom ? $"The other user cancelled the verification: {reason ?? code}" : $"The other device cancelled the verification: {reason ?? code}",
    };

    /// <summary>Tells the other side and returns the exception to throw.</summary>
    private async Task<VerificationCancelledException> CancelAsync(string code, string reason)
    {
        Logger.LogWarning("Cancelling the verification with {OtherUser} ({OtherDevice}): {Code} {Reason}",
            _otherUserId, _other?.DeviceId, code, reason);
        await SendCancelAsync(code, reason).ConfigureAwait(false);
        return new VerificationCancelledException(code, reason);
    }

    private async Task SendCancelAsync(string code, string reason)
    {
        try
        {
            if (IsInRoom)
            {
                if (_transactionId == null)
                    return;
                await _room!.SendJsonEventAsync("m.key.verification.cancel", WithSessionId(new JsonObject
                {
                    ["code"] = code,
                    ["reason"] = reason,
                })).ConfigureAwait(false);
            }
            else
            {
                await _engine.SendToDeviceAsync("m.key.verification.cancel", _other is { } other ? [other] : _candidates, new JsonObject
                {
                    ["transaction_id"] = _transactionId!,
                    ["code"] = code,
                    ["reason"] = reason,
                }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (!_engine.IsShuttingDown)
                Logger.LogWarning(ex, "Could not tell the other side that the verification was cancelled.");
        }
    }

    private JsonObject WithSessionId(JsonObject content)
    {
        if (IsInRoom)
        {
            content["m.relates_to"] = new JsonObject
            {
                ["rel_type"] = "m.reference",
                ["event_id"] = _transactionId!,
            };
        }
        else
        {
            content["transaction_id"] = _transactionId!;
        }
        return content;
    }

    private Task SendAsync(string type, JsonObject content)
        => IsInRoom
            ? _room!.SendJsonEventAsync(type, content, _lifetime.Token)
            : _engine.SendToDeviceAsync(type, [_other!], content);

    private static bool Contains(JsonElement content, string property, string value)
        => content.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array &&
           values.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == value);

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
