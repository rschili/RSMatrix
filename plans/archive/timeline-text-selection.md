---
description: Select and copy text across paragraphs and messages in Desktop, even when the start scrolls out of view.
status: completed
---

# Select text across the timeline

Drag across formatted paragraphs, code, table cells and messages, or click the start, scroll and Shift+click the end. Shift+click keeps the original anchor when extending, shortening or reversing a selection. Drag near the top or bottom to scroll. Escape clears the selection. A room and a thread each have their own timeline. Switching conversations clears the range.

## Copying

Use the platform copy shortcut or right-click the selection and choose **Copy**. The message’s **…** menu offers **Copy message**. Within one message, copy just the selected passage. Across messages, each nonempty excerpt gets a heading with the Matrix sender name and local time. Leave a blank line between messages.

Keep paragraph breaks, code indentation, list markers, quote prefixes and tab-separated table cells. Use visible link labels and inline image descriptions. Skip filtered content, reply previews, reactions, badges and read receipts. Hidden spoilers become `[spoiler]`. A revealed spoiler can be copied while its control remembers the reveal.

## Implementation

- [TimelineView.Selection](../../src/RSMatrix.Desktop/Views/TimelineView.Selection.cs) lets Avalonia handle ordinary clicks, word selection and dragging inside one block. The timeline takes pointer capture when a drag crosses blocks or starts edge scrolling. It takes keyboard focus after a selection so copy still works when the original block scrolls away.
- [TimelineTextRange](../../src/RSMatrix.Desktop/Views/TimelineTextRange.cs) resolves message references against the current thread root and timeline. Prepending history shifts row indices. Removing, replacing or hiding an endpoint invalidates the range.
- [MessageDocumentView](../../src/RSMatrix.Desktop/Controls/MessageDocumentView.cs) keeps the selectable controls in reading order. [MessageTextSelection](../../src/RSMatrix.Desktop/Content/MessageTextSelection.cs) follows the same order in the document so copying works for off-screen messages. The renderer and the virtualizing panel stay in place.

[Unit tests](../../src/RSMatrix.Desktop.Tests/TimelineTextSelectionTests.cs) cover the ranges and clipboard text. [Headless checks](../../notes/timeline-text-selection.md) cover both layouts, scrolling through two history prepends, incoming messages and recycled controls. Physical mouse feel and horizontal scrolling in wide code blocks still need a manual check. A delayed history response can expose the existing scroll jump in a very tall message.

Rich clipboard formats, rectangular table selection and keyboard caret navigation remain out of scope.
