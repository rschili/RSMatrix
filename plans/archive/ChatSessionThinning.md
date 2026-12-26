---
description: Simplify Desktop by using live SDK rooms and messages directly and retiring the duplicate chat session API.
status: completed
---

# ChatSessionThinning

Desktop now uses `MatrixClient`, live SDK rooms and message snapshots directly. Removed the 121-member `IChatSession`, `MatrixChatSession`, `TestChatSession`, the parallel `ChatEvent` hierarchy and the second update channel. The sample-data mode that needed the interface had already gone away.

## Design

A room view model holds the SDK `Room` as `Model`. A command can use it directly:

```cs
await Model.PinMessageAsync(eventId, Chat.Lifetime);
```

- **Rooms are live.** Sync updates the same object. A `RoomChanged` update tells us what to refresh. By the time Desktop handles it, the room may already contain later changes. Reading individual properties and enumerating returned collections is safe during sync. Separate reads can see different updates. A retained collection keeps its entries, while the `Room` and `RoomUser` objects inside it stay live. See [SDK updates](../../docs/sdk.md#updates).
- **Messages describe events.** Keep the SDK's message snapshots and the ordering of messages, edits, deletions and reactions. A message's `Room` is still live. An edit arriving before the UI reads the original message mustn't replace the original event in the queue.
- **The UI owns displayed state.** Keep observable properties where bindings need notifications, calculations are expensive or we need to detect transitions. For example, close search when the selected room becomes encrypted. Keep UI changes on the Avalonia thread. Avoid moving expensive parsing or member scans onto that thread for every message.
- **Use SDK types when they fit.** Keep IDs for links, persisted settings, timeline references and objects we haven't loaded. Avoid turning a room we already hold into a string just to look it up again. Keep useful presentation types such as `MessageDocument` and local uploads. Don't move image resizing, local echo, notification sounds or idle timers into the SDK.

## Rooms and SDK reads

- [x] [SDK room reads](../../src/RSMatrix/Models/Room.cs) and sync publication are safe for the live-room use above. The SDK still compares room state before and after sync to decide which updates to emit. It reuses immutable state, including power-level events. It reports changes to the server notice tag, newly loaded memberships and lazy members that matter to direct chats, pending requests or encryption warnings.
- [x] `GetMembersAsync`, `GetBannedUsersAsync` and `GetJoinRequestsAsync` share the first successful full member load per room and session. Sync keeps memberships current after that. Cancelling a waiter leaves the load running. If the caller doing the load cancels, another can retry. `MatrixClient.GetKnownUser` uses the existing user cache without a network request. `RoomPowerLevels.GetRequiredLevel` exposes the SDK's event threshold calculation.
- [x] Removed Desktop's `ChatRoomInfo`. [RoomViewModel](../../src/RSMatrix.Desktop/ViewModels/RoomViewModel.cs) refreshes the relevant fields on room changes. [ChatViewModel](../../src/RSMatrix.Desktop/ViewModels/ChatViewModel.cs) handles transitions and updates open dialogs. Desktop introduces each room before applying its `NewMessage` updates. Ordinary message delivery no longer walks the room's members, copies thread counts or reapplies room metadata. `ChatSpaceInfo` still groups a live space with the IDs used for the sidebar hierarchy.
- [x] Use SDK permissions, power levels, roles, notification modes, history visibility, join rules, unread counts and contact addresses directly. `MediaReference` retains the SDK `Attachment` for download, streaming, thumbnails and decryption. Two messages can supply different thumbnails or encryption metadata for the same media URI. An edit can replace the file of a message. The cache key therefore combines event ID and media URI. Keep it and the local upload handover.
- [x] Moved pinning, reactions, message source, favourites, room notification mode, pending request lookup, room name, topic, avatar, aliases, directory listing, access rules, history visibility and power levels to SDK rooms and messages.

## Messaging and history

History loading, message lookup, latest message, search, thread listing and live message delivery now use SDK `Message` and `Reaction` directly. `RoomViewModel` keeps the oldest and newest loaded SDK `Message` so backward and forward pagination after a jump reuses the server's pagination tokens instead of issuing extra `/context` lookups. Search, thread cards, pins and server notices read SDK `Message` fields directly. Opening a thread reuses the root from its card when the timeline doesn't have it.

- [x] Moved older, newer and around-message loading, latest message and single-message lookup to the SDK. Preserve open-at-first-unread, gaps after reconnect, jumping back to live messages, missing reply targets, ignored users, deleted messages and pending local sends. Check `JumpToMessageTests`, `ReadStateTests` and `ChatViewModelTests`. Removed `HistoryPage` and the five `IChatSession` methods.
- [x] **Trim the history tests.** Removed the five per-file HTTP routers, combined overlapping search and jump tests and kept the reconnect, local echo, focus and stale response cases. Jump tests check both pagination tokens. Desktop and its tests are both smaller than before `f0135b0`.
- [x] **Message presentation.** Removed `ChatMessageKind`, `ChatServerNotice` and `ChatThreadSummary`, including recursive conversion of the latest reply. Timeline and pins share [MessageDocument.From](../../src/RSMatrix.Desktop/Content/MessageDocument.cs) for HTML, text, stickers and attachments. Pins load and render off the UI thread with bounded concurrency. Sidebar previews retain the text and sender needed for filtering without holding rich content. Message cards share timestamp formatting.
- [x] **Use SDK `Message` for delivery and history.** Removed `ChatMessage`, `ChatReaction`, `ToChatMessage`, `ToChatReactions` and the five conversion wrappers. [MessageDocument](../../src/RSMatrix.Desktop/Content/MessageDocument.cs) caches parsed documents per `Message` via `ConditionalWeakTable` and parses off the UI thread during session delivery and history loads (`Prepare` / `PrepareAsync`). Local pending sends, optimistic edits and deletions live in `MessageViewModel`'s displayed content with a content version guard so late echoes and failed edits/deletions don't overwrite newer updates. Confirmed local sends carry their event ID into the room preview.
- [x] Switched search and threads to SDK pages. Preserve cancellation, stale-result handling, ordering, highlights, pagination and thread unread counts. Check `SearchTests`, `SpaceAndThreadTests` and `PinnedMessagesTests`. Removed `ChatSearchPage`, `ChatThreadsPage`, `SearchMessagesAsync` and `GetThreadsAsync`.
- [x] Moved read markers, first unread, thread reads, typing and reaction reloads to SDK rooms and messages. Desktop decides what the reader saw. A jump supersedes a pending unread lookup. Reaction reloads get a fresh message because `Message.GetReactionsAsync` can return a retained list. Each displayed row tracks content and reaction requests separately so a late response can't overwrite a newer reload or sync update. Tests check SDK receipts directly and share the edit and deletion rollback cases.
- [x] Moved text, edits, deletions, files and images to `Room`. Desktop supplies mentions, reply and thread targets, transaction IDs, thumbnails and progress streams. The SDK handles encryption and retries. Tests control the send response and sync echo independently and check rollback, media handover, cancellation and progress after a rewind.

## People, rooms and spaces

- [x] Moved invitations, kicks, bans, unbans and ban lists to SDK rooms. Pending invitations and join requests keep `RoomInvite` and `JoinRequest` for the question and settings views. Removed the adapter's invite dictionary, `ChatBan` and `ChatRemoval`.
- [x] Moved leaving, upgrading, joining replacements, enabling encryption and linking space children to SDK rooms. Use `RoomLink` for links and addresses and one server name for local addresses. A fresh directory search or space refresh resets pagination even while a previous page is in flight.
- [x] The member sidebar, user cards, mention suggestions and room settings use `Room.GetMembersAsync`. Only the sidebar and cards need `ChatMember` snapshots. `ChatUser.From(RoomUser)` keeps room names and avatars separate from `ChatUser.From(User)` for account profiles. Account settings resolve ignored and muted IDs with `Client.GetKnownUser`. Notification checks use the SDK sets directly.
- [x] Direct chats, room and space creation, directory browsing, previews, joining and knocking use SDK operations. Creating a room in a subspace defaults to access for root space members and links the room to its immediate parent. Desktop opens a room or space when the matching update arrives if the SDK finished joining first. The adapter tracks which room IDs it has already announced and no longer keeps a room lookup dictionary.
- [x] Space and public directory results share `DirectoryEntryViewModel`, one row template and the same access rules as the preview. Space entries keep their SDK join routes. Both directories keep SDK pages for pagination and discard responses from superseded searches or refreshes. Tests cover cyclic spaces, restricted access, suggested joins, knock withdrawal and stale pages.

## Client access

- [x] [MatrixSignIn](../../src/RSMatrix.Desktop/Matrix/MatrixSignIn.cs) returns a `MatrixClient`. `ChatViewModel` owns it and reads its updates. `ChatViewModel` exposes `Client` alongside `Lifetime`. View models with a chat use `await chat.Client.GetDevicesAsync(chat.Lifetime)`. Components that only need the SDK take `MatrixClient` directly. Signing out calls `Client.LogoutAsync` before disposing the chat. Closing chat cancels its lifetime and disposes the client.
- [x] Moved media downloads, presence, notifications, invite blocking, user profiles, contacts, devices, password changes and resets, account deactivation, browser account links and server information to SDK calls. Desktop keeps idle timers, media caching, browser launch, confirmation questions and friendly error messages. Tests can supply capabilities and OAuth account metadata to the offline client.

## Encryption and update delivery

- [x] Use SDK `EncryptionState`, `KeyBackupState`, verification requests, emoji comparisons and encryption resets directly. Desktop owns confirmation, warnings, verification error text and the optional development recovery key file. The recovery key stays on screen until the user continues. Both password and browser resets require explicit approval.
- [x] [ChatViewModel.RunAsync](../../src/RSMatrix.Desktop/ViewModels/ChatViewModel.Updates.cs) reads `Client.Updates` in batches and prepares message documents off the UI thread. Apply the batch on the UI thread, where the room and space lists already track membership. On startup, use cached previews for rooms without buffered messages and replay the backlog before enabling live alerts. Preserve a buffered disconnect. For a new join during sync, `RoomChanged` can arrive before the room's messages while `LatestMessage` already points at the last one. Let `NewMessage` fill the timeline in order.
- [x] `RoomMessages` already tracks where to display each reader in each thread. It now consumes SDK receipts and skips unchanged positions before creating display snapshots. Removed the extra receipt dictionaries. [ChatModels](../../src/RSMatrix.Desktop/Chat/ChatModels.cs) keeps the presentation snapshots for users, membership, presence, encryption and the space hierarchy, plus local uploads and connection state.

## Verification

[DesktopTestContext](../../src/RSMatrix.Desktop.Tests/DesktopTestContext.cs) supplies an offline SDK client with queued HTTP responses using [MatrixTestContext](../../src/RSMatrix.Tests/MatrixTestContext.cs). [TestRoom](../../src/RSMatrix.Desktop.Tests/TestRoom.cs) seeds room state and messages. [ChatUpdateTests](../../src/RSMatrix.Desktop.Tests/ChatUpdateTests.cs) exercises buffered and live sync, order and alerts, cached previews, disconnects, shutdown, history gaps, member warnings and attachment identity. Local echo tests control the send response and sync echo independently.

`make build`, 817 SDK tests, 421 Desktop tests and 68 integration tests including the Rust peer passed. A separate local Synapse check created a fresh account, completed encryption setup through the Desktop view model, sent an encrypted message, verified that sync left one confirmed row and signed out. The final sweep was tested without the Avalonia window.
