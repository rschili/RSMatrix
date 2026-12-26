---
description: Simplify Desktop by using live SDK rooms and messages directly and retiring the duplicate chat session API.
status: active
---

# ChatSessionThinning

I want Desktop to be a good example of how to use RSMatrix. When the SDK already offers an operation, the view model should be able to call it directly. When something useful is missing, consider adding it to the SDK. Keep the decisions about how to present chat in Desktop.

This is a diet story for Desktop and its tests: the codebase should end up lighter, simpler and easier to follow. Ending a thinning step heavier than before—for instance by replacing small adapter wrappers with verbose fake HTTP routers in tests—is a failure.

`IChatSession` originally let us run the app with sample data while much of the SDK was missing. That mode is gone, yet even tests for simple display rules often depend on `IChatSession` and `TestChatSession`. Aim to remove `IChatSession` and `TestChatSession`, and trim low-value plumbing tests instead of re-implementing a mock homeserver to keep them passing. Keep a smaller abstraction only where we find a concrete need. Splitting the same methods across a dozen interfaces would leave us with the same work.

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
- [x] Moved pinning, reactions, message source, favourites, room notification mode, pending request lookup, room name, topic, avatar, aliases, directory listing, access rules, history visibility and power levels off `IChatSession`. Across all steps so far the interface went from 121 to 23 members, including `Client`. The remaining declarations are in [ChatSession.cs](../src/RSMatrix.Desktop/Chat/ChatSession.cs), with the production implementation in [MatrixChatSession.cs](../src/RSMatrix.Desktop/Matrix/MatrixChatSession.cs).
- [x] Desktop tests can use the real SDK offline. The first migration passed `make build`, 804 SDK tests, 431 Desktop tests and 67 integration tests including the Rust peer. The desktop app was also tested manually.

## Messaging and history

History loading, message lookup, latest message, search, thread listing and live message delivery now use SDK `Message` and `Reaction` directly. `RoomViewModel` keeps the oldest and newest loaded SDK `Message` so backward and forward pagination after a jump reuses the server's pagination tokens instead of issuing extra `/context` lookups. Search, thread cards, pins and server notices read SDK `Message` fields directly. Opening a thread reuses the root from its card when the timeline doesn't have it.

For each step, move the caller and its tests together. Delete the corresponding interface member, production wrapper, default fake method and unused types. Keep changes small enough to review. If an SDK change would help multiple consumers, discuss one or two caller examples before adding public API.

- [x] Move older, newer and around-message loading, latest message and single-message lookup to the SDK. Preserve open-at-first-unread, gaps after reconnect, jumping back to live messages, missing reply targets, ignored users, deleted messages and pending local sends. Check `JumpToMessageTests`, `ReadStateTests` and `ChatViewModelTests`. Removed `HistoryPage` and the five `IChatSession` methods.
- [x] **Trim the history tests.** Removed the five per-file HTTP routers, combined overlapping search and jump tests and kept the reconnect, local echo, focus and stale response cases. Jump tests check both pagination tokens. Desktop and its tests are both smaller than before `f0135b0`.
- [x] **Message presentation.** Removed `ChatMessageKind`, `ChatServerNotice` and `ChatThreadSummary`, including recursive conversion of the latest reply. Timeline and pins share [MessageDocument.From](../src/RSMatrix.Desktop/Content/MessageDocument.cs) for HTML, text, stickers and attachments. Pins load and render off the UI thread with bounded concurrency. Sidebar previews retain the text and sender needed for filtering without holding rich content. Message cards share timestamp formatting.
- [x] **Use SDK `Message` for delivery and history.** Removed `ChatMessage`, `ChatReaction`, `ToChatMessage`, `ToChatReactions` and the five conversion wrappers. [MessageDocument](../src/RSMatrix.Desktop/Content/MessageDocument.cs) caches parsed documents per `Message` via `ConditionalWeakTable` and parses off the UI thread during session delivery and history loads (`Prepare` / `PrepareAsync`). Local pending sends, optimistic edits and deletions live in `MessageViewModel`'s displayed content with a content version guard so late echoes and failed edits/deletions don't overwrite newer updates. Confirmed local sends carry their event ID into the room preview.
- [x] Use SDK search and thread pages directly where possible. Preserve cancellation, stale-result handling, ordering, highlights, pagination and thread unread counts. Check `SearchTests`, `SpaceAndThreadTests` and `PinnedMessagesTests`. Removed `ChatSearchPage`, `ChatThreadsPage`, `SearchMessagesAsync` and `GetThreadsAsync`.
- [x] Moved read markers, first unread, thread reads, typing and reaction reloads to SDK rooms and messages. Desktop decides what the reader saw. A jump supersedes a pending unread lookup. Reaction reloads get a fresh message because `Message.GetReactionsAsync` can return a retained list. Each displayed row tracks content and reaction requests separately so a late response can't overwrite a newer reload or sync update. Tests check SDK receipts directly and share the edit and deletion rollback cases.
- [x] Moved text, edits, deletions, files and images to `Room`. Desktop supplies mentions, reply and thread targets, transaction IDs, thumbnails and progress streams. The SDK handles encryption and retries. Tests control the send response and sync echo independently and check rollback, media handover, cancellation and progress after a rewind.

## People, rooms and spaces

- [x] Moved invitations, kicks, bans, unbans and ban lists to SDK rooms. Pending invitations and join requests keep `RoomInvite` and `JoinRequest` for the question and settings views. Removed the adapter's invite dictionary, `ChatBan` and `ChatRemoval`.
- [x] Moved leaving, upgrading, joining replacements, enabling encryption and linking space children to SDK rooms. Use `RoomLink` for links and addresses and one server name for local addresses. A fresh directory search or space refresh resets pagination even while a previous page is in flight.
- [x] The member sidebar, user cards, mention suggestions and room settings use `Room.GetMembersAsync`. Only the sidebar and cards need `ChatMember` snapshots. `ChatUser.From(RoomUser)` keeps room names and avatars separate from `ChatUser.From(User)` for account profiles. Account settings resolve ignored and muted IDs with `Client.GetKnownUser`. Notification checks use the SDK sets directly.

## Client access

- [x] `MatrixChatSession` owns the signed-in client and reads its updates. `ChatViewModel` exposes `Client` alongside `Lifetime`. View models with a chat use `await chat.Client.GetDevicesAsync(chat.Lifetime)`. Components that only need the SDK take `MatrixClient` directly. Signing out calls `Client.LogoutAsync` before disposing the chat. Closing chat cancels its lifetime and disposes the session.
- [x] Moved media downloads, presence, notifications, invite blocking, user profiles, contacts, devices, password changes and resets, account deactivation, browser account links and server information to SDK calls. Desktop keeps idle timers, media caching, browser launch, confirmation questions and friendly error messages. Tests can supply capabilities and OAuth account metadata to the offline client.

## Remaining work

- [ ] **Rooms and spaces.** Move direct chats, room and space creation, directory browsing, previews and knocks. Preserve confirmation dialogs, knock withdrawal, useful server error messages and opening a room only after joining. Review duplicated join rules in `ManageRoomsViewModel` and `RoomPreviewViewModel`. Check space ordering, cycles and unjoined entries. Remove the adapter's room lookup dictionary when the remaining callers no longer need it.
- [ ] **Encryption.** Review device security, key backup, accepting changed keys, verification requests, setup and resets together. Keep explicit user decisions, friendly cancellation messages and the development recovery key file. Tests still use controlled encryption results for these flows.
- [ ] **Event delivery and session lifetime.** Review `MatrixChatSession` construction, `ForwardUpdatesAsync`, `ForwardUpdate`, `ForwardReceipts` and `ChatViewModel.RunAsync` together. Decide whether to consume `client.Updates` directly or retain a small Desktop event processor. Keep one reader. Introduce initial rooms and spaces, avoid duplicating latest messages, and drain buffered updates before announcing online so offline messages don't trigger live alerts. Preserve skipped-message handling, per-thread receipts, invite expiry, request tracking, locked accounts, connection errors and orderly shutdown. Remove redundant channels, event translations and caches where possible.
- [ ] **Finish the boundary.** Review remaining `IChatSession`, `MatrixChatSession`, `TestChatSession` and `Chat*` types. Remove the interface and fake if their remaining jobs are covered. Document any deliberately retained responsibilities. Update SDK docs and changelog where behavior changed, then archive this plan.

## Testing the migration

SDK unit tests and integration tests carry the main weight for protocol behavior, sync and encryption. Desktop tests earn their keep by protecting Desktop-owned logic that is hard to catch by running the app:

- **Keep strong:** pure presentation/parsing/storage helpers (`MatrixHtmlParser`, `PlainTextParser`, `RoomTimeline`, `Settings`, `Mentions`, `MessageFilters`, formatting) and subtle UX state machines (local echo vs sync echo ordering, read-state and focus rules, jumping/reloading across gaps, media/upload caching and retries, stale async response guards).
- **Trim as we go:** thin ViewModel plumbing tests that only check a command forwarded a call to the SDK and copied an exception message into `ErrorText`. Delete those tests instead of building per-file fake Matrix HTTP endpoints to keep them alive.
- **Keep fixtures small:** construct SDK messages directly for presentation tests. Use offline sync or controlled HTTP responses where delivery order, pagination or cancellation matters. Consider one opt-in Synapse round trip when changing session startup and event delivery: send from Desktop, observe the sync echo and check that one confirmed row remains. Keep both arrival orders covered offline.
- **Check net weight:** after each chunk, check `git diff --stat` separately for `src/RSMatrix.Desktop` and `src/RSMatrix.Desktop.Tests`. If keeping a test requires another fake endpoint, reconsider the test before adding the endpoint.

[MatrixTestContext](../src/RSMatrix.Tests/MatrixTestContext.cs) is linked into Desktop tests. `InternalsVisibleTo` lets tests construct a real `MatrixClient` with an in-memory HTTP handler, inspect requests and supply sync responses. Keep SDK internals private to production consumers.

- [TestRoom](../src/RSMatrix.Desktop.Tests/TestRoom.cs) is an immutable test fixture. `Members` and `InvitedMembers` seed room membership. `chat.Join`, `chat.UpdateRoom` and `chat.Receive` use a live room from the test session's context. `Receive` can join a missing room for convenience. Change metadata explicitly. For targeted refresh tests, apply a specific `RoomChange`; the fixture's default full refresh can hide missing signals.
- [TestChatSession](../src/RSMatrix.Desktop.Tests/TestChatSession.cs) supplies controlled results for operations awaiting migration. `CacheMessage` seeds SDK history without emitting updates. `RespondOnce` queues a response by path suffix. `DelayResponse` lets a test choose when it completes. Send and redaction paths omit the generated transaction ID for matching. `EchoStateAsync` feeds state writes back through sync. Await the operation when possible. For changes with no task to await, [Wait.UntilAsync](../src/RSMatrix.Desktop.Tests/Wait.cs) reports the condition on timeout.
- [MatrixChatSessionTests](../src/RSMatrix.Desktop.Tests/MatrixChatSessionTests.cs) demonstrates exercising the real adapter and SDK offline. When it owns the update reader, consume its events rather than draining the SDK channel separately. Keep coverage of queued room changes, distinct message snapshots, DM partners, encryption warnings and attachment identity.

Run `make test-desktop` after each migration. Run `make build` and `make test` for SDK changes, and `make test-integration` against local Synapse for sync, session or encryption changes. Before finishing, check the running app with a seeded test account: initial sync and reconnect, fast messages in a large room, thread badges, room settings, encrypted media and local echo. The removed work is clear from the code; measure before making numerical performance claims.
