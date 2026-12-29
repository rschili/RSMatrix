---
description: Show known room members immediately, load the rest on request and keep large lists easy to browse.
status: completed
---

# Member lists in large rooms

Opening Members in a room with thousands of people should let you find someone immediately among the people already known to the client. Keep the panel usable while the homeserver responds and after the full list arrives.

## SDK

```csharp
var members = room.KnownMembers;
if (loadAll && !room.HasAllMembers)
    members = await room.GetMembersAsync(cancellationToken);
```

`KnownMembers` returns joined and invited members from memory. It has the same scope as `GetMembersAsync()`. `Room.Users` also contains former members, banned users and senders known only from history. A historical profile alone says nothing about current membership.

`HasAllMembers` describes completeness for joined and invited members. A small room can already be complete through sync when reliable counts for both groups match. Missing counts must not be mistaken for zero. Keep this separate from whether we loaded bans and join requests.

Keep the shared `/members?not_membership=leave` request. It preserves room-specific profiles and invitations and supplies moderation data in one pass. Merge into existing room users, preserving newer sync data. Notify callers when lazy loading adds members even if the total stays the same. Group changes per room so a single response doesn't trigger thousands of refreshes. See [endpoint and client comparisons](../../notes/large-room-members.md).

## Desktop

- Show known members on opening or switching rooms. Keep the total in the existing header badge. While incomplete, show “38 known” and **Load all**. During loading show the existing thin progress bar, keep rows interactive and preserve the filter. On failure keep the known rows and allow retry. Remove the status line when complete.
- Filter locally as the user types. Share the mention matcher's name and Matrix ID matching, ranking prefixes ahead of substrings and looser fuzzy matches. Match the server name only when the query contains `:`. When a partial list has no matches, say so and keep **Load all** within reach. Reapply the query to incoming members.
- Use a compact sort menu in the panel header. Remember one preference across all rooms, accounts and restarts. Default older settings to **Name**. **Presence** groups online, away, offline, then unknown. **Last active** puts currently active people first, then most recent activity, then unknown. Use Matrix presence data as reported. Batch changes rather than continuously reshuffling rows. Use names to break ties and keep invites at the end.
- When presence data is absent, use name order and hide unavailable choices. Keep the saved preference so it applies again where data is available.
- Use continuous scrolling with the same virtualization as navigation and the timeline. Only create controls and request avatars near the viewport. No artificial pages. Keep existing badges and row actions. Reuse rows by user ID, update changed details in place and preserve the reader's position during background updates. Avoid thousands of individual moves on a bulk sort or filter.
- Load the members automatically when the user opens a room with up to 20 joined and invited people. If that fails, keep **Load all** available without showing an error.
- In larger rooms, hover cards and mention suggestions work from known data without silently fetching the entire room. Moderation can still request the complete list.

## Implementation

- [x] SDK: known members, completeness, batched updates and documentation. Tests cover missing counts, lazy senders, history-only users, concurrent sync during loading and independent moderation needs.
- [x] Desktop: partial and loading states, stale room guards, virtualized rows and live updates. Checked filtering, scrolling and preserving position across updates in a headless Avalonia window with 7,500 members.
- [x] Shared filtering with mentions and persisted the global sort preference. Tests cover ranking, missing presence, preference restoration and updates while filtering.
- [x] Hover cards and mentions use known members. Small rooms load on opening. To reach someone outside the known list of a larger room, use **Load all** in Members. The next mention query uses the expanded list.
