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

    /// <summary>This device is verified: encrypted rooms work.</summary>
    Operational
}
