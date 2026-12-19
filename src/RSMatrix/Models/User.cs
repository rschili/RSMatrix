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
    public Presence? Presence { get; internal set; }
    /// <summary>A text the user set to go with their presence, like "lunch".</summary>
    public string? StatusMessage { get; internal set; }
    /// <summary>The server considers the user active right now; treat them as active regardless of <see cref="LastActiveAt"/>.</summary>
    public bool? CurrentlyActive { get; internal set; }
    /// <summary>When the user was last active, as of the last presence the client received. Not updated in between.</summary>
    public DateTimeOffset? LastActiveAt { get; internal set; }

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
