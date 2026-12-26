namespace RSMatrix.Models;

public sealed class User
{
    private readonly MatrixClient? _client;

    internal User(MatrixId userId, MatrixClient? client = null)
    {
        UserId = userId;
        _client = client;
    }

    public MatrixId UserId { get; }
    public string? AvatarUrl { get; internal set; }
    /// <summary>The name from the user's profile, or null when the client hasn't received one.</summary>
    public string? ProfileName { get; internal set; }

    /// <summary>The name to show: the profile name, or the user ID without the server.</summary>
    public string DisplayName => ProfileName ?? UserId.Localpart.ToString();

    /// <summary>
    /// Whether the user is online, away or offline, as the server reported last. Null until the client received it, and
    /// always null without <see cref="OptionalUpdates.Presence"/>. Changes come as <see cref="PresenceChanged"/>.
    /// </summary>
    public Presence? Presence => _presence?.State;
    /// <summary>A text the user set to go with their presence, like "lunch".</summary>
    public string? StatusMessage => _presence?.StatusMessage;
    /// <summary>The server considers the user active right now; treat them as active regardless of <see cref="LastActiveAt"/>.</summary>
    public bool? CurrentlyActive => _presence?.CurrentlyActive;
    /// <summary>When the user was last active, as of the last presence the client received. Not updated in between.</summary>
    public DateTimeOffset? LastActiveAt => _presence?.LastActiveAt;

    private sealed record PresenceSnapshot(Presence State, string? StatusMessage, bool? CurrentlyActive, DateTimeOffset? LastActiveAt);
    private volatile PresenceSnapshot? _presence;

    internal bool UpdatePresence(Presence state, string? statusMessage, bool? currentlyActive, long? lastActiveAgo)
    {
        var previous = _presence;
        var lastActiveAt = lastActiveAgo is >= 0 and <= MatrixClient.MaxLastActiveAgoMs and var ago
            ? DateTimeOffset.UtcNow.AddMilliseconds(-ago) : previous?.LastActiveAt;
        _presence = new(state, statusMessage, currentlyActive, lastActiveAt);
        return previous == null || previous.State != state || previous.StatusMessage != statusMessage || previous.CurrentlyActive != currentlyActive;
    }

    /// <summary>
    /// Whether this account's user-signing key has signed the user's current cross-signing master key (or, for
    /// <see cref="MatrixClient.CurrentUser"/>, whether this device is <see cref="EncryptionState.Operational"/>).
    /// Changes come as <see cref="UserEncryptionChanged"/>.
    /// </summary>
    public bool IsVerified { get; internal set; }

    /// <summary>
    /// Active encryption warning for this user (for example, their cross-signing identity changed), persisted across
    /// restarts until resolved or <see cref="AcceptEncryptionChangeAsync"/> is called. Null when nothing needs
    /// attention. Changes come as <see cref="UserEncryptionChanged"/>.
    /// </summary>
    public UserEncryptionNotice? EncryptionNotice { get; internal set; }

    /// <summary>
    /// Accepts the user's current encryption keys, clearing <see cref="EncryptionNotice"/> and persisting the new keys
    /// so the notice stays cleared across restarts. For a previously verified user this drops them back to unverified
    /// and resumes sharing room keys with their devices. Does nothing when there is no active notice.
    /// </summary>
    public Task AcceptEncryptionChangeAsync(CancellationToken cancellationToken = default)
        => _client?.AcceptUserEncryptionChangeAsync(this, cancellationToken) ?? Task.CompletedTask;

    public override string ToString() => DisplayName;
}
