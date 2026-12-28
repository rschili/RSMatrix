# Restoring room state after a restart on Continuwuity

RSMatrix requests one timeline event per joined room when rebuilding state on resume. A limit of zero causes Continuwuity to omit room state. The SDK applies state changes from that one event and leaves message delivery and history pagination to the next sync.

## What we saw

After a fresh sign-in on `continuwuity.rocks`, Desktop showed two spaces and four rooms with names and avatars. After restarting, the account was online and all six entries appeared as “Empty room”. One had a message preview and opening it showed history. When messages arrived in another room, its name and avatar came back. The other five entries stayed empty. A Synapse account in the same window continued to work.

A second restart lost the recovered name too. Changing only `room.timeline.limit` from `0` to `1` for the first request on resume restored both spaces and all four rooms. We didn't capture the public server's sync responses or establish its exact build. The source explains the result and gives us a way to reproduce it on a disposable server.

This differs from the [Synapse quick restart issue](synapse-quick-restarts.md). Synapse reused a snapshot from before a room was joined or renamed. Here the room IDs were present, even on the first resume, but the client lacked the state that identifies a space, links its children and gives a room its name. Missing state can also affect whether the SDK recognizes an encrypted room.

## Why the timeline limit affects room state

[Matrix v1.20, Syncing](https://spec.matrix.org/v1.20/client-server-api/#syncing) describes an initial `GET /_matrix/client/v3/sync` without `since`. By default, `rooms.join[roomId].state` describes the room at the start of the returned timeline. The client applies state events in `timeline` to reach the end. Lazy loading limits the membership events returned. It doesn't exclude room names, creation events or encryption settings.

In Continuwuity revision `a028c8ef6`:

1. [`load_timeline`](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/sync/mod.rs#L142) takes at most the requested number of events. A limit of zero always produces an empty list.
2. [`build_state_events`](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/sync/v3/joined.rs#L568) treats an empty list as evidence that no state changed. It returns no state before checking for initial sync or `full_state`. Filtering out all timeline events makes even a room with extensive history look quiet to that check.
3. With a nonempty timeline, [`build_state_initial`](https://forgejo.ellis.link/continuwuation/continuwuity/src/commit/a028c8ef6a00523a90ffe766d391ca9d6fe3690e/src/api/client/sync/v3/state.rs#L33) can leave a state event out of `state` if it appears in `timeline`. Dropping the whole timeline would lose a rename or encryption setting if it happened to be the latest event.

## How RSMatrix resumes

The SDK saves a sync position with the session and keeps rooms in memory. A fresh login has no saved position, so one ordinary initial sync supplies both room state and recent history. On resume, [MatrixClient](../src/RSMatrix/MatrixClient.cs) makes two requests before reporting that the client is ready:

1. **Rebuild current state.** Request `/sync` without `since`, with lazy-loaded members and a timeline limit of one. This supplies quiet rooms, spaces, receipts, unread counts and account data. [SyncResponseHandler](../src/RSMatrix/SyncResponseHandler.cs) applies state events and redactions of current state from the snapshot timeline. It skips ordinary messages, their read positions and the timeline's `prev_batch` token. To-device events and device list changes wait for the second request.
2. **Catch up.** Request `/sync` from the stored position with the regular filter and no long-poll timeout. Handle room keys and missed messages in the usual order. Save the new position and continue long polling.

Suppose someone sent A, B and C while the client was offline. The first response may contain C. Caching it then would put it ahead of A and B and cause the ordinary duplicate check to skip C during catch-up. Decrypting it early could also run before its room key arrives. In a quiet room the one event might instead be an older message. Saving `prev_batch` while dropping the message would start history before that message and leave a gap.

## Trade-offs

The extra cost is up to one timeline event per room, plus associated data such as the sender's membership. We haven't measured the impact on large accounts. The request count stays constant without a persistent room cache or special cases for individual servers.

- `GET /joined_rooms` supplies IDs only. Following it with `/rooms/{roomId}/state` for every room would load full membership, require a request per room and still leave us without receipts and account data.
- A single `/sync?since=…&full_state=true` could request state alongside missed messages. The same early return affects quiet rooms on Continuwuity. Full room state also doesn't guarantee a fresh snapshot of unchanged account data or receipts.
- Setting the limit to one only on affected servers would require identifying implementations and versions or detecting incomplete state and retrying. We use the same request for all servers.

## Regression checks

Run `make matrix-up` and `make test-integration` with the [local homeservers](../src/RSMatrix.IntegrationTests/Homeserver/README.md). The [session test](../src/RSMatrix.IntegrationTests/SessionTests.cs) uses the same scenario on Synapse and Continuwuity. A rename is the last event in a quiet room before shutdown. In a second room the client sees one message before shutdown and misses A, B and C. After resuming the stored session, check the quiet room's name, delivery of A, B and C exactly once in order, and continuous history back to the earlier message.

The same restart test passed locally on Synapse v1.167.1 and Continuwuity v26.11.1 with the one-event limit. This covers password sessions on both servers. The public observation was on an OAuth session; the SDK uses the same sync code for both.

The [SDK unit tests](../src/RSMatrix.Tests/SessionResumeTests.cs) control which events land in `state` and `timeline`, independently of how a particular server chooses to split them. They also check the history boundary in a quiet room. To reproduce the original issue locally, change only the resume snapshot's limit to zero and rerun the session test against an affected Continuwuity release.
