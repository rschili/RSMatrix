---
description: Record messages from selected rooms to local text files and catch up after time offline.
status: active
---

# Record messages to a local file

Keep a searchable text file of conversations in a room such as a project support channel. Recording continues across Desktop restarts without opening the room or scrolling through history. Someone reading the file later should be able to tell where messages are missing.

## Desktop behaviour

Recording is off by default. Choose **Start recording messages…** for one room on one account. Explain where the file goes, that recording continues until stopped, and that edited or deleted text stays in the file. For encrypted rooms, warn that the file contains unencrypted messages.

Offer **New messages only** or an initial history range such as the last 24 hours, 7 days, 30 days, 3 months or year. Show the hard download limit alongside the choice. Stop at the first limit reached. Don't offer unlimited history.

Show a small recording indicator in the sidebar and room header. Its tooltip gives the status: up to date, catching up or needs attention. **Message recording…** shows progress, when recording started, the earliest message saved, file size and any limit reached. Offer **Copy path**, **Open file** and **Stop recording…**. Stopping keeps the file.

## File contents

Use one growing, append-only `.txt` file with a stable path even if the room is renamed. No automatic expiry or rotation. Start with the room name and ID, account ID, start time and requested history range and limits. Use consistent timestamps with an explicit time zone.

Preserve multiline text and code. Include Matrix names and user IDs, independent of personal nicknames. Include thread replies and identify the context of replies where possible. Use placeholders for attachments without downloading them. Skip reactions, membership changes and typing. Append edits and redactions we receive as separate entries. Earlier history can only reflect what the server still provides.

```text
2026-10-12 14:32:08 Alice (@alice:example.org)
I'll give that a try.

--- Messages missing: Download limit reached while catching up. ---

2026-11-23 09:14:32 Bob (@bob:example.org)
This should be fixed in the latest release.

2026-11-23 09:15:18 Alice (@alice:example.org)
[Image: screenshot.png]
```

## Reliable catch-up

Keep a durable position per recording, independent of the SDK session's sync position and the visible timeline. A resumed sync can contain only the newest part of a busy room. Walk backwards from the newest events until reaching the last recorded position. Write the missing stretch in chronological order, then continue with newer arrivals. Don't advance the saved position past unwritten data. Account for a crash between writing the file and saving the position.

Bound both messages and requests. A page can contain only non-message events. Proposed starting values: 10,000 messages per initial download or catch-up, up to 100 events per request and one history request per second shared across recordings on an account. Set a hard request cap too. Respect server backoff. Don't reset the budget on each retry or restart.

- On initial download, report where history started and whether a limit cut it short.
- If catch-up hits a limit or older history is no longer accessible, append a gap marker with the reason, then the most recent stretch we could retrieve. Leave the marker in place. No later gap repair.
- Retry temporary network failures without advancing the position. Pause and surface file errors. Use a placeholder for an individual message that cannot be decrypted.
- Keep history requests in the background. Recording must leave unread counts, read receipts and the user's scroll position alone.

## Implementation

- [ ] Check how far `Room.GetMessagesAsync()` and live sync take us. Verify continuity across limited syncs, pagination and restart, including edits and redactions to older messages. A page of current message bodies alone may hide those changes.
- [ ] Implement bounded initial history and catch-up, file writing and crash recovery. Test overlaps, unavailable history, interrupted writes and new messages arriving during catch-up.
- [ ] Add the recording dialogs, indicators and file actions. Check stop and restart, disconnected accounts and loss of room access.
- [ ] Exercise long offline gaps on both homeservers with small test limits. Verify that the file has no duplicates or silent gaps and that recording a room doesn't mark it read.

## Open

- Let Desktop manage paths per account, offer a Save As picker, or suggest a managed default with a choice of destination. Decide how to handle a missing or externally changed file and starting again after stopping.
- Choose the history presets, default range and download budgets. Decide what to append if a previously unreadable message later decrypts.
