using RSMatrix.Crypto;
using RSMatrix.Http;

namespace RSMatrix.Models;

/// <summary>
/// Something that waits for an answer from the user. Ignoring a request means doing nothing; requests the server still
/// holds, like invites, come again with the first sync of the next session. Switch over the kinds in a method of its own;
/// a switch expression over a request gets a compiler warning when a new kind is added.
/// </summary>
public union Request(RoomInvite, DeviceVerificationRequest, UserVerificationRequest, JoinRequest)
{
    public RoomUser From => Case.From;

    public Task DeclineAsync(string? reason = null, CancellationToken cancellationToken = default)
        => Case.DeclineAsync(reason, cancellationToken);

    private IRequest Case => (IRequest)Value!;
}

internal interface IRequest
{
    RoomUser From { get; }
    Task DeclineAsync(string? reason, CancellationToken cancellationToken);
}

/// <summary>
/// An invite to a room. The details come from the invite preview the inviter's server sends, since the room isn't joined
/// yet. Once joined, the room comes as <see cref="RoomChanged"/> like any other join.
/// </summary>
public sealed class RoomInvite : IRequest
{
    private readonly MatrixClient _client;

    internal RoomInvite(MatrixClient client, MatrixId roomId, RoomUser from, string? name, string? topic, string? avatarUrl,
        MatrixId? canonicalAlias, bool isDirect, bool isEncrypted, bool isSpace = false)
    {
        _client = client;
        RoomId = roomId;
        From = from;
        Name = name;
        Topic = topic;
        AvatarUrl = avatarUrl;
        CanonicalAlias = canonicalAlias;
        IsDirect = isDirect;
        IsEncrypted = isEncrypted;
        IsSpace = isSpace;
        DisplayName = name ?? canonicalAlias?.Full ?? from.DisplayName;
    }

    /// <summary>The user who sent the invite, with the name and avatar they have in the room.</summary>
    public RoomUser From { get; }
    public MatrixId RoomId { get; }

    /// <summary>The name to show: the room's name, else its alias, else the inviter's name, since direct chats have no name.</summary>
    public string DisplayName { get; }
    public string? Name { get; }
    public string? Topic { get; }
    /// <summary>The room's avatar as an mxc:// URI.</summary>
    public string? AvatarUrl { get; }
    public MatrixId? CanonicalAlias { get; }
    /// <summary>Whether the inviter marked this as a direct chat.</summary>
    public bool IsDirect { get; }
    public bool IsEncrypted { get; }
    /// <summary>Whether the invite is to a space. Accepting it joins the space, which then shows up in <see cref="MatrixClient.Spaces"/>.</summary>
    public bool IsSpace { get; }

    /// <summary>Joins the room. A direct chat is also recorded as one, see <see cref="Room.IsDirect"/>.</summary>
    public async Task AcceptAsync(CancellationToken cancellationToken = default)
    {
        await MatrixHelper.PostJoinRoomAsync(_client.HttpClientParameters, RoomId, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (IsDirect)
            await _client.AddDirectRoomAsync(From.User.UserId, RoomId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Rejects the invite. The reason is shown to the inviter.</summary>
    public Task DeclineAsync(string? reason = null, CancellationToken cancellationToken = default)
        => MatrixHelper.PostLeaveRoomAsync(_client.HttpClientParameters, RoomId, reason, cancellationToken);

    public override string ToString() => $"Invite to {DisplayName} from {From}";
}

/// <summary>
/// Another device of the account, usually a new login, asks this one to verify it by comparing emojis. Once the user
/// confirmed that the emojis match, this device signs the other one and hands it the account's private cross-signing
/// keys. Only comes when this device holds those keys and no other verification runs.
/// </summary>
public sealed class DeviceVerificationRequest : IRequest
{
    private readonly EncryptionEngine _engine;
    private readonly CancellationTokenSource _expiry;

    internal DeviceVerificationRequest(EncryptionEngine engine, RoomUser from, DeviceKeys device, string transactionId,
        TimeSpan lifetime, CancellationToken clientLifetime)
    {
        _engine = engine;
        From = from;
        Device = device;
        TransactionId = transactionId;
        _expiry = CancellationTokenSource.CreateLinkedTokenSource(clientLifetime);
        _expiry.CancelAfter(lifetime);
    }

    /// <summary>The current user; the request comes from another of their devices.</summary>
    public RoomUser From { get; }
    public string DeviceId => Device.DeviceId;
    /// <summary>The name the other device gave itself, if any.</summary>
    public string? DeviceName => Device.DisplayName;

    /// <summary>
    /// Fires when the request can no longer be accepted: the other device withdrew it, another device of the account
    /// accepted it, or nobody answered within two minutes. Hide the question then. Doesn't fire after an answer.
    /// </summary>
    public CancellationToken Expired => _expiry.Token;

    internal DeviceKeys Device { get; }
    internal string TransactionId { get; }

    /// <summary>
    /// Tells the other device that this one takes part, and returns the verification to compare the emojis with.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request expired, or another verification runs.</exception>
    public Task<EmojiVerification> AcceptAsync(CancellationToken cancellationToken = default)
        => _engine.AcceptVerificationRequestAsync(this, cancellationToken);

    /// <summary>Tells the other device that the user declined.</summary>
    public Task DeclineAsync(string? reason = null, CancellationToken cancellationToken = default)
        => _engine.DeclineVerificationRequestAsync(this, reason, cancellationToken);

    internal void Expire() => _expiry.Cancel();

    /// <summary>After an answer, the request no longer expires.</summary>
    internal void StopExpiry() => _expiry.CancelAfter(Timeout.InfiniteTimeSpan);

    public override string ToString() => $"Verification request from device {DeviceId}";
}

/// <summary>
/// Another user asks to confirm encryption identities by comparing emojis in a shared room. Once both users confirm
/// that the emojis match, this device signs the other user's master key with the account's user-signing key.
/// Only comes when this device holds that key and no other verification runs.
/// </summary>
public sealed class UserVerificationRequest : IRequest
{
    private readonly EncryptionEngine _engine;
    private readonly CancellationTokenSource _expiry;

    internal UserVerificationRequest(EncryptionEngine engine, Room room, RoomUser from, DeviceKeys device,
        UserIdentity otherIdentity, string requestEventId, TimeSpan lifetime, CancellationToken clientLifetime)
    {
        _engine = engine;
        Room = room;
        From = from;
        Device = device;
        OtherIdentity = otherIdentity;
        RequestEventId = requestEventId;
        _expiry = CancellationTokenSource.CreateLinkedTokenSource(clientLifetime);
        _expiry.CancelAfter(lifetime);
    }

    /// <summary>The user who requested verification.</summary>
    public RoomUser From { get; }

    /// <summary>The room where the verification request arrived.</summary>
    public Room Room { get; }

    /// <summary>
    /// Fires when the request can no longer be accepted: the other user withdrew it, another device of this account
    /// answered it, or nobody answered in time. Hide the prompt then. Doesn't fire after an answer.
    /// </summary>
    public CancellationToken Expired => _expiry.Token;

    internal DeviceKeys Device { get; }
    internal UserIdentity OtherIdentity { get; }
    internal string RequestEventId { get; }

    /// <summary>
    /// Tells the other user that this device takes part, and returns the verification to compare emojis with.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request expired, or another verification runs.</exception>
    public Task<EmojiVerification> AcceptAsync(CancellationToken cancellationToken = default)
        => _engine.AcceptUserVerificationRequestAsync(this, cancellationToken);

    /// <summary>Tells the other user that the request was declined.</summary>
    public Task DeclineAsync(string? reason = null, CancellationToken cancellationToken = default)
        => _engine.DeclineUserVerificationRequestAsync(this, reason, cancellationToken);

    internal void Expire() => _expiry.Cancel();

    /// <summary>After an answer, the request no longer expires.</summary>
    internal void StopExpiry() => _expiry.CancelAfter(Timeout.InfiniteTimeSpan);

    public override string ToString() => $"Verification request from {From}";
}

/// <summary>
/// Someone knocked on a room. Accepting invites them; declining kicks them so the knock is withdrawn.
/// The sync reports requests to users who may both invite and kick the person.
/// </summary>
public sealed class JoinRequest : IRequest
{
    internal JoinRequest(Room room, RoomUser from, string? reason)
    {
        Room = room;
        From = from;
        Reason = reason;
    }

    public Room Room { get; }

    /// <summary>The user who asked to join, with the name and picture they sent with the knock.</summary>
    public RoomUser From { get; }

    /// <summary>The optional message the user included with their request.</summary>
    public string? Reason { get; }

    /// <summary>Accepts the request by inviting the user to the room.</summary>
    public Task AcceptAsync(CancellationToken cancellationToken = default)
        => Room.InviteAsync(From.User.UserId, cancellationToken: cancellationToken);

    /// <summary>Declines the request by kicking the user from the knock state.</summary>
    public Task DeclineAsync(string? reason = null, CancellationToken cancellationToken = default)
        => Room.KickAsync(From.User.UserId, reason, cancellationToken);

    public override string ToString() => $"Join request for {Room.DisplayName} from {From}";
}
