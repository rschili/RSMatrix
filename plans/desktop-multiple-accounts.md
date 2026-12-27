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

- Put **Manage accounts…** at the bottom of the left bar. List accounts with avatar, full ID and connection or setup status. Let the user switch accounts, add one or return to a sign-in that needs attention.
- Move **Manage rooms…** into the active account menu. Room discovery, invitations and join requests belong to that account. Show pending invites on its avatar even when a different account is selected.
- **Add account…** reuses sign-in, browser authorization, **Create an account** and password recovery. Keep existing chats connected. Cancel returns to the previous selection. Use the existing screen when no account is connected and an in-window dialog over a chat.
- Signing out affects only the chosen account. Name it in the confirmation and keep the existing checks for the last verified device. Switch to another account if available. Return to sign-in after the last account leaves.

### Recovery keys and verification

Every full-screen setup, recovery or verification step needs a visible full Matrix ID, including when a recovery key is on screen. When Alice and Bob both need setup, handle them one at a time. Make it possible to return to another account without completing setup for this one. Keep a visible reminder on the account that needs attention.

Only begin a new setup when the user is on that account. Keep an already generated recovery key on its own screen until the user acknowledges it. Returning to that account must show the same key. A sync update, switching accounts or finishing another setup must never dismiss it. Keep incoming verification requests and identity resets attached to the right account too.

### Background activity

- Sync each account independently. Show which account is connecting, offline, locked or needs to sign in again. A slow server must not block the rest of the window or take focus when it finally connects.
- Only a visible conversation in the active window can mark newly arrived messages read. This includes threads. Switching away can finish marking what was already seen. Opening a room under one identity must leave the other’s unread state alone.
- Use the existing sound and window title indicator across accounts. An unread message on a hidden account still matters while the window is focused. Switching to a different account must not clear its indicator. Keep explicit actions such as **Mark as read** scoped to the selected group’s owner.

## Implementation outline

Keep one `MatrixClient` and one long-lived `ChatViewModel` per connected account. The chat already owns sync processing, conversations, media, search, settings for that Matrix account and encryption screens. `MainWindowViewModel` should own the ordered account list, current selection, connection attempts and app-wide dialogs. Show just the selected chat in `MainWindow`. No new SDK account manager is expected.

| Area | Starting point and what to watch |
| --- | --- |
| Navigation | The space bar lives inside `ChatView.axaml`. Move it to the window so every group can select its own chat. Each `RoomGroupViewModel` already routes context commands to its own `Chat`. Keep avatar loading tied to that chat’s `Media` when moving the bar. |
| Persistence | `SessionStore` already separates and locks sessions and encryption by full Matrix ID. Desktop needs an ordered list of IDs to resume. Read existing `settings.json` using `LastUserId` as the first candidate if it has a stored session. Preserve sign-in hints when it doesn’t. Don’t import every old store or change SDK files. |
| Connection | `LoginViewModel` writes global login defaults on several success paths. Move selection and persistence decisions to the window so the last resume to finish cannot win. Detect duplicates by confirmed Matrix ID, including after OAuth. Verify the original device survives a duplicate sign-in attempt. |
| Focus | `ChatViewModel.CanSeeChat` currently checks window focus and the security screen. Give one place responsibility for telling each chat whether it’s visible. Review `ChatView` attachment, focus callbacks, thread selection, delayed reads and `TimelineView` scroll state when changing the displayed chat. |
| Encryption | `ChatViewModel.ShowSecurityScreen` can start setup from the constructor. Separate creating an account’s chat from starting setup. Keep `DeviceSecurityViewModel` with its owner. |
| Cleanup | Identify the owner of session-ended callbacks, file pickers, uploads and delayed browser returns. Cancel pending sign-ins and dispose all chats concurrently within the window’s existing close timeout. Ignore late results for accounts that have gone away. |
| Diagnostics | Use short per-run account labels in the Desktop log from connection through shutdown. Correlate retries and errors without writing Matrix IDs or tokens. |

Proposed settings split: keep appearance, layout, notification sound, filters, idle timeout and opening at the first unread message app-wide. Remember the last room, sign-in hints and presence mode per account. Preserve existing single-account preferences and remember the last selected account across restarts.

## Work and estimate

Roughly **9–16 developer-days** including focused tests and local verification. The biggest uncertainty is how much view state survives switching, especially focus, scrolling and read receipts. Review the estimate after the first two-account run.

- [x] Implement the account header, **Chats** and subspace branches for one account. **Chats** mixes DMs and rooms outside spaces by activity, with favourites first. Its read action covers that list, including threads. The header shows a dot for invitations and their count in the tooltip. **Manage rooms…** opens from the account menu or the header and Chats context menus and starts on **Invites** when any are pending.
- [ ] Check the layout with a busy account on local Synapse. Try room discovery, invites, DM creation and mark-all-read before moving on.
- [ ] **2–3 days:** Introduce account ownership, migrate settings, resume and close accounts independently, label logs and start Alice and Bob together locally.
- [ ] **2–4 days:** Switch accounts and spaces. Cover read state, scroll position, drafts, focus, background alerts and delayed actions.
- [ ] **3–5 days:** Finish account management, registration, cancellation, security screens, sign-out and independent error recovery.
- [ ] **1–2 days:** Run through the local scenarios below and fix regressions.

## Checks before trying a public server

1. **Existing installation.** Resume from single-account settings without a new login or device. Add a second account, restart, then sign out of just one. Confirm the other device and encryption still work.
2. **Alice and Bob.** Offer one development command alongside the existing single-user shortcuts. Use separate recovery key files outside the disposable data directory. On a fresh server check both labelled setups. Send a DM as Alice, switch to Bob, read and reply. Repeat in a shared encrypted room and a thread. Check unread counts, typing, read receipts and drafts from both sides.
3. **Registration.** Start with a local session. Add an account on the local OAuth Synapse with MAS. Cancel once in the browser, then complete registration and encryption setup. Restart and verify both accounts resume. Repeat with legacy password registration. The SDK’s OAuth registration test currently follows the redirect to the registration form; it doesn’t finish this Desktop journey.
4. **Failure and timing.** Let a background resume finish late, interrupt one server, add a duplicate identity and switch during an upload. Check that the visible account stays usable and no action changes sender. Quit during reconnect and check that both stores can reopen.

For automated coverage, let `DesktopTestContext` take a user ID. Exercise two clients sharing a room in the existing read-state and notification tests. Cover late connection results, independent recovery prompts and sign-out at the window level. Use local Synapse for protocol checks.

## Design questions to settle as we go

- Does activity in one account keep the other online? How should app-wide idle detection interact with a manually invisible account?
- Should user colors and message filters be shared? Check what users would expect when the same person appears on both accounts.
