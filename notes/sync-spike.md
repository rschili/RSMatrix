# Rebuilding rooms without a local cache

[Decision: keep traditional sync](../plans/sliding-sync.md). Both traditional sync and Simplified Sliding Sync (SSS) rebuilt the initial room list. The differences that mattered to Desktop appeared in notification counts, live state changes and the distinction between history and new messages.

## What we tested

Local Synapse 1.167.1 and Continuwuity (test image v26.11.1) advertised `org.matrix.simplified_msc3575: true` in `GET /_matrix/client/versions`. Both returned `404 M_UNRECOGNIZED` for authenticated POSTs to `/_matrix/client/v4/sync` and `/_matrix/client/unstable/org.matrix.msc4525/sync`.

We tried the ten-entry Desktop showcase and disposable accounts on each server. The larger comparison covered 58 rooms, two nested spaces and one pending invitation. Most rooms had only their creation history. We included an unnamed DM in `m.direct`, a room with 25 messages, a room ending in a reaction and two rooms with encryption enabled. We tested `m.room.encryption` state, without exchanging keys or decrypting messages.

- Traditional: `GET /_matrix/client/v3/sync` with [our filter](../src/RSMatrix/MatrixClient.cs) inline, lazy members, optional updates enabled and thread counts requested. We varied `room.timeline.limit` and `use_state_after`.
- SSS: `POST /_matrix/client/unstable/org.matrix.simplified_msc3575/sync?timeout=0` with `pos` in the query for subsequent requests. One unfiltered list with `ranges: [[0,999]]`, a fresh `conn_id` per comparison and `timeline_limit` zero or one. Enabled account data, E2EE, to-device, receipts and typing.
- `required_state`: empty state key for `m.room.create`, `name`, `topic`, `avatar`, `canonical_alias`, `encryption`, `power_levels`, `tombstone`, `history_visibility`, `join_rules` and `pinned_events` (all `m.room.*`), plus `["m.space.child", "*"]`, `["m.room.member", "<own user ID>"]` and `["m.room.member", "$LAZY"]`.

## Startup costs

First response body in decimal kB / elapsed HTTP milliseconds on loopback. Both servers returned uncompressed JSON. These were sequential variants on the same account. They exclude request size, authentication, SDK initialization and rendering.

| Request | Synapse | Continuwuity |
| --- | ---: | ---: |
| Traditional, default timeline | 166 / 290 | 160 / 19 |
| Traditional, limit 1 | 140 / 197 | 143 / 20 |
| Traditional, `use_state_after`, default timeline | 277 / 169 | 274 / 27 |
| Traditional, `use_state_after`, limit 1 | 154 / 172 | 156 / 16 |
| SSS, limit 1 | 156 / 89 | 137 / 20 |
| SSS, limit 0 | 134 / 43 | 120 / 18 |
| `/joined_rooms` then SSS subscriptions only, limit 1 | 3 + 152 / 2 + 84 | 3 + 134 / 1 + 19 |
| SSS, first three then grow to all, limit 1 | 12 + 144 / 8 + 83 | 11 + 126 / 3 + 18 |

Synapse can reuse [stale snapshots](synapse-quick-restarts.md). Four repeats of the traditional limit-one snapshot took 6–8 ms versus 86–90 ms for fresh SSS connections. Continuwuity took 15–18 ms and 18–20 ms respectively. These timings don't establish a login speedup.

With default timelines, `state_after` repeated many creation events already in the timeline. On the more active showcase, shortening traditional history to one event cut Synapse's response from 64 to 35 kB and Continuwuity's from 70 to 35 kB. A reaction as the only event left us without the message to preview.

## Which rooms do we get?

[Matrix v1.20 `/joined_rooms`](https://spec.matrix.org/v1.20/client-server-api/#get_matrixclientv3joined_rooms) requires authentication and has no initial-sync prerequisite. Both servers accepted it before sync. It returns joined IDs without state, invites or a position. We joined one more room after fetching 59 IDs. Subscribing only to those IDs missed the new join and the invitation on both servers.

An unfiltered SSS list returned all 60 joined IDs and the invitation, with `count: 61`. Growing the range returned three entries followed by the other 58. Synapse included list `ops` with IDs; Continuwuity returned just the count.

On leaving or being kicked, Synapse returned our `leave` membership. Continuwuity reduced the count without identifying the departed room, even on the next poll. A count alone can't tell us which room to remove. Traditional sync supplied `rooms.leave` on both.

## Encryption and resolved state

**SSS at zero missed live encryption changes on Continuwuity.** Both servers supplied initial encryption state at limits zero and one. At zero, Continuwuity omitted an existing room when encryption was enabled, on the next poll and after a topic change. A direct state request confirmed encryption. Raising the limit afterwards didn't repair it. [Continuwuity skips incremental rooms with no timeline, account data or receipts](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/sync/v5.rs#L926-L937). At one from the start, both servers returned encryption even when a later topic change pushed it out of the timeline.

**Traditional sync at zero omitted initial state on Continuwuity.** We got all 60 IDs but no creation, space, name or encryption events, even with `use_state_after=true`. Keep at least one event for [state reconstruction](continuwuity-session-resume.md). Synapse included state, but a quick repeat at limit one reused the original `next_batch` and missed newly enabled encryption with and without the flag. Catch-up from a position past the change was empty. This HTTP test didn't exercise the [SDK's record of previously encrypted rooms](../src/RSMatrix/Crypto/EncryptionEngine.cs).

With `use_state_after=true` and a limit of one, both servers included encryption in the initial snapshot. In a subsequent ordinary sync, successive topic changes A and B appeared in the timeline; only B appeared as the resolved topic. We didn't create a federated conflict. For a message without changed state, Synapse sent `state_after: {"events":[]}` and Continuwuity sent `state_after: {}`.

Two cases still need timeline information if we [adopt resolved state](matrix-feature-discovery.md#traditional-sync-which-state-won):

- Redacting a topic produced a timeline redaction on both servers. Neither repeated the topic in `state_after`. Keep [redacting cached content by event ID](https://spec.matrix.org/v1.20/client-server-api/#redactions).
- After a kick, `rooms.leave` confirmed the departure. Both timelines included who removed us, but only Synapse included our membership in `state_after`.

### Continuwuity can omit state during room creation

With `use_state_after=true` on Continuwuity v26.11.1, `CreateRoomAsync` and `CreateSpaceAsync` intermittently waited until cancellation. To reproduce, register fresh clients, let each start long polling, then concurrently create private named rooms with an invite. Inspect successive syncs as the server creates each room. One creator received `m.room.name` in the timeline with empty `state_after`. The next sync brought the invitation and still no resolved name.

Two of 24 creations with the flag timed out in a two-second SDK probe; all 24 without it completed. Integration tests also hit their 90-second timeout. A separate HTTP script with different timing didn't reproduce it. The [server reads current room state and timeline separately](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/sync/v3/joined.rs#L354-L375). We haven't established the exact cause or which other event types are affected.

We deferred the flag on all servers. Skipping it when `/versions` listed any `org.continuwuity.*` key made the integration suite pass, but those keys identify extensions and can change independently of this bug. Applying timeline state on an empty `state_after` would undo conflict resolution on conforming servers.

## Opening rooms and changing subscriptions

With an all-room limit of one, adding a ten-event subscription returned ten messages including the preview, `limited: true` and `num_live: 0` on both servers. Synapse marked `unstable_expanded_timeline`; Continuwuity marked `initial` and repeated state. `/messages?dir=b&from=<prev_batch>` with a limit of nine returned just the nine missing messages. Both servers also supplied a previously unrequested topic when adding a subscription.

We interrupted a pending poll, sent a message and resubmitted from the last applied `pos` with the new subscription. Both returned nine older messages and one live message (`num_live: 1`). We didn't test cancellation during response processing.

After switching to another room, we sent four messages in the old room. Synapse returned only the last one. Continuwuity still returned all four, even in a separate run with `unsubscribe_rooms`. Switching back expanded history again on Synapse and returned nothing on Continuwuity. Raising the whole list to ten then returned 421 timeline events on Synapse and none on Continuwuity.

### Selective receipts with traditional sync

Traditional sync supports room selection for [ephemeral events](https://github.com/matrix-org/matrix-spec/blob/v1.20/data/api/client-server/definitions/sync_filter.yaml) through the [room event filter](https://github.com/matrix-org/matrix-spec/blob/v1.20/data/api/client-server/definitions/room_event_filter.yaml). We changed `room.ephemeral.rooms` between polls from unrestricted to A, B and unrestricted again, keeping `types: ["m.typing", "m.receipt"]`. Both rooms received a message, another user's read receipt and a typing change each round. Inline and uploaded filters behaved alike.

| Restriction | Synapse | Continuwuity |
| --- | --- | --- |
| Traditional, one room selected | Typing and receipts only there | Typing and receipts in both rooms |
| SSS, extensions scoped to the subscribed room (`rooms: [roomId]`, `lists: []`) | Typing and receipts only there | Typing only there, receipts in both rooms |

We haven't checked whether reopening a room restores filtered receipts or how filtering our own receipts affects read state across devices.

## Restart and missed messages

We paused polling, sent four messages, polled, then repeated with 35. Traditional sync switched from a one-event snapshot to the usual live filter. Both servers delivered all four. Of 35, Synapse delivered ten and Continuwuity 30, both marked limited. SSS with a list limit of one and no subscriptions delivered only the newest in each burst on both servers. `/messages` could reach the missing history.

A valid SSS position resumed changes only. A fresh connection rebuilt quiet rooms but classified the latest message as history. Both servers returned `400 M_UNKNOWN_POS` for a position with a different connection ID. We didn't test timed expiry. Both delivered a synthetic to-device event once when we advanced the extension's own `since` from `to_device.next_batch`.

Traditional `since` with `full_state=true` after catching up returned both quiet rooms on Synapse and neither on Continuwuity. Keep [two-step resume](continuwuity-session-resume.md).

## Replaying through RSMatrix

A throwaway adapter mapped responses to `SyncResponse` for [our current handler](../src/RSMatrix/SyncResponseHandler.cs). We mapped `state_after` to `state`, so the handler still applied timeline state. This tested room data only.

- At limit one, both protocols rebuilt 58 rooms (including one DM and two encrypted rooms), two spaces, one subspace link and two child-room links.
- Traditional sync reported 26 notifications on both servers. SSS reported 26 on Continuwuity and **zero** on Synapse. Both supplied DM heroes and `m.direct`. With `$ME` and `$LAZY`, Continuwuity returned no member events. An explicit own ID restored our membership but still missed other senders.
- Passing the expanded timeline straight to our live handler emitted `MessagesSkipped` and **ten false `NewMessage` updates** on both. The handler clears its cache on `limited`. Deduplication alone won't separate newly fetched history from live events.
