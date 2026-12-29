# Desktop room navigation

[Multiple accounts](../plans/desktop-multiple-accounts.md) describes the sidebar. The design follows Open Editors and Explorer in VS Code. Keeping the full directory visible makes a space predictable even when all its rooms are favourites. Closing a room changes only navigation. In particular, the very next message can bring it back. No cooldown or special case for recently closed rooms.

Matching dividers between accounts and between sections made two accounts look like four equal lists. Each account gets one neutral card so the grouping stays clear even with Joined rooms folded. The header and last visible row round the corners of a shared background so we can keep one virtualized list across accounts. Only the account chevron sits on the right. This keeps the left edge for the room tree.

We separate opening order from visit order. A background arrival appends without moving the rooms the user is working in. Closing the current room goes back through visits so a conversation the user hasn't opened won't be marked read by accident. Startup restores favourites and the last selection. Replaying buffered sync messages doesn't open those rooms. Leave restoring the whole working set and custom activity triggers for later.

Avalonia toggles the Favourite menu checkmark immediately, while `Room.SetPriorityAsync` waits for the room tags to arrive through sync. Keep the star and Close action in step with the requested value during that wait. If the server rejects removal after the user closes the room, restore the favourite without selecting it. The menu stays disabled until the request completes. If that persists, check whether sync delivered the updated `m.tag` event.

[Room previews](room-previews.md) can be blank after a restart. Reserve the line in Open rooms so messages don't move the rows. For threads, use the server's unread thread notifications for loaded threads plus the selected thread. Desktop also counts live replies locally, including replies that didn't trigger a notification. Showing all those would crowd the sidebar again. The thread browser still offers All and My threads.
