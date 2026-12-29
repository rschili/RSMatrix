---
description: Show known room members immediately, load the rest on request and keep large lists easy to browse.
status: active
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

Keep the shared `/members?not_membership=leave` request. It preserves room-specific profiles and invitations and supplies moderation data in one pass. Merge into existing room users, preserving newer sync data. Notify callers when lazy loading adds members even if the total stays the same. Group changes per room so a single response doesn't trigger thousands of refreshes. See [endpoint and client comparisons](../notes/large-room-members.md).

## Desktop

- Show known members on opening or switching rooms. Keep the total in the existing header badge. While incomplete, show “38 known” and **Load all**. During loading show the existing thin progress bar, keep rows interactive and preserve the filter. On failure keep the known rows and allow retry. Remove the status line when complete.
- Filter locally as the user types. Share the mention matcher's name and Matrix ID matching, ranking prefixes ahead of substrings and looser fuzzy matches. When a partial list has no matches, say so and keep **Load all** within reach. Reapply the query to incoming members.
- Use a compact sort menu in the panel header. Remember one preference across all rooms, accounts and restarts. Default older settings to **Name**. **Presence** groups online, away, offline, then unknown. **Last active** puts currently active people first, then most recent activity, then unknown. Use Matrix presence data as reported. Batch changes rather than continuously reshuffling rows. Use names to break ties and keep invites at the end.
- When presence data is absent, use name order and hide unavailable choices. Keep the saved preference so it applies again where data is available.
- Use continuous scrolling with the same virtualization as navigation and the timeline. Only create controls and request avatars near the viewport. No artificial pages. Keep existing badges and row actions. Reuse rows by user ID, update changed details in place and preserve the reader's position during background updates. Avoid thousands of individual moves on a bulk sort or filter.
- Hover cards and mention suggestions should work from known data without silently fetching the entire room. Moderation can still request the complete list.

## Implementation

- [ ] SDK: known members, completeness and batched updates. Cover missing counts, lazy senders, history-only users, concurrent sync during loading and independent moderation needs. Update SDK documentation.
- [ ] Desktop: partial and loading states, stale room guards, virtualized rows and live updates. Check that slow requests and large cached lists both leave the panel usable.
- [ ] Share filtering with mentions. Add sort options and persist the global preference. Test ranking, missing presence, preference restoration and updates while filtering.
- [ ] Remove incidental full loads from hover cards and mentions. Check both interactions before and after loading all members. Update the changelog.

## Open

How should mention suggestions offer access to someone outside the known list without interrupting typing?
