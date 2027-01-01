# Different Matrix HQ histories across homeservers

On 2026-12-31, RSMatrix Desktop showed Matrix HQ (`#matrix:matrix.org`) as quiet since December 23 on `continuwuity.rocks`. After joining the same room on `matrix.org`, Desktop showed active discussions. Both homeservers reported the same room ID and room version 12.

We queried `GET /_matrix/client/v3/rooms/{roomId}/messages?dir=b&limit=100` directly on each homeserver, bypassing SDK sync and Desktop rendering. Times are UTC. We compared the highest `origin_server_ts` for each event type in each page because events arrived out of timestamp order.

| Homeserver | Queried | Latest message | Latest membership event | Joined members in public room summary |
| --- | --- | --- | --- | ---: |
| `continuwuity.rocks` | 21:37 | Dec 23 00:04 | Dec 29 10:35 | 8,379 |
| `matrix.org` | 21:44 | Dec 31 20:45 | Dec 31 20:28 | 8,426 |

The Continuwuity page had three messages from December 22–23, then jumped back to November 17–18. The latest messages on matrix.org already predated both requests.

The discrepancy was visible in the homeservers' history responses. Federation trouble is plausible, but these results cannot tell us whether the server received the events or why it omitted them from this page. The member counts alone don't establish a cause. This differs from [missing room state after restarting Desktop](continuwuity-session-resume.md).

## Looking up a missing message by ID

At 21:57 UTC, `continuwuity.rocks` returned 200 for `/context` on the December 23 message. For the December 31 20:45:16 message seen on matrix.org, `/context` returned 404, `/event` returned 200 with the expected ID and timestamp, then `/context` still returned 404.

In revision `a028c8ef6`, [`/context`](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/context.rs#L58) needs a visible event with a local timeline position. [`/event`](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/room/event.rs#L34) can also return an event stored outside the timeline (an outlier) or fetch it from a peer. [Fetching one event](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/service/rooms/timeline/backfill.rs#L149) skips [timeline insertion](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/service/rooms/event_handler/handle_incoming_pdu.rs#L131). The result is consistent with an outlier. It doesn't tell us whether the event was already stored before the lookup or why ordinary delivery fell behind.

## Incoming federation limits

In revision `a028c8ef6`, Continuwuity [accepts one active transaction per sending server](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/service/transactions/mod.rs#L163) and 150 across all servers by default. A different transaction over either limit gets `M_LIMIT_EXCEEDED`. The [50-second response timeout](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/server/send.rs#L101) returns the same error while processing continues. Retrying the same transaction ID can retrieve the result.

These limits apply across rooms. A slow transaction can delay other deliveries from the same server. Separately, [individual events can fail](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/server/send.rs#L359) even when the transaction succeeds. Neither observation establishes what happened in Matrix HQ.

## What a history request checks

In Continuwuity revision `a028c8ef6`, a [backward request without a start token](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/message.rs#L94) starts at the newest end of the local timeline and filters events for the requesting account. [Backfill](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/service/rooms/timeline/backfill.rs#L42) only asks peers for older history when pagination reaches the oldest local event. Repeating our request won't fetch a missing recent week from peers.

When an incoming event references missing predecessors, [gap recovery](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/service/rooms/event_handler/fetch_and_handle_outliers.rs#L345) stops looking further back once it has found `max_fetch_prev_events` events (default 1,024) and returns what it found. This can leave an older gap but doesn't explain why new messages stopped appearing.

The [retry delay for failed event fetches](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/service/rooms/event_handler/mod.rs#L138) applies per event ID. With defaults, successive failures delay the next attempt by 10, 20, 30 seconds and so on. A single failed event fetch doesn't put an entire room on hold.

Separately, if [resolving a federation destination fails](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/service/federation/execute.rs#L157), Continuwuity can suspend outgoing requests to that server for 90 days. [An authenticated incoming request from that peer](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/router/auth.rs#L155) clears the delay. This could interfere with fetching missing events, but doesn't block incoming deliveries. We don't know the public server's revision, settings or whether either delay applied.

We reported the discrepancy in the Continuwuity support channel and are awaiting a response. No RSMatrix change planned. If a similar report comes up, compare the same room ID and raw history pages before investigating client sync or rendering.
