namespace RSMatrix.Models;

/// <summary>Why a user's encryption state needs attention.</summary>
public enum UserEncryptionNoticeKind
{
    /// <summary>
    /// The user's published master cross-signing key changed from the one previously seen, or was removed.
    /// Usually they reset their encryption; rarely a server may have swapped their keys.
    /// </summary>
    IdentityChanged,

    /// <summary>
    /// A user you previously verified now publishes a different master cross-signing key, or none.
    /// Re-verify them to confirm the new keys, or accept the change to treat them as unverified.
    /// </summary>
    VerifiedIdentityChanged,

    /// <summary>
    /// One or more of the user's known devices reappeared with a different Ed25519 signing key.
    /// Those devices are ignored for encrypted messages until accepted or replaced.
    /// </summary>
    DeviceKeyChanged
}

/// <summary>An active encryption warning on a <see cref="User"/>, persisted until resolved or accepted.</summary>
public sealed record UserEncryptionNotice(UserEncryptionNoticeKind Kind, string Message);
