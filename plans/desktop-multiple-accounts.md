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

The single-account UI is in place. **Start with step 1 below.** The next milestone is to restart an existing installation with the same device, room and presence, using the new account list. Keep one account running until the window can safely start a background chat.

- [x] Account headers, **Chats**, equally sized space buttons and nested branches. **Chats** mixes DMs and rooms outside spaces by activity, favourites first. Its read action covers that list, including threads. The header shows pending invitations separately from connection problems. **Manage rooms…** starts on **Invites** when any are pending.
- [x] App and account menus, Server info in Account settings, and sign-out from Manage accounts with the full ID in the confirmation. The dialog shows connection status independently of presence.
- [ ] Finish the visual check on local Synapse: room discovery, invites, DM creation and mark-all-read. `make matrix-up` recreates both local servers and now seeds the sample rooms. If they’re already seeded, just run `make desktop DESKTOP_USER=sam`. That shortcut clears Sam’s local data on every run, so use a persistent test directory for restart checks.

**Desktop still runs one account.** `MainWindowViewModel.OpenManageAccounts` supplies `[chat]`. `ManageAccountsViewModel` accepts a list of running chats and forwards actions to a chat after closing the dialog. `AccountAndServerTests` exercises two simulated clients on one server, including reconnecting, invisible presence and signing out the intended identity. We’ve also rendered the two-row dialog in headless Avalonia. Neither check exercises two sessions owned by the window. In particular, forwarding to an inactive chat would open its question or settings in a hidden view.

## Remaining work and estimates

Roughly **8–15 developer-days** including tests and local verification. Each step has a stopping point. Revisit the estimate after the first two-account run, especially focus, scrolling and receipts.

### 1. Persist account preferences with one active account (½–1 day)

- [ ] Start in `Storage/LocalData.cs` (`AppSettings`), `Storage/PresenceSettings.cs` and `MainWindowViewModel`. Store an ordered list of accounts keyed by confirmed full Matrix ID and remember which was selected. Keep the last room, explicit homeserver hint and presence mode per account. Appearance, layout, notification sound, filters, idle timeout, opening at the first unread message and logging stay app-wide. Keep user colors shared for now.
- [ ] When the list is absent, consider only `LastUserId`. Use `MatrixClient.GetStoredSession` as `LoginViewModel.HasStoredSession` does. If present, carry over `LastRoomId`, `LastHomeserver` and `Presence.Mode`. Otherwise preserve sign-in hints without creating a connected account. Distinguish a missing list from an explicitly empty list after sign-out. Report unreadable stores without discarding them. Leave SDK session and encryption files alone; `SessionStore` already separates and locks them by ID.
- [ ] Move successful login persistence from `LoginViewModel` to the window. Search for all three `_onConnected` calls and `SaveSettings` sites (including OAuth and registration). Use `client.CurrentUser.UserId.Full`, preserve the explicit URL on resume, and keep command-line sign-in working. Update `LoginTests` assertions at the new ownership boundary.
- [ ] Check `SettingsTests` and `LoginTests`: old settings with and without a session, explicit empty list, two entries round-tripping independently, and a global settings save preserving both. Stop when normal single-account login, resume and sign-out work on the new format.

### 2. Give the window account ownership (½–1 day)

- [ ] Create one window-owned entry per saved ID before attempting a connection. Keep the attempt, status/error and optional chat with that entry. Each connected account owns one `MatrixClient` and one long-lived `ChatViewModel`. Keep the selected entry separate from the order in which connections finish. No SDK account manager is expected.
- [ ] Move subscriptions and cleanup from `OnChatChanged` to account lifetime. Route last-room and presence writes by owner. Apply global changes to every chat. Tie session-ended callbacks to the account and attempt so old results cannot remove a replacement. `SetConnection(Locked)` currently returns to login; it must affect only its own entry. Test removal and late completion before enabling concurrent startup.

### 3. First two-account startup (1–2 days)

- [ ] Before running a hidden chat, gate reads and setup on selection. `ChatViewModel` defaults to an active window, calls `ShowSecurityScreen` in its constructor and clears a selected thread’s unread state even before checking `CanSeeChat`. Creating a background chat must neither mark messages read nor generate a recovery key.
- [ ] Resume independently, including when the last selected account is unavailable. Let Manage accounts list entries without a chat. Keep the other account usable; late success cannot change a user’s selection. Cancel attempts and dispose all chats concurrently within `MainWindow`’s three-second close timeout. Label logs with short per-run account labels, never IDs or tokens.
- [ ] Add a local Alice-and-Bob command alongside the existing shortcuts with separate recovery key files outside disposable data. Verify both stores reopen after shutdown. Test a delayed or failed resume and shutdown during reconnect.

### 4. Switch accounts and spaces (2–4 days)

- [ ] Move the left bar and app menu from `ChatView.axaml` to the window. Keep a single scrollable bar with separators. Each `RoomGroupViewModel` already routes commands to its own `Chat`; keep its avatar loader tied to that chat’s `Media`. Show only the selected chat.
- [ ] Centralize visibility across `MainWindow`, `ChatView` attachment and activation, security screens and selection changes. Check `TimelineView` scroll position, composer focus, drafts, delayed reads, threads, typing, file pickers and uploads. Aggregate sound and title indicators without clearing a hidden chat’s alerts on activation. Test two identities in the same room with `DesktopTestContext.UserId`.

### 5. Add accounts and recover failed connections (1–2 days)

- [ ] Reuse sign-in, registration, password recovery and browser authorization over chat. Handle duplicates by confirmed ID, cancellation and late browser returns. Verify the original device survives a duplicate attempt. Offer retry for outages and sign-in for expired sessions. Keep all entries reachable if none has connected yet.

### 6. Security screens, inactive dialogs and sign-out (2–3 days)

- [ ] Complete the labelled setup, recovery and verification flows described above. Keep `DeviceSecurityViewModel` with its owner. Test two pending setups and switching away from an unacknowledged recovery key.
- [ ] Make settings and sign-out confirmations visible for the chosen account without changing the active sender. Preserve the last-verified-device warning. Test sign-out of an inactive account, the active account and the last account.

### 7. Local verification and fixes (1–2 days)

- [ ] Run the scenarios below. Use `make test-desktop` for automated Desktop coverage. Keep public registration on hold until the local flows work.

## Checks before trying a public server

1. **Existing installation.** Resume from single-account settings without a new login or device. Add a second account, restart, then sign out of just one. Confirm the other device and encryption still work.
2. **Alice and Bob.** Offer one development command alongside the existing single-user shortcuts. Use separate recovery key files outside the disposable data directory. On a fresh server check both labelled setups. Send a DM as Alice, switch to Bob, read and reply. Repeat in a shared encrypted room and a thread. Check unread counts, typing, read receipts and drafts from both sides.
3. **Registration.** Start with a local session. Add an account on the local OAuth Synapse with MAS. Cancel once in the browser, then complete registration and encryption setup. Restart and verify both accounts resume. Repeat with legacy password registration. The SDK’s OAuth registration test currently follows the redirect to the registration form; it doesn’t finish this Desktop journey.
4. **Failure and timing.** Start with the last selected account’s server down and another available. Send and read on the available account. Bring the other server back and verify that neither the chat nor the composer changes. Repeat the outage during live sync. Check that two users on the same server can have different session states. Add a duplicate identity and switch during an upload. Quit during reconnect and check that both stores can reopen.

## Design questions to settle as we go

- Does activity in one account keep the other online? How should app-wide idle detection interact with a manually invisible account?
- Should user colors stay shared when the same person appears on both accounts? Message filters follow App settings and are global.
