# End-to-end encryption

> [!WARNING]
> The encryption code was written by AI, from the Matrix specification. It has been tested locally against a Synapse server and against matrix-rust-sdk, the SDK behind Element X.
> I personally do not use encrypted rooms, so my testing is limited.

RSMatrix implements Olm and Megolm in C#, with no native libraries.

## Requirements

Encryption needs a store directory, where the device keeps its keys. Without one, encrypted messages are ignored and sending to encrypted rooms throws.
Encrypted rooms only work between devices verified with the account's encryption keys (cross-signing).
`client.EncryptionState` tells where the client currently stands:

- `NoStore`: no store directory, no encryption (we have to store the keys somewhere).
- `AccountNotSetUp`: the account has no encryption keys yet. `SetUpEncryptionAsync()` to create them (careful, this returns the generated recovery key!).
- `DeviceNotVerified`: the account has keys, but this device isn't verified with them.
- `Operational`: encrypted rooms work.

## Verifying a new device

With the recovery key, when logging in or later:

```cs
await using MatrixClient client = await MatrixClient.LoginAsync(userId, password, cancellationToken,
    storeDirectory: store, recoveryKey: Environment.GetEnvironmentVariable("MATRIX_RECOVERY_KEY"));

await client.VerifyWithRecoveryKeyAsync(recoveryKey);
```

Or from another verified device of the account, like Element, by comparing emojis:

```cs
await using DeviceVerification verification = await client.RequestDeviceVerificationAsync(cancellationToken);
IReadOnlyList<VerificationEmoji> emojis = await verification.GetEmojisAsync(cancellationToken);
// Show the emojis; if the user says they match the other device's:
await verification.ConfirmAsync(cancellationToken);
```

## Verifying another device

```cs
case Request { Value: DeviceVerificationRequest request }:
    // request.DeviceId, request.DeviceName; request.Expired fires when the question goes away unanswered
    await using (DeviceVerification verification = await request.AcceptAsync(cancellationToken))
    {
        IReadOnlyList<VerificationEmoji> emojis = await verification.GetEmojisAsync(cancellationToken);
        // Show the emojis; if the user says they match the other device's:
        await verification.ConfirmAsync(cancellationToken);
    }
    break;
```

If the recovery key is lost and no verified device is left, `ResetEncryptionAsync(password)` replaces the account's keys and returns a new recovery key. Other devices then need to be verified again, and other users see that the keys changed.

When another client sets up or resets the account's encryption, `client.Updates` reports `EncryptionChanged` with the new state.

`ClientIssue` updates report what goes wrong while the client keeps running: messages it could not decrypt, devices that can't read our encrypted messages, and changed identities of other users.

## Not supported

- A new device can't read messages from before it was verified (Key backup on the server is not supported).
- Asking other devices for missing message keys.
- Verifying other users. When someone's keys change, we report an issue through the Updates channel once.
