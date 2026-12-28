# Malformed Matrix events

[Matrix v1.20 on room events](https://spec.matrix.org/v1.20/client-server-api/#room-event-format) warns that fields can be missing or have unexpected types. [Instant messaging](https://spec.matrix.org/v1.20/client-server-api/#instant-messaging) allows discarding malformed messages or displaying a placeholder. [Stripped state](https://spec.matrix.org/v1.20/client-server-api/#stripped-state) has no event ID or timestamp. Since v1.16, homeservers are expected to prune federated invite data before passing it to clients.

## How the Rust SDK handles malformed events

At `760b18645c2f`, `Raw<T>` lets the rest of a sync deserialize before the SDK interprets individual events. The effect of a parse error depends on what the client has already learned about the room.

- [State collection](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/response_processors/state_events.rs#L59-L80) extracts `type` and `state_key` from state and timeline entries. [Stripped state](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/response_processors/state_events.rs#L284-L332) uses the same approach. [Minimal state events](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/utils.rs#L257-L302) still require the full typed event to deserialize.
- [Room info](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/room/room_info.rs#L252-L289) preserves an existing encryption setting when a replacement fails to parse or lacks an algorithm. An unreadable replacement name or avatar clears the old value. [Knowing the encryption state was synced](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/room/room_info.rs#L880-L899) is separate from having a usable encryption setting. A malformed first event alone doesn't set one.
- [Timeline UI](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-ui/src/timeline/controller/state_transaction.rs#L642-L740) can display a placeholder when the ID, type, sender and timestamp are readable. Missing sender or invalid timestamp prevents that fallback.

## RSMatrix decisions

The [event list reader](../src/RSMatrix/Http/EventListConverter.cs) isolates envelope errors before sync or history handlers run. A malformed sync response or missing sync position fails the request. Sync retries three times at the same position, including on startup. Test both stages: a fractional timestamp fails during JSON deserialization, while `long.MaxValue` parses as an integer and fails when converted to a date. History pages can be empty even with more events to come if all entries were unreadable.

[Malformed encryption events](../src/RSMatrix.Tests/RoomEncryptionTests.cs) leave previously established encryption intact. A valid redaction or unsupported algorithm still prevents plaintext sends. We accept that skipping a malformed first `m.room.encryption` event can leave an encrypted room looking unencrypted. In that case even Desktop's plaintext indicator can't help. We don't want an invalid event to permanently prevent sends in an otherwise unencrypted room. This applies to stripped invites and to the single timeline entry on [session resume](continuwuity-session-resume.md).

## Troubleshooting

A startup event may never reappear, and a warning can wait behind account selection or another dialog long after the event arrived. Capture details immediately, independently of logging and warning preferences. Desktop keeps the last 10 reports in memory across accounts. Each warning holds its own report so later problems cannot change what the user is inspecting.

The event list reader copies the reader position and extracts original JSON only on failure. Later handlers reconstruct an approximation from the event model. This avoids a second copy of every successful event. Use the encrypted envelope when handling encrypted messages. Event details are limited to 16 KiB.

A proxy can return HTML with HTTP 200. The usual HTTP retry policy already covers 5xx. A malformed response excerpt may contain unrelated private data. Read up to 1 KiB from a seekable stream on failure, near the error when its byte offset is known. Keep excerpts and event details out of ordinary logs.
