# Changelog

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),

## [4.6.1] - 2027-01-02

### Added
- Desktop app: select and copy text across paragraphs and messages
- Desktop app: preview and choose a message sound in **App settings → Notifications**, including new built-in sounds and your own WAV file.

## [4.6.0] - 2027-01-02

### Added
- Desktop app: a subtle accent marks messages that mention you or reply to one of your messages.
- Desktop app: Shift+click a room to open it in its own window.
- Desktop app: choose **Open chats in separate windows** under App settings → Rooms to keep only the room list in the main window.
- Desktop app: hide message timestamps in either layout under App settings → Text.

## [4.5.2] - 2027-01-02

### Added
- Desktop app: adjust sender name and timestamp text sizes in **App settings → Text**
- Desktop app: added a drag divider after sender names in Classic Layout
- Desktop app: on startup, Desktop checks GitHub for updates

### Changed
- Desktop app: the selected search result and its message stay highlighted until you select another result, run a new search or close search.

### Fixed
- Desktop app: gave reaction emoji more room to prevent clipping on macOS.
- Desktop app: fixed jumping to messages from search results which often arrived at a different position.

## [4.5.1] - 2027-01-01

### Added
- SDK: `MatrixClient.GetOwnPresenceAsync()` checks own presence without waiting for sync.

### Changed
- Desktop app: preload older messages sooner for smoother scrolling.
- Desktop app: the sidebar shows your account’s presence, or **Connected** when presence is unavailable. The menu shows this device’s preference. If they differ, **Reset status** sets this device to match your account without clearing your status message.

### Fixed
- Desktop app: horizontal scrollbars no longer cover text in code blocks.

## [4.5.0] - 2026-12-30

Redesigned the Desktop sidebar.
I’m in a lot of rooms across several accounts, but I usually only follow a handful of conversations. With the new Desktop sidebar I can keep **Joined rooms** folded and work from **Open rooms** most of the time.

### Changed
- **Open rooms** keeps favourites at the top.
- **Pending** lists invitations and requests to join.
- **Joined rooms** shows all your rooms and spaces. The **+** menu and the context menus replace the older dedicated **Manage rooms** dialog.

## [4.4.0] - 2026-12-29

This release was driven by real-world testing in rooms on `matrix.org` and `continuwuity.rocks`. Joining public rooms, browsing large member lists and reading federated message history uncovered a number of interoperability and usability issues.

### Added
- Desktop app: filter room members and sort by name, presence or last activity. **Load all** fetches members missing from the local list.
- SDK: `Room.KnownMembers` and `Room.HasAllMembers` expose a cheap locally known members list with what's available.
- Desktop app: offers **Ask to join** when creating a room or space.
- Desktop app: text reactions in the emoji picker.
- Desktop app: inspect recent problems and enable optional warnings in App settings → Troubleshooting.
- SDK: fetch a user's global profile with `GetUserAsync` and look up the user listed for a direct chat with `Room.DirectUserId`.

### Changed
- Desktop app: opening Members, viewing a user card and typing a mention use known members without downloading the whole list.
- SDK: `RoomChange.Members` also reports members learned through lazy loading.
- Desktop app: one-to-one direct chats prefer global names and avatars in the room list, header and messages.
- Desktop app: Debug logging turns off automatically after two more app starts.

### Fixed
- Desktop app: show “Connected · Presence unavailable” when the homeserver denies access to your presence. The SDK exposes this through `MatrixClient.IsOwnPresenceUnavailable`.
- Desktop app: show the room address and join progress when a preview is unavailable.
- Desktop app: better display for text reactions.
- SDK: use the server in a room alias to help preview remote rooms and treat an omitted join rule in previews as public.
- SDK: skip empty messages, stickers and reactions in federated history without triggering warnings.
- SDK: skip unreadable events and retry malformed sync responses. `ClientIssue.Details` provides diagnostic information for both.
- SDK: resuming a session on Continuwuity restores room names, spaces and other room state.
- SDK: leaving a room waits for sync before forgetting it, so the client can't miss the leave.
- SDK: `OptionalUpdates` also works when a server ignores the sync filter.
- SDK: Continuwuity can store other users' verification signatures on newly created identities.

## [4.3.0] - 2026-12-28

### Added
- Desktop app: write messages, replies and edits in Markdown, including inline code and fenced code blocks.
- Desktop app: keep multiple accounts connected in one window.
- Desktop app: open the log folder and enable debug logging in App settings.

### Changed
- SDK: `MatrixClient.TargetSpecVersion` now reports v1.20, the latest Matrix specification we’ve reviewed.
- Desktop app: redesigned the sidebar into a single account, space and room tree, and moved Server info into Account settings.

### Fixed
- Desktop app: moving the pointer onto a message’s hover menu no longer switches to the message above.

## [4.2.0] - 2026-12-26

### Added
- SDK: `Message.EncryptionSource` tells whether a message needed a room key from backup. Desktop marks these messages with a grey info icon.
- SDK: look up a known user with `GetKnownUser`, list pending join requests with `GetJoinRequestsAsync` and check event power levels with `RoomPowerLevels.GetRequiredLevel`.
- Desktop app: a red open lock marks unencrypted messages in encrypted rooms.

### Changed
- Desktop app: incoming messages no longer rebuild room details or scan the member list.
- SDK: `RoomChanged` reports changes to the server notice tag and newly discovered memberships when loading the full member list.
- **Big one** dropped the IChatSession abstraction and make the desktop tests and app use the SDK directly. Simplifies the code but required a huge amount of changes.

### Fixed
- Desktop app: messages in a newly joined room appear in sync order, without showing the newest one first.
- Desktop app: a recovery key created after verifying with emojis stays on screen until you continue.
- SDK: restoring a room key from backup alone no longer counts as confirming the sender.
- SDK: malformed device keys are skipped without stopping sync.
- SDK: opening several member lists in parallel now loads the room’s members only once.
- Desktop app: attachments keep their own thumbnails and download information, even after loading a long history.
- Desktop app: reactions on the last message now stay in view when you're at the bottom of the chat.
- Desktop app: the hover menu no longer covers the text of the message under the pointer.

## [4.1.0] - 2026-12-23

### Added
- Desktop app: Warm Grey and Light Grey themes.
- Desktop app: set a name color from the member list. Colors stored on local device.

### Fixed
- Desktop app: playing a video now only passes known video file extensions to the system launcher, falling back to the MIME type or refusing unknown formats.
- SDK: encrypted rooms are remembered across restarts, so a server can't make the client send plaintext by leaving out the room's encryption state.
- SDK: a request that times out no longer ends the session or makes login fail.
- SDK: uploads can take longer than 100 seconds as long as data keeps flowing.
- SDK: the issue about a device that can't read our messages now says when changed encryption keys are the reason.

## [4.0.0] - 2026-12-19

### Added
- SDK: persistent encryption status on `User` (`IsVerified`, `EncryptionNotice`, `AcceptEncryptionChangeAsync`), `EncryptionState.IdentityChanged`, and `MatrixClient.KeyBackupState`.
- Interactive user-to-user emoji verification (`MatrixClient.VerifyUserAsync`, `UserVerificationRequest`, and verification dialogs in the desktop app).
- Desktop app: verified shields in member lists and user cards, amber/red encryption warning shields across rooms and timelines, and `Verify…` in direct message context menus.

### Changed
- SDK: renamed `DeviceVerification` to `EmojiVerification`, replaced `ClientIssueKind.IdentityChanged` with `User.EncryptionNotice` and `UserEncryptionChanged`, and query updated device keys immediately when `device_lists.changed` or `/keys/changes` reports changes.
- SDK: outgoing room keys are withheld from a previously verified contact's new devices until their identity change is accepted.
- Desktop app: replaced sticky identity-change banners with persistent shield indicators and review dialogs, and hid `Invite…` and `Room settings…` on direct messages.

### Fixed
- SDK: replacing the account's cross-signing identity on the server now moves this device to `EncryptionState.IdentityChanged` even if the server re-signs the device with the new key, keeping future encrypted messages from being shared with unverified devices while preserving stored secrets until recovery or reset.
- SDK: messages from another of our own devices that was cross-signed later now become readable after our device list updates.

## [3.1.0] - 2026-12-19

### Added
- SDK: signing in on servers with OAuth 2.0 (like `matrix.org`), in the browser or with a code for bots. These sessions renew their access token on their own.
- SDK: creating accounts, in the browser or with a password, and `GetAuthOptionsAsync` to see which ways a server offers.
- SDK: on servers that manage accounts in the browser, `ManagesAccountInBrowser` and `GetAccountManagementUrl` link to the server's pages, and `StartEncryptionResetAsync` replaces the encryption keys after confirming there.
- Desktop app: a new sign-in screen that starts with the Matrix ID or server, signs in or creates an account in the browser or with a password, and opens the server's pages for account settings where the server manages them.
- Desktop app: incoming videos show their thumbnail, duration and size in the timeline and open in the system's default video player on click.

### Changed
- Desktop app: moved room and space management (joined room tree, pending invites and sent requests, joining by address, and browsing spaces and public rooms) into a dedicated "Manage rooms" dialog on the space bar, and moved incoming join requests to Room settings.

## [3.0.1] - 2026-12-14

### Added
- Desktop app: hovering a reply preview shows the full referenced message in a card, and clicking it jumps to and highlights the message (including in threads and older history).

### Changed
- Desktop app: switched to Avalonia's Fluent 2 theme, with minor UI tweaks and consistency improvements.

### Fixed
- Newly created spaces now set `events_default` to 100 as intended, keeping regular members from posting timeline events in them.
- Desktop app: being removed or banned from a space now shows a banner naming the space and who removed you, matching regular rooms.
- SDK: unverified devices can no longer send to or create encrypted rooms after losing verification.
- SDK: malformed state event timestamps and empty event IDs are skipped instead of stopping the sync.
- SDK: expired tokens during password-confirmed operations now throw `MatrixResponseException` instead of reporting an unsupported auth flow.
- SDK: signing in with a wrong password no longer logs out an already-stored session when creating a new device.
- SDK: disabled room push rules are ignored, and custom multi-condition push rules (like muting one user in one room) are preserved when changing a room's notification mode and no longer make the room appear muted.

## [3.0.0] - 2026-12-14

### Added
- Enabling encryption on rooms.
- Room permissions and member roles in Room settings.

### Changed
- SDK: `MatrixResponseException` moved from `RSMatrix.Http` to `RSMatrix`, alongside the other SDK exceptions.
- SDK: `CancellationToken cancellationToken = default` is now the last parameter on `MatrixClient.LoginAsync` and `MatrixClient.ResumeAsync`, matching the rest of the API.
- SDK: `mentions` parameters on `Room.SendMessageAsync`, `Room.EditMessageAsync`, `Message.ReplyAsync` and `Message.EditAsync` now take `IReadOnlyList<MatrixId>?` instead of `IList<MatrixId>?`.
- SDK: `Room.RedactEventAsync` validates non-empty event IDs, `MatrixClient.SetStatusMessageAsync` checks disposal before updating state, and `Room` send/redact methods throw `InvalidOperationException` if the server returns an empty `event_id`.
- SDK: `MatrixClient.CreateRoomAsync` and `CreateSpaceAsync` take `JoinRule` (and `allowedRoomIds`) instead of `isPublic`.
- SDK: `Request.AcceptAsync` was removed from the `Request` union; accept requests on their concrete types.
- SDK: `Message.ReplyTo` and `Message.ThreadRoot` now use `MessageReference?`, replacing `ReplyToId`, `ThreadRootId` and `GetReplyToAsync()`.
- SDK: consistent types and names across models: `RoomPowerLevels` (`Users`, `Creators`, `GetLevel`, `GetRole`), `Room.Users` and `StoredSession.UserId` use `MatrixId`
- SDK: `MediaFile.MimeType` replaces `ContentType`; `RoomStateEvent.Timestamp` (`DateTimeOffset`) replaces `OriginServerTs`.

## [2.3.0] - 2026-12-13

### Added
- Desktop app: message filters can be limited to a specific Matrix user ID.
- Room creation and room management: create private or public rooms, edit room name, topic and picture, manage room addresses, publish or remove rooms from the server's public directory, and upgrade rooms to newer room versions.
- Contact email addresses on the homeserver
- Password reset by email on password servers ("Forgot password…" on the sign-in screen and `MatrixClient.StartPasswordResetAsync`).
- Account deactivation
- Server support information (`/.well-known/matrix/support`)
- Nested spaces and space management: create spaces and subspaces, add and remove rooms, browse a space's directory (including suggested rooms), restrict room access to space members, and pick which rooms to leave when leaving a space.
- Thread browsing and per-thread unread tracking: list all or participated threads in a room, track unread counts per thread, and mark threads read independently from the main timeline.

### Changed
- SDK: spaces are now represented as `Room` instances (`Room.IsSpace`) instead of a separate `Space` type, and public room directory APIs were renamed to `BrowseRoomDirectoryAsync`, `RoomDirectoryPage` and `RoomDirectoryKind` alongside `BrowseSpaceAsync`.

### Fixed
- Desktop app: the red "New" marker works correctly at startup.

## [2.2.0] - 2026-12-06

### Added
- Desktop app: notification sounds, and notification settings per room ("Notifications" in the room's right-click menu) and for the account. They are stored on the server, so Element shows the same.
- `MatrixClient.NotificationSettings`, `Room.NotificationMode` and `Room.SetNotificationModeAsync`: the user's notification settings, read from and written to their push rules.
- Desktop app: rooms can open at the first unread message instead of the newest one ("Open rooms at the first unread message" in App settings).
- Desktop app: search in the current room (Ctrl+F), with the matching words highlighted in the results. Clicking a result jumps to the message, even far back in the history.
- `MatrixClient.SearchMessagesAsync` and `Room.SearchMessagesAsync`: message search on the server. Servers can't search encrypted rooms.
- `Room.GetMessagesAroundAsync` and `Room.GetNewerMessagesAsync`: load the messages around a message and the messages after it, for jumping to a message far back.
- Desktop app: room history visibility in Room settings ("History"): who can read the room's messages.
- `Room.HistoryVisibility` and `Room.SetHistoryVisibilityAsync`: which messages new members can read.
- Desktop app: stickers in rooms, with their description on hover.
- `MessageKind.Sticker`: receive sticker events (`m.sticker`), including encrypted ones.
- Desktop app: signing out warns when this is the last verified device.
- Server-side key backup for encrypted rooms: new keys are uploaded to the server backup, older keys are restored automatically when a device is verified, and the backup key is shared during device verification.
- `MatrixClient.HasRecoveryKey` and `MatrixClient.CreateRecoveryKeyAsync`: check whether the account has a recovery key and create a new one without resetting encryption.
- Desktop app: "New recovery key…" and "Reset encryption…" on the Devices page in Account settings, and finishing accounts created without a recovery key after emoji verification.
- Persisted device tracking across restarts (using `/keys/changes`) and automatic recovery from wedged Olm sessions (`m.dummy`).
- Room previews when entering a room address or clicking a room link.
- Public room directory to browse and search rooms and spaces on your server or another one.
- Knocking on rooms to ask to join, with pending requests in the room list.
- Pinned messages and server notices support.
- Desktop app: mute notifications from specific users ("Mute notifications" in the member list's right-click menu, managed under Account settings → Notifications). Their messages still appear in chat without sounds, unread counts or mentions — useful for bots that don't send notices. Stored on the server as push rules, so it applies across your devices.
- `NotificationSettings.MutedUsers`, `MuteUserAsync` and `UnmuteUserAsync`: mute or unmute notifications from a user across the account via override push rules.
- Desktop app: message filters (Filters page in App settings) to hide messages from others matching configured words, phrases or characters such as emoji. Can replace matching messages with a note and a Show link, hide them completely, or stay off while keeping the list.
- Desktop app: "Mark as read" in the right-click menus of rooms and space bar groups.

## [2.1.0] - 2026-12-04

### Added
- Desktop app: start a direct chat from a member's right-click menu, by double-clicking a member or a message's sender, or with "New direct message…" in the "+" menu. A new direct chat tells you while the other person hasn't joined yet or has left.
- Desktop app: improved member and room lists, e.g. hover cards for members, message senders, rooms and your own badge, with their Matrix ID or room address to copy.
- Upgraded room support (replacing rooms with updated ones).
- `Message.TransactionId`: the transaction ID this device sent a message with, as the server reports it back. `SendMessageAsync`, `SendImageAsync` and `SendFileAsync` take an optional `transactionId`, so apps can recognize their own messages.
- `CancellationToken` on sending, replying, editing, reacting and deleting.
- Desktop app: sending multiple files at once, by dropping, pasting or picking them.

### Changed
- New messages in a room reach the server in the order they were sent.
- Desktop app: Sent messages show faded until the server confirms them.

### Fixed
- Desktop app: "View source…" in the message menu was always disabled.
- A malformed event from another user or server is now skipped and logged. Before, it could stop the sync for good.

## [2.0.1] - 2026-12-02

### Added
- Desktop app: @-mentions. Typing `@` in the composer suggests room members; the chosen name is highlighted and notifies that user.

### Fixed
- Desktop app: emoji showed up blank on Windows and macOS. They now use the system's emoji font there.

## [2.0.0] - 2026-12-02

A major rework and a **breaking** release: RSMatrix grows from a library for chat bots into an SDK for full Matrix clients.

The new shape:
- Moved up to dotnet 11.0 because the new design relies on union types for the `Updates` channel.
- `MatrixClient.LoginAsync` and `ResumeAsync` replace `MatrixTextClient.ConnectAsync`. I now recommend using a local directory which stores session data.
- `MatrixClient` is now disposable.
- One `Updates` channel replaces the `Messages` channel. It carries everything the client receives.

New areas: end-to-end encryption with cross-signing and emoji verification, media upload and download, spaces, room management.

## [1.4.0] - 2026-09-30

### Added
- `Room.StateEvents`: immutable snapshots of observed room state, keyed by event
  type and state key, including space links and arbitrary custom integrations.

### Fixed
- Reject plaintext messages and edits in rooms with observed encryption, including invites.
- Support domain-less room IDs, Unicode/IPv6 identifiers and case-sensitive ID caches.
- URI-escape identifier path segments correctly.
- Keep responses in their original thread.
- Isolate malformed sync events and preserve cancellation/delivery failures.
- Raw state updates replace previous content, including empty-content updates.

## [1.3.2] - 2026-09-26

### Fixed
- Rate-limited HTTP requests now wait and retry with the original payload and transaction ID,
  honoring `Retry-After` (including HTTP dates) or the legacy `retry_after_ms` fallback.
- Sync and post-login initialization failures retry with the existing in-memory
  session, rather than forcing another password login.
- Dispose HTTP requests/responses and wait on local throttling instead of throwing.

## [1.3.1] - 2026-08-06

### Fixed
- Query string parameters are now percent-encoded with `Uri.EscapeDataString`. Previously keys
  and values were interpolated raw, so `since`, `from` and `filter` values containing `&`, `=`,
  `#`, `+` or spaces produced malformed URLs — parameters got split, the query was truncated at
  `#`, and `+` arrived at the server as a space. Inline JSON filters were affected in particular.
  Thanks to @keryx-io (#86).

### Changed
- Updated dependencies: BouncyCastle.Cryptography 2.6.2 → 2.7.0, Microsoft.Extensions.Http
  10.0.3 → 10.0.10.

## [1.3.0] - 2026-03-16

### Added
- **m.notice support**: `Room.SendNoticeAsync` / `SendHtmlNoticeAsync` and corresponding
  `ReceivedTextMessage.SendNoticeResponseAsync` / `SendHtmlNoticeResponseAsync` for bot-appropriate
  messages that won't trigger notification loops.
- `ReceivedTextMessage.MsgType` property to distinguish `m.text` from `m.notice`.
- Incoming `m.notice` messages are now delivered through the `Messages` channel.
- **Message editing**: `Room.EditMessageAsync` / `EditHtmlMessageAsync` and
  `ReceivedTextMessage.EditAsync` / `EditHtmlAsync` using `m.replace`.
- **Redaction**: `Room.RedactEventAsync` and `ReceivedTextMessage.RedactAsync`.
- **Auto-join on invite**: Set `MatrixClient.AutoJoinOnInvite = true` to automatically
  accept room invitations. Invite `is_direct` flag is detected and exposed via `Room.IsDirect`.
- **Message history**: `Room.FetchMessagesAsync` fetches previous messages with pagination
  support via `MessageHistoryResult.NextToken`.

### Changed
- `ReceivedTextMessage.SendResponseAsync` and `SendHtmlResponseAsync` now return `Task<string>`
  (the event ID) instead of `Task`.

## [1.2.0] - 2026-03-16

### Added
- **Reaction support**: Send `m.reaction` events (emoji annotations) per Matrix spec v1.7+.
  - `Room.SendReactionAsync(eventId, key)` to react to any event in a room.
  - `ReceivedTextMessage.SendReactionAsync(key)` as a convenience method.
  - New models: `ReactionRelatesTo`, `ReactionRequest`.
  - New HTTP helper: `MatrixHelper.PutReactionAsync`.

### Changed
- Reduced log noise from known but unhandled event types. The following state events
  are now silently ignored instead of producing warnings:
  - `m.room.create`, `m.room.pinned_events`, `m.room.tombstone`, `m.room.retention`,
    `m.room.related_groups`, `m.room.history_visibility`, `m.room.guest_access`.
- Vendor-specific state events (`io.element.*`, `org.matrix.*`, `net.nordeck.*`,
  `im.vector.*`) are now logged at Debug level instead of Warning.
- Timeline events `m.room.canonical_alias` and `m.room.name` are now routed through
  the state event handler, since they are state events appearing in the timeline.
- Known but unprocessed timeline events (`m.room.power_levels`, `m.room.topic`,
  `m.room.tombstone`, `m.room.pinned_events`, `m.room.create`, `m.reaction`) are now
  logged at Debug instead of Warning.

## [1.1.1] - 2025-01-01

Initial tracked version. Basic Matrix client with:
- Password-based authentication
- Sync loop with long polling
- Text message sending and receiving (plain text and HTML)
- Room member tracking with lazy loading
- Presence management
- Read receipts and read markers
- Typing notifications
- Server-side filtering
- Basic E2E encryption detection (no decryption)
- Thread support (reading thread IDs)
- Mention support
