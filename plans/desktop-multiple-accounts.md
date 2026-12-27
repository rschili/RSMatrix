---
description: Keep several Matrix accounts connected in one Desktop window and group their chats and spaces by account.
status: in progress
---

# Multiple accounts in Desktop

I want to keep personal and project conversations open in one window, notice activity on either account and know which identity I’m using when I reply. I also want to start Alice and Bob together on local Synapse and switch sides of a conversation without opening a second window.

## Using two accounts

Group the left bar by account, with a separator between groups. Each header shows a small avatar and the display name, trimmed to one line. Hovering shows the full name and Matrix ID so similar names and pictures are distinguishable. Keep the account profile and menu below the room list, where they identify the active sender.

Under each header, show **Chats** and the account’s root spaces as equally sized buttons. Spaces are often the main destination. Selecting **Chats** opens that account’s DMs and rooms outside spaces. Keeping this list per account gives starting a DM, room discovery and joining a room a clear owner. Selecting a space goes straight to the space and its account. Use the same layout with one account. Keep all groups reachable when the bar scrolls.

Inside a space, use branch lines below collapsible subspace headings. A room can appear under several parents. Keep its conversation and unread state shared within the account, but apply **Remove from space…** to the parent of the clicked row.

For example, Alice is reading a project room when a friend messages her personal account. She selects **Chats** under her personal account, opens the DM and starts a reply. She can jump straight to a project space and back without losing her draft or place in the DM. Completing a send, upload or sync for the other account never switches her back.

If both accounts join the same room, show it independently under each. The selected account determines permissions, read position, drafts, encryption history and who sends. A merged timeline with a “send as” menu would make it hard to tell which account is reading and acting. Keep the composer tied to the conversation where the user started writing.

### Account and room management

- The app menu at the bottom of the left bar contains **Manage accounts…**, **App settings…** and **About RSMatrix…**. The menu next to the active profile shows the full Matrix ID, **Manage rooms…** and **Account settings…**. Room discovery, invitations and join requests belong to that account. Show pending invites on its avatar even when a different account is selected.
- **Manage accounts** lists each account with avatar, full ID and connection or setup status. Let the user switch accounts, add one or return to a sign-in that needs attention. Each row’s menu offers **Account settings…** and **Sign out…**. Allow actions on an inactive account without switching the visible conversation. Its questions and dialogs need to be visible even though its chat is hidden.
- Keep the account name and full ID visible on every **Account settings** page. Include **Server info** there. Two accounts on one homeserver still have separate connections, devices and settings.
- **Add account…** reuses sign-in, browser authorization, **Create an account** and password recovery. Keep existing chats connected. Cancel returns to the previous selection. Use the existing screen when no account is connected and an in-window dialog over a chat.
- Signing out affects only the chosen account. Name it in the confirmation and keep the existing checks for the last verified device. Switch to another account if available. Return to sign-in after the last account leaves.

### Recovery keys and verification

Every full-screen setup, recovery or verification step needs a visible full Matrix ID, including when a recovery key is on screen. When Alice and Bob both need setup, handle them one at a time. Make it possible to return to another account without completing setup for this one. Keep a visible reminder on the account that needs attention.

Only begin a new setup when the user is on that account. Keep an already generated recovery key on its own screen until the user acknowledges it. Returning to that account must show the same key. A sync update, switching accounts or finishing another setup must never dismiss it. Keep incoming verification requests and identity resets attached to the right account too.

### Background activity

- Keep one entry per saved account even before a chat exists. Resume independently. If the previously selected server is unreachable, let the user work in an available account without waiting. A late connection must not steal focus. Keep the failed account visible with its own status and retry action.
- During a sync interruption keep the chat, selection and drafts intact while that account reconnects. Distinguish a temporary outage from a locked account or a session that requires a new sign-in. Report connection status independently of presence: an invisible user can still be connected.
- Only a visible conversation in the active window can mark newly arrived messages read. This includes threads. Switching away can finish marking what was already seen. Opening a room under one identity must leave the other’s unread state alone.
- Use the existing sound and window title indicator across accounts. An unread message on a hidden account still matters while the window is focused. Switching to a different account must not clear its indicator. Keep explicit actions such as **Mark as read** scoped to the selected group’s owner.

## Where to resume

**Finish the two manual checks in step 7:** browser registration through local MAS and the native file picker. Keep public registration on hold. `make desktop-pair` starts Alice and Bob on local Synapse. Select either account’s **Chats** or a root space in the left bar. For a restart without clearing either store, run `dotnet run --project src/RSMatrix.Desktop -- --data-dir temp/desktop-data/pair`.

- [x] Account headers, **Chats**, equally sized space buttons and nested branches. **Chats** mixes DMs and rooms outside spaces by activity, favourites first. Its read action covers that list, including threads. The header shows pending invitations separately from connection problems. **Manage rooms…** starts on **Invites** when any are pending.
- [x] App and account menus, Server info in Account settings, and sign-out from Manage accounts with the full ID in the confirmation. The dialog shows connection status independently of presence.
- [x] Checked room discovery, invites, DM creation and mark-all-read with headless Avalonia and local Synapse. Use a persistent test directory for restart checks. `make desktop DESKTOP_USER=sam` clears Sam’s local data and `make matrix-up` recreates both local servers.
- [x] Restart check on local Synapse. In a separate test directory, Sam resumed the same device, room, explicit server URL and Away mode from single-account settings and again from the new list. Signing out removed the session and left an empty list. This exercised the window view model without rendering the UI.

`MainWindowViewModel` owns selection and window activation. Use `ShowAccount` to change which chat can mark messages read and start encryption setup. The bar shows connected chats and a shortcut to **Manage accounts** for failed and connecting accounts. `AccountDialogOwner` identifies the chat whose settings and confirmations cover the window. Room questions stay with each conversation.

## Completed steps

### 1. Persist account preferences with one active account

- [x] `AppSettings.Accounts` stores the confirmed full Matrix ID, explicit homeserver hint, last room and presence mode in sidebar order. `LastUserId` selects an account. When the list is empty, `LastUserId` and `LastHomeserver` prefill sign-in. Appearance, layout, user colors, notification sound, filters, idle timeout, opening at the first unread message and logging stay app-wide.
- [x] `LocalData.LoadOrMigrateAccounts` checks only the last user’s SDK session when the list is absent. An unreadable session leaves migration pending and shows the error. An empty list skips migration. The window saves successful sign-ins, including browser, registration and command-line flows.

### 2. Give the window account ownership

- [x] Each entry holds its login attempt, connection status and optional chat. Subscriptions follow chat lifetime. Room and presence writes go to the owner. Global changes apply to all running chats. Session-end callbacks check the entry and client. A lock keeps the account; signing out removes it and selects the next available account.
- [x] `WindowAccountTests` covers migration, sign-in hints, settings changes, sign-out, lock and replacement, and a connection completing after shutdown. `AccountAndServerTests` covers the two-row Manage accounts dialog with simulated clients.

### 3. First two-account startup

- [x] Start all saved accounts independently. Keep the selected account unless it fails or the user switches. **Manage accounts** is available during connection, sign-in and setup. It shows connecting, failed and running entries. Late success leaves the selection alone. Shutdown cancels pending attempts and disposes chats concurrently. Client and chat logs use per-run labels such as `[A1]`.
- [x] Only the selected account starts encryption setup. Security screens show the full Matrix ID. Hidden rooms and threads keep their unread state. Tests cover switching during resume, failure in either order, a hidden account locking, deferred setup, unread state and closing during reconnect.
- [x] `make desktop-pair` uses separate recovery files outside the disposable pair directory. Checked with headless Avalonia and local Synapse: Bob waited for selection before setup, the dialog switched accounts, both devices resumed with encryption operational and Bob stayed selected after restart. Fresh devices also verified with the two development recovery files.

### 4. Switch accounts and spaces

- [x] The window owns a scrollable `AccountBar` with a fixed app menu. Each group uses its own chat’s commands and media loader. Select the destination group before activating its account so the previous conversation stays unread. A context menu on an inactive group switches to its owner so dialogs are visible.
- [x] The window combines alerts across accounts and limits sounds to one per second. Switching stops typing and keeps drafts separate. Ignore late file picker, drop and clipboard results when the destination has changed. Tests cover both identities sharing a room, skipping an unread chat, drafts, typing and alerts.
- [x] Headless Avalonia reused `ChatView` across switches. Checked the same messages at the same scroll position, composer focus, drafts, a long bar, dialog coverage and switching away from a verification screen. On local Synapse, Alice and Bob exchanged DMs, an encrypted message and thread replies. Switching during a send and a thread upload kept the new selection. Both test devices resumed and signed out.

### 5. Add accounts and recover failed connections

- [x] **Manage accounts → Add account…** opens `AccountLogin` over the current chat or as a screen when no chat is visible. The shared sign-in form supports password login, registration, password recovery and browser authorization. Cancel returns to the previous selection. The covered conversation stops sending read receipts. A cancelled attempt discards a late browser result.
- [x] **Manage accounts** offers **Cancel** during a connection attempt, **Retry** after an interrupted resume and **Sign in…** for an expired session. A retry in the background leaves the visible account selected. Simulated two failed servers in headless Avalonia, retried the second account from startup, then the first from the bar.
- [x] Checked with headless Avalonia and local Synapse: cancelled browser authorization, opened and cancelled password recovery, tried an exact and a differently capitalized duplicate ID, added Bob, verified his device and resumed both accounts with Alice’s original device intact. Created a new account on legacy Synapse from chat and confirmed its recovery key. Browser registration through MAS still needs the full check in step 7.

### 6. Security screens, inactive dialogs and sign-out

- [x] Each account keeps its own security screen and starts setup on selection. Keep a new key until **Continue**, then apply any identity change received in the meantime. The bar and Manage accounts flag pending setup and verification requests.
- [x] Manage accounts opens settings and sign-out over the current conversation. Account questions stay separate from room questions. Settings require completed setup. Sign-out waits while setup is busy or a new key needs acknowledgement.
- [x] Checked two fresh accounts on local Synapse with headless Avalonia. Started setup on the second while the first key was on screen, finished it and returned to the original key. Replaced the inactive account’s recovery key from settings, checked its last-verified-device warning and returned to the same draft with composer focus. Signed out in both orders and returned to sign-in after the last account.

## Remaining work

### 7. Local verification and fixes

- [x] Resumed a single-account installation on local Synapse, registered a second account through the legacy form, acknowledged its key and resumed both devices. A duplicate sign-in left the selected account alone. After signing out the second account, the first could still send encrypted messages.
- [x] Joined a room through the public directory and created a DM. Checked the hidden invite badge, **Later**, **Manage rooms → Invites** and **Accept**. Checked typing, drafts, unread counts and receipts in both directions, including encrypted room and thread messages. **Mark DMs and rooms outside spaces as read** sent both the room and thread receipts. Switching during a thread upload kept the destination and selection.
- [x] Interrupted one local account’s connection at startup and during live sync. Used **Manage accounts → Switch** while the preferred account retried. Read messages and replied on the working account during both outages. Reconnection kept the conversation, draft and composer focus. Quit during reconnect and reopened both stores.
- [x] Reproduced and accepted a [Synapse cache limitation on quick restarts](../notes/synapse-quick-restarts.md). A recently joined room can be missing or a renamed room can show its previous name.
- [ ] **Browser registration.** With a legacy account open, use **Manage accounts → Add account… → Create an account** on `http://127.0.0.1:8009`. Cancel once in the browser, then complete registration and encryption setup. Restart with the same data directory and check both devices. The SDK integration test reaches the MAS registration form. The local MAS configuration discards email, so note any required email confirmation.
- [ ] **Native file picker.** Open the attachment picker from a conversation, cancel once and choose a file on the next attempt. If the platform allows switching accounts with the picker open, check that a late selection never opens an upload for the other account.

## Design questions to settle as we go

- Does activity in one account keep the other online? How should app-wide idle detection interact with a manually invisible account?
- Should user colors stay shared when the same person appears on both accounts? Message filters follow App settings and are global.
