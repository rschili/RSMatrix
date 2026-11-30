# RSMatrix

## Scope

For now this is just a little sideproject to support the matrix.org chat protocol in .NET.
I tried several libraries and got none of them to work as they were all still in beta or abandoned.

The first goal was to have a simple text client which can retrieve and send text messages for Chatbot development.
It slowly grows towards a full client implementation.

I'm trying to keep it as simple as possible without sacrificing essential features.
Trying to find the sweet spot between being too simple, or too complicated. Imho the matrix protocol itself is quite complex and has a ton of things to consider.

RSMatrix is text-only. It does not support voice or video calls, and there are no plans to add them.
The SDK was written and checked against the [Matrix Client-Server API spec version **1.19**](https://spec.matrix.org/v1.19/client-server-api/).

## Usage

Check the github repository for a minimalistic [console example](https://github.com/rschili/RSMatrix/blob/main/src/RSMatrix.Console/Program.cs).
Here is the basic usage:

```cs
await using MatrixClient client = await MatrixClient.LoginAsync(userId, password, cancellationToken,
    deviceId: "MYBOT");
```

Without a `homeserver` URL, the client looks it up through the `.well-known` file of the user ID's domain.
`LoginAsync` and `ResumeAsync` return after the first sync, so `client.Rooms` is filled.
A bot that doesn't need read receipts, typing or presence can pass `optionalUpdates: OptionalUpdates.None`, so the server leaves them out of the sync.

To handle incoming updates:
I arrived at a central unbounded channel `client.Updates` for everything (new messages, edits, deletions, reactions and issues...).
Found that it fits matrix's model best. The sync doesn't wait for it, your handlers can be slow without affecting the sync loop. Just make sure the code keeps up with the amount of incoming updates.

This uses C# 15 unions, I found they make switching or filtering on one kind of update the most convenient and type-safe. For example a `switch` that misses a kind gets a compiler warning.

```cs
await foreach (var update in client.Updates.ReadAllAsync(cancellationToken))
{
    if (update is NewMessage { Message: { Kind: MessageKind.Text, IsOwn: false } message } &&
        message.Body.Equals("ping", StringComparison.OrdinalIgnoreCase))
        await message.ReplyAsync("pong!");
}
```

A `Message` holds the snapshot of a message at the time the event occurred.

Things that need a response like room invites also come though this same channel as a `Request`.
It makes sense to handle requests in their own method, so the update loop stays short.

```cs
// in the update loop
case Request request:
    await HandleRequestAsync(request);
    break;

Task HandleRequestAsync(Request request) => request switch
{
    RoomInvite invite when invite.From.User.UserId.Full == ownerId => invite.AcceptAsync(),
    RoomInvite invite => invite.DeclineAsync("I only join rooms my owner invites me to."),
};
```

`room.GetMessagesAsync(limit, before)` returns older messages, oldest first. Matrix servers don't send reactions along with a message, so a message loaded on its own, like a reply target, may miss some. `message.HasAllReactions` indicates that state, `message.GetReactionsAsync()` fetches them from the server, which needs an extra request.


The cancellation token cancels logging in or resuming.
To stop the sync, dispose the client. That stops sync, waits until it has ended and completes `client.Updates`. If the session ends with an error, reading `client.Updates` throws it.

## Reconnecting and resuming

Once the client has logged in, it retries network errors, unavailable servers and rate limits until it is disposed. Before the login, `LoginAsync` throws on these errors instead, because they more likely point to a wrong configuration.

Instead of logging in every time and replacing the earlier sessions, you probably want to resume instead.
To do that, a storage for the session data is needed:

```cs
string store = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mybot", "matrix");
var session = MatrixClient.GetStoredSession(store, userId);
await using MatrixClient client = session != null
    ? await MatrixClient.ResumeAsync(session, cancellationToken)
    : await MatrixClient.LoginAsync(userId, password, cancellationToken, storeDirectory: store);
```

`ResumeAsync` continues at the stored sync position, so messages sent while the client was offline are delivered after resuming.
The store holds one session per user: the access token, the sync position and the device's encryption keys, as unencrypted files, protect the directory like a password file.

## Issues and health

`ClientIssue` updates report problems the client keeps running through: messages it could not decrypt, devices that can't read our encrypted messages, a device the account's identity hasn't signed, and changed identities of other users.

```cs
if (update is ClientIssue issue)
    logger.LogWarning("{Issue}", issue);
```

For troubleshooting, set the environment variable `RSMATRIX_DIAGNOSTICS` before starting the client:

- `Unhandled`: logs a warning, once per run, for each kind of event, message type or field the client receives but doesn't handle. The first example goes to the debug level.
- `Verbose`: also logs every request and response body at the debug level. Passwords and tokens are removed.

## End-to-end encryption

Encryption needs a store directory. Without one, encrypted messages are ignored and sending to encrypted rooms throws. A store alone publishes no keys and never changes the account: the device takes part in encryption only after one of the calls below. Bots in unencrypted rooms can use a store just for resuming.

Encrypted rooms only work between devices verified with the account's encryption keys.

  ```cs
  await using MatrixClient client = await MatrixClient.LoginAsync(userId, password, cancellationToken,
      storeDirectory: store, recoveryKey: Environment.GetEnvironmentVariable("MATRIX_RECOVERY_KEY"));

  await client.VerifyWithRecoveryKeyAsync(recoveryKey);
  ```

  Or verify it from another verified device of the account, like Element, by comparing emojis:

  ```cs
  await using DeviceVerification verification = await client.RequestDeviceVerificationAsync(cancellationToken);
  IReadOnlyList<VerificationEmoji> emojis = await verification.GetEmojisAsync(cancellationToken);
  // Show the emojis; if the user says they match the other device's:
  await verification.ConfirmAsync(cancellationToken);
  ```

  If the recovery key is lost and no verified device is left, `ResetEncryptionAsync(password)` can replace the account's keys and returns a new recovery key. Other devices then need to be verified again, and other users see that the keys changed.
- `Operational`: encrypted rooms work.

When another client sets up or resets the account's encryption, `client.Updates` reports `EncryptionChanged` with the new state.

> [!WARNING]
> The encryption code was written by AI, from the Matrix specification. It has been tested locally against a synapse server, but I have not done any real-world testing yet.

## Testing

`make test` runs the server-free unit tests used by CI.

For opt-in tests against a local Synapse homeserver (requires Podman):

```sh
make matrix-up
make test-integration
make matrix-down               # removes the server and all its data
```

See [local homeserver notes](src/RSMatrix.IntegrationTests/Homeserver/README.md)
for prerequisites and lifecycle caveats. The integration project is built with
the solution, but CI still runs only the unit-test project. Live tests skip when
`RSMATRIX_INTEGRATION_URL` is unset; the Make targets above set it automatically.

Some encryption tests talk to a small peer app built on [matrix-rust-sdk](https://github.com/matrix-org/matrix-rust-sdk), the SDK behind Element X, in `src/RSMatrix.IntegrationTests/RustPeer`. With Rust installed, the Make targets build it through cargo and run these tests too; without it they are skipped.
