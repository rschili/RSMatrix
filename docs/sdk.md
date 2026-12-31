# RSMatrix SDK

Matrix Client SDK for .NET
This page shows general usage. 
A minimal bot example is in [src/RSMatrix.Console](https://github.com/rschili/RSMatrix/blob/main/src/RSMatrix.Console/Program.cs), the rest of the project on [GitHub](https://github.com/rschili/RSMatrix).

## Homeserver compatibility

We track a minimum expected server version (`MatrixClient.MinimumSpecVersion`). The SDK logs a warning for older servers and continues connecting. `MatrixClient.TargetSpecVersion` is the latest specification we’ve reviewed.

At login and resume, `client.ServerSpecVersions` lists the versions the server advertises, oldest first. `client.MeetsMinimumSpecVersion` is `null` if the SDK recognizes none of them.
The client and server don’t negotiate a single version for the session. Check individual features through `client.Capabilities` where available, since servers can implement features ahead of their advertised versions.

## Logging in

Homeservers offer signing in with a password, in the browser (OAuth 2.0, like `matrix.org`), or both. `GetAuthOptionsAsync` tells which:

```cs
ServerAuthOptions auth = await MatrixClient.GetAuthOptionsAsync("matrix.org", cancellationToken: cancellationToken);
// auth.Homeserver                      the homeserver's address, found through .well-known if needed
// auth.SupportsBrowserLogin            StartBrowserLoginAsync
// auth.SupportsBrowserAccountCreation  StartBrowserLoginAsync(createAccount: true)
// auth.SupportsDeviceLogin             StartDeviceLoginAsync, for bots and command line tools
// auth.SupportsPasswordLogin           LoginAsync
// auth.PasswordAccountCreation         CreateAccountAsync, with what it asks for; null when not allowed
```

### In the browser

`StartBrowserLoginAsync` returns the address to open in the browser. After signing in, the browser is sent back to `redirectUri`, and the app passes that address to `CompleteAsync`:

- **Desktop apps** listen on a free local port, like `http://127.0.0.1:54321/callback`. `LoopbackCallback` in `src/RSMatrix.Desktop/Matrix/LoopbackCallback.cs` is a small listener for that.
- **Web apps** pass their own `https://` address.
- **Mobile apps** pass an address with their own scheme, like `com.example.app:/callback`.

```cs
var clientInfo = new OAuthClientInfo("MyApp", new Uri("https://example.org/myapp"));
var redirectUri = new Uri("http://127.0.0.1:54321/callback");

using BrowserLogin login = await MatrixClient.StartBrowserLoginAsync("matrix.org", redirectUri, clientInfo,
    createAccount: false, loginHint: "@alice:matrix.org", cancellationToken: cancellationToken);
OpenInBrowser(login.Url);
Uri callbackUri = await WaitForRedirectAsync(cancellationToken);

await using MatrixClient client = await login.CompleteAsync(callbackUri,
    deviceDisplayName: "MyApp on Linux", storeDirectory: store, cancellationToken: cancellationToken);
```

### With a code, for bots

Bots and command line tools show a code that the user confirms in a browser on any device:

```cs
var clientInfo = new OAuthClientInfo("MyBot", new Uri("https://example.org/mybot"));

using DeviceLogin login = await MatrixClient.StartDeviceLoginAsync("matrix.org", clientInfo, cancellationToken: cancellationToken);
Console.WriteLine($"Open {login.VerificationUri} and enter {login.UserCode}");

// Waits until the user confirms, declines, or the code expires (login.ExpiresAt).
await using MatrixClient client = await login.CompleteAsync(
    deviceDisplayName: "MyBot", storeDirectory: store, cancellationToken: cancellationToken);
```

Sessions from the browser or a code renew their access token on their own and keep the new one in the store.

### With a password

```cs
await using MatrixClient client = await MatrixClient.LoginAsync(userId, password,
    deviceId: "MYBOT", cancellationToken: cancellationToken);
```

Without a `homeserver` URL, `LoginAsync` looks it up through the `.well-known` file of the user ID's domain.

`CreateAccountAsync` creates an account with a password when `auth.PasswordAccountCreation` is set:

```cs
if (auth.PasswordAccountCreation is { } creation)
{
    await using MatrixClient client = await MatrixClient.CreateAccountAsync("example.org", username, password,
        registrationToken: creation.RequiresToken ? token : null,
        acceptTerms: creation.Policies.Count > 0, // after the user accepted them
        deviceDisplayName: "MyApp on Linux", storeDirectory: store, cancellationToken: cancellationToken);
}
```

### After logging in

`LoginAsync`, `CreateAccountAsync`, `BrowserLogin.CompleteAsync`, `DeviceLogin.CompleteAsync` and `ResumeAsync` return after the first sync, so `client.Rooms` is filled.
A bot that doesn't need read receipts, typing or presence can pass `optionalUpdates: OptionalUpdates.None`. The SDK asks the server to leave them out of sync and ignores any that still arrive.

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

A `Message` holds the snapshot of a message at the time the event occurred. `MessageChanged` comes when it was edited, deleted or got reactions, with the new snapshot.

You can keep a `Room` for the lifetime of the client. Sync updates the same object, so when you receive `RoomChanged`, read the properties you need from `Room`. They can already reflect a later change if you're catching up.

It's safe to read individual room properties and enumerate returned collections while sync runs. Separate reads can see different updates. If you need to check a value and then use it, read it once into a local variable. A collection you keep retains its entries, but objects like `RoomUser` inside it stay live.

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

`ClientIssue` updates report problems like messages the client could not decrypt. The SDK skips unreadable events (`MalformedEvent`) and retries malformed sync responses (`MalformedResponse`) up to three times from the same position.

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

`client.GetKnownUser(userId)` looks up a user without asking the server. `await client.GetUserAsync(userId)` fetches their global profile and updates the same user. `room.DirectUserId` identifies the user listed for a direct chat in your account data, even before their membership is loaded. For a name and avatar in a particular room, use `room.Users`. It includes former members and senders known only from history.

`room.KnownMembers` lists joined and invited members from memory. Sync adds people as they appear in the timeline and reports `RoomChange.Members`. Check `room.HasAllMembers` to see whether the list is complete. `await room.GetMembersAsync()` loads missing members if needed. It shares one request with `room.GetBannedUsersAsync()` and `room.GetJoinRequestsAsync()`, which may still need to fetch bans and join requests even when all joined and invited members are known.

To jump to a message far back, `room.GetMessagesAroundAsync(eventId, limit)` returns it with the messages around it. Continue with `GetMessagesAsync(limit, before: first)` and `GetNewerMessagesAsync(limit, after: last)`; fewer newer messages than asked for means the newest one is among them.

```cs
MessageSearchPage page = await room.SearchMessagesAsync("deploy script");
foreach (Message match in page.Messages)   // newest first; page.Highlights holds the words to mark
    Console.WriteLine($"{match.Sender.DisplayName}: {match.Body}");
if (page.HasMore)
    page = await page.GetNextAsync();
```

`client.SearchMessagesAsync` searches all rooms or a list of them. The server does the search, and it can't search encrypted rooms.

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
    ? await MatrixClient.ResumeAsync(session, cancellationToken: cancellationToken)
    : await MatrixClient.LoginAsync(userId, password, storeDirectory: store, cancellationToken: cancellationToken);
```

`ResumeAsync` continues at the stored sync position, so messages sent while the client was offline are delivered after resuming.
The store holds one session per user including their access token, sync position and the device's encryption keys.
As these are stored unencrypted, protect the directory like a password file.

The store directory is required to use [encryption](https://github.com/rschili/RSMatrix/blob/main/docs/encryption.md).

## Devices and account

Every login creates a device on the account. `LoginAsync` takes a `deviceDisplayName` for it; resuming keeps the device.

`SetPresenceAsync` requests a state for this device. Another device can keep the account online even when you request `Presence.Offline`. `client.CurrentUser.Presence` holds the last state received at startup or through sync. `await client.GetOwnPresenceAsync(cancellationToken)` asks the homeserver directly without updating `CurrentUser`. Some servers with presence disabled always report `Offline`.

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

`GetDevicesAsync` lists this device first, then the others by last activity. `DeleteDeviceAsync`, `ChangePasswordAsync`, `EmailVerification.CompleteAsync` and `DeactivateAccountAsync` need the current password and throw `ArgumentException` when it is wrong. `LogoutAsync` signs out this device; `DeactivateAccountAsync` permanently closes the account on the server and clears the local store. `SetInvitesBlockedAsync` writes `m.invite_permission_config`, and changes from other apps arrive as `InvitesBlockedChanged`.

Servers with OAuth 2.0 manage accounts on their own web pages, also for devices that signed in with a password. There, `client.ManagesAccountInBrowser` is true, the methods above that need the password throw, and `GetAccountManagementUrl` gives the page to open instead:

```cs
if (client.ManagesAccountInBrowser)
    OpenInBrowser(client.GetAccountManagementUrl(AccountManagementAction.DeviceDelete, device.DeviceId));
else
    await client.DeleteDeviceAsync(device.DeviceId, password, cancellationToken);
```

## Diagnostics

For troubleshooting, set the environment variable `RSMATRIX_DIAGNOSTICS` before starting the client:

- `Unhandled`: logs a warning, once per run, for each kind of event, message type or field the client receives but doesn't handle.
- `Verbose`: also logs every request and response body at the debug level. Passwords and tokens are removed.
