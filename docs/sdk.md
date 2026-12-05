# RSMatrix SDK

Matrix Client SDK for .NET
This page shows general usage. 
A minimal bot example is in [src/RSMatrix.Console](https://github.com/rschili/RSMatrix/blob/main/src/RSMatrix.Console/Program.cs), the rest of the project on [GitHub](https://github.com/rschili/RSMatrix).

## Logging in

```cs
await using MatrixClient client = await MatrixClient.LoginAsync(userId, password, cancellationToken,
    deviceId: "MYBOT");
```

Without a `homeserver` URL, the client looks it up through the `.well-known` file of the user ID's domain.
`LoginAsync` and `ResumeAsync` return after the first sync, so `client.Rooms` is filled.
A bot that doesn't need read receipts, typing or presence can pass `optionalUpdates: OptionalUpdates.None`, so the server leaves them out of the sync.

Sync begins immediately after those methods return.
To stop the sync, dispose the client. That stops sync, waits until it has ended and completes `client.Updates`. If the session ends with an error, reading `client.Updates` throws it.

## Updates

I arrived at a central unbounded channel `client.Updates` for everything (new messages, edits, deletions, reactions, room changes, issues...).
Found that it fits matrix's model best. The SDK's sync loop doesn't wait for it, your handlers can be slow without disrupting sync. Just make sure the code keeps up with the amount of incoming updates.

This uses C# 15 unions, I found they make switching or filtering on one kind of update the most convenient and type-safe. For example a `switch` that misses a kind gets a compiler warning.

```cs
await foreach (var update in client.Updates.ReadAllAsync(cancellationToken))
{
    if (update is NewMessage { Message: { Kind: MessageKind.Text, IsOwn: false } message } &&
        message.Body.Equals("ping", StringComparison.OrdinalIgnoreCase))
        await message.ReplyAsync("pong!");
}
```

A `Message` holds the snapshot of a message at the time the event occurred. `MessageChanged` comes when it was edited, deleted or got reactions, with the new snapshot. `RoomChanged` comes when something about a room changed; the `Room` object already holds the new values.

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

`ClientIssue` updates report problems the client keeps running through, like messages it could not decrypt.

```cs
if (update is ClientIssue issue)
    logger.LogWarning("{Issue}", issue);
```

## Rooms and messages

```cs
Room room = client.Rooms.First(r => r.DisplayName == "General");
await room.SendMessageAsync("Hello world", html: "Hello <b>world</b>");

IReadOnlyList<Message> history = await room.GetMessagesAsync(50);
Message last = history[^1];
await last.SendReactionAsync("👍");
await last.ReplyAsync("Agreed.");
await room.MarkAsReadAsync();
```

`room.GetMessagesAsync(limit, before)` returns older messages, oldest first. Matrix servers don't send reactions along with a message, so a message loaded on its own, like a reply target, may miss some. `message.HasAllReactions` indicates that state, `message.GetReactionsAsync()` fetches them from the server, which needs an extra request.

To jump to a message far back, `room.GetMessagesAroundAsync(eventId, limit)` returns it with the messages around it. Continue with `GetMessagesAsync(limit, before: first)` and `GetNewerMessagesAsync(limit, after: last)`; fewer newer messages than asked for means the newest one is among them.

```cs
MessageSearchPage page = await room.SearchMessagesAsync("deploy script");
foreach (Message match in page.Messages)   // newest first; page.Highlights holds the words to mark
    Console.WriteLine($"{match.Sender.DisplayName}: {match.Body}");
if (page.HasMore)
    page = await page.GetNextAsync();
```

`client.SearchMessagesAsync` searches all rooms or a list of them. The server does the search, and it can't search encrypted rooms.

`client.Spaces` lists the joined spaces with their rooms. `CreateRoomAsync`, `JoinRoomAsync` and `GetOrCreateDirectRoomAsync` on the client, and `InviteAsync`, `KickAsync`, `BanAsync` and `LeaveAsync` on a room cover room management. `room.Permissions` tells what the user may do in a room. `room.HistoryVisibility` says which messages new members can read, and `room.SetHistoryVisibilityAsync` changes it.

## Media

Images, files, audio and video come as `message.Attachment`:

```cs
if (message.Attachment is { } attachment)
{
    byte[]? thumbnail = await attachment.DownloadThumbnailAsync(800, 600);
    await using var file = File.Create(attachment.FileName);
    await attachment.DownloadAsync(file);
}

await using var picture = File.OpenRead("cat.png");
await room.SendImageAsync(picture, "image/png", "cat.png");
```

Encrypted rooms encrypt and decrypt files automatically.
`client.MaxUploadSize` exposes the server's limit.

## Reconnecting and resuming

Once the client has logged in, it retries network errors, unavailable servers and rate limits until it is disposed. `ConnectionChanged` updates and `client.IsOnline` tell when the connection is lost and when it is back. Before the login, `LoginAsync` throws on these errors instead, because they more likely point to a wrong configuration.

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
The store holds one session per user including their access token, sync position and the device's encryption keys.
As these are stored unencrypted, protect the directory like a password file.

The store directory is required to use [encryption](https://github.com/rschili/RSMatrix/blob/main/docs/encryption.md).

## Devices and account

Every login creates a device on the account. `LoginAsync` takes a `deviceDisplayName` for it; resuming keeps the device.

```cs
foreach (var device in await client.GetDevicesAsync(cancellationToken))
    Console.WriteLine($"{device.DisplayName ?? device.DeviceId} verified: {device.IsVerified}, last seen: {device.LastSeen}");

await client.RenameDeviceAsync("QBUAZIFURK", "Work laptop", cancellationToken);
await client.DeleteDeviceAsync("QBUAZIFURK", password, cancellationToken);

if (client.Capabilities.ChangePassword)
    await client.ChangePasswordAsync(password, newPassword, signOutOtherDevices: true, cancellationToken);

if (client.Capabilities.BlockInvites)
    await client.SetInvitesBlockedAsync(true, cancellationToken);
```

`GetDevicesAsync` lists this device first, then the others by last activity. `DeleteDeviceAsync` signs out another device and `ChangePasswordAsync` changes the account's password; both need the current password and throw `ArgumentException` when it is wrong. `LogoutAsync` signs out this device. `SetInvitesBlockedAsync` writes `m.invite_permission_config`, and changes from other apps arrive as `InvitesBlockedChanged`.

## Diagnostics

For troubleshooting, set the environment variable `RSMATRIX_DIAGNOSTICS` before starting the client:

- `Unhandled`: logs a warning, once per run, for each kind of event, message type or field the client receives but doesn't handle.
- `Verbose`: also logs every request and response body at the debug level. Passwords and tokens are removed.
