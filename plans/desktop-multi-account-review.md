---
description: Clean up Desktop after the multi-account rework, starting with dialog focus and read receipts.
status: active
---

# Multi-account review

I want to be able to work in either account without disturbing the other conversation. Keep the current model: one chat per connected account, one virtualized sidebar and a separate row for each occurrence of a room. Make the rules for switching and showing dialogs easier to follow before adding more discovery features.

## Work in order

### 1. Dialogs, focus and automatic read receipts

- [x] Window dialogs disable the workspace and pause automatic read receipts. This includes App settings and About. Room dialogs also pause read tracking. Open a room action's dialog before activating its account so its previous conversation stays unread until the dialog closes.
- [x] `WindowAccountTests` covers nested dialogs, focus changes and thread receipts. Checked in headless Avalonia: an invitation behind Manage accounts or Add account leaves focus alone, Enter does not accept it, and Esc returns to the invitation and then the composer. Opening Bob's Manage rooms from Alice leaves his thread unread until the dialog closes.

### 2. Account ownership and preferences

- [x] Manage accounts offers Disconnect after a failed or expired login. It skips the account across restarts and keeps its local session, keys and preferences. Checked the menu in headless Avalonia and restart and Connect in `WindowAccountTests`. Forgetting an account locally is a separate decision.
- [ ] **Resume here:** Simplify connection transitions in `MainWindowViewModel` and `AccountEntry`. Keep additional sign-in separate from an existing account's resume. Look for stored state we can derive from the selected account. Keep late results, cancellation and shutdown covered by `WindowAccountTests`.
- [x] Each `AccountEntry` saves its own room, presence and sidebar preferences. The window propagates shared preferences. Changing or resetting a shared user color updates member and DM menus on all accounts.
- [x] Unmute and Stop ignoring show errors beside the corresponding list in Account settings, including for an inactive account.
- [x] Activity anywhere in Desktop keeps all connected accounts set to Online active. Away and Invisible stay independent. App settings explains this, and `WindowAccountTests` covers activity, idle time and reactivation.

### 3. Sidebar and Manage rooms

- [x] Manage rooms shows the owning Matrix ID and a copy button on every page.
- [ ] Share space traversal where it helps. Avoid expanding every path through shared subspaces in Manage rooms, especially on other pages. Keep folding independent per path. For cycles, test that expanding a repeated branch preserves its unread and Mark as read scope. A useful graph is Root → A → X, Root → B → X and X → A.
- [x] Unread updates refresh group counts and collapsed mention dots without rebuilding rows. A sync batch refreshes the sidebar once, including when only the mention count changed.

### 4. Message editing

- [ ] Preserve mentions when editing an emote with a sender prefix.
- [ ] Keep a Markdown reply starting with `> <https://example.org>` editable after sync. Check the SDK's legacy reply fallback detection against real sender quotes and test the incoming event path.

## Boundaries

- Keep Mark all as read as it is. Capturing exact receipt targets at click time adds complexity for a rare timing issue.
- The five-second clipboard timeout in `ChatView` covers the Wayland image fallback only. Text currently goes through Avalonia's paste after the destination check. Leave it alone unless a simple single-read approach preserves normal text editing behavior.
- Verification between two accounts in the same window can be started, but the dialog prevents switching sides. Use another device to finish. No special same-window verification flow planned.
- Packaging changes are out of scope. Browser registration through local MAS remains in [the original plan](desktop-multiple-accounts.md). Review discovery on real homeservers separately.
