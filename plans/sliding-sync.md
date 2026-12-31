---
description: Can Desktop keep badges and room details current without receiving timelines for closed rooms?
status: parked
---

# Sync alternatives for Desktop

**Keep traditional sync. Revisit around June 2027.** Startup time and background traffic haven't caused a practical problem for Desktop. The [local spike](../notes/sync-spike.md) found gaps in notification counts, membership and encryption updates. We didn't measure sustained background traffic.

## What would make a switch worthwhile?

- Closed rooms receive no timelines, typing or other people's receipts. Notification badges, names, avatars, membership and space links stay current, including after a restart.
- The SDK knows whether each room is encrypted before showing it as unencrypted or allowing a plaintext send. It preserves previously known encryption.
- `LoginAsync` and `ResumeAsync` still return with a complete room list. We have no persistent room cache. Opening a conversation can load history through [`GetMessagesAsync`](../src/RSMatrix.Desktop/ViewModels/RoomViewModel.cs).

Bots that need messages from every room can keep traditional sync. If receipt traffic becomes a problem, try [traditional sync's room filter for ephemeral events](../notes/sync-spike.md#selective-receipts-with-traditional-sync) first. The [decision to defer `use_state_after`](../notes/matrix-feature-discovery.md#traditional-sync-which-state-won) is independent of these alternatives.

## Simplified Sliding Sync

[MSC4186](https://github.com/matrix-org/matrix-spec-proposals/blob/main/proposals/4186-simplified-sliding-sync.md) was accepted in June 2026 and isn't in [Matrix v1.20](https://spec.matrix.org/v1.20/client-server-api/#syncing). Recheck the published format and server support. The deployed `org.matrix.simplified_msc3575` API differs from the accepted proposal in how it sends positions, ranges, state selectors and membership. The original [MSC3575](https://github.com/matrix-org/matrix-spec-proposals/pull/3575) is out of scope.

One unfiltered list covered every joined room, space and invitation in our tests. The blockers were live updates: Synapse returned zero notification counts, Continuwuity omitted departures and at a timeline limit of zero it missed encryption changes. Retest these before designing an API.

If we proceed, let callers opt in and replace the set of foreground rooms after connecting. The SDK would keep the whole room list current regardless of selection. Interrupt a pending poll when the selection changes. Once response processing starts, finish applying it before advancing `pos`. Test recovery from `M_UNKNOWN_POS`, to-device progress and key delivery before timeline decryption. [Expanding a subscription](../notes/sync-spike.md#opening-rooms-and-changing-subscriptions) can replay history as new messages if we feed it directly to today's handler.

## A related experiment: Paginated Sync

At the time of the spike, [MSC4525](https://github.com/matrix-org/matrix-spec-proposals/pull/4525) and the [Synapse experiment](https://github.com/element-hq/synapse/pull/20073) were open. Neither local server advertised `org.matrix.msc4525`.

The proposal pages through rooms with outstanding updates, favouring recent activity, then long-polls. Separate initial history and live limits let us request one preview while still receiving bursts of new messages. We'd have to drain the backlog before returning from login. With one state selection per connection and no room subscriptions, check how much traffic closed rooms would still generate.

## Client references

- [Element X Android](https://github.com/element-hq/element-x-android/blob/1ebe7245889333f1d26cffc7458fe8624fdbe4ac/libraries/matrix/impl/src/main/kotlin/io/element/android/libraries/matrix/impl/RustMatrixClientFactory.kt) requires SSS and uses persistent storage. The [Rust SDK](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk-ui/src/room_list_service/mod.rs) starts with 20 rooms, then [grows the range automatically](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk-ui/src/room_list_service/state.rs). Its startup signals can precede complete coverage.
- Android [replaces subscriptions](https://github.com/element-hq/element-x-android/blob/1ebe7245889333f1d26cffc7458fe8624fdbe4ac/libraries/matrix/impl/src/main/kotlin/io/element/android/libraries/matrix/impl/room/RoomSyncSubscriber.kt) with the open conversation or [visible rooms plus a margin](https://github.com/element-hq/element-x-android/blob/1ebe7245889333f1d26cffc7458fe8624fdbe4ac/features/home/impl/src/main/kotlin/io/element/android/features/home/impl/datasource/RoomListDataSource.kt). Rust [interrupts polls](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk/src/sliding_sync/mod.rs) and [checks unknown encryption state before sending](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk/src/room/mod.rs#L1136-L1192).
- [Element Web](https://github.com/element-hq/element-web/blob/483f34012c0506e551b944bea85fb8b6656fe015/apps/web/src/settings/Settings.tsx#L583) defaults to traditional sync. Its [developer Labs option](https://github.com/element-hq/element-web/blob/483f34012c0506e551b944bea85fb8b6656fe015/apps/web/src/SlidingSyncManager.ts) grows overlapping lists and requests 50 events for opened conversations.
