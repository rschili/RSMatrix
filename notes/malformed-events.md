# Malformed Matrix events

[Matrix v1.20 on room events](https://spec.matrix.org/v1.20/client-server-api/#room-event-format) warns that fields can be missing or have unexpected types. [Instant messaging](https://spec.matrix.org/v1.20/client-server-api/#instant-messaging) allows discarding malformed messages or displaying a placeholder. [Stripped state](https://spec.matrix.org/v1.20/client-server-api/#stripped-state) has no event ID or timestamp. Since v1.16, homeservers are expected to prune federated invite data before passing it to clients.

## How the Rust SDK handles malformed events

At `760b18645c2f`, `Raw<T>` lets the rest of a sync deserialize before the SDK interprets individual events. The effect of a parse error depends on what the client has already learned about the room.

- [State collection](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/response_processors/state_events.rs#L59-L80) extracts `type` and `state_key` from state and timeline entries. [Stripped state](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/response_processors/state_events.rs#L284-L332) uses the same approach. [Minimal state events](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/utils.rs#L257-L302) still require the full typed event to deserialize.
- [Room info](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/room/room_info.rs#L252-L289) preserves an existing encryption setting when a replacement fails to parse or lacks an algorithm. An unreadable replacement name or avatar clears the old value. [Knowing the encryption state was synced](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-base/src/room/room_info.rs#L880-L899) is separate from having a usable encryption setting. A malformed first event alone doesn't set one.
- [Timeline UI](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f/crates/matrix-sdk-ui/src/timeline/controller/state_transaction.rs#L642-L740) can display a placeholder when the ID, type, sender and timestamp are readable. Missing sender or invalid timestamp prevents that fallback.

## RSMatrix decisions

The [event list reader](../src/RSMatrix/Http/EventListConverter.cs) isolates envelope errors before sync or history handlers run. A malformed response or missing sync position still fails. Test both stages: a fractional timestamp fails during JSON deserialization, while `long.MaxValue` parses as an integer and fails when converted to a date. History pages can be empty even with more events to come if all entries were unreadable.

[Malformed encryption events](../src/RSMatrix.Tests/RoomEncryptionTests.cs) leave previously established encryption intact. A valid redaction or unsupported algorithm still prevents plaintext sends. We accept that skipping a malformed first `m.room.encryption` event can leave an encrypted room looking unencrypted. In that case even Desktop's plaintext indicator can't help. We don't want an invalid event to permanently prevent sends in an otherwise unencrypted room. This applies to stripped invites and to the single timeline entry on [session resume](continuwuity-session-resume.md).

Desktop warns once per connected account. The warning waits for account selection and other dialogs without blocking updates. Debug logging is app-wide and lasts through two more starts so a user can reproduce startup problems. The original event may never reappear. Log a warning immediately and only collect extra field types when debug logging is already enabled.
