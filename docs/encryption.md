# End-to-end encryption

RSMatrix uses the same [message APIs](sdk.md#rooms-and-messages) in encrypted and unencrypted rooms. Once you've verified your device, the SDK takes care of exchanging room keys, encrypting outgoing messages and decrypting incoming ones. A bot that only uses unencrypted rooms can skip setup entirely.

> [!NOTE]
> This implementation has not undergone an independent third-party security audit. It is verified by unit tests, integration tests against Synapse, and live interop tests against `matrix-rust-sdk` (the SDK behind Element X) on every pull request. If you require an independently audited cryptographic stack, prefer a client built on [vodozemac](https://github.com/matrix-org/vodozemac).

## Verifying devices and people

Your account has one encryption identity, and each device has its own keys. "Verifying" can mean two different things in Matrix:

| | Verifying a device | Verifying a person |
| --- | --- | --- |
| Confirms that | a device belongs to an account | an account's encryption identity belongs to the person you know |
| Who does it | Everyone, for their own devices | Two people, with each other |
| When | On every new device | Optional, if you want to be sure who you're talking to |
| How | [Recovery key](#verifying-with-the-recovery-key) or [comparing emojis with another device](#verifying-with-another-device-requires-ui) | [Comparing emojis with the person](#verifying-another-person) |

Verifying a device links its keys to the account's identity, which is called cross-signing. RSMatrix only exchanges encrypted messages with verified devices. If someone in the room hasn't verified one of their devices:

- That device can't read your messages. RSMatrix doesn't share the key with it and reports a `ClientIssue` with `RoomKeyNotShared`.
- You don't receive messages from that device. RSMatrix reports a `ClientIssue` with `DecryptionFailed` instead.

You can chat with someone without ever verifying them as a person.

## Setting up your device

Using encryption requires a `storeDirectory` when [signing in](sdk.md#logging-in). It holds the device's keys unencrypted, so protect it like a password file. On subsequent starts, [resume the stored session](sdk.md#reconnecting-and-resuming) to keep the same device and its keys.

After login or resume, `client.EncryptionState` indicates the current status:

| State | Next step |
| --- | --- |
| `Operational` | You're ready to send and receive encrypted messages. |
| `AccountNotSetUp` | Call `client.SetUpEncryptionAsync()` once. It creates the account's encryption identity and key backup, verifies this device and returns a recovery key. Save it somewhere safe. |
| `DeviceNotVerified` | Verify it [with the recovery key](#verifying-with-the-recovery-key) or [with another device](#verifying-with-another-device-requires-ui). |
| `IdentityChanged` | The account's encryption keys changed. If you reset them elsewhere, verify this device again. If the change was unexpected, investigate before trusting the new keys. |
| `NoStore` | Sign in with a store directory. Without one, RSMatrix ignores encrypted messages and sending to encrypted rooms throws. |

### Verifying with the recovery key

This works without UI, so a bot can verify its device at login. The recovery key is obtained during the initial encryption setup.
Here's how to sign in with a password the first time and resume on subsequent starts:

```cs
var session = MatrixClient.GetStoredSession(store, userId);
var recoveryKey = Environment.GetEnvironmentVariable("MATRIX_RECOVERY_KEY");
await using MatrixClient client = session != null
    ? await MatrixClient.ResumeAsync(session, recoveryKey: recoveryKey, cancellationToken: cancellationToken)
    : await MatrixClient.LoginAsync(userId, password, storeDirectory: store,
        recoveryKey: recoveryKey, cancellationToken: cancellationToken);
```

If the bot depends on encrypted rooms, check `client.EncryptionState == EncryptionState.Operational` before starting its [message loop](sdk.md#updates).

An interactive client can ask for the key after login and call `await client.VerifyWithRecoveryKeyAsync(recoveryKey, cancellationToken)`.

### Verifying with another device (requires UI)

If you have another verified device, you can compare emojis. Start the comparison on the new device:

```cs
await using var verification = await client.RequestDeviceVerificationAsync(cancellationToken);
var emojis = await verification.GetEmojisAsync(cancellationToken);
if (await UserConfirmsMatchAsync(emojis))
    await verification.ConfirmAsync(cancellationToken);
```

`UserConfirmsMatchAsync` is a placeholder for your UI. Show the seven emojis in order and ask the user to compare them on both devices. Dispose an unfinished verification to cancel.

On the verified device, `client.Updates` delivers a `Request` containing a `DeviceVerificationRequest`. Show `DeviceName` and `DeviceId` so the user can recognize the new device. If they accept, `await request.AcceptAsync(cancellationToken)` returns an `EmojiVerification` for the same comparison. If they decline, call `request.DeclineAsync()`. `request.Expired` is a `CancellationToken` that fires when the request is no longer valid.

## Backup and recovery

When you sign in on a new device, the homeserver can send you older messages, but you need the room keys to read them. Once you verify the new device, RSMatrix automatically restores the keys available in your account's encrypted **room key backup** on the homeserver. This needs the backup key, which comes with the recovery key or from the device you compared emojis with.

### Is this device backing up room keys?

As you chat, your device creates and receives new room keys. If the only copy of a key is on a device you lose, you also lose access to the messages encrypted with it.

Use `client.KeyBackupState` to show whether this device is uploading new keys to the backup:

- `Active`: RSMatrix uploads new room keys in batches. Some keys may still be waiting for upload.
- `Disabled`: uploads are turned off in the account's settings.
- `None`: this device has no active backup. It may still need verification, the other device may not have sent the backup key during verification, or the account may have no backup on the server.
- `Mismatched`: the server's current backup doesn't match the backup key on this device. RSMatrix won't upload to it or restore from it.

A mismatch can happen if another client replaced the backup. Before offering to replace it again, explain that the new backup can only include room keys available on this device.

### Creating or replacing a recovery key

The **recovery key** lets you regain access to the account's encryption identity and backup if you lose your last verified device. `client.HasRecoveryKey` tells you whether the account has one. Some clients let you set up encryption without one.

On a verified device that holds the account's signing keys, `await client.CreateRecoveryKeyAsync(cancellationToken)` creates or replaces the recovery key without changing your identity. It keeps the existing backup if this device can use it. Otherwise it creates a new one. Save the returned recovery key.

### Resetting encryption

If you've lost the recovery key and have no verified device left, you can start over. A reset replaces the account's encryption identity and backup. It can't recover missing room keys. Other devices will need verification again, and other users will see that your identity changed.

The server asks you to confirm the reset in a browser or with your password. Save the new recovery key returned by either method:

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

## Checking an individual message

`room.IsEncrypted` describes the room. `message.IsEncrypted` tells you whether the original message arrived encrypted.
For a message from sync or history, `message.EncryptionSource` provides additional details:

| Source | What this device knows |
| --- | --- |
| `Unencrypted` | The message arrived in plaintext. This can happen even in an encrypted room. |
| `SenderDevice` | This device created the session or received its key directly from the sender's verified device. |
| `KeyBackup` | This device needed a restored key for the original message or its displayed edit and couldn't independently confirm the sender. |
| `Redacted` | The encrypted message arrived already deleted. There was no content to decrypt. |

Your laptop might report `SenderDevice` while a new phone reports `KeyBackup` for the same message.

Anyone with the public backup key, including the homeserver, can create backup entries. A malicious homeserver could therefore forge messages that appear to come from another user. This is why we distinguish `KeyBackup` from `SenderDevice`.

Verifying the person won't change `KeyBackup` to `SenderDevice`. If the sender's verified device later shares the same session directly, RSMatrix can confirm the sender on subsequent decryptions. Older history may keep `KeyBackup` indefinitely.

A bot might accept a command only from specific user IDs and require `SenderDevice` as evidence that the message came from one of that account's devices.

## Verifying another person

Comparing emojis with another person confirms that the encryption identity you see belongs to them. Start the comparison in a direct chat:

```cs
await using var verification = await client.VerifyUserAsync(user.UserId, cancellationToken);
```

Use the same emoji comparison as [for devices](#verifying-with-another-device-requires-ui). Incoming requests arrive as `UserVerificationRequest`. Once both sides confirm, `user.IsVerified` becomes true.

If the person's identity changes, `user.EncryptionNotice` explains what happened. How you handle it depends on whether you verified them before:

- `IdentityChanged`: you can verify them directly or acknowledge an expected change with `user.AcceptEncryptionChangeAsync()`.
- `VerifiedIdentityChanged`: RSMatrix withholds new room keys from their devices. Check the change with the person first. Calling `user.AcceptEncryptionChangeAsync()` resumes key sharing and reverts that user to unverified. You can then verify them again.

## Handling updates

Read the current values at startup and refresh them when these [updates](sdk.md#updates) arrive:

| Update | What to refresh |
| --- | --- |
| `EncryptionChanged` | `client.EncryptionState` and `client.KeyBackupState`. A backup change alone can trigger this update. |
| `UserEncryptionChanged` | `IsVerified` and `EncryptionNotice` on the updated user. |

`ClientIssue` reports individual delivery problems while the client keeps running. `DecryptionFailed` means the SDK couldn't deliver a message. `RoomKeyNotShared` means a particular device didn't receive a room key. Other devices may still be able to read the message.

## Implementation and limitations

RSMatrix doesn't request missing room keys from other devices or share room history with newly invited users (`m.room_key_bundle`). It uses `m.megolm_backup.v1.curve25519-aes-sha2` for server-side key backups.

RSMatrix implements the Olm and Megolm protocols in pure C# with no native dependencies. Cryptographic primitives (AES, SHA-256, HKDF, HMAC, Curve25519, Ed25519) come from .NET's `System.Security.Cryptography` and `BouncyCastle.Cryptography`.

I chose C# to keep RSMatrix a single managed NuGet package. Using [vodozemac](https://github.com/matrix-org/vodozemac), Matrix's reference implementation in Rust, would require maintaining .NET bindings and shipping native binaries for each supported platform.
