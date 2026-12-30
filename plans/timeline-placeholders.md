---
description: Show where an unreadable or unsupported event interrupted a conversation, in live chat and when scrolling through history.
status: parked
---

# Timeline placeholders

I want to be able to tell when I'm missing part of a conversation. A banner saying that some messages couldn't be decrypted doesn't tell me whose contribution I missed or which replies I'm reading without context.

```text
10:00  Alice   Shall we meet on Saturday or Sunday?
10:02  Bob     Started a poll. Polls aren't supported yet.
10:03  Carol   Couldn't decrypt this event.
10:05  Alice   Sunday works for me too!
```

Keep these rows quiet, like deleted messages. Show the sender and time when available. Details such as the event type could go in the context menu. An encrypted event could be an edit or a reaction, so avoid claiming we know what was sent or promising a key will arrive.

## Agreed direction

- Keep `Message` and `NewMessage` for messages. Bots shouldn't have to filter out placeholders.
- Give an unavailable event its place in server order, both during sync and when reading history. Use the existing in-memory timeline. No persistent history, separate list of failed events or automatic retries.
- Prefer a single SDK mechanism for reporting problems. Desktop decides what belongs in the timeline, troubleshooting reports, banners or optional warnings. Avoid showing a dialog and a placeholder for the same failure.

## What deserves a row?

Proposed starting point: show something when we have reason to believe it was part of the conversation. An arbitrary custom event type could be a frequently updated piece of application state.

| Event | Proposed Desktop behaviour |
| --- | --- |
| Unknown `m.room.message` subtype with readable `body` | Keep the plain text fallback. |
| Recognizable but unsupported content, such as a poll start | Explain what was sent. Skip votes and other updates as separate rows. |
| Undecryptable event or malformed message with usable ID, sender and timestamp | Show a placeholder in place. Keep known annotations out of the timeline as separate rows. |
| Known deleted message | Keep the existing deleted row. |
| Empty messages, stickers and reactions without a deletion marker | Keep skipping these. [Federated history can arrive stripped](../notes/malformed-events.md#empty-timeline-events-from-federated-history). |
| Unrecognized custom events and state changes | Hide by default. Receipts and typing already arrive separately as ephemeral events. |
| Broken envelope without enough context, or invalid sync response | Keep the existing troubleshooting path. |

[Matrix v1.20](https://spec.matrix.org/v1.20/client-server-api/#instant-messaging) recommends a plain text fallback for unknown message types and allows placeholders for malformed messages. [Element Web](https://github.com/element-hq/element-web/blob/483f34012c05/apps/web/src/events/EventTileFactory.tsx#L287-L369) hides unknown events by default and can show hidden events as JSON. [Element X Android](https://github.com/element-hq/element-x-android/blob/1ebe72458893/features/messages/impl/src/main/kotlin/io/element/android/features/messages/impl/timeline/factories/event/TimelineItemContentFactory.kt#L80-L106) distinguishes failed parsing and decryption failures.

## Where to pick up

Start with one example: A and C are ordinary messages, B between them can't be decrypted. Walk through live delivery and then loading the same three events from history. Agree on the caller's API before implementing it. One option:

```csharp
// Existing bot code still gets up to 50 messages.
var messages = await room.GetMessagesAsync(50);

// Proposed timeline API for a client that wants to show gaps in the conversation.
var entries = await room.GetTimelineAsync(50);
foreach (var entry in entries)
{
    switch (entry.Value)
    {
        case Message message: ShowMessage(message); break;
        case UnknownEvent unknown: ShowPlaceholder(unknown); break;
    }
}
```

The names and API split are open. `UnknownEvent` could carry the event ID, type, sender, timestamp and reason. [ClientIssue](../src/RSMatrix/Models/ClientIssue.cs) already carries much of that information. Decide how to share one representation without reporting B twice. An unsupported event can be perfectly valid, and many client issues have no timeline position. Keep [sensitive diagnostic details](../notes/malformed-events.md#troubleshooting) out of timeline storage.

- **Live order:** [MatrixClient.ReportIssue](../src/RSMatrix/MatrixClient.cs) writes immediately, while [SyncResponseHandler](../src/RSMatrix/SyncResponseHandler.cs) batches room updates. B can reach Desktop before A. Preserve order in the SDK rather than merging two streams by timestamp.
- **History:** [TimelineEventReader](../src/RSMatrix/TimelineEventReader.cs) reads both paths. Consider a sibling of `MessageEntry`, `EditEntry`, `ReactionEntry` and `RedactionEntry` in [TimelineCache](../src/RSMatrix/Models/TimelineCache.cs). Trimming currently counts only messages. Bound placeholder-only stretches too. [Room](../src/RSMatrix/Models/Room.cs) pages by message count. Decide how to continue when B is the oldest entry or an entire page has no messages. Check both cached and server results.
- **Desktop:** [RoomTimeline](../src/RSMatrix.Desktop/ViewModels/TimelineViewModels.cs) already has non-message rows. Check grouping, unread markers, previews, threads and redactions. Test scrolling across a page boundary and restarting without losing or duplicating rows.

## Separate question: late room keys

A fresh read from the server may decrypt B if the key has since arrived. Reading from memory needn't retry it. Automatic replacement stays [parked](roadmap.md#parked-ideas). `RoomChange.MessagesSkipped` describes a sync gap: Desktop clears the loaded room and threads, and the SDK can still serve the same cached history. Avoid that disruption for a single event.
