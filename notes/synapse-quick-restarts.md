# Stale room state after a quick restart on Synapse

If you resume a session, join a room and restart again within two minutes of the first resume, the room may be missing from the list. An existing room you renamed during that time may show its old name. Restarting after the server’s cache expires restores the current state. You don’t need to rejoin the room or sign in again.

## How to reproduce

We reproduced this on Synapse 1.167.1 with one account and one device. Start with a saved session in two rooms. Use the same data directory throughout and close the client without signing out. Measure time from the first resume.

| Elapsed time | Action and observation |
| --- | --- |
| 0 s | Resume the session. Both rooms appear. |
| 15 s | Create a third room and rename one of the original rooms. Wait for sync to show both changes. |
| 45 s | Send a message in the unchanged room. |
| 55 s | Close the client. |
| 90 s | Resume. The third room is missing and the renamed room has its original name. Close the client again. |
| 126 s | Resume. All three rooms appear with their current names. |

## Why it happens

RSMatrix saves the sync position but keeps room state in memory. On resume, the SDK first requests `/sync` without `since` to rebuild room state. The reproduction used a timeline limit of zero. We now request [one event for compatibility with Continuwuity](continuwuity-session-resume.md). The SDK then requests changes since the saved position to pick up events that arrived while the client was offline.

Synapse [caches sync responses for two minutes by default](https://github.com/element-hq/synapse/blob/v1.167.1/synapse/config/cache.py#L222-L228). The [cache key](https://github.com/element-hq/synapse/blob/v1.167.1/synapse/rest/client/sync.py#L219-L229) includes the user, device, filter and `since` value. The initial state requests at 0 and 90 seconds matched and returned the same `next_batch` token. The cached state predated both changes, while the saved sync position already included them. The incremental sync therefore had neither change to replay.

The [sync spike](sync-spike.md#encryption-and-resolved-state) reproduced stale snapshots at limit one with and without `use_state_after`. A snapshot can predate encryption being enabled. When an encryption store is available, [the SDK remembers previously encrypted rooms](../src/RSMatrix/Crypto/EncryptionEngine.cs) across restarts.

## Decision

We accept this limitation for room listings. We expect few users to change room membership or state and resume the same device again within the cache window. The time between closing and reopening the app alone doesn’t determine whether this happens.

We tried adding a unique field to the initial sync filter on every resume. That fixed the reproduction, but it prevented Synapse from reusing a cached response even when the room state was still current. Recomputing and caching another snapshot can be expensive for accounts with many rooms. We also don’t know how other homeservers handle an unknown filter field. We kept the standard filter.
