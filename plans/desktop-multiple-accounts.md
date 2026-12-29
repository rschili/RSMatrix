---
description: Keep several Matrix accounts connected in one Desktop window and group their chats and spaces by account.
status: in progress
---

# Multiple accounts in Desktop

I want to keep personal and project conversations open in one window, notice activity on either account and know which identity I’m using when I reply. I also want to start Alice and Bob together on local Synapse and switch sides of a conversation without opening a second window.

## Using two accounts

Each account has a neutral card with its avatar, display name and status on the left and a collapse arrow and menu on the right. Collapsing the card leaves the header visible. The account and space headers expand independently in a single tree. Opening a branch leaves the conversation and read positions alone. Select a room or thread to open it. If the account header scrolls out of view or a branch hides the current selection, the conversation header shows who will send the next message.

**Open rooms** shows favourites first, followed by rooms opened manually or by incoming messages. Only this section shows message previews, thread rows and the current selection. Closing a room keeps its draft and unread state. Closing the selected room returns to the previously visited open room across all accounts or an empty conversation area.

**Pending** appears when an account has invitations or outstanding requests to join. After **Later**, select the invitation to reopen the same dialog with **Accept** and **Decline**. Select an outgoing request to copy the address or cancel the request. Esc leaves either item pending. With multiple accounts, both dialogs identify the account by its Matrix ID. Accept opens the destination once it is available, regardless of which conversation was visible. A failed join leaves the conversation alone and shows the error.

**Joined rooms** lists the complete hierarchy. The **+** menu offers discovery, direct messages and room and space creation. Right-click a space to create a room or subspace or add an existing room. **Remove from space…** applies to the parent of the clicked row. DMs and rooms outside spaces appear alphabetically after the spaces. **Mark as read** on Joined rooms covers the whole account, including threads and muted rooms. Desktop remembers folded branches separately per account. Shared subspaces can be folded independently under different parents.

A collapsed account counts unread rooms once each. Dots on collapsed branches flag activity outside Open rooms. Folding Open rooms gives it its own activity dot.

If both accounts join the same room, show it independently under each. Each room instance carries its own account context for permissions, read position, drafts, encryption history and sending. A merged timeline with a “send as” menu would make it hard to tell which account is reading and acting. Keep the composer tied to the conversation where the user started writing.

### Account and room management

- The app menu beside **Add account…** contains **Manage accounts…**, **App settings…** and **About RSMatrix…**. Each account menu offers **Mark all as read**, **Account settings…** and **Disconnect**. Hover over the account header to see and copy the full Matrix ID. Select the status line to change presence. If the server denies presence access, the same popup explains why its controls are disabled. Room discovery, invitations and join requests belong to that account. Show pending invites on its avatar.
- **Manage accounts** lists each account with avatar, full ID and connection or setup status. Each connected account’s menu offers **Account settings…**, **Disconnect** and **Sign out…**. Actions on any account leave the visible conversation in place unless they explicitly open a destination.
- Keep the account name and full ID visible on every **Account settings** page. Include **Server info** there. Two accounts on one homeserver still have separate connections, devices and settings.
- **Add account…** reuses sign-in, browser authorization, **Create an account** and password recovery. Keep existing chats connected. Cancel returns to the previous selection. Use the existing screen when no account is connected and an in-window dialog over a chat.
- **Disconnect** stops sync and keeps the session, keys and preferences. Skip that account on startup until **Connect** or an explicit command-line request. If all accounts are disconnected, open **Manage accounts**.
- Signing out affects only the chosen account. Name it in the confirmation and keep the existing checks for the last verified device. If its conversation was visible, return to the previous available conversation. Return to sign-in after the last account leaves.

### Recovery keys and verification

Show setup, recovery and verification as dialogs over an existing workspace. Use a screen when there is no workspace yet. Always show the full Matrix ID. If several accounts need setup, handle them one at a time. Allow the user to defer setup and resume it from the account header. Keep that account’s rooms unavailable until setup is complete.

Only start setup when presenting it to the user. Preserve any generated recovery key until acknowledged, including across sync updates and work on other accounts. If another app resets encryption for the selected account, show verification and keep the current conversation selected until the user chooses **Later**. A reset on another account flags its header.

### Background activity

- Keep one entry per saved account even before a chat exists. Resume enabled accounts independently. If the previously selected server is unreachable, let the user work in an available account without waiting. A late connection must not steal focus. Keep the failed account visible with its own status and retry action.
- During a sync interruption keep the chat, selection and drafts intact while that account reconnects. Distinguish a temporary outage from a locked account or a session that requires a new sign-in. Report connection status independently of presence: an invisible user can still be connected.
- Activity anywhere in Desktop keeps all connected accounts set to Online active. Away and Invisible stay in effect independently until changed.
- Only a visible conversation in the active window can mark newly arrived messages read. This includes threads. Switching away can finish marking what was already seen. Opening a room under one identity must leave the other’s unread state alone.
- An alert from any account while the window is in the background adds `*` to the title. Focusing the window clears it, even with no conversation selected. Sounds still apply to other conversations while the window has focus. Keep explicit actions such as **Mark as read** scoped to the selected group’s owner.

## Where to resume

### One workspace across accounts

`MainWindowViewModel` owns one `WorkspaceNavigation` and one `WorkspaceDialogs`. Each account keeps its connection, sync, room instances and pending security state. Commands use the original room or account even if the user navigates while they run. Checked the window with simulated clients in headless Avalonia: room settings, nested sign-out confirmation, focus returning to the draft, verification and **Later**, sign-in and the empty conversation area.

- [x] Use one selected conversation and visit history. Restore the last conversation by account and room together. Remove **Switch** and account activation from menus, startup and recovery. Keep the sidebar usable while another account connects or needs attention.
- [x] Present room and account dialogs in the same place. Keep nested steps such as a confirmation over settings. Queue incoming questions across accounts without interrupting a dialog. Pause automatic read receipts while covered. Show errors where the user acted.
- [x] Keep the workspace in place through add account, registration and encryption setup. Check deferral and recovery key acknowledgement with two accounts needing setup.
- [x] Test with two identities in the same room, a delayed invite acceptance, a failed join and closing the last room. Check which client acts, which conversation opens and which receipts are sent.

### Sidebar review

- [x] Share the account ID and copy button across room dialogs and questions. The room preview identifies the account even when the summary fails to load.
- [x] Checked in headless Avalonia with simulated accounts: verification after an identity change kept the draft and restored composer focus with one and two accounts.

- [x] Sort favourites once at startup by latest activity, then name. Refresh Joined rooms when members or direct profiles change a room’s display name. Close search when the last room closes.
- [x] Pending dialogs use the avatar, name, topic, room type and address from sync so actions remain available even when a [room preview fails](join-public-rooms.md). Checked in headless Avalonia with two accounts: reopening invitations, copying a request address, Esc and opening both dialogs with no conversation selected.
- [x] Reviewed error handling for **Decline** and **Cancel request**. Both sidebar actions use the existing account-specific error dialog when another account’s room is visible.
- [x] Restored **Upgraded** on joined spaces. The account menu now offers **Mark all as read** using the same command as **Joined rooms**.
- [x] Match the invite dot ring to the account card. Use radius 10 for cards and 6 for rows. Member roles and the active theme share a label badge style. Checked in Light, Light Grey, Dark and Warm Grey.
- [x] Restore the account menu tooltip, center the shared menu icon and align connected and disconnected name styles. Add to space uses Cancel and supports Enter. Checked in headless Avalonia that Enter selects an option in the open picker and submits when it’s closed.

### Sidebar: try the current layout for a few days

Account cards share one scrollbar on the right. The conversation sits in a matching card. Members and search results open inside it, separated from the timeline by a thin divider. Room avatars sit on the left in both sections. Open rooms uses larger room avatars and text-only previews. It reserves the preview line even when a preview is missing. The selected row uses the theme’s neutral sidebar selection color. Joined rooms uses compact rows with small avatars. Section headings and the **+** icon are smaller. Pending appears only when needed. Room management now lives in the tree and the join and space picker dialogs. There is one hierarchy and one layout. See [room tree notes](../notes/desktop-room-tree.md) for opening order, unread state and startup behaviour.

Leave the current icons and threads in place during the trial. Start with a busy room that has unread thread replies but no unread main timeline messages. Can you tell where the activity is, especially after closing the room or folding Open rooms?

- **Finding unread replies.** Today Open rooms shows the selected thread and loaded threads with unread server notifications under their parent. Joined rooms has no thread rows. Try the existing thread icon and unread thread count beside the parent in Joined rooms if activity is hard to find. An alternative is to indent unread threads below that room without avatars. Keep thread and main timeline read positions separate.
- **Keeping a thread open.** Would it help to switch back to a thread after reading it? One option is an independently closable row in Open rooms with the thread title and the parent room on the second line. It could stay open when the parent closes. Consider **Open chats** as the heading in that case. Matrix’s `m.favourite` tag applies to rooms. Persistent thread favourites would need a separate decision.
- **Space icons.** Compare the current folder and chevron with a space avatar and chevron, falling back to the folder when there is no avatar. Check whether nested spaces still stand out at a glance.
- **Long sessions.** See how many rooms accumulate. Closing a room preserves unread state and the next eligible message reopens it immediately. Defer configurable triggers and restoring the entire open list until everyday use suggests a need.

### Account verification

**Finish browser registration through local MAS in step 7.** `make desktop-pair` starts Alice and Bob on local Synapse. Expand either account and select a room. For a restart without clearing either store, run `dotnet run --project src/RSMatrix.Desktop -- --data-dir temp/desktop-data/pair`.

- [x] Single account and room tree, favourites, nested branches and the empty account screen. Checked Open rooms, Pending, Joined rooms and the space picker in headless Avalonia with simulated accounts.
- [x] App and account menus, Server info in Account settings, and sign-out from Manage accounts with the full ID in the confirmation. The dialog shows connection status independently of presence.
- [x] Checked room discovery, invites, DM creation and mark-all-read with headless Avalonia and local Synapse. Use a persistent test directory for restart checks. `make desktop DESKTOP_USER=sam` clears Sam’s local data and `make matrix-up` recreates both local servers.
- [x] Restart check on local Synapse. In a separate test directory, Sam resumed the same device, room, explicit server URL and Away mode from single-account settings and again from the new list. Signing out removed the session and left an empty list. This exercised the window view model without rendering the UI.

## Completed steps

### 1. Persist account preferences

- [x] `AppSettings.Accounts` stores the full Matrix ID, explicit homeserver hint, last room, presence mode and navigation preferences in sidebar order. `LastUserId` and that entry’s `LastRoomId` identify the conversation to restore. When the list is empty, `LastUserId` and `LastHomeserver` prefill sign-in. Appearance, layout, user colors, notification sound, filters, idle timeout, opening at the first unread message and logging stay app-wide.
- [x] `LocalData.LoadOrMigrateAccounts` checks only the last user’s SDK session when the list is absent. An unreadable session leaves migration pending and shows the error. An empty list skips migration. The window saves successful sign-ins, including browser, registration and command-line flows.

### 2. Give the window account ownership

- [x] Each entry holds its login attempt, connection status and optional chat. Subscriptions follow chat lifetime. Room and presence writes go to the owner. Global changes apply to all running chats. Session-end callbacks check the entry and client. A lock keeps the account; signing out removes it.
- [x] `WindowAccountTests` covers migration, sign-in hints, settings changes, sign-out, lock and replacement, and a connection completing after shutdown. `AccountAndServerTests` covers the two-row Manage accounts dialog with simulated clients.

### 3. First two-account startup

- [x] Start saved accounts independently unless the user disconnected them. Show the workspace as soon as a chat is available. **Manage accounts** is available during connection, sign-in and setup. It shows connecting, failed and running entries. Late success leaves the selection alone. Shutdown cancels pending attempts and disposes chats concurrently. Client and chat logs use per-run labels such as `[A1]`.
- [x] Setup begins when presented and shows the full Matrix ID. Hidden rooms and threads keep their unread state. Tests cover switching during resume, failure in either order, a hidden account locking, deferred setup, unread state and closing during reconnect.
- [x] `make desktop-pair` uses separate recovery files outside the disposable pair directory. Checked with headless Avalonia and local Synapse: both devices resumed with encryption operational. Fresh devices also verified with the two development recovery files.

### 4. Navigate across accounts and spaces

- [x] The window combines each chat’s rows and account headers in one virtualized list. Each account supplies its own commands and media loader. Opening a context menu or a room dialog leaves the conversation alone.
- [x] Checked the tree with headless Avalonia: folding accounts, scrolling a long list, switching the sender label, empty accounts, resizing, menus and dialog coverage. On local Synapse, resumed Alice and Bob, changed rooms and switched accounts in both directions.
- [x] The window combines alerts across accounts and limits sounds to one per second. Switching stops typing and keeps drafts separate. Ignore late file picker, drop and clipboard results when the destination has changed. Tests cover both identities sharing a room, skipping an unread chat, drafts, typing and alerts.
- [x] Headless Avalonia reused `ChatView` across switches. Checked the same messages at the same scroll position, composer focus, drafts, a long bar, dialog coverage and switching away from a verification screen. On local Synapse, Alice and Bob exchanged DMs, an encrypted message and thread replies. Switching during a send and a thread upload kept the new selection. Both test devices resumed and signed out.

### 5. Add accounts and recover failed connections

- [x] **Manage accounts → Add account…** opens `AccountLogin` over the current chat or as a screen when no chat is visible. The shared sign-in form supports password login, registration, password recovery and browser authorization. Cancel returns to the previous selection. The covered conversation stops sending read receipts. A cancelled attempt discards a late browser result.
- [x] **Manage accounts** offers **Cancel** during a connection attempt, **Retry** after an interrupted resume and **Sign in…** for an expired session. A retry in the background leaves the visible conversation alone. Simulated two failed servers in headless Avalonia, retried the second account from startup, then the first from the bar.
- [x] Checked with headless Avalonia and local Synapse: cancelled browser authorization, opened and cancelled password recovery, tried an exact and a differently capitalized duplicate ID, added Bob, verified his device and resumed both accounts with Alice’s original device intact. Created a new account on legacy Synapse from chat and confirmed its recovery key. Browser registration through MAS still needs the full check in step 7.

### 6. Security, dialogs and sign-out

- [x] The window presents one account’s setup at a time. Keep a new key until **Continue**, then apply any identity change received in the meantime. The bar and Manage accounts flag pending setup and verification requests.
- [x] Manage accounts opens settings and sign-out over the current conversation. Incoming questions wait until the dialog closes. Settings require completed setup. Sign-out waits while setup is busy or a new key needs acknowledgement.
- [x] Checked two fresh accounts on local Synapse with headless Avalonia. Replaced the inactive account’s recovery key from settings, checked its last-verified-device warning and returned to the same draft with composer focus. Signed out in both orders and returned to sign-in after the last account.

## Remaining work

### 7. Local verification and fixes

- [x] Resumed a single-account installation on local Synapse, registered a second account through the legacy form, acknowledged its key and resumed both devices. A duplicate sign-in left the conversation alone. After signing out the second account, the first could still send encrypted messages.
- [x] Joined a room through the public directory and created a DM. Checked the hidden invite badge, **Later** and accepting a deferred invite. Checked typing, drafts, unread counts and receipts in both directions, including encrypted room and thread messages. Group read actions sent both room and thread receipts. Switching during a thread upload kept the destination and selection.
- [x] Interrupted one local account’s connection at startup and during live sync. Read messages and replied on the working account during both outages. Reconnection kept the conversation, draft and composer focus. Quit during reconnect and reopened both stores.
- [x] Reproduced and accepted a [Synapse cache limitation on quick restarts](../notes/synapse-quick-restarts.md). A recently joined room can be missing or a renamed room can show its previous name.
- [ ] **Browser registration.** With a legacy account open, use **Manage accounts → Add account… → Create an account** on `http://127.0.0.1:8009`. Cancel once in the browser, then complete registration and encryption setup. Restart with the same data directory and check both devices. The SDK integration test reaches the MAS registration form. The local MAS configuration discards email, so note any required email confirmation.
- [x] **Disconnect and Connect.** Desktop tests cover disconnecting either account, restarting with one or both disconnected and resuming without signing in again.
- [x] **Native file picker.** Picking a file worked with one account. Leave modality to the platform. Switching accounts with the native picker open was not tested manually.
