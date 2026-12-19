namespace RSMatrix.Models;

/// <summary>
/// Whether this client can read and send in encrypted rooms, and what's missing if not. See
/// <see cref="MatrixClient.EncryptionState"/>. Changes that another client makes come as <see cref="EncryptionChanged"/>.
/// </summary>
public enum EncryptionState
{
    /// <summary>
    /// The client was logged in without a store directory, so it has no encryption keys. Encrypted messages are ignored
    /// and sending to encrypted rooms throws. Other clients don't count this device as unverified.
    /// </summary>
    NoStore,

    /// <summary>
    /// The account has no encryption keys yet. <see cref="MatrixClient.SetUpEncryptionAsync"/> creates them. Until
    /// then this device publishes no keys, so other clients don't count it as unverified.
    /// </summary>
    AccountNotSetUp,

    /// <summary>
    /// The account has encryption keys, but this device isn't verified with them. Clients that follow the spec won't
    /// share keys with it or show its encrypted messages. <see cref="MatrixClient.VerifyWithRecoveryKeyAsync"/> verifies
    /// it; <see cref="MatrixClient.ResetEncryptionAsync"/> replaces the account's keys when the recovery key is lost.
    /// Until one of these or <see cref="MatrixClient.RequestDeviceVerificationAsync"/> runs, this device publishes no keys.
    /// </summary>
    DeviceNotVerified,

    /// <summary>
    /// This device was previously verified, and the account's published cross-signing identity on the server changed.
    /// Verify this device with the new recovery key or another verified device if you reset encryption elsewhere, or
    /// reset encryption if not.
    /// </summary>
    IdentityChanged,

    /// <summary>This device is verified: encrypted rooms work.</summary>
    Operational
}

/// <summary>Health of the account's server-side room key backup from this device's point of view.</summary>
public enum KeyBackupState
{
    /// <summary>No server key backup is active (no store, device not verified, no backup key, or no backup on the server).</summary>
    None,

    /// <summary>The server's key backup matches this device's backup key and is in use.</summary>
    Active,

    /// <summary>The account's <c>m.key_backup</c> preference turned server key backup off.</summary>
    Disabled,

    /// <summary>
    /// The server advertises a key backup whose public key doesn't match this device's backup key. This device will not
    /// upload keys to it or restore keys from it.
    /// </summary>
    Mismatched
}
