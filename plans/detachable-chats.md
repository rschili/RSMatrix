---
description: Move a room between the main window and its own chat window, keeping the conversation intact.
status: active
---

# Detachable chats

I want to keep a few conversations side by side and still find them all in Open rooms. If I detach a thread while reading older replies, write in another room on the same account and bring the thread back, I should still see the same message and my unfinished reply.

## Behaviour

A room and its threads have one home at a time. The same Matrix room on two accounts counts as two rooms. Use the same chat UI, Comfortable or Classic, in both kinds of window.

- **Joined rooms:** Open (click) or Open in new window (Shift+click). A normal click anywhere in the sidebar shows the conversation where it lives, restoring and focusing a detached window if necessary. Shift+click never creates a duplicate.
- **Open rooms:** keep detached rooms in place with a small window indicator. Offer Move to new window or Move back into main window in the context menu and as a button in the chat header. Moving back selects the conversation.
- Detaching the current room returns the main window to the last visited room still there, even across accounts. Otherwise keep the existing Select a room placeholder and window size. Don't select a room just because an incoming message opened it.
- Closing a detached window closes the room as in the sidebar. A favourite stays pinned in Open rooms without replacing the conversation in the main window. Keep its room view model, draft and timeline. Release the window and pane. Incoming messages can reopen rooms in the list as usual, without creating windows.
- Only advance automatic read receipts for content seen in the active, unobscured pane. Preserve partial reads when leaving a scrolled conversation. Avoid marking the fallback room read during a move. Keep notification sounds, typing, presence and focus consistent with what the user is doing.
- Keep room actions and their dialogs with the originating conversation. Account and application prompts stay centralized. Disconnecting an account closes its windows. When chat windows are open, closing the main window asks whether to quit. Cancel keeps all windows and any pending dialog open. Quitting shuts down all sessions once.

## Scope and decisions

App settings → Rooms offers **Open chats in separate windows**. Turning it on moves the current conversation into its own window, opens favourites and shrinks the main window to the room list. Keep Open rooms and Joined rooms, the same click behaviour and both message layouts. Hide the move actions and the window indicators in the room list. Temporarily widen the list window for dialogs. Turning the setting off restores the main window's previous width and the move actions. Leave all chat windows open. The default is the main window with optional detached chats.

With separate chat windows enabled, open each account's favourites in separate windows once its initial sync and security prompts are complete. Leave focus with the user so startup doesn't mark messages as read. Closing a favourite keeps it pinned for the rest of the session. Neither later syncs nor incoming messages should bring its window back.

No automatic resizing during ordinary detaches, double-click shortcut, restoration of the previous set of windows on startup or browser-style tearing off. A single click can already change selection and read state before a double-click arrives. Native window moves and data drops are separate operations in Avalonia; see [room navigation notes](../notes/desktop-room-tree.md#detachable-chats).

After the buttons work, try dragging a chat header back onto the main window. Select the returned conversation, ignore other instances and cancelled drags, and keep file drops working. Only keep this shortcut if it works reliably with ordinary Avalonia drag and drop. Moving the native title bar should always move the window.

## Implementation

- [x] Extract `ConversationPaneViewModel` with the current single-window UI. Each account has a main pane. `ChatView` binds to the pane for its conversation, search, pins, thread browser, members, focus and visibility. Account sync, room collection and notifications stay on `ChatViewModel`, visits on `WorkspaceNavigation`. `RoomViewModel.Pane` identifies the view displaying the room or a thread. Each conversation keeps its draft, timeline and scroll position.
- [x] Exercise two panes on one account without OS windows. Desktop tests cover focus, receipts, sounds, opening a late search result from a thread and moving during a member load. Existing account tests cover independent read state in the same Matrix room. A headless check restored a draft and the same message at the same offset in a new, narrower `ChatView`.
- [x] Add explicit move and close operations to navigation. `MainWindowViewModel.OpenInNewWindow` hands off focus before selecting a fallback. `WorkspaceNavigation.Detach` reuses a detached pane or moves the current room or thread. Clearing the old pane first lets its timeline save the scroll position. A headless check moved a scrolled thread between two window widths and back, keeping its draft and the visible reply at each move. Desktop tests cover fallback receipts, favourites, closing from either place, two accounts in the same room, disconnect and quit.
- [x] Host the same `ChatView` in `RoomWindow`. The header, menus and Shift+click move the conversation. The sidebar shows its location. A normal click restores its window without leaving an open thread. Window titles identify the room and account. Classic uses the shared name column width.
- [x] Track activity in all windows. Each pane shows its own room errors. Uploads, message source and deletion confirmations use the existing dialog UI inside their chat window. Account prompts, administration and verification stay in the main window. A detached pane with an open dialog must finish it before moving back.
- [x] Ask before quitting with chat windows open. A headless check covered repeated close requests, cancelling over a sign-out question and quitting with two chat windows.
- [ ] Check native focus, refused activation requests, minimizing, closing and moving between displays with different scales on macOS, Windows and Linux. Include account security screens, disconnect and quit with several windows open. Headless checks covered both layouts, the scrolled thread round trip, uploads, Shift+click, refocusing and closing.
- [ ] Try returning by header drag.
- [x] Add the separate windows setting and open favourites at startup. Desktop tests cover startup, reopening a pinned favourite with its draft, and switching modes across accounts with a thread open. A headless check exercised the setting, compact layout, opening a pinned room, cancelling quit and bringing the thread back.
