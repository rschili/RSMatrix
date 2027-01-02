# Timeline text selection

[Completed plan](../plans/archive/timeline-text-selection.md) · [Timeline scrolling](timeline-scrolling.md)

Avalonia 12.2.1 can paint one selection across Desktop’s existing controls. The timeline needs to remember the range and format the clipboard text. We can keep native word selection, links and text rendering.

## Pointer and focus

In a headless 700 × 570 window with Skia and Inter, use [TimelineView](../src/RSMatrix.Desktop/Views/TimelineView.axaml) with `DesktopTestContext` and a sibling text box. Set the `MessageLayout` resource on the view and check the active template after showing the window. Setting the property before attaching the view can leave the default layout active.

- Observe the left press in the tunnel. Record the message, block and `TextLayout.HitTestPoint(...).TextPosition` in local text coordinates. Let the original control handle the press. Single-block dragging and double-clicking a word still worked.
- Observe moves in the tunnel even when handled. During capture the event source stays with the original control. Find the destination from pointer coordinates among the visible message blocks. The probe used vertical distance for stacked blocks. Table cells need the horizontal coordinate too.
- When the pointer crosses blocks, capture on the timeline, focus it (`Focusable = true` in the probe), then set each block’s `SelectionStart` and `SelectionEnd` in reading order. Keep capture through release even if the pointer returns to the original block. Handle release and drop capture. The original [RichTextBlock](../src/RSMatrix.Desktop/Controls/RichTextBlock.cs) never handles that release as a click.

Dragging from inside one link through an indented code block into another link gave the same highlight and clipboard text in either direction. Neither link fired. Clicking each link raised one event. Dragging from code into the next message worked too. Moving focus to the sibling text box left the multi-block highlights in place and Ctrl+C copied the box’s own selection. Clear highlights explicitly when dismissing a range.

## Copy

Native Ctrl+C inside one paragraph copied a **hidden spoiler** even though the rendered selection kept it covered. `SelectableTextBlock.CopyingToClipboardEvent` bubbles to the timeline. Handling it there and writing our own text worked for both Ctrl+C and a direct `Copy()` call, including after double-click word selection. When the timeline owns focus, handle the platform copy gesture there. Use the same formatter for these paths and **Copy** in the selection’s context menu.

Slice the rendered text positions before substituting clipboard text. In `one [image] two 🐈 end`, the inline image occupied one position and `SelectedText` contained U+FFFC. The cat occupied two UTF-16 positions. Use the document to substitute image descriptions and omit hidden content. The probe masked spoilers and used sample sender/time headings. It didn’t track revealed spoilers across recycling or resolve private nicknames.

## Scrolling and Shift+click

Use 90 numbered messages in pages of 30, grouping senders in fours. Message 89 contains the formatted example. Start partway through message 90 and hold the pointer three logical pixels from the top. On each animation frame move the outer scroller by nine pixels. On `ScrollChanged` recompute the moving end under the stationary pointer while dragging and repaint realized blocks from the saved range. Release each older page after eight test steps with a pending request.

In both Comfortable and Classic, two prepends completed, the starting control left the realized range and capture stayed on the timeline. Copy included off-screen excerpts through the partial last message. Scrolling back restored the highlights. In a separate check, click in message 90, scroll up 875 pixels and Shift+click. The original endpoint survived. Further Shift+clicks could shorten the selection and cross the anchor without opening a link.

In both directions the sampled middle row moved within one pixel of the requested distance and the moving endpoint never went backwards in the measured steps. These are settled headless layouts with mostly short rows.

## Checks against Desktop

With the actual handlers in both layouts, dragging through two prepends and then appending a message left the clipboard range intact. Holding at the bottom scrolled back to the newest message. Selecting within one block initially lost keyboard focus as soon as the block scrolled away. Avalonia raises `PointerCaptureLost` on the timeline before the native release bubbles up. Read the final native range on that release and move focus to the timeline. Copy then worked with the whole selection off screen and scrolling back showed the same highlight.

For a tall final paragraph, repeat “Words that wrap to the next line. ” 300 times in message 90. With older pages ready, dragging up the paragraph scrolled through the wrapped lines. Holding back the next history page reproduced the [known offset jump](timeline-scrolling.md): message 90 still started 1,135 pixels above the viewport at offset 16. Reaching zero put message 61 at the top and extended the selection to it. This needs attention in timeline scrolling. Check perceived speed and horizontal code scrolling with a physical mouse.
