---
description: Join a public Matrix room across homeservers with a clear preview, visible progress and no misleading warnings when history arrives.
status: active
---

# Joining public rooms across homeservers

A user should be able to paste a remote room alias into Desktop, see what they’re joining and start reading without having to diagnose Matrix errors.

## What happened

Continuwuity could resolve the alias but returned `404 M_NOT_FOUND` for the preview. Desktop showed “This room does not exist” without the address, then an empty dialog after **Join anyway**. The room opened successfully. A troubleshooting popup described an empty reaction as trouble communicating with the server. Several empty messages generated similar reports.

## Decisions and progress

- [x] **Route previews through the signed-in homeserver.** For `#sct-office:matrix.org` on `continuwuity.rocks`, a public summary request returned 404 without `via` and 200 with `via=matrix.org`. Continuwuity resolves the alias but passes only the supplied routes to its remote summary lookup. Supply the alias domain in the original request when the link has no explicit routes. Keep room IDs opaque.
- [x] **Offer Join when the summary omits `join_rule`.** Continuwuity returned summaries for public rooms without that field. The [room summary schema](https://spec.matrix.org/v1.20/client-server-api/#get_matrixclientv1room_summaryroomidoralias) inherits the directory default of `public`. Missing `m.room.join_rules` in room state still defaults to `invite`. A failed preview bypassed the incorrect invite-only check, so this surfaced only once remote previews loaded.
- [x] **Keep the target visible.** Preserve the address for corrections, show a note for a missing summary and offer **Join anyway** only for a valid target. Show **Joining…** through the request and sync confirmation. A rejected join shows the reason and permits retry. Closing the dialog stops waiting and prevents a late join from changing the selected room.
- [x] **Read previously moderated history.** Both local servers included `redacted_because` in raw history for a removed reaction and a message deleted by a moderator. Continuwuity’s federated backfill can omit it. Keep known deleted messages in history, skip deleted reactions and quietly skip unmarked empty messages, stickers and reactions. See [evidence and reference clients](../notes/malformed-events.md#empty-timeline-events-from-federated-history).
- [x] **Keep warnings specific.** Nonempty broken events still produce reports. Desktop distinguishes skipping an event from retrying a sync response. One report appeared twice in the pasted sample. The empty event now generates no report on any read. There is no independent evidence of a duplicate reporting bug that warrants suppressing other reports.
- [x] **Render text reactions as text.** [Reaction keys can be any string](https://spec.matrix.org/v1.20/client-server-api/#event-annotations). The Noto Color Emoji space measured nearly five times as wide as Inter’s. Reserve the emoji font and recent emoji shortcuts for single emoji. Bound the label and tooltip without modifying the key used for grouping or toggling.
- [x] **Automated checks.** SDK tests cover sync, history and routing. Desktop tests cover invalid input, missing previews, rejection, delayed sync, closing during a join and warning preferences. Integration tests cover a later joiner reading moderated history on Synapse and Continuwuity independently. The two local instances do not federate with each other.

- [x] **Keep the current join wait.** A cross-server join of a public room with roughly 7,500 members succeeded after nearly a minute. Desktop stayed responsive. The normal log records only the join response, so it cannot distinguish a slow request from a long wait for sync. Defer changes unless this becomes a recurring problem.

## Still to check

- [ ] Confirm the preview, selected account, visible progress, first messages and older history with warnings enabled.
- [ ] Check the dialog at narrow widths and inspect text reactions, emoji and long keys. Try sending a short text reaction in a test room and check the privacy note in an encrypted room. No blank dialog, misleading popup or duplicate join.
