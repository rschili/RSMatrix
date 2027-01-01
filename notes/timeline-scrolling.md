# Scrolling through older messages

In a headless Desktop window we reproduced a jump towards newer messages while scrolling up, even with the next history response held back. All 630 numbered messages eventually appeared in `RoomTimeline.Items` once, in order. This separates a viewport problem from [events that get no row](../plans/timeline-placeholders.md). It doesn't establish what a particular homeserver delivered.

## Reproduction

Use Avalonia Headless 12.2.1 with Skia and Inter, a 700 × 570 window containing [TimelineView](../src/RSMatrix.Desktop/Views/TimelineView.axaml), and [DesktopTestContext](../src/RSMatrix.Desktop.Tests/DesktopTestContext.cs). Queue delayed `/messages` responses, 30 messages per page in descending order from 630 to 1. Use minute intervals, alternating senders every four messages, and the number followed by “Some extra words to wrap over multiple lines. ” repeated `i % 7` times, or 65 times every 17th message. The occasional message taller than the viewport makes this easy to trigger.

After the first page, step upwards by 50 logical pixels, running layout between steps. Release each response once the offset falls to 350 or less. Record the first visible message and its Y position before and after each step and each prepend. Compare the position of the *same* message, even when an older one becomes visible above it. Check the sequence of loaded IDs separately.

- With 421–630 loaded, message 421 started 563 pixels below the viewport top while the scroll offset was still 4,050. One step up brought message 509 to the top. The delayed request couldn't have caused that step. Injecting wheel events also reproduced a jump (541 to 629).
- In the 50-pixel run the saved message returned to its original Y after all 20 prepends settled. Intermediate `ScrollChanged` events showed different messages. We didn't measure which intermediate states reached the display. [TimelineView](../src/RSMatrix.Desktop/Views/TimelineView.axaml.cs) drops the wheel target on prepend and restores the saved position after layout.
- `VirtualizingStackPanel` estimates the height of unseen rows. Its offset can also reach zero too early. Triggering loads near the first six messages alone still let a step from offset 24 to zero jump from 618 to 601. Increasing the panel cache reduced some jumps but left others.
- As a control, a plain `StackPanel` kept the expected movement throughout the same 630-message run. Keeping every loaded message control alive would also load offscreen media and grow with history. Keep a bounded window of measured rows as a fallback if earlier loading and anchoring with the current panel prove insufficient.

## Loading before the reader reaches the edge

[React Native](https://reactnative.dev/docs/virtualizedlist#onstartreachedthreshold) describes the fetch distance in viewport heights. [Android Paging](https://developer.android.com/reference/kotlin/androidx/paging/PagingConfig) counts items before the loaded edge. We need both signals: a few tall messages can make the estimated distance too large, while a screen of short messages can exhaust a small row buffer quickly. Fetching history and creating offscreen controls are independent. `CacheLength` only changes the latter.

[Element Web's ScrollPanel](https://github.com/element-hq/element-web/blob/483f34012c0506e551b944bea85fb8b6656fe015/apps/web/src/components/structures/ScrollPanel.tsx#L385-L400) loads older events a screen ahead. Its [experimental timeline](https://github.com/element-hq/element-web/blob/483f34012c0506e551b944bea85fb8b6656fe015/packages/shared-components/src/room/timeline/TimelineView/TimelineView.tsx#L213-L267) starts when the oldest row enters the rendered buffer. The virtualizer remembers measured heights by key and corrects position before paint. [Element X Android](https://github.com/element-hq/element-x-android/blob/1ebe7245889333f1d26cffc7458fe8624fdbe4ac/features/messages/impl/src/main/kotlin/io/element/android/features/messages/impl/timeline/TimelineView.kt#L433-L478) prefetches within 40 items while scrolling and also fills an empty timeline.

In the same 20-page probe, simulate the reader moving another eight 50-pixel steps before releasing each page. Try the current 400-pixel cutoff, two viewport heights, then two viewport heights **or** at most ten messages above the first visible one, whichever comes first. Use consecutive message numbers to count remaining rows in the probe. In Desktop use the position in the displayed list, allowing for separators and hidden messages.

| Trigger | Unexpected movements during upward steps | Of those, jumps towards newer messages |
| --- | ---: | ---: |
| 400 pixels | 30 | 2 |
| Two viewports | 11 | 4 |
| Two viewports or ten messages | 0 | 0 |

Count a movement when the previous top message disappears or moves by more than one pixel from its expected position. These are synthetic runs with different page arrival points, not rates or guarantees. With 16 steps of delay, even the combined trigger let the first page hit zero and jump. Short rows can put a fresh 30-message page within two viewports of the top immediately.

Desktop uses the combined trigger in both directions. It counts message rows between the realized range and the relevant edge, skipping separators. Repeating the upward probe with the actual request timing and eight steps of delay produced no unexpected movements in either layout. With immediate responses the 570-pixel window opened at the newest message with 60 loaded in the examples tested.

## Jumping to a search result

In the same window, start at the end of messages 1001–1029. Call `JumpToMessageAsync` for message 500 with 15 messages on either side in `/context`. Hold both `/messages` responses. With short messages the old view put the target 143 pixels from the top. With mixed heights the first visible message was 510. `ScrollIntoView` returned without a container for 500 and the offset correction gave up. This can happen before either page arrives.

Desktop lays out and positions the row before rendering, checks visibility and retries once from item zero if necessary. It centers explicit jumps using the measured height, aligning oversized messages at the top. Opening at the first unread message still leaves room for the unread line.

The top progress bar means older messages are loading. Preloading immediately after a jump can prepend a page just as the reader finds the result. Desktop waits until the reader scrolls to start normal preloading, except at an edge where there is no room to scroll. The selected message stays the anchor while surrounding pages arrive. Switching immediately to the first visible row lost the target in four of 80 trials with small contexts. Once the reader scrolls, the first visible message takes over. The search highlight has a separate lifetime: it follows the selection until the next search or close.

For 80 targets numbered `9000 - 101 * i`, try 15 messages on each side, then `3 + target % 13` on each side, with immediate 30-message pages. All 160 targets settled within one pixel of the desired position, as did 100 jumps within loaded history. From message 500, scroll down in 50-pixel steps, delaying each forward page by eight steps. Track the row crossing Y = 300 so it stays on screen during a step. In both layouts there were no unexpected movements over 741 steps and 15 pages. These probes measure settled positions.

To catch intermediate jumps, use `1 + target % 6` messages on either side. Delay older pages by 20 ms and newer ones by 45 ms. Invalidate a sibling control on scroll and collection changes and record the target position in its `Render` method while driving the headless render timer. Five of 80 jumps lost the target in an intermediate render even though all 80 ended with the target visible. When the centering correction reaches the panel's estimated end, Avalonia can anchor on the last row and discard the target. Desktop now stops just inside the estimated end to measure more rows before finishing the correction. In both layouts the target stayed visible in all 152 render samples per run. With very little initial context it can still move towards the center as more rows arrive. A manual retest in the Continuwuity support room confirmed that jumping from search now works.

## Keeping the reader in place

[React Native's chat option](https://reactnative.dev/docs/scrollview#maintainvisiblecontentposition) keeps the first visible child in place. [Shopify's FlashList](https://shopify.engineering/flashlist-v2) corrects estimates before painting. [Avalonia's panel](https://github.com/AvaloniaUI/Avalonia/blob/12.2.1/src/Avalonia.Controls/VirtualizingStackPanel.cs#L835-L897) uses overlapping realized items where it can, falls back to an estimated index when it loses overlap and picks item zero at offset zero. It already registers realized controls as anchor candidates. [ScrollContentPresenter](https://github.com/AvaloniaUI/Avalonia/blob/12.2.1/src/Avalonia.Controls/Presenters/ScrollContentPresenter.cs#L458-L531) compensates during layout if the anchor survives and the view is away from the origin. [12.2.2](https://github.com/AvaloniaUI/Avalonia/compare/12.2.1...12.2.2) didn't change either class. Upstream work covers [variable sizes](https://github.com/AvaloniaUI/Avalonia/pull/22892) and [removals alongside insertions](https://github.com/AvaloniaUI/Avalonia/pull/23255).

Turning off Desktop's collection-change handler in the probe left the saved message without a realized container after 16 of 20 prepends using the combined trigger and eight steps of delay. We restored it manually between trials. Native anchoring alone won't handle a whole page inserted above the viewport.

## Rows can resize without a history request

In the same headless window, load 90 short messages with alternating senders every four messages. Scroll upwards in 20-pixel steps until message 46 sits near the middle. Stop scrolling, then deliver one update to that message. No timeline items were inserted or removed. Both layouts gave the same results:

| Update | Row height before → after | First visible message before → after |
| --- | ---: | ---: |
| 800 × 450 preview for a 1600 × 900 image | 237 → 237 | 39 → 39 |
| Same preview without declared dimensions | 23 → 237 | 38 → 14 |
| Video thumbnail | 58 → 282 | 39 → 12 |
| First reaction | 25 → 53 | 38 → 18 |

The scroll offset stayed constant. When the row disappeared we scrolled it back into view to measure its new height. [MediaImageView](../src/RSMatrix.Desktop/Controls/MediaImageView.cs) reserves space when dimensions are known, then sizes from the decoded bitmap. [VideoView](../src/RSMatrix.Desktop/Controls/VideoView.cs) reveals the preview only on success. Reactions wrap onto additional lines. The original scrollback jump also reproduced with static text, so resizing is a separate way to trigger a jump.

Earlier fetching left these stationary resize results unchanged. In a real room, apparent gaps filled in as images downloaded into reserved space. After an explicit jump, Desktop now restores the selected message on size changes with no offset change. Repeating the four updates after `JumpToMessageAsync` for message 46 kept it centered in both layouts. Ordinary scrolling still uses the panel's own handling for these resizes.

## What cached history can tell us

[RSMatrix](../src/RSMatrix/SyncResponseHandler.cs) keeps one continuous stretch in memory. A limited sync starts it over. [Element X's Rust SDK](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk/src/event_cache/caches/room/state.rs#L628-L747) can keep older stretches in SQLite, separated by explicit gaps with pagination tokens. It normally exposes only the newest stretch after a gap. [Backward pagination](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645c2f97d95d2c878ecf7e2cdea8ce04bc/crates/matrix-sdk/src/event_cache/caches/room/pagination.rs) uses the token to request missing events and checks overlap by event ID. The SDK drops the token if every sync event is already known, acknowledging that this can miss events during a network split.

[Element Web's IndexedDB store](https://github.com/matrix-org/matrix-js-sdk/blob/develop/src/store/indexeddb.ts) saves a sync snapshot. Its [in-memory timelines](https://github.com/matrix-org/matrix-js-sdk/blob/develop/src/models/event-timeline.ts) can also represent separate stretches. Don't assume that every page fetched while scrolling survives a restart. Caching can reduce the wait for history but doesn't prevent the jumps reproduced with all messages already loaded.
