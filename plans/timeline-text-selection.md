---
description: Select and copy text across paragraphs and messages in Desktop, even when the start scrolls out of view.
status: active
---

# Select text across the timeline

I want to copy part of a conversation without having to fit it all on screen. I can drag across paragraphs and messages, or select the start, scroll several screens and Shift+click the end. Either direction works. Scrolling back shows the same selection.

## What happens today

**Copy text** copies the whole message body. With the mouse I can select a smaller passage, but the selection stops at the edge of the text control where I started dragging. I can't select the last sentence of an explanation together with the code block below it, or a question and the answer in the next message. I have to copy the pieces separately or paste whole messages and trim them elsewhere.

The boundary is hard to predict from looking at the message. [Plain text](../src/RSMatrix.Desktop/Content/PlainTextParser.cs) keeps line breaks in one paragraph, so I can select across several lines. [MessageDocumentView](../src/RSMatrix.Desktop/Controls/MessageDocumentView.cs) gives each formatted paragraph, heading, code block and table cell its own control. Avalonia 12.2.1 tracks selection and handles copying separately in each `SelectableTextBlock`.

[The timeline](../src/RSMatrix.Desktop/Views/TimelineView.axaml) uses a `VirtualizingStackPanel` so long conversations stay responsive. As I scroll, Avalonia can recycle the control where I started selecting even though the message is still loaded. A selection stored only in those controls would limit how much I could reliably copy to what fits on screen.

## Desktop behaviour

- Let a drag start and end partway through text, including in different messages. Preserve ordinary word selection. A click still opens a link or reveals a spoiler; dragging across one does neither.
- Shift+click moves the other end of the selection while keeping the starting point fixed. Support extending, shortening and reversing the selection.
- Copy the selection as plain text with the platform copy shortcut or **Copy selection** in the context menu. Keep **Copy text** for the whole message.
- Keep selection within the current room timeline or thread. Clear it when switching conversations. Leave selection in the composer alone.

## Clipboard

In Discord, dragging across messages can pick up stray badges, awkward line breaks and a final sender heading without any message text. In Teams, scrolling far enough can lose the selection. Use the message content to decide what to copy and keep the selection independent of which controls are on screen.

Proposed format: within one message, copy just the selected text. Across messages, put the sender and time on a line above each selected excerpt and leave a blank line between messages. Include the first sender even when the selection starts mid-sentence. Omit headings for empty excerpts. Use Matrix names so private nicknames stay local.

Preserve paragraph breaks and code indentation. Skip reactions, badges, read receipts, reply previews and other interface text. Never copy hidden or collapsed message content through a range selection. Comfortable and Classic should produce the same text.

## First experiment

[RichTextBlock](../src/RSMatrix.Desktop/Controls/RichTextBlock.cs) already uses `TextLayout.HitTestPoint()` to find the character under the pointer for links and spoilers. Try using it to locate the ends of a selection too.

Try coordinating a drag from a paragraph through a code block into another paragraph. Let the timeline track the range and use `SelectionStart` and `SelectionEnd` on each control to paint its part. Check pointer capture, focus changes, copying and link clicks in both directions. If this requires replacing Avalonia's text rendering or breaking normal single-control selection, reassess before expanding the scope.

## Implementation

- [ ] Run the experiment above. Check whether dragging near the viewport edge can scroll smoothly alongside existing timeline scrolling.
- [ ] Store both ends in [TimelineView](../src/RSMatrix.Desktop/Views/TimelineView.axaml.cs) as a message, text block in reading order and character offset. Avoid row indices: loading older messages shifts them. Reapply highlights when Avalonia recycles rows. Add Shift+click.
- [ ] Build clipboard text from [MessageDocument](../src/RSMatrix.Desktop/Content/MessageDocument.cs) in timeline order, including off-screen messages. Match rendered character positions for formatted links, emoji and inline images. Define simple separators for lists, quotes and table cells.
- [ ] Test partial endpoints, reversed ranges, hidden content and clipboard formatting. Clear stale selections if an endpoint is edited or removed and its position is no longer valid.
- [ ] In both layouts, select across several screens, load older history, Shift+click to extend, scroll back and copy. Check that recycled rows show no stray highlights and that incoming messages don't move the selection.

Leave rich clipboard formats, rectangular table selection and keyboard caret navigation out of scope.
