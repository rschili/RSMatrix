---
description: Give rooms and people familiar names in Desktop, shared across accounts on this device.
status: active
---

# Personal room names and nicknames

Give a room a name I recognize in the sidebar, or a person a nickname I recognize across rooms. Only I see these names. I can still find out what everyone else sees.

## Desktop behaviour

- Set or clear a personal name from the room or user context menu. Clearing it restores the current Matrix name, including any changes since I set it.
- Show the original name and known room aliases on the existing room hover card. Show the original display name and Matrix ID on the user hover card. Where there's no card, use a tooltip for the same details.
- Search by either name. If I find Thomas Anderson by typing `@Tom`, selecting him inserts his Matrix display name into the draft. My nickname stays private.
- Update open accounts together, including messages already on screen. Disambiguate duplicate member names after applying nicknames.

## Design

Store two maps in Desktop settings, keyed by full room ID and full user ID. Share them across accounts like custom user colours. [Matrix v1.20](https://spec.matrix.org/v1.20/client-server-api/#calculating-the-display-name-for-a-room) has no standard personal name field. [MSC3015](https://github.com/matrix-org/matrix-spec-proposals/pull/3015) proposes room overrides using [account data](https://spec.matrix.org/v1.20/client-server-api/#client-config). Keep names on this device and leave the SDK unchanged.

Centralize name selection in Desktop. Only one place should read the maps and decide which name wins. Reuse existing view models and `ChatUser` snapshots rather than introducing wrappers around SDK objects. Views should bind to an already resolved name. Keep the original name available for hover details, search and outgoing text.

Start with `RoomViewModel.RefreshName()` and the `ChatUser` factories. Keep `ChatUser.DisplayName` safe to send: `ConversationViewModel.InsertMention()` copies it straight into the draft. A user's nickname is shared across rooms, but their original display name can depend on the room. Avoid caching the resolved pair by user ID alone.

## Implementation

- [ ] Trace where Desktop turns SDK names into strings. Try the shared resolution approach on the sidebar and a timeline sender first. Check that both can refresh without adding lookups to individual views.
- [ ] Add local settings, editing and reset. Refresh affected names across accounts on local edits and after sync.
- [ ] Update hover cards, tooltips and search. Check places that build their own labels, especially spaces, invitations, room previews, thread and reply previews, reactions and read receipts.
- [ ] Test remote renames, clearing overrides, nickname collisions and mention insertion. Check that outgoing plain text and HTML use the Matrix name. Verify live updates with two accounts and an open thread.

## Open

Should a nickname take precedence over an explicit name in a direct chat? Proposed order: personal room name, explicit Matrix room name or canonical alias, partner's nickname, then the usual display name. This uses the nickname wherever Desktop already uses the partner's name as the room title.
