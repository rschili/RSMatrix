---
description: Simplify Desktop by using live SDK rooms and messages directly and retiring the duplicate chat session API.
status: active
---

# ChatSessionThinning

I want Desktop to be a good example of how to use RSMatrix. When the SDK already offers an operation, the view model should be able to call it directly. When something useful is missing, consider adding it to the SDK. Keep the decisions about how to present chat in Desktop.

`IChatSession` originally let us run the app with sample data while much of the SDK was missing. That mode is gone. Supporting serverless tests is still important, but maintaining a second API for nearly everything the SDK does is expensive. Aim to remove `IChatSession` and `TestChatSession`. Keep a smaller abstraction only where we find a concrete need. Splitting the same methods across a dozen interfaces would leave us with the same work.

## Design

A room view model holds the SDK `Room` as `Model`. A command can use it directly:

```cs
await Model.PinMessageAsync(eventId, Chat.Lifetime);
```

- **Rooms are live.** Sync updates the same object. A `RoomChanged` update tells us what to refresh. By the time Desktop handles it, the room may already contain later changes. Reading individual properties and enumerating returned collections is safe during sync. Separate reads can see different updates. A retained collection keeps its entries, while the `Room` and `RoomUser` objects inside it stay live. See [SDK updates](../docs/sdk.md#updates).
- **Messages describe events.** Keep the SDK's message snapshots and the ordering of messages, edits, deletions and reactions. A message's `Room` is still live. An edit arriving before the UI reads the original message mustn't replace the original event in the queue.
- **The UI owns displayed state.** Keep observable properties where bindings need notifications, calculations are expensive or we need to detect transitions. For example, close search when the selected room becomes encrypted. Keep UI changes on the Avalonia thread. Avoid moving expensive parsing or member scans onto that thread for every message.
- **Use SDK types when they fit.** Keep IDs for links, persisted settings, timeline references and objects we haven't loaded. Avoid turning a room we already hold into a string just to look it up again. Keep useful presentation types such as `MessageDocument` and local uploads. Don't move image resizing, local echo, notification sounds or idle timers into the SDK.

## What's in place

- [x] [SDK room reads](../src/RSMatrix/Models/Room.cs) and sync publication are safe for the live-room use above. The SDK still compares room state before and after sync to decide which updates to emit. It reuses immutable state, including power-level events. It reports changes to the server notice tag, newly loaded memberships and lazy members that matter to direct chats, pending requests or encryption warnings.
- [x] `GetMembersAsync`, `GetBannedUsersAsync` and `GetJoinRequestsAsync` share the first successful full member load per room and session. Sync keeps memberships current after that. Cancelling a waiter leaves the load running. If the caller doing the load cancels, another can retry. `MatrixClient.GetKnownUser` uses the existing user cache without a network request. `RoomPowerLevels.GetRequiredLevel` exposes the SDK's event threshold calculation.
- [x] Removed Desktop's `ChatRoomInfo`. [RoomViewModel](../src/RSMatrix.Desktop/ViewModels/RoomViewModel.cs) refreshes the relevant fields on room changes. [ChatViewModel](../src/RSMatrix.Desktop/ViewModels/ChatViewModel.cs) handles transitions and updates open dialogs. `RoomJoined` introduces the room before its messages. `MessageReceived` carries just the message. Ordinary message delivery no longer walks the room's members, copies thread counts or reapplies room metadata. `ChatSpaceInfo` still groups a live space with the IDs used for the sidebar hierarchy.
- [x] Use SDK permissions, power levels, roles, notification modes, history visibility, join rules, unread counts and contact addresses directly. `MediaReference` retains the SDK `Attachment` for download, streaming, thumbnails and decryption. Two messages can supply different thumbnails or encryption metadata for the same media URI. An edit can replace the file of a message. The cache key therefore combines event ID and media URI. Keep it and the local upload handover.
- [x] Moved pinning, reactions, message source, favourites, room notification mode, pending request lookup, room name, topic, avatar, aliases, directory listing, access rules, history visibility and power levels off `IChatSession`. The interface went from 121 to 98 members. The remaining declarations are in [ChatSession.cs](../src/RSMatrix.Desktop/Chat/ChatSession.cs), with the production implementation in [MatrixChatSession.cs](../src/RSMatrix.Desktop/Matrix/MatrixChatSession.cs).
- [x] Desktop tests can use the real SDK offline. The first migration passed `make build`, 804 SDK tests, 431 Desktop tests and 67 integration tests including the Rust peer. The desktop app was also tested manually.

## Next: messaging and history

History loading, message lookup, latest message, search and thread listing now call the SDK `Room` directly. `RoomViewModel` keeps the oldest and newest loaded SDK `Message` so backward and forward pagination after a jump reuses the server's pagination tokens instead of issuing extra `/context` lookups. `ChatMessage.From` and `ChatReaction.From` share the existing presentation conversion while `SearchResultViewModel`, `ThreadListItemViewModel` and server notices read SDK `Message` fields directly.

For each step, move the caller and its tests together. Delete the corresponding interface member, production wrapper, default fake method and unused types. Keep changes small enough to review. If an SDK change would help multiple consumers, discuss one or two caller examples before adding public API.

- [x] Move older, newer and around-message loading, latest message and single-message lookup to the SDK. Preserve open-at-first-unread, gaps after reconnect, jumping back to live messages, missing reply targets, ignored users, deleted messages and pending local sends. Check `JumpToMessageTests`, `ReadStateTests` and `ChatViewModelTests`. Removed `HistoryPage` and the five `IChatSession` methods.
- [ ] Review `ToChatMessage` and `ChatMessage` alongside `ConversationViewModel`, `TimelineViewModels` and the content parsers. Share one rendering path across sync, history, search, threads, pins and previews. Decide how much of `ChatMessage` is still useful once a received item can retain its SDK `Message`. A pending local message has no SDK event yet. Preserve HTML, mentions, replies, thread summaries, attachments, reactions and filters. Keep `Message.EncryptionSource` through edits and grouping so the plaintext and restored-key indicators stay accurate.
- [x] Use SDK search and thread pages directly where possible. Preserve cancellation, stale-result handling, ordering, highlights, pagination and thread unread counts. Check `SearchTests`, `SpaceAndThreadTests` and `PinnedMessagesTests`. Removed `ChatSearchPage`, `ChatThreadsPage`, `SearchMessagesAsync` and `GetThreadsAsync`.
- [ ] Move read markers, first unread, thread reads, typing and reaction reloads. Keep visibility, focus, scroll position and local unread decisions in Desktop. Verify that a late response can't overwrite a newer one or move a read marker backwards.
- [ ] Move sending, editing, deleting and file uploads. Keep transaction IDs stable across retries and reconcile the local echo exactly once whether sync or the send response arrives first. Preserve mention formatting, reply and thread targets, reopening upload streams, thumbnails and encrypted sends. Check `EditAndDeleteTests`, `MentionTests`, `UploadTests`, `MediaLoaderTests` and `TypingTests`.

## Remaining work

- [ ] **People and moderation.** Use `RoomUser`, `User`, bans, invites and join requests where they already have the data or action. Keep room-specific names and avatars distinct from account profiles. Review `ChatMember`, `ChatUser`, `ResolveUsers` and request tracking. Preserve permission checks, ignored and muted users, knock withdrawal, invite expiry and encryption warnings across rooms.
- [ ] **Rooms and spaces.** Move invites, leave, upgrade and replacement, enabling encryption, direct chats, room and space creation, child links, directory browsing, previews and knocks. Preserve confirmation dialogs, useful server error messages and opening a room only after joining. Check space ordering, cycles and unjoined entries. Remove the adapter's room lookup dictionary when the remaining callers no longer need it.
- [ ] **Client-wide operations.** Decide how the signed-in view models get `MatrixClient` and who owns its lifetime. Migrate media downloads, presence, notification preferences, profile and contact management, devices, password and account flows. Keep browser launch, local storage choices and user-facing errors in Desktop. Keep encryption setup, verification, recovery and identity resets explicit. Preserve sign-out, locked-account handling and cancellation on disposal.
- [ ] **Event delivery and session lifetime.** Review `MatrixChatSession` construction, `ForwardUpdatesAsync`, `ForwardUpdate`, `ForwardReceipts` and `ChatViewModel.RunAsync` together. Decide whether to consume `client.Updates` directly or retain a small Desktop event processor. Keep one reader. Introduce initial rooms and spaces, avoid duplicating latest messages, and drain buffered updates before announcing online so offline messages don't trigger live alerts. Preserve skipped-message handling, per-thread receipts, request lifetimes, connection errors and orderly shutdown. Remove redundant channels, event translations and caches where possible.
- [ ] **Finish the boundary.** Review remaining `IChatSession`, `MatrixChatSession`, `TestChatSession` and `Chat*` types. Remove the interface and fake if their remaining jobs are covered. Document any deliberately retained responsibilities. Update SDK docs and changelog where behavior changed, then archive this plan.

## Testing the migration

[MatrixTestContext](../src/RSMatrix.Tests/MatrixTestContext.cs) is linked into Desktop tests. `InternalsVisibleTo` lets tests construct a real `MatrixClient` with an in-memory HTTP handler, inspect requests and supply sync responses. Keep SDK internals private to production consumers.

- [TestRoom](../src/RSMatrix.Desktop.Tests/TestRoom.cs) is an immutable test fixture. `chat.Join`, `chat.UpdateRoom` and `chat.Receive` use a live room from the test session's context. `Receive` can join a missing room for convenience. Change metadata explicitly. For targeted refresh tests, apply a specific `RoomChange`; the fixture's default full refresh can hide missing signals.
- [TestChatSession](../src/RSMatrix.Desktop.Tests/TestChatSession.cs) still supplies controlled results for operations awaiting migration. `EchoStateAsync` feeds state writes back through sync. Many SDK operations wait for sync even after successful HTTP responses. Use bounded waits. Keep tests that deliberately complete operations out of order; don't replace them with timing assumptions or build a second homeserver in the test project.
- [MatrixChatSessionTests](../src/RSMatrix.Desktop.Tests/MatrixChatSessionTests.cs) demonstrates exercising the real adapter and SDK offline. When it owns the update reader, consume its events rather than draining the SDK channel separately. Keep coverage of queued room changes, distinct message snapshots, DM partners, encryption warnings and attachment identity.

Run `make test-desktop` after each migration. Run `make build` and `make test` for SDK changes, and `make test-integration` against local Synapse for sync, session or encryption changes. Before finishing, check the running app with a seeded test account: initial sync and reconnect, fast messages in a large room, thread badges, room settings, encrypted media and local echo. The removed work is clear from the code; measure before making numerical performance claims.
