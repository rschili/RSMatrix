---
description: Could Simplified Sliding Sync reduce startup and background traffic while keeping a complete room list and a simple SDK for Desktop and bots?
status: parked
---

# Sliding Sync

We want Desktop to start quickly, show every joined room and space, and spend little time processing conversations we're not reading. Keep classic sync for now. This plan collects what we know and what we'd want to measure before deciding whether to support another sync protocol.

## How we got two versions

Both versions use HTTP long polling. A client describes the rooms it's interested in and how much information it wants for each. It can change that selection while sync runs. This addresses the cost of initial sync, catching up after time away and following many busy rooms. It doesn't change [federation traffic](../notes/federation-scaling.md) or wake a suspended app. Mobile push notifications are a separate mechanism.

| | Original Sliding Sync | Simplified Sliding Sync |
| --- | --- | --- |
| Proposal | [MSC3575](https://github.com/matrix-org/matrix-spec-proposals/pull/3575), opened December 2021, closed without acceptance in January 2025 | [MSC4186](https://github.com/matrix-org/matrix-spec-proposals/pull/4186), opened August 2024, accepted June 2026 |
| Room list | Client chooses a sort order. Server tells it how to maintain an ordered window, including insertions, deletions and invalidations. | Server selects rooms by recent activity and returns changed room data. Client decides how to display it. |
| Deployment | Early Element X deployments used a separate proxy in front of classic sync. | [Synapse 1.114](https://github.com/element-hq/synapse/releases/tag/v1.114.0) enabled native support by default in September 2024. Element X could drop the proxy. |

Suppose a quiet room gets a message and moves from position 17 to the top. Originally the client might have to delete entry 17, insert the room at 0 and apply the room update. With Simplified Sliding Sync it receives the room update and can leave the room exactly where it belongs in a locally sorted space or favourites list.

That distinction matters when choosing a range. The server's 20 most recently active rooms can differ from the 20 visible in our sidebar. A range alone won't keep an alphabetical list, pinned favourites or a space tree up to date. Both versions also let us subscribe to a specific room by ID regardless of its position.

Neither version appears in [Matrix v1.20](https://spec.matrix.org/v1.20/client-server-api/#syncing) or its [client feature profiles](https://spec.matrix.org/v1.20/client-server-api/#feature-profiles). Those profiles describe client capabilities. They give us little guidance on SDK architecture. Sliding Sync had already been in production for years by the time the simplified proposal was accepted.

## What clients and servers use

- [Element Web](https://github.com/element-hq/element-web/blob/483f34012c0506e551b944bea85fb8b6656fe015/apps/web/src/settings/Settings.tsx#L583) and its Desktop wrapper default to classic sync. Simplified Sliding Sync is a developer Labs option with a warning. [Startup](https://github.com/element-hq/element-web/blob/483f34012c0506e551b944bea85fb8b6656fe015/apps/web/src/MatrixClientPeg.ts#L283) checks that setting before enabling it.
- Element X on [Android](https://github.com/element-hq/element-x-android/blob/1ebe7245889333f1d26cffc7458fe8624fdbe4ac/libraries/matrix/impl/src/main/kotlin/io/element/android/libraries/matrix/impl/RustMatrixClientFactory.kt) and [iOS](https://github.com/element-hq/element-x-ios/blob/develop/ElementX/Sources/Services/Client/ClientFactory.swift) uses Simplified Sliding Sync through the Rust SDK. Android asks users to upgrade an unsupported homeserver. The [Rust SDK notification client](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk-ui/src/notification_client.rs) can even fetch just the room mentioned in a push notification.
- We checked `GET /_matrix/client/versions` on matrix.org and our local Synapse and Continuwuity. All three advertised `org.matrix.simplified_msc3575: true` in `unstable_features`. Despite the number, that's **Simplified** Sliding Sync. RSMatrix already reads this response during connection setup.

The deployed API differs from the [accepted proposal](https://github.com/matrix-org/matrix-spec-proposals/blob/main/proposals/4186-simplified-sliding-sync.md). Its appendix compares Synapse 1.151 with the proposed API, including changes to state selection, membership and unread counts. Typing and receipts are separate extensions. Check the published spec, [Rust SDK discovery](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk/src/sliding_sync/client.rs) and actual server responses again before choosing which versions to support. The feature flag alone doesn't establish that all the pieces we need work together.

## A related experiment: Paginated Sync

[MSC4525](https://github.com/matrix-org/matrix-spec-proposals/pull/4525) describes what happened when Element X grew its window to cover an entire account. Catching up could again mean one huge response. Keeping a timeline limit of one made even a burst of two events leave a gap. These are the two trade-offs we'd face keeping the complete room list. The proposal links experiments in [Synapse](https://github.com/element-hq/synapse/pull/20073), the Rust SDK and Element X iOS. Its authors describe this as a possible follow-up. Work on MSC4186 continues.

The experiment drops lists, ranges and room subscriptions. The server pages through rooms with outstanding updates, favouring recent activity. Once the backlog is empty, the same loop long-polls. It separates initial history from new arrivals: for example, ask for 50 rooms per response, one preview event on first seeing a room and up to 100 new events per room thereafter. Larger bursts can still leave gaps.

That fits our SDK better in one respect: callers can keep reading `client.Updates` without managing subscriptions. We'd still need to finish paging before promising a complete room list. State selection is fixed across rooms for a connection, so opening a room would rely on ordinary history and member requests. We also lose the ability to request typing and receipts only for the open room. Even if this never ships, compare initial history and live delivery separately in any experiment.

## What we'd consider for RSMatrix

Of the two, only Simplified Sliding Sync looks worth investigating. Desktop already owns room ordering and filtering. We have no use case for implementing the original list operations. Even supporting classic and simplified sync would give us two paths through startup, reconnects and update delivery. Supporting both the experimental and eventual stable APIs could add a third wire format.

### Keep the complete room list

Today [MatrixClient.SyncAsync](../src/RSMatrix/MatrixClient.cs) and [SyncResponseHandler](../src/RSMatrix/SyncResponseHandler.cs) build our live `Room` objects from sync. We don't call `/joined_rooms`. That would add a round trip for IDs and still leave us needing room data.

- On login the first sync fills `client.Rooms` and `client.Spaces`. We don't announce those rooms as new joins or their history as new messages.
- On resume we have a saved sync position but no persistent room or timeline cache. An incremental sync alone would omit quiet rooms. We first load current state without a position, limiting timelines to one event because Continuwuity omitted state at zero. We then continue from the saved position to deliver missed updates.
- Classic sync already lazy-loads members and filters out some state. Callers can opt out of typing, receipts and presence. We need to compare against this baseline.

Our preference is to keep the complete list available when login or resume returns. Try requesting every room with a small amount of data first. Loading the most active rooms first and growing the range as the user scrolls would change what callers can assume about search, spaces, direct chats and missing rooms. A persistent cache could make progressive refresh more attractive later. It solves a separate problem and isn't a prerequisite for Sliding Sync.

### Opening a conversation

One possible arrangement to measure:

1. Sync all rooms and spaces with enough state for names, avatars, membership summaries, upgrades, permissions, encryption, space relationships, unread counts and sidebar previews. Try one timeline event per room. Check what happens when that event is a reaction or state change.
2. When the user opens a room, request a longer timeline, members for the senders, typing and receipts for that room. Keep `GetMembersAsync()` for a full member list and `GetMessagesAsync()` for older history.
3. On switching rooms, move the extra requests to the new room. Keep the baseline running throughout. The SDK can cancel an outstanding poll, discard its response and issue a new request from the last applied position. It needn't wait for Desktop to choose a room before receiving updates.

The server combines overlapping requests. Increasing a timeline limit can bring back older events we've already seen. Expanding requested state may take longer than a round trip: MSC4186 notes that Synapse can wait for another room update. Check both servers before relying on immediate results.

### What callers might see

We'd like to keep live `Room` objects, the timeline cache and the single `client.Updates` channel. One sketch for a caller that opts into selective sync:

```csharp
await using var client = await MatrixClient.ResumeAsync(session, syncMode: SyncMode.Sliding);
Room room = client.Rooms.First(r => r.DisplayName == "General");

using var subscription = room.Subscribe(
    timelineLimit: 50,
    optionalUpdates: OptionalUpdates.Typing | OptionalUpdates.Receipts);
```

The subscription would live as long as the conversation view. Disposing it would remove that view's requests. We haven't decided whether an explicit subscription is worth exposing, how a caller knows the extra data is ready, or whether an ordinary history request would be simpler. A server capability tells us what's possible. The caller's expectations should determine whether we can select it automatically or fall back to classic sync.

Stoll is a good reason to keep classic sync. It listens for commands and mentions in every joined room and already uses `OptionalUpdates.None`. There's no foreground conversation to prioritize. MSC4186 also leaves out classic timeline event filtering, useful for other bots.

### Questions that could change the design

- **Delivery:** A one-event limit on every poll could skip messages in a burst. How do we distinguish missed events, newly loaded history and live messages? Check `NewMessage`, `RoomChange.MessagesSkipped`, local echoes, unread state and notification sounds when switching rooms or reconnecting. Never replay old commands to bots as new.
- **State:** [Classic sync can already separate current state from timeline events](../notes/matrix-feature-discovery.md#classic-sync-which-state-won). Which properties can callers safely use before opening a room? Missing encryption state must never lead to a plaintext send. Some SDK operations wait for sync to confirm a change. Make sure those waits can finish even for a room outside the current selection.
- **Resume:** A sliding sync position belongs to a server-side connection that can expire. How do we recover after expiry or switching protocols without a cached room list? Keep existing session files readable and preserve the order of device key processing and timeline decryption.
- **Background rooms:** Which receipts and account data does Desktop need even in closed rooms? Check read markers across devices, thread counts, invites and changes to space membership. Review [Desktop's update handling](../src/RSMatrix.Desktop/ViewModels/ChatViewModel.Updates.cs) alongside the SDK.

## First step when we pick this up: a local sync experiment

Compare classic and Simplified Sliding Sync on our local Synapse and Continuwuity before choosing an initial sync shape or a public API. We don't need to wait for Paginated Sync. Borrow its distinction between initial history and live delivery for the experiments. Leave the original Sliding Sync protocol out.

### What to try

Use disposable accounts with comparable rooms on both servers. Start with the Desktop showcase, then try an account with many quiet rooms and a few busy ones. Include nested spaces, an unnamed DM, an encrypted conversation and a room whose latest event is a state change or reaction. Record server versions and advertised features so we can explain differences between runs.

| Approach | Question |
| --- | --- |
| Current classic login and two-request resume | What do we transfer and process today? Which parts dominate startup? |
| Classic with a smaller initial timeline and narrower filters | What can we save without changing protocols? Try a one-event preview followed by the normal live limit. Check what a zero limit actually omits on each server. |
| Simplified, every room from the start | Can one response supply a complete sidebar with selected state and one preview per room? What arrives when we raise the limit for live updates? |
| Simplified, recent rooms first, then grow to all rooms | How much earlier can we open a conversation? How much later do we know about the last quiet room and its place in the space tree? |

For each promising shape, compare expanding the open room through sync with calling `GetMessagesAsync()` and letting ordinary sync continue. Switch rooms during a long poll and send a burst to a background room. Repeat after a short restart and after enough offline activity to leave gaps. Check how much history gets resent, which messages become `NewMessage` updates and whether we can still tell what was missed.

### Capture and compare

- [ ] Capture the request shape and response bodies at the HTTP client boundary for initial sync, catch-up and the first room open. Use only local test data. Omit credentials, keep captures in `temp/` and retain only aggregate results and small illustrative examples.
- [ ] Repeat runs under similar conditions. Separate first and warm runs. Record request count, transferred bytes, decoded JSON size by section, HTTP time and time spent parsing and applying updates. Include follow-up requests for missing data. Compare time to first usable conversation and time to a **complete** sidebar separately.
- [ ] Replay representative responses through a small throwaway adapter. Can both paths populate the same live `Room` objects and reuse our state, timeline and update handling? List any missing data, extra bookkeeping or changes to what callers can assume. Check previews, unread counts, spaces, permissions, encryption and duplicate or missing updates against classic sync.
- [ ] Record a short comparison here for each server. Recommend the simplest shape that delivers the information we need, including where it costs more. Decide whether to keep classic sync alone, tune its filters or prototype Simplified Sliding Sync in the SDK. Remove the experiment once it has answered those questions.
