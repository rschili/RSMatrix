# End-to-end encryption

RSMatrix implements the Olm and Megolm protocols in pure C# with no native dependencies. Cryptographic primitives (AES, SHA-256, HKDF, HMAC, Curve25519, Ed25519) come from .NET's `System.Security.Cryptography` and `BouncyCastle.Cryptography`.


> [!NOTE]
> This implementation has not undergone an independent third-party security audit. It is verified by unit tests, integration tests against Synapse, and live interop tests against `matrix-rust-sdk` (the SDK behind Element X) on every pull request. If you require an independently audited cryptographic stack, prefer a client built on [vodozemac](https://github.com/matrix-org/vodozemac).

## Why pure C# instead of vodozemac

[vodozemac](https://github.com/matrix-org/vodozemac) is Matrix's reference Olm/Megolm library, written in Rust and independently audited. Wrapping it for .NET would require maintaining FFI bindings (no maintained .NET bindings exist today) and cross-compiling native binaries for every OS and architecture.

Implementing the protocol layer in pure C# keeps RSMatrix a single managed NuGet package with zero native packaging overhead. I chose that approach.

## Requirements

Encryption needs a store directory, where the device keeps its keys. Without one, encrypted messages are ignored and sending to encrypted rooms throws.
Encrypted rooms only work between devices verified with the account's encryption keys (cross-signing).
`client.EncryptionState` tells where the client currently stands:

- `NoStore`: no store directory, no encryption (we have to store the keys somewhere).
- `AccountNotSetUp`: the account has no encryption keys yet. `SetUpEncryptionAsync()` creates them along with a server-side key backup and returns the generated recovery key.
- `DeviceNotVerified`: the account has keys, but this device isn't verified with them.
- `IdentityChanged`: this device was verified, but the account's keys on the server were replaced. If you did that on another device, verify this one again. If not, reset encryption.
- `Operational`: encrypted rooms work.

## Key backup and recovery keys

`SetUpEncryptionAsync()` and `ResetEncryptionAsync(password)` set up a server-side key backup (`m.megolm_backup.v1.curve25519-aes-sha2`). Verified devices upload new room keys in batches, and a newly verified device restores older keys from the backup automatically after verification, so it can read messages from before it signed in.

Some accounts created in other clients have cross-signing keys without a recovery key. `client.HasRecoveryKey` tells whether one exists, and `client.CreateRecoveryKeyAsync()` creates or replaces the recovery key on a verified device without resetting the account's keys or losing history.

If the recovery key is lost and no verified device is left, the account's keys and server backup can be replaced, which returns a new recovery key. Servers that manage accounts in the browser (`client.ManagesAccountInBrowser`) ask the user to confirm there; others ask for the password:

```cs
string recoveryKey;
if (client.ManagesAccountInBrowser)
{
    var reset = await client.StartEncryptionResetAsync(cancellationToken);
    if (reset.ApprovalUrl is { } url)
        OpenInBrowser(url);
    recoveryKey = await reset.CompleteAsync(cancellationToken);
}
else
    recoveryKey = await client.ResetEncryptionAsync(password, cancellationToken);
```

Other devices then need to be verified again, and other users see that the keys changed.

## Verifying a new device

With the recovery key, when logging in or later:

```cs
await using MatrixClient client = await MatrixClient.LoginAsync(userId, password,
    storeDirectory: store, recoveryKey: Environment.GetEnvironmentVariable("MATRIX_RECOVERY_KEY"),
    cancellationToken: cancellationToken);

await client.VerifyWithRecoveryKeyAsync(recoveryKey);
```

Or from another verified device of the account, like Element, by comparing emojis:

```cs
await using EmojiVerification verification = await client.RequestDeviceVerificationAsync(cancellationToken);
IReadOnlyList<VerificationEmoji> emojis = await verification.GetEmojisAsync(cancellationToken);
// Show the emojis; if the user says they match the other device's:
await verification.ConfirmAsync(cancellationToken);
```

## Verifying another device

```cs
case Request { Value: DeviceVerificationRequest request }:
    // request.DeviceId, request.DeviceName; request.Expired fires when the question goes away unanswered
    await using (EmojiVerification verification = await request.AcceptAsync(cancellationToken))
    {
        IReadOnlyList<VerificationEmoji> emojis = await verification.GetEmojisAsync(cancellationToken);
        // Show the emojis; if the user says they match the other device's:
        await verification.ConfirmAsync(cancellationToken);
    }
    break;
```

## Verifying other users

Comparing emojis with someone else confirms that their encryption keys really belong to them. It works like verifying a device:

```cs
await using EmojiVerification verification = await client.VerifyUserAsync(user.UserId, cancellationToken);
```

Their requests arrive as `UserVerificationRequest` in `client.Updates`. `user.IsVerified` tells whether someone is verified.

When someone's keys change, `user.EncryptionNotice` describes it and `client.Updates` reports `UserEncryptionChanged`. If the user was verified before, their devices can't read our new messages until you verify them again or call `user.AcceptEncryptionChangeAsync()`.

## Updates

When another client sets up or resets the account's encryption, `client.Updates` reports `EncryptionChanged` with the new state.

`ClientIssue` updates report what goes wrong while the client keeps running: messages it could not decrypt and devices that can't read our encrypted messages.

## Not supported

- Asking other devices for missing message keys.
- Sharing room history with newly invited users (`m.room_key_bundle`).
